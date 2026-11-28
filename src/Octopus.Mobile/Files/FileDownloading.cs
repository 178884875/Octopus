using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Octopus.Mobile.Diagnostics;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Workspace;

namespace Octopus.Mobile.Files;

/// <summary>What happened when the platform saved or exported a downloaded remote file.</summary>
public enum SavedFileOutcome
{
    /// <summary>Saved directly to a user-visible location (e.g. Android Downloads or Desktop Save picker).</summary>
    Saved,
    /// <summary>Handed to the OS share/export sheet (e.g. iOS Share Sheet / Android legacy chooser).</summary>
    Shared,
    /// <summary>The user dismissed the save picker without saving.</summary>
    Cancelled,
}

/// <summary>Result returned by <see cref="MobileHost.SaveDownloadedFile"/>.</summary>
public sealed record SavedFileResult(SavedFileOutcome Outcome, string? Location = null);

/// <summary>
/// Streams a remote host file to a temporary file on disk and hands it to the platform's save/share handler
/// (<see cref="MobileHost.SaveDownloadedFile"/>). Keeps memory flat even for multi-megabyte downloads.
/// </summary>
public static class FileDownloading
{
    /// <summary>Upper bound for a single mobile file download (100 MB).</summary>
    public const long MaxDownloadBytes = 100L * 1024 * 1024;

