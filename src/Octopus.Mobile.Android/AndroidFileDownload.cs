using System.Runtime.Versioning;
using Android.Content;
using Android.Provider;
using AndroidX.Core.Content;
using Avalonia.Controls;
using Octopus.Mobile.Diagnostics;
using Octopus.Mobile.Files;

namespace Octopus.Mobile.Android;

/// <summary>
/// Saves downloaded remote files on Android:
/// - Android 10+ (API 29+): writes directly into public <c>Download/Octopus/</c> via <see cref="MediaStore.Downloads"/>
///   (zero storage permission prompt required).
/// - Older Android (API 24–28) or fallback: stages the file under <c>CacheDir/downloads/</c> and opens the system share
///   sheet via the app's <see cref="FileProvider"/>.
/// </summary>
internal static class AndroidFileDownload
{
    public static async Task<SavedFileResult> SaveAsync(
        Context context,
        TopLevel? topLevel,
        string sourceFilePath,
        string fileName,
        string mimeType,
        CancellationToken cancellationToken)
    {
        var appContext = context.ApplicationContext ?? context;
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            try
            {
                if (await TrySaveToMediaStoreAsync(appContext, sourceFilePath, fileName, mimeType, cancellationToken).ConfigureAwait(false) is { } saved)
                {
                    return saved;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                MobileDiagnostics.Warn("FILES", $"MediaStore download save failed, falling back to share sheet: {ex.Message}");
            }
        }

        return await ShareViaFileProviderAsync(appContext, sourceFilePath, fileName, mimeType, cancellationToken).ConfigureAwait(false);
    }

    [SupportedOSPlatform("android29.0")]
    private static async Task<SavedFileResult?> TrySaveToMediaStoreAsync(
        Context context,
        string sourceFilePath,
        string fileName,
        string mimeType,
        CancellationToken cancellationToken)
    {
        var resolver = context.ContentResolver;
        var collection = MediaStore.Downloads.ExternalContentUri;
        if (resolver is null || collection is null) return null;

        var relativeDir = global::Android.OS.Environment.DirectoryDownloads + "/Octopus";
        using var values = new ContentValues();
        values.Put(MediaStore.IMediaColumns.DisplayName, fileName);
        values.Put(MediaStore.IMediaColumns.MimeType, string.IsNullOrWhiteSpace(mimeType) ? "application/octet-stream" : mimeType);
        values.Put(MediaStore.IMediaColumns.RelativePath, relativeDir);
        values.Put(MediaStore.IMediaColumns.IsPending, 1);

        var itemUri = resolver.Insert(collection, values);
        if (itemUri is null) return null;

        try
        {
            await using (var source = new FileStream(sourceFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true))
            await using (var destination = resolver.OpenOutputStream(itemUri) ?? throw new IOException("Cannot open destination stream."))
            {
                await source.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
                await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            using var finalize = new ContentValues();
            finalize.Put(MediaStore.IMediaColumns.IsPending, 0);
            resolver.Update(itemUri, finalize, null, null);
            return new SavedFileResult(SavedFileOutcome.Saved, $"Download/Octopus/{fileName}");
        }
        catch
        {
            try { resolver.Delete(itemUri, null, null); }
            catch { }
            throw;
        }
    }

    private static async Task<SavedFileResult> ShareViaFileProviderAsync(
        Context context,
        string sourceFilePath,
        string fileName,
        string mimeType,
        CancellationToken cancellationToken)
    {
        var cacheRoot = Path.Combine(context.CacheDir!.AbsolutePath, "downloads");
        PruneStaleDownloads(cacheRoot);
        var targetDir = Path.Combine(cacheRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(targetDir);
        var stagedPath = Path.Combine(targetDir, fileName);

        await using (var source = new FileStream(sourceFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true))
        await using (var dest = new FileStream(stagedPath, FileMode.Create, FileAccess.Write, FileShare.Read, 65536, useAsync: true))
        {
            await source.CopyToAsync(dest, cancellationToken).ConfigureAwait(false);
        }

        var authority = context.PackageName + ".updates";
        var uri = FileProvider.GetUriForFile(context, authority, new Java.IO.File(stagedPath));
        var send = new Intent(Intent.ActionSend);
        send.SetType(string.IsNullOrWhiteSpace(mimeType) ? "*/*" : mimeType);
        send.PutExtra(Intent.ExtraStream, uri);
        send.PutExtra(Intent.ExtraSubject, fileName);
        send.AddFlags(ActivityFlags.GrantReadUriPermission);

        var chooser = Intent.CreateChooser(send, fileName)
            ?? throw new IOException("No app available to save or share this file.");
        chooser.AddFlags(ActivityFlags.GrantReadUriPermission);

        if (MainActivity.Current is { } weak && weak.TryGetTarget(out var activity) && !activity.IsFinishing && !activity.IsDestroyed)
        {
            activity.StartActivity(chooser);
        }
        else
        {
            chooser.AddFlags(ActivityFlags.NewTask);
            context.StartActivity(chooser);
        }

        return new SavedFileResult(SavedFileOutcome.Shared, fileName);
    }

    private static void PruneStaleDownloads(string root)
    {
        try
        {
            if (!Directory.Exists(root)) return;
            var cutoff = DateTime.UtcNow.AddHours(-1);
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                if (Directory.GetCreationTimeUtc(dir) < cutoff)
                {
                    try { Directory.Delete(dir, recursive: true); }
                    catch { }
                }
            }
        }
        catch
        {
        }
    }
}
