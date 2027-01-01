using System.ComponentModel;
using System.Diagnostics;
using OpenNetLimit.Core.Diagnostics;
using OpenNetLimit.Core.IPC;
using OpenNetLimit.UI.Services;
using OpenNetLimit.UI.ViewModels;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>The strip's Start service button. Nothing here starts a program or asks for administrator rights.</summary>
[Collection(CultureSwitchingCollection.Name)]
public sealed class ServiceStartTests
{
    private const string StoppedByACrash = """
        SERVICE_NAME: OpenNetLimit
                TYPE               : 10  WIN32_OWN_PROCESS
                STATE              : 1  STOPPED
                WIN32_EXIT_CODE    : 1067  (0x42b)
                SERVICE_EXIT_CODE  : 0  (0x0)
                CHECKPOINT         : 0x0
                WAIT_HINT          : 0x0
        """;

    [Fact]
    public void StartService_IsOfferedForAStoppedService_AndSaysWhatWindowsAnswered() => WpfApp.Run(() =>
    {
        using var viewModel = new MainViewModel();
        ProcessStartInfo? ran = null;
        int? exitCode = 1058;
        viewModel.ReadServiceStopCode = () => Task.FromResult<int?>(null);
        viewModel.ReadServiceStartType = () => Task.FromResult<ServiceStartType?>(ServiceStartType.Automatic);
        viewModel.RunElevated = startInfo =>
        {
            ran = startInfo;
            Assert.False(viewModel.CanStartService);
            return Task.FromResult(exitCode);
        };
        string? Start()
        {
            Assert.True(viewModel.StartServiceAsync().IsCompletedSuccessfully);
            return viewModel.Notice.Text;
        }

        viewModel.StatusTracker.ConnectFailed(ServiceInstallState.NotInstalled, null);
        Assert.False(viewModel.OffersServiceStart);
        Assert.Equal(LocalizationManager.Text("Status_ServiceNotInstalled_Detail"), viewModel.StatusDetail);
        viewModel.StatusTracker.ConnectFailed(ServiceInstallState.Installed, null);
        Assert.True(viewModel.OffersServiceStart);

        // Windows refused to start it.
        Assert.EndsWith(new Win32Exception(1058).Message, Start());
        Assert.True(viewModel.Notice.IsError);
        Assert.Equal(("runas", ProcessWindowStyle.Hidden), (ran!.Verb, ran.WindowStyle));
        Assert.EndsWith("sc.exe", ran.FileName);
        Assert.Equal(["start", "OpenNetLimit"], ran.ArgumentList);
        Assert.True(viewModel.CanStartService);

        // It started, and stopped again.
        exitCode = 0;
        viewModel.ReadServiceStopCode = () => Task.FromResult(ServiceStart.StopCodeIn(StoppedByACrash));
        Assert.EndsWith(new Win32Exception(1067).Message, Start());

        // The administrator prompt was declined.
        exitCode = null;
        Assert.Null(Start());

        // It answers.
        exitCode = 0;
        viewModel.ApplyEngineStatus(new DiagnosticInfo { Running = true }, announceUnload: false);
        Assert.Equal(LocalizationManager.Text("ServiceStart_Done"), Start());
        Assert.False(viewModel.Notice.IsError);
        viewModel.Notice.Clear();
    });

    [Theory]
    [InlineData(ServiceStartType.Automatic, 0, true)]
    [InlineData(ServiceStartType.Manual, 1067, true)]
    [InlineData(ServiceStartType.Disabled, 0, false)]
    [InlineData(ServiceStartType.Automatic, null, false)]
    [InlineData(null, 0, false)]
    public void AutomaticLaunch_OnlyStartsConfirmedStoppedServices_WithoutChangingStartType(
        ServiceStartType? startType, int? stopped, bool expected) => WpfApp.Run(() =>
    {
        using var vm = new MainViewModel();
        vm.StatusTracker.ConnectFailed(ServiceInstallState.Installed, null, startType: startType);
        vm.ReadServiceStopCode = () => Task.FromResult(stopped);
        ProcessStartInfo? command = null;
        vm.RunElevated = info =>
        {
            command = info;
            return Task.FromResult<int?>(null); // Declining must leave the manual action available.
        };
        Assert.True(vm.StartInstalledIfStoppedAsync(startType).IsCompletedSuccessfully);
        Assert.Equal(expected, command is not null);
        if (expected)
        {
            Assert.EndsWith("sc.exe", command!.FileName);
            Assert.Equal(["start", "OpenNetLimit"], command.ArgumentList);
            Assert.True(vm.CanStartService);
        }
    });

