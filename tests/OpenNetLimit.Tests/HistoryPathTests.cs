using System.ComponentModel;
using System.Text.Json;
using OpenNetLimit.UI.Services;
using OpenNetLimit.UI.ViewModels;
using Xunit;

namespace OpenNetLimit.Tests;

[Collection(CultureSwitchingCollection.Name)]
public sealed class HistoryPathTests
{
    [Fact]
    public void CustomDatesAreCivilUtcDaysIncludingBothEndsAndInvalidRangesClearTheResult()
    {
        WpfApp.RunAndWait(async () =>
        {
            var sent = new List<string>();
            using var history = new HistoryViewModel(command =>
            {
                sent.Add(command);
                return Task.FromResult<string?>(command.StartsWith("STATS_DAILY", StringComparison.Ordinal)
                    ? """[{"processName":"ALL","period":"2028-02-29","bytesReceived":12}]"""
                    : """[{"processName":"player","totalBytesReceived":12}]""");
            }, () => true);
            history.RangeStart = new DateTime(2028, 2, 29, 23, 45, 0, DateTimeKind.Local);
            history.RangeEnd = new DateTime(2028, 2, 29);
            sent.Clear();
            await history.LoadDataAsync();
            Assert.True(history.IsCustom);
            Assert.Equal(["""STATS_DAILY {"from":"2028-02-29","to":"2028-02-29"}""",
                """STATS_TOP {"from":"2028-02-29","to":"2028-02-29"}"""], sent);
            Assert.True(history.CanExport);
            Assert.True(history.HasTopApplications);

            sent.Clear();
            history.RangeEnd = new DateTime(2028, 2, 28);
            Assert.False(history.CanExport);
            Assert.False(history.HasTopApplications);
            Assert.Equal(LocalizationManager.Text("History_InvalidRange"), history.TopEmptyText);
            history.RangeEnd = null;
            Assert.Equal(LocalizationManager.Text("History_InvalidRange"), history.ChartEmptyText);
            Assert.Empty(sent);

            history.RangeEnd = new DateTime(2028, 3, 2);
            Assert.Equal(["""STATS_DAILY {"from":"2028-02-29","to":"2028-03-02"}""",
                """STATS_TOP {"from":"2028-02-29","to":"2028-03-02"}"""], sent);
        });
    }

    [Fact]
    public void UploadRankingIncludesRowsBeyondTheTopTwentyAndSelectionUsesPathNotJustName()
    {
        WpfApp.RunAndWait(async () =>
        {
            var entries = Enumerable.Range(0, 21).Select(index => new
            {
                processName = "player", processPath = $@"C:\copy{index}\player.exe", totalBytesReceived = 1000, totalBytesSent = 0
            }).ToList();
            entries.Add(new { processName = "player", processPath = @"D:\音乐\player.exe", totalBytesReceived = 0, totalBytesSent = 900 });
            entries.Add(new { processName = "player", processPath = string.Empty, totalBytesReceived = 0, totalBytesSent = 100 });
            var top = JsonSerializer.Serialize(entries);
            var sent = new List<string>();
            using var history = new HistoryViewModel(command =>
            {
                sent.Add(command);
                return Task.FromResult<string?>(command.StartsWith("STATS_TOP", StringComparison.Ordinal) ? top : "[]");
            }, () => true);
            await history.LoadDataAsync();
            Assert.Equal(23, history.TopApplications.Count);
            Assert.Equal(24, history.Targets.Count);
            var view = history.TopApplicationsView;
            view.SortDescriptions.Add(new SortDescription(nameof(TopApplicationRow.BytesSent), ListSortDirection.Descending));
            var first = view.Cast<TopApplicationRow>().First();
            Assert.Equal(@"D:\音乐\player.exe", first.Target.ProcessPath);
            Assert.Equal(900.0 / 22000 * 100, first.SharePercent, precision: 5);
            sent.Clear();
            history.SelectedApplication = first;
            Assert.Equal($"STATS_HOURLY {JsonSerializer.Serialize(new { hours = 24, processPath = first.Target.ProcessPath })}", Assert.Single(sent));
            Assert.Equal(first.Target, history.SelectedTarget);
            await history.LoadDataAsync();
            Assert.Same(history.SelectedApplication, view.Cast<TopApplicationRow>().First());

            sent.Clear();
            history.SelectedTarget = history.Targets.Single(target => target.ProcessPath == string.Empty);
            Assert.Equal("""STATS_HOURLY {"hours":24,"process":"player","processPath":""}""", Assert.Single(sent));
            var legacy = Assert.IsType<TopApplicationRow>(history.SelectedApplication);
            Assert.False(legacy.CanSetLimit);
            Assert.Equal(LocalizationManager.Text("History_NoPath"), legacy.FileStatus);
            history.SelectedTarget = HistoryTarget.All;
            Assert.Null(history.SelectedApplication);
            Assert.Equal("""STATS_HOURLY {"hours":24}""", sent[^1]);
        });
    }

