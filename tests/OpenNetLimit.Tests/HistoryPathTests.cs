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
