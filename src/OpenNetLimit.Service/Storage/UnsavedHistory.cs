using OpenNetLimit.Core.Models;

namespace OpenNetLimit.Service.Storage;

/// <summary>
/// Traffic the history database couldn't take yet, added up per app and UTC hour, so the next
/// write that works still puts it in the hour it moved in. Holds a set number of rows at most, so
/// a database that stays broken can't use up the memory: past it the oldest hour goes.
/// </summary>
internal sealed class UnsavedHistory(int maxRows = UnsavedHistory.DefaultMaxRows)
{
    /// <summary>
    /// A row is one executable in one hour. An hour with only speed samples also takes one slot.
    /// </summary>
    internal const int DefaultMaxRows = 10_000;

    private sealed class Hour
    {
        public readonly Dictionary<(string Name, string Path), ProcessUsageDelta> Apps = [];
        public long Download, Upload;
    }

    private readonly SortedDictionary<DateTime, Hour> _hours = [];

    public int Rows { get; private set; }

    /// <summary>The first and last hour some traffic was dropped from, or null while none was.</summary>
    public (DateTime First, DateTime Last)? DroppedHours { get; private set; }

    /// <summary>Keeps an interval that couldn't be written, dropping the oldest hours when there's no room for it.</summary>
    public void Add(TrafficUsageDelta usage)
    {
        var at = usage.Timestamp;
        var hour = new DateTime(at.Year, at.Month, at.Day, at.Hour, 0, 0, DateTimeKind.Utc);
        if (!_hours.TryGetValue(hour, out var bucket))
        {
            if (usage.LineDownloadBytesPerSecond == 0 && usage.LineUploadBytesPerSecond == 0
                && !usage.Processes.Any(TrafficStatsDb.HasUsage))
                return;
            if (!ReserveRow(hour))
                return;
            _hours[hour] = bucket = new Hour();
        }

        bucket.Download = Math.Max(bucket.Download, usage.LineDownloadBytesPerSecond);
        bucket.Upload = Math.Max(bucket.Upload, usage.LineUploadBytesPerSecond);
        var apps = bucket.Apps;
        foreach (var app in usage.Processes)
        {
            if (!TrafficStatsDb.HasUsage(app))
                continue;
            var key = (app.ProcessName, app.ProcessPath ?? string.Empty);
            if (apps.TryGetValue(key, out var kept))
            {
                apps[key] = kept with
                {
                    BytesReceived = kept.BytesReceived + app.BytesReceived,
                    BytesSent = kept.BytesSent + app.BytesSent,
                    LocalBytesReceived = kept.LocalBytesReceived + app.LocalBytesReceived,
                    LocalBytesSent = kept.LocalBytesSent + app.LocalBytesSent,
                    RepeatedBytesReceived = kept.RepeatedBytesReceived + app.RepeatedBytesReceived,
                    RepeatedBytesSent = kept.RepeatedBytesSent + app.RepeatedBytesSent,
                    ProxyBytesReceived = kept.ProxyBytesReceived + app.ProxyBytesReceived,
                    ProxyBytesSent = kept.ProxyBytesSent + app.ProxyBytesSent,
                    IsProxy = kept.IsProxy || app.IsProxy
                };
                continue;
            }
            // The first app uses the slot already reserved for this hour.
            if (apps.Count == 0 || ReserveRow(hour))
                apps[key] = app with { ProcessId = 0 };
        }
    }

    /// <summary>What's kept as one interval per hour, each stamped with its hour.</summary>
    public IEnumerable<TrafficUsageDelta> ByHour() => _hours.Select(hour => new TrafficUsageDelta
    {
        Timestamp = hour.Key,
        Processes = [.. hour.Value.Apps.Values],
        TotalBytesReceived = hour.Value.Apps.Values.Sum(app => app.BytesReceived - app.RepeatedBytesReceived),
        TotalBytesSent = hour.Value.Apps.Values.Sum(app => app.BytesSent - app.RepeatedBytesSent),
        LineDownloadBytesPerSecond = hour.Value.Download,
        LineUploadBytesPerSecond = hour.Value.Upload
    });

    /// <summary>Forgets what's kept once it's written. <see cref="DroppedHours"/> stays, since those never will be.</summary>
    public void Clear()
    {
        _hours.Clear();
        Rows = 0;
    }

    public void Reset()
    {
        Clear();
        DroppedHours = null;
    }

    private bool ReserveRow(DateTime hour)
    {
        if (Rows >= maxRows && !DropOldestHourExcept(hour))
        {
            NoteDropped(hour);
            return false;
        }
        Rows++;
        return true;
    }

    private bool DropOldestHourExcept(DateTime current)
    {
        foreach (var (hour, bucket) in _hours)
        {
            if (hour == current)
                continue;
            Rows -= Math.Max(1, bucket.Apps.Count);
            _hours.Remove(hour);
            NoteDropped(hour);
            return true;
        }
        return false;
    }

    private void NoteDropped(DateTime hour) =>
        DroppedHours = DroppedHours is not { } dropped ? (hour, hour)
            : (hour < dropped.First ? hour : dropped.First, hour > dropped.Last ? hour : dropped.Last);
}
