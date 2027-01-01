using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using OpenNetLimit.UI.Services;

namespace OpenNetLimit.UI.ViewModels;

public partial class MainViewModel
{
    private ServiceInstallState _install;
    private bool _connecting;
    private bool _changingEngine;
    private bool _monitoringStopped;
    private string? _portableFailure;
    private readonly Func<ServiceInstallState> DetectInstallation;

    private bool Installed => _install == ServiceInstallState.Installed;
    // A different desktop or settings profile can observe a portable engine, but doesn't own its stdin.
    private bool OtherOwner => _portable is null && IsServiceConnected && (_engineStatus?.Portable == true || !Installed);
    public string EngineModeDisplay => LocalizationManager.Text(_portable is not null || _engineStatus?.Portable == true
        || _install == ServiceInstallState.NotInstalled ? "Monitor_Portable" : Installed ? "Monitor_Service" : "Service_Label");
    public bool EngineBusy => _changingEngine || _startingService || _settingStartWithWindows || _engineCommandRunning;
    public bool RequiresServiceEnable => (_monitoringStopped ? _stoppedStartType : _statusTracker.StoppedStartType)
        is ServiceStartType.Manual or ServiceStartType.Disabled;
    public bool CanStartMonitoring => !EngineBusy && !IsServiceConnected && _client.Impostor is null
        && (Installed ? OffersServiceStart : _install == ServiceInstallState.NotInstalled && _portable is null
            && _statusTracker.Current.State != ConnectionState.Connecting && File.Exists(PortableEngine.Executable));
    public bool CanStopMonitoring => !EngineBusy && !OtherOwner && (_portable is not null || Installed && !_monitoringStopped);
    public bool CanLeaveRunning => !EngineBusy && Installed && IsServiceConnected && _portable is null && !OtherOwner;
    public bool CanExitAll => !EngineBusy && !OtherOwner && _install != ServiceInstallState.Unknown;
    public bool CanInstallService => !EngineBusy && !OtherOwner && _install == ServiceInstallState.NotInstalled
        && _client.Impostor is null && SetupCheck.InstallScript is not null && File.Exists(PortableEngine.Executable);
    public bool CanUninstallService => !EngineBusy && Installed && _portable is null && SetupCheck.UninstallScript is not null;

    private void NotifyMonitoringActions()
    {
        OnPropertyChanged(nameof(EngineModeDisplay));
        OnPropertyChanged(nameof(EngineBusy));
        OnPropertyChanged(nameof(CanControlEngine));
        OnPropertyChanged(nameof(CanStartMonitoring));
        OnPropertyChanged(nameof(CanStopMonitoring));
        OnPropertyChanged(nameof(CanInstallService));
        OnPropertyChanged(nameof(CanUninstallService));
        OnPropertyChanged(nameof(CanLeaveRunning));
        OnPropertyChanged(nameof(CanExitAll));
        OnPropertyChanged(nameof(CanStartService));
        OnPropertyChanged(nameof(CanSetStartWithWindows));
    }

    private void ShowDisconnectedState()
    {
        if (_portable is { HasExited: true })
        {
            _portable.Dispose();
            _portable = null;
            _portableFailure = "Portable_Stopped";
        }
        if (_client.Impostor is not null)
            _statusTracker.ConnectFailed(_install, _client.LastError, _client.Impostor);
        else if (_monitoringStopped)
            _statusTracker.MonitoringStopped(Installed);
        else if (_install == ServiceInstallState.NotInstalled)
            _statusTracker.PortableDisconnected(_portable is not null ? null : _portableFailure ??
                (File.Exists(PortableEngine.Executable) ? "Status_ServiceNotInstalled_Detail" : "Setup_CheckServiceMissingSetup"));
        else if (Installed)
            _statusTracker.ConnectFailed(_install, _client.LastError, startType: _stoppedStartType);
        else
            _statusTracker.PortableDisconnected("Setup_CheckServiceUnknown");
    }

    private bool LaunchPortable()
    {
        _monitoringStopped = false;
        _portableFailure = null;
        try
        {
            if (!IsAdmin)
            {
                if (!Environment.GetCommandLineArgs().Contains("--continue-startup"))
                {
                    // The elevated UI takes ownership through the normal single-instance handover.
                    using var process = Process.Start(PortableEngine.ElevateUi(_minimizedAtStartup));
                    if (process is not null) return true;
                }
                _portableFailure = "Portable_Declined";
                return false;
            }
            _portable = new PortableEngine(UiPreferences.Load().PortableMonitorOnly);
            _statusTracker.PortableDisconnected(null);
            NotifyMonitoringActions();
            return true;
        }
        catch (Win32Exception ex) when (UiPreferences.IsUacCancelled(ex))
        {
            _portableFailure = "Portable_Declined";
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            _portableFailure = "Portable_Stopped";
            ShowError(LocalizationManager.Format("ServiceStart_Failed", ex.Message));
        }
        return false;
    }

    public async Task<bool> StartMonitoringAsync()
    {
        if (!CanStartMonitoring || _disposed) return false;
        if (Installed) return await StartServiceAsync();
        if (!LaunchPortable())
        {
            ShowDisconnectedState();
            return false;
        }
        if (_portable is null) return true; // The elevated window continues startup.
        await TryConnectAsync();
        return _portable is not null;
    }