    /// <summary>
    /// Downloads <paramref name="remotePath"/> from <paramref name="project"/> and asks the platform to save or share it.
    /// Returns a localized user-facing toast message, or null when the user cancelled the save picker.
    /// </summary>
    public static async Task<string?> DownloadAndSaveAsync(
        IRemoteWorkspace workspace,
        RemoteProject project,
        string remotePath,
        TopLevel? topLevel,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var rawName = FilesViewModel.NameOf(remotePath);
        var fileName = SanitizeFileName(rawName);
        var mimeType = GuessMimeType(fileName);

        var tempDir = Path.Combine(Path.GetTempPath(), "octopus-mobile-downloads", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var tempFile = Path.Combine(tempDir, fileName);

        try
        {
            RemoteFileDownloadResult download;
            await using (var stream = new FileStream(tempFile, FileMode.Create, FileAccess.Write, FileShare.Read, 65536, useAsync: true))
            {
                download = await workspace.DownloadFileAsync(project, remotePath, stream, MaxDownloadBytes, progress, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }

            if (download.Kind == RemoteFileBytesKind.TooLarge)
            {
                return string.Format(
                    MobileLangResources.Get(MobileLangResourceKind.FileDownloadTooLarge),
                    CodeLines.Size(download.Size),
                    CodeLines.Size(MaxDownloadBytes));
            }

            var saved = await MobileHost.SaveDownloadedFile(topLevel, tempFile, fileName, mimeType, cancellationToken);
            return saved.Outcome switch
            {
                SavedFileOutcome.Saved => string.Format(
                    MobileLangResources.Get(MobileLangResourceKind.FileDownloadSaved),
                    string.IsNullOrWhiteSpace(saved.Location) ? fileName : saved.Location),
                SavedFileOutcome.Shared => string.Format(
                    MobileLangResources.Get(MobileLangResourceKind.FileDownloadShared),
                    fileName),
                SavedFileOutcome.Cancelled => null,
                _ => null,
            };
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (IOException e)
        {
            return string.Format(MobileLangResources.Get(MobileLangResourceKind.FileDownloadFailed), e.Message);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    /// <summary>
    /// Default cross-platform saver: uses Avalonia's <see cref="IStorageProvider.SaveFilePickerAsync"/> (Desktop preview)
    /// when available, otherwise falls back to <see cref="IMobileDiagnosticsPlatform.ShareFileAsync"/>.
    /// </summary>
    public static async Task<SavedFileResult> SaveWithStorageAsync(
        TopLevel? topLevel,
        string sourceFilePath,
        string fileName,
        string mimeType,
        CancellationToken cancellationToken)
    {
        if (topLevel?.StorageProvider is { CanSave: true } storage)
        {
            IStorageFolder? downloads = null;
            try { downloads = await storage.TryGetWellKnownFolderAsync(WellKnownFolder.Downloads); }
            catch (Exception e) when (e is NotSupportedException or UnauthorizedAccessException or IOException) { }

            var ext = Path.GetExtension(fileName);
            var options = new FilePickerSaveOptions
            {
                SuggestedFileName = fileName,
                SuggestedStartLocation = downloads,
                DefaultExtension = string.IsNullOrWhiteSpace(ext) ? null : ext.TrimStart('.'),
                ShowOverwritePrompt = true,
            };
            using var picked = await storage.SaveFilePickerAsync(options);
            if (picked is null) return new SavedFileResult(SavedFileOutcome.Cancelled);

            await using var source = new FileStream(sourceFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
            await using var destination = await picked.OpenWriteAsync();
            if (destination.CanSeek) destination.SetLength(0);
            await source.CopyToAsync(destination, cancellationToken);
            await destination.FlushAsync(cancellationToken);
            return new SavedFileResult(SavedFileOutcome.Saved, picked.Name);
        }

        var platform = MobileDiagnostics.Platform;
        if (platform.CanShareFiles)
        {
            Directory.CreateDirectory(platform.ExportDirectory);
            var exportPath = Path.Combine(platform.ExportDirectory, fileName);
            File.Copy(sourceFilePath, exportPath, overwrite: true);
            var shared = await platform.ShareFileAsync(exportPath, fileName, mimeType);
            if (shared) return new SavedFileResult(SavedFileOutcome.Shared, fileName);
        }

        throw new IOException(MobileLangResources.Get(MobileLangResourceKind.FileDownloadUnavailable));
    }

    /// <summary>Removes path separators and invalid file name characters while preserving extension.</summary>
    public static string SanitizeFileName(string? name)
    {
        var raw = string.IsNullOrWhiteSpace(name) ? "download" : name.Trim();
        var invalid = Path.GetInvalidFileNameChars();
        var chars = raw.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (chars[i] is '/' or '\\' or '\0' || Array.IndexOf(invalid, chars[i]) >= 0)
            {
                chars[i] = '_';
            }
        }
        var cleaned = new string(chars).Trim();
        return cleaned.Length == 0 || cleaned is "." or ".." ? "download" : cleaned;
    }

    /// <summary>Best-effort MIME type from file extension (NativeAOT-safe, no reflection).</summary>
    public static string GuessMimeType(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".png" or ".apng" => "image/png",
        ".jpg" or ".jpeg" or ".jpe" or ".jfif" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".bmp" => "image/bmp",
        ".ico" => "image/x-icon",
        ".svg" => "image/svg+xml",
        ".heic" or ".heif" => "image/heic",
        ".pdf" => "application/pdf",
        ".zip" => "application/zip",
        ".gz" or ".tgz" => "application/gzip",
        ".tar" => "application/x-tar",
        ".7z" => "application/x-7z-compressed",
        ".rar" => "application/vnd.rar",
        ".apk" => "application/vnd.android.package-archive",
        ".json" => "application/json",
        ".xml" => "application/xml",
        ".html" or ".htm" => "text/html",
        ".css" => "text/css",
        ".js" or ".mjs" or ".cjs" => "text/javascript",
        ".ts" or ".tsx" or ".jsx" or ".cs" or ".py" or ".go" or ".rs" or ".java" or ".kt" or ".swift"
            or ".c" or ".h" or ".cpp" or ".hpp" or ".sh" or ".yaml" or ".yml" or ".toml" or ".ini"
            or ".txt" or ".log" => "text/plain",
        ".md" or ".markdown" or ".mdx" => "text/markdown",
        ".csv" => "text/csv",
        ".mp4" => "video/mp4",
        ".mov" => "video/quicktime",
        ".webm" => "video/webm",
        ".mp3" => "audio/mpeg",
        ".wav" => "audio/wav",
        ".m4a" => "audio/mp4",
        _ => "application/octet-stream",
    };

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch
        {
        }
    }
}
