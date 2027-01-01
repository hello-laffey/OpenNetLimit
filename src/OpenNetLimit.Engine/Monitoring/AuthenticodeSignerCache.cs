using System.Collections.Concurrent;
using System.Security.Cryptography.X509Certificates;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Core.Security;

namespace OpenNetLimit.Engine.Monitoring;

/// <summary>
/// Caches verified Windows Authenticode publisher names (via <c>WinVerifyTrust</c> + X.509 signer
/// subject SimpleName). <see cref="GetCachedPublisher"/> performs a pure in-memory lookup with
/// zero disk I/O on the packet loop and warms misses asynchronously in the background;
/// <see cref="GetVerifiedPublisher"/> validates file size and modification timestamp synchronously
/// for out-of-band callers.
/// </summary>
public sealed class AuthenticodeSignerCache
{
    private const int MaxCacheEntries = 2048;
    private const int EvictBatchSize = 512;
    private const int MaxConcurrentVerifications = 32;
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(5);

    private readonly Func<string, VerifiedSigner?> _verifyFile;
    private readonly Func<DateTime> _utcNow;
    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _inFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _evictLock = new();
    private long _generation;

    /// <summary>
    /// Raised when verification discovers a signed publisher for an uncached path or detects a
    /// publisher change on an existing cached path, so callers can re-reconcile publisher rules.
    /// </summary>
    public event Action<string, string?>? PublisherVerified;

    private readonly record struct CacheEntry(VerifiedSigner? Signer, long Length, long LastWriteUtcTicks, DateTime CheckedAtUtc, long Generation);

    public AuthenticodeSignerCache()
    {
        _verifyFile = VerifyWindowsAuthenticodePublisher;
        _utcNow = () => DateTime.UtcNow;
    }

