using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Monitoring;
using OpenNetLimit.Service.Storage;
using Xunit;

namespace OpenNetLimit.Tests;

public class SessionTrafficTests
{
    [Fact]
    public void RanksProxyClientsAndGroupsByExecutable_OnlyFallingBackToNameWithoutAPath()
    {
        var rows = SessionTraffic.Top([
            new() { ProcessName = "sync", ProcessPath = @"D:\sync.exe", TotalBytesSent = 100 },
            new() { ProcessName = "sync", ProcessPath = @"c:\sync.exe", TotalBytesReceived = 70 },
            new() { ProcessName = "worker", ProcessPath = @"C:\sync.exe", TotalBytesSent = 30, IsProxy = true },
            new() { ProcessName = "sync", TotalBytesReceived = 60 },
            new() { ProcessName = "SYNC", ProcessPath = "", TotalBytesReceived = 40 },
            new() { ProcessName = "other", TotalBytesReceived = 100 },
            new() { ProcessName = "browser", ProxyBytesReceived = 90, ProxyBytesSent = 20 },
            new() { ProcessName = "idle", IsProxy = true }
        ]);

        Assert.Equal(["browser", "other", "SYNC", "sync", "sync"], rows.Select(r => r.ProcessName));
        Assert.Equal(["", "", "", @"C:\sync.exe", @"D:\sync.exe"], rows.Select(r => r.ProcessPath));
        Assert.Equal([0L, 100L, 100L, 70L, 0L], rows.Select(r => r.TotalBytesReceived));
        Assert.Equal([0L, 0L, 0L, 30L, 100L], rows.Select(r => r.TotalBytesSent));
        Assert.Equal((90, 20), (rows[0].ProxyBytesReceived, rows[0].ProxyBytesSent));
        Assert.Equal((0, 0), (rows[0].ExternalBytesReceived, rows[0].ExternalBytesSent));
        Assert.Same(rows[3], Assert.Single(rows, r => r.IsProxy));
    }

    [Fact]
    public void HistoryTakesAndSessionReads_DoNotConsumeEachOthersBytes()
    {
        using var monitor = new TrafficMonitor(TimeSpan.FromSeconds(1), null, sampleOnTimer: false);
        monitor.RecordBytes(42, "sync", 100, isUpload: false);
        monitor.RecordBytes(42, "sync", 25, isUpload: true, viaProxy: true);
        monitor.TakeUsage();
        monitor.RecordBytes(42, "sync", 12, isUpload: false);
        monitor.RecordBytes(42, "sync", 8, isUpload: true, viaProxy: true);
        monitor.RecordBytes(43, "loopback", 50, isUpload: true, scope: TrafficScope.All);

        var row = Assert.Single(SessionTraffic.Top(monitor.GetUsageTotals()));
        Assert.Equal((112, 33), (row.TotalBytesReceived, row.ProxyBytesSent));
        var delta = Assert.Single(monitor.TakeUsage().Processes, p => p.ProcessId == 42);
        Assert.Equal((12, 8), (delta.BytesReceived, delta.ProxyBytesSent));
        var again = Assert.Single(SessionTraffic.Top(monitor.GetUsageTotals()));
        Assert.Equal((112, 33), (again.TotalBytesReceived, again.ProxyBytesSent));
    }

    [Fact]
    public void ExitsAndPidReuse_KeepProxyAndTunnelSplitsWithoutCountingAnExitTwice()
    {
        var now = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        using var monitor = new TrafficMonitor(TimeSpan.FromSeconds(1), null, sampleOnTimer: false,
            holdProcess: (_, _, _) => null, utcNow: () => now);
        const string path = @"C:\relay.exe";
        monitor.RecordBytes(42, "relay", 100, isUpload: false, path);
        monitor.RecordBytes(42, "relay", 15, isUpload: true);
        monitor.RecordBytes(42, "relay", 20, isUpload: false, scope: TrafficScope.Local);
        monitor.RecordBytes(42, "relay", 30, isUpload: true, scope: TrafficScope.Local);
        monitor.RecordBytes(42, "relay", 30, isUpload: false, scope: TrafficScope.Local, repeated: true);
        monitor.RecordBytes(42, "relay", 5, isUpload: true, repeated: true);
        monitor.RecordBytes(42, "relay", 1_500_000_000, isUpload: false, viaProxy: true);
        monitor.RecordBytes(42, "relay", 1_500_000_000, isUpload: false, viaProxy: true);
        monitor.RecordBytes(42, "relay", 11, isUpload: true, viaProxy: true);
        monitor.GetProcessInfo(42)!.IsProxy = true;
        monitor.SampleRates();
        Assert.Empty(monitor.GetAllProcesses());
        var exited = Assert.Single(SessionTraffic.Top(monitor.GetUsageTotals()));
        Assert.Equal((100, 15), (exited.ExternalBytesReceived, exited.ExternalBytesSent));
        var usage = monitor.TakeUsage();
        Assert.Equal((120, 45), (usage.TotalBytesReceived, usage.TotalBytesSent));
        now += monitor.ExitedKeptFor;
        monitor.SampleRates();

        // Same executable in a new process, while its first run is already folded.
        monitor.RecordBytes(42, "relay", 50, isUpload: false, path);
        monitor.RecordBytes(42, "relay", 10, isUpload: true, repeated: true);
        monitor.RecordBytes(42, "relay", 13, isUpload: false, viaProxy: true);
        monitor.RecordBytes(42, "relay", 7, isUpload: true, viaProxy: true);
        CheckRelay(monitor.GetUsageTotals());
        monitor.SampleRates();
        Assert.Equal(50, Assert.Single(monitor.TakeUsage().Processes).BytesReceived);
        var beforeFold = monitor.GetUsageTotals();
        now += monitor.ExitedKeptFor;
        monitor.SampleRates();

        // A read that began before the fold must still see each process just once.
        CheckRelay(beforeFold);
        var folded = monitor.GetUsageTotals();
        CheckRelay(folded);
        Assert.Equal(30, Assert.Single(folded).RepeatedLocalBytes);
        Assert.Empty(monitor.TakeUsage().Processes);

        monitor.RecordBytes(42, "editor", 60, isUpload: true);
        var rows = SessionTraffic.Top(monitor.GetUsageTotals());
        Assert.Equal(["relay", "editor"], rows.Select(r => r.ProcessName));
        Assert.Equal([60L, 60L], rows.Select(r => r.TotalBytesSent));

        static void CheckRelay(IReadOnlyList<ProcessTrafficInfo> totals)
        {
            var row = Assert.Single(SessionTraffic.Top(totals));
            Assert.True(row.IsProxy);
            Assert.Equal((200, 60), (row.TotalBytesReceived, row.TotalBytesSent));
            Assert.Equal((20, 30), (row.LocalBytesReceived, row.LocalBytesSent));
            Assert.Equal((180, 30), (row.InternetBytesReceived, row.InternetBytesSent));
            Assert.Equal((150, 15), (row.ExternalBytesReceived, row.ExternalBytesSent));
            Assert.Equal((3_000_000_013L, 18), (row.ProxyBytesReceived, row.ProxyBytesSent));
        }
    }
}
