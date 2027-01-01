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
    private const int Capacity = 256;
    private readonly SemaphoreSlim _reader = new(1);
    private readonly Dictionary<string, (DateTime Modified, long Length, HistoryProgramInfo Info)> _cache = new(StringComparer.OrdinalIgnoreCase);

    public async Task<HistoryProgramInfo> ReadAsync(string path, CancellationToken cancellationToken)
    {
        await _reader.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => ReadLocal(path), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _reader.Release();
        }
    }

    private HistoryProgramInfo ReadLocal(string path)
    {
        try
        {
            // Never pass a network path, mapped drive, cloud placeholder or unverified link to
            // the version, icon or signature readers. Access denied is not evidence of deletion.
            if (!LocalDrivePathValidator.HasLocalDrivePrefix(path) || new DriveInfo(path[..3]).DriveType != DriveType.Fixed)
                return new(HistoryFileState.Unavailable);
            if (!LocalDrivePathValidator.TryResolveLocalFile(path, out var local, out var status, out _))
                return new(status == LocalPathValidationStatus.NotFound ? HistoryFileState.Missing : HistoryFileState.Unavailable);
            var file = new FileInfo(local);
            if ((file.Attributes & (FileAttributes.Offline | FileAttributes.ReparsePoint)) != 0)
                return new(HistoryFileState.Unavailable);
            var modified = file.LastWriteTimeUtc;
            var length = file.Length;
            if (_cache.TryGetValue(local, out var cached) && cached.Modified == modified && cached.Length == length)
                return cached.Info;

            var version = FileVersionInfo.GetVersionInfo(local);
            var signature = Authenticode.VerifyEmbedded(local);
            var icon = AppIcons.Read(local);
            var info = new HistoryProgramInfo(HistoryFileState.Present, Label(version.FileDescription), Label(version.CompanyName), signature, icon);
            if (_cache.Count == Capacity && !_cache.ContainsKey(local))
                _cache.Remove(_cache.Keys.First());
            _cache[local] = (modified, length, info);
            return info;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
            or System.Security.SecurityException or System.ComponentModel.Win32Exception)
        {
            return new(HistoryFileState.Unavailable);
        }
    }

    private static string? Label(string? value) => string.IsNullOrWhiteSpace(value) ? null
        : value.Trim().Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
}
