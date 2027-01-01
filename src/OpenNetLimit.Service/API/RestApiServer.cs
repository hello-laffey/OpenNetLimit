using System.Buffers;
using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Text;
using OpenNetLimit.Core.IPC;

namespace OpenNetLimit.Service.API;

public sealed class RestApiServer : BackgroundService
{
    private const long MaxBodyBytes = 1024 * 1024;
    private static readonly TimeSpan BodyReadTimeout = TimeSpan.FromSeconds(30);

    /// <summary>How long Windows waits for a request's headers before dropping the connection.</summary>
    private static readonly TimeSpan HeaderWait = TimeSpan.FromSeconds(30);

    private readonly RestApiRouter _router;
    private readonly RestApiOptions _options;
    private readonly RestApiSwitch _switch;
    private readonly ILogger<RestApiServer> _logger;
    private readonly object _limitsLock = new();
    private RestClientLimits? _limits;
    private readonly HashSet<string> _hosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _origins = new(StringComparer.OrdinalIgnoreCase);

    public RestApiServer(RestApiRouter router, RestApiOptions options, ILogger<RestApiServer> logger, RestApiSwitch apiSwitch)
    {
        _router = router;
        _options = options;
        _switch = apiSwitch;
        _logger = logger;
        foreach (var url in options.Urls)
        {
            var uri = new Uri(url);
            AddHost(uri, uri.Host);
            AddHost(uri, "127.0.0.1");
            AddHost(uri, "localhost");
            AddHost(uri, "[::1]");
        }
    }

    internal RestApiServer(RestApiRouter router, RestApiOptions options, ILogger<RestApiServer> logger,
        RestApiSwitch apiSwitch, RestClientLimits limits) : this(router, options, logger, apiSwitch)
    {
        _limits = limits;
    }

