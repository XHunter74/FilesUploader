using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using xhunter74.FilesDownloader.Settings;
using xhunter74.FilesSync.Common.Models;
using xhunter74.FilesSync.Common.Services;

namespace xhunter74.FilesDownloader.Services;

/// <summary>
/// Mirrors the content of an Azure Blob Storage container (optionally limited by a prefix) into a local folder.
/// </summary>
public class SyncService
{
    private const string TempFileSuffix = ".fsync-tmp";
    private const string TrashRunFolderFormat = "yyyy-MM-dd_HH-mm-ss";

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly ILogger<SyncService> _logger;
    private readonly AppSettings _appSettings;
    private readonly AzureStorageService _azureStorageService;

    /// <summary>
    /// Initializes a new instance of the <see cref="SyncService"/> class.
    /// </summary>
    public SyncService(
        ILogger<SyncService> logger,
        AzureStorageService azureStorageService,
        IOptions<AppSettings> options)
    {
        _logger = logger;
        _appSettings = options.Value;
        _azureStorageService = azureStorageService;
    }

    /// <summary>
    /// Downloads new or changed blobs into the target folder and deletes local files that no longer exist in the container.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token.</param>
    public async Task SyncAsync(CancellationToken cancellationToken)
    {
        var root = Path.GetFullPath(_appSettings.TargetFolder);
        var prefix = string.IsNullOrEmpty(_appSettings.BlobPrefix) ? null : _appSettings.BlobPrefix;

        _logger.LogInformation("Starting sync of container '{Container}' (prefix '{Prefix}') to '{TargetFolder}'",
            _appSettings.Container, prefix, root);

        if (!Directory.Exists(root))
        {
            Directory.CreateDirectory(root);
            _logger.LogWarning("Target folder did not exist. Created: '{TargetFolder}'", root);
        }

        // If listing fails, the exception propagates and nothing is deleted locally.
        var blobs = await _azureStorageService.GetFilesInContainerAsync(_appSettings.Container, cancellationToken, prefix);

        var expectedFiles = new HashSet<string>(PathComparer);
        int downloaded = 0, upToDate = 0, failed = 0;

        foreach (var blob in blobs)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (blob.FullName.EndsWith('/'))
                continue; // Directory marker blob.

            string? localPath;
            try
            {
                localPath = ResolveLocalPath(root, blob.FullName);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Cannot map blob '{BlobName}' to a local path. Skipped.", blob.FullName);
                failed++;
                continue;
            }

            if (localPath == null)
            {
                _logger.LogWarning("Blob '{BlobName}' resolves outside the target folder. Skipped.", blob.FullName);
                failed++;
                continue;
            }

            expectedFiles.Add(localPath);

            if (IsUpToDate(localPath, blob))
            {
                upToDate++;
                continue;
            }

            if (await DownloadAsync(blob, localPath, cancellationToken))
                downloaded++;
            else
                failed++;
        }

        var removed = RemoveMissingFiles(root, prefix, expectedFiles);
        DeleteEmptyDirectories(root);
        CleanupTrash();

