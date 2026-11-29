using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Octopus.Mobile.Common;
using Octopus.Mobile.Demo;
using Octopus.Mobile.Files;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Tests;
using StreamMark.Avalonia.Images;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>
/// Verifies mobile Arc Markdown rendering, remote-host image fetching over <c>octopus-file://</c>,
/// L1 memory cache, L2 persistent disk cache (+ disk thumbnails) across restarts, and HTTP(S) caching.
/// </summary>
public class MobileMarkdownImageTests
{
    // Valid 1x1 red PNG
    private static readonly byte[] OneByOnePng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    [Fact]
    public void Image_uri_round_trips_posix_home_windows_and_unc_paths_and_rewrites_only_outside_code()
    {
        var host = new RemoteHost("host-My_Mac#1", "Mac", HostLink.Lan, isPaired: true);
        var project = new RemoteProject(host, "p1", "App", "/repo/app");

        // 1. Round-trip POSIX, home (~), Windows drive, UNC, and spaces/CJK.
        foreach (var path in new[]
                 {
                     "/repo/app/assets/logo.png",
                     "/Users/Ada/文档/My Shot (1).png",
                     "~/code/Octopus/assets/logo.png",
                     @"C:\code\Octopus\assets\logo.png",
                     @"\\fileserver\share\docs\arch.png",
                 })
        {
            var uriStr = MobileMarkdownImageUri.BuildHostUri(host.Id, path);
            Assert.NotNull(uriStr);
            Assert.StartsWith("octopus-file://h-", uriStr, StringComparison.Ordinal);
            Assert.True(Uri.TryCreate(uriStr, UriKind.Absolute, out var parsed));
            Assert.True(MobileMarkdownImageUri.TryParseHostPath(parsed!, out var hostKey, out var roundTripped));
            Assert.Equal(MobileMarkdownImageUri.StableHostKey(host.Id), hostKey);
            Assert.Equal(path, roundTripped);
        }

        // 2. Relative resolution against ImageBaseUri preserves hostKey and resolves ../ cleanly.
        var baseUriStr = MobileMarkdownImageUri.BuildBaseUri(project, "/repo/app/docs");
        Assert.NotNull(baseUriStr);
        var resolvedRelative = StreamMark.Avalonia.Extensions.MarkdownServices.ResolveImageUrl("../assets/logo.png", baseUriStr);
        Assert.True(Uri.TryCreate(resolvedRelative, UriKind.Absolute, out var relUri));
        Assert.True(MobileMarkdownImageUri.TryParseHostPath(relUri!, out _, out var resolvedPath));
        Assert.Equal("/repo/app/assets/logo.png", resolvedPath);

        // 3. Rewriter translates absolute host paths, file://, Windows paths, and HTML <img>,
        //    while leaving web URLs, data: URIs, normal relative paths, and code blocks untouched.
        const string input = """
            ![rel](assets/logo.png)
            ![win-rel](assets\logo.png)
            ![abs](/repo/app/shot.png "title")
            ![file](file:///repo/app/shot.png)
            ![home](~/Pictures/pic.png)
            ![win](C:\Users\Ada\pic.png)
            ![web](https://example.com/a.png)
            ![inline](data:image/png;base64,iVBORw0KGgo=)
            <img src="/repo/app/banner.png" alt="banner" />
            Inline code `![not-an-image](/repo/app/code.png)` stays literal.

            ```markdown
            ![in-fence](/repo/app/fenced.png)
            <img src="/repo/app/fenced.png" />
            ```
            """;

        var rewritten = MobileMarkdownImageUri.RewriteHostImageTargets(input, project, "/repo/app");
        var hostKeyExpected = MobileMarkdownImageUri.StableHostKey(host.Id);

        Assert.Contains("![rel](assets/logo.png)", rewritten);
        Assert.Contains("![win-rel](assets/logo.png)", rewritten);
        Assert.Contains($"![abs](octopus-file://{hostKeyExpected}/repo/app/shot.png \"title\")", rewritten);
        Assert.Contains($"![file](octopus-file://{hostKeyExpected}/repo/app/shot.png)", rewritten);
        Assert.Contains($"![home](octopus-file://{hostKeyExpected}/~/Pictures/pic.png)", rewritten);
        Assert.Contains($"![win](octopus-file://{hostKeyExpected}/C:/Users/Ada/pic.png)", rewritten);
        Assert.Contains("![web](https://example.com/a.png)", rewritten);
        Assert.Contains("![inline](data:image/png;base64,iVBORw0KGgo=)", rewritten);
        Assert.Contains($"<img src=\"octopus-file://{hostKeyExpected}/repo/app/banner.png\" alt=\"banner\" />", rewritten);
        Assert.Contains("Inline code `![not-an-image](/repo/app/code.png)` stays literal.", rewritten);
        Assert.Contains("![in-fence](/repo/app/fenced.png)", rewritten);
        Assert.Contains("<img src=\"/repo/app/fenced.png\" />", rewritten);
    }

