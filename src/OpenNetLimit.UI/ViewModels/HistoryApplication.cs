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
    public long BytesReceived { get; init; }
    public long BytesSent { get; init; }
    public long TotalBytes => BytesReceived + BytesSent;
    public double SharePercent { get; init; }

    public string DownloadedDisplay => ByteFormatting.FormatBytes(BytesReceived);
    public string UploadedDisplay => ByteFormatting.FormatBytes(BytesSent);
    public string TotalDisplay => ByteFormatting.FormatBytes(TotalBytes);
    public string ShareDisplay => string.Create(ByteFormatting.Numbers, $"{SharePercent:0.0}%");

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
