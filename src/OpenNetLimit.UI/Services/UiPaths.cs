using System.IO;

namespace OpenNetLimit.UI.Services;

/// <summary>
/// Where the app keeps per-user settings (theme, language, first-run marker).
/// OPENNETLIMIT_UI_SETTINGS_DIR moves them, which keeps automated UI runs away from
/// the real profile.
/// </summary>
public static class UiPaths
{
    public const string SettingsDirectoryVariable = "OPENNETLIMIT_UI_SETTINGS_DIR";

    public static string SettingsDirectory
    {
        get
        {
            var overridden = Environment.GetEnvironmentVariable(SettingsDirectoryVariable);
            return string.IsNullOrWhiteSpace(overridden)
                ? Core.DataLocation.UserDirectory
                : overridden;
        }
    }

    // Separate settings profiles must not activate or close an unrelated user's window.
    // Keep the original names for the normal and elevated copies, even across user accounts.
    internal static string InstancePrefix
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(SettingsDirectoryVariable)))
                return SingleInstance.DefaultPrefix;
            var profile = Path.TrimEndingDirectorySeparator(Path.GetFullPath(SettingsDirectory)).ToUpperInvariant();
            var id = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(profile));
            return SingleInstance.DefaultPrefix + Convert.ToHexString(id) + ".";
        }
    }

    public static string SettingsFile(string name) => Path.Combine(SettingsDirectory, name);
}
