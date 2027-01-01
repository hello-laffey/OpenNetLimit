using OpenNetLimit.Core.Models;

namespace OpenNetLimit.Service.Storage;

/// <summary>The same per-app breakdown as history, from the engine's cumulative counters.</summary>
internal static class SessionTraffic
{
    internal static List<ProcessTotalEntry> Top(IReadOnlyList<ProcessTrafficInfo> totals)
    {
        var byPath = new Dictionary<string, ProcessTotalEntry>(StringComparer.OrdinalIgnoreCase);
        var withoutPath = new Dictionary<string, ProcessTotalEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var info in totals)
        {
            long down = info.TotalBytesReceived, up = info.TotalBytesSent;
            long proxyDown = info.ProxyBytesReceived, proxyUp = info.ProxyBytesSent;
            if (down == 0 && up == 0 && proxyDown == 0 && proxyUp == 0)
                continue;

            var path = info.ProcessPath ?? string.Empty;
            var apps = path.Length == 0 ? withoutPath : byPath;
            var key = path.Length == 0 ? info.ProcessName : path;
            if (!apps.TryGetValue(key, out var row))
            {
                row = new ProcessTotalEntry
                {
                    ProcessName = info.ProcessName,
                    ProcessPath = path,
                    LocalBytesReceived = 0,
                    LocalBytesSent = 0,
                    InternetBytesReceived = 0,
                    InternetBytesSent = 0,
                    ExternalBytesReceived = 0,
                    ExternalBytesSent = 0
                };
                apps.Add(key, row);
            }
            else
            {
                // Like MIN(name) and MIN(path) in history, independent of PID order.
                if (string.CompareOrdinal(info.ProcessName, row.ProcessName) < 0)
                    row.ProcessName = info.ProcessName;
                if (string.CompareOrdinal(path, row.ProcessPath) < 0)
                    row.ProcessPath = path;
            }

            // Live counters can advance between reads. Never give a part more than the whole.
            long localDown = Math.Min(down, info.LocalBytesReceived);
            long localUp = Math.Min(up, info.LocalBytesSent);
            row.TotalBytesReceived += down;
            row.TotalBytesSent += up;
            row.LocalBytesReceived += localDown;
            row.LocalBytesSent += localUp;
            row.InternetBytesReceived += down - localDown;
            row.InternetBytesSent += up - localUp;
            row.ExternalBytesReceived += Math.Max(0, down - localDown - info.RepeatedBytesReceived);
            row.ExternalBytesSent += Math.Max(0, up - localUp - info.RepeatedBytesSent);
            row.ProxyBytesReceived += proxyDown;
            row.ProxyBytesSent += proxyUp;
            row.IsProxy |= info.IsProxy;
        }

        List<ProcessTotalEntry> rows = [.. byPath.Values, .. withoutPath.Values];
        rows.Sort(static (a, b) =>
        {
            int order = Usage(b).CompareTo(Usage(a));
            if (order != 0)
                return order;
            order = StringComparer.OrdinalIgnoreCase.Compare(a.ProcessName, b.ProcessName);
            return order != 0 ? order : StringComparer.OrdinalIgnoreCase.Compare(a.ProcessPath, b.ProcessPath);
        });
        return rows;
    }

    private static long Usage(ProcessTotalEntry row) =>
        row.TotalBytesReceived + row.TotalBytesSent + row.ProxyBytesReceived + row.ProxyBytesSent;
}
