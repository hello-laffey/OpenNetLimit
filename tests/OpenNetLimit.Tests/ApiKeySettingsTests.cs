using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using Microsoft.Extensions.Logging;
using OpenNetLimit.CLI;
using OpenNetLimit.Engine.Monitoring;
using OpenNetLimit.Engine.Rules;
using OpenNetLimit.Service.API;
using OpenNetLimit.Service.Control;
using OpenNetLimit.Service.IPC;
using Xunit;

namespace OpenNetLimit.Tests;

public class ApiKeySettingsTests
{
    private const string OldKey = "old-key-0123456789abcdef";
    private const string NewKey = "new-key-0123456789abcdef";

    [Fact]
    public async Task SetApiKey_SavesTheKeyAndTheApiTakesItRightAway()
    {
        var store = new FakeKeyStore();
        var options = RestApiOptions.Create(null, savedKey: OldKey);
        var (server, logger) = CreateServer(options, store);
        var router = CreateRouter(options);

        var reply = await server.ProcessCommandAsync("SET_API_KEY", $$"""{"key":"{{NewKey}}"}""", CancellationToken.None);

        Assert.Contains("\"ok\":true", reply);
        Assert.Contains("from now on", reply);
        Assert.Equal(NewKey, store.Saved);
        Assert.Null(router.Authorize(Change(NewKey)));
        Assert.Equal(401, router.Authorize(Change(OldKey))?.StatusCode);
        // The key never shows up in the reply or the service log.
        Assert.DoesNotContain(NewKey, reply);
        Assert.DoesNotContain(logger.Messages, message => message.Contains(NewKey));
    }

    [Fact]
    public async Task ClearApiKey_RemovesTheSavedKeyAndTheApiRefusesChangesRightAway()
    {
        var store = new FakeKeyStore { Saved = OldKey };
        var options = RestApiOptions.Create(null, savedKey: OldKey);
        var (server, _) = CreateServer(options, store);
        var router = CreateRouter(options);

        var reply = await server.ProcessCommandAsync("CLEAR_API_KEY", string.Empty, CancellationToken.None);

        Assert.Contains("\"ok\":true", reply);
        Assert.Null(store.Saved);
        Assert.Equal(403, router.Authorize(Change(OldKey))?.StatusCode);
    }

    [Fact]
    public async Task ClearApiKey_GoesBackToTheKeyInTheServiceEnvironment_AsTheNextStartWould()
    {
        var store = new FakeKeyStore { Saved = NewKey };
        var options = RestApiOptions.Create(null, savedKey: NewKey, environmentKey: OldKey);
        var (server, _) = CreateServer(options, store);
        var router = CreateRouter(options);

        var reply = await server.ProcessCommandAsync("CLEAR_API_KEY", string.Empty, CancellationToken.None);

        Assert.Contains("Environment value again", reply);
        Assert.True(options.KeyFromEnvironment);
        Assert.Null(router.Authorize(Change(OldKey)));
    }

    [Theory]
    [InlineData("""{"key":"short"}""", "at least 16")]
    [InlineData("""{"key":"has a space in the middle"}""", "no spaces")]
    [InlineData("""{"key":""}""", "give a key")]
    [InlineData("""{}""", "give a key")]
    public async Task SetApiKey_TurnsDownAKeyThatWontDo_AndKeepsTheOneInUse(string payload, string why)
    {
        var store = new FakeKeyStore();
        var options = RestApiOptions.Create(null, savedKey: OldKey);
        var (server, _) = CreateServer(options, store);

        var reply = await server.ProcessCommandAsync("SET_API_KEY", payload, CancellationToken.None);

        Assert.Contains(why, reply);
        Assert.Contains("\"error\"", reply);
        Assert.Null(store.Saved);
        Assert.Equal(OldKey, options.ApiKey);
    }

    [Fact]
    public async Task SetApiKey_ThatCouldntBeSaved_KeepsTheOneInUse()
    {
        var store = new FakeKeyStore { SaveFails = true };
        var options = RestApiOptions.Create(null, savedKey: OldKey);
        var (server, _) = CreateServer(options, store);

        var reply = await server.ProcessCommandAsync("SET_API_KEY", $$"""{"key":"{{NewKey}}"}""", CancellationToken.None);

        Assert.Contains("save the key: CredWrite failed", reply);
        Assert.Equal(OldKey, options.ApiKey);
    }

