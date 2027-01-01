using System.Buffers.Binary;
using System.Net;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Monitoring;
using OpenNetLimit.Engine.Rules;
using OpenNetLimit.Service;
using OpenNetLimit.Service.Control;
using OpenNetLimit.Service.Storage;
using Xunit;
using FakeSession = OpenNetLimit.Tests.EtwDnsWatcherTests.FakeEtwSession;

namespace OpenNetLimit.Tests;

public sealed class MonitorOnlyTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData("0", false)]
    [InlineData("true", false)]
    [InlineData("1", true)]
    public void OnlyAnExplicitOptInSelectsTheMonitor(string? environment, bool expected)
    {
        string[] args = ["--contentRoot", "C:\\Data"];
        Assert.Equal(expected, MonitorWorker.Requested(ref args, environment));
        args = ["--monitor-only", "--contentRoot", "C:\\Data"];
        Assert.True(MonitorWorker.Requested(ref args, environment));
        Assert.Equal(new[] { "--contentRoot", "C:\\Data" }, args);
    }

    [Theory]
    [InlineData(10, true, false, 36)]
    [InlineData(11, false, false, 28)]
    [InlineData(26, true, true, 60)]
    [InlineData(27, false, true, 52)]
    [InlineData(42, true, false, 28)]
    [InlineData(43, false, false, 28)]
    [InlineData(58, true, true, 52)]
    [InlineData(59, false, true, 52)]
    public void ManifestEventsAttributeBytesToThePayloadPidAndUseTheRemoteEnd(
        int id, bool send, bool ipv6, int length)
    {
        using var traffic = NewTraffic();
        var session = new FakeSession(EtwSessionStartResult.Ok());
        using var events = new EtwNetworkMonitor(traffic, session, _ => Path.Combine("apps", "sync.exe"));
        events.Start();
        var data = Payload(length, send, ipv6 ? "2606:4700::1111" : "203.0.113.8");
        for (int cut = 0; cut < length; cut++)
            session.Emit((ushort)id, data.AsSpan(0, cut));
        session.Emit((ushort)id, data, version: 255);
        session.Emit((ushort)id, data);

        var app = Assert.Single(traffic.TakeUsage().Processes);
        Assert.Equal(0x1234u, app.ProcessId);
        Assert.Equal("sync", app.ProcessName);
        Assert.Equal(send ? 98765 : 0, app.BytesSent);
        Assert.Equal(send ? 0 : 98765, app.BytesReceived);
        Assert.Equal((app.BytesReceived, app.BytesSent), traffic.InternetBytesMoved);
    }

    [Fact]
    public void LocalAndLoopbackDoNotInflateInternetHistoryAndOtherEventsAreNotData()
    {
        using var traffic = NewTraffic();
        var session = new FakeSession(EtwSessionStartResult.Ok());
        using var events = new EtwNetworkMonitor(traffic, session, _ => null);
        events.Start();
        var local = Payload(28, send: false, "192.168.4.7");
        var loopback = Payload(60, send: true, "::ffff:127.0.0.1");
        foreach (ushort other in new ushort[] { 12, 13, 14, 15, 18, 30, 34, 49 })
            session.Emit(other, loopback);
        session.Emit(43, local);
        session.Emit(26, loopback);
        BinaryPrimitives.WriteUInt32LittleEndian(local.AsSpan(4), uint.MaxValue);
        session.Emit(43, local);
        traffic.SampleRates();

        var app = Assert.Single(traffic.GetAllProcesses());
        Assert.Equal("PID-4660", app.ProcessName);
        Assert.Equal(98765, app.CurrentUploadBytesPerSecond);
        Assert.Equal(98765, app.CurrentDownloadBytesPerSecond);
        var usage = Assert.Single(traffic.TakeUsage().Processes);
        Assert.Equal(98765, usage.LocalBytesReceived);
        Assert.Equal(0, usage.BytesSent);
        Assert.Equal((0L, 0L), traffic.InternetBytesMoved);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MonitorPreservesEnforcementStateAndHistoryEvenIfEtwIsDenied(bool denied)
    {
        var dir = Directory.CreateTempSubdirectory("onl-passive-").FullName;
        var dbPath = Path.Combine(dir, "traffic.db");
        var alertsPath = Path.Combine(dir, "alerts.json");
        using var traffic = NewTraffic();
        var alerts = new BandwidthAlertTracker(traffic);
        var control = new ControlPlaneState();
        var session = new FakeSession(denied ? EtwSessionStartResult.Failed(5) : EtwSessionStartResult.Ok());
        using var events = new EtwNetworkMonitor(traffic, session, _ => "sync.exe");
        using var worker = new MonitorWorker(events, traffic, alerts, control, ct => Task.Delay(Timeout.Infinite, ct),
            NullLogger<MonitorWorker>.Instance, dir, () => true);
        string[] untouched = ["rules.json", "quotas.json", "paused", "auto-pause.json", "pc-limit.json", "ask-mode.json"];
        try
        {
            foreach (var name in untouched)
                File.WriteAllText(Path.Combine(dir, name), "saved enforcement state");
            var original = new BandwidthAlertTracker(traffic);
            original.AddRule(new BandwidthAlertRule { ProcessName = "sync", ThresholdBytesPerSecond = 100 });
            original.SaveRules(alertsPath);
            await worker.StartAsync(CancellationToken.None);
            try
            {
                var status = control.GetDiagnostics();
                Assert.True(status.MonitorOnly);
                Assert.Equal(!denied, status.Running);
                Assert.False(status.Paused);
                Assert.Equal(WholePcLimit.Off, control.GetPcLimit());
                Assert.Empty(control.GetQuotaStates());
                Assert.Null(status.ChangesRefused);
                Assert.NotNull(control.StatsProvider);
                Assert.Single(alerts.GetRules());
                alerts.AddRule(new BandwidthAlertRule { ProcessName = "other", ThresholdBytesPerSecond = 1000 });
                if (denied)
                {
                    Assert.Contains("ETW", status.EngineError);
                    Assert.Contains("5", status.EngineError);
                }
                else
                {
                    Assert.Null(status.EngineError);
                    session.Emit(10, Payload(36, send: true, "203.0.113.7"));
                    traffic.SampleRates();
                    alerts.Update();
                    Assert.Equal("sync", Assert.Single(alerts.GetRecentEvents()).ProcessName);
                    session.Stop(); // Windows ended the trace, not the service.
                    Assert.False(control.GetDiagnostics().Running);
                    Assert.Contains("ETW", control.GetDiagnostics().EngineError);
                }
            }
            finally
            {
                await worker.StopAsync(CancellationToken.None);
            }

            Assert.True(session.Stopped);
            foreach (var name in untouched)
                Assert.Equal("saved enforcement state", File.ReadAllText(Path.Combine(dir, name)));
            var saved = new BandwidthAlertTracker(traffic);
            saved.LoadRules(alertsPath);
            Assert.Contains(saved.GetRules(), rule => rule.ProcessName == "other");
            using var db = new TrafficStatsDb(dbPath);
            Assert.Equal(denied ? 0 : 98765, db.GetHourlyStats("sync").Sum(row => row.BytesSent));
        }
        finally
        {
            using var pool = new SqliteConnection($"Data Source={dbPath}");
            SqliteConnection.ClearPool(pool);
            Directory.Delete(dir, recursive: true);
        }
    }

    private static TrafficMonitor NewTraffic() =>
        new(TimeSpan.FromSeconds(1), rateLimiter: null, sampleOnTimer: false, tickMs: () => 0);

    // Microsoft-Windows-Kernel-Network v0: PID and size are little-endian DWORDs; addresses and
    // ports are in network order. TCP sends have two extra timestamps before the sequence number.
    private static byte[] Payload(int length, bool send, string remote)
    {
        var data = new byte[length];
        BinaryPrimitives.WriteUInt32LittleEndian(data, 0x1234);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), 98765);
        var local = IPAddress.Parse(remote.Contains(':') ? "fd00::1" : "10.0.0.1").GetAddressBytes();
        var peer = IPAddress.Parse(remote).GetAddressBytes();
        (send ? peer : local).CopyTo(data, 8);
        (send ? local : peer).CopyTo(data, 8 + peer.Length);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(8 + 2 * peer.Length), 443);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(10 + 2 * peer.Length), 50000);
        return data;
    }
}
