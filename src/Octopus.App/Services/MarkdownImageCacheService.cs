using System.Collections.Concurrent;
using System.Security.Cryptography;
using Octopus.App.AgentGui;
using Octopus.App.Composition;
using Octopus.App.Files.Documents;
using Octopus.App.Remote;
using Octopus.Core.Common;
using Octopus.Core.Settings;
using Octopus.FileSystem;
using Octopus.Platform;
using Octopus.Storage;
using StreamMark.Avalonia.Extensions;
using StreamMark.Avalonia.Images;

namespace Octopus.App.Services;

/// <summary>Snapshot of Desktop disk and memory cache usage displayed in Settings.</summary>
public sealed record DesktopCacheUsage(
    long MarkdownImageDiskBytes,
    long RemoteFileDiskBytes,
    long MemoryBytes,
    long MaxDiskBytes)
{
    public long TotalDiskBytes => MarkdownImageDiskBytes + RemoteFileDiskBytes;
}

/// <summary>
/// Desktop-wide Markdown &amp; cross-machine image cache built on StreamMark's two-tier <see cref="ImagePipeline"/>:
/// 96 MB L1 decoded bitmap memory cache + persistent L2 disk cache (with disk thumbnails) under
/// <c>{CacheDirectory}/markdown-images</c>, shared across local &amp; remote Agent GUI timelines, Plan previews,
/// and local &amp; remote (paired host / SSH) Markdown document viewers.
/// </summary>
public sealed class MarkdownImageCacheService : IDisposable
{
    /// <summary>Default freshness for remote-host images before re-fetching.</summary>
    private static readonly TimeSpan RemoteImageFreshness = TimeSpan.FromDays(7);

    /// <summary>Desktop decoded bitmap RAM budget (96 MB).</summary>
    public const long DesktopMemoryBudgetBytes = 96L * 1024 * 1024;

    private readonly IAppPaths _paths;
    private readonly ISettingsStore _settings;
    private readonly RemoteProjectAccess? _remoteAccess;
    private readonly DesktopRemoteImageFetcher _remoteFetcher;
    private readonly HashSet<string> _allowedLocalRoots = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly object _rootsGate = new();
    private long _maxDiskBytes;

    public MarkdownImageCacheService(
        IAppPaths paths,
        ISettingsStore settings,
        RemoteProjectAccess? remoteAccess = null,
        HttpMessageHandler? httpHandler = null)
    {
        _paths = paths;
        _settings = settings;
        _remoteAccess = remoteAccess;

        var initialMaxMb = ClampMaxMb(settings.Current.Cache.ImageCacheMaxMb);
        _maxDiskBytes = initialMaxMb * 1024L * 1024;
        DiskCacheDirectory = string.IsNullOrWhiteSpace(paths.CacheDirectory)
            ? null
            : Path.Combine(paths.CacheDirectory, "markdown-images");
        RemoteFilesCacheDirectory = string.IsNullOrWhiteSpace(paths.CacheDirectory)
            ? null
            : Path.Combine(paths.CacheDirectory, "remote");

        _remoteFetcher = new DesktopRemoteImageFetcher(remoteAccess, () => EnforceDiskLimitIfNeededAsync());
        var policy = ImagePolicy.Default with
        {
            AutoLoad = true,
            AutoLoadHttps = true,
            AllowHttp = true,
            MaxBytes = MarkdownImagePath.MaxBytes,
            Timeout = TimeSpan.FromSeconds(20),
        };
        Images = new ImagePipeline(new ImagePipelineOptions
        {
            Policy = policy,
            MemoryBudgetBytes = DesktopMemoryBudgetBytes,
            NegativeCacheDuration = TimeSpan.FromMinutes(2),
            DiskCacheDirectory = DiskCacheDirectory,
            DiskCacheMaxBytes = _maxDiskBytes,
            DiskThumbnails = true,
            Fetchers = [_remoteFetcher],
            HttpHandler = httpHandler,
        });

        DefaultServices = new MarkdownServices
        {
            Plugins = AgentMarkdownLinks.DefaultPlugins,
            CodeBlocks = TKCode.Arc.Markdown.DefaultServices.CodeBlocks,
            Images = Images,
        };

        AgentServices = new MarkdownServices
        {
            Plugins = AgentMarkdownLinks.DefaultPlugins,
            CodeBlocks = TKCode.Arc.Markdown.DefaultServices.CodeBlocks,
            Images = Images,
            Links = AgentMarkdownLinks.Services.Links,
        };

        PreviewServices = new MarkdownServices
        {
            Plugins = AgentMarkdownLinks.DefaultPlugins,
            CodeBlocks = TKCode.Arc.Markdown.DefaultServices.CodeBlocks,
            Images = Images,
            Links = AgentMarkdownLinks.Services.Links,
        };
    }

    public string? DiskCacheDirectory { get; }

    public string? RemoteFilesCacheDirectory { get; }

    public ImagePipeline Images { get; }

    /// <summary>Markdown services with Mermaid diagrams and cached images, keeping Arc's safe default link policy.</summary>
    public MarkdownServices DefaultServices { get; }

