using System.Diagnostics;
using System.IO;

namespace OpenNetLimit.UI.Services;

/// <summary>
/// Each program's own name for itself (the file description Task Manager shows, such as
/// "Microsoft Photos"), kept for recently seen programs.
/// </summary>
internal static class AppNames
{
    private static readonly AppMetadataCache<string> Names = new(1024, Read);

    /// <summary>The description of the program at <paramref name="path"/>, null when it has none worth showing.</summary>
    public static Task<string?> Of(string path) => Names.Of(path);

    private static string? Read(string path)
    {
        try
        {
            return Usable(FileVersionInfo.GetVersionInfo(path).FileDescription, Path.GetFileName(path));
        }
        catch
        {
            // Whatever is wrong with someone else's file, the row keeps the process name.
            return null;
        }
    }

    /// <summary>
    /// The description when it says more than the file name does: null when it's empty, too long
    /// to be a name, or only the file name again.
    /// </summary>
    internal static string? Usable(string? description, string fileName)
    {
        var name = description?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 64)
            return null;
        if (name.Equals(fileName, StringComparison.OrdinalIgnoreCase)
            || name.Equals(Path.GetFileNameWithoutExtension(fileName), StringComparison.OrdinalIgnoreCase))
            return null;
        return name;
    }
}
