using System.Buffers.Binary;
using System.ComponentModel;
using System.Net;
using OpenNetLimit.Core;
using OpenNetLimit.Core.Interfaces;
using OpenNetLimit.Core.Models;

namespace OpenNetLimit.Engine.Monitoring;

/// <summary>
/// Counts the Microsoft-Windows-Kernel-Network manifest's send and receive events, not raw packets.
/// The PID in the payload owns the traffic. The thread in the ETW header may be a system worker.
/// </summary>
public sealed class EtwNetworkMonitor : IDisposable
{
    // Unlike classic kernel tracing, these are manifest event IDs, not opcodes. The opcodes
    // alone can't distinguish v4 from v6. Don't double count TCP retransmit or copy events.
    private const ushort TcpSend4 = 10, TcpReceive4 = 11, TcpSend6 = 26, TcpReceive6 = 27;
    private const ushort UdpSend4 = 42, UdpReceive4 = 43, UdpSend6 = 58, UdpReceive6 = 59;
    private static readonly EtwProvider KernelNetwork = new("OpenNetLimit-Network",
        new Guid("7DD42A49-5329-4832-8DFD-43D979153A88"), 0x10 | 0x20,
        TcpSend4, TcpReceive4, TcpSend6, TcpReceive6, UdpSend4, UdpReceive4, UdpSend6, UdpReceive6);

    private readonly ITrafficMonitor _traffic;
    private readonly IServiceHosts? _services;
    private readonly Func<uint, string?> _pathOf;
    private readonly IEtwSession _session;
    private readonly ObservedConnectionLog _connections;
    private readonly ProxyListeners? _proxies;

    // Only the ProcessTrace thread accesses this. Avoid allocating an IPAddress per event without
    // keeping an unbounded list of peers. IPv4 and its IPv6-mapped form have the same scope.
    private readonly Dictionary<UInt128, (IPAddress Address, TrafficScope Scope)> _scopes = [];

    public static TrafficMonitor CreateTrafficMonitor(IServiceHosts services) =>
        new(TimeSpan.FromSeconds(1), rateLimiter: null, sampleOnTimer: true, services, HeldProcess.Hold,
            tokenCheck: ProcessToken.CheckCached) { Proxies = ProxyListeners.Shared };

    public EtwNetworkMonitor(ITrafficMonitor traffic, IServiceHosts services)
        : this(traffic, new WindowsEtwSession(KernelNetwork), ProcessImage.PathOf, services) { }

    internal EtwNetworkMonitor(ITrafficMonitor traffic, IEtwSession session, Func<uint, string?> pathOf,
        IServiceHosts? services = null, Func<long>? tickMs = null)
    {
        _traffic = traffic;
        _proxies = (traffic as TrafficMonitor)?.Proxies;
        _services = services;
        _pathOf = pathOf;
        _session = session;
        _connections = new ObservedConnectionLog(tickMs ?? (() => Environment.TickCount64));
    }

    public bool IsRunning => _session.IsRunning;

    public IReadOnlyList<ConnectionLogEntry> GetRecentConnectionLog() => _connections.GetRecent();

    /// <summary>Starts once, on service startup. Failure must never switch to interception.</summary>
    public void Start()
    {
        _services?.Refresh();
        var result = _session.Start(HandleEvent);
        if (!result.Started)
            throw result.DegradedReason is { } reason
                ? new Win32Exception((int)result.ErrorCode, reason)
                : new Win32Exception((int)result.ErrorCode);
    }

    public void Dispose() => _session.Dispose();

