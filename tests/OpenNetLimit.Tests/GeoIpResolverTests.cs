using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Service.Geo;
using Xunit;

namespace OpenNetLimit.Tests;

public class GeoIpResolverTests
{
    [Fact]
    public async Task ResolveAsync_WhenDisabled_ReturnsDisabled()
    {
        var ip = IPAddress.Parse("8.8.8.8");
        var resolver = LocalMmdbGeoIpResolverTests.Disabled;
        var result = await resolver.ResolveAsync(ip);
        Assert.Null(resolver.GetCachedCountryCode(ip));

        Assert.Equal(GeoIpStatus.Disabled, result.Status);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("0.0.0.1")]
    [InlineData("10.1.2.3")]
    [InlineData("100.64.0.1")]
    [InlineData("172.16.0.1")]
    [InlineData("192.168.1.5")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("::ffff:10.0.0.5")]
    [InlineData("fd00::1")]
    [InlineData("64:ff9b::10.0.0.1")]
    public async Task ResolveAsync_PrivateAddress_SkipsDatabaseLookup(string ip)
    {
        var missing = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.mmdb");
        var resolver = new LocalMmdbGeoIpResolver(missing, NullLogger<LocalMmdbGeoIpResolver>.Instance);
        var result = await resolver.ResolveAsync(IPAddress.Parse(ip));

        Assert.Equal(GeoIpStatus.PrivateAddress, result.Status);
    }
}