    [Fact]
    public void AnEngineThatConnectedDuringTheStateQuery_IsNotStartedAgain() => WpfApp.Run(() =>
    {
        using var vm = new MainViewModel();
        vm.StatusTracker.ConnectFailed(ServiceInstallState.Installed, null);
        vm.ReadServiceStopCode = () =>
        {
            vm.StatusTracker.StatusReceived(new DiagnosticInfo { Running = true, Portable = true });
            return Task.FromResult<int?>(0);
        };
        vm.RunElevated = _ => throw new InvalidOperationException("Unexpected elevation");
        Assert.True(vm.StartInstalledIfStoppedAsync(ServiceStartType.Manual).IsCompletedSuccessfully);
        Assert.Equal(LocalizationManager.Text("Portable_Connected"), vm.StatusText);
        Assert.False(vm.OffersServiceStart);
    });

    [Fact]
    public void StoppingWaitsForWindows_AndAnExplicitRestartRemainsAvailable() => WpfApp.RunAndWait(async () =>
    {
        using var vm = new MainViewModel(false, false, () => ServiceInstallState.Installed);
        vm.ApplyEngineStatus(new DiagnosticInfo { Running = true }, announceUnload: false);
        Assert.True(vm.CanLeaveRunning);
        Assert.True(vm.CanStopMonitoring);
        var stopped = new TaskCompletionSource<int?>();
        bool requested = false;
        vm.ReadServiceStopCode = () => requested ? stopped.Task : Task.FromResult<int?>(null);
        vm.ReadRunningStartType = () => ServiceStartType.Manual;
        vm.RunElevated = command =>
        {
            Assert.Equal(["stop", "OpenNetLimit"], command.ArgumentList);
            requested = true;
            return Task.FromResult<int?>(0);
        };

        var stopping = vm.StopMonitoringAsync();
        Assert.False(stopping.IsCompleted);
        Assert.False(vm.CanExitAll);
        Assert.False(vm.CanLeaveRunning);
        Assert.False(await vm.StopMonitoringAsync());
        stopped.SetResult(0);
        Assert.True(await stopping);
        Assert.False(vm.IsServiceConnected);
        Assert.False(vm.CanStopMonitoring);
        Assert.True(vm.CanExitAll);
        Assert.True(vm.CanStartMonitoring);
        Assert.True(vm.RequiresServiceEnable);
        Assert.Equal(LocalizationManager.Text("Monitor_Stopped"), vm.StatusText);
    });

    [Theory]
    [InlineData(null)]
    [InlineData(5)]
    public void CancellingOrFailingToStop_DoesNotAllowExitOrLoseTheRunningState(int? exitCode) => WpfApp.RunAndWait(async () =>
    {
        using var vm = new MainViewModel(false, false, () => ServiceInstallState.Installed);
        vm.ApplyEngineStatus(new DiagnosticInfo { Running = true }, announceUnload: false);
        vm.ReadServiceStopCode = () => Task.FromResult<int?>(null);
        vm.RunElevated = _ => Task.FromResult(exitCode);
        Assert.False(await vm.StopMonitoringAsync());
        Assert.True(vm.IsServiceConnected);
        Assert.True(vm.CanLeaveRunning);
        Assert.True(vm.CanStopMonitoring);
        Assert.True(vm.Notice.IsError);
    });