    [AvaloniaFact]
    public async Task Markdown_file_renders_remote_images_and_caches_in_memory_without_refetching()
    {
        using var phone = new Phone();
        var project = phone.Workspace.Hosts[0].Projects[0];

        // Open a Markdown view containing both relative and absolute remote paths to the same logo.png.
        var md = $"# Preview\n\n![Logo](assets/logo.png)\n\n![SameLogo]({project.Path}/assets/logo.png)\n";
        var view1 = new MobileMarkdownView
        {
            Markdown = md,
            ImageContext = new MobileMarkdownImageContext(phone.Workspace, project, project.Path),
        };
        var window = new Window { Width = 390, Height = 640, Content = view1 };
        window.Show();
        try
        {
            Assert.True(Phone.Until(() => view1.ArcMarkdown.IsDocumentReady));
            var expectedUrl = MobileMarkdownImageUri.BuildHostUri(project.Host.Id, project.Path + "/assets/logo.png")!;
            var pipeline = MobileMarkdownImagePipeline.Resolve(phone.Workspace);
            Assert.True(Phone.Until(() =>
            {
                using var lease = pipeline.Images.TryGetCached(expectedUrl, 0);
                return lease is not null;
            }));

            // Both relative and absolute references resolved to the exact same normalized URI -> fetched ONLY ONCE!
            Assert.Single(phone.Workspace.FileBytesRead);

            // Mounting a second MobileMarkdownView for the same image hits L1 memory cache with ZERO additional remote reads.
            var view2 = new MobileMarkdownView
            {
                Markdown = "![Cached](./assets/logo.png)",
                ImageContext = new MobileMarkdownImageContext(phone.Workspace, project, project.Path),
            };
            window.Content = view2;
            Assert.True(Phone.Until(() => view2.ArcMarkdown.IsDocumentReady));
            await Task.Delay(50);
            Phone.Pump();

            Assert.Single(phone.Workspace.FileBytesRead);
            using var secondLease = pipeline.Images.TryGetCached(expectedUrl, 0);
            Assert.NotNull(secondLease);
        }
        finally
        {
            window.Close();
            Phone.Pump();
        }
    }

