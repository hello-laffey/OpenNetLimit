using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using OpenNetLimit.Core;
using OpenNetLimit.Core.Interfaces;
using OpenNetLimit.Core.Models;

namespace OpenNetLimit.Engine.Rules;

public class BandwidthAlertTracker
{
    private readonly ITrafficMonitor _trafficMonitor;
    private readonly List<BandwidthAlertRule> _rules = [];
    private readonly ConcurrentQueue<BandwidthAlertEvent> _events = new();
    public static readonly TimeSpan SampleInterval = TimeSpan.FromSeconds(5);
    private readonly Func<long> _ticks;
    private readonly Dictionary<string, long> _lastTriggered = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (long First, long Last, long Sample)> _streaks = new(StringComparer.OrdinalIgnoreCase);
    private long _sample;
    private readonly object _lock = new();
    private readonly object _trimLock = new();

    public const int MaxEvents = 500;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new EnumNameOrNumberConverter() }
    };

    public event Action<BandwidthAlertEvent>? OnAlert;

    /// <summary>Raised after an alert rule is added, changed or removed. Loading a file doesn't raise it.</summary>
    public event Action? OnRulesChanged;

    public BandwidthAlertTracker(ITrafficMonitor trafficMonitor) : this(trafficMonitor, () => Environment.TickCount64) { }

    internal BandwidthAlertTracker(ITrafficMonitor trafficMonitor, Func<long> ticks)
    {
        _trafficMonitor = trafficMonitor;
        _ticks = ticks;
    }

    public IReadOnlyList<BandwidthAlertRule> GetRules()
    {
        lock (_lock)
            return _rules.Select(CopyRule).ToList();
    }

    public BandwidthAlertRule? GetRule(Guid id)
    {
        lock (_lock)
            return _rules.FirstOrDefault(r => r.Id == id) is { } rule ? CopyRule(rule) : null;
    }

    /// <exception cref="ArgumentException">The alert could never go off. Nothing is changed.</exception>
    public void AddRule(BandwidthAlertRule rule)
    {
        lock (_lock)
        {
            Validate(rule, _rules.FirstOrDefault(r => r.Id == rule.Id));
            if (rule.Id == Guid.Empty)
                rule.Id = Guid.NewGuid();
            _rules.RemoveAll(r => r.Id == rule.Id);
            ResetRule(rule.Id);
            _rules.Add(CopyRule(rule));
        }
        OnRulesChanged?.Invoke();
    }

    /// <summary>
    /// Changes an alert that's still there. False when it was deleted since the caller read it: it
    /// stays deleted, as a limit does.
    /// </summary>
    /// <exception cref="ArgumentException">The alert could never go off. Nothing is changed.</exception>
    public bool TryUpdateRule(BandwidthAlertRule rule)
    {
        lock (_lock)
        {
            var index = _rules.FindIndex(r => r.Id == rule.Id);
            if (index < 0)
                return false;
            Validate(rule, _rules[index]);
            _rules[index] = CopyRule(rule);
            ResetRule(rule.Id);
        }
        OnRulesChanged?.Invoke();
        return true;
    }

    /// <summary>Puts <paramref name="rules"/> in place of every alert there is.</summary>
    /// <exception cref="ArgumentException">One of them could never go off. Nothing is changed.</exception>
    public void ReplaceRules(IReadOnlyList<BandwidthAlertRule> rules)
    {
        lock (_lock)
        {
            foreach (var rule in rules)
                Validate(rule, _rules.FirstOrDefault(r => r.Id == rule.Id));
            _rules.Clear();
            _lastTriggered.Clear();
            _streaks.Clear();
            foreach (var rule in rules)
            {
                var copy = CopyRule(rule);
                if (copy.Id == Guid.Empty || _rules.Exists(r => r.Id == copy.Id))
                    copy.Id = Guid.NewGuid();
                _rules.Add(copy);
            }
        }
        OnRulesChanged?.Invoke();
    }

    /// <param name="existing">The saved alert this one replaces. A value it already had isn't refused.</param>
    /// <exception cref="ArgumentException">The alert could never go off.</exception>
    public static void Validate(BandwidthAlertRule rule, BandwidthAlertRule? existing)
    {
        if (!Enum.IsDefined(rule.Direction) && rule.Direction != existing?.Direction)
            throw new ArgumentException(
                $"{rule.Direction} isn't a direction. Use one of: {string.Join(", ", Enum.GetNames<RuleDirection>())}.");
        if (rule.ThresholdBytesPerSecond <= 0 && rule.ThresholdBytesPerSecond != existing?.ThresholdBytesPerSecond)
            throw new ArgumentException("An alert needs a thresholdBytesPerSecond above 0.");
        if (rule.SustainedSeconds is < 0 or > 86400)
            throw new ArgumentException("sustainedSeconds must be between 0 and 86400.");
        if (rule.CooldownSeconds < 0 && rule.CooldownSeconds != existing?.CooldownSeconds)
            throw new ArgumentException("cooldownSeconds can't be negative.");
    }

    public void RemoveRule(Guid id)
    {
        bool removed;
        lock (_lock)
        {
            removed = _rules.RemoveAll(r => r.Id == id) > 0;
            if (removed) ResetRule(id);
        }
        if (removed)
            OnRulesChanged?.Invoke();
    }

    public IReadOnlyList<BandwidthAlertEvent> GetRecentEvents(int maxCount = 100)
    {
        var snapshot = _events.ToArray();
        var start = Math.Max(0, snapshot.Length - maxCount);
        return snapshot[start..].Select(CopyEvent).ToList();
    }

    private void ResetRule(Guid id)
    {
        string prefix = $"{id}:";
        foreach (var key in _lastTriggered.Keys)
            if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) _lastTriggered.Remove(key);
        foreach (var key in _streaks.Keys)
            if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) _streaks.Remove(key);
    }

    public void Update()
    {
        lock (_lock)
            if (_rules.Count == 0) return;

        var processes = _trafficMonitor.GetAllProcesses();
        List<BandwidthAlertEvent>? alerts = null;
        lock (_lock)
        {
            long now = _ticks();
            _sample++;
            long maxCooldown = 300;
            foreach (var rule in _rules)
            {
                if (!rule.Enabled) continue;
                maxCooldown = Math.Max(maxCooldown, rule.CooldownSeconds);
                if (rule.SustainedSeconds == 0)
                {
                    foreach (var process in processes)
                        if (rule.Matches(process))
                            Observe(rule, process, rule.GetObservedBytesPerSecond(process), now, ref alerts);
                    continue;
                }

                // An application's workers can come and go during a long upload.
                var apps = new Dictionary<string, (ProcessTrafficInfo Process, long Rate)>(StringComparer.OrdinalIgnoreCase);
                foreach (var process in processes)
                {
                    var rate = rule.GetObservedBytesPerSecond(process);
                    if (rate <= 0 || !rule.Matches(process)) continue;
                    var app = process.ProcessPath ?? process.ProcessName;
                    apps.TryGetValue(app, out var prior);
                    apps[app] = (process, prior.Rate + rate);
                }
                foreach (var (process, rate) in apps.Values)
                    Observe(rule, process, rate, now, ref alerts);
            }
            foreach (var (key, streak) in _streaks)
                if (streak.Sample != _sample) _streaks.Remove(key);
            foreach (var (key, last) in _lastTriggered)
                if (now - last > maxCooldown * 1000) _lastTriggered.Remove(key);
        }

        if (alerts is null) return;
        foreach (var alert in alerts)
        {
            _events.Enqueue(alert);
            lock (_trimLock)
            {
                while (_events.Count > MaxEvents && _events.TryDequeue(out _)) { }
            }
            NotifyAlert(alert);
        }
    }

    private void Observe(BandwidthAlertRule rule, ProcessTrafficInfo process, long observed, long now,
        ref List<BandwidthAlertEvent>? alerts)
    {
        if (observed < rule.ThresholdBytesPerSecond) return;
        var key = rule.SustainedSeconds > 0
            ? $"{rule.Id}:{process.ProcessPath ?? process.ProcessName}"
            : $"{rule.Id}:{process.ProcessId}:{process.ProcessPath ?? process.ProcessName}";
        if (rule.SustainedSeconds > 0)
        {
            // Do not count time spent asleep or a stalled sampler as continuous traffic.
            long first = _streaks.TryGetValue(key, out var streak) && now - streak.Last < 2 * SampleInterval.TotalMilliseconds
                ? streak.First : now;
            _streaks[key] = (first, now, _sample);
            if (now - first < rule.SustainedSeconds * 1000L) return;
        }
        if (_lastTriggered.TryGetValue(key, out var last) && now - last < Math.Max(1, rule.CooldownSeconds) * 1000L)
            return;
        _lastTriggered[key] = now;
        (alerts ??= []).Add(new BandwidthAlertEvent
        {
            RuleId = rule.Id,
            RuleName = string.IsNullOrWhiteSpace(rule.Name) ? "Bandwidth alert" : rule.Name,
            ProcessId = process.ProcessId,
            ProcessName = process.ProcessName,
            ProcessPath = process.ProcessPath,
            Direction = rule.Direction,
            ObservedBytesPerSecond = observed,
            ThresholdBytesPerSecond = rule.ThresholdBytesPerSecond,
            SustainedSeconds = rule.SustainedSeconds,
            Message = BuildMessage(rule, process, observed)
        });
    }

    private void NotifyAlert(BandwidthAlertEvent alert)
    {
        var handler = OnAlert;
        if (handler is null)
            return;
        foreach (var subscriber in handler.GetInvocationList().Cast<Action<BandwidthAlertEvent>>())
        {
            try
            {
                subscriber(alert);
            }
            catch (Exception ex)
            {
                Trace.TraceWarning($"A bandwidth alert handler failed: {ex}");
            }
        }
    }

    public void LoadRules(string filePath)
    {
        if (!File.Exists(filePath))
            return;

        var json = File.ReadAllText(filePath);
        var rules = JsonSerializer.Deserialize<List<BandwidthAlertRule?>>(json, JsonOptions) ?? [];
        lock (_lock)
        {
            _rules.Clear();
            _lastTriggered.Clear();
            _streaks.Clear();
            _rules.AddRange(rules.OfType<BandwidthAlertRule>().Select(CopyRule));
        }
    }

    public void SaveRules(string filePath)
    {
        List<BandwidthAlertRule> snapshot;
        lock (_lock)
            snapshot = _rules.Select(CopyRule).ToList();

        var dir = Path.GetDirectoryName(filePath);
        if (dir is not null)
            Directory.CreateDirectory(dir);

        var tempPath = filePath + ".tmp";
        File.WriteAllText(tempPath, JsonSerializer.Serialize(snapshot, JsonOptions));
        if (File.Exists(filePath))
            File.Replace(tempPath, filePath, null);
        else
            File.Move(tempPath, filePath);
    }

    private static string BuildMessage(BandwidthAlertRule rule, ProcessTrafficInfo process, long observed)
    {
        var name = string.IsNullOrWhiteSpace(rule.Name) ? "Bandwidth alert" : rule.Name;
        return $"{name}: {process.ProcessName} reached {ByteFormatting.FormatRate(observed)} (threshold {ByteFormatting.FormatRate(rule.ThresholdBytesPerSecond)})";
    }

    private static BandwidthAlertRule CopyRule(BandwidthAlertRule rule) =>
        new()
        {
            Id = rule.Id,
            Name = rule.Name,
            Enabled = rule.Enabled,
            ProcessName = rule.ProcessName,
            ProcessPath = rule.ProcessPath,
            Direction = rule.Direction,
            ThresholdBytesPerSecond = rule.ThresholdBytesPerSecond,
            CooldownSeconds = rule.CooldownSeconds,
            SustainedSeconds = rule.SustainedSeconds
        };

    private static BandwidthAlertEvent CopyEvent(BandwidthAlertEvent alert) =>
        new()
        {
            Id = alert.Id,
            RuleId = alert.RuleId,
            RuleName = alert.RuleName,
            ProcessId = alert.ProcessId,
            ProcessName = alert.ProcessName,
            ProcessPath = alert.ProcessPath,
            Direction = alert.Direction,
            ObservedBytesPerSecond = alert.ObservedBytesPerSecond,
            SustainedSeconds = alert.SustainedSeconds,
            ThresholdBytesPerSecond = alert.ThresholdBytesPerSecond,
            TriggeredAt = alert.TriggeredAt,
            Message = alert.Message
        };
}
