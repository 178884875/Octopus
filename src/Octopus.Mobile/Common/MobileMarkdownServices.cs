using System.Collections.Concurrent;
using System.Security.Cryptography;
using Octopus.Core.Common;
using Octopus.Mobile.Files;
using Octopus.Mobile.Workspace;
using StreamMark.Avalonia.Extensions;
using StreamMark.Avalonia.Images;
using StreamMark.Mermaid;

namespace Octopus.Mobile.Common;

/// <summary>
/// Context that lets <see cref="MobileMarkdownView"/> resolve and cache remote host images referenced from Markdown
/// (relative project/document paths, <c>file://</c> URLs, POSIX/Windows absolute paths, and <c>~/</c> paths).
/// </summary>
public sealed record MobileMarkdownImageContext(
    IRemoteWorkspace Workspace,
    RemoteProject Project,
    string? BaseDirectory);

/// <summary>Snapshot of mobile Markdown image cache usage displayed in Settings.</summary>
public sealed record MobileCacheUsage(long DiskBytes, long MemoryBytes, long MaxDiskBytes);

/// <summary>
/// Internal workspace capability providing a workspace-scoped <see cref="MobileMarkdownImagePipeline"/> so real runs
/// persist cached images in <c>{DataDirectory}/markdown-images</c> while isolated tests stay in-memory and parallel-safe.
/// </summary>
internal interface IMobileMarkdownServicesProvider
{
    MobileMarkdownImagePipeline MarkdownImages { get; }
}

/// <summary>Mobile wrapper forwarding to the shared <see cref="RemoteMarkdownImageUri"/> helpers in <c>Octopus.Core</c>.</summary>
public static class MobileMarkdownImageUri
{
    public const string Scheme = RemoteMarkdownImageUri.Scheme;

    public static string StableHostKey(string hostId) => RemoteMarkdownImageUri.StableHostKey(hostId);

    public static string? BuildBaseUri(RemoteProject project, string? baseDirectory) =>
        RemoteMarkdownImageUri.BuildBaseUri(project.Host.Id, string.IsNullOrWhiteSpace(baseDirectory) ? project.Path : baseDirectory);

    public static string? BuildHostUri(string hostId, string hostPath) =>
        RemoteMarkdownImageUri.BuildHostUri(hostId, hostPath);

    public static bool TryParseHostPath(Uri uri, out string hostKey, out string hostPath) =>
        RemoteMarkdownImageUri.TryParseHostPath(uri, out hostKey, out hostPath);

    public static string RewriteHostImageTargets(string markdown, RemoteProject project, string? baseDirectory) =>
        RemoteMarkdownImageUri.RewriteHostImageTargets(markdown, project.Host.Id, string.IsNullOrWhiteSpace(baseDirectory) ? project.Path : baseDirectory);
}

/// <summary>
/// StreamMark <see cref="IImageFetcher"/> that fetches <c>octopus-file://</c> images from a paired desktop host over
/// <see cref="IRemoteWorkspace.ReadFileBytesAsync"/>. Declares <see cref="IsRemote"/> = true so StreamMark's
/// <see cref="ImagePipeline"/> caches every fetched image in both L1 memory and L2 persistent disk (+ disk thumbnails)
/// and falls back to disk when the host is offline.
/// </summary>
internal sealed class RemoteHostImageFetcher : IImageFetcher
{
    private static readonly TimeSpan RemoteImageFreshness = TimeSpan.FromDays(7);

    private readonly IRemoteWorkspace? _workspace;
    private readonly Func<Task>? _onRemoteWrite;
    private readonly ConcurrentDictionary<string, RemoteProject> _projectsByHostKey = new(StringComparer.Ordinal);

    public RemoteHostImageFetcher(IRemoteWorkspace? workspace, Func<Task>? onRemoteWrite = null)
    {
        _workspace = workspace;
        _onRemoteWrite = onRemoteWrite;
    }

    public bool IsRemote => true;

    public bool CanFetch(string scheme) =>
        string.Equals(scheme, MobileMarkdownImageUri.Scheme, StringComparison.OrdinalIgnoreCase);

    public void Register(RemoteProject project)
    {
        _projectsByHostKey[MobileMarkdownImageUri.StableHostKey(project.Host.Id)] = project;
    }

