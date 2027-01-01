using System.Windows;
using System.Windows.Controls;
using OpenNetLimit.UI.Services;
using OpenNetLimit.UI.ViewModels;
using Xunit;

namespace OpenNetLimit.Tests;

[Collection(CultureSwitchingCollection.Name)]
public sealed class SessionRankingTests
{
    private const string Session = """
        [{"processName":"=player","processPath":"C:\\音乐, one\\player.exe","totalBytesReceived":20,"totalBytesSent":10,
          "proxyBytesReceived":100,"externalBytesReceived":2,"externalBytesSent":1},
         {"processName":"=player","processPath":"D:\\player.exe","totalBytesReceived":60,"totalBytesSent":5,
          "externalBytesReceived":50,"externalBytesSent":5}]
        """;

    [Fact]
    public void SessionSelectionAndMetricSwitchExportAllPathsWithoutReadingAChart()
    {
        WpfApp.RunAndWait(async () =>
        {
            var commands = new List<string>();
            using var history = new HistoryViewModel(command =>
            {
                commands.Add(command);
                return Task.FromResult<string?>(Session);
            }, () => true);
            history.IsSession = true;
            history.SelectedApplication = history.TopApplications[0];
            Assert.Equal(130, history.SelectedApplication!.TotalBytes);
            Assert.False(history.HasChartData);
            Assert.Null(history.ChartEmptyText);
            Assert.True(history.CanExport);
            var path = Path.Combine(Path.GetTempPath(), $"onl-session-{Guid.NewGuid():N}.csv");
            try
            {
                await history.ExportToAsync(path);
                Assert.Equal("'=player,\"C:\\音乐, one\\player.exe\",application,120,10,130", File.ReadAllLines(path)[1]);
                history.IsExternal = true;
                Assert.Equal(3, history.SelectedApplication!.TotalBytes);
                Assert.Equal(300.0 / 58, history.SelectedApplication.SharePercent, 5);
                await history.ExportToAsync(path);
                Assert.Equal(["process_name,process_path,view,view_received,view_sent,view_total",
                    @"'=player,D:\player.exe,external,50,5,55", "'=player,\"C:\\音乐, one\\player.exe\",external,2,1,3"], File.ReadAllLines(path));
                Assert.Equal(["STATS_SESSION"], commands);
            }
            finally
            {
                File.Delete(path);
            }
        });
    }

    [Fact]
    public void SessionRefreshDistinguishesErrorsEmptyAndDisconnectAndRecovers()
    {
        WpfApp.RunAndWait(async () =>
        {
            bool connected = true;
            string? reply = Session;
            using var history = new HistoryViewModel(command =>
            {
                Assert.Equal("STATS_SESSION", command);
                return Task.FromResult<string?>(reply);
            }, () => connected);
            history.IsSession = true;
            await history.SetVisibleAsync(true);
            reply = "ERROR unsupported";
            await history.RefreshCurrentAsync();
            Assert.False(history.CanExport);
            Assert.Equal(LocalizationManager.Text("History_LoadFailed"), history.TopEmptyText);
            reply = "[]";
            await history.RefreshCurrentAsync();
            Assert.Equal(LocalizationManager.Text("History_SessionEmpty"), history.TopEmptyText);
            reply = Session;
            await history.RefreshCurrentAsync();
            Assert.Equal("195 B", history.AllAppsTotal);
            connected = false;
            await history.LoadDataAsync();
            Assert.False(history.CanExport);
            Assert.Equal(LocalizationManager.Text("Empty_NotConnected"), history.TopEmptyText);
            connected = true;
            await history.SetVisibleAsync(true);
            Assert.True(history.CanExport);
            Assert.Null(history.TopEmptyText);
        });
    }

    [Fact]
    public void LateChartAndSessionRepliesCannotOverwriteTheNextPeriod()
    {
        WpfApp.RunAndWait(async () =>
        {
            var hourly = new TaskCompletionSource<string?>();
            var sessionRefresh = new TaskCompletionSource<string?>();
            var firstSession = true;
            using var history = new HistoryViewModel(command =>
            {
                if (command.StartsWith("STATS_HOURLY", StringComparison.Ordinal)) return hourly.Task;
                if (command == "STATS_SESSION")
                {
                    if (!firstSession) return sessionRefresh.Task;
                    firstSession = false;
                    return Task.FromResult<string?>(Session);
                }
                return Task.FromResult<string?>(command.StartsWith("STATS_DAILY", StringComparison.Ordinal)
                    ? """[{"processName":"ALL","period":"2026-10-15","bytesReceived":42}]"""
                    : """[{"processName":"saved","totalBytesReceived":42}]""");
            }, () => true);
            var initial = history.LoadDataAsync();
            history.IsSession = true;
            hourly.SetResult("""[{"processName":"ALL","period":"2026-10-15T12","bytesReceived":15}]""");
            await initial;
            Assert.False(history.IsLoadingChart);
            Assert.False(history.HasChartData);
            Assert.Equal("195 B", history.AllAppsTotal);
            var refresh = history.LoadDataAsync();
            history.Is7Days = true;
            sessionRefresh.SetResult(Session);
            await refresh;
            Assert.True(history.HasChartData);
            Assert.Equal("saved", Assert.Single(history.TopApplications).ProcessName);
            Assert.Equal("42 B", history.AllAppsTotal);
        });
    }

    [Fact]
    public void RankingReclaimsTheChartAndGapOnlyDuringTheSessionView()
    {
        WpfApp.Run(() =>
        {
            var window = new OpenNetLimit.UI.MainWindow();
            using var history = new HistoryViewModel(_ => Task.FromResult<string?>("[]"), () => true);
            try
            {
                var page = (Grid)((TabItem)window.FindName("HistoryTab")).Content;
                page.DataContext = history;
                var body = (Grid)page.Children[1];
                var size = new Size(window.MinWidth - 64, 500);
                history.IsSession = true;
                Arrange();
                Assert.Equal(0, body.RowDefinitions[1].ActualHeight);
                Assert.Equal(0, body.RowDefinitions[2].ActualHeight);
                Assert.Equal(body.ActualHeight, body.RowDefinitions[0].ActualHeight, 1);
                history.Is24Hours = true;
                Arrange();
                Assert.True(body.RowDefinitions[2].ActualHeight > 0);

                void Arrange()
                {
                    page.Measure(size);
                    page.Arrange(new Rect(size));
                    page.UpdateLayout();
                }
            }
            finally
            {
                window.RequestForceClose();
                window.Close();
            }
        });
    }
}