    internal AuthenticodeSignerCache(Func<string, string?> verifyFile, Func<DateTime>? utcNow = null)
    {
        _verifyFile = path => verifyFile(path) is { } name ? new VerifiedSigner(name, null) : null;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    /// <summary>
    /// Non-blocking, zero-disk-I/O cache lookup for the hot packet loop. On cache miss or TTL
    /// expiry, schedules a deduplicated background verification and returns the cached publisher
    /// (or <c>null</c> until verified, failing closed for publisher-constrained rules).
    /// </summary>
    public string? GetCachedPublisher(string? processPath) => GetCachedSigner(processPath)?.Name;

    public VerifiedSigner? GetCachedSigner(string? processPath)
    {
        if (!TryNormalizeLocalPath(processPath, out var path))
            return null;

        var now = _utcNow();
        if (_cache.TryGetValue(path, out var entry))
        {
            if (now - entry.CheckedAtUtc >= CacheTtl)
                ScheduleBackgroundVerify(path);
            return entry.Signer;
        }

        ScheduleBackgroundVerify(path);
        return null;
    }

    /// <summary>
    /// Whether the file's signature is still to be checked: <see cref="GetCachedPublisher"/> has
    /// no publisher for it because nobody has looked, not because it has none.
    /// </summary>
    public bool IsUnchecked(string? processPath) =>
        TryNormalizeLocalPath(processPath, out var path) && !_cache.ContainsKey(path);

    /// <summary>
    /// Synchronously verifies (with file size &amp; last-write-time cache invalidation) and returns
    /// the verified Authenticode publisher name, or <c>null</c> if unsigned, untrusted, unreadable,
    /// or on a non-local/network path. Intended for background workers and tests, not packet threads.
    /// </summary>
    public string? GetVerifiedPublisher(string? processPath) => GetVerifiedSigner(processPath)?.Name;

    public VerifiedSigner? GetVerifiedSigner(string? processPath)
    {
        if (!TryNormalizeLocalPath(processPath, out var path))
            return null;

        var now = _utcNow();
        var gen = Interlocked.Increment(ref _generation);
        if (!TryValidateLocalFile(path, out var safePath, out var length, out var lastWriteTicks))
        {
            // Cache negative validation result so stale positive publishers expire and rejected paths
            // don't churn background tasks; a later valid file has length >= 0 and bypasses this entry.
            Store(path, new CacheEntry(null, -1, -1, now, gen));
            return null;
        }

        if (_cache.TryGetValue(path, out var cached)
            && cached.Length == length
            && cached.LastWriteUtcTicks == lastWriteTicks
            && now - cached.CheckedAtUtc < CacheTtl)
        {
            return cached.Signer;
        }

        VerifiedSigner? publisher;
        try
        {
            publisher = _verifyFile(safePath);
        }
        catch
        {
            publisher = null;
        }

        Store(path, new CacheEntry(publisher, length, lastWriteTicks, now, gen));
        return publisher;
    }

    private void ScheduleBackgroundVerify(string path)
    {
        if (_inFlight.Count >= MaxConcurrentVerifications || !_inFlight.TryAdd(path, 0))
            return;

        _ = Task.Run(() =>
        {
            try
            {
                _ = GetVerifiedPublisher(path);
            }
            finally
            {
                _inFlight.TryRemove(path, out _);
            }
        });
    }

    private void Store(string path, CacheEntry entry)
    {
        if (_cache.Count >= MaxCacheEntries && Monitor.TryEnter(_evictLock))
        {
            try
            {
                if (_cache.Count >= MaxCacheEntries)
                {
                    foreach (var oldest in _cache.OrderBy(kv => kv.Value.CheckedAtUtc).Take(EvictBatchSize).Select(kv => kv.Key).ToList())
                        _cache.TryRemove(oldest, out _);
                }
            }
            finally
            {
                Monitor.Exit(_evictLock);
            }
        }
        bool hadPrevious = _cache.TryGetValue(path, out var previous);
        var stored = _cache.AddOrUpdate(
            path,
            entry,
            (_, existing) => entry.Generation > existing.Generation ? entry : existing);

        if (stored.Generation == entry.Generation)
        {
            bool changed = !hadPrevious
                ? entry.Signer is not null
                : !string.Equals(previous.Signer?.Name, entry.Signer?.Name, StringComparison.OrdinalIgnoreCase);
            if (changed)
            {
                try { PublisherVerified?.Invoke(path, entry.Signer?.Name); }
                catch { /* Subscribers must not break signer verification. */ }
            }
        }
    }

    private static bool TryNormalizeLocalPath(string? processPath, out string trimmed)
    {
        trimmed = string.Empty;
        if (string.IsNullOrWhiteSpace(processPath))
            return false;

        var candidate = processPath.Trim();
        if (!LocalDrivePathValidator.HasLocalDrivePrefix(candidate))
            return false;

        trimmed = candidate;
        return true;
    }

    private static bool TryValidateLocalFile(string path, out string safePath, out long length, out long lastWriteTicks)
    {
        safePath = string.Empty;
        length = 0;
        lastWriteTicks = 0;
        try
        {
            if (!LocalDrivePathValidator.TryResolveLocalFile(
                    path,
                    out var resolved,
                    out _,
                    out _,
                    allowNonLinkReparsePoints: false,
                    maxHops: LocalDrivePathValidator.DefaultMaxHops))
            {
                return false;
            }

            var info = new FileInfo(resolved);
            if (!info.Exists)
                return false;

            safePath = resolved;
            length = info.Length;
            lastWriteTicks = info.LastWriteTimeUtc.Ticks;
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static VerifiedSigner? VerifyWindowsAuthenticodePublisher(string filePath)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        if (Authenticode.VerifyEmbedded(filePath) != 0)
            return null;

        try
        {
#pragma warning disable SYSLIB0057
            using var cert = X509Certificate.CreateFromSignedFile(filePath);
#pragma warning restore SYSLIB0057
            using var cert2 = new X509Certificate2(cert);
            var publisher = cert2.GetNameInfo(X509NameType.SimpleName, forIssuer: false);
            if (string.IsNullOrWhiteSpace(publisher))
                return null;
            return new VerifiedSigner(publisher.Trim(), OrganizationOf(cert2.SubjectName));
        }
        catch
        {
            return null;
        }
    }

    private static string? OrganizationOf(X500DistinguishedName subject)
    {
        try
        {
            // Read O from the encoded subject. An organization can itself contain commas.
            var organization = subject.EnumerateRelativeDistinguishedNames()
                .FirstOrDefault(rdn => !rdn.HasMultipleElements && rdn.GetSingleElementType().Value == "2.5.4.10")
                ?.GetSingleElementValue()?.Trim();
            return string.IsNullOrEmpty(organization) ? null : organization;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            // An unreadable organization doesn't invalidate the verified publisher name.
            return null;
        }
    }

}
