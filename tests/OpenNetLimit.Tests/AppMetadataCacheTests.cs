using OpenNetLimit.UI.Services;
using Xunit;

namespace OpenNetLimit.Tests;

public sealed class AppMetadataCacheTests
{
    [Fact]
    public async Task ABlockedReaderSharesPendingReadsAndDoesNotCacheTheOverflowFallback()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var cache = new AppMetadataCache<string>(2, path =>
        {
            if (path == "first.exe")
            {
                started.SetResult();
                if (!release.Wait(TimeSpan.FromSeconds(20)))
                    return null;
            }
            return Path.GetFileNameWithoutExtension(path);
        });

        var first = cache.Of("first.exe");
        Task<string?> second;
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            second = cache.Of("second.exe");
            Assert.Same(first, cache.Of("FIRST.exe"));
            Assert.Same(second, cache.Of("SECOND.exe"));
            Assert.False(second.IsCompleted);
            Assert.Null(await cache.Of("third.exe").WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            release.Set();
        }

        Assert.Equal("first", await first);
        Assert.Equal("second", await second);
        Assert.Equal("third", await cache.Of("third.exe"));
    }

    [Fact]
    public async Task AHotPathSurvivesChurnButDoesNotKeepAnOldNameForever()
    {
        long now = 0;
        var name = "Original";
        var cache = new AppMetadataCache<string>(2, _ => name, () => now);
        Assert.Equal("Original", await cache.Of("hot.exe"));
        Assert.Equal("Original", await cache.Of("cold.exe"));
        name = "Updated";
        Assert.Equal("Original", await cache.Of("HOT.exe"));
        Assert.Equal("Updated", await cache.Of("another.exe"));
        Assert.Equal("Original", await cache.Of("hot.exe"));
        Assert.Equal("Updated", await cache.Of("cold.exe"));

        now += (long)TimeSpan.FromHours(1).TotalMilliseconds;
        Assert.Equal("Updated", await cache.Of("hot.exe"));
    }

    [Fact]
    public async Task AFailedReadIsReusedBrieflyAndRetriedBeforeSuccessfulReads()
    {
        long now = 0;
        string? installed = null;
        var cache = new AppMetadataCache<string>(2, path => path == "missing.exe" ? installed : "Existing", () => now);
        var existing = cache.Of("existing.exe");
        Assert.Equal("Existing", await existing);
        Assert.Null(await cache.Of("missing.exe"));
        installed = "Installed";
        Assert.Null(await cache.Of("missing.exe"));

        now += (long)TimeSpan.FromMinutes(1).TotalMilliseconds;
        Assert.Equal("Installed", await cache.Of("missing.exe"));
        Assert.Same(existing, cache.Of("existing.exe"));
    }

    [Fact]
    public async Task HistoryRechecksChangesAndForgetsEvenAnIdenticalFileAfterItGoesMissing()
    {
        var folder = Directory.CreateTempSubdirectory("onl-history-");
        try
        {
            var path = Path.Combine(folder.FullName, "program.exe");
            File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), path);
            var cache = new HistoryProgramCache();
            var first = await cache.ReadAsync(path, CancellationToken.None);
            Assert.Equal(HistoryFileState.Present, first.State);
            Assert.Same(first, await cache.ReadAsync(path, CancellationToken.None));

            File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddMinutes(1));
            var changed = await cache.ReadAsync(path, CancellationToken.None);
            Assert.Equal(HistoryFileState.Present, changed.State);
            Assert.NotSame(first, changed);

            File.Move(path, path + ".old");
            Assert.Equal(HistoryFileState.Missing, (await cache.ReadAsync(path, CancellationToken.None)).State);
            File.Move(path + ".old", path);
            var restored = await cache.ReadAsync(path, CancellationToken.None);
            Assert.Equal(HistoryFileState.Present, restored.State);
            Assert.NotSame(changed, restored);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }
}
