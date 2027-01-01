using System.Security.Principal;
using OpenNetLimit.Core;
using OpenNetLimit.Service.Storage;
using Xunit;

namespace OpenNetLimit.Tests;

public sealed class StorageMigrationTests : IDisposable
{
    private readonly string _sandbox = PrivateTestFolder.Create("storage-");
    private string Engine => Path.Combine(_sandbox, "engine");
    private string Profile => Path.Combine(_sandbox, "profile");
    private string Destination => Path.Combine(_sandbox, "网络 ; 数据", "OpenNetLimit");

    public StorageMigrationTests()
    {
        Directory.CreateDirectory(Engine);
        Directory.CreateDirectory(Profile);
        Directory.CreateDirectory(Path.GetDirectoryName(Destination)!);
    }

    [Fact]
    public void NewLocationContainsReadableHistoryBeforeItIsPublished_AndLaterWritesLeaveTheBackupAlone()
    {
        var oldDb = Path.Combine(Engine, "traffic.db");
        using (var db = new TrafficStatsDb(oldDb))
            db.RecordUsage(TrafficStatsDbTests.Usage(("music", 12345, 321)));
        File.WriteAllText(Path.Combine(Engine, "rules.json"), "[]");
        File.WriteAllText(Path.Combine(Engine, "last-error.txt"), "previous error");
        File.WriteAllText(Path.Combine(Profile, "theme.txt"), "Dark");
        var diagnostics = Directory.CreateDirectory(Path.Combine(Profile, "Diagnostics"));
        File.WriteAllText(Path.Combine(diagnostics.FullName, "info.txt"), "saved");
        using var identity = WindowsIdentity.GetCurrent();
        string? published = null;
        StorageMigration.CopyAndPublish(Engine, Profile, Destination, root =>
        {
            var data = Path.Combine(root, "Engine");
            var user = Path.Combine(root, "Users", identity.User!.Value);
            Assert.Equal("[]", File.ReadAllText(Path.Combine(data, "rules.json")));
            Assert.Equal("previous error", File.ReadAllText(Path.Combine(data, "last-error.txt")));
            Assert.Equal("Dark", File.ReadAllText(Path.Combine(user, "theme.txt")));
            Assert.Equal("saved", File.ReadAllText(Path.Combine(user, "Diagnostics", "info.txt")));
            using var migrated = new TrafficStatsDb(Path.Combine(data, "traffic.db"));
            Assert.Equal(12345, Assert.Single(migrated.GetDailyStats("music", 2)).BytesReceived);
            migrated.RecordUsage(TrafficStatsDbTests.Usage(("music", 89, 7)));
            Assert.Equal(12434, migrated.GetDailyStats("music", 2).Sum(day => day.BytesReceived));
            published = root;
        });
        Assert.Equal(Destination, published);
        using var old = new TrafficStatsDb(oldDb);
        Assert.Equal(12345, Assert.Single(old.GetDailyStats("music", 2)).BytesReceived);
    }

    [Fact]
    public void LockedFilePreventsSwitchAndRemovesPartialCopies()
    {
        var db = Path.Combine(Engine, "traffic.db");
        using var open = File.Open(db, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        bool published = false;
        Assert.ThrowsAny<IOException>(() => StorageMigration.CopyAndPublish(Engine, Profile, Destination, _ => published = true));
        Assert.False(published);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(Destination)!));
        Assert.True(File.Exists(db));
    }

    [Fact]
    public void NeverMergesIntoAnExistingFolderOrCopiesInsideTheSource()
    {
        Directory.CreateDirectory(Destination);
        var file = Path.Combine(Destination, "mine");
        File.WriteAllText(file, "untouched");
        foreach (var invalid in new[] { Destination, Path.Combine(Engine, "OpenNetLimit"), Path.Combine(Profile, "OpenNetLimit"),
                     @"\\server\share\OpenNetLimit", @"D:\", @"folder\OpenNetLimit", @"D:\bad\..\OpenNetLimit" })
            Assert.Throws<IOException>(() => StorageMigration.CopyAndPublish(Engine, Profile, invalid, _ => Assert.Fail("Unexpected activation")));
        Assert.Equal("untouched", File.ReadAllText(file));
    }

    public void Dispose() => Directory.Delete(_sandbox, recursive: true);
}