    [AvaloniaFact]
    public async Task Remote_markdown_images_persist_in_disk_cache_across_restarts_and_work_offline()
    {
        var cacheDir = Path.Combine(Path.GetTempPath(), "octopus-md-img-cache-" + Guid.NewGuid().ToString("N"));
        try
        {
            var workspace = new DemoWorkspace();
            var project = workspace.Hosts[0].Projects[0];
            var imageUrl = MobileMarkdownImageUri.BuildHostUri(project.Host.Id, project.Path + "/assets/logo.png")!;

            // 1. Cold start: fetches over remote workspace once and persists to L2 disk cache.
            using (var pipeline1 = new MobileMarkdownImagePipeline(workspace, cacheDir))
            {
                pipeline1.RegisterProject(project);
                using var result1 = await pipeline1.Images.LoadAsync(imageUrl, decodeWidth: 512);
                Assert.Equal(ImageLoadStatus.Loaded, result1.Status);
                Assert.NotNull(result1.Lease);
                Assert.Single(workspace.FileBytesRead);

                // Second call on same pipeline hits L1 memory cache -> still 1 read.
                using var result2 = await pipeline1.Images.LoadAsync(imageUrl, decodeWidth: 512);
                Assert.Equal(ImageLoadStatus.Loaded, result2.Status);
                Assert.Single(workspace.FileBytesRead);
            }

            // 2. Simulated app restart (brand-new pipeline, empty L1 memory cache, same L2 disk cache dir):
            //    Must load directly from disk with ZERO remote fs/read calls — even when remote files are unavailable!
            workspace.FilesSupported = false;
            using (var pipeline2 = new MobileMarkdownImagePipeline(workspace, cacheDir))
            {
                pipeline2.RegisterProject(project);
                using var result3 = await pipeline2.Images.LoadAsync(imageUrl, decodeWidth: 512);
                Assert.Equal(ImageLoadStatus.Loaded, result3.Status);
                Assert.NotNull(result3.Lease);
                Assert.Single(workspace.FileBytesRead);
            }
        }
        finally
        {
            if (Directory.Exists(cacheDir)) Directory.Delete(cacheDir, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task Remote_protocol_markdown_file_loads_and_caches_host_image_end_to_end()
    {
        await using var relay = new FakeRelay();
        await using var computer = await Computer.StartAsync(relay);
        computer.Workspace.AddProject("App", "/repo/app");
        computer.Workspace.Files["/repo/app/docs/guide.md"] = Encoding.UTF8.GetBytes("# Guide\n\n![Shot](../assets/shot.png)\n");
        computer.Workspace.Files["/repo/app/assets/shot.png"] = OneByOnePng;

        using var phone = new RealPhone(relay);
        phone.SignIn(relay);
        phone.Pair(computer);

        var host = phone.Remote.Workspace.Hosts.Single(h => h.Id == computer.Identity.Id);
        Assert.True(Phone.Until(() => host.Projects.Count == 1));
        var remoteProject = host.Projects[0];

        phone.Shell.ShowFile(remoteProject, "/repo/app/docs/guide.md");
        var page = phone.Top<FileViewerPage>();
        var viewer = (FileViewerViewModel)page.DataContext!;
        Assert.True(Phone.Until(() => !viewer.IsLoading && viewer.ShowMarkdownPreview));

        var mdView = page.FindControl<MobileMarkdownView>("MarkdownPreview")!;
        Assert.True(Phone.Until(() => mdView.ArcMarkdown.IsDocumentReady));

        var expectedUrl = MobileMarkdownImageUri.BuildHostUri(host.Id, "/repo/app/assets/shot.png")!;
        var pipeline = MobileMarkdownImagePipeline.Resolve(phone.Remote.Workspace);
        Assert.True(Phone.Until(() =>
        {
            using var lease = pipeline.Images.TryGetCached(expectedUrl, 0);
            return lease is not null;
        }));
        Assert.NotNull(pipeline.Images.Disk);
        Assert.True(Phone.Until(() => pipeline.Images.Disk!.TryGetEntry(expectedUrl, out _)));
        Assert.True(pipeline.Images.Disk!.TryGetEntry(expectedUrl, out var entry));
        Assert.Equal(1, entry.PixelWidth);
        Assert.Equal(1, entry.PixelHeight);
    }

    [AvaloniaFact]
    public async Task Web_images_are_cached_in_memory_and_on_disk_across_restarts()
    {
        var cacheDir = Path.Combine(Path.GetTempPath(), "octopus-md-web-cache-" + Guid.NewGuid().ToString("N"));
        var handler = new CountingPngHandler(OneByOnePng);
        try
        {
            const string url = "https://cdn.octopus.example/release-banner.png";

            using (var pipeline1 = new MobileMarkdownImagePipeline(workspace: null, cacheDir, handler))
            {
                using var r1 = await pipeline1.Images.LoadAsync(url, decodeWidth: 512);
                Assert.Equal(ImageLoadStatus.Loaded, r1.Status);
                Assert.Equal(1, handler.Requests);

                using var r2 = await pipeline1.Images.LoadAsync(url, decodeWidth: 512);
                Assert.Equal(ImageLoadStatus.Loaded, r2.Status);
                Assert.Equal(1, handler.Requests);
            }

            // Fresh pipeline after restart -> served from L2 disk cache with 0 HTTP requests.
            using (var pipeline2 = new MobileMarkdownImagePipeline(workspace: null, cacheDir, handler))
            {
                using var r3 = await pipeline2.Images.LoadAsync(url, decodeWidth: 512);
                Assert.Equal(ImageLoadStatus.Loaded, r3.Status);
                Assert.Equal(1, handler.Requests);
            }
        }
        finally
        {
            handler.Dispose();
            if (Directory.Exists(cacheDir)) Directory.Delete(cacheDir, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task Mobile_settings_displays_cache_usage_changes_limit_and_clears_cache()
    {
        MobilePreferences.Current.ResetToDefaults();
        try
        {
            await using var relay = new FakeRelay();
            await using var computer = await Computer.StartAsync(relay);
            computer.Workspace.AddProject("App", "/repo/app");
            computer.Workspace.Files["/repo/app/assets/shot.png"] = OneByOnePng;

            using var phone = new RealPhone(relay);
            phone.SignIn(relay);
            phone.Pair(computer);

            var host = phone.Remote.Workspace.Hosts.Single(h => h.Id == computer.Identity.Id);
            Assert.True(Phone.Until(() => host.Projects.Count == 1));
            var remoteProject = host.Projects[0];

            var pipeline = MobileMarkdownImagePipeline.Resolve(phone.Remote.Workspace);
            pipeline.RegisterProject(remoteProject);
            var url = MobileMarkdownImageUri.BuildHostUri(host.Id, "/repo/app/assets/shot.png")!;
            using (var loaded = await pipeline.Images.LoadAsync(url, decodeWidth: 512))
            {
                Assert.Equal(ImageLoadStatus.Loaded, loaded.Status);
            }

            phone.Shell.ShowSettings();
            Phone.Settle();
            var settingsPage = phone.Top<Octopus.Mobile.Settings.SettingsPage>();
            var vm = (Octopus.Mobile.Settings.SettingsViewModel)settingsPage.DataContext!;
            await vm.RefreshCacheUsageAsync();
            Phone.Pump();

            Assert.True(vm.CacheDiskBytes > 0);
            Assert.True(vm.CanClearCache);
            Assert.Equal(1, vm.SelectedCacheLimitIndex); // 128 MB default

            // Change cache limit to 256 MB (index 2).
            vm.SelectedCacheLimitIndex = 2;
            Phone.Pump();
            Assert.Equal(256, MobilePreferences.Current.MarkdownImageCacheMaxMb);
            Assert.True(Phone.Until(() => pipeline.MaxDiskBytes == 256L * 1024 * 1024));

            // Clear image cache -> empties both L1 memory & L2 disk cache and fires toast.
            var toasts = new List<string>();
            vm.ToastRequested += toasts.Add;
            await vm.ClearImageCacheAsync();
            Phone.Pump();

            Assert.Equal(0, vm.CacheDiskBytes);
            Assert.Equal(0, vm.CacheMemoryBytes);
            Assert.False(vm.CanClearCache);
            Assert.NotEmpty(toasts);
        }
        finally
        {
            MobilePreferences.Current.ResetToDefaults();
        }
    }

    private sealed class CountingPngHandler(byte[] pngBytes) : HttpMessageHandler
    {
        private int _requests;
        public int Requests => Volatile.Read(ref _requests);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(pngBytes),
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            response.Headers.CacheControl = new CacheControlHeaderValue { MaxAge = TimeSpan.FromDays(7) };
            return Task.FromResult(response);
        }
    }
}
