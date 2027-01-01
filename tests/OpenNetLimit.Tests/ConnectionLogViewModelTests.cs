using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Controls;
using OpenNetLimit.Core.IPC;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Monitoring;
using OpenNetLimit.UI.Services;
using OpenNetLimit.UI.ViewModels;
using Xunit;

namespace OpenNetLimit.Tests;

[Collection(CultureSwitchingCollection.Name)]
public sealed class ConnectionLogViewModelTests
{
    [Theory]
    [InlineData(0, "00:05:09")]
    [InlineData(1, "01:05:09")]
    [InlineData(11, "11:05:09")]
    [InlineData(12, "12:05:09")]
    [InlineData(17, "17:05:09")]
    [InlineData(23, "23:05:09")]
    public void ConnectionTimes_KeepLocalSecondsOnA24HourClock(int hour, string expected)
    {
        var utc = new DateTime(2026, 12, 18, hour, 5, 9, DateTimeKind.Local).ToUniversalTime();
        var row = new ConnectionLogRow { TimestampUtc = utc };
        Assert.Equal(expected, row.TimestampDisplay);
        Assert.StartsWith($"2026-12-18 {expected}\t", row.FormatTsvLine());
        Assert.Equal(expected, new ConnectionRow(new OpenConnection { EstablishedAt = utc }).Since);
        Assert.Equal(LocalizationManager.Format("Ask_PromptHeldOne", 1, expected),
            AskPromptText.Held(new AskPrompt { FirstAttemptAt = utc, HeldPackets = 1 }));
    }

    private static string SampleLogJson(DateTime baseUtc) => JsonSerializer.Serialize(new object[]
    {
        new
        {
            sequence = 1L,
            timestamp = baseUtc.AddSeconds(-30),
            processId = 100u,
            processName = "steam",
            action = "Established",
            protocol = "TCP",
            localEndpoint = "192.168.1.10:50001",
            remoteEndpoint = "192.0.2.10:443",
            remoteDomain = "cdn.steamstatic.com",
            ruleName = (string?)null
        },
        new
        {
            sequence = 2L,
            timestamp = baseUtc.AddSeconds(-20),
            processId = 200u,
            processName = "updater",
            action = "Waiting",
            protocol = "TCP",
            localEndpoint = "192.168.1.10:50002",
            remoteEndpoint = "198.51.100.5:443",
            remoteDomain = "updates.example.org",
            ruleName = "Ask mode"
        },
        new
        {
            sequence = 3L,
            timestamp = baseUtc.AddSeconds(-10),
            processId = 300u,
            processName = "telemetry",
            action = "Blocked",
            protocol = "UDP",
            localEndpoint = "192.168.1.10:50003",
            remoteEndpoint = "203.0.113.9:443",
            remoteDomain = "metrics.example.net",
            ruleName = "Block telemetry"
        }
    });

    [Fact]
    public void AskModeRule_ShowsInTheChosenLanguage_AndFindsBySearch()
    {
        WpfApp.RunAndWait(async () =>
        {
            var previous = LocalizationManager.CurrentCultureCode;
            try
            {
                LocalizationManager.SetCulture("zh-Hans", save: false);
                var vm = new ConnectionLogViewModel(_ => Task.FromResult<string?>(SampleLogJson(DateTime.UtcNow)), () => true);
                await vm.LoadAsync();

                var waiting = vm.Entries.Single(row => row.ProcessName == "updater");
                Assert.Equal("询问模式", waiting.RuleDisplay);
                Assert.Equal("Block telemetry", vm.Entries.Single(row => row.ProcessName == "telemetry").RuleDisplay);

                vm.SearchText = "询问";
                Assert.Equal("updater", Assert.Single(vm.EntriesView.Cast<ConnectionLogRow>()).ProcessName);
            }
            finally
            {
                LocalizationManager.SetCulture(previous, save: false);
            }
        });
    }

