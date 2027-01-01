using System.Diagnostics;
using System.IO;
using System.Security.Principal;

namespace OpenNetLimit.UI.Services;

/// <summary>Only the UI that started this child owns its lifetime. Never stop an installed service.</summary>
internal sealed class PortableEngine : IDisposable
{
    internal static string Executable => Path.Combine(AppContext.BaseDirectory, "OpenNetLimit.Service.exe");
    private readonly Process _child;
    internal bool HasExited => _child.HasExited;

    internal static ProcessStartInfo StartInfo(string executable, bool monitorOnly)
    {
        var info = new ProcessStartInfo(executable)
        {
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true
        };
        info.ArgumentList.Add("--portable");
        if (monitorOnly) info.ArgumentList.Add("--monitor-only");
        return info;
    }

    internal PortableEngine(bool monitorOnly)
    {
        _child = Process.Start(StartInfo(Executable, monitorOnly))
            ?? throw new InvalidOperationException("OpenNetLimit.Service.exe");
    }

    // Elevate the UI once so that the same prompt also grants permission to edit rules.
    internal static ProcessStartInfo ElevateUi(bool minimized)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var arguments = SettingsCarry.ArgumentsFor(UiPaths.SettingsDirectory, identity.User);
        var info = UiPreferences.BuildElevationStartInfo(Environment.ProcessPath, arguments)
            ?? throw new InvalidOperationException("OpenNetLimit.UI.exe");
        if (minimized) info.ArgumentList.Add("--minimized");
        info.ArgumentList.Add("--continue-startup");
        return info;
    }

    private void RequestStop()
    {
        // Closing our only write handle also happens automatically if the UI crashes.
        if (_child.HasExited) return;
        try { _child.StandardInput.Close(); }
        catch (IOException) { /* The engine closed its end first. */ }
    }

    internal async Task StopAsync()
    {
        RequestStop();
        await _child.WaitForExitAsync().WaitAsync(ServiceStart.AnswerTimeout);
    }

    public void Dispose()
    {
        using (_child)
        {
            RequestStop();
            _child.WaitForExit(5000);
        }
    }
}
