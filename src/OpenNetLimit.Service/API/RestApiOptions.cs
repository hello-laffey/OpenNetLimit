using System.Net;
using OpenNetLimit.Core;

namespace OpenNetLimit.Service.API;

public sealed class RestApiOptions
{
    public const string DefaultUrl = "http://127.0.0.1:47719/";

    public bool OffByEnvironment { get; private init; }
    public IReadOnlyList<string> Urls { get; private init; } = [DefaultUrl];

    /// <summary>
    /// The key in use. <c>onl api-key</c> changes it while the service runs, so the API reads it
    /// on every request.
    /// </summary>
    public string? ApiKey
    {
        get => _key.Key;
        init => _key = new KeyInUse(value, FromEnvironment: false);
    }

    /// <summary>
    /// The key in the service's environment (OPENNETLIMIT_API_KEY, from its registry Environment
    /// value or a system variable), which every local user can read. Used only when none is saved.
    /// </summary>
    public string? EnvironmentApiKey { get; init; }

    /// <summary>Whether the key in use is <see cref="EnvironmentApiKey"/>, since none is saved.</summary>
    public bool KeyFromEnvironment => _key.FromEnvironment;

    public bool HasApiKey => !string.IsNullOrWhiteSpace(ApiKey);

    private volatile KeyInUse _key = new(null, FromEnvironment: false);

    private sealed record KeyInUse(string? Key, bool FromEnvironment);

    /// <summary>Puts a key just saved with <c>onl api-key set</c> in use.</summary>
    internal void UseSavedKey(string key) => _key = new KeyInUse(key, FromEnvironment: false);

    /// <summary>
    /// Goes back to the key the service would start with once the saved one is gone: the one in
    /// its environment, or none.
    /// </summary>
    internal void ForgetSavedKey() => _key = new KeyInUse(EnvironmentApiKey, EnvironmentApiKey is not null);

    public static RestApiOptions FromEnvironment() =>
        Create(
            Environment.GetEnvironmentVariable("OPENNETLIMIT_API_URLS"),
            savedKey: ProtectedKeyStore.LoadKey(),
            environmentKey: Environment.GetEnvironmentVariable("OPENNETLIMIT_API_KEY"),
            disabled: EnvHelper.IsEnabled(Environment.GetEnvironmentVariable("OPENNETLIMIT_API_DISABLED")));

    /// <summary>
    /// A key saved with <c>onl api-key set</c> wins over one in the service's environment, so the
    /// key an administrator set last is the one in use, and the readable one can be retired.
    /// </summary>
    public static RestApiOptions Create(string? rawUrls, string? savedKey, string? environmentKey = null, bool disabled = false)
    {
        if (string.IsNullOrWhiteSpace(savedKey))
            savedKey = null;
        if (string.IsNullOrWhiteSpace(environmentKey))
            environmentKey = null;
        var apiKey = savedKey ?? environmentKey;

        return new RestApiOptions
        {
            OffByEnvironment = disabled,
            Urls = ParseUrls(rawUrls),
            EnvironmentApiKey = environmentKey,
            _key = new KeyInUse(apiKey, FromEnvironment: savedKey is null && environmentKey is not null)
        };
    }

    private static IReadOnlyList<string> ParseUrls(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return [DefaultUrl];

        var urls = new List<string>();
        foreach (var prefix in raw.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Uri.TryCreate(prefix, UriKind.Absolute, out var uri)
                || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0
                || uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.Port == 0)
                continue;

            if (!uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                && !(IPAddress.TryParse(uri.Host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address)))
                continue;

            // Pass the same canonical host we checked to HTTP.sys, never a raw wildcard or alias.
            var url = uri.AbsoluteUri;
            if (!url.EndsWith('/'))
                url += "/";
            if (!urls.Contains(url, StringComparer.OrdinalIgnoreCase))
                urls.Add(url);
        }
        return urls.Count == 0 ? [DefaultUrl] : urls;
    }
}