    [Fact]
    public void LoadAsync_OrdersNewestFirst_AndFiltersByActionAndSearch()
    {
        WpfApp.RunAndWait(async () =>
        {
            var baseUtc = new DateTime(2026, 12, 21, 18, 0, 0, DateTimeKind.Utc);
            var vm = new ConnectionLogViewModel(_ => Task.FromResult<string?>(SampleLogJson(baseUtc)), () => true);

            await vm.LoadAsync();

            Assert.Equal(3, vm.Entries.Count);
            Assert.Equal("telemetry", vm.Entries[0].ProcessName);
            Assert.Equal("metrics.example.net (203.0.113.9:443)", vm.Entries[0].RemoteDisplay);
            Assert.Equal("Block telemetry", vm.Entries[0].RuleName);
            Assert.True(vm.HasVisibleEntries);
            Assert.True(vm.CanCopy);
            Assert.True(vm.CanClear);

            vm.IsFilterBlocked = true;
            var blocked = vm.EntriesView.Cast<ConnectionLogRow>().ToList();
            Assert.Single(blocked);
            Assert.Equal("telemetry", blocked[0].ProcessName);

            vm.IsFilterWaiting = true;
            var waiting = vm.EntriesView.Cast<ConnectionLogRow>().ToList();
            Assert.Single(waiting);
            Assert.Equal("updater", waiting[0].ProcessName);
            Assert.Equal("Ask mode", waiting[0].RuleName);

            vm.IsFilterAll = true;
            vm.SearchText = "steamstatic";
            var searched = vm.EntriesView.Cast<ConnectionLogRow>().ToList();
            Assert.Single(searched);
            Assert.Equal("steam", searched[0].ProcessName);

            vm.SearchText = "no-such-host";
            Assert.False(vm.HasVisibleEntries);
            Assert.False(vm.CanCopy);
        });
    }

    [Fact]
    public void Observations_OnlyShowAndCopyTheLatest200_EvenOnFirstLoad()
    {
        WpfApp.RunAndWait(async () =>
        {
            var payload = JsonSerializer.Serialize(Enumerable.Range(1, 205).Select(sequence => new
            {
                sequence, action = "Observed", localEndpoint = $"10.0.0.1:{sequence}"
            }));
            var log = new ConnectionLogViewModel(_ => Task.FromResult<string?>(payload), () => true)
            {
                MonitorOnly = true
            };
            await log.LoadAsync();

            Assert.Equal(Enumerable.Range(6, 200).Reverse().Select(n => (long)n), log.Entries.Select(row => row.Sequence));
            var lines = log.BuildCopyText().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
            Assert.EndsWith("\tLocal", lines[0]);
            Assert.EndsWith("\t10.0.0.1:205", lines[1]);
            Assert.EndsWith("\t10.0.0.1:6", lines[^1]);
        });
    }

