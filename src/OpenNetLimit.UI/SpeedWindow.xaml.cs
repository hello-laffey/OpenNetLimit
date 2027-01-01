using System.ComponentModel;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using OpenNetLimit.UI.Services;
using OpenNetLimit.UI.ViewModels;
using Point = System.Windows.Point;

namespace OpenNetLimit.UI;

/// <summary>
/// The download and upload speeds in a small window that stays on top of the others. It opens only
/// when asked for, from the tray menu or Settings, never takes the keyboard from another program, and
/// comes back where it was left.
/// </summary>
public partial class SpeedWindow : Window
{
    /// <summary>How far it keeps from the screen's edges before it's been moved.</summary>
    internal const double EdgeGap = 16;

    private readonly MainViewModel _viewModel;
    private readonly Trend _download = new();
    private readonly Trend _upload = new();

    public SpeedWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        DataContext = _viewModel = viewModel;
        viewModel.PropertyChanged += OnReadingChanged;
        viewModel.SpeedsSampled += OnSample;
        UpdateReadings();
        var preferences = UiPreferences.Load();
        var place = Place(preferences.SpeedWindowLeft, preferences.SpeedWindowTop, MeasuredSize(), WindowFit.WorkAreas(this));
        Left = place.X;
        Top = place.Y;
    }

    protected override void OnClosed(EventArgs e)
    {
        _viewModel.PropertyChanged -= OnReadingChanged;
        _viewModel.SpeedsSampled -= OnSample;
        base.OnClosed(e);
    }

    private void OnReadingChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.TotalDownload):
                SetReading(DownloadNumber, DownloadUnit, _viewModel.TotalDownload);
                break;
            case nameof(MainViewModel.TotalUpload):
                SetReading(UploadNumber, UploadUnit, _viewModel.TotalUpload);
                break;
            case nameof(MainViewModel.IsServiceConnected):
                UpdateReadings();
                break;
        }
    }

    private void UpdateReadings()
    {
        SetReading(DownloadNumber, DownloadUnit, _viewModel.TotalDownload);
        SetReading(UploadNumber, UploadUnit, _viewModel.TotalUpload);
        if (!_viewModel.IsServiceConnected)
        {
            _download.Clear();
            _upload.Clear();
            DownloadLine.Data = UploadLine.Data = null;
        }
    }

    private void SetReading(Run number, Run unit, string rate)
    {
        // Keep the localized decimal separator and the exact units used on the main window.
        int split = _viewModel.IsServiceConnected ? rate.IndexOf(' ') : -1;
        number.Text = split < 0 ? "—" : rate[..split];
        var suffix = split < 0 ? ReadOnlySpan<char>.Empty : rate.AsSpan(split);
        if (!suffix.SequenceEqual(unit.Text))
            unit.Text = suffix.ToString();
    }

    private void OnSample(long down, long up)
    {
        if (!_viewModel.IsServiceConnected) return;
        _download.Add(down, DownloadLine);
        _upload.Add(up, UploadLine);
    }

    /// <summary>One moving scale per direction. Only samples seen by this window enter the trace.</summary>
    private sealed class Trend
    {
        private readonly long[] _values = new long[24];
        private int _next, _count, _idle;

        internal void Clear() => _next = _count = _idle = 0;

        internal void Add(long value, System.Windows.Shapes.Path line)
        {
            if (value == 0 && _idle == _values.Length) return;
            _idle = value == 0 ? _idle + 1 : 0;
            _values[_next] = value;
            _next = (_next + 1) % _values.Length;
            _count = Math.Min(_count + 1, _values.Length);
            // A few keepalive bytes shouldn't fill the graph like an active transfer.
            long peak = DisplayUnits.BytesPerKilobyte;
            for (int i = 0; i < _count; i++)
                peak = Math.Max(peak, _values[i]);

            // The two unstroked sides close the translucent fill without drawing a box.
            var trace = line.Data as StreamGeometry ?? new StreamGeometry();
            using (var pen = trace.Open())
            {
                double scale = 14.0 / peak;
                pen.BeginFigure(new Point(47, 17), isFilled: true, isClosed: false);
                for (int age = 0; age < _count; age++)
                {
                    long rate = _values[(_next + _values.Length - 1 - age) % _values.Length];
                    pen.LineTo(new Point(47 - age * 2, 16 - rate * scale), age != 0, false);
                }
                pen.LineTo(new Point(49 - _count * 2, 17), false, false);
            }
            if (line.Data is null) line.Data = trace;
        }
    }

    /// <summary>
    /// Where the window opens: where it was left, kept inside the screen it's on, or the main screen's
    /// bottom right corner when it hasn't been moved yet or the screen it was on is gone.
    /// </summary>
    internal static System.Windows.Point Place(double? left, double? top, System.Windows.Size size, IReadOnlyList<Rect> workAreas)
    {
        if (workAreas.Count == 0)
            return new System.Windows.Point(left ?? 0, top ?? 0);
        if (left is double x && top is double y)
        {
            var middle = new System.Windows.Point(x + size.Width / 2, y + size.Height / 2);
            foreach (var area in workAreas)
            {
                if (area.Contains(middle))
                {
                    return new System.Windows.Point(
                        Math.Max(area.Left, Math.Min(x, area.Right - size.Width)),
                        Math.Max(area.Top, Math.Min(y, area.Bottom - size.Height)));
                }
            }
        }
        var main = workAreas[0];
        return new System.Windows.Point(main.Right - size.Width - EdgeGap, main.Bottom - size.Height - EdgeGap);
    }

    /// <summary>The size it'll open at, which the window itself doesn't know until it's shown.</summary>
    private System.Windows.Size MeasuredSize()
    {
        if (Content is not FrameworkElement content)
            return new System.Windows.Size(Width, 0);
        var frame = BorderThickness;
        content.Measure(new System.Windows.Size(Math.Max(0, Width - frame.Left - frame.Right), double.PositiveInfinity));
        return new System.Windows.Size(Width, content.DesiredSize.Height + frame.Top + frame.Bottom);
    }

    /// <summary>Saves where it is now, for the next time it opens.</summary>
    internal void RememberPlace() =>
        UiPreferences.Save(UiPreferences.Load() with { SpeedWindowLeft = Left, SpeedWindowTop = Top });

    protected override void OnMouseLeftButtonDown(System.Windows.Input.MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (e.Handled || e.LeftButton != System.Windows.Input.MouseButtonState.Pressed)
            return;
        DragMove();
        RememberPlace();
    }

    /// <summary>Closed with its own button it stays closed, unlike when the app exits with it open.</summary>
    private void OnClose(object sender, RoutedEventArgs e)
    {
        UiPreferences.Save(UiPreferences.Load() with { SpeedWindowOpen = false });
        Close();
    }
}
