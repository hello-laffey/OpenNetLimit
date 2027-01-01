using OpenNetLimit.Core.IPC;
using Xunit;

namespace OpenNetLimit.Tests;

public class IpcProtocolTests
{
    [Theory]
    [InlineData("SNAPSHOT")]
    [InlineData("STATS_SESSION")]
    [InlineData("RULES")]
    [InlineData("EXPLAIN_RULES")]
    [InlineData("PROCESSES")]
    [InlineData("STATUS")]
    [InlineData("ALERT_RULES")]
    [InlineData("ALERT_EVENTS")]
    public void ReadCommands_AreValid(string command)
    {
        Assert.True(IpcProtocol.IsValidCommand(command));
        Assert.False(IpcProtocol.RequiresAdmin(command));
    }

    [Theory]
    [InlineData("ADD_RULE")]
    [InlineData("REMOVE_RULE")]
    [InlineData("UPDATE_RULE")]
    [InlineData("IMPORT_RULES")]
    [InlineData("REPLACE_RULES")]
    [InlineData("GEOIP")]
    [InlineData("ADD_ALERT_RULE")]
    [InlineData("UPDATE_ALERT_RULE")]
    [InlineData("REMOVE_ALERT_RULE")]
    [InlineData("PAUSE")]
    [InlineData("RESUME")]
    [InlineData("SET_API_KEY")]
    [InlineData("CLEAR_API_KEY")]
    [InlineData("SET_REST_API")]
    [InlineData("STATS_RESET")]
    public void WriteCommands_AreValid_AndRequireAdmin(string command)
    {
        Assert.True(IpcProtocol.IsValidCommand(command));
        Assert.True(IpcProtocol.RequiresAdmin(command));
    }

    [Theory]
    [InlineData("INVALID")]
    [InlineData("DROP_TABLE")]
    [InlineData("")]
    public void InvalidCommands_AreRejected(string command)
    {
        Assert.False(IpcProtocol.IsValidCommand(command));
    }

    [Fact]
    public void ReadCommands_AreCaseInsensitive()
    {
        Assert.Contains("snapshot", IpcProtocol.ReadCommands);
        Assert.Contains("Snapshot", IpcProtocol.ReadCommands);
    }

    [Fact]
    public void WriteCommands_AreCaseInsensitive()
    {
        Assert.Contains("add_rule", IpcProtocol.WriteCommands);
        Assert.Contains("Add_Rule", IpcProtocol.WriteCommands);
    }

    [Fact]
    public void ProtocolVersion_IsPositive()
    {
        Assert.True(IpcProtocol.ProtocolVersion > 0);
    }
}
