using System.Diagnostics;

namespace OpenNetLimit.CLI;

internal static class MemoryCommand
{
    private const long MiB = 1024 * 1024;

    // Compare low-water marks, not peaks from a busy period or from waiting for a GC.
    // A warning is a reason to investigate, not proof of a leak.
    internal sealed class Trend
    {
        private long _minimum = long.MaxValue;
        private long _older = long.MaxValue, _previous = long.MaxValue;
        private int _samples;

        internal bool Record(long bytes)
        {
            _minimum = Math.Min(_minimum, bytes);
            if (++_samples < 10) return false;
            bool rising = _older < _previous && _previous < _minimum && _minimum - _older >= 32 * MiB;
            _older = _previous;
            _previous = _minimum;
            _minimum = long.MaxValue;
            _samples = 0;
            return rising;
        }
    }

    internal static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error)
    {
        if (args is not ([] or ["--watch"]))
        {
            error.WriteLine("Usage: onl memory [--watch]");
            return 1;
        }

        using var timer = args.Length == 0 ? null : new PeriodicTimer(TimeSpan.FromMinutes(1));
        var trends = new Dictionary<int, Trend>();
        do
        {
            var now = DateTimeOffset.Now;
            var live = new HashSet<int>();
            foreach (string name in new[] { "OpenNetLimit.Service", "OpenNetLimit.UI" })
            {
                foreach (var process in Process.GetProcessesByName(name))
                {
                    using (process)
                    {
                        long rss, committed;
                        try
                        {
                            rss = process.WorkingSet64;
                            committed = process.PrivateMemorySize64;
                        }
                        catch (InvalidOperationException) { continue; } // Exited during enumeration.
                        live.Add(process.Id);
                        if (!trends.TryGetValue(process.Id, out var trend))
                            trends.Add(process.Id, trend = new Trend());
                        bool warn = trend.Record(committed);
                        output.WriteLine($"{now:yyyy-MM-dd HH:mm:ss zzz}  {name} PID {process.Id}  working set {rss / (double)MiB:F1} MiB  private commit {committed / (double)MiB:F1} MiB");
                        if (warn)
                            output.WriteLine($"Warning: {name} PID {process.Id}: private memory minima rose by at least 32 MiB across three 10-minute windows. Check for sustained growth under comparable load.");
                    }
                }
            }
            if (live.Count == 0) output.WriteLine($"{now:yyyy-MM-dd HH:mm:ss zzz}  No OpenNetLimit engine or UI running.");
            foreach (int pid in trends.Keys)
                if (!live.Contains(pid)) trends.Remove(pid);
        } while (timer is not null && await timer.WaitForNextTickAsync());
        return 0;
    }
}