    public MarkdownServices AgentServices { get; }

    public MarkdownServices PreviewServices { get; }

    public long MaxDiskBytes => Volatile.Read(ref _maxDiskBytes);

    public int MaxDiskMb => (int)Math.Clamp(MaxDiskBytes / (1024L * 1024), CacheSettings.MinImageCacheMaxMb, CacheSettings.MaxImageCacheMaxMb);

    /// <summary>Returns the DI-registered singleton when available (null in isolated unit tests without <see cref="AppHost"/>).</summary>
    public static MarkdownImageCacheService? TryCurrent =>
        AppHost.Services.GetService(typeof(MarkdownImageCacheService)) as MarkdownImageCacheService;

    /// <summary>Associates a paired host ID or SSH alias with its <see cref="IRemoteFileTree"/> for <c>octopus-file://</c> fetches.</summary>
    public void RegisterRemoteTree(string machineId, IRemoteFileTree tree)
    {
        if (string.IsNullOrWhiteSpace(machineId)) return;
        _remoteFetcher.Register(machineId, tree);
    }

    /// <summary>Ensures a paired host ID's <see cref="HostFileTree"/> is registered using <see cref="RemoteProjectAccess"/>.</summary>
    public void RegisterRemoteHost(string? hostId)
    {
        if (string.IsNullOrWhiteSpace(hostId) || _remoteAccess is null) return;
        _remoteFetcher.Register(hostId, _remoteAccess.TreeOfHost(hostId));
    }

    /// <summary>Allows StreamMark's built-in <c>FileFetcher</c> to read local images under <paramref name="directory"/>.</summary>
    public void AllowLocalRoot(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return;
        string full;
        try { full = Path.GetFullPath(directory); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return; }

        lock (_rootsGate)
        {
            if (!_allowedLocalRoots.Add(full)) return;
            Images.Policy = Images.Policy with
            {
                AllowedFileRoots = [.. _allowedLocalRoots],
            };
        }
    }

    /// <summary>
    /// Loads a remote host image as a <see cref="Stream"/> through the shared L2 disk cache (used by
    /// <c>RichTextEditor.ImageLoading</c> when editing a remote SSH/paired-host Markdown document).
    /// </summary>
    public async Task<Stream?> TryOpenRemoteImageStreamAsync(
        string machineId,
        IRemoteFileTree tree,
        string remotePath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(machineId) || string.IsNullOrWhiteSpace(remotePath)) return null;
        RegisterRemoteTree(machineId, tree);
        var uriStr = RemoteMarkdownImageUri.BuildHostUri(machineId, remotePath);
        if (uriStr is null || !Uri.TryCreate(uriStr, UriKind.Absolute, out var uri)) return null;
        var normalized = ImagePipeline.NormalizeUrl(uriStr);
        if (normalized is null) return null;

        // 1. Check L2 disk cache first so RichTextEditor never re-fetches already cached remote images.
        if (Images.Disk is { } disk)
        {
            var hit = await disk.TryReadAsync(normalized, cancellationToken).ConfigureAwait(false);
            if (hit is not null && disk.IsFresh(hit.Entry))
            {
                return new MemoryStream(hit.Data, writable: false);
            }
        }

        // 2. Populate through ImagePipeline (deduplicates concurrent requests, decodes dimensions, writes L1 + L2 cache).
        using (var loaded = await Images.LoadAsync(normalized, decodeWidth: 0, cancellationToken).ConfigureAwait(false))
        {
            if (loaded.Status == ImageLoadStatus.Loaded && Images.Disk is { } populatedDisk)
            {
                var hit = await populatedDisk.TryReadAsync(normalized, cancellationToken).ConfigureAwait(false);
                if (hit is not null && hit.Data.Length > 0)
                {
                    return new MemoryStream(hit.Data, writable: false);
                }
            }
        }

        // 3. Fallback when disk cache is disabled: fetch raw bytes directly.
        var fetch = await _remoteFetcher.FetchAsync(new ImageFetchRequest
        {
            Url = normalized,
            Uri = uri,
            Policy = Images.Policy,
        }, cancellationToken).ConfigureAwait(false);

