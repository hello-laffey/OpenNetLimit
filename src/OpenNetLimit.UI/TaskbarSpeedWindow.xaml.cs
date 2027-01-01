using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using OpenNetLimit.UI.Services;
using OpenNetLimit.UI.ViewModels;
using Color = System.Windows.Media.Color;

namespace OpenNetLimit.UI;

public partial class TaskbarSpeedWindow : Window
{
    private readonly Action _restore;
    private readonly Action _menu;
    private readonly PeriodicTimer _layout = new(TimeSpan.FromSeconds(1));
    private bool _closed;
    private (bool Light, bool Contrast)? _palette;
    private System.Drawing.Rectangle _position;

    internal TaskbarSpeedWindow(MainViewModel viewModel, Action restore, Action menu)
    {
        InitializeComponent();
        DataContext = viewModel;
        _restore = restore;
        _menu = menu;
    }

    // Only check shell layout here. Both speed displays share the main window's snapshot poll.
    internal async void Start()
    {
        do
        {
            var slot = await Task.Run(TaskbarLayout.FindSlot);
            if (_closed) return;
            Apply(slot);
        } while (await _layout.WaitForNextTickAsync());
    }

    internal void Apply(TaskbarLayout.Slot? slot)
    {
        if (slot is not { } place)
        {
            if (IsVisible) Hide();
            return;
        }
        ApplyPalette(place.Light, SystemParameters.HighContrast);
        if (IsVisible && !place.Covered && _position == place.Bounds) return;

        var handle = new WindowInteropHelper(this).EnsureHandle();
        var bounds = place.Bounds;
        // Keep the shell's pixel coordinates, including for a vertical bar or a non-100% display.
        if (SetWindowPos(handle, -1 /* HWND_TOPMOST */, bounds.X, bounds.Y, bounds.Width, bounds.Height,
            0x0010 /* SWP_NOACTIVATE */))
        {
            _position = bounds;
            if (!IsVisible) Show();
        }
    }

    private void ApplyPalette(bool light, bool contrast)
    {
        if (_palette == (light, contrast)) return;
        _palette = (light, contrast);
        if (contrast)
        {
            Panel.Background = System.Windows.SystemColors.WindowBrush;
            Foreground = DownArrow.Stroke = UpArrow.Stroke = System.Windows.SystemColors.WindowTextBrush;
            return;
        }
        // Windows' taskbar theme is independent of the app theme.
        var palette = ThemeManager.Palette(light ? AppTheme.Light : AppTheme.Dark);
        Panel.Background = new SolidColorBrush(light ? Color.FromArgb(164, 255, 255, 255) : Color.FromArgb(136, 12, 17, 24));
        Foreground = new SolidColorBrush(palette["TextBrush"]);
        DownArrow.Stroke = new SolidColorBrush(palette["DownloadBrush"]);
        UpArrow.Stroke = new SolidColorBrush(palette["UploadBrush"]);
    }

    private void OnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left) _restore();
    }

    private void OnRightClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        _menu();
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _layout.Dispose();
        base.OnClosed(e);
    }

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
}
