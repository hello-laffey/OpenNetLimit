using OpenNetLimit.Core;
using OpenNetLimit.Core.Models;

namespace OpenNetLimit.Service.Storage;

internal enum HistoryReport { Hourly, Daily, Top }

/// <summary>Shared chart and ranking options for the local pipe and HTTP. Dates are inclusive UTC days.</summary>
internal sealed record HistoryQuery(string? Process = null, string? ProcessPath = null,
    int? Days = null, int? Hours = null, DateOnly? From = null, DateOnly? To = null, int? Limit = null, bool Csv = false)
{
    public string? Problem(HistoryReport report)
    {
        if (Days is <= 0 || (Days.HasValue && report == HistoryReport.Hourly))
            return "invalid days";
        if (Hours is <= 0 || (Hours.HasValue && report != HistoryReport.Hourly))
            return "invalid hours";
        if (Limit is <= 0 || (Limit.HasValue && report != HistoryReport.Top))
            return "invalid limit";
        if (From.HasValue || To.HasValue)
        {
            if (report == HistoryReport.Hourly || Days.HasValue)
                return "use from and to instead of days for daily stats or top processes";
            if (!From.HasValue || !To.HasValue || From > To)
                return "invalid date range: use from and to as inclusive UTC dates (yyyy-MM-dd), from <= to";
        }
        if (report == HistoryReport.Top && (Csv || Process is not null || ProcessPath is not null))
            return "process filters and CSV are available only for hourly and daily stats";
        return null;
    }

    public List<TrafficStatEntry> ReadChart(TrafficStatsDb stats, HistoryReport report)
    {
        var name = string.IsNullOrWhiteSpace(Process) ? null : ProcessNames.Normalize(Process);
        if (report == HistoryReport.Hourly)
            return stats.GetHourlyStats(name, Math.Min(Hours ?? 24, HistoryRetention.MaxHourlyDays * 24), ProcessPath);
        return From is { } from && To is { } to
            ? stats.GetDailyStats(name, from, to, ProcessPath)
            : stats.GetDailyStats(name, Math.Min(Days ?? 30, HistoryRetention.MaxDailyDays), ProcessPath);
    }

    public List<ProcessTotalEntry> ReadTop(TrafficStatsDb stats) => From is { } from && To is { } to
        ? stats.GetTopProcesses(from, to, Limit)
        : stats.GetTopProcesses(Math.Min(Days ?? 7, HistoryRetention.MaxDailyDays), Limit);
}