        _logger.LogInformation(
            "Sync completed. Blobs: {Total}, downloaded: {Downloaded}, up to date: {UpToDate}, failed: {Failed}, removed locally: {Removed}",
            blobs.Count(), downloaded, upToDate, failed, removed);
    }

    private async Task<bool> DownloadAsync(AppFileInfo blob, string localPath, CancellationToken cancellationToken)
    {
        var tempPath = localPath + TempFileSuffix;
        try
        {
            _logger.LogInformation("Downloading '{BlobName}' ({Size} bytes)", blob.FullName, blob.Size);

            Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);
            await _azureStorageService.DownloadFileAsync(_appSettings.Container, blob.FullName, tempPath, cancellationToken);
            File.Move(tempPath, localPath, overwrite: true);
            File.SetLastWriteTimeUtc(localPath, blob.LastModified.UtcDateTime);

            _logger.LogInformation("Downloaded '{BlobName}' to '{LocalPath}'", blob.FullName, localPath);
            return true;
        }
        catch (OperationCanceledException)
        {
            TryDelete(tempPath);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to download '{BlobName}' to '{LocalPath}'", blob.FullName, localPath);
            TryDelete(tempPath);
            return false;
        }
    }

    /// <summary>
    /// A local file is considered up to date when its size and last write time match the blob.
    /// </summary>
    private static bool IsUpToDate(string localPath, AppFileInfo blob)
    {
        var info = new FileInfo(localPath);
        if (!info.Exists || info.Length != blob.Size)
            return false;

        var diff = info.LastWriteTimeUtc - blob.LastModified.UtcDateTime;
        return Math.Abs(diff.TotalSeconds) < 1;
    }

    /// <summary>
    /// Maps a blob name ("a/b/c.txt") to a local path under <paramref name="root"/>.
    /// Returns null when the result would escape the root folder.
    /// </summary>
    private static string? ResolveLocalPath(string root, string blobName)
    {
        var parts = blobName.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var fullPath = Path.GetFullPath(Path.Combine([root, .. parts]));
        var rootWithSeparator = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;

        return fullPath.StartsWith(rootWithSeparator, OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal)
            ? fullPath
            : null;
    }

    /// <summary>
    /// Removes local files (within the prefix scope) that are not present in the container:
    /// moves them to the trash folder (or deletes them when no trash folder is configured).
    /// Nothing is removed when the mass-deletion protection is triggered.
    /// </summary>
    private int RemoveMissingFiles(string root, string? prefix, HashSet<string> expectedFiles)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        var localFiles = new List<string>();
        var staleFiles = new List<string>();

        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            // Leftovers of interrupted downloads are always deleted and don't count for the protection.
            if (file.EndsWith(TempFileSuffix, comparison))
            {
                TryDelete(file);
                continue;
            }

            var relative = Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/');
            if (prefix != null && !relative.StartsWith(prefix, comparison))
                continue;

            localFiles.Add(file);
            if (!expectedFiles.Contains(file))
                staleFiles.Add(file);
        }

        if (staleFiles.Count == 0)
            return 0;

        if (expectedFiles.Count == 0)
        {
            _logger.LogError(
                "Container '{Container}' (prefix '{Prefix}') is empty, but {LocalCount} local files exist. " +
                "Local files are NOT removed. Check the container; clean the target folder manually if this is intended.",
                _appSettings.Container, prefix, localFiles.Count);
            return 0;
        }

        if (_appSettings.MaxDeletePercent.HasValue)
        {
            var percent = staleFiles.Count * 100.0 / localFiles.Count;
            if (percent > _appSettings.MaxDeletePercent.Value)
            {
                _logger.LogError(
                    "{StaleCount} of {LocalCount} local files ({Percent:F1}%) are missing in container '{Container}', " +
                    "which exceeds MaxDeletePercent ({MaxDeletePercent}%). Local files are NOT removed. " +
                    "Check the container; raise MaxDeletePercent temporarily if this is intended.",
                    staleFiles.Count, localFiles.Count, percent, _appSettings.Container, _appSettings.MaxDeletePercent.Value);
                return 0;
            }
        }

        var trashRunFolder = string.IsNullOrWhiteSpace(_appSettings.TrashFolder)
            ? null
            : Path.Combine(Path.GetFullPath(_appSettings.TrashFolder), DateTime.UtcNow.ToString(TrashRunFolderFormat));

        var removed = 0;
        foreach (var file in staleFiles)
        {
            try
            {
                if (trashRunFolder == null)
                {
                    File.Delete(file);
                    _logger.LogInformation("Deleted local file not present in container: '{LocalPath}'", file);
                }
                else
                {
                    var trashPath = Path.Combine(trashRunFolder, Path.GetRelativePath(root, file));
                    Directory.CreateDirectory(Path.GetDirectoryName(trashPath)!);
                    File.Move(file, trashPath, overwrite: true);
                    _logger.LogInformation("Moved local file not present in container to trash: '{LocalPath}' -> '{TrashPath}'", file, trashPath);
                }
                removed++;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to remove local file: '{LocalPath}'", file);
            }
        }

        return removed;
    }

    /// <summary>
    /// Permanently deletes trash run folders older than <see cref="AppSettings.TrashRetentionDays"/>.
    /// Only folders whose names match the run folder format are touched.
    /// </summary>
    private void CleanupTrash()
    {
        if (string.IsNullOrWhiteSpace(_appSettings.TrashFolder))
            return;

        var trashRoot = Path.GetFullPath(_appSettings.TrashFolder);
        if (!Directory.Exists(trashRoot))
            return;

        var threshold = DateTime.UtcNow.AddDays(-_appSettings.TrashRetentionDays);

        foreach (var directory in Directory.EnumerateDirectories(trashRoot))
        {
            if (!DateTime.TryParseExact(Path.GetFileName(directory), TrashRunFolderFormat,
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var created))
                continue;

            if (created >= threshold)
                continue;

            try
            {
                Directory.Delete(directory, recursive: true);
                _logger.LogInformation("Deleted outdated trash folder: '{Directory}'", directory);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to delete outdated trash folder: '{Directory}'", directory);
            }
        }
    }

    private void DeleteEmptyDirectories(string root)
    {
        var directories = Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories)
            .OrderByDescending(d => d.Length);

        foreach (var directory in directories)
        {
            try
            {
                if (!Directory.EnumerateFileSystemEntries(directory).Any())
                {
                    Directory.Delete(directory);
                    _logger.LogDebug("Deleted empty directory: '{Directory}'", directory);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to delete empty directory: '{Directory}'", directory);
            }
        }
    }

    private void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to delete temporary file: '{Path}'", path);
        }
    }
}
