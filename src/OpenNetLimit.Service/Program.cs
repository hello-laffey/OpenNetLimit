using OpenNetLimit.Core.Interfaces;
using OpenNetLimit.Engine.Interception;
using OpenNetLimit.Engine.Monitoring;
using OpenNetLimit.Engine.RateLimiting;
using OpenNetLimit.Engine.Rules;
using OpenNetLimit.Service;
using OpenNetLimit.Service.API;
using OpenNetLimit.Service.Control;
using OpenNetLimit.Service.Geo;
using OpenNetLimit.Service.IPC;
using OpenNetLimit.Service.Storage;

var portable = EngineLifetime.TakePortableFlag(ref args);
if (portable && (!Console.IsInputRedirected || !EngineWorker.IsRunningAsAdmin()))
    return 1;

// Acquire before touching shared state. A previous UI may still be flushing its last sample.
using var engineMutex = new Mutex(false, @"Global\OpenNetLimit.Engine");
if (!EngineLifetime.Acquire(engineMutex, TimeSpan.FromSeconds(8)))
    return 2;

if (args is ["--relocate-data", var destination])
{
    try { return StorageMigration.Run(destination); }
    finally { engineMutex.ReleaseMutex(); }
}
if (OpenNetLimit.Core.DataLocation.Root is { } configured)
{
    // Do not recreate a missing volume, follow junctions, or silently start with an empty C: store.
    StorageMigration.CheckDirectory(configured);
    if (Path.Exists(EngineWorker.DefaultDataDir))
        StorageMigration.CheckDirectory(EngineWorker.DefaultDataDir);
}

// Before anything reads the folder: the saved API key and the country database are looked up
// while the services are put together.
var dataFolder = DataFolderAccess.Secure(EngineWorker.DefaultDataDir);

var monitorOnly = MonitorWorker.Requested(ref args, Environment.GetEnvironmentVariable("OPENNETLIMIT_MONITOR_ONLY"));
var builder = Host.CreateApplicationBuilder(args);
if (portable)
    builder.Logging.ClearProviders(); // No Windows event source or service registration.

builder.Logging.AddSimpleConsole(options =>
{
    options.TimestampFormat = "yyyy-MM-dd HH:mm:ss ";
    options.SingleLine = true;
});

if (!portable)
{
    builder.Logging.AddEventLog(settings =>
    {
        settings.SourceName = "OpenNetLimit";
        settings.LogName = "Application";
    });
    builder.Services.AddWindowsService(options => options.ServiceName = "OpenNetLimit");
}

builder.Services.AddSingleton<IFlowTracker, FlowTracker>();
builder.Services.AddSingleton<IRateLimiter, ProcessRateLimiter>();
builder.Services.AddSingleton<IServiceHosts, ServiceHosts>();
builder.Services.AddSingleton<IProcessFamilies, ProcessFamilies>();
builder.Services.AddSingleton<INetworkWatcher, NetworkWatcher>();
builder.Services.AddSingleton<ITrafficMonitor>(services => monitorOnly
    ? EtwNetworkMonitor.CreateTrafficMonitor(services.GetRequiredService<IServiceHosts>())
    : TrafficMonitor.ForService(
        services.GetRequiredService<IRateLimiter>(), services.GetRequiredService<IServiceHosts>(),
        services.GetRequiredService<IFlowTracker>(), services.GetRequiredService<IRuleEngine>(),
        services.GetRequiredService<IProcessFamilies>()));
builder.Services.AddSingleton<AuthenticodeSignerCache>();
builder.Services.AddSingleton<IRuleEngine>(services =>
{
    var signers = services.GetRequiredService<AuthenticodeSignerCache>();
    OpenNetLimit.Core.Models.BandwidthRule.DefaultPublisherResolver = signers.GetCachedPublisher;
    var engine = new RuleEngine { PublisherResolver = signers.GetCachedPublisher, PublisherUnchecked = signers.IsUnchecked };
    OpenNetLimit.Core.Models.BandwidthRule.DefaultActiveProfileProvider = () => engine.ActiveProfile;
    return engine;
});
builder.Services.AddSingleton<IDriverService, WindowsDriverService>();
builder.Services.AddSingleton(services => new DriverUnloader(services.GetRequiredService<IDriverService>()));
builder.Services.AddSingleton(services => AskGate.ForService(
    services.GetRequiredService<IFlowTracker>(),
    services.GetRequiredService<AuthenticodeSignerCache>().GetCachedPublisher));