    [Fact]
    public void RankingSwitchKeepsTheSelectedClientAndCountsForwardingOnlyOnceOnTheInternet()
    {
        WpfApp.RunAndWait(async () =>
        {
            const string top = """
                [{"processName":"relay","totalBytesReceived":300,"totalBytesSent":90,"isProxy":true,
                  "internetBytesReceived":300,"internetBytesSent":90,"externalBytesReceived":300,"externalBytesSent":90},
                 {"processName":"unsplit","totalBytesReceived":120},
                 {"processName":"legacy","totalBytesReceived":100,"internetBytesReceived":50,"internetBytesSent":0},
                 {"processName":"player","processPath":"C:\\player.exe","totalBytesReceived":20,"totalBytesSent":10,
                  "internetBytesReceived":20,"internetBytesSent":10,"externalBytesReceived":0,"externalBytesSent":0,
                  "proxyBytesReceived":500,"proxyBytesSent":200}]
                """;
            using var history = new HistoryViewModel(command => Task.FromResult<string?>(
                command.StartsWith("STATS_TOP", StringComparison.Ordinal) ? top : "[]"), () => true);
            await history.LoadDataAsync();
            var player = history.TopApplications[0];
            Assert.Equal("player", player.ProcessName);
            Assert.Equal(520, player.BytesReceived);
            Assert.Equal(210, player.BytesSent);
            Assert.Equal(73000.0 / 1340, player.SharePercent, 5);
            Assert.Equal(LocalizationManager.Text("History_ForwardedBadge"), player.ProxyBadge);
            Assert.Equal(LocalizationManager.Format("History_ForwardedHint", "500 B", "200 B"), player.ProxyHint);
            Assert.Equal(LocalizationManager.Text("History_ProxyBadge"), history.TopApplications[1].ProxyBadge);
            history.SelectedApplication = player;

            var view = history.TopApplicationsView;
            view.SortDescriptions.Add(new SortDescription(nameof(TopApplicationRow.BytesSent), ListSortDirection.Descending));
            Assert.Same(player, view.Cast<TopApplicationRow>().First());
            history.IsExternal = true;
            Assert.Equal("440 B", history.AllAppsTotal);
            var relay = view.Cast<TopApplicationRow>().First();
            Assert.Equal("relay", relay.ProcessName);
            Assert.Equal(39000.0 / 440, relay.SharePercent, 5);
            Assert.Equal(player.Target, history.SelectedTarget);
            Assert.Equal(0, history.SelectedApplication!.TotalBytes);
            Assert.Equal("—", history.TopApplications[^1].TotalDisplay);
            Assert.Equal("—", history.TopApplications[^1].ShareDisplay);
            Assert.Equal(50, history.TopApplications[1].BytesReceived);

            view.SortDescriptions.Clear();
            view.SortDescriptions.Add(new SortDescription(nameof(TopApplicationRow.BytesReceived), ListSortDirection.Descending));
            history.IsAppUsage = true;
            Assert.Equal(player.Target, view.Cast<TopApplicationRow>().First().Target);
            Assert.Equal(730, history.SelectedApplication!.TotalBytes);
        });
    }