        return fetch.Status == ImageFetchStatus.Ok && fetch.Data is { Length: > 0 } data
            ? new MemoryStream(data, writable: false)
            : null;
    }

    /// <summary>Measures current Markdown image disk cache, remote file copy cache, and decoded memory cache usage.</summary>
    public async Task<DesktopCacheUsage> GetUsageAsync(CancellationToken cancellationToken = default)
    {
        var imageDiskBytes = Images.Disk is { } disk
            ? await disk.GetSizeAsync().ConfigureAwait(false)
            : 0L;
        var remoteCopyBytes = await Task.Run(() => MeasureDirectoryBytes(RemoteFilesCacheDirectory), cancellationToken).ConfigureAwait(false);
        return new DesktopCacheUsage(imageDiskBytes, remoteCopyBytes, Images.Memory.CurrentBytes, MaxDiskBytes);
    }

    /// <summary>Updates the persisted disk cache cap and trims excess cached files on disk immediately.</summary>
    public async Task SetMaxDiskCacheMbAsync(int maxMb, CancellationToken cancellationToken = default)
    {
        var clamped = ClampMaxMb(maxMb);
        var nextBytes = clamped * 1024L * 1024;
        Volatile.Write(ref _maxDiskBytes, nextBytes);
        _settings.Update(s => s.Cache.ImageCacheMaxMb = clamped);
        await TrimDiskToLimitAsync(nextBytes, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Clears L1 decoded memory cache, L2 Markdown image disk cache, and cached cross-machine file copies.</summary>
    public async Task ClearCacheAsync(CancellationToken cancellationToken = default)
    {
        Images.Memory.Clear();
        if (Images.Disk is { } disk)
        {
            await disk.ClearAsync().ConfigureAwait(false);
        }
        await Task.Run(() => ClearDirectorySafe(RemoteFilesCacheDirectory), cancellationToken).ConfigureAwait(false);
    }

    public void Dispose() => Images.Dispose();

    private Task EnforceDiskLimitIfNeededAsync()
    {
        if (DiskCacheDirectory is null || Images.Disk is null) return Task.CompletedTask;
        var limit = MaxDiskBytes;
        return limit < Images.Disk.MaxBytes
            ? TrimDiskToLimitAsync(limit, CancellationToken.None)
            : Task.CompletedTask;
    }

    private async Task TrimDiskToLimitAsync(long limitBytes, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(DiskCacheDirectory) || !Directory.Exists(DiskCacheDirectory)) return;
        cancellationToken.ThrowIfCancellationRequested();
        var trimmer = new ImageDiskCache(DiskCacheDirectory, limitBytes);
        await trimmer.TrimAsync().ConfigureAwait(false);
    }

    private static int ClampMaxMb(int mb) =>
        Math.Clamp(mb <= 0 ? CacheSettings.DefaultImageCacheMaxMb : mb, CacheSettings.MinImageCacheMaxMb, CacheSettings.MaxImageCacheMaxMb);

    private static long MeasureDirectoryBytes(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return 0;
        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(file).Length; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return total;
    }

    private static void ClearDirectorySafe(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return;
        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                try
                {
                    if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true);
                    else File.Delete(entry);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private sealed class DesktopRemoteImageFetcher(
        RemoteProjectAccess? remoteAccess,
        Func<Task> onRemoteWrite) : IImageFetcher
    {
        private readonly ConcurrentDictionary<string, IRemoteFileTree> _treesByHostKey = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, string> _machineIdsByHostKey = new(StringComparer.Ordinal);

        public bool IsRemote => true;

        public bool CanFetch(string scheme) =>
            string.Equals(scheme, RemoteMarkdownImageUri.Scheme, StringComparison.OrdinalIgnoreCase);

        public void Register(string machineId, IRemoteFileTree tree)
        {
            var key = RemoteMarkdownImageUri.StableHostKey(machineId);
            _treesByHostKey[key] = tree;
            _machineIdsByHostKey[key] = machineId;
        }

        public async Task<ImageFetchResult> FetchAsync(ImageFetchRequest request, CancellationToken cancellationToken)
        {
            if (request.Uri is not { } uri || !RemoteMarkdownImageUri.TryParseHostPath(uri, out var hostKey, out var hostPath))
            {
                return ImageFetchResult.Failed("invalid remote image uri");
            }

            if (!TryResolveTree(hostKey, out var tree))
            {
                return ImageFetchResult.Failed("remote host unavailable");
            }

            try
            {
                var maxBytes = Math.Min(request.Policy.MaxBytes, MarkdownImagePath.MaxBytes);
                var data = await tree.ReadAsync(hostPath, maxBytes, cancellationToken).ConfigureAwait(false);
                if (data.Length == 0)
                {
                    return ImageFetchResult.Failed("empty image");
                }

                var contentType = RemoteMarkdownImageUri.GuessContentType(data, hostPath);
                var etag = $"\"{Convert.ToHexStringLower(SHA256.HashData(data).AsSpan(0, 16))}\"";
                var headers = new ImageCacheHeaders
                {
                    MaxAge = RemoteImageFreshness,
                    ETag = etag,
                    MustRevalidate = false,
                };
                _ = onRemoteWrite();
                return ImageFetchResult.Ok(data, contentType, headers);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e) when (e is IOException or RemoteFileTooLargeException or Octopus.Ssh.SshCommandException or Octopus.Ssh.SshFileTooLargeException)
            {
                return ImageFetchResult.Failed(e.Message);
            }
        }

        private bool TryResolveTree(string hostKey, out IRemoteFileTree tree)
        {
            if (_treesByHostKey.TryGetValue(hostKey, out tree!))
            {
                return true;
            }
            if (remoteAccess is not null && _machineIdsByHostKey.TryGetValue(hostKey, out var machineId))
            {
                tree = remoteAccess.TreeOfHost(machineId);
                _treesByHostKey[hostKey] = tree;
                return true;
            }
            tree = null!;
            return false;
        }
    }
}