builder.Services.AddSingleton<IPacketInterceptor>(services =>
{
    var geoResolver = services.GetRequiredService<IGeoIpResolver>();
    return new WinDivertInterceptor(
        services.GetRequiredService<IFlowTracker>(),
        services.GetRequiredService<IRateLimiter>(),
        services.GetRequiredService<IRuleEngine>(),
        services.GetRequiredService<ITrafficMonitor>(),
        services.GetRequiredService<IDriverService>(),
        services.GetRequiredService<IServiceHosts>(),
        services.GetRequiredService<AskGate>(),
        geoResolver.GetCachedCountryCode,
        services.GetRequiredService<IProcessFamilies>());
});
builder.Services.AddSingleton<BandwidthAlertTracker>();
builder.Services.AddSingleton(RestApiOptions.FromEnvironment());
builder.Services.AddSingleton(services => new RestApiSwitch(Path.Combine(EngineWorker.DefaultDataDir, "api-on"),
    services.GetRequiredService<RestApiOptions>().OffByEnvironment, dataFolder.MayLoad));
builder.Services.AddSingleton(services => new LocalMmdbGeoIpResolver(
    GeoIpOptions.ResolveDatabasePath(Environment.GetEnvironmentVariable("OPENNETLIMIT_GEOIP_DB"), EngineWorker.DefaultDataDir),
    services.GetRequiredService<ILogger<LocalMmdbGeoIpResolver>>()));
builder.Services.AddSingleton<IGeoIpResolver>(services => services.GetRequiredService<LocalMmdbGeoIpResolver>());
builder.Services.AddSingleton(services =>
{
    var rest = services.GetRequiredService<RestApiOptions>();
    var geo = services.GetRequiredService<LocalMmdbGeoIpResolver>();
    var restSwitch = services.GetRequiredService<RestApiSwitch>();
    return new ControlPlaneState
    {
        ApiKeys = new ApiKeySettings(rest),
        RestApi = restSwitch,
        MayLoadStateFile = dataFolder.MayLoad,
        IntegrationStatusStamper = diag =>
        {
            diag.Portable = portable;
            diag.GeoIpEnabled = geo.IsLoaded;
            diag.GeoIpSource = geo.DatabasePath is null ? null : geo.IsLoaded ? "Offline (MMDB)" : "Offline (MMDB error)";
            diag.ApiKeyConfigured = !string.IsNullOrWhiteSpace(rest.ApiKey);
            diag.RestApiOn = restSwitch.On;
            diag.RestApiOffByEnvironment = restSwitch.OffByEnvironment;
        }
    };
});
builder.Services.AddSingleton<PipeServer>();
builder.Services.AddSingleton<RestApiRouter>();
// Load the worker's saved state before the REST API can accept requests.
MonitorWorker.Register(builder.Services, monitorOnly);
builder.Services.AddHostedService<RestApiServer>();

var host = builder.Build();
if (portable)
{
    var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
    lifetime.ApplicationStarted.Register(() =>
    {
        _ = EngineLifetime.WatchOwnerAsync(Console.OpenStandardInput(), lifetime.StopApplication);
    });
}
System.Diagnostics.Trace.Listeners.Add(new LoggerTraceListener(
    host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("OpenNetLimit.Engine")));
if (dataFolder.Warnings.Count > 0)
{
    var dataFolderLog = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("OpenNetLimit.DataFolder");
    foreach (var warning in dataFolder.Warnings)
        dataFolderLog.LogWarning("{Warning}", warning);
}
try { host.Run(); }
finally { engineMutex.ReleaseMutex(); }
return 0;