    [Fact]
    public void UsageRefreshKeepsTheChosenPathAndSortAsTheTotalsChange()
    {
        WpfApp.RunAndWait(async () =>
        {
            var top = """
                [{"processName":"player","processPath":"C:\\player.exe","totalBytesReceived":100,"totalBytesSent":10},
                 {"processName":"player","processPath":"D:\\player.exe","totalBytesReceived":50,"totalBytesSent":20}]
                """;
            var queries = new List<string>();
            using var history = new HistoryViewModel(command =>
            {
                queries.Add(command);
                return Task.FromResult<string?>(command.StartsWith("STATS_TOP", StringComparison.Ordinal) ? top : "[]");
            }, () => true);
            await history.SetVisibleAsync(true);
            var view = history.TopApplicationsView;
            view.SortDescriptions.Add(new SortDescription(nameof(TopApplicationRow.BytesSent), ListSortDirection.Descending));
            history.SelectedApplication = view.Cast<TopApplicationRow>().First();
            Assert.Equal(@"D:\player.exe", history.SelectedTarget.ProcessPath);

            top = """
                [{"processName":"player","processPath":"C:\\player.exe","totalBytesReceived":100,"totalBytesSent":30},
                 {"processName":"player","processPath":"D:\\player.exe","totalBytesReceived":50,"totalBytesSent":20}]
                """;
            await history.RefreshCurrentAsync();
            Assert.Equal(@"C:\player.exe", view.Cast<TopApplicationRow>().First().Target.ProcessPath);
            Assert.Equal("200 B", history.AllAppsTotal);
            Assert.Equal(35, history.SelectedApplication!.SharePercent);

            top = """
                [{"processName":"player","processPath":"D:\\player.exe","totalBytesReceived":200,"totalBytesSent":20},
                 {"processName":"player","processPath":"C:\\player.exe","totalBytesReceived":100,"totalBytesSent":30}]
                """;
            await history.RefreshCurrentAsync();
            Assert.Equal(@"C:\player.exe", view.Cast<TopApplicationRow>().First().Target.ProcessPath);
            var selected = Assert.IsType<TopApplicationRow>(history.SelectedApplication);
            Assert.Equal(@"D:\player.exe", selected.Target.ProcessPath);
            Assert.Equal(220, selected.TotalBytes);
            Assert.Equal("350 B", history.AllAppsTotal);
            Assert.Equal("""STATS_HOURLY {"hours":24,"processPath":"D:\\player.exe"}""", queries[^2]);
        });
    }

    [Fact]
    public void ResetRequiresEditAccessEvenInMonitorOnlyModeAndDefaultsToCancel()
    {
        WpfApp.Run(() =>
        {
            using var vm = new MainViewModel(false, false, connect: false) { IsAdmin = false };
            var status = new OpenNetLimit.Core.IPC.DiagnosticInfo { Running = true, MonitorOnly = true };
            vm.ApplyEngineStatus(status, announceUnload: false);
            Assert.False(vm.CanResetHistory);
            vm.IsAdmin = true;
            Assert.True(vm.CanResetHistory);
            vm.ApplyEngineStatus(new OpenNetLimit.Core.IPC.DiagnosticInfo { ChangesRefused = "locked" }, announceUnload: false);
            Assert.False(vm.CanResetHistory);
            var dialog = UI.ChoiceDialog.ForHistoryReset();
            try
            {
                Assert.True(dialog.CancelButton.IsDefault);
                Assert.False(dialog.ConfirmButton.IsDefault);
                Assert.Equal(WindowCloseAction.Cancel, dialog.Choice);
            }
            finally { dialog.Close(); }
        });
    }

    [Fact]
    public void FileLocationReportsDeletedFilesAndRefusesNonLocalPaths()
    {
        WpfApp.RunAndWait(async () =>
        {
            using var vm = new MainViewModel(false, false, connect: false);
            var missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "player.exe");
            await vm.OpenFileLocationAsync(missing);
            Assert.True(vm.Notice.IsError);
            Assert.Contains(LocalizationManager.Text("History_FileMissing"), vm.Notice.Text);
            foreach (var path in new[] { @"\\server.invalid\apps\player.exe", @"\\?\GLOBALROOT\Device\player.exe", "player.exe" })
            {
                await vm.OpenFileLocationAsync(path);
                Assert.True(vm.Notice.IsError);
                Assert.Contains(LocalizationManager.Text("History_FileUnavailable"), vm.Notice.Text);
            }
        });
    }

    [Fact]
    public void NetworkAndDevicePathsAreUnavailableNotMissingAndCannotBecomeNameRules()
    {
        WpfApp.RunAndWait(async () =>
        {
            var cache = new HistoryProgramCache();
            foreach (var path in new[] { @"\\server.invalid\apps\player.exe", @"\\?\GLOBALROOT\Device\player.exe", "player.exe" })
            {
                var row = new TopApplicationRow { Target = new HistoryTarget("player", path) };
                await row.ReadMetadataAsync(cache, CancellationToken.None);
                Assert.Equal(LocalizationManager.Text("History_FileUnavailable"), row.FileStatus);
                Assert.False(row.CanSetLimit);
                Assert.Null(row.AppIcon);
            }
        });
    }
}
