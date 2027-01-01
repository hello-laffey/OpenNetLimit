using System.Diagnostics;
using System.IO;
using System.Windows.Media;
using OpenNetLimit.Core.Security;

namespace OpenNetLimit.UI.Services;

internal enum HistoryFileState { Present, Missing, Unavailable }

internal sealed record HistoryProgramInfo(HistoryFileState State, string? Description = null, string? Vendor = null,
    uint? Signature = null, ImageSource? Icon = null);

/// <summary>
/// Only inspect rows the grid has brought into view. Serialize disk and trust checks; a refresh
/// rechecks the path before reusing metadata, so moving or replacing a file changes its status.
/// </summary>
internal sealed class HistoryProgramCache
{
    private static readonly HistoryProgramInfo Unavailable = new(HistoryFileState.Unavailable);
    private static readonly HistoryProgramInfo Missing = new(HistoryFileState.Missing);
    private readonly SemaphoreSlim _reader = new(1);
    private readonly ProgramPathCache<(DateTime Created, DateTime Modified, long Length, HistoryProgramInfo Info)> _cache = new(256);

    public async Task<HistoryProgramInfo> ReadAsync(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!LocalDrivePathValidator.HasLocalDrivePrefix(path))
            return Unavailable;

        await _reader.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => ReadLocal(path, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _reader.Release();
        }
    }

    private HistoryProgramInfo ReadLocal(string path, CancellationToken cancellationToken)
    {
        try
        {
            // Never pass a network path, mapped drive, cloud placeholder or unverified link to
            // the version, icon or signature readers. Access denied is not evidence of deletion.
            if (new DriveInfo(path[..3]).DriveType != DriveType.Fixed)
                return Unavailable;
            if (!LocalDrivePathValidator.TryResolveLocalFile(path, out var local, out var status, out _))
            {
                _cache.Remove(path);
                return status == LocalPathValidationStatus.NotFound ? Missing : Unavailable;
            }
            var file = new FileInfo(local);
            if ((file.Attributes & (FileAttributes.Offline | FileAttributes.ReparsePoint)) != 0)
            {
                _cache.Remove(local);
                return Unavailable;
            }

            var created = file.CreationTimeUtc;
            var modified = file.LastWriteTimeUtc;
            var length = file.Length;
            if (_cache.TryGet(local, out var cached))
            {
                if (cached.Created == created && cached.Modified == modified && cached.Length == length)
                    return cached.Info;
                _cache.Remove(local);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var version = FileVersionInfo.GetVersionInfo(local);
            cancellationToken.ThrowIfCancellationRequested();
            var signature = Authenticode.VerifyEmbedded(local);
            cancellationToken.ThrowIfCancellationRequested();
            var icon = AppIcons.Read(local);
            var info = new HistoryProgramInfo(HistoryFileState.Present, Label(version.FileDescription), Label(version.CompanyName), signature, icon);
            _cache.Add(local, (created, modified, length, info));
            return info;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
            or System.Security.SecurityException or System.ComponentModel.Win32Exception)
        {
            _cache.Remove(path);
            return Unavailable;
        }
    }

    private static string? Label(string? value) => string.IsNullOrWhiteSpace(value) ? null
        : value.Trim().Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
}
