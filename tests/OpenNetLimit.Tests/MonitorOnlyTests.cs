using System.Buffers.Binary;
using System.Net;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Interception;
using OpenNetLimit.Engine.Monitoring;
using OpenNetLimit.Engine.Rules;
using OpenNetLimit.Service;
using OpenNetLimit.Service.Control;
using OpenNetLimit.Service.IPC;
using OpenNetLimit.Service.Storage;
using OpenNetLimit.UI.Services;
using OpenNetLimit.UI.ViewModels;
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
        Assert.Empty(events.GetRecentConnectionLog());
        session.Emit((ushort)id, data);

        var entry = Assert.Single(events.GetRecentConnectionLog());
        Assert.Equal(0x1234u, entry.ProcessId);
        Assert.Equal("sync", entry.ProcessName);
        Assert.Equal("Observed", entry.Action);
        Assert.Equal(id is 10 or 11 or 26 or 27 ? "TCP" : "UDP", entry.Protocol);
        Assert.Equal(ipv6 ? "[fd00::1]:50000" : "10.0.0.1:50000", entry.LocalEndpoint);
        Assert.Equal(ipv6 ? "[2606:4700::1111]:443" : "203.0.113.8:443", entry.RemoteEndpoint);
        Assert.Null(entry.RuleName);
        Assert.Null(entry.RemoteDomain);

        var app = Assert.Single(traffic.TakeUsage().Processes);
        Assert.Equal(0x1234u, app.ProcessId);
        Assert.Equal("sync", app.ProcessName);
        Assert.Equal(send ? 98765 : 0, app.BytesSent);
        Assert.Equal(send ? 0 : 98765, app.BytesReceived);
        Assert.Equal((app.BytesReceived, app.BytesSent), traffic.InternetBytesMoved);
    }

    [Fact]
    public void BothDirectionsShareOneObservationUntilTheSocketOrProcessIsReplaced()
    {
        using var traffic = new TrafficMonitor(TimeSpan.FromSeconds(1), null, sampleOnTimer: false,
            holdProcess: (_, _, _) => null);
        var session = new FakeSession(EtwSessionStartResult.Ok());
        string path = "sync.exe";
        using var events = new EtwNetworkMonitor(traffic, session, _ => path);
        events.Start();
        var sent = Payload(40, send: true, "203.0.113.8");
        var received = Payload(32, send: false, "203.0.113.8");
        BinaryPrimitives.WriteUInt64LittleEndian(sent.AsSpan(32), 0x100000001UL);
        BinaryPrimitives.WriteUInt64LittleEndian(received.AsSpan(24), 0x100000001UL);
        session.Emit(10, sent);
        session.Emit(11, received);
        BinaryPrimitives.WriteUInt32LittleEndian(sent.AsSpan(28), 55000); // different packet sequence
        session.Emit(10, sent);
        Assert.Single(events.GetRecentConnectionLog());
        Assert.Equal((98765L, 197530L), traffic.InternetBytesMoved);

        BinaryPrimitives.WriteUInt64LittleEndian(sent.AsSpan(32), 0x200000001UL);
        session.Emit(10, sent);
        traffic.SampleRates(); // the unheld process exited; its PID is available again
        path = "other.exe";
        session.Emit(10, sent);

        var entries = events.GetRecentConnectionLog();
        Assert.Equal(new[] { "sync", "sync", "other" }, entries.Select(e => e.ProcessName));
        Assert.Equal(new long[] { 1, 2, 3 }, entries.Select(e => e.Sequence));
    }

    [Fact]
    public void IdleTupleCanReturnAndRollingOutAnOlderObservationDoesNotForgetTheNewOne()
    {
        long tick = 0;
        using var traffic = NewTraffic();
        var session = new FakeSession(EtwSessionStartResult.Ok());
        using var events = new EtwNetworkMonitor(traffic, session, _ => null, tickMs: () => tick);
        events.Start();
        var sent = Payload(52, send: true, "2001:db8::1");
        var received = Payload(52, send: false, "2001:db8::1");
        session.Emit(58, sent);
        tick += 40_000;
        session.Emit(59, received);
        tick += 40_000;
        session.Emit(58, sent);
        Assert.Single(events.GetRecentConnectionLog());

        tick += 60_000;
        session.Emit(59, received);
        session.Emit(27, received); // TCP at the same endpoints
        Assert.Equal(new[] { "UDP", "UDP", "TCP" }, events.GetRecentConnectionLog().Select(e => e.Protocol));

        for (ushort port = 1; port <= 198; port++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(sent.AsSpan(42), port);
            session.Emit(58, sent);
        }
        session.Emit(59, received);
        var entries = events.GetRecentConnectionLog();
        Assert.Equal(Enumerable.Range(2, 200).Select(n => (long)n), entries.Select(e => e.Sequence));
        Assert.Equal("[fd00::1]:50000", entries[0].LocalEndpoint);
        Assert.Equal("[fd00::1]:198", entries[^1].LocalEndpoint);
    }

    [Fact]
    public void EtwCountsBothDirectionsAtTheClientAndOnlyThePublicLegAtTheProxy()
    {
        using var traffic = new TrafficMonitor(TimeSpan.FromSeconds(1), null, sampleOnTimer: false, tickMs: () => 0)
        {
            Proxies = new ProxyListeners([new OpenSocket(TransportProtocol.Tcp, IPAddress.Loopback, 7897, 42)],
                new Dictionary<uint, string> { [42] = "verge-mihomo" }, "127.0.0.1:7897")
        };
        var session = new FakeSession(EtwSessionStartResult.Ok());
        using var events = new EtwNetworkMonitor(traffic, session, pid => pid == 42 ? "verge-mihomo.exe" : "turbo.exe");
        events.Start();
        void Local(bool send, bool proxy, ushort listener, int size)
        {
            var data = Payload(send ? 36 : 28, send, "127.0.0.1");
            IPAddress.Loopback.GetAddressBytes().CopyTo(data, send ? 12 : 8);
            BinaryPrimitives.WriteUInt32LittleEndian(data, proxy ? 42u : 0x1234u);
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4), size);
            BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(16), send != proxy ? listener : (ushort)50000);
            BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(18), send != proxy ? (ushort)50000 : listener);
            session.Emit(send ? (ushort)10 : (ushort)11, data);
        }
        Local(true, false, 7897, 100);
        Local(false, true, 7897, 100);
        Local(true, true, 7897, 98000);
        Local(false, false, 7897, 98000);
        var internet = Payload(28, send: false, "203.0.113.8");
        BinaryPrimitives.WriteUInt32LittleEndian(internet, 42);
        session.Emit(11, internet);
        traffic.SampleRates();
        var snapshot = traffic.TakeSnapshot();
        Assert.Equal((98765L, 0L), (snapshot.TotalDownloadBytesPerSecond, snapshot.TotalUploadBytesPerSecond));
        Assert.Equal((98765L, 0L), traffic.InternetBytesMoved);
        Local(false, false, 8888, 456);
        session.Emit(11, Payload(28, send: false, "203.0.113.9"));
        var usage = traffic.TakeUsage();
        var browser = Assert.Single(usage.Processes, p => p.ProcessName == "turbo");
        Assert.Equal((98000L, 100L), (browser.ProxyBytesReceived, browser.ProxyBytesSent));
        Assert.Equal(98765, browser.BytesReceived);
        var proxy = Assert.Single(usage.Processes, p => p.IsProxy);
        Assert.Equal((98765L, 0L), (proxy.BytesReceived, proxy.ProxyBytesReceived));
        Assert.Equal((197530L, 0L), (usage.TotalBytesReceived, usage.TotalBytesSent));
        Assert.Equal(new[] { "Proxy", "Forwarder", "Forwarder", "Local", "Direct" },
            events.GetRecentConnectionLog().Select(e => e.Route));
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
        Assert.Equal(new[] { "192.168.4.7:443", "[::ffff:127.0.0.1]:443" },
            events.GetRecentConnectionLog().Select(e => e.RemoteEndpoint));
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
                var pipe = new PipeServer(traffic, new RuleEngine(), alerts, control,
                    LocalMmdbGeoIpResolverTests.Disabled, NullLogger<PipeServer>.Instance);
                if (denied)
                {
                    Assert.Contains("ETW", status.EngineError);
                    Assert.Contains("5", status.EngineError);
                    Assert.Equal("[]", await pipe.ProcessCommandAsync("CONNECTION_LOG", "", CancellationToken.None));
                }
                else
                {
                    Assert.Null(status.EngineError);
                    session.Emit(10, Payload(36, send: true, "203.0.113.7"));
                    traffic.SampleRates();
                    alerts.Update();
                    Assert.Equal("sync", Assert.Single(alerts.GetRecentEvents()).ProcessName);
                    AssertConnectionLog(pipe, status.MonitorOnly);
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

    private static void AssertConnectionLog(PipeServer pipe, bool monitorOnly) =>
        WpfApp.RunAndWait(async () =>
        {
            var log = new ConnectionLogViewModel(
                async command => await pipe.ProcessCommandAsync(command, "", CancellationToken.None), () => true)
            {
                IsFilterBlocked = true,
                MonitorOnly = monitorOnly
            };
            await log.LoadAsync();
            Assert.False(log.ShowsActionFilters);
            var row = Assert.Single(log.EntriesView.Cast<ConnectionLogRow>());
            Assert.Equal("sync", row.ProcessName);
            Assert.Equal(LocalizationManager.Text("ConnLog_ActionObserved"), row.ActionDisplay);
            Assert.Equal("203.0.113.7:443", row.RemoteDisplay);
            Assert.Equal("10.0.0.1:50000", row.DetailDisplay);
            Assert.Equal(LocalizationManager.Text("Route_Direct"), row.RouteDisplay);
            Assert.Contains("\tObserved\tTCP\tDirect\t203.0.113.7:443\t10.0.0.1:50000", log.BuildCopyText());
            log.SearchText = "50000";
            Assert.True(log.HasVisibleEntries);
            log.SearchText = "unknown";
            Assert.Equal(LocalizationManager.Text("ConnLog_EtwNoMatch"), log.EmptyMessage);
            log.SearchText = "";
            log.Clear();
            await log.LoadAsync();
            Assert.Equal(LocalizationManager.Text("ConnLog_EtwEmpty"), log.EmptyMessage);
        });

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
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(8 + 2 * peer.Length), send ? (ushort)443 : (ushort)50000);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(10 + 2 * peer.Length), send ? (ushort)50000 : (ushort)443);
        return data;
    }
}
