using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using OpenNetLimit.Core.Models;

namespace OpenNetLimit.Engine.Monitoring;

public class ConnectionLogger
{
    private readonly ConcurrentQueue<ConnectionLogEntry> _entries = new();
    private readonly object _trimLock = new();
    private long _nextSequence;

    public const int MaxEntries = 10_000;

    public void Log(ConnectionLogEntry entry)
    {
        if (entry.Sequence == 0)
            entry.Sequence = Interlocked.Increment(ref _nextSequence);
        _entries.Enqueue(entry);

        // Move the Count check inside the lock to prevent TOCTOU over-trimming
        // under high concurrent throughput
        lock (_trimLock)
        {
            while (_entries.Count > MaxEntries && _entries.TryDequeue(out _)) { }
        }
    }

    public IReadOnlyList<ConnectionLogEntry> GetRecent(int maxCount = 100)
    {
        var snapshot = _entries.ToArray();
        var start = Math.Max(0, snapshot.Length - maxCount);
        return new ArraySegment<ConnectionLogEntry>(snapshot, start, snapshot.Length - start);
    }

    public int Count => _entries.Count;
}

/// <summary>
/// ETW reports traffic rather than connection lifetimes. Keep the first observation of each
/// conversation, starting another after an idle minute (including UDP and missing socket IDs).
/// The process object distinguishes owners even when Windows reuses both PID and endpoints.
/// </summary>
internal sealed class ObservedConnectionLog(Func<long> tickMs)
{
    internal readonly record struct Flow(uint Pid, ProcessTrafficInfo? Owner, bool Tcp, ulong Socket, bool IPv6,
        UInt128 LocalAddress, ushort LocalPort, UInt128 RemoteAddress, ushort RemotePort, string Route);

    private struct Observation
    {
        public Flow Flow;
        public string Name;
        public long LastSeenMs;
        public DateTime Timestamp;
        public ConnectionLogEntry? Entry;
    }

    private const int Capacity = 200;
    private readonly Observation[] _recent = new Observation[Capacity];
    private readonly Dictionary<Flow, int> _latest = new(Capacity);
    private long _sequence;

    public void Observe(in Flow flow, string name)
    {
        // Only the ProcessTrace thread touches the index and last-seen ticks. Repeated traffic
        // doesn't take the snapshot lock, format endpoints, or advance the clear watermark.
        long now = tickMs();
        if (_latest.TryGetValue(flow, out int index) && now - _recent[index].LastSeenMs < 60_000)
        {
            _recent[index].LastSeenMs = now;
            return;
        }

        lock (_recent)
        {
            int slot = (int)(_sequence % Capacity);
            ref var old = ref _recent[slot];
            // An older observation of the same tuple may have timed out before eviction.
            if (_sequence >= Capacity && _latest[old.Flow] == slot)
                _latest.Remove(old.Flow);
            old = new Observation { Flow = flow, Name = name, LastSeenMs = now, Timestamp = DateTime.UtcNow };
            _latest[flow] = slot;
            _sequence++;
        }
    }

    public IReadOnlyList<ConnectionLogEntry> GetRecent()
    {
        lock (_recent)
        {
            int count = (int)Math.Min(_sequence, Capacity);
            if (count == 0)
                return [];
            var entries = new ConnectionLogEntry[count];
            for (int i = 0; i < count; i++)
            {
                long offset = _sequence - count + i;
                ref var observation = ref _recent[offset % Capacity];
                ref readonly var flow = ref observation.Flow;
                entries[i] = observation.Entry ??= new ConnectionLogEntry
                {
                    Sequence = offset + 1,
                    Timestamp = observation.Timestamp,
                    ProcessId = flow.Pid,
                    ProcessName = observation.Name,
                    Action = "Observed",
                    Route = flow.Route,
                    Protocol = flow.Tcp ? "TCP" : "UDP",
                    LocalEndpoint = Endpoint(flow.LocalAddress, flow.LocalPort, flow.IPv6),
                    RemoteEndpoint = Endpoint(flow.RemoteAddress, flow.RemotePort, flow.IPv6)
                };
            }
            return entries;
        }
    }

    private static string Endpoint(UInt128 address, ushort port, bool ipv6)
    {
        Span<byte> bytes = stackalloc byte[16];
        BinaryPrimitives.WriteUInt128BigEndian(bytes, address);
        return new IPEndPoint(new IPAddress(ipv6 ? bytes : bytes[12..]), port).ToString();
    }
}

public class ConnectionLogEntry
{
    public long Sequence { get; set; }
    public DateTime Timestamp { get; init; } = DateTime.UtcNow;
    public uint ProcessId { get; init; }
    public string ProcessName { get; init; } = string.Empty;
    public string Action { get; init; } = string.Empty;
    public string Route { get; init; } = string.Empty;

    internal static string RouteOf(TrafficScope scope, bool viaProxy, bool isProxy) =>
        viaProxy ? "Proxy" : isProxy && scope != TrafficScope.Local ? "Forwarder"
            : scope == TrafficScope.Internet ? "Direct" : "Local";
    public string Protocol { get; init; } = string.Empty;
    public string LocalEndpoint { get; init; } = string.Empty;
    public string RemoteEndpoint { get; init; } = string.Empty;
    public string? RemoteDomain { get; init; }
    public string? RuleName { get; init; }
}