    [Fact]
    public async Task SetApiKey_DoesNotOverrideTheDisabledPolicy()
    {
        var options = RestApiOptions.Create(null, savedKey: null, disabled: true);
        var (server, _) = CreateServer(options, new FakeKeyStore());

        var reply = await server.ProcessCommandAsync("SET_API_KEY", $$"""{"key":"{{NewKey}}"}""", CancellationToken.None);

        Assert.Contains("OPENNETLIMIT_API_DISABLED", reply);
        Assert.True(options.OffByEnvironment);
    }

    [Fact]
    public async Task SetAndClearApiKey_FromSomeoneWhoIsntAnAdministrator_AreRefused()
    {
        var store = new FakeKeyStore { Saved = OldKey };
        var options = RestApiOptions.Create(null, savedKey: OldKey);
        var pipeName = $"OpenNetLimit-test-{Guid.NewGuid():N}";
        var (server, _) = CreateServer(options, store, pipeName, identifyClient: _ => (@"PC\someone", false));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var serving = server.StartAsync(cts.Token);

        using (var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut))
        {
            await client.ConnectAsync(5000, cts.Token);
            using var reader = new StreamReader(client, Encoding.UTF8);
            using var writer = new StreamWriter(client, Encoding.UTF8) { AutoFlush = true };

            await writer.WriteLineAsync($$"""SET_API_KEY {"key":"{{NewKey}}"}""");
            var setReply = await reader.ReadLineAsync(cts.Token);
            await writer.WriteLineAsync("CLEAR_API_KEY");
            var clearReply = await reader.ReadLineAsync(cts.Token);

            Assert.Contains("admin required", setReply);
            Assert.Contains("admin required", clearReply);
        }

