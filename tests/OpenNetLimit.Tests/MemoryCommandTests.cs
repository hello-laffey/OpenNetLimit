using OpenNetLimit.CLI;
using Xunit;

namespace OpenNetLimit.Tests;

public sealed class MemoryCommandTests
{
    [Fact]
    public void ADayOfRepeatedSpikesDoesNotMaskLaterSustainedGrowth()
    {
        var trend = new MemoryCommand.Trend();
        const long MiB = 1024 * 1024;
        for (int minute = 0; minute < 1440; minute++)
            Assert.False(trend.Record((minute % 5 == 0 ? 64 : 512) * MiB));
        for (int minute = 0; minute < 10; minute++) Assert.False(trend.Record(80 * MiB));
        for (int minute = 0; minute < 9; minute++) Assert.False(trend.Record(128 * MiB));
        Assert.True(trend.Record(96 * MiB));
        for (int minute = 0; minute < 20; minute++) Assert.False(trend.Record(96 * MiB));
    }

    [Fact]
    public void OneTimeIncreaseOrSmallDriftIsNotALeakWarning()
    {
        var trend = new MemoryCommand.Trend();
        foreach (int floor in new[] { 64, 128, 128, 129, 136, 129 })
            for (int minute = 0; minute < 10; minute++)
                Assert.False(trend.Record(floor * 1024L * 1024));
    }
}
