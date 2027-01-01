using System.Net;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Interception;
using OpenNetLimit.Engine.Monitoring;
using Xunit;

namespace OpenNetLimit.Tests;

public class ProxyListenersTests
{
    private static OpenSocket Tcp(ushort port, uint pid = 42, IPAddress? address = null) =>
        new(TransportProtocol.Tcp, address ?? IPAddress.Loopback, port, pid);

    [Fact]
    public void SystemProxy_MatchesTheNamedListenersNotEveryLocalServerOrPortOfTheProxy()
    {
        var listeners = new ProxyListeners(
            [Tcp(7897), Tcp(52345), Tcp(7890, 73), Tcp(7897, 90, IPAddress.IPv6Loopback)],
            new Dictionary<uint, string> { [42] = "verge-mihomo.exe", [73] = "dev-server", [90] = "browser" },
            "127.0.0.1:7897");

        Assert.True(listeners.IsListener(TransportProtocol.Tcp, IPAddress.Loopback, 7897));
        Assert.True(listeners.IsListener(TransportProtocol.Tcp, IPAddress.Loopback.MapToIPv6(), 7897));
        Assert.False(listeners.IsListener(TransportProtocol.Tcp, IPAddress.IPv6Loopback, 7897));
        Assert.False(listeners.IsListener(TransportProtocol.Tcp, IPAddress.Loopback, 52345));
        Assert.False(listeners.IsListener(TransportProtocol.Tcp, IPAddress.Loopback, 7890));
        Assert.False(listeners.IsListener(TransportProtocol.Udp, IPAddress.Loopback, 7897));
        Assert.True(listeners.IsProxy(42, "VERGE-MIHOMO"));
        Assert.True(listeners.IsProxy(42, "verge-mihomo.exe"));
        Assert.False(listeners.IsProxy(42, "new-owner"));
        Assert.False(listeners.IsProxy(73, "verge-mihomo"));
        Assert.False(listeners.IsProxy(90, "browser"));
    }

    [Fact]
    public void SeparateProtocolSettings_AndOtherSignedInUsers_FindRenamedProxies()
    {
        var listeners = new ProxyListeners(
            [Tcp(8000), Tcp(8443, 51, IPAddress.IPv6Loopback), Tcp(1080, 52, IPAddress.IPv6Any),
                Tcp(1234, 53, IPAddress.Loopback.MapToIPv6())],
            new Dictionary<uint, string> { [42] = "a", [51] = "b", [52] = "c", [53] = "d" },
            "http=127.0.0.1:8000; https = LOCALHOST:8443; socks=socks5://[::1]:1080", "http://[::ffff:127.0.0.1]:1234");

        Assert.True(listeners.IsListener(TransportProtocol.Tcp, IPAddress.Loopback, 8000));
        Assert.True(listeners.IsListener(TransportProtocol.Tcp, IPAddress.IPv6Loopback, 8443));
        Assert.True(listeners.IsListener(TransportProtocol.Tcp, IPAddress.IPv6Loopback, 1080));
        Assert.True(listeners.IsListener(TransportProtocol.Tcp, IPAddress.Loopback, 1080));
        Assert.True(listeners.IsListener(TransportProtocol.Tcp, IPAddress.Loopback, 1234));
        Assert.True(listeners.IsProxy(53, "d"));
    }

    [Theory]
    [InlineData("clash", true)]
    [InlineData("Clash.Meta.exe", true)]
    [InlineData("clash-meta-windows-amd64", true)]
    [InlineData("MiHoMo.EXE", true)]
    [InlineData("verge-mihomo", true)]
    [InlineData("v2ray", true)]
    [InlineData("Xray", true)]
    [InlineData("sing-box", true)]
    [InlineData("clash-verge", false)]
    [InlineData("unrelated", false)]
    public void CoreListenerWithoutSystemProxy_ExcludesControlAndEphemeralSockets(string name, bool isCore)
    {
        var listeners = new ProxyListeners(
            [Tcp(18234, address: IPAddress.Any), Tcp(9090), Tcp(9097), Tcp(10085), Tcp(1053),
                new OpenSocket(TransportProtocol.Udp, IPAddress.Any, 18234, 42),
                new OpenSocket(TransportProtocol.Udp, IPAddress.Any, 60100, 42)],
            new Dictionary<uint, string> { [42] = name });
        var loopback = IPAddress.Parse("127.0.0.2");

        Assert.Equal(isCore, listeners.IsProxy(42, name));
        Assert.Equal(isCore, listeners.IsListener(TransportProtocol.Tcp, loopback, 18234));
        Assert.Equal(isCore, listeners.IsListener(TransportProtocol.Udp, loopback.MapToIPv6(), 18234));
        Assert.False(listeners.IsListener(TransportProtocol.Tcp, IPAddress.IPv6Loopback, 18234));
        Assert.False(listeners.IsListener(TransportProtocol.Udp, IPAddress.Parse("192.168.1.2"), 18234));
        Assert.False(listeners.IsListener(TransportProtocol.Udp, loopback, 60100));
        foreach (ushort port in new ushort[] { 9090, 9097, 10085, 1053 })
            Assert.False(listeners.IsListener(TransportProtocol.Tcp, IPAddress.Loopback, port));
    }

    [Fact]
    public void RemoteOrMalformedSettings_AndAnAbsentProxy_AreNotEvidenceForALocalProgram()
    {
        var listeners = new ProxyListeners(
            [Tcp(3128), Tcp(7890, 55, IPAddress.Parse("192.168.1.10")),
                new OpenSocket(TransportProtocol.Udp, IPAddress.Any, 1080, 55)],
            new Dictionary<uint, string> { [42] = "test-server", [55] = "mihomo" },
            "http=proxy.example:3128;https=192.168.1.10:3128;socks=localhost:bogus;127.0.0.1:65536;127.0.0.1:8888");

        Assert.False(listeners.IsListener(TransportProtocol.Tcp, IPAddress.Loopback, 3128));
        Assert.False(listeners.IsListener(TransportProtocol.Tcp, IPAddress.Loopback, 8888));
        Assert.False(listeners.IsListener(TransportProtocol.Tcp, IPAddress.Loopback, 7890));
        Assert.False(listeners.IsListener(TransportProtocol.Udp, IPAddress.Loopback, 1080));
        Assert.False(listeners.IsProxy(42, "test-server"));
        Assert.False(listeners.IsProxy(55, "mihomo"));
    }
}
