using System.ComponentModel;
using OpenNetLimit.Core.Interfaces;
using OpenNetLimit.Core.IPC;
using OpenNetLimit.Engine.Monitoring;
using OpenNetLimit.Engine.Rules;
using OpenNetLimit.Service.Control;
using OpenNetLimit.Service.IPC;
using OpenNetLimit.Service.Storage;

namespace OpenNetLimit.Service;

/// <summary>
/// A separate hosted service, not a paused packet engine. No interceptor, driver manager, limiter,
/// quota tracker or rule lifecycle is resolved, even if ETW fails or a saved pause marker exists.
/// </summary>
internal sealed class MonitorWorker : BackgroundService
{
    private readonly EtwNetworkMonitor _events;
    private readonly BandwidthAlertTracker _alerts;
    private readonly ControlPlaneState _control;
    private readonly StateFileStore _state;
    private readonly PeriodicMaintenanceRunner _maintenance;
    private readonly WorkerControlPipe _pipe;
    private readonly ILogger<MonitorWorker> _logger;
    private readonly Func<bool> _isAdmin;
    private readonly DateTime _startedAt = DateTime.UtcNow;
    private string? _error;
    private bool _loaded;

    internal static bool Requested(ref string[] args, string? environment)
    {
        // Don't let the host's key/value parser consume the argument after this standalone flag.
        const string flag = "--monitor-only";
        if (!args.Contains(flag, StringComparer.OrdinalIgnoreCase))
            return environment == "1";
        args = Array.FindAll(args, arg => !arg.Equals(flag, StringComparison.OrdinalIgnoreCase));
        return true;
    }

    internal static void Register(IServiceCollection services, bool monitorOnly)
    {
        if (monitorOnly)
        {
            services.AddSingleton<EtwNetworkMonitor>();
            services.AddHostedService<MonitorWorker>();
        }
        else
        {
            services.AddHostedService<EngineWorker>();
        }
    }

    public MonitorWorker(EtwNetworkMonitor events, ITrafficMonitor traffic, BandwidthAlertTracker alerts,
        ControlPlaneState control, PipeServer pipeServer, ILogger<MonitorWorker> logger)
        : this(events, traffic, alerts, control, pipeServer.StartAsync, logger, EngineWorker.DefaultDataDir,
            EngineWorker.IsRunningAsAdmin)
    {
        pipeServer.NameTakenChanged = _pipe.NameTakenChanged;
    }

    internal MonitorWorker(EtwNetworkMonitor events, ITrafficMonitor traffic, BandwidthAlertTracker alerts,
        ControlPlaneState control, Func<CancellationToken, Task> runPipe, ILogger<MonitorWorker> logger,
        string dataDir, Func<bool> isAdmin)
    {
        _events = events;
        _alerts = alerts;
        _control = control;
        _control.MonitorOnly = true;
        _logger = logger;
        _isAdmin = isAdmin;
        _state = new StateFileStore(dataDir, control, logger);
        _pipe = new WorkerControlPipe(runPipe, _state, logger);
        _maintenance = new PeriodicMaintenanceRunner(traffic, alerts, control, _state.StatsDbPath, logger);
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _control.DiagnosticProvider = Diagnostics;
        _control.ConnectionLogProvider = _events.GetRecentConnectionLog;
        if (!_isAdmin())
        {
            _error = "仅监控模式需要以管理员身份运行服务才能读取 Windows ETW 网络事件。";
            _control.ChangesRefused = _error;
            _state.RecordLastError("engine", _error);
            _logger.LogError("{Error}", _error);
            return base.StartAsync(cancellationToken);
        }

        _state.ClearLastError();
        _state.EnsureDataDirectory();
        _state.LoadAlerts(_alerts);
        _alerts.OnRulesChanged += SaveAlerts;
        _alerts.OnAlert += alert => _logger.LogWarning("Bandwidth alert: {Message}", alert.Message);
        _maintenance.SetRetention(_state.LoadHistoryRetention());
        _maintenance.BindHistoryRetention(_state);
        _maintenance.Start();
        _loaded = true;
        try
        {
            _events.Start();
            _logger.LogInformation("仅监控模式：正在读取 Windows ETW 网络事件，未加载 WinDivert。");
        }
        catch (Exception ex)
        {
            // Keep history and diagnostics available, without ever falling back to WinDivert.
            _events.Dispose();
            var detail = ex is Win32Exception win32 ? $"{ex.Message}（Windows 错误 {win32.NativeErrorCode}）" : ex.Message;
            _error = $"无法启动 ETW 网络监控：{detail}。请检查服务权限和可用的 ETW 会话，然后重启服务。";
            _state.RecordLastError("engine", _error);
            _logger.LogError(ex, "{Error}", _error);
        }
        return base.StartAsync(cancellationToken);
    }

    private DiagnosticInfo Diagnostics()
    {
        bool running = _events.IsRunning;
        return new DiagnosticInfo
        {
            MonitorOnly = true,
            Running = running,
            StartedAt = _startedAt,
            EngineError = running ? null : _error ?? "ETW 网络监控已停止，请重启服务。",
            ChangesRefused = _control.ChangesRefused,
            Problem = _control.SaveProblems.Newest
        };
    }

    private void SaveAlerts() => _state.SaveTracked(_state.AlertsFile, _alerts.SaveRules, "alert rules", atStop: false);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) => _pipe.RunAsync(stoppingToken);

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        if (!_loaded)
            return;
        _loaded = false;
        _alerts.OnRulesChanged -= SaveAlerts;
        await _maintenance.StopAsync();
        _events.Dispose();
        _maintenance.FlushAndDisposeStatsDb();
        _state.SaveTracked(_state.AlertsFile, _alerts.SaveRules, "alert rules", atStop: true);
    }
}