    private void HandleEvent(ushort id, byte version, ReadOnlySpan<byte> data)
    {
        // Version 0: DWORD PID, size; network-order daddr, saddr, dport, sport;
        // startime/endtime on TCP sends only; seqnum, connid. A wider connid can follow.
        int width = id switch
        {
            TcpSend4 or TcpReceive4 or UdpSend4 or UdpReceive4 => 4,
            TcpSend6 or TcpReceive6 or UdpSend6 or UdpReceive6 => 16,
            _ => 0
        };
        int ports = 8 + 2 * width;
        int connectionId = ports + 8 + (id is TcpSend4 or TcpSend6 ? 8 : 0);
        if (version != 0 || width == 0 || data.Length < connectionId + 4)
            return;
        uint pid = BinaryPrimitives.ReadUInt32LittleEndian(data);
        int size = BinaryPrimitives.ReadInt32LittleEndian(data[4..]);
        if (pid is 0 or uint.MaxValue || size <= 0)
            return;

        bool send = id is TcpSend4 or TcpSend6 or UdpSend4 or UdpSend6;
        var destination = data.Slice(8, width);
        var source = data.Slice(8 + width, width);
        var remote = send ? destination : source;
        var local = send ? source : destination;
        var remoteAddress = AddressKey(remote);
        var localAddress = AddressKey(local);
        var peer = Peer(remoteAddress, remote);
        var scope = remoteAddress == localAddress ? TrafficScope.All : peer.Scope;

        // TrafficMonitor holds the process until exit and removes it before the ID can be reused.
        // Cache neither names nor paths independently of that lifetime.
        var known = _traffic.GetProcessInfo(pid);
        string? path = known is null ? _pathOf(pid) : known.ProcessPath;
        string name = known?.ProcessName ?? ProcessNames.Normalize(Path.GetFileName(path))
            ?? (pid == 4 ? "System" : $"PID-{pid}");
        if (known is null)
            _services?.Resolve(pid, name);
        ushort dport = BinaryPrimitives.ReadUInt16BigEndian(data[ports..]);
        ushort sport = BinaryPrimitives.ReadUInt16BigEndian(data[(ports + 2)..]);
        bool tcp = id is TcpSend4 or TcpReceive4 or TcpSend6 or TcpReceive6;
        var protocol = tcp ? TransportProtocol.Tcp : TransportProtocol.Udp;
        bool client = false, listener = false;
        if (scope == TrafficScope.All && _proxies is not null)
        {
            // ETW sees both sockets: only the side facing a known listener represents app usage.
            client = _proxies.IsListener(protocol, peer.Address, send ? dport : sport);
            listener = !client && _proxies.IsListener(protocol, Peer(localAddress, local).Address, send ? sport : dport);
        }
        _traffic.RecordBytes(pid, name, listener ? 0 : size, send, path, scope: scope, viaProxy: client);
        if (scope == TrafficScope.Internet)
            _traffic.RecordInternetBytes(size, size, send);
        ulong socket = !tcp ? 0 : data.Length >= connectionId + 8
            ? BinaryPrimitives.ReadUInt64LittleEndian(data[connectionId..])
            : BinaryPrimitives.ReadUInt32LittleEndian(data[connectionId..]);
        var owner = known ?? _traffic.GetProcessInfo(pid);
        string route = ConnectionLogEntry.RouteOf(scope, client, listener || (scope == TrafficScope.Internet && owner?.IsProxy == true));
        _connections.Observe(new ObservedConnectionLog.Flow(pid, owner,
            tcp, socket, width == 16, localAddress, send ? sport : dport, remoteAddress, send ? dport : sport, route), name);
    }

    private static UInt128 AddressKey(ReadOnlySpan<byte> address) => address.Length == 4
        ? 0xffff00000000UL | BinaryPrimitives.ReadUInt32BigEndian(address)
        : BinaryPrimitives.ReadUInt128BigEndian(address);

    private (IPAddress Address, TrafficScope Scope) Peer(UInt128 key, ReadOnlySpan<byte> address)
    {
        if (_scopes.TryGetValue(key, out var peer))
            return peer;
        if (_scopes.Count >= 4096)
            _scopes.Clear();
        var ip = new IPAddress(address);
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        return _scopes[key] = (ip, PcLimitScope.ScopeOf(ip, loopback: false, pastALink: false));
    }
}
