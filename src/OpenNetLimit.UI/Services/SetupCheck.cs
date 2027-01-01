using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text.RegularExpressions;
using OpenNetLimit.Core.Diagnostics;

namespace OpenNetLimit.UI.Services;

/// <summary>How one thing the setup needs stands: there, missing, or not known.</summary>
internal enum CheckMark
{
    Ok,
    Missing,
    Unknown
}

/// <summary>What the service can be asked to do from the setup: nothing, start, or install.</summary>
internal enum ServiceFix
{
    None,
    Start,
    Install
}

/// <summary>One line of the setup's checklist: its mark, what it says, and what a button beside it does.</summary>
internal sealed record CheckLine(CheckMark Mark, string Text, ServiceFix Fix = ServiceFix.None);

/// <summary>
/// The setup's live look at what OpenNetLimit needs: administrator rights in this window, and the
/// service installed and running. The ZIP carries Install-Service.ps1 beside the app, so there the
/// setup can install the service too.
/// </summary>
internal static class SetupCheck
{
    /// <summary>The script that installs the service from the ZIP, null when the app didn't come with one.</summary>
    internal static string? InstallScript => FindScript("Install-Service.ps1");
    internal static string? UninstallScript => FindScript("Uninstall-Service.ps1");

    private static string? FindScript(string file)
    {
        var path = Path.Combine(AppContext.BaseDirectory, file);
        return File.Exists(path) ? path : null;
    }

    internal static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    internal static CheckLine Admin(bool isAdministrator) => isAdministrator
        ? new CheckLine(CheckMark.Ok, LocalizationManager.Text("Setup_CheckAdminYes"))
        : new CheckLine(CheckMark.Missing, LocalizationManager.Text("Setup_CheckAdminNo"));

    /// <param name="running">Whether Windows says the service is running, null when it didn't say.</param>
    internal static CheckLine Service(ServiceInstallState install, bool? running, bool canInstall) => install switch
    {
        ServiceInstallState.NotInstalled when canInstall =>
            new CheckLine(CheckMark.Ok, LocalizationManager.Text("Setup_CheckServiceMissing"), ServiceFix.Install),
        ServiceInstallState.NotInstalled =>
            new CheckLine(CheckMark.Missing, LocalizationManager.Text("Setup_CheckServiceMissingSetup")),
        ServiceInstallState.Installed when running == true =>
            new CheckLine(CheckMark.Ok, LocalizationManager.Text("Setup_CheckServiceRunning")),
        ServiceInstallState.Installed when running == false =>
            new CheckLine(CheckMark.Missing, LocalizationManager.Text("Setup_CheckServiceStopped"), ServiceFix.Start),
        _ => new CheckLine(CheckMark.Unknown, LocalizationManager.Text("Setup_CheckServiceUnknown"))
    };

    /// <summary>Reads whether the service runs, null when Windows doesn't say.</summary>
    internal static async Task<bool?> IsServiceRunningAsync()
    {
        try
        {
            return RunningIn(await new DiagnoseSources().QueryService(ServiceStatusTracker.ServiceName, CancellationToken.None));
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or TimeoutException)
        {
            return null;
        }
    }

    /// <summary>Reads the state <c>sc query</c> prints, its second number, which is 4 while running. The words follow Windows' language.</summary>
    internal static bool? RunningIn(string queryOutput)
    {
        var numbers = Regex.Matches(queryOutput, @":\s*(\d+)\b").Select(match => match.Groups[1].Value).ToList();
        return numbers.Count >= 2 ? numbers[1] == "4" : null;
    }

    // The elevated run hides stderr. Check under the caller's token first, while portable
    // monitoring is still running and we can report the offending account, path or file.
    internal static async Task<string?> CheckInstallAsync(string script)
    {
        var info = BuildScriptStartInfo(script);
        if (info is null) return LocalizationManager.Text("Setup_CheckServiceMissingSetup");
        info.UseShellExecute = false;
        info.Verb = string.Empty;
        info.CreateNoWindow = true;
        info.RedirectStandardOutput = info.RedirectStandardError = true;
        info.StandardOutputEncoding = info.StandardErrorEncoding = System.Text.Encoding.UTF8;
        info.Environment.Remove("PSModulePath");
        info.ArgumentList.Add("-CheckOnly");
        using var process = Process.Start(info) ?? throw new InvalidOperationException(info.FileName);
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var detail = (await stdout).Trim();
        var error = (await stderr).Trim();
        return process.ExitCode switch
        {
            0 => null,
            10 => LocalizationManager.Format("Install_Incomplete", detail),
            11 => LocalizationManager.Format("Install_NameTaken", detail),
            12 => LocalizationManager.Format("Install_UnsafeFolder", detail),
            _ => LocalizationManager.Format("Setup_FixFailed", error.Length == 0 ? process.ExitCode : error)
        };
    }

    /// <summary>Runs a packaged service script as administrator, hidden.</summary>
    internal static ProcessStartInfo? BuildScriptStartInfo(string script, bool monitorOnly = false)
    {
        List<string> arguments = ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script];
        if (monitorOnly) arguments.Add("-MonitorOnly");
        var startInfo = UiPreferences.BuildElevationStartInfo(
            Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"), arguments);
        if (startInfo is not null)
            startInfo.WindowStyle = ProcessWindowStyle.Hidden;
        return startInfo;
    }
}
