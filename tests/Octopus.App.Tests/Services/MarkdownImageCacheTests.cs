using Avalonia.Headless.XUnit;
using Octopus.App.Services;
using Octopus.App.Settings.General;
using Octopus.Core.Common;
using Octopus.Core.Settings;
using Octopus.FileSystem;
using Octopus.Platform;
using Octopus.Storage;
using StreamMark.Avalonia.Images;
using Xunit;

namespace Octopus.App.Tests.Services;

public sealed class MarkdownImageCacheTests
{
    private static readonly byte[] OneByOnePng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    [AvaloniaFact]
    public async Task Cross_machine_remote_images_are_cached_in_memory_and_disk_and_reused_by_rich_text_editor()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "octopus-desktop-cache-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new StubPaths(tempDir);
            var settings = new InMemorySettingsStore();
            var remoteTree = new StubRemoteTree(new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["/repo/app/assets/arch.png"] = OneByOnePng,
            });

            var uri = RemoteMarkdownImageUri.BuildHostUri("host-mac-studio", "/repo/app/assets/arch.png")!;

            // 1. Cold start: loads from remote machine once, persists to L2 disk cache.
            using (var cache1 = new MarkdownImageCacheService(paths, settings))
            {
                cache1.RegisterRemoteTree("host-mac-studio", remoteTree);
                using var r1 = await cache1.Images.LoadAsync(uri, decodeWidth: 512);
                Assert.Equal(ImageLoadStatus.Loaded, r1.Status);
                Assert.NotNull(r1.Lease);
                Assert.Equal(1, remoteTree.ReadCount);

                // Second call hits L1 memory cache -> 0 extra remote reads.
                using var r2 = await cache1.Images.LoadAsync(uri, decodeWidth: 512);
                Assert.Equal(ImageLoadStatus.Loaded, r2.Status);
                Assert.Equal(1, remoteTree.ReadCount);

                // RichTextEditor stream helper also hits L2 disk cache -> 0 extra remote reads.
                await using var stream = await cache1.TryOpenRemoteImageStreamAsync("host-mac-studio", remoteTree, "/repo/app/assets/arch.png");
                Assert.NotNull(stream);
                Assert.Equal(OneByOnePng.Length, stream!.Length);
                Assert.Equal(1, remoteTree.ReadCount);
            }

            // 2. Simulated restart + offline remote host: served from L2 disk cache with 0 remote reads.
            remoteTree.Offline = true;
            using (var cache2 = new MarkdownImageCacheService(paths, settings))
            {
                cache2.RegisterRemoteTree("host-mac-studio", remoteTree);
                using var r3 = await cache2.Images.LoadAsync(uri, decodeWidth: 512);
                Assert.Equal(ImageLoadStatus.Loaded, r3.Status);
                Assert.NotNull(r3.Lease);
                Assert.Equal(1, remoteTree.ReadCount);
            }
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task General_settings_displays_cache_usage_updates_limit_and_clears_cache()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "octopus-desktop-settings-cache-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new StubPaths(tempDir);
            var settings = new InMemorySettingsStore();
            var remoteTree = new StubRemoteTree(new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["/repo/app/shot.png"] = OneByOnePng,
            });

            // Seed a cached cross-machine remote file copy too.
            var remoteCopyFolder = Path.Combine(paths.CacheDirectory, "remote", "abc123");
            Directory.CreateDirectory(remoteCopyFolder);
            await File.WriteAllBytesAsync(Path.Combine(remoteCopyFolder, "README.md"), new byte[4096]);

            using var cache = new MarkdownImageCacheService(paths, settings);
            cache.RegisterRemoteTree("host-lab", remoteTree);
            var uri = RemoteMarkdownImageUri.BuildHostUri("host-lab", "/repo/app/shot.png")!;
            using (var loaded = await cache.Images.LoadAsync(uri, decodeWidth: 512))
            {
                Assert.Equal(ImageLoadStatus.Loaded, loaded.Status);
            }

            var vm = new GeneralSettingsViewModel(settings, new StubAutoStart(), cache);
            await vm.RefreshCacheUsageAsync();

            Assert.True(vm.CacheDiskBytes >= 4096);
            Assert.True(vm.CanClearCache);
            Assert.Equal("512", vm.ImageCacheMaxMb);

            // Change disk cache limit -> persisted in settings & applied to cache service.
            vm.ImageCacheMaxMb = "256";
            await cache.SetMaxDiskCacheMbAsync(256);
            Assert.Equal(256, settings.Current.Cache.ImageCacheMaxMb);
            Assert.Equal(256L * 1024 * 1024, cache.MaxDiskBytes);

            // Clear cache -> clears memory, markdown-images disk cache, and remote file copies.
            await vm.ClearCacheAsync();
            Assert.Equal(0, vm.CacheDiskBytes);
            Assert.Equal(0, vm.CacheMemoryBytes);
            Assert.False(vm.CanClearCache);
            Assert.NotNull(vm.CacheNotice);
            Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(paths.CacheDirectory, "remote")));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private sealed class StubPaths(string root) : IAppPaths
    {
        public string ConfigDirectory => Path.Combine(root, "config");
        public string DataDirectory => Path.Combine(root, "data");
        public string CacheDirectory => Path.Combine(root, "cache");
        public string LogDirectory => Path.Combine(root, "logs");
        public string DefaultWorkspacesDirectory => Path.Combine(root, "workspaces");
        public string SettingsFile => Path.Combine(ConfigDirectory, "settings.json");
        public string ProjectsFile => Path.Combine(DataDirectory, "projects.json");
        public string SessionStateFile => Path.Combine(DataDirectory, "sessions.json");
    }

    private sealed class InMemorySettingsStore : ISettingsStore
    {
        public AppSettingsModel Current { get; } = new();
        public event EventHandler? Changed;
        public void Load() { }
        public void Flush() { }
        public void Update(Action<AppSettingsModel> mutate)
        {
            mutate(Current);
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private sealed class StubAutoStart : IAutoStartService
    {
        public bool IsSupported => false;
        public bool IsEnabled() => false;
        public bool SetEnabled(bool enabled) => false;
    }

    private sealed class StubRemoteTree(Dictionary<string, byte[]> files) : IRemoteFileTree
    {
        private int _reads;
        public int ReadCount => Volatile.Read(ref _reads);
        public bool Offline { get; set; }
        public string? Status => null;
        public event EventHandler<string?>? StatusChanged { add { } remove { } }
        public bool IsBusy => false;
        public event EventHandler<bool>? BusyChanged { add { } remove { } }
        public IReadOnlyList<FileEntry> List(string directory) => [];
        public IDisposable Watch(string root, Action<string> onChanged) => EmptyDisposable.Instance;
        public IDisposable WatchChanges(string root, Action onAnyChange, TimeSpan debounce) => EmptyDisposable.Instance;
        public IDisposable WatchGitDirectory(string gitDirectory, string? commonDirectory, Action onChanged, TimeSpan debounce) => EmptyDisposable.Instance;
        public IDisposable WatchFile(string path, Action onChanged, TimeSpan debounce) => EmptyDisposable.Instance;
        public Task<string> ResolveAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult(path);
        public Task<bool> ExistsAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult(files.ContainsKey(path));
        public Task<byte[]> ReadAsync(string path, long maxBytes, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _reads);
            if (Offline) throw new IOException("host offline");
            if (!files.TryGetValue(path, out var data)) throw new IOException("not found");
            return Task.FromResult(data);
        }
        public Task WriteAsync(string path, byte[] bytes, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CreateFileAsync(string path, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CreateDirectoryAsync(string path, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RenameAsync(string path, string newPath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteAsync(string path, bool isDirectory, CancellationToken cancellationToken = default) => Task.CompletedTask;

        private sealed class EmptyDisposable : IDisposable
        {
            public static readonly EmptyDisposable Instance = new();
            public void Dispose() { }
        }
    }
}
