using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using OpenNetLimit.Service.API;
using Xunit;

namespace OpenNetLimit.Tests;

public class RestApiServerTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private long _nowMs;

    private readonly RestApiSwitch _switch = new(
        Path.Combine(Path.GetTempPath(), $"onl-api-{Guid.NewGuid():N}", "api-on"), false, _ => true);
    private RestClientLimits _limits = null!;

    private static (OpenNetLimit.Engine.Rules.RuleEngine Rules, RestApiRouter Router, RestApiOptions Options) CreateRouter()
    {
        var (_, rules, router) = RestApiRouterTests.CreateRouter(apiKey: "secret");
        return (rules, router, new RestApiOptions { ApiKey = "secret" });
    }

    private (OpenNetLimit.Engine.Rules.RuleEngine Rules, RestApiServer Server) CreateServer()
    {
        var (rules, router, options) = CreateRouter();
        _limits = new RestClientLimits(() => _nowMs, autoReplenishment: false);
        return (rules, new RestApiServer(router, options, NullLogger<RestApiServer>.Instance, _switch, _limits));
    }

    private static Task<RestApiResponse> Send(RestApiServer server, string method, string path,
        string body = "", string? key = "secret", string client = "127.0.0.1", Func<Task<string>>? readBody = null) =>
        server.HandleAsync(
            new RestApiRequest(method, path, string.Empty, string.Empty, IPAddress.IsLoopback(IPAddress.Parse(client)), key),
            readBody ?? (() => Task.FromResult(body)), CancellationToken.None);

    private static Task<RestApiResponse> AddRule(RestApiServer server, int n, string? key = "secret",
        string client = "127.0.0.1", Func<Task<string>>? readBody = null) =>
        Send(server, "POST", "/api/v1/rules", $$"""{"processName":"app{{n}}"}""", key, client, readBody);

    private static Task<RestApiResponse> ReadStatus(RestApiServer server, string? key = null, string client = "127.0.0.1") =>
        Send(server, "GET", "/api/v1/status", key: key, client: client);

    private const string AnotherPC = "192.168.1.20";

    [Fact]
    public async Task FiftyRuleAddsInARow_AreAllTaken()
    {
        var (rules, router, options) = CreateRouter();
        using var server = new RestApiServer(router, options, NullLogger<RestApiServer>.Instance, _switch);

        for (int i = 0; i < 50; i++)
            Assert.Equal(201, (await AddRule(server, i)).StatusCode);

        Assert.Equal(50, rules.GetAllRules().Count);
    }

    [Fact]
    public async Task TheServiceRefillsOnItsOwn_SoRequestsPastTheBurstAllGetThrough()
    {
        var (_, router, options) = CreateRouter();
        using var server = new RestApiServer(router, options, NullLogger<RestApiServer>.Instance, _switch);

        // At 50 a second, the 20 past the burst take about 0.4 seconds.
        var reads = Enumerable.Range(0, RestClientLimits.RequestBurst + 20).Select(_ => ReadStatus(server)).ToList();

        var answers = await Task.WhenAll(reads).WaitAsync(Timeout);
        Assert.All(answers, a => Assert.Equal(200, a.StatusCode));
    }

    [Fact]
    public async Task ARequestPastTheBurst_WaitsForItsTurn_InsteadOfBeingRefused()
    {
        var (_, server) = CreateServer();
        for (int i = 0; i < RestClientLimits.RequestBurst; i++)
            Assert.Equal(200, (await ReadStatus(server)).StatusCode);

        var waiting = ReadStatus(server);
        Assert.False(waiting.IsCompleted);
        // A refill adds only what the time since the last one is worth.
        await Task.Delay(250);
        _limits.RefillRequests();

        Assert.Equal(200, (await waiting.WaitAsync(Timeout)).StatusCode);
    }

    [Fact]
    public async Task ARequestPastTheWaitingLine_IsRefused()
    {
        var (_, server) = CreateServer();
        for (int i = 0; i < RestClientLimits.RequestBurst; i++)
            await ReadStatus(server);
        var waiting = Enumerable.Range(0, RestClientLimits.RequestsWaiting).Select(_ => ReadStatus(server)).ToList();

        var refused = await ReadStatus(server).WaitAsync(Timeout);

        Assert.Equal(429, refused.StatusCode);
        Assert.Contains("waiting", refused.Body);
        Assert.Equal(1, refused.RetryAfterSeconds);
        Assert.DoesNotContain(waiting, w => w.IsCompleted);
    }

    [Fact]
    public async Task OneCallersSlowBodies_HoldOnlySixteenHandlers_AndTheNextWaitsForOne()
    {
        var (rules, server) = CreateServer();
        var slowBodies = Enumerable.Range(0, RestClientLimits.HandlersAtOnce)
            .Select(_ => new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously)).ToList();
        var slow = slowBodies.Select((body, i) => AddRule(server, i, readBody: () => body.Task)).ToList();
        bool read = false;

        var next = AddRule(server, 100, readBody: () =>
        {
            read = true;
            return Task.FromResult("""{"processName":"next"}""");
        });

        Assert.False(next.IsCompleted);
        Assert.False(read);
        slowBodies[0].SetResult("""{"processName":"slow"}""");
        Assert.Equal(201, (await next.WaitAsync(Timeout)).StatusCode);
        Assert.Equal(201, (await slow[0].WaitAsync(Timeout)).StatusCode);
        Assert.Equal(["next", "slow"], rules.GetAllRules().Select(r => r.ProcessName).Order());
        Assert.DoesNotContain(slow.Skip(1), s => s.IsCompleted);
    }

    [Fact]
    public async Task NonLoopbackRequestsAreRejectedBeforeReadingBodiesOrUsingLocalCapacity()
    {
        var (rules, server) = CreateServer();
        for (int i = 0; i < RestClientLimits.RequestBurst; i++)
        {
            var refused = await AddRule(server, i, client: AnotherPC, readBody: () => throw new InvalidOperationException());
            Assert.Equal(403, refused.StatusCode);
        }
        Assert.Equal(403, (await ReadStatus(server, key: "secret", client: AnotherPC)).StatusCode);
        Assert.Equal(201, (await AddRule(server, 0).WaitAsync(Timeout)).StatusCode);
        Assert.Equal("app0", Assert.Single(rules.GetAllRules()).ProcessName);
    }

    [Fact]
    public async Task ARequestPastTheLineForAHandler_IsRefused()
    {
        var (_, server) = CreateServer();
        var neverSent = new TaskCompletionSource<string>();
        var held = Enumerable.Range(0, RestClientLimits.HandlersAtOnce)
            .Select(i => AddRule(server, i, readBody: () => neverSent.Task)).ToList();
        var waiting = new List<Task<RestApiResponse>>();
        for (int i = 0; i < RestClientLimits.RequestsWaiting; i++)
        {
            // The burst runs out partway, so a refill (worth the real time since the last one) lets the rest in.
            if (i == RestClientLimits.RequestBurst - RestClientLimits.HandlersAtOnce)
            {
                await Task.Delay(600);
                _limits.RefillRequests();
            }
            waiting.Add(ReadStatus(server));
        }

        var refused = await ReadStatus(server).WaitAsync(Timeout);

        Assert.Equal(429, refused.StatusCode);
        Assert.Contains("at once", refused.Body);
        Assert.Equal(1, refused.RetryAfterSeconds);
        Assert.DoesNotContain(held.Concat(waiting), w => w.IsCompleted);
    }

    [Fact]
    public async Task AChangesBody_IsReadOnlyOnceItHasItsTurn()
    {
        var (rules, server) = CreateServer();
        for (int i = 0; i < RestClientLimits.RequestBurst; i++)
            await ReadStatus(server);
        bool read = false;

        var add = AddRule(server, 1, readBody: () =>
        {
            read = true;
            return Task.FromResult("""{"processName":"late"}""");
        });
        bool readBeforeItsTurn = read;
        await Task.Delay(250);
        _limits.RefillRequests();

        Assert.Equal(201, (await add.WaitAsync(Timeout)).StatusCode);
        Assert.False(readBeforeItsTurn);
        Assert.Equal("late", Assert.Single(rules.GetAllRules()).ProcessName);
    }

    [Fact]
    public async Task AReadsBody_IsNeverWaitedFor()
    {
        var (_, server) = CreateServer();
        var neverSent = new TaskCompletionSource<string>();

        var read = Send(server, "GET", "/api/v1/status", key: null, readBody: () => neverSent.Task);

        Assert.Equal(200, (await read.WaitAsync(Timeout)).StatusCode);
    }

    [Fact]
    public async Task LoopbackAddressesShareOneWrongKeyBudget_AndRegainATryAfterTheRefill()
    {
        var (_, server) = CreateServer();
        for (int i = 0; i < RestClientLimits.WrongKeyBurst; i++)
            Assert.Equal(401, (await AddRule(server, i, key: "guess")).StatusCode);

        var shutOut = await AddRule(server, 100, key: "guess", client: "::1");
        Assert.Equal(429, shutOut.StatusCode);
        Assert.Contains("wrong api keys", shutOut.Body);
        Assert.Equal(6, shutOut.RetryAfterSeconds);
        _nowMs += (long)RestClientLimits.WrongKeyRefill.TotalMilliseconds;
        Assert.Equal(401, (await AddRule(server, 101, key: "guess", client: "127.0.0.2")).StatusCode);
    }

    [Fact]
    public async Task AHundredWrongKeysOnThisPC_DontKeepTheRightOneOut()
    {
        // Every program here counts as one client, so any of them could keep the owner's key from
        // working by sending wrong ones. Refilled as the service does it, 50 requests a second.
        var (rules, router, options) = CreateRouter();
        using var server = new RestApiServer(router, options, NullLogger<RestApiServer>.Instance,
            _switch, new RestClientLimits(() => _nowMs, autoReplenishment: true));
        for (int i = 0; i < 100; i++)
        {
            var guess = await AddRule(server, i, key: "guess").WaitAsync(Timeout);
            Assert.Equal(i < RestClientLimits.WrongKeyBurst ? 401 : 429, guess.StatusCode);
        }

        var add = await AddRule(server, 100).WaitAsync(Timeout);
        var read = await ReadStatus(server, key: "secret").WaitAsync(Timeout);
        var guessAfter = await AddRule(server, 101, key: "guess").WaitAsync(Timeout);

        Assert.Equal(201, add.StatusCode);
        Assert.Equal(200, read.StatusCode);
        Assert.Equal("app100", Assert.Single(rules.GetAllRules()).ProcessName);
        Assert.Equal(429, guessAfter.StatusCode);
        Assert.Contains("wrong api keys", guessAfter.Body);
        Assert.Equal(6, guessAfter.RetryAfterSeconds);
    }

    [Fact]
    public async Task GuessesOnThisPC_AreAnsweredNoFasterThanAnyRequest_RightOrWrong()
    {
        // The right key gets through while wrong ones are refused, so the answer says which it was.
        // Only as many answers go out as there are turns, and both kinds wait in the same line.
        var (_, server) = CreateServer();
        for (int i = 0; i < RestClientLimits.RequestBurst; i++)
            await AddRule(server, i, key: "guess");

        var wrong = AddRule(server, 100, key: "guess");
        var right = AddRule(server, 101);
        await Task.Delay(100);
        Assert.False(wrong.IsCompleted);
        Assert.False(right.IsCompleted);

        await Task.Delay(150);
        _limits.RefillRequests();
        Assert.Equal(429, (await wrong.WaitAsync(Timeout)).StatusCode);
        Assert.Equal(201, (await right.WaitAsync(Timeout)).StatusCode);
    }

    [Fact]
    public async Task GuessesPastTheWaitingLineOnThisPC_AreRefusedWithoutSayingWhichWasRight()
    {
        var (_, server) = CreateServer();
        for (int i = 0; i < RestClientLimits.RequestBurst; i++)
            await AddRule(server, i, key: "guess");
        _ = Enumerable.Range(0, RestClientLimits.RequestsWaiting).Select(i => AddRule(server, i, key: "guess")).ToList();

        var wrong = await AddRule(server, 100, key: "guess").WaitAsync(Timeout);
        var right = await AddRule(server, 101).WaitAsync(Timeout);

        Assert.Equal(429, wrong.StatusCode);
        Assert.Contains("waiting", wrong.Body);
        Assert.Equal(wrong, right);
    }

    [Fact]
    public async Task WrongKeysSentAllAtOnceWithTheirBodiesHeldBack_StillGetOnlyTen()
    {
        var (_, server) = CreateServer();
        var neverSent = new TaskCompletionSource<string>();
        bool anyBodyRead = false;

        var guesses = Enumerable.Range(0, 2 * RestClientLimits.WrongKeyBurst)
            .Select(i => AddRule(server, i, key: $"guess{i}", readBody: () =>
            {
                anyBodyRead = true;
                return neverSent.Task;
            }))
            .ToList();
        var answers = await Task.WhenAll(guesses).WaitAsync(Timeout);

        Assert.Equal(RestClientLimits.WrongKeyBurst, answers.Count(a => a.StatusCode == 401));
        Assert.Equal(RestClientLimits.WrongKeyBurst, answers.Count(a => a.StatusCode == 429));
        Assert.False(anyBodyRead);
    }

    [Fact]
    public async Task AClientQuietForAWhile_StillHasOnlyTenTries()
    {
        var (_, server) = CreateServer();
        Assert.Equal(201, (await AddRule(server, 0)).StatusCode);
        _nowMs += (long)TimeSpan.FromMinutes(10).TotalMilliseconds;

        for (int i = 0; i < RestClientLimits.WrongKeyBurst; i++)
            Assert.Equal(401, (await AddRule(server, i, key: "guess")).StatusCode);
        Assert.Equal(429, (await AddRule(server, 0, key: "guess")).StatusCode);
    }

    [Fact]
    public async Task RightKeys_LeaveTheWrongKeyBudgetAlone()
    {
        var (_, server) = CreateServer();
        for (int i = 0; i < 30; i++)
            Assert.Equal(201, (await AddRule(server, i)).StatusCode);

        for (int i = 0; i < RestClientLimits.WrongKeyBurst; i++)
            Assert.Equal(401, (await AddRule(server, i, key: "guess")).StatusCode);
        Assert.Equal(429, (await AddRule(server, 0, key: "guess")).StatusCode);
    }

    [Fact]
    public async Task MissingKeysDontCostATry()
    {
        var (_, server) = CreateServer();
        for (int i = 0; i < 3 * RestClientLimits.WrongKeyBurst; i++)
            Assert.Equal(401, (await AddRule(server, i, key: null)).StatusCode);

        Assert.Equal(401, (await AddRule(server, 0, key: "guess")).StatusCode);
        Assert.Equal(201, (await AddRule(server, 0)).StatusCode);
    }

    [Fact]
    public async Task AClientShutOutForWrongKeys_CanStillReadWithoutOne()
    {
        var (_, server) = CreateServer();
        for (int i = 0; i < RestClientLimits.WrongKeyBurst; i++)
            await AddRule(server, i, key: "guess");

        Assert.Equal(200, (await ReadStatus(server)).StatusCode);
    }

    [Fact]
    public void AnIPv6LoopbackPrefix_IsKept()
    {
        var options = RestApiOptions.Create("http://[::1]:47719/", savedKey: null);

        Assert.Equal(["http://[::1]:47719/"], options.Urls);
    }

    [Theory]
    // Each loopback name, with the port the API listens on.
    [InlineData("http://127.0.0.1:47719/", "127.0.0.1:47719", null, true)]
    [InlineData("http://127.0.0.1:47719/", "localhost:47719", null, true)]
    [InlineData("http://127.0.0.1:47719/", "LocalHost:47719", null, true)]
    [InlineData("http://127.0.0.1:47719/", "[::1]:47719", null, true)]
    [InlineData("http://127.0.0.1:47719/", "127.0.0.1:47719", "http://127.0.0.1:47719", true)]
    [InlineData("http://127.0.0.1:47719/", "127.0.0.1:47719", "http://localhost:47719", true)]
    // A name pointed at 127.0.0.1, a missing Host, another port, a page on another site.
    [InlineData("http://127.0.0.1:47719/", "rebound.example:47719", null, false)]
    [InlineData("http://127.0.0.1:47719/", "rebound.example:47719", "http://rebound.example:47719", false)]
    [InlineData("http://127.0.0.1:47719/", null, null, false)]
    [InlineData("http://127.0.0.1:47719/", "", null, false)]
    [InlineData("http://127.0.0.1:47719/", "127.0.0.1:8080", null, false)]
    [InlineData("http://127.0.0.1:47719/", "127.0.0.1", null, false)]
    [InlineData("http://127.0.0.1:47719/", "127.0.0.1:47719", "https://site.example", false)]
    [InlineData("http://127.0.0.1:47719/", "127.0.0.1:47719", "null", false)]
    [InlineData("https://localhost/", "localhost", "https://localhost", true)]
    [InlineData("https://localhost/", "localhost:443", "https://localhost", true)]
    [InlineData("http://127.0.0.2:47719/", "127.0.0.2:47719", null, true)]
    [InlineData("https://my-pc/", "my-pc", null, false)]
    [InlineData("https://+:47720/", "my-pc:47720", null, false)]
    [InlineData("https://+:47720/", "127.0.0.1:47720", null, false)]
    public void NamesThisApi_TakesOnlyItsOwnHostsAndOrigins(string urls, string? host, string? origin, bool named)
    {
        var (_, router, _) = CreateRouter();
        var options = RestApiOptions.Create(urls, savedKey: "secret");
        using var server = new RestApiServer(router, options, NullLogger<RestApiServer>.Instance, _switch);
        Assert.Equal(named, server.NamesThisApi(host, origin));
    }

    [Fact]
    public async Task ARequestForAnotherHost_Gets421WithNoBody_BeforeTheKeyOrTheRoute()
    {
        int port;
        using (var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        var prefix = $"http://127.0.0.1:{port}/";
        var (rules, router, _) = CreateRouter();
        var options = RestApiOptions.Create(prefix, savedKey: "secret");
        using var server = new RestApiServer(router, options, NullLogger<RestApiServer>.Instance, _switch);
        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();

        async Task<string> SendRaw(string head, string body = "")
        {
            var serving = Task.Run(async () => await server.HandleContextAsync(await listener.GetContextAsync(), CancellationToken.None));
            using var tcp = new System.Net.Sockets.TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, port);
            using var stream = tcp.GetStream();
            await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(head + "\r\n\r\n" + body));
            using var reader = new StreamReader(stream);
            var reply = await reader.ReadToEndAsync().WaitAsync(Timeout);
            await serving.WaitAsync(Timeout);
            return reply;
        }

        const string Rule = """{"processName":"app"}""";
        var rebound = await SendRaw($"POST /api/v1/rules HTTP/1.1\r\nHost: rebound.example:{port}\r\nX-OpenNetLimit-Key: secret\r\n"
            + $"Content-Type: application/json\r\nContent-Length: {Rule.Length}\r\nConnection: close", Rule);
        var noHost = await SendRaw("GET /api/v1/status HTTP/1.0");
        var fromAPage = await SendRaw($"GET /api/v1/status HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nOrigin: https://site.example\r\nConnection: close");
        var own = await SendRaw($"GET /api/v1/status HTTP/1.1\r\nHost: localhost:{port}\r\nConnection: close");

        foreach (var refused in new[] { rebound, noHost, fromAPage })
        {
            Assert.Matches(@"^HTTP/1\.[01] 421 ", refused);
            Assert.EndsWith("\r\n\r\n", refused);
        }
        Assert.Empty(rules.GetAllRules());
        Assert.Matches(@"^HTTP/1\.[01] 200 ", own);
    }

    [Fact]
    public void IsLoopback_FailsClosedWhenRemoteAddressIsNull()
    {
        Assert.False(RestApiServer.IsLoopback((IPAddress?)null));
        Assert.True(RestApiServer.IsLoopback(IPAddress.Loopback));
        Assert.True(RestApiServer.IsLoopback(IPAddress.IPv6Loopback));
        Assert.False(RestApiServer.IsLoopback(IPAddress.Parse("192.168.1.10")));
    }
}
