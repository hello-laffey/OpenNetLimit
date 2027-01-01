using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Data;
using System.Windows.Markup;
using LiveChartsCore;
using LiveChartsCore.Defaults;
using LiveChartsCore.Painting;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using OpenNetLimit.Core;
using OpenNetLimit.Core.Models;
using OpenNetLimit.UI.Services;
using SkiaSharp;

namespace OpenNetLimit.UI.ViewModels;

public enum HistorySpan
{
    Custom = 0,
    Last24Hours = 1,
    Last7Days = 7,
    Last30Days = 30,
    Last90Days = 90,
    Last12Months = 365
}

public class HistoryViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly Func<string, Task<string?>> _sendCommand;
    private readonly Func<bool> _isConnected;
    private CancellationTokenSource? _loadCts;
    private readonly HistoryProgramCache _metadata = new();
    private int _chartRequest;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new EnumNameOrNumberConverter() }
    };

    private readonly ObservableCollection<ObservableValue> _receivedPoints = [];
    private readonly ObservableCollection<ObservableValue> _sentPoints = [];
    private readonly ObservableCollection<string> _labels = [];

    public ISeries[] HistorySeries { get; }

    private Paint? _tooltipBackgroundPaint;
    private Paint? _tooltipTextPaint;

    public Paint? TooltipBackgroundPaint
    {
        get => _tooltipBackgroundPaint;
        private set => SetField(ref _tooltipBackgroundPaint, value);
    }

    public Paint? TooltipTextPaint
    {
        get => _tooltipTextPaint;
        private set => SetField(ref _tooltipTextPaint, value);
    }

    public Axis[] HistoryYAxes { get; } =
    [
        new Axis
        {
            MinLimit = 0,
            ForceStepToMin = true
        }
    ];

    public Axis[] HistoryXAxes { get; }

    private readonly List<TopApplicationRow> _rows = [];
    public IReadOnlyList<TopApplicationRow> TopApplications => _rows;
    public ICollectionView TopApplicationsView => CollectionViewSource.GetDefaultView(_rows);

    public bool HasTopApplications => TopApplications.Count > 0;

    private bool _loadingChart;
    private bool _loadingTop;
    private bool _chartFailed;
    private bool _topFailed;

    public bool IsLoadingChart => _loadingChart && !HasChartData;
    public bool IsLoadingTop => _loadingTop && !HasTopApplications;

    public string? ChartEmptyText => HasChartData || _loadingChart ? null
        : EmptyReason(_chartFailed) ?? LocalizationManager.Text("History_ChartEmpty");

    public string? TopEmptyText => HasTopApplications || _loadingTop ? null
        : EmptyReason(_topFailed) ?? LocalizationManager.Text("History_TopAppsEmpty");

    private string? EmptyReason(bool failed) =>
        InvalidRange ? LocalizationManager.Text("History_InvalidRange")
        : !_isConnected() ? LocalizationManager.Text("Empty_NotConnected")
        : failed ? LocalizationManager.Text("History_LoadFailed")
        : null;

    internal void OnStateChanged()
    {
        foreach (var name in new[] { nameof(IsLoadingChart), nameof(IsLoadingTop), nameof(ChartEmptyText), nameof(TopEmptyText), nameof(Subtitle) })
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public XmlLanguage DateLanguage => XmlLanguage.GetLanguage(CultureInfo.CreateSpecificCulture(LocalizationManager.CurrentCultureCode).IetfLanguageTag);

    public bool HasChartData => _shown.Count > 0;

    /// <summary>
    /// How much of what the chart shows went over the internet and how much stayed on the local
    /// network. What a version older than the split counted is a figure of its own.
    /// </summary>
    public string Subtitle
    {
        get
        {
            if (_shown.Count == 0)
                return LocalizationManager.Text("History_Subtitle");
            var total = _shown.Sum(e => e.BytesReceived + e.BytesSent);
            if (_shown.All(e => e.InternetBytesReceived is null))
                return LocalizationManager.Format("History_NotSplit", ByteFormatting.FormatBytes(total));
            var internet = _shown.Sum(e => (e.InternetBytesReceived ?? 0) + (e.InternetBytesSent ?? 0));
            var local = _shown.Sum(e => (e.LocalBytesReceived ?? 0) + (e.LocalBytesSent ?? 0));
            var older = total - internet - local;
            return older > 0
                ? LocalizationManager.Format("History_SplitWithOlder", ByteFormatting.FormatBytes(internet),
                    ByteFormatting.FormatBytes(local), ByteFormatting.FormatBytes(older))
                : LocalizationManager.Format("History_Split", ByteFormatting.FormatBytes(internet), ByteFormatting.FormatBytes(local));
        }
    }

    public IReadOnlyList<HistoryTarget> Targets { get; private set; } = [HistoryTarget.All];
    private HistoryTarget _selectedTarget = HistoryTarget.All;
    private bool _updatingProcessList;

    public HistoryTarget SelectedTarget
    {
        get => _selectedTarget;
        set
        {
            // WPF briefly clears the selection as a new list is published.
            if (_updatingProcessList || value is null || !SetField(ref _selectedTarget, value))
                return;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedApplication)));
            if (_isConnected() && !InvalidRange)
                _ = LoadChartAsync(_loadCts?.Token ?? CancellationToken.None);
        }
    }

    public TopApplicationRow? SelectedApplication
    {
        get => _rows.FirstOrDefault(row => row.Target.Matches(_selectedTarget));
        set
        {
            if (value is not null)
                SelectedTarget = value.Target;
        }
    }

    private DateTime? _rangeStart = DateTime.UtcNow.Date;
    private DateTime? _rangeEnd = DateTime.UtcNow.Date;

    public DateTime? RangeStart
    {
        get => _rangeStart;
        set
        {
            if (SetField(ref _rangeStart, value?.Date))
                UseCustomRange();
        }
    }

    public DateTime? RangeEnd
    {
        get => _rangeEnd;
        set
        {
            if (SetField(ref _rangeEnd, value?.Date))
                UseCustomRange();
        }
    }

    public bool IsCustom
    {
        get => _selectedSpan == HistorySpan.Custom;
        set
        {
            if (value) SelectedSpan = HistorySpan.Custom;
        }
    }

    private bool InvalidRange => IsCustom && (RangeStart is null || RangeEnd is null || RangeStart > RangeEnd);

    private void UseCustomRange()
    {
        if (IsCustom)
            _ = LoadDataAsync();
        else
            IsCustom = true;
    }

    private HistorySpan _selectedSpan = HistorySpan.Last24Hours;
    public HistorySpan SelectedSpan
    {
        get => _selectedSpan;
        set
        {
            if (SetField(ref _selectedSpan, value))
            {
                OnSpanChanged();
                _ = LoadDataAsync();
            }
        }
    }

    public bool Is24Hours
    {
        get => _selectedSpan == HistorySpan.Last24Hours;
        set
        {
            if (value) SelectedSpan = HistorySpan.Last24Hours;
        }
    }

    public bool Is7Days
    {
        get => _selectedSpan == HistorySpan.Last7Days;
        set
        {
            if (value) SelectedSpan = HistorySpan.Last7Days;
        }
    }

    public bool Is30Days
    {
        get => _selectedSpan == HistorySpan.Last30Days;
        set
        {
            if (value) SelectedSpan = HistorySpan.Last30Days;
        }
    }

    public bool Is90Days
    {
        get => _selectedSpan == HistorySpan.Last90Days;
        set
        {
            if (value) SelectedSpan = HistorySpan.Last90Days;
        }
    }

    public bool Is12Months
    {
        get => _selectedSpan == HistorySpan.Last12Months;
        set
        {
            if (value) SelectedSpan = HistorySpan.Last12Months;
        }
    }

    private int _daysKept = HistoryRetention.Default.DailyDays;

    /// <summary>
    /// The days of daily totals the service keeps, 0 for all of them. 12 months is there to pick
    /// only when it can show more than 90 days does.
    /// </summary>
    public int DaysKept
    {
        get => _daysKept;
        set
        {
            if (!SetField(ref _daysKept, value))
                return;
            OnTwelveMonthsChanged();
            if (Is12Months && !CanShow12Months)
                SelectedSpan = HistorySpan.Last90Days;
        }
    }

    public bool CanShow12Months => _daysKept == HistoryRetention.Keep || _daysKept > (int)HistorySpan.Last90Days;

    /// <summary>Why 12 months can't be picked, or null when it can.</summary>
    public string? TwelveMonthsHint => CanShow12Months ? null : LocalizationManager.Format("History_Span12mHint", _daysKept);

    private void OnTwelveMonthsChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanShow12Months)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TwelveMonthsHint)));
    }

    private void OnSpanChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsCustom)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Is24Hours)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Is7Days)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Is30Days)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Is90Days)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Is12Months)));
    }

    /// <summary>What the chart shows, kept for Export, and the range it covers: hours for a day, months for a year, days for the rest.</summary>
    private IReadOnlyList<HistoryEntry> _shown = [];
    private HistorySpan _shownSpan = HistorySpan.Last24Hours;
    private bool ShownHourly => _shownSpan == HistorySpan.Last24Hours;

    /// <summary>The chart shows a range, so there's something to save.</summary>
    public bool CanExport => _shown.Count > 0;

    /// <summary>The file name Export suggests, which says whether the rows are hours, days or months.</summary>
    public string ExportFileName => _shownSpan switch
    {
        HistorySpan.Last24Hours => "opennetlimit-history-hourly.csv",
        HistorySpan.Last12Months => "opennetlimit-history-monthly.csv",
        _ => "opennetlimit-history-daily.csv"
    };

    private string? _exportMessage;

    /// <summary>Where the last export went, or why it couldn't be saved.</summary>
    public string? ExportMessage
    {
        get => _exportMessage;
        private set => SetField(ref _exportMessage, value);
    }

    /// <summary>How an export turned out, for the line beside the tabs.</summary>
    public event Action<Notice>? NoticeRaised;

    private bool _exportMessageIsError;
    public bool ExportMessageIsError
    {
        get => _exportMessageIsError;
        private set => SetField(ref _exportMessageIsError, value);
    }

    internal void Show(IReadOnlyList<HistoryEntry> entries, HistorySpan span)
    {
        _shown = entries;
        _shownSpan = span;
        DrawChart();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanExport)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasChartData)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ExportFileName)));
        OnStateChanged();
    }

    /// <summary>
    /// Draws what's shown in one unit, picked from the tallest bar, so the axis never mixes MB and GB.
    /// </summary>
    private void DrawChart()
    {
        _labels.Clear();
        _receivedPoints.Clear();
        _sentPoints.Clear();
        var largest = _shown.Count == 0 ? 0 : _shown.Max(e => Math.Max(e.BytesReceived, e.BytesSent));
        var (unit, name) = ChartUnit(largest);
        foreach (var entry in _shown)
        {
            _labels.Add(FormatLabel(entry.Period, ShownHourly, TimeZoneInfo.Local));
            _receivedPoints.Add(new ObservableValue(entry.BytesReceived / unit));
            _sentPoints.Add(new ObservableValue(entry.BytesSent / unit));
        }
        // The top grid line sits just over the tallest bar. The chart's own choice leaves a band empty above it.
        var step = AxisStep(largest / unit);
        HistoryYAxes[0].MinStep = step;
        HistoryYAxes[0].MaxLimit = Math.Max(1, Math.Ceiling(largest / unit / step)) * step;
        HistoryYAxes[0].Labeler = value => value.ToString("0.##", CultureInfo.CurrentCulture) + " " + name;
    }

    /// <summary>
    /// The gap between two grid lines in the chart's unit: 1, 2 or 5 times a power of ten, as small
    /// as it can be with no more than four lines above zero.
    /// </summary>
    internal static double AxisStep(double tallest)
    {
        for (var scale = 0.1; ; scale *= 10)
        {
            foreach (var digit in (double[])[1, 2, 5])
            {
                if (tallest <= 4 * digit * scale)
                    return digit * scale;
            }
        }
    }

    internal static (double Bytes, string Name) ChartUnit(long largest) => largest switch
    {
        >= 1024L * 1024 * 1024 => (1024.0 * 1024 * 1024, "GB"),
        >= 1024L * 1024 => (1024.0 * 1024, "MB"),
        _ => (1024.0, "KB")
    };

    /// <summary>
    /// Saves the range the chart shows to <paramref name="path"/> as CSV, with times in this PC's
    /// time zone, then says where it went or why it didn't. UTF-8 with a byte
    /// order mark, so Excel reads names outside ASCII right.
    /// </summary>
    public async Task ExportToAsync(string path)
    {
        var entries = _shown;
        try
        {
            await File.WriteAllTextAsync(path, FormatCsv(entries, ShownHourly, TimeZoneInfo.Local),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            ExportMessageIsError = false;
            var file = Path.GetFileName(path);
            ExportMessage = entries.Count == 1
                ? LocalizationManager.Format("History_ExportedOne", file)
                : LocalizationManager.Format("History_Exported", entries.Count, file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            ExportMessageIsError = true;
            ExportMessage = LocalizationManager.Format("History_ExportFailed", ex.Message);
        }
        NoticeRaised?.Invoke(new Notice(ExportMessage, ExportMessageIsError, ExportMessageIsError ? null : path));
    }

    public HistoryViewModel(PipeClient client)
        : this(command => client.SendCommandAsync(command), () => client.State == ConnectionState.Connected)
    {
    }

    internal HistoryViewModel(Func<string, Task<string?>> sendCommand, Func<bool> isConnected)
    {
        _sendCommand = sendCommand;
        _isConnected = isConnected;

        HistorySeries =
        [
            new ColumnSeries<ObservableValue>
            {
                Values = _receivedPoints,
                Name = LocalizationManager.Text("History_Received"),
                MaxBarWidth = 20
            },
            new ColumnSeries<ObservableValue>
            {
                Values = _sentPoints,
                Name = LocalizationManager.Text("History_Sent"),
                MaxBarWidth = 20
            }
        ];

        HistoryXAxes =
        [
            new Axis
            {
                Labels = _labels
            }
        ];

        ThemeManager.ThemeChanged += OnThemeChanged;
        TextScale.Changed += ApplyChartTheme;
        ApplyChartTheme();
        DrawChart();
    }

    internal void Relocalize()
    {
        if (HistorySeries.Length >= 2)
        {
            HistorySeries[0].Name = LocalizationManager.Text("History_Received");
            HistorySeries[1].Name = LocalizationManager.Text("History_Sent");
        }

        foreach (var row in _rows)
            row.RefreshLabels();
        UpdateTargets();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DateLanguage)));
        ExportMessage = null;
        ExportMessageIsError = false;
        OnTwelveMonthsChanged();
        DrawChart();
        OnStateChanged();
    }

    // Daily chart and table use the same calendar boundaries even if a refresh straddles UTC midnight.
    private sealed record Range(DateOnly? From = null, DateOnly? To = null, int? Days = null, int? Hours = null,
        string? Process = null, string? ProcessPath = null);

    private Range _range = new(Days: 1);

    internal static DateOnly FirstDay(HistorySpan span, DateOnly today) => span == HistorySpan.Last12Months
        ? new DateOnly(today.Year, today.Month, 1).AddMonths(-11)
        : today.AddDays(1 - (int)span);

    public async Task LoadDataAsync()
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;

        if (!_isConnected() || InvalidRange)
        {
            Clear();
            return;
        }

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var range = SelectedSpan switch
        {
            HistorySpan.Last24Hours => new Range(Days: 1),
            HistorySpan.Custom => new Range(DateOnly.FromDateTime(RangeStart!.Value), DateOnly.FromDateTime(RangeEnd!.Value)),
            _ => new Range(FirstDay(SelectedSpan, today), today)
        };
        _loadingTop = true;
        if (range != _range)
            ApplyTopEntries([]);
        _range = range;

        await LoadChartAsync(ct);
        if (ct.IsCancellationRequested) return;
        var response = await _sendCommand($"STATS_TOP {JsonSerializer.Serialize(range, JsonOptions)}");
        if (ct.IsCancellationRequested) return;
        var entries = ReadList<TopEntry>(response);
        _topFailed = entries is null;
        _loadingTop = false;
        ApplyTopEntries(entries ?? []);
        OnStateChanged();
    }

    // Selecting a different row changes just the chart, never the denominator or the ranking.
    private async Task LoadChartAsync(CancellationToken ct)
    {
        var request = ++_chartRequest;
        var span = SelectedSpan;
        var target = SelectedTarget;
        var query = (Is24Hours ? new Range(Hours: 24) : _range) with
        {
            Process = target.ProcessPath == string.Empty ? target.ProcessName : null,
            ProcessPath = target.ProcessPath
        };
        _loadingChart = true;
        Show([], span);
        var command = Is24Hours ? "STATS_HOURLY" : "STATS_DAILY";
        var response = await _sendCommand($"{command} {JsonSerializer.Serialize(query, JsonOptions)}");
        if (ct.IsCancellationRequested || request != _chartRequest) return;

        var entries = ReadList<HistoryEntry>(response);
        _chartFailed = entries is null;
        _loadingChart = false;
        if (span == HistorySpan.Last12Months && entries is not null)
            entries = ByMonth(entries);
        if (entries is not null && !string.IsNullOrEmpty(target.ProcessPath))
            foreach (var entry in entries)
                entry.ProcessPath = target.ProcessPath;
        Show(entries ?? [], span);
    }

    internal Task LoadMetadataAsync(TopApplicationRow row) =>
        row.ReadMetadataAsync(_metadata, _loadCts?.Token ?? CancellationToken.None);

    internal async Task<List<BandwidthRule>?> ReadRulesAsync()
    {
        var response = await _sendCommand("RULES");
        var rules = ReadList<BandwidthRule>(response);
        if (rules is null)
            NoticeRaised?.Invoke(new Notice(RulesViewModel.ErrorOf(response) ?? LocalizationManager.Text("Rules_NoService"), true));
        return rules;
    }

    /// <summary>The list a reply holds, or null for no reply, an error, or anything else that isn't one.</summary>
    private static List<T>? ReadList<T>(string? reply)
    {
        if (reply is null)
            return null;
        try
        {
            return JsonSerializer.Deserialize<List<T>>(reply, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public void Clear()
    {
        _loadCts?.Cancel();
        ++_chartRequest;
        _loadingChart = _loadingTop = _chartFailed = _topFailed = false;
        ApplyTopEntries([]);
        Show([], _selectedSpan);
    }

    internal void ApplyTopEntries(IReadOnlyList<TopEntry> entries)
    {
        BuildTopApplications(entries, _rows);
        TopApplicationsView.Refresh();
        UpdateTargets();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasTopApplications)));
    }

    private void UpdateTargets()
    {
        var targets = new List<HistoryTarget>(_rows.Count + 1) { HistoryTarget.All };
        foreach (var row in _rows)
            targets.Add(row.Target);

        // A previous selection outside this range remains available until the user changes it.
        var matched = targets.Find(_selectedTarget.Matches);
        if (matched is null)
            targets.Add(_selectedTarget);
        else
            _selectedTarget = matched;
        try
        {
            _updatingProcessList = true;
            Targets = targets;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Targets)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedTarget)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedApplication)));
        }
        finally
        {
            _updatingProcessList = false;
        }
    }

    internal static IReadOnlyList<TopApplicationRow> BuildTopApplications(IReadOnlyList<TopEntry> entries, List<TopApplicationRow>? rows = null)
    {
        rows ??= new List<TopApplicationRow>(entries.Count);
        rows.Clear();
        rows.EnsureCapacity(entries.Count);

        double grandTotal = 0;
        foreach (var entry in entries)
        {
            var down = Math.Max(0L, entry.TotalBytesReceived);
            var up = Math.Max(0L, entry.TotalBytesSent);
            grandTotal += down + up;
        }

        foreach (var entry in entries)
        {
            var down = Math.Max(0L, entry.TotalBytesReceived);
            var up = Math.Max(0L, entry.TotalBytesSent);
            rows.Add(new TopApplicationRow
            {
                Target = new HistoryTarget(entry.ProcessName, entry.ProcessPath ?? string.Empty),
                BytesReceived = down,
                BytesSent = up,
                SharePercent = grandTotal > 0 ? (down + up) * 100.0 / grandTotal : 0.0
            });
        }
        rows.Sort(static (left, right) =>
        {
            var byTotal = right.TotalBytes.CompareTo(left.TotalBytes);
            if (byTotal != 0) return byTotal;
            var byName = StringComparer.OrdinalIgnoreCase.Compare(left.ProcessName, right.ProcessName);
            return byName != 0 ? byName : StringComparer.OrdinalIgnoreCase.Compare(left.Target.ProcessPath, right.Target.ProcessPath);
        });
        return rows;
    }

    /// <summary>Daily totals added up per month, as "2026-12". A year of days is too many bars to read.</summary>
    private static List<HistoryEntry> ByMonth(List<HistoryEntry> days) => days
        .GroupBy(day => day.Period[..Math.Min(MonthFormat.Length, day.Period.Length)], StringComparer.Ordinal)
        .OrderBy(month => month.Key, StringComparer.Ordinal)
        .Select(month => new HistoryEntry
        {
            ProcessName = month.First().ProcessName,
            Period = month.Key,
            BytesReceived = month.Sum(day => day.BytesReceived),
            BytesSent = month.Sum(day => day.BytesSent),
            InternetBytesReceived = SumOfSplit(month, day => day.InternetBytesReceived),
            InternetBytesSent = SumOfSplit(month, day => day.InternetBytesSent),
            LocalBytesReceived = SumOfSplit(month, day => day.LocalBytesReceived),
            LocalBytesSent = SumOfSplit(month, day => day.LocalBytesSent)
        })
        .ToList();

    /// <summary>Null when none of the days is split, as the service says it for a day.</summary>
    private static long? SumOfSplit(IEnumerable<HistoryEntry> days, Func<HistoryEntry, long?> bytes) =>
        days.Any(day => bytes(day) is not null) ? days.Sum(bytes) : null;

    private const string MonthFormat = "yyyy-MM";

    private const string CsvHeader = "process_name,period_utc,start_local,end_local,bytes_received,bytes_sent,"
        + "internet_received,internet_sent,local_received,local_sent,process_path";

    /// <summary>
    /// The entries as CSV: the service's own columns (its <c>?format=csv</c>) plus when each
    /// period starts and ends in <paramref name="zone"/>. The service counts in UTC hours and
    /// days, so a day runs from the hour UTC midnight is here to the same hour the next day.
    /// Text a spreadsheet would run as a formula is written as text, like the service does.
    /// </summary>
    internal static string FormatCsv(IReadOnlyList<HistoryEntry> entries, bool hourly, TimeZoneInfo zone)
    {
        var csv = new StringBuilder(CsvHeader).Append("\r\n");
        foreach (var entry in entries)
        {
            var span = LocalSpan(entry.Period, hourly, zone);
            csv.Append(CsvText(entry.ProcessName)).Append(',')
                .Append(CsvText(entry.Period)).Append(',')
                .Append(span is { } start ? LocalText(start.Start) : string.Empty).Append(',')
                .Append(span is { } end ? LocalText(end.End) : string.Empty).Append(',')
                .Append(entry.BytesReceived.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(entry.BytesSent.ToString(CultureInfo.InvariantCulture));
            // Empty where the period isn't split.
            foreach (var part in new[] { entry.InternetBytesReceived, entry.InternetBytesSent, entry.LocalBytesReceived, entry.LocalBytesSent })
                csv.Append(',').Append(part?.ToString(CultureInfo.InvariantCulture));
            csv.Append(',').Append(CsvText(entry.ProcessPath ?? string.Empty)).Append("\r\n");
        }
        return csv.ToString();
    }

    /// <summary>
    /// When a period the service names ("2026-12-18T14" for an hour, "2026-12-18" for a day,
    /// both UTC) or a month of its days ("2026-12") starts and ends in <paramref name="zone"/>.
    /// Null when it isn't one of those.
    /// </summary>
    internal static (DateTime Start, DateTime End)? LocalSpan(string period, bool hourly, TimeZoneInfo zone)
    {
        bool monthly = !hourly && period.Length == MonthFormat.Length;
        if (!DateTime.TryParseExact(period, hourly ? "yyyy-MM-dd'T'HH" : monthly ? MonthFormat : "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var start))
            return null;
        if (start.Date == DateTime.MaxValue.Date || monthly && start is { Year: 9999, Month: 12 })
            return null;
        var end = hourly ? start.AddHours(1) : monthly ? start.AddMonths(1) : start.AddDays(1);
        return (TimeZoneInfo.ConvertTimeFromUtc(start, zone), TimeZoneInfo.ConvertTimeFromUtc(end, zone));
    }

    private static string LocalText(DateTime time) => time.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    /// <summary>
    /// A CSV cell. A process name is whatever its program file is called, so one starting with
    /// = + - @ would run as a formula in Excel or Sheets. A leading quote makes it text.
    /// </summary>
    private static string CsvText(string value)
    {
        if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
            value = "'" + value;
        if (value.IndexOfAny([',', '"', '\r', '\n']) < 0)
            return value;
        return "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    /// <summary>
    /// The chart's label for a period: the hour in <paramref name="zone"/>, the day or the month,
    /// the way the language writes them ("9 AM", "Dec 18" and "Dec 2026", or "9:00" and "18 dic").
    /// </summary>
    internal static string FormatLabel(string period, bool isHourly, TimeZoneInfo zone, CultureInfo? culture = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        var dates = culture.DateTimeFormat;
        if (isHourly && LocalSpan(period, hourly: true, zone) is { } hour)
            return hour.Start.ToString(dates.ShortTimePattern.Contains('h') && hour.Start.Minute == 0
                ? HourPattern(dates.ShortTimePattern)
                : dates.ShortTimePattern, culture);
        if (!isHourly && DateTime.TryParseExact(period, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            return day.ToString(dates.MonthDayPattern.Replace("MMMM", "MMM", StringComparison.Ordinal), culture);
        if (!isHourly && DateTime.TryParseExact(period, MonthFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var month))
            return month.ToString(dates.YearMonthPattern.Replace("MMMM", "MMM", StringComparison.Ordinal), culture);
        return period;
    }

    /// <summary>
    /// A 12-hour clock without its minutes: "h:mm tt" to "h tt". Windows puts a narrow space before
    /// the AM, which the chart's font may not have.
    /// </summary>
    private static string HourPattern(string shortTime) =>
        shortTime.Replace(":mm", string.Empty, StringComparison.Ordinal).Replace((char)0x202F, ' ');

    private void OnThemeChanged(AppTheme _)
    {
        ApplyChartTheme();
    }

    private void ApplyChartTheme()
    {
        var labelPaint = new SolidColorPaint(ThemeManager.GetChartColor("MutedTextBrush"));
        var gridPaint = new SolidColorPaint(ThemeManager.GetChartColor("GridLineBrush")) { StrokeThickness = 1 };

        if (HistorySeries.Length >= 2)
        {
            if (HistorySeries[0] is ColumnSeries<ObservableValue> recv)
                recv.Fill = new SolidColorPaint(ThemeManager.GetChartColor("DownloadBrush", 0xE6));
            if (HistorySeries[1] is ColumnSeries<ObservableValue> sent)
                sent.Fill = new SolidColorPaint(ThemeManager.GetChartColor("UploadBrush", 0xE6));
        }

        TooltipBackgroundPaint = new SolidColorPaint(ThemeManager.GetChartColor("SurfaceRaisedBrush"));
        TooltipTextPaint = new SolidColorPaint(ThemeManager.GetChartColor("TextBrush"));

        foreach (var axis in HistoryYAxes)
        {
            axis.TextSize = TrafficChartViewModel.AxisTextSize * TextScale.Factor;
            axis.LabelsPaint = labelPaint;
            axis.NamePaint = labelPaint;
            axis.SeparatorsPaint = gridPaint;
        }

        foreach (var axis in HistoryXAxes)
        {
            axis.TextSize = TrafficChartViewModel.AxisTextSize * TextScale.Factor;
            axis.LabelsPaint = labelPaint;
            axis.NamePaint = labelPaint;
        }
    }

    public void Dispose()
    {
        ThemeManager.ThemeChanged -= OnThemeChanged;
        TextScale.Changed -= ApplyChartTheme;
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;
        ++_chartRequest;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        return true;
    }

    internal sealed class HistoryEntry
    {
        public string? ProcessPath { get; set; }
        public string ProcessName { get; set; } = string.Empty;
        public string Period { get; set; } = string.Empty;
        public long BytesReceived { get; set; }
        public long BytesSent { get; set; }

        /// <summary>How much of the two above is split, all four null when none of it is.</summary>
        public long? InternetBytesReceived { get; set; }
        public long? InternetBytesSent { get; set; }
        public long? LocalBytesReceived { get; set; }
        public long? LocalBytesSent { get; set; }
    }

    internal sealed class TopEntry
    {
        public string? ProcessPath { get; set; }
        public string ProcessName { get; set; } = string.Empty;
        public long TotalBytesReceived { get; set; }
        public long TotalBytesSent { get; set; }
    }
}
