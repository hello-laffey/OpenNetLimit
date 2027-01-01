using System.IO.Pipes;
using OpenNetLimit.Service;
using OpenNetLimit.UI.Services;
using Xunit;

namespace OpenNetLimit.Tests;

public sealed class PortableEngineTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheChildReceivesTheSelectedModeAndNoServiceArguments(bool monitorOnly)
    {
        var executable = Path.Combine(AppContext.BaseDirectory, "OpenNetLimit.Service.exe");
        var info = PortableEngine.StartInfo(executable, monitorOnly);
        var args = info.ArgumentList.ToArray();
        Assert.True(info.RedirectStandardInput);
        Assert.False(info.UseShellExecute);
        Assert.True(EngineLifetime.TakePortableFlag(ref args));
        Assert.Equal(monitorOnly, MonitorWorker.Requested(ref args, null));
        Assert.Empty(args);
        string[] installed = ["--monitor-only"];
        Assert.False(EngineLifetime.TakePortableFlag(ref installed));
        Assert.True(MonitorWorker.Requested(ref installed, null));
    }

    [Fact]
    public async Task ClosingTheOnlyWriterStopsTheEngine_EvenWithoutAnExitCommand()
    {
        var name = $"onl-lifetime-{Guid.NewGuid():N}";
        using var owner = new NamedPipeServerStream(name, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var reader = new NamedPipeClientStream(".", name, PipeDirection.In);
        var connected = owner.WaitForConnectionAsync();
        await reader.ConnectAsync(3000);
        await connected;
        int stops = 0;
        var watching = EngineLifetime.WatchOwnerAsync(reader, () => Interlocked.Increment(ref stops));
        Assert.False(watching.IsCompleted);
        owner.Dispose();
        await watching.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, stops);
    }

    [Fact]
    public void ASecondEngineCannotUseTheSameDatabaseUntilShutdownCompletes()
    {
        using var gate = new Mutex();
        Assert.True(EngineLifetime.Acquire(gate, TimeSpan.Zero));
        bool secondStarted = false;
        var other = new Thread(() => secondStarted = EngineLifetime.Acquire(gate, TimeSpan.Zero));
        other.Start();
        other.Join();
        gate.ReleaseMutex();
        Assert.False(secondStarted);
        Assert.True(EngineLifetime.Acquire(gate, TimeSpan.Zero));
        gate.ReleaseMutex();
    }
}