    [Fact]
    public void Polling_UnchangedOrPrepended_PreservesExistingRowInstances()
    {
        WpfApp.RunAndWait(async () =>
        {
            var baseUtc = new DateTime(2026, 12, 21, 18, 0, 0, DateTimeKind.Utc);
            string payload = SampleLogJson(baseUtc);
            var vm = new ConnectionLogViewModel(_ => Task.FromResult<string?>(payload), () => true);

            await vm.LoadAsync();
            var existingTop = vm.Entries[0];
            var existingSecond = vm.Entries[1];

            // Unchanged poll keeps exact row instances (no DataGrid selection wipe).
            await vm.LoadAsync();
            Assert.Same(existingTop, vm.Entries[0]);
            Assert.Same(existingSecond, vm.Entries[1]);

            // Appending a new sequenced event prepends only the new row and preserves existing instances.
            payload = JsonSerializer.Serialize(new object[]
            {
                new { sequence = 1L, timestamp = baseUtc.AddSeconds(-30), processId = 100u, processName = "steam", action = "Established", protocol = "TCP", localEndpoint = "192.168.1.10:50001", remoteEndpoint = "192.0.2.10:443", remoteDomain = "cdn.steamstatic.com", ruleName = (string?)null },
                new { sequence = 2L, timestamp = baseUtc.AddSeconds(-20), processId = 200u, processName = "updater", action = "Waiting", protocol = "TCP", localEndpoint = "192.168.1.10:50002", remoteEndpoint = "198.51.100.5:443", remoteDomain = "updates.example.org", ruleName = "Ask mode" },
                new { sequence = 3L, timestamp = baseUtc.AddSeconds(-10), processId = 300u, processName = "telemetry", action = "Blocked", protocol = "UDP", localEndpoint = "192.168.1.10:50003", remoteEndpoint = "203.0.113.9:443", remoteDomain = "metrics.example.net", ruleName = "Block telemetry" },
                new { sequence = 4L, timestamp = baseUtc.AddSeconds(-10), processId = 400u, processName = "curl", action = "Blocked", protocol = "TCP", localEndpoint = "192.168.1.10:50004", remoteEndpoint = "198.51.100.99:80", remoteDomain = (string?)null, ruleName = "Block curl" }
            });
            await vm.LoadAsync();

            Assert.Equal(4, vm.Entries.Count);
            Assert.Equal("curl", vm.Entries[0].ProcessName);
            Assert.Same(existingTop, vm.Entries[1]);
            Assert.Same(existingSecond, vm.Entries[2]);
        });
    }

    [Fact]
    public void Clear_UsesMonotonicSequence_SoSameTimestampNewEventsStillAppear()
    {
        WpfApp.RunAndWait(async () =>
        {
            var logger = new ConnectionLogger();
            var sameTick = new DateTime(2026, 12, 21, 18, 0, 0, DateTimeKind.Utc);
            logger.Log(new ConnectionLogEntry { Timestamp = sameTick, ProcessId = 1, ProcessName = "app1", Action = "Blocked", Protocol = "TCP", RemoteEndpoint = "1.1.1.1:443", RuleName = "R1" });
            logger.Log(new ConnectionLogEntry { Timestamp = sameTick, ProcessId = 2, ProcessName = "app2", Action = "Blocked", Protocol = "TCP", RemoteEndpoint = "1.1.1.2:443", RuleName = "R2" });

            var jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
            var vm = new ConnectionLogViewModel(
                _ => Task.FromResult<string?>(JsonSerializer.Serialize(logger.GetRecent(100), jsonOptions)),
                () => true);

            await vm.LoadAsync();
            Assert.Equal(2, vm.Entries.Count);

            vm.Clear();
            Assert.Empty(vm.Entries);

            // Re-fetching stays cleared.
            await vm.LoadAsync();
            Assert.Empty(vm.Entries);

            // A brand-new event logged at the EXACT same timestamp still appears because Sequence advanced.
            logger.Log(new ConnectionLogEntry { Timestamp = sameTick, ProcessId = 3, ProcessName = "app3", Action = "Blocked", Protocol = "TCP", RemoteEndpoint = "1.1.1.3:443", RuleName = "R3" });
            await vm.LoadAsync();
            var entry = Assert.Single(vm.Entries);
            Assert.Equal("app3", entry.ProcessName);
            Assert.Equal(3L, entry.Sequence);
        });
    }

    [Fact]
    public void InFlightLoad_IsDiscardedWhenResetOrClearRunsBeforeCompletion()
    {
        WpfApp.RunAndWait(async () =>
        {
            var baseUtc = new DateTime(2026, 12, 21, 18, 0, 0, DateTimeKind.Utc);
            var tcs = new TaskCompletionSource<string?>();
            bool connected = true;
            var vm = new ConnectionLogViewModel(_ => tcs.Task, () => connected);

            var loadTask = vm.LoadAsync();
            connected = false;
            vm.Reset();

            tcs.SetResult(SampleLogJson(baseUtc));
            await loadTask;
            Assert.Empty(vm.Entries);

            // Also test Clear() overlapping an in-flight load.
            connected = true;
            var tcs2 = new TaskCompletionSource<string?>();
            var vm2 = new ConnectionLogViewModel(_ => tcs2.Task, () => connected);
            var loadTask2 = vm2.LoadAsync();
            vm2.Clear();
            tcs2.SetResult(SampleLogJson(baseUtc));
            await loadTask2;
            Assert.Empty(vm2.Entries);
        });
    }

