using System.ComponentModel;
using System.IO;
using System.Windows.Media;
using OpenNetLimit.Core;
using OpenNetLimit.Core.Models;
using OpenNetLimit.UI.Services;

namespace OpenNetLimit.UI.ViewModels;

/// <summary>Null path = all apps. Empty path = just the unresolved records for this name.</summary>
public sealed record HistoryTarget(string ProcessName, string? ProcessPath)
{
    public static HistoryTarget All { get; } = new(string.Empty, null);

    public string FileName => string.IsNullOrEmpty(ProcessPath) ? ProcessName : Path.GetFileName(ProcessPath);
    public string PathLabel => string.IsNullOrEmpty(ProcessPath) ? LocalizationManager.Text("History_NoPath") : ProcessPath;
    public string Label => ProcessPath is null ? LocalizationManager.Text("History_AllProcesses") : $"{FileName} — {PathLabel}";

    internal bool Matches(HistoryTarget other) => string.Equals(ProcessPath, other.ProcessPath, StringComparison.OrdinalIgnoreCase)
        && (ProcessPath != string.Empty || string.Equals(ProcessName, other.ProcessName, StringComparison.OrdinalIgnoreCase));
}

public sealed class TopApplicationRow : INotifyPropertyChanged
{
    public HistoryTarget Target { get; init; } = HistoryTarget.All;
    public string ProcessName => Target.ProcessName;
    public long BytesReceived { get; private set; }
    public long BytesSent { get; private set; }
    public long TotalBytes => BytesReceived + BytesSent;
    public double SharePercent { get; internal set; }

    private bool _unknown;
    private bool _isProxy;
    private long _proxyDown, _proxyUp;
    public bool HasProxyBadge => _isProxy || _proxyDown > 0 || _proxyUp > 0;
    public string? ProxyBadge => !HasProxyBadge ? null
        : LocalizationManager.Text(_isProxy ? "History_ProxyBadge" : "History_ForwardedBadge");
    public string? ProxyHint => !HasProxyBadge ? null
        : _isProxy ? LocalizationManager.Text("History_ProxyHint")
        : LocalizationManager.Format("History_ForwardedHint", ByteFormatting.FormatBytes(_proxyDown), ByteFormatting.FormatBytes(_proxyUp));

    internal bool UpdateTraffic(HistoryViewModel.TopEntry entry, long? total)
    {
        var down = entry.Ranked.Down ?? 0;
        var up = entry.Ranked.Up ?? 0;
        var unknown = entry.Ranked.Total is null;
        var share = total > 0 ? (down + up) * 100.0 / total.Value : 0;
        if (BytesReceived == down && BytesSent == up && SharePercent == share && _unknown == unknown
            && _isProxy == entry.IsProxy && _proxyDown == entry.ProxyBytesReceived && _proxyUp == entry.ProxyBytesSent)
            return false;
        BytesReceived = down;
        BytesSent = up;
        SharePercent = share;
        _unknown = unknown;
        _isProxy = entry.IsProxy;
        _proxyDown = entry.ProxyBytesReceived;
        _proxyUp = entry.ProxyBytesSent;
        RefreshLabels();
        return true;
    }

    public string DownloadedDisplay => _unknown ? "—" : ByteFormatting.FormatBytes(BytesReceived);
    public string UploadedDisplay => _unknown ? "—" : ByteFormatting.FormatBytes(BytesSent);
    public string TotalDisplay => _unknown ? "—" : ByteFormatting.FormatBytes(TotalBytes);
    public string ShareDisplay => _unknown ? "—" : string.Create(ByteFormatting.Numbers, $"{SharePercent:0.0}%");

    private HistoryProgramInfo? _info;
    private bool _reading;
    public ImageSource? AppIcon => _info?.Icon;
    public string? Description => _info?.Description;
    public string Vendor => _info?.Vendor ?? "—";
    public string Signature => _info?.Signature switch
    {
        0 => LocalizationManager.Text("History_Signed"),
        0x800B0100 => LocalizationManager.Text("History_NoSignature"), // TRUST_E_NOSIGNATURE
        null => "—",
        _ => LocalizationManager.Text("History_Unverified")
    };
    public string FileStatus => LocalizationManager.Text(FileStatusKey);
    private string FileStatusKey => _info?.State switch
    {
        HistoryFileState.Present => "History_FilePresent",
        HistoryFileState.Missing => "History_FileMissing",
        HistoryFileState.Unavailable => "History_FileUnavailable",
        _ => string.IsNullOrEmpty(Target.ProcessPath) ? "History_NoPath" : "History_Checking"
    };

    public bool CanSetLimit => _info?.State == HistoryFileState.Present
        && !BandwidthRule.IsServiceHost(ProcessNames.Normalize(ProcessName) ?? ProcessName, Target.ProcessPath);
    public string LimitHint => _info?.State != HistoryFileState.Present ? FileStatus
        : !CanSetLimit ? LocalizationManager.Text("Inline_ServiceHost")
        : LocalizationManager.Format("History_LimitPath", Target.ProcessPath!);

    internal async Task ReadMetadataAsync(HistoryProgramCache cache, CancellationToken cancellationToken)
    {
        if (_reading || _info is not null || string.IsNullOrEmpty(Target.ProcessPath))
            return;
        _reading = true;
        try
        {
            _info = await cache.ReadAsync(Target.ProcessPath, cancellationToken);
            if (!cancellationToken.IsCancellationRequested)
                RefreshLabels();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // A newer list has replaced this one.
        }
        finally
        {
            _reading = false;
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    internal void RefreshLabels() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
}