    [Fact]
    public void APortableEngineOwnedByAnotherWindow_IsNeverStoppedAsAWindowsService() => WpfApp.RunAndWait(async () =>
    {
        using var vm = new MainViewModel(false, false, () => ServiceInstallState.Installed);
        vm.ApplyEngineStatus(new DiagnosticInfo { Running = true, Portable = true }, announceUnload: false);
        vm.RunElevated = _ => throw new InvalidOperationException("Unexpected elevation");
        Assert.False(await vm.StopMonitoringAsync());
        Assert.False(vm.CanExitAll);
        Assert.False(vm.CanLeaveRunning);
        Assert.Equal(LocalizationManager.Text("Monitor_Portable"), vm.EngineModeDisplay);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InstallingHonoursTheChosenMode_AndRemovingReturnsToPortableStopped(bool monitorOnly) => WpfApp.RunAndWait(async () =>
    {
        var install = ServiceInstallState.NotInstalled;
        using var vm = new MainViewModel(false, false, () => install);
        vm.CheckInstall = _ => Task.FromResult<string?>(null);
        vm.RunElevated = info =>
        {
            Assert.False(vm.CanExitAll);
            Assert.False(vm.CanInstallService);
            Assert.False(vm.CanUninstallService);
            Assert.Equal("runas", info.Verb);
            var script = Path.GetFileName(info.ArgumentList[info.ArgumentList.IndexOf("-File") + 1]);
            if (install == ServiceInstallState.NotInstalled)
            {
                Assert.Equal("Install-Service.ps1", script);
                Assert.Equal(monitorOnly, info.ArgumentList.Contains("-MonitorOnly"));
                install = ServiceInstallState.Installed;
            }
            else
            {
                Assert.Equal("Uninstall-Service.ps1", script);
                Assert.DoesNotContain("-MonitorOnly", info.ArgumentList);
                install = ServiceInstallState.NotInstalled;
            }
            return Task.FromResult<int?>(0);
        };

        Assert.True(await vm.InstallServiceAsync(monitorOnly));
        Assert.Equal(LocalizationManager.Text("Monitor_Service"), vm.EngineModeDisplay);
        Assert.True(vm.CanUninstallService);
        Assert.False(vm.CanInstallService);
        vm.ApplyEngineStatus(new DiagnosticInfo { Running = true, MonitorOnly = monitorOnly }, announceUnload: false);
        Assert.True(vm.CanLeaveRunning);
        Assert.True(await vm.UninstallServiceAsync());
        Assert.Equal(LocalizationManager.Text("Monitor_Portable"), vm.EngineModeDisplay);
        Assert.True(vm.CanStartMonitoring);
        Assert.False(vm.CanStopMonitoring);
        Assert.False(vm.CanLeaveRunning);
    });

    [Fact]
    public void UnsafeSourceIsExplainedWithoutRequestingElevation() => WpfApp.RunAndWait(async () =>
    {
        using var vm = new MainViewModel(false, false, () => ServiceInstallState.NotInstalled);
        vm.CheckInstall = _ => Task.FromResult<string?>(LocalizationManager.Format("Install_UnsafeFolder", @"Users can change D:\Shared"));
        vm.RunElevated = _ => throw new InvalidOperationException("Unexpected elevation");
        Assert.False(await vm.InstallServiceAsync(true));
        Assert.True(vm.Notice.IsError);
        Assert.Contains(@"D:\Shared", vm.Notice.Text);
        Assert.True(vm.CanInstallService);
    });

    [Fact]
    public void UninstallCannotReportSuccessWhileStillRegistered() => WpfApp.RunAndWait(async () =>
    {
        using var vm = new MainViewModel(false, false, () => ServiceInstallState.Installed);
        vm.ApplyEngineStatus(new DiagnosticInfo { Running = true }, announceUnload: false);
        vm.RunElevated = _ => Task.FromResult<int?>(0);
        Assert.False(await vm.UninstallServiceAsync());
        Assert.True(vm.CanLeaveRunning);
        Assert.True(vm.Notice.IsError);
        Assert.Contains("Uninstall-Service.ps1", vm.Notice.Text);
    });

    private static string Config(string startType) => $"""
        [SC] QueryServiceConfig SUCCESS

        SERVICE_NAME: OpenNetLimit
                TYPE               : 10  WIN32_OWN_PROCESS
                START_TYPE         : {startType}
                ERROR_CONTROL      : 1   NORMAL
                BINARY_PATH_NAME   : "C:\Program Files\OpenNetLimit\OpenNetLimit.Service.exe"
                LOAD_ORDER_GROUP   :
                TAG                : 0
                DISPLAY_NAME       : OpenNetLimit
                DEPENDENCIES       :
                SERVICE_START_NAME : LocalSystem
        """;

    [Theory]
    [InlineData("2   AUTO_START", ServiceStartType.Automatic)]
    [InlineData("2   AUTO_START  (DELAYED)", ServiceStartType.Automatic)]
    [InlineData("3   DEMAND_START", ServiceStartType.Manual)]
    [InlineData("4   DISABLED", ServiceStartType.Disabled)]
    [InlineData(null, null)]
    public void TheStartType_IsReadFromScQc(string? startType, ServiceStartType? expected) =>
        Assert.Equal(expected, ServiceStart.StartTypeIn(startType is null
            ? "[SC] OpenService FAILED 1060:\r\n\r\nThe specified service does not exist as an installed service.\r\n"
            : Config(startType)));

    [Fact]
    public void AServiceSetToStartByHand_IsSetBackToAutomatic_InTheSameAdministratorStep() => WpfApp.Run(() =>
    {
        using var viewModel = new MainViewModel();
        ProcessStartInfo? ran = null;
        viewModel.ReadServiceStopCode = () => Task.FromResult<int?>(null);
        viewModel.ReadServiceStartType = () => Task.FromResult<ServiceStartType?>(ServiceStartType.Manual);
        viewModel.RunElevated = startInfo =>
        {
            ran = startInfo;
            return Task.FromResult<int?>(1058);
        };

        viewModel.StatusTracker.ConnectFailed(ServiceInstallState.Installed, null, startType: ServiceStartType.Manual);
        Assert.Equal(LocalizationManager.Text("Status_ServiceNotRunning_Manual"), viewModel.StatusDetail);
        viewModel.StatusTracker.ConnectFailed(ServiceInstallState.Installed, null, startType: ServiceStartType.Disabled);
        Assert.Equal(LocalizationManager.Text("Status_ServiceNotRunning_Disabled"), viewModel.StatusDetail);
        Assert.True(viewModel.OffersServiceStart);

        Assert.True(viewModel.StartServiceAsync().IsCompletedSuccessfully);
        Assert.Equal(("runas", ProcessWindowStyle.Hidden), (ran!.Verb, ran.WindowStyle));
        Assert.EndsWith("cmd.exe", ran.FileName);
        Assert.Empty(ran.ArgumentList);
        var sc = Path.Combine(Environment.SystemDirectory, "sc.exe");
        // The start runs only when the change worked; cmd drops the outer quotes.
        Assert.Equal($"/c \"\"{sc}\" config OpenNetLimit start= auto && \"{sc}\" start OpenNetLimit\"", ran.Arguments);
        Assert.EndsWith(new Win32Exception(1058).Message, viewModel.Notice.Text);
        viewModel.Notice.Clear();
    });

    [Theory]
    [InlineData(ServiceStartValue.Automatic, null)]
    [InlineData(null, null)]
    [InlineData(ServiceStartValue.Manual, "StartType_Warning_Manual")]
    [InlineData(ServiceStartValue.Disabled, "StartType_Warning_Disabled")]
    public void ARunningServiceThatWontStartWithWindows_SaysSo_AndOneAdministratorStepSetsItBack(int? startValue, string? warning) => WpfApp.Run(() =>
    {
        using var viewModel = new MainViewModel();
        ProcessStartInfo? ran = null;
        int? exitCode = 5;
        viewModel.ReadRunningStartType = () => ServiceStart.StartTypeFor(startValue);
        viewModel.RunElevated = startInfo =>
        {
            ran = startInfo;
            Assert.False(viewModel.CanSetStartWithWindows);
            if (exitCode == 0)
                startValue = ServiceStartValue.Automatic;
            return Task.FromResult(exitCode);
        };

        viewModel.ReadStartTypeWhileConnected();
        // Only a service that answers gets the warning; a stopped one has the strip.
        Assert.Null(viewModel.StartTypeWarning);
        viewModel.ApplyEngineStatus(new DiagnosticInfo { Running = true }, announceUnload: false);
        Assert.Equal(warning is null ? null : LocalizationManager.Text(warning), viewModel.StartTypeWarning);
        Assert.Equal(warning is not null, viewModel.CanSetStartWithWindows);
        if (warning is null)
            return;

        // Windows refused the change.
        Assert.True(viewModel.SetStartWithWindowsAsync().IsCompletedSuccessfully);
        Assert.Equal(("runas", ProcessWindowStyle.Hidden), (ran!.Verb, ran.WindowStyle));
        Assert.EndsWith("sc.exe", ran.FileName);
        Assert.Equal(["config", "OpenNetLimit", "start=", "auto"], ran.ArgumentList);
        Assert.EndsWith(new Win32Exception(5).Message, viewModel.Notice.Text);
        Assert.True(viewModel.CanSetStartWithWindows);

        exitCode = 0;
        Assert.True(viewModel.SetStartWithWindowsAsync().IsCompletedSuccessfully);
        Assert.Null(viewModel.StartTypeWarning);
        Assert.Equal(LocalizationManager.Text("StartType_Fixed"), viewModel.Notice.Text);
        viewModel.Notice.Clear();
    });
}
