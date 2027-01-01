using System.Security.Principal;
using Microsoft.Win32;

namespace OpenNetLimit.Core;

/// <summary>One machine setting, shared by the desktop app, the CLI, and the SYSTEM service.</summary>
public static class DataLocation
{
    public const string RegistryPath = @"SOFTWARE\OpenNetLimit";
    public const string RegistryValue = "DataRoot";
    public const string FolderName = "OpenNetLimit";
    public const string EngineName = "Engine";

    public static string? Root
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return null;
            using var key = Registry.LocalMachine.OpenSubKey(RegistryPath);
            if (key?.GetValue(RegistryValue, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string path)
                return null;
            if (!IsRoot(path)) throw new InvalidDataException($"Invalid OpenNetLimit data location: {path}");
            return path;
        }
    }

    public static bool IsRoot(string path) => Path.IsPathFullyQualified(path) && char.IsAsciiLetter(path[0])
        && path[1] == ':' && path[2] == '\\' && !path.AsSpan(2).Contains(':') && Path.GetFullPath(path) == path
        && Path.GetFileName(path) == FolderName;

    public static bool IsLocalDirectory(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !char.IsAsciiLetter(path[0])) return false;
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(path)!);
            if (drive.DriveType != DriveType.Fixed || !drive.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
                return false;
            for (var current = new DirectoryInfo(path); current is not null; current = current.Parent)
                if (!current.Exists || current.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    public static bool CanCreate(string root, string engine, string profile) => IsRoot(root) && !Path.Exists(root)
        && !Under(root, engine) && !Under(root, profile) && IsLocalDirectory(Path.GetDirectoryName(root)!);

    private static bool Under(string path, string other) => path.StartsWith(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(other)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    public static string EngineDirectory => Root is { } root ? Path.Combine(root, EngineName)
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), FolderName);

    public static string Profile(string root, string sid) => Path.Combine(root, "Users", sid);

    public static string UserDirectory
    {
        get
        {
            if (OperatingSystem.IsWindows() && Root is { } root)
            {
                using var identity = WindowsIdentity.GetCurrent();
                if (identity.User is { } user)
                {
                    var folder = Profile(root, user.Value);
                    // Only the account that configured the location owns this private profile.
                    if (Directory.Exists(folder)) return folder;
                }
            }
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(string.IsNullOrEmpty(local) ? Path.GetTempPath() : local, FolderName);
        }
    }
}