    public Task<bool> StopMonitoringAsync() => ChangeMonitoringAsync(CanStopMonitoring, async () =>
    {
        if (_portable is not null)
            await StopOwnedEngineAsync();
        else
        {
            // sc stop can return while STOP_PENDING. Don't exit, or report success, until STOPPED.
            if (await ReadServiceStopCode() is null)
            {
                var code = await RunElevated(ServiceStart.BuildStopInfo());
                if (code is null) return false;
                const int notActive = 1062;
                if (code is not (0 or notActive)) throw new Win32Exception(code.Value);
                var elapsed = Stopwatch.StartNew();
                while (await ReadServiceStopCode() is null)
                {
                    if (elapsed.Elapsed >= ServiceStart.AnswerTimeout) throw new TimeoutException();
                    await Task.Delay(250);
                }
            }
            _stoppedStartType = ReadRunningStartType();
        }
        MarkStopped();
        return true;
    });

    private async Task StopOwnedEngineAsync()
    {
        if (_portable is not { } child) return;
        await child.StopAsync();
        child.Dispose();
        _portable = null;
    }

    private void MarkStopped()
    {
        _monitoringStopped = true;
        _stoppedStartTypeRead = false;
        OnDisconnected();
        _statusTracker.MonitoringStopped(Installed);
    }

    internal async Task<bool> ChangeStorageAsync(string root)
    {
        if (!IsAdmin || !CanExitAll || !File.Exists(PortableEngine.Executable))
        {
            ShowError(LocalizationManager.Text("Storage_Unavailable"));
            return false;
        }
        if (CanStopMonitoring && !await StopMonitoringAsync()) return false;

        return await ChangeMonitoringAsync(CanExitAll, async () =>
        {
            // The companion executable holds the engine mutex while copying and publishing the setting.
            var info = new ProcessStartInfo(PortableEngine.Executable)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
                StandardErrorEncoding = System.Text.Encoding.UTF8, WorkingDirectory = AppContext.BaseDirectory
            };
            info.ArgumentList.Add("--relocate-data");
            info.ArgumentList.Add(root);
            using var process = Process.Start(info) ?? throw new InvalidOperationException(info.FileName);
            var error = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            if (process.ExitCode != 0 || Core.DataLocation.Root != root)
            {
                ShowError(LocalizationManager.Format("Storage_Failed", string.IsNullOrWhiteSpace(error)
                    ? LocalizationManager.Text("Storage_Unavailable") : error.Trim()));
                return false;
            }
            MarkStopped();
            Notice.Show(new Notice(LocalizationManager.Format("Storage_Done", root)));
            return true;
        });
    }

    internal Func<string, Task<string?>> CheckInstall { get; set; } = SetupCheck.CheckInstallAsync;

    public Task<bool> InstallServiceAsync(bool monitorOnly) => ChangeMonitoringAsync(CanInstallService, async () =>
    {
        var script = SetupCheck.InstallScript ?? throw new FileNotFoundException(LocalizationManager.Text("Setup_CheckServiceMissingSetup"));
        if (await CheckInstall(script) is { } reason)
            throw new InvalidOperationException(reason);
        // Both modes share the same pipe, ETW session and database. Finish the last write first.
        if (_portable is not null)
        {
            await StopOwnedEngineAsync();
            MarkStopped();
        }
        if (!await RunServiceScriptAsync(script, monitorOnly, ServiceInstallState.Installed)) return false;
        _monitoringStopped = false;
        _stoppedStartTypeRead = false;
        _reconnectTimer.Start();
        return true;
    });

    public Task<bool> UninstallServiceAsync() => ChangeMonitoringAsync(CanUninstallService, async () =>
    {
        if (!await RunServiceScriptAsync(SetupCheck.UninstallScript, false, ServiceInstallState.NotInstalled)) return false;
        MarkStopped();
        return true;
    });

    private async Task<bool> RunServiceScriptAsync(string? script, bool monitorOnly, ServiceInstallState expected)
    {
        if (script is null || SetupCheck.BuildScriptStartInfo(script, monitorOnly) is not { } info)
            throw new FileNotFoundException(LocalizationManager.Text("Setup_CheckServiceMissingSetup"));
        var code = await RunElevated(info);
        _install = DetectInstallation();
        if (code is null) return false;
        if (code != 0 || _install != expected)
            throw new InvalidOperationException(LocalizationManager.Format("Monitor_ScriptFailed", Path.GetFileName(script), code.Value));
        return true;
    }

    private async Task<bool> ChangeMonitoringAsync(bool allowed, Func<Task<bool>> change)
    {
        if (!allowed || _disposed) return false;
        _changingEngine = true;
        _launchOnFirstFailure = false;
        NotifyMonitoringActions();
        var progress = new Notice(LocalizationManager.Text("Setup_CheckWorking"), Stays: true);
        Notice.Show(progress);
        try
        {
            if (!await change())
            {
                ShowError(LocalizationManager.Text("Monitor_Cancelled"));
                return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or TimeoutException)
        {
            ShowError(ex is TimeoutException ? LocalizationManager.Text("Monitor_StopTimeout") : ex.Message);
            return false;
        }
        finally
        {
            Notice.Withdraw(progress);
            _changingEngine = false;
            NotifyMonitoringActions();
            if (!_disposed && !IsServiceConnected && !_monitoringStopped) _ = TryConnectAsync();
        }
    }
}