    public async Task<ImageFetchResult> FetchAsync(ImageFetchRequest request, CancellationToken cancellationToken)
    {
        if (request.Uri is not { } uri || !MobileMarkdownImageUri.TryParseHostPath(uri, out var hostKey, out var hostPath))
        {
            return ImageFetchResult.Failed("invalid remote image uri");
        }

        var workspace = _workspace ?? MobileHost.Workspace;
        var project = ResolveProject(workspace, hostKey);
        if (project is null)
        {
            return ImageFetchResult.Failed("remote host unavailable");
        }

        if (!workspace.SupportsFiles(project.Host))
        {
            return ImageFetchResult.Blocked("host does not support file reading");
        }

        try
        {
            var maxBytes = Math.Min(request.Policy.MaxBytes, FileViewerViewModel.MaxImageBytes);
            var raw = await workspace.ReadFileBytesAsync(project, hostPath, maxBytes, cancellationToken).ConfigureAwait(false);
            if (raw.Kind == RemoteFileBytesKind.TooLarge)
            {
                return ImageFetchResult.Failed($"image too large ({raw.Size} bytes)");
            }
            if (raw.Data.Length == 0)
            {
                return ImageFetchResult.Failed("empty image");
            }

            var contentType = RemoteMarkdownImageUri.GuessContentType(raw.Data, hostPath);
            var etag = $"\"{Convert.ToHexStringLower(SHA256.HashData(raw.Data).AsSpan(0, 16))}\"";
            var headers = new ImageCacheHeaders
            {
                MaxAge = RemoteImageFreshness,
                ETag = etag,
                MustRevalidate = false,
            };
            if (_onRemoteWrite is not null) _ = _onRemoteWrite();
            return ImageFetchResult.Ok(raw.Data, contentType, headers);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (IOException e)
        {
            return ImageFetchResult.Failed(e.Message);
        }
    }

    private RemoteProject? ResolveProject(IRemoteWorkspace workspace, string hostKey)
    {
        if (_projectsByHostKey.TryGetValue(hostKey, out var registered))
        {
            return registered;
        }

        foreach (var host in workspace.Hosts)
        {
            if (string.Equals(MobileMarkdownImageUri.StableHostKey(host.Id), hostKey, StringComparison.Ordinal)
                && host.Projects.Count > 0)
            {
                var found = host.Projects[0];
                _projectsByHostKey[hostKey] = found;
                return found;
            }
        }
        return null;
    }
}

/// <summary>
/// Shared mobile <see cref="MarkdownServices"/> + two-tier <see cref="ImagePipeline"/> (32 MB L1 decoded memory cache +
/// configurable L2 persistent disk cache with disk thumbnails, request deduplication, negative cache, and offline stale
/// fallback). One instance is shared across all Markdown views of a workspace so images are never unnecessarily re-fetched.
/// </summary>
public sealed class MobileMarkdownImagePipeline : IDisposable
{
    /// <summary>Mobile decoded bitmap RAM budget (32 MB).</summary>
    public const long MobileMemoryBudgetBytes = 32L * 1024 * 1024;

    /// <summary>Default mobile persistent disk cache budget (128 MB).</summary>
    public const long MobileDiskCacheMaxBytes = MobilePreferences.DefaultImageCacheMaxMb * 1024L * 1024;

    /// <summary>Decode density cap on mobile (2x Retina keeps crisp text/diagrams while avoiding 3x memory spikes).</summary>
    public const double MobileDecodeDensity = 2.0;

    /// <summary>Shared Mermaid plugin instance so every mobile Markdown view shares the same diagram cache.</summary>
    internal static MermaidPlugin SharedMermaidPlugin { get; } = new();

    private static readonly Lazy<MobileMarkdownImagePipeline> SharedDefault = new(
        () => new MobileMarkdownImagePipeline(workspace: null, diskCacheDirectory: null));

    private readonly RemoteHostImageFetcher _remoteFetcher;
    private readonly string? _diskCacheDirectory;
    private long _maxDiskBytes;