        Assert.Equal(OldKey, store.Saved);
        Assert.Equal(OldKey, options.ApiKey);
        cts.Cancel();
        await serving;
    }

    [Fact]
    public void ASavedKey_WinsOverOneInTheServiceEnvironment()
    {
        var options = RestApiOptions.Create(null, savedKey: NewKey, environmentKey: OldKey);

        Assert.Equal(NewKey, options.ApiKey);
        Assert.False(options.KeyFromEnvironment);
    }

    [Fact]
    public void EnvironmentKeyWarning_PointsAtApiKeySet_WhenTheKeyComesFromTheEnvironment()
    {
        var options = RestApiOptions.Create(null, savedKey: null, environmentKey: OldKey);

        var warning = RestApiServer.EnvironmentKeyWarning(options);

        Assert.True(options.KeyFromEnvironment);
        Assert.NotNull(warning);
        Assert.Contains("onl api-key set", warning);
        Assert.Contains("every local user can read", warning);
        Assert.DoesNotContain(OldKey, warning);
    }

    [Fact]
    public void EnvironmentKeyWarning_SaysToRemoveTheVariable_WhenASavedKeyIsInUse()
    {
        var options = RestApiOptions.Create(null, savedKey: NewKey, environmentKey: OldKey);

        var warning = RestApiServer.EnvironmentKeyWarning(options);

        Assert.NotNull(warning);
        Assert.Contains("ignores this one", warning);
    }

    [Theory]
    [InlineData(NewKey, null)]
    [InlineData(null, null)]
    [InlineData(null, "  ")]
    public void EnvironmentKeyWarning_IsNothingWithoutAKeyInTheEnvironment(string? savedKey, string? environmentKey)
    {
        var options = RestApiOptions.Create(null, savedKey, environmentKey);

        Assert.Null(RestApiServer.EnvironmentKeyWarning(options));
    }

    [Fact]
    public void TheCredentialStore_SavesReadsAndDeletesAKey()
    {
        // A target of the test's own, never the service's.
        var target = $"OpenNetLimit/Test/{Guid.NewGuid():N}";
        try
        {
            ProtectedKeyStore.SaveToCredentialManager(target, NewKey);
            Assert.Equal(NewKey, ProtectedKeyStore.LoadFromCredentialManager(target));

            ProtectedKeyStore.DeleteFromCredentialManager(target);
            Assert.Null(ProtectedKeyStore.LoadFromCredentialManager(target));
            // One that's already gone is fine.
            ProtectedKeyStore.DeleteFromCredentialManager(target);
        }
        finally
        {
            try { ProtectedKeyStore.DeleteFromCredentialManager(target); } catch (InvalidOperationException) { }
        }
    }

    [Fact]
    public async Task OnlApiKeySet_SendsAPipedKeyOverThePipe()
    {
        var terminal = FakeTerminal($"  {NewKey}\r\n");
        string? sent = null;

        var exit = await ApiKeyCommand.RunAsync(["set"], terminal, (command, _) =>
        {
            sent = command;
            return Task.FromResult((true, """{"ok":true,"message":"Saved the API key."}"""));
        });

        Assert.Equal(0, exit);
        Assert.Equal($$"""SET_API_KEY {"key":"{{NewKey}}"}""", sent);
        Assert.Equal("Saved the API key.", terminal.Out.ToString()!.Trim());
    }

    [Fact]
    public async Task OnlApiKeySetGenerate_SendsANewKeyAndPrintsItOnce()
    {
        var terminal = FakeTerminal(string.Empty);
        string? sent = null;

        var exit = await ApiKeyCommand.RunAsync(["set", "--generate"], terminal, (command, _) =>
        {
            sent = command;
            return Task.FromResult((true, """{"ok":true,"message":"Saved the API key."}"""));
        });

        var printed = terminal.Out.ToString()!.Trim();
        Assert.Equal(0, exit);
        Assert.Matches("^[0-9a-f]{64}$", printed);
        Assert.Equal($$"""SET_API_KEY {"key":"{{printed}}"}""", sent);
        Assert.Contains("shown this once", terminal.Error.ToString());
    }

    [Fact]
    public async Task OnlApiKeySet_TypedTwiceWithoutAMatch_SendsNothing()
    {
        var typed = new Queue<string>([NewKey, OldKey]);
        var terminal = FakeTerminal(string.Empty, redirected: false, readHidden: _ => typed.Dequeue());
        bool sent = false;

        var exit = await ApiKeyCommand.RunAsync(["set"], terminal, (_, _) =>
        {
            sent = true;
            return Task.FromResult((true, "{}"));
        });

        Assert.Equal(1, exit);
        Assert.False(sent);
        Assert.Contains("don't match", terminal.Error.ToString());
    }

    [Theory]
    [InlineData("set")]
    [InlineData("clear")]
    public async Task OnlApiKey_FromSomeoneWhoIsntAnAdministrator_SaysToUseAnAdministratorTerminal(string verb)
    {
        var terminal = FakeTerminal(NewKey);

        var exit = await ApiKeyCommand.RunAsync([verb], terminal,
            (_, _) => Task.FromResult((false, """{"error":"unauthorized: admin required"}""")));

        Assert.Equal(1, exit);
        Assert.Contains("Administrator terminal", terminal.Error.ToString());
    }

    private static ApiKeyCommand.Terminal FakeTerminal(string input, bool redirected = true, Func<string, string?>? readHidden = null) => new()
    {
        Out = new StringWriter(),
        Error = new StringWriter(),
        InputRedirected = redirected,
        In = new StringReader(input),
        ReadHidden = readHidden ?? (_ => throw new InvalidOperationException("no prompt when the key is piped in"))
    };

    private static RestApiRequest Change(string key) =>
        new("POST", "/api/v1/rules", string.Empty, "{}", IsLoopback: true, ApiKey: key);

    private static (PipeServer Server, RecordingLogger Logger) CreateServer(RestApiOptions options, FakeKeyStore store,
        string pipeName = "unused", Func<NamedPipeServerStream, (string Identity, bool IsAdmin)>? identifyClient = null)
    {
        var logger = new RecordingLogger();
        var monitor = new TrafficMonitor();
        var controlPlane = new ControlPlaneState { ApiKeys = new ApiKeySettings(options, store.Save, store.Delete) };
        var server = new PipeServer(
            monitor,
            new RuleEngine(),
            new BandwidthAlertTracker(monitor),
            controlPlane,
            LocalMmdbGeoIpResolverTests.Disabled,
            logger)
        {
            PipeName = pipeName,
            ClientIsElevated = _ => false,
            IdentifyClient = identifyClient ?? PipeServer.IdentifyByToken
        };
        return (server, logger);
    }

    private static RestApiRouter CreateRouter(RestApiOptions options)
    {
        var monitor = new TrafficMonitor();
        return new RestApiRouter(
            monitor,
            new RuleEngine(),
            new BandwidthAlertTracker(monitor),
            new ControlPlaneState(),
            options,
            LocalMmdbGeoIpResolverTests.Disabled);
    }

    private sealed class FakeKeyStore
    {
        public string? Saved { get; set; }
        public bool SaveFails { get; init; }

        public void Save(string key)
        {
            if (SaveFails)
                throw new InvalidOperationException("CredWrite failed: 5");
            Saved = key;
        }

        public void Delete() => Saved = null;
    }

    private sealed class RecordingLogger : ILogger<PipeServer>
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Enqueue(formatter(state, exception));
    }
}