    [Fact]
    public void BuildCopyText_FormatsAndSanitizesTabsAndNewlines()
    {
        WpfApp.RunAndWait(async () =>
        {
            var baseUtc = new DateTime(2026, 12, 21, 18, 0, 0, DateTimeKind.Utc);
            var json = JsonSerializer.Serialize(new object[]
            {
                new
                {
                    sequence = 1L,
                    timestamp = baseUtc,
                    processId = 300u,
                    processName = "telemetry",
                    action = "Blocked",
                    protocol = "UDP",
                    route = "Direct",
                    localEndpoint = "192.168.1.10:50003",
                    remoteEndpoint = "203.0.113.9:443",
                    remoteDomain = "metrics.example.net",
                    ruleName = "Block\tmulti\r\nline"
                }
            });
            var vm = new ConnectionLogViewModel(_ => Task.FromResult<string?>(json), () => true);
            await vm.LoadAsync();

            var text = vm.BuildCopyText();
            var lines = text.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(2, lines.Length);
            Assert.StartsWith("Time\tProcess\tAction\tProtocol\tRoute\tRemote\tRule", lines[0]);
            var columns = lines[1].Split('\t');
            Assert.Equal("Direct", columns[4]);
            Assert.Equal("Block multi line", columns[6]);
            vm.SearchText = LocalizationManager.Text("Route_Direct");
            Assert.True(vm.HasVisibleEntries);
            vm.SearchText = LocalizationManager.Text("Route_ProxyClient");
            Assert.False(vm.HasVisibleEntries);
        });
    }

    [Fact]
    public void MainWindow_ContainsConnectionLogTabAndAccessibleGrid()
    {
        WpfApp.Run(() =>
        {
            var window = new OpenNetLimit.UI.MainWindow();
            try
            {
                var tab = Assert.IsType<TabItem>(window.FindName("ConnectionLogTab"));
                Assert.Equal(LocalizationManager.Text("Tab_ConnectionLog"), tab.Header);

                var grid = Assert.IsType<System.Windows.Controls.DataGrid>(window.FindName("ConnectionLogGrid"));
                Assert.Contains(grid.Columns, column => column.SortMemberPath == nameof(ConnectionLogRow.RouteDisplay));
                Assert.Equal(LocalizationManager.Text("ConnLog_Automation"), AutomationProperties.GetName(grid));

                var search = Assert.IsType<System.Windows.Controls.TextBox>(window.FindName("ConnectionLogSearchBox"));
                Assert.Equal(LocalizationManager.Text("ConnLog_SearchAutomation"), AutomationProperties.GetName(search));

                var main = Assert.IsType<MainViewModel>(window.DataContext);
                var log = main.ConnectionLogViewModel;
                log.IsFilterWaiting = true;
                main.ApplyEngineStatus(new DiagnosticInfo { MonitorOnly = true, Running = true }, announceUnload: false);
                Assert.True(log.IsFilterAll);
                Assert.False(log.ShowsActionFilters);
                Assert.Contains("ETW", log.Subtitle);
                Assert.Equal(LocalizationManager.Text("ConnLog_ColumnLocal"), log.DetailColumnHeader);

                main.ApplyEngineStatus(new DiagnosticInfo { Running = true }, announceUnload: false);
                Assert.True(log.ShowsActionFilters);
                Assert.Equal(LocalizationManager.Text("ConnLog_ColumnRule"), log.DetailColumnHeader);
            }
            finally
            {
                window.RequestForceClose();
                window.Close();
            }
        });
    }
}
