using Avalonia.Controls;
using Octopus.Mobile.Diagnostics;
using Octopus.Mobile.Files;

namespace Octopus.Mobile.iOS;

/// <summary>
/// Saves or shares downloaded remote files on iOS by staging them under <c>Caches/downloads/</c> with their original
/// file name and presenting <see cref="UIActivityViewController"/> ("Save to Files", "Save Image", AirDrop, etc.).
/// </summary>
internal static class IosFileDownload
{
    public static async Task<SavedFileResult> SaveAsync(
        TopLevel? topLevel,
        string sourceFilePath,
        string fileName,
        string mimeType,
        CancellationToken cancellationToken)
    {
        var cacheRoot = NSFileManager.DefaultManager.GetUrls(NSSearchPathDirectory.CachesDirectory, NSSearchPathDomain.User).FirstOrDefault()?.Path
            ?? Path.GetTempPath();
        var downloadsRoot = Path.Combine(cacheRoot, "downloads");
        PruneStaleDownloads(downloadsRoot);

        var targetDir = Path.Combine(downloadsRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(targetDir);
        var stagedPath = Path.Combine(targetDir, fileName);

        await using (var source = new FileStream(sourceFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true))
        await using (var dest = new FileStream(stagedPath, FileMode.Create, FileAccess.Write, FileShare.Read, 65536, useAsync: true))
        {
            await source.CopyToAsync(dest, cancellationToken).ConfigureAwait(false);
        }

        var tcs = new TaskCompletionSource<SavedFileResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        UIApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            try
            {
                var presenter = FindTopViewController();
                if (presenter is null)
                {
                    tcs.TrySetException(new IOException("No active view controller to present the share sheet."));
                    return;
                }

                var fileUrl = NSUrl.FromFilename(stagedPath);
                var controller = new UIActivityViewController([fileUrl], null);
                if (controller.PopoverPresentationController is { } popover && presenter.View is { } view)
                {
                    popover.SourceView = view;
                    popover.SourceRect = new CGRect(view.Bounds.GetMidX(), view.Bounds.GetMidY(), 1, 1);
                    popover.PermittedArrowDirections = 0;
                }

                presenter.PresentViewController(controller, animated: true, () =>
                    tcs.TrySetResult(new SavedFileResult(SavedFileOutcome.Shared, fileName)));
            }
            catch (Exception ex)
            {
                MobileDiagnostics.Error("FILES", "iOS file download share sheet failed", ex);
                tcs.TrySetException(new IOException(ex.Message, ex));
            }
        });

        return await tcs.Task.ConfigureAwait(false);
    }

    private static UIViewController? FindTopViewController()
    {
        UIWindow? window = null;
        foreach (var scene in UIApplication.SharedApplication.ConnectedScenes)
        {
            if (scene is UIWindowScene windowScene && windowScene.ActivationState == UISceneActivationState.ForegroundActive)
            {
                window = windowScene.Windows.FirstOrDefault(w => w.IsKeyWindow) ?? windowScene.Windows.FirstOrDefault();
                if (window is not null) break;
            }
        }
        var current = window?.RootViewController;
        while (current?.PresentedViewController is { } presented)
        {
            current = presented;
        }
        return current;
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