    public MobileMarkdownImagePipeline(
        IRemoteWorkspace? workspace,
        string? diskCacheDirectory,
        HttpMessageHandler? httpHandler = null,
        long? maxDiskBytes = null)
    {
        _diskCacheDirectory = string.IsNullOrWhiteSpace(diskCacheDirectory) ? null : diskCacheDirectory;
        var initialMax = maxDiskBytes is > 0
            ? maxDiskBytes.Value
            : MobilePreferences.Current.MarkdownImageCacheMaxMb * 1024L * 1024;
        _maxDiskBytes = initialMax;

        _remoteFetcher = new RemoteHostImageFetcher(workspace, () => EnforceDiskLimitIfNeededAsync());
        var policy = ImagePolicy.Default with
        {
            AutoLoad = true,
            AutoLoadHttps = true,
            AllowHttp = true,
            MaxBytes = FileViewerViewModel.MaxImageBytes,
            Timeout = TimeSpan.FromSeconds(20),
        };
        var options = new ImagePipelineOptions
        {
            Policy = policy,
            MemoryBudgetBytes = MobileMemoryBudgetBytes,
            NegativeCacheDuration = TimeSpan.FromMinutes(2),
            DiskCacheDirectory = _diskCacheDirectory,
            DiskCacheMaxBytes = initialMax,
            DiskThumbnails = true,
            DecodeDensity = MobileDecodeDensity,
            Fetchers = [_remoteFetcher],
            HttpHandler = httpHandler,
        };
        Images = new ImagePipeline(options);
        Services = new MarkdownServices
        {
            Plugins = [.. TKCode.Arc.Markdown.DefaultServices.Plugins, SharedMermaidPlugin],
            Images = Images,
            ContextMenu = false,
            CodeBlocks = CodeBlockOptions.Default with
            {
                ShowDownload = false,
            },
            Links = LinkPolicy.Default with
            {
                Override = static (url, decision) => IsLocalLinkTarget(url.Trim()) ? LinkDecision.Allow : decision,
            },
        };
    }

    /// <summary>Fallback in-memory pipeline when no workspace-scoped provider is available.</summary>
    public static MobileMarkdownImagePipeline Default => SharedDefault.Value;

    public ImagePipeline Images { get; }

    public MarkdownServices Services { get; }

    public long MaxDiskBytes => Volatile.Read(ref _maxDiskBytes);

    internal void RegisterProject(RemoteProject project) => _remoteFetcher.Register(project);

    /// <summary>Measures current disk and decoded memory usage for the mobile Settings screen.</summary>
    public async Task<MobileCacheUsage> GetUsageAsync()
    {
        var diskBytes = Images.Disk is { } disk
            ? await disk.GetSizeAsync().ConfigureAwait(false)
            : 0L;
        return new MobileCacheUsage(diskBytes, Images.Memory.CurrentBytes, MaxDiskBytes);
    }

    /// <summary>Applies a new disk cache cap (in MiB) immediately and trims excess disk entries.</summary>
    public async Task SetMaxDiskCacheMbAsync(int maxMb, CancellationToken cancellationToken = default)
    {
        var clamped = Math.Clamp(maxMb, MobilePreferences.MinImageCacheMaxMb, MobilePreferences.MaxImageCacheMaxMb);
        var nextBytes = clamped * 1024L * 1024;
        Volatile.Write(ref _maxDiskBytes, nextBytes);
        await TrimDiskToLimitAsync(nextBytes, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Clears both L1 decoded memory cache and L2 disk cache.</summary>
    public async Task ClearCacheAsync()
    {
        Images.Memory.Clear();
        if (Images.Disk is { } disk)
        {
            await disk.ClearAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Resolves the active pipeline for a workspace (falling back to <see cref="MobileHost.Workspace"/>, then <see cref="Default"/>).</summary>
    public static MobileMarkdownImagePipeline Resolve(IRemoteWorkspace? workspace)
    {
        if (workspace is IMobileMarkdownServicesProvider direct) return direct.MarkdownImages;
        if (MobileHost.Workspace is IMobileMarkdownServicesProvider host) return host.MarkdownImages;
        return Default;
    }

    public void Dispose() => Images.Dispose();

    private Task EnforceDiskLimitIfNeededAsync()
    {
        if (_diskCacheDirectory is null || Images.Disk is null) return Task.CompletedTask;
        var limit = MaxDiskBytes;
        return limit < Images.Disk.MaxBytes
            ? TrimDiskToLimitAsync(limit, CancellationToken.None)
            : Task.CompletedTask;
    }

    private async Task TrimDiskToLimitAsync(long limitBytes, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_diskCacheDirectory) || !Directory.Exists(_diskCacheDirectory)) return;
        cancellationToken.ThrowIfCancellationRequested();
        var trimmer = new ImageDiskCache(_diskCacheDirectory, limitBytes);
        await trimmer.TrimAsync().ConfigureAwait(false);
    }

    private static bool IsLocalLinkTarget(string url) =>
        (url.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
         && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.IsFile
         && (uri.Host.Length == 0 || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase)))
        || (url.Length > 2 && char.IsAsciiLetter(url[0]) && url[1] == ':' && url[2] is '\\' or '/');
}
