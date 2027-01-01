using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Security;
using System.Security.Principal;
using Microsoft.Win32;
using OpenNetLimit.Core;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Interception;

namespace OpenNetLimit.Engine.Monitoring;

/// <summary>
/// The local endpoints through which applications reach a proxy. The two monitors share one
/// discovery pass at startup and one background poll thereafter. Neither reads Windows on a packet.
/// </summary>
internal sealed class ProxyListeners
{
    private static readonly Lazy<ProxyListeners> Instance = new(() => new ProxyListeners());
    public static ProxyListeners Shared => Instance.Value;

    private sealed record Snapshot(List<OpenSocket> Listeners, Dictionary<uint, string> Programs);
    private volatile Snapshot _snapshot = new([], []);
    private readonly Timer? _refresh;

    private ProxyListeners()
    {
        _refresh = new Timer(_ => Refresh());
        Refresh();
    }

    /// <summary>A fixed view of the listening sockets, their owners and enabled ProxyServer values.</summary>
    internal ProxyListeners(IReadOnlyList<OpenSocket> listeners, IReadOnlyDictionary<uint, string> processes,
        params string[] proxyServers)
    {
        var configured = new HashSet<IPEndPoint>();
        foreach (var server in proxyServers)
            AddServers(server, configured);
        _snapshot = Discover(listeners, processes, configured);
    }

    public bool IsListener(TransportProtocol protocol, IPAddress address, ushort port)
    {
        // Normally zero or one data port. Test it before looking at the address. Mapped aliases
        // are added when publishing the snapshot, not allocated on every IPv4-over-IPv6 packet.
        foreach (var socket in _snapshot.Listeners)
        {
            if (socket.LocalPort == port && socket.Protocol == protocol && IsLoopback(address)
                && Covers(socket.LocalAddress, address))
                return true;
        }
        return false;
    }

    private static bool IsLoopback(IPAddress address)
    {
        // IPAddress.IsLoopback recognizes ::ffff:127.0.0.1 but not all of mapped 127/8.
        if (!address.IsIPv4MappedToIPv6)
            return IPAddress.IsLoopback(address);
        Span<byte> bytes = stackalloc byte[16];
        return address.TryWriteBytes(bytes, out _) && bytes[12] == 127;
    }

    public bool IsProxy(uint pid, string processName)
    {
        if (!_snapshot.Programs.TryGetValue(pid, out var owner))
            return false;
        // Windows can give the ID to a different program between polls.
        var name = processName.AsSpan();
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            name = name[..^4];
        return name.Equals(owner, StringComparison.OrdinalIgnoreCase);
    }

    private void Refresh()
    {
        try
        {
            var configured = ReadSettings();
            var processes = new Dictionary<uint, string>();
            foreach (var process in RunningProcesses.Read())
            {
                if (configured.Count != 0 || KnownCore(process.Name))
                    processes[process.ProcessId] = process.Name;
            }
            // Most PCs have neither a local system proxy nor a proxy core. Skip all socket tables there.
            _snapshot = processes.Count == 0 ? new([], []) : Discover(OsSocketTable.ReadListeners(), processes, configured);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or UnauthorizedAccessException or SecurityException or IOException)
        {
            // Keep the last complete snapshot if a table is unavailable or changes too fast to read.
        }
        finally
        {
            // One process-lifetime timer. Rearming after each read prevents overlapping refreshes.
            _refresh?.Change(TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan);
        }
    }

    private static Snapshot Discover(IReadOnlyList<OpenSocket> sockets, IReadOnlyDictionary<uint, string> processes,
        HashSet<IPEndPoint> configured)
    {
        var result = new Snapshot([], []);
        var configuredOwners = new HashSet<uint>();
        var proxyPorts = new HashSet<(uint ProcessId, ushort Port)>();
        if (configured.Count != 0)
        {
            foreach (var socket in sockets)
            {
                if (socket.Protocol != TransportProtocol.Tcp)
                    continue;
                foreach (var endpoint in configured)
                {
                    if (socket.LocalPort == endpoint.Port && Covers(Normalize(socket.LocalAddress), endpoint.Address))
                    {
                        configuredOwners.Add(socket.ProcessId);
                        proxyPorts.Add((socket.ProcessId, socket.LocalPort));
                        break;
                    }
                }
            }
        }

        // Use known cores even with the system proxy off (e.g. an app's own SOCKS setting). If
        // Windows names a port for this process, don't infer that its other ports forward data:
        // the same program often serves a dashboard, DNS and a control API.
        foreach (var socket in sockets)
        {
            if (socket.Protocol != TransportProtocol.Tcp || configuredOwners.Contains(socket.ProcessId)
                || socket.LocalPort is 0 or 53 or 1053 or 5353 or 9090 or 9091 or 9097 or 10085 or 10813
                || !processes.TryGetValue(socket.ProcessId, out var name) || !KnownCore(ProcessNames.Normalize(name)!))
                continue;
            if (LocalBinding(Normalize(socket.LocalAddress)))
                proxyPorts.Add((socket.ProcessId, socket.LocalPort));
        }

        foreach (var socket in sockets)
        {
            // UDP has no listening state. Only take a binding paired with the proxy's TCP data
            // port, never its outbound UDP sockets on ephemeral ports.
            if (socket.Protocol is not (TransportProtocol.Tcp or TransportProtocol.Udp)
                || !proxyPorts.Contains((socket.ProcessId, socket.LocalPort))
                || !processes.TryGetValue(socket.ProcessId, out var name))
                continue;
            var address = Normalize(socket.LocalAddress);
            if (!LocalBinding(address))
                continue;
            result.Programs[socket.ProcessId] = ProcessNames.Normalize(name)!;
            result.Listeners.Add(socket with { LocalAddress = address });
            if (address.AddressFamily == AddressFamily.InterNetwork && !address.Equals(IPAddress.Any))
                result.Listeners.Add(socket with { LocalAddress = address.MapToIPv6() });
        }
        return result;
    }

