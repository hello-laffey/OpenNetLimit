using System.Drawing;
using System.Windows.Input;
using OpenNetLimit.Core.IPC;
using OpenNetLimit.Core.Models;
using OpenNetLimit.UI;
using OpenNetLimit.UI.Services;
using OpenNetLimit.UI.ViewModels;
using Xunit;

namespace OpenNetLimit.Tests;

[Collection(CultureSwitchingCollection.Name)]
public sealed class TaskbarSpeedTests
{
    private static readonly Rectangle Screen = new(0, 0, 2560, 1440);
    private static readonly Rectangle Bar = new(0, 1400, 2560, 40);
    private static readonly Rectangle List = new(200, 1400, 2010, 40);
    private static readonly Rectangle Tray = new(2210, 1400, 350, 40);

    [Fact]
    public void FitsBesideTheTrayButNotOverAFullscreenAppOrAnAutoHiddenBar()
    {
        var slot = TaskbarLayout.Place(Screen, Bar, List, Tray, 96, new Rectangle(0, 0, 2560, 1400));
        Assert.True(slot.HasValue);
        Assert.True(List.Contains(slot.Value));
        Assert.InRange(Tray.Left - slot.Value.Right, 1, 6);
        Assert.Null(TaskbarLayout.Place(Screen, Bar, List, Tray, 96, Screen));
        Assert.Equal(slot, TaskbarLayout.Place(Screen, Bar, List, Tray, 96, new Rectangle(-2560, 0, 2560, 1440)));
        Assert.Null(TaskbarLayout.Place(Screen, Bar, new Rectangle(2170, 1400, 40, 40), Tray, 96));
        Assert.Null(TaskbarLayout.Place(Screen, new Rectangle(0, 1438, 2560, 40), List, Tray, 96));
    }

    [Theory]
    [InlineData(0, 96)]
    [InlineData(2560, 144)]
    public void AVerticalTaskbarUsesTheAreaAboveItsIcons(int edge, int dpi)
    {
        int width = 67 * dpi / 96;
        int x = edge == 0 ? 0 : edge - width;
        var list = new Rectangle(x, 80, width, 1177);
        var tray = new Rectangle(x, 1257, width, 183);
        var slot = TaskbarLayout.Place(Screen, new Rectangle(x, 0, width, 1440), list, tray, dpi);
        Assert.True(slot.HasValue);
        Assert.True(list.Contains(slot.Value));
        Assert.InRange(tray.Top - slot.Value.Bottom, 1, 6);
        Assert.InRange(slot.Value.Height, 36 * dpi / 96, 48 * dpi / 96);
    }

    [Fact]
    public void SettingsRememberBothDisplaysIndependently() => WpfApp.Run(() =>
    {
        var file = Path.Combine(UiPaths.SettingsDirectory, "taskbar-test.json");
        var preferences = UiPreferences.Load(file);
        Assert.False(preferences.TaskbarSpeedOpen);
        try
        {
            foreach (var (desktop, taskbar) in new[] { (false, true), (true, true), (true, false), (false, false) })
            {
                var dialog = new SettingsDialog(preferences, false, null);
                try
                {
                    Assert.Equal(preferences.SpeedWindowOpen, dialog.SpeedWindowCheck.IsChecked);
                    Assert.Equal(preferences.TaskbarSpeedOpen, dialog.TaskbarSpeedCheck.IsChecked);
                    dialog.SpeedWindowCheck.IsChecked = desktop;
                    dialog.TaskbarSpeedCheck.IsChecked = taskbar;
                    Assert.True(dialog.TakeResults());
                    UiPreferences.Save(dialog.ResultPreferences, file);
                    preferences = UiPreferences.Load(file);
                    Assert.Equal((desktop, taskbar), (preferences.SpeedWindowOpen, preferences.TaskbarSpeedOpen));
                }
                finally { dialog.Close(); }
            }
        }
        finally { File.Delete(file); }
    });

    [Fact]
    public void RatesFollowTheTraySnapshotAndUnitsWithoutReportingOfflineAsZero() => WpfApp.Run(() =>
    {
        using var vm = new MainViewModel(false, true, connect: false);
        var previous = DisplayUnits.UseBitsPerSecond;
        int restores = 0, menus = 0;
        var window = new TaskbarSpeedWindow(vm, () => restores++, () => menus++);
        try
        {
            static void Flush() => System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { },
                System.Windows.Threading.DispatcherPriority.ContextIdle);
            DisplayUnits.SetUseBitsPerSecond(false);
            Flush();
            Assert.Equal("—", window.DownloadText.Text);
            vm.ApplyEngineStatus(new DiagnosticInfo { Running = true }, false);
            vm.ApplySnapshot(new TrafficSnapshot { TotalDownloadBytesPerSecond = 4_000_000, InternetDownloadBytesPerSecond = 2_500_000,
                TotalUploadBytesPerSecond = 10_000, InternetUploadBytesPerSecond = 1024 }, 1, ratesOnly: true);
            Flush();
            Assert.Equal(ProcessViewModel.FormatBytes(2_500_000), window.DownloadText.Text);
            Assert.Equal(ProcessViewModel.FormatBytes(1024), window.UploadText.Text);
            DisplayUnits.SetUseBitsPerSecond(true);
            Flush();
            Assert.EndsWith(" Mbps", window.DownloadText.Text);
            Assert.EndsWith(" Kbps", window.UploadText.Text);
            vm.OnDisconnected();
            Flush();
            Assert.Equal("—", window.UploadText.Text);
            window.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                { RoutedEvent = System.Windows.Controls.Control.MouseDoubleClickEvent });
            window.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Right)
                { RoutedEvent = System.Windows.UIElement.MouseRightButtonUpEvent });
            Assert.Equal((1, 1), (restores, menus));
        }
        finally { window.Close(); DisplayUnits.SetUseBitsPerSecond(previous); }
    });
}
