using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;
using OpenNetLimit.Core;

namespace OpenNetLimit.Service.Storage;

/// <summary>Runs under the same global mutex as both engine modes. Never copy an open SQLite database.</summary>
internal static class StorageMigration
{
    internal static int Run(string root)
    {
        if (!EngineWorker.IsRunningAsAdmin()) return 1;
        try
        {
            if (DataLocation.Root is { } current) CheckDirectory(current);
            using var key = Registry.LocalMachine.CreateSubKey(DataLocation.RegistryPath);
            CopyAndPublish(DataLocation.EngineDirectory, DataLocation.UserDirectory, root,
                path => key.SetValue(DataLocation.RegistryValue, path, RegistryValueKind.String));
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or System.Security.SecurityException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            Console.Error.WriteLine(ex.Message);
            return 3;
        }
    }

    internal static void CheckDirectory(string path)
    {
        if (!DataLocation.IsLocalDirectory(path))
            throw new IOException($"A local NTFS directory without links is required: {path}");
    }

    internal static void CopyAndPublish(string engine, string profile, string root, Action<string> publish)
    {
        if (!DataLocation.CanCreate(root, engine, profile))
            throw new IOException($"Choose a new local NTFS location outside the current data folders: {root}");
        string parent = Path.GetDirectoryName(root)!;

        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new UnauthorizedAccessException();
        var owner = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)
            ? new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) : user;
        var staging = new DirectoryInfo(Path.Combine(parent, $".OpenNetLimit-{Guid.NewGuid():N}"));
        staging.Create(PrivateFolder(owner));
        try
        {
            var destination = Path.Combine(staging.FullName, DataLocation.EngineName);
            new DirectoryInfo(destination).Create(PrivateFolder(owner));
            CopyTree(engine, destination, trustedOnly: true);
            var settings = DataLocation.Profile(staging.FullName, user.Value);
            Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
            new DirectoryInfo(settings).Create(PrivateFolder(user));
            CopyTree(profile, settings, trustedOnly: false);

            // Move within one volume. Never merge with, overwrite, or delete a pre-existing store.
            Directory.Move(staging.FullName, root);
            publish(root);
        }
        finally
        {
            if (Directory.Exists(staging.FullName)) Directory.Delete(staging.FullName, recursive: true);
        }
    }

    private static DirectorySecurity PrivateFolder(SecurityIdentifier owner)
    {
        var permissions = new DirectorySecurity();
        permissions.SetAccessRuleProtection(true, false);
        permissions.SetOwner(owner);
        foreach (var account in new[] { owner, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                     new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) }.Distinct())
            permissions.AddAccessRule(new FileSystemAccessRule(account, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        return permissions;
    }

    private static void CopyTree(string source, string target, bool trustedOnly)
    {
        var folder = new DirectoryInfo(source);
        if (!folder.Exists)
        {
            // Missing on first launch is fine. Access denied, however, must not become an empty migration.
            try { _ = File.GetAttributes(source); }
            catch (DirectoryNotFoundException) { return; }
            catch (FileNotFoundException) { return; }
            throw new IOException(source);
        }
        if (folder.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException(source);
        foreach (var entry in folder.EnumerateFileSystemInfos())
        {
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException(entry.FullName);
            var path = Path.Combine(target, entry.Name);
            if (entry is DirectoryInfo)
            {
                Directory.CreateDirectory(path);
                CopyTree(entry.FullName, path, trustedOnly);
                continue;
            }
            // Never turn files a regular user could have changed into trusted service state.
            if (trustedOnly && !DataFolderAccess.IsTrustedFile(entry.FullName))
                throw new UnauthorizedAccessException(entry.FullName);
            using var input = File.Open(entry.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var output = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            input.CopyTo(output);
            output.Flush(flushToDisk: true);
        }
    }
}