    private static IPAddress Normalize(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static bool LocalBinding(IPAddress address) =>
        IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any);

    private static bool Covers(IPAddress bound, IPAddress target) =>
        bound.Equals(target) || bound.Equals(IPAddress.IPv6Any) || (bound.Equals(IPAddress.Any)
            && (target.AddressFamily == AddressFamily.InterNetwork || target.IsIPv4MappedToIPv6));

    private static readonly HashSet<string> Cores = new(StringComparer.OrdinalIgnoreCase)
    {
        "clash", "clash-meta", "clash.meta", "clash-premium", "clash-rs", "mihomo", "verge-mihomo", "verge-mihomo-alpha",
        "v2ray", "xray", "sing-box", "sing_box", "shadowsocks", "ss-local", "sslocal", "trojan", "hysteria", "hysteria2"
    };

    private static bool KnownCore(string name) => Cores.Contains(name)
        || name.StartsWith("mihomo-windows-", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("clash-windows-", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("clash-meta-windows-", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("clash.meta-windows-", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("clash-win64", StringComparison.OrdinalIgnoreCase);

    private static HashSet<IPEndPoint> ReadSettings()
    {
        const string settings = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
        var servers = new HashSet<IPEndPoint>();
        using var identity = WindowsIdentity.GetCurrent();
        if (!identity.IsSystem)
            Read(Registry.CurrentUser, settings);
        else
        {
            // HKCU of LocalSystem isn't the desktop user's hive. Include signed-in domain,
            // local and Entra ID users, not their separate *_Classes hives.
            foreach (var sid in Registry.Users.GetSubKeyNames())
            {
                if ((sid.StartsWith("S-1-5-21-", StringComparison.Ordinal) || sid.StartsWith("S-1-12-1-", StringComparison.Ordinal))
                    && !sid.EndsWith("_Classes", StringComparison.OrdinalIgnoreCase))
                    Read(Registry.Users, sid + @"\" + settings);
            }
        }
        return servers;

        void Read(RegistryKey root, string path)
        {
            try
            {
                using var key = root.OpenSubKey(path);
                if (key?.GetValue("ProxyEnable") is 1 && key.GetValue("ProxyServer") is string value)
                    AddServers(value, servers);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                // One unreadable hive or a concurrent sign-out mustn't hide the other users' proxies.
            }
        }
    }

    private static void AddServers(string value, HashSet<IPEndPoint> servers)
    {
        // WinINet accepts a single endpoint or a semicolon-separated list like
        // http=127.0.0.1:7890;https=localhost:7890;socks=[::1]:1080. Never resolve names.
        foreach (var range in value.AsSpan().Split(';'))
        {
            var server = value.AsSpan(range).Trim();
            server = server[(server.IndexOf('=') + 1)..].TrimStart();
            int scheme = server.IndexOf("://", StringComparison.Ordinal);
            if (scheme >= 0)
                server = server[(scheme + 3)..];
            if (server.StartsWith("localhost:", StringComparison.OrdinalIgnoreCase))
            {
                if (ushort.TryParse(server[10..], out var port) && port != 0)
                {
                    servers.Add(new IPEndPoint(IPAddress.Loopback, port));
                    servers.Add(new IPEndPoint(IPAddress.IPv6Loopback, port));
                }
            }
            else if (IPEndPoint.TryParse(server, out var endpoint) && endpoint.Port != 0)
            {
                endpoint.Address = Normalize(endpoint.Address);
                if (IPAddress.IsLoopback(endpoint.Address))
                    servers.Add(endpoint);
            }
        }
    }
}