    private void AddHost(Uri uri, string host)
    {
        var authority = $"{host}:{uri.Port}";
        _hosts.Add(authority);
        _origins.Add($"{uri.Scheme}://{authority}");
        if (uri.IsDefaultPort)
        {
            _hosts.Add(host);
            _origins.Add($"{uri.Scheme}://{host}");
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (EnvironmentKeyWarning(_options) is { } environmentKey)
            _logger.LogWarning("{Warning}", environmentKey);

        if (_switch.OffByEnvironment)
        {
            _logger.LogInformation("REST API disabled by OPENNETLIMIT_API_DISABLED");
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            if (!_switch.On)
                _logger.LogInformation("REST API is off. onl api on turns it back on");
            try
            {
                await _switch.WhenOnAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            using var listening = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, _switch.WhileOn);
            if (listening.IsCancellationRequested)
                continue;
            ReserveAddresses();
            await ListenAsync(listening.Token);
            ReleaseLimits();
            // One that couldn't start tries again once it's turned off and on.
            try
            {
                await Task.Delay(Timeout.Infinite, listening.Token);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    /// <summary>Answers requests until <paramref name="stoppingToken"/> is cancelled, or until the listener can't start.</summary>
    private async Task ListenAsync(CancellationToken stoppingToken)
    {
        using var listener = new HttpListener();
        try
        {
            foreach (var url in _options.Urls)
                listener.Prefixes.Add(url);
            if (stoppingToken.IsCancellationRequested)
                return;
            listener.Start();
            SetTimeouts(listener);
            _logger.LogInformation("REST API listening on {Urls}", string.Join(", ", _options.Urls));

            using var stopRegistration = stoppingToken.Register(() =>
            {
                try { listener.Stop(); } catch { }
            });

            while (!stoppingToken.IsCancellationRequested)
            {
                HttpListenerContext context;
                try
                {
                    context = await listener.GetContextAsync();
                }
                catch (Exception ex) when (stoppingToken.IsCancellationRequested
                    && (ex is HttpListenerException or ObjectDisposedException))
                {
                    break;
                }

                _ = Task.Run(() => HandleContextAsync(context, stoppingToken), CancellationToken.None);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "REST API server failed to start");
        }
    }

    /// <summary>
    /// Keeps the API's addresses for the service and administrators. Without that any program could
    /// listen on them while the service is stopped, or on a longer path under one while it runs,
    /// and be sent the API key. onl looks for the reservation and sends no key without it.
    /// </summary>
    private void ReserveAddresses()
    {
        foreach (var url in _options.Urls)
        {
            try
            {
                UrlReservations.Reserve(url);
            }
            catch (Win32Exception ex)
            {
                _logger.LogWarning("Couldn't reserve {Url} for the service ({Reason}), so onl won't send the API key there",
                    url, ex.Message);
            }
        }
    }

    /// <summary>
    /// Has Windows drop a connection whose headers or body trickle in. The request stream's
    /// reads don't stop for a cancellation token, so without these one slow sender held a
    /// handler, and its turn, for as long as it liked.
    /// </summary>
    private void SetTimeouts(HttpListener listener)
    {
        try
        {
            listener.TimeoutManager.EntityBody = BodyReadTimeout;
            listener.TimeoutManager.HeaderWait = HeaderWait;
        }
        catch (Exception ex) when (ex is HttpListenerException or PlatformNotSupportedException
            or ArgumentOutOfRangeException or ObjectDisposedException)
        {
            _logger.LogWarning(ex, "Couldn't set the REST API's request timeouts; slow requests are cut off by the service alone");
        }
    }

    internal async Task HandleContextAsync(HttpListenerContext context, CancellationToken ct)
    {
        RestApiResponse result;
        try
        {
            var request = context.Request;
            // The raw header: request.Url and UserHostName fill a missing Host in with the address.
            if (!IsLoopback(request.RemoteEndPoint?.Address) || !IsLoopback(request.LocalEndPoint?.Address)
                || !NamesThisApi(request.Headers["Host"], request.Headers["Origin"]))
            {
                result = Misdirected;
            }
            else
            {
                var head = new RestApiRequest(
                    request.HttpMethod,
                    request.Url?.AbsolutePath ?? "/",
                    request.Url?.Query ?? string.Empty,
                    string.Empty,
                    true,
                    GetApiKey(request));
                result = await HandleAsync(head, () => ReadBodyAsync(request, ct), ct);
            }
        }
        catch (BodyTooLargeException)
        {
            result = RestApiResponse.Error(413, "request body too large", RestApiRouter.JsonOptions);
        }
        catch (BodyReadTimeoutException)
        {
            // The body is still trickling in, or a read of it is still waiting. Dropping the
            // connection ends both; an answer would wait behind the rest of the body.
            try { context.Response.Abort(); } catch { }
            return;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The service is stopping with this request still waiting. Let the caller go now
            // rather than leave it hanging until the listener closes.
            context.Response.Abort();
            return;
        }
        catch (OperationCanceledException ex)
        {
            // Something the request waited on gave up (a lookup's own timeout). That escaped
            // here before, so the request was never answered and the caller hung.
            _logger.LogWarning(ex, "REST API request timed out");
            result = RestApiResponse.Error(504, "timed out", RestApiRouter.JsonOptions);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "REST API request failed");
            result = RestApiResponse.Error(500, "internal server error", RestApiRouter.JsonOptions);
        }

        try
        {
            await WriteResponseAsync(context.Response, result, ct);
        }
        catch (Exception ex) when (ex is HttpListenerException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            // Client disconnected before the response finished writing.
            try { context.Response.Abort(); } catch { }
        }
    }

    /// <summary>
    /// Every program on this PC shares one limit, regardless of its loopback address. A wrong key
    /// spends its try before the body is read. A caller cannot lock out the owner's correct key by
    /// supplying wrong ones, but every answer waits its turn to keep guesses rate limited.
    /// </summary>
    internal async Task<RestApiResponse> HandleAsync(RestApiRequest head, Func<Task<string>> readBody, CancellationToken ct)
    {
        var refused = _router.Authorize(head);
        if (refused is not null && !head.IsLoopback)
            return refused;

        RestClientLimits limits;
        lock (_limitsLock)
        {
            ct.ThrowIfCancellationRequested();
            limits = _limits ??= new RestClientLimits();
        }

        if (refused is { StatusCode: 401 } && !string.IsNullOrWhiteSpace(head.ApiKey) && !limits.TrySpendWrongKey())
        {
            var seconds = (int)Math.Max(1, Math.Ceiling(limits.UntilNextTry.TotalSeconds));
            refused = RestApiResponse.Error(429,
                $"too many wrong api keys, try again in {seconds} seconds", RestApiRouter.JsonOptions)
                with { RetryAfterSeconds = seconds };
        }

        using var turn = await limits.WaitTurnAsync(ct);
        if (turn is null)
            return RestApiResponse.Error(429, "too many requests waiting, wait for some to finish",
                RestApiRouter.JsonOptions) with { RetryAfterSeconds = 1 };
        if (refused is not null)
            return refused;

        // Turns alone let one caller hold a handler for every request in its burst, each waiting
        // on a body sent a byte at a time.
        using var handler = await limits.WaitForHandlerAsync(ct);
        if (handler is null)
            return RestApiResponse.Error(429, "too many requests at once, wait for some to finish",
                RestApiRouter.JsonOptions) with { RetryAfterSeconds = 1 };

        var body = RestApiRouter.CarriesBody(head.Method) ? await readBody() : string.Empty;
        return await _router.HandleAsync(head with { Body = body }, ct);
    }

    /// <summary>The answer to a request for another host: 421 Misdirected Request, with no body.</summary>
    private static readonly RestApiResponse Misdirected = new(421, string.Empty, string.Empty);

    // Windows may deliver requests for any Host at this address. Requiring our own names also
    // prevents a web page whose DNS entry was rebound to loopback from reading local data.
    internal bool NamesThisApi(string? host, string? origin) =>
        host is not null && _hosts.Contains(host) && (origin is null || _origins.Contains(origin));

    /// <summary>
    /// What to warn about when OPENNETLIMIT_API_KEY sits in the service's environment, which every
    /// local user can read from its registry Environment value. That key makes changes over
    /// loopback that the named pipe takes only from administrators. Null when it isn't there.
    /// </summary>
    internal static string? EnvironmentKeyWarning(RestApiOptions options)
    {
        if (options.EnvironmentApiKey is null)
            return null;
        if (options.KeyFromEnvironment)
            return "The REST API key comes from OPENNETLIMIT_API_KEY in the service's Environment value "
                + @"(HKLM\SYSTEM\CurrentControlSet\Services\OpenNetLimit), which every local user can read, and the key makes "
                + "changes that otherwise need an administrator. Run `onl api-key set` in an Administrator terminal to keep it "
                + "where only the service can read it, then remove the variable and restart the service.";
        return "OPENNETLIMIT_API_KEY is still in the service's Environment value "
            + @"(HKLM\SYSTEM\CurrentControlSet\Services\OpenNetLimit), where every local user can read it. The service "
            + "uses the key saved with `onl api-key set` and ignores this one, so remove the variable.";
    }

    private void ReleaseLimits()
    {
        lock (_limitsLock)
        {
            _limits?.Dispose();
            _limits = null;
        }
    }

    private static async Task<string> ReadBodyAsync(HttpListenerRequest request, CancellationToken ct)
    {
        if (!request.HasEntityBody)
            return string.Empty;

        if (request.ContentLength64 > MaxBodyBytes)
            throw new BodyTooLargeException();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(BodyReadTimeout);

        int initialCapacity = request.ContentLength64 is > 0 and <= MaxBodyBytes
            ? (int)request.ContentLength64
            : 4096;
        using var ms = new MemoryStream(initialCapacity);
        var chunk = ArrayPool<byte>.Shared.Rent(16 * 1024);
        // A read given up on may still write into the chunk later, so it never goes back to the pool.
        bool abandoned = false;
        try
        {
            long totalRead = 0;
            while (true)
            {
                int bytesRead;
                // The request stream checks the token only before a read starts, so a sender
                // that went quiet mid-body held this read forever. WaitAsync stops waiting.
                var read = request.InputStream.ReadAsync(chunk.AsMemory(0, chunk.Length), timeoutCts.Token).AsTask();
                try
                {
                    bytesRead = await read.WaitAsync(timeoutCts.Token);
                }
                catch (OperationCanceledException) when (!read.IsCompleted)
                {
                    abandoned = true;
                    // Its failure, once the connection drops, is seen here instead of going unobserved.
                    _ = read.ContinueWith(static t => { _ = t.Exception; }, CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                    if (ct.IsCancellationRequested)
                        throw;
                    throw new BodyReadTimeoutException();
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new BodyReadTimeoutException();
                }

                if (bytesRead == 0)
                    break;

                totalRead += bytesRead;
                if (totalRead > MaxBodyBytes)
                    throw new BodyTooLargeException();

                ms.Write(chunk, 0, bytesRead);
            }
        }
        finally
        {
            if (!abandoned)
                ArrayPool<byte>.Shared.Return(chunk);
        }

        var encoding = request.ContentEncoding ?? Encoding.UTF8;
        return encoding.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static async Task WriteResponseAsync(HttpListenerResponse response, RestApiResponse result, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(result.Body);
        response.StatusCode = result.StatusCode;
        response.ContentType = result.ContentType;
        response.ContentEncoding = Encoding.UTF8;
        response.ContentLength64 = bytes.Length;
        if (result.RetryAfterSeconds is int retryAfter)
            response.AddHeader("Retry-After", retryAfter.ToString(CultureInfo.InvariantCulture));
        await response.OutputStream.WriteAsync(bytes, ct);
        response.Close();
    }

    internal static bool IsLoopback(IPAddress? address) =>
        address is not null && IPAddress.IsLoopback(address);

    private static string? GetApiKey(HttpListenerRequest request)
    {
        var header = request.Headers["X-OpenNetLimit-Key"];
        if (!string.IsNullOrWhiteSpace(header))
            return header;

        var authorization = request.Headers["Authorization"];
        const string bearer = "Bearer ";
        if (authorization?.StartsWith(bearer, StringComparison.OrdinalIgnoreCase) == true)
            return authorization[bearer.Length..];

        return null;
    }

    public override void Dispose()
    {
        base.Dispose();
        ReleaseLimits();
    }

    private sealed class BodyTooLargeException : Exception;
    private sealed class BodyReadTimeoutException : Exception;
}
