using System.IO.Compression;
using System.Net;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Octopus.App.Composition;
using Octopus.App.Plugins;
using Octopus.App.Plugins.Settings;
using Octopus.App.Services;
using Octopus.Core.Plugins;
using Octopus.Platform;
using Octopus.Plugins;
using Octopus.Plugins.Catalog;
using Octopus.Plugins.Jaunt;
using Octopus.Plugins.Marketplace;
using Octopus.Plugins.Packages;
using Octopus.Plugins.Runtime;
using Octopus.Plugins.Runtime.Modules;
using Octopus.Plugins.Skills;
using Octopus.Storage;
using TKCode.Arc;
using Xunit;

namespace Octopus.App.Tests.Plugins;

public sealed class PluginSecurityAndConsentTests
{
    private static MarketplaceCatalogEntry Entry(string riskLevel, string[] permissions, string sha256) => new(
        new MarketplacePluginSummary(
            Id: "acme.demo",
            PublisherSlug: "acme",
            PublisherName: "Acme",
            PublisherVerified: true,
            Name: "Demo",
            LocalizedNameZh: null,
            Description: "Demo plugin",
            LocalizedDescriptionZh: null,
            Category: "utility",
            Tags: [],
            Icon: null,
            Homepage: null,
            License: "MIT",
            Downloads: 1,
            Featured: false,
            LatestVersion: "1.0.0",
            UpdatedAt: DateTime.UtcNow),
        new MarketplacePluginVersion(
            PluginId: "acme.demo",
            Version: "1.0.0",
            ApiVersion: 0,
            OctopusRange: null,
            Permissions: permissions,
            RiskLevel: riskLevel,
            PackageSize: 1024,
            Sha256: sha256,
            DownloadUrl: "https://example.test/plugins/download/acme.demo/1.0.0.octoplugin",
            ReviewStatus: "approved",
            Changelog: null,
            SubmissionNotes: null,
            SubmittedAt: DateTime.UtcNow,
            PublishedAt: DateTime.UtcNow));

    [AvaloniaFact]
    public void Marketplace_row_raises_understated_risk_levels_and_gates_invalid_sha256()
    {
        var validSha = new string('a', 64);

        var secretsRow = new MarketplacePluginRowViewModel(Entry("low", ["secrets"], validSha), null, null);
        Assert.True(secretsRow.IsHighRisk);
        Assert.True(secretsRow.CanInstall);

        var clipboardRow = new MarketplacePluginRowViewModel(Entry("low", ["clipboard.read"], validSha), null, null);
        Assert.True(clipboardRow.IsHighRisk);

        var gitRow = new MarketplacePluginRowViewModel(Entry("low", ["git"], validSha), null, null);
        Assert.True(gitRow.IsMediumRisk);

        var missingShaRow = new MarketplacePluginRowViewModel(Entry("low", [], ""), null, null);
        Assert.False(missingShaRow.CanInstall);
        Assert.True(missingShaRow.MissingValidSha256);

        var elevatedNoPerms = new MarketplacePluginRowViewModel(Entry("high", [], validSha), null, null);
        Assert.False(elevatedNoPerms.ShowSandboxedNoPermissionsNote);
        Assert.True(elevatedNoPerms.ShowElevatedRiskNoPermissionsNote);
    }

    [AvaloniaFact]
    public async Task Builtin_permission_denial_persists_across_settings_runtime_and_restart()
    {
        var root = Directory.CreateTempSubdirectory("octopus-builtin-deny-").FullName;
        try
        {
            var appPaths = new TempAppPaths(root);
            var builtinRoot = Path.Combine(root, "builtin");
            var pluginDir = Path.Combine(builtinRoot, "octopus.builtin-demo");
            Directory.CreateDirectory(pluginDir);
            File.WriteAllText(Path.Combine(pluginDir, "plugin.json"), """
                {
                  "schema": 1,
                  "id": "octopus.builtin-demo",
                  "name": "Built-in Demo",
                  "version": "1.0.0",
                  "engines": { "api": 0 },
                  "main": "main.js",
                  "builtin": true,
                  "permissions": {
                    "secrets": { "optional": true },
                    "projects": "read"
                  }
                }
                """);
            File.WriteAllText(Path.Combine(pluginDir, "main.js"), "export function activate() {}");

            var paths = new PluginPaths(appPaths);
            var settings = new InMemorySettingsStore();
            using var http = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"total":0,"page":1,"pageSize":24,"items":[]}""", Encoding.UTF8, "application/json"),
            }));

            // First session: toggle secrets OFF in Settings and verify UI + runtime agree.
            var state1 = new JsonPluginStateStore(appPaths);
            state1.Load();
            var catalog1 = new PluginCatalog(paths, state1, PluginHostInfo.Current(new SemanticVersion(1, 0, 0)),
                new PluginCatalogOptions { BuiltinRoots = [builtinRoot] });
            await using var manager1 = new PluginManager(catalog1, state1, new JauntPluginRuntimeFactory(), [], paths);
            await manager1.StartAsync();

            using var vm1 = new PluginsSettingsViewModel(
                catalog1, state1, manager1, new PluginInstaller(paths), paths,
                AppHost.Get<IWindowAccessor>(), AppHost.Get<PluginThemes>(), new PluginConfigStore(paths),
                new PluginMarketplaceClient(http), new PluginSkillInstaller(null, http), settings, AppHost.Get<IProjectService>());

            var row1 = Assert.Single(vm1.Builtin, r => r.Id == "octopus.builtin-demo");
            var secretsPerm1 = Assert.Single(row1.Permissions, p => p.Key == "secrets");
            var projectsPerm1 = Assert.Single(row1.Permissions, p => p.Key == "projects");
            Assert.True(secretsPerm1.IsGranted);
            Assert.True(projectsPerm1.IsGranted);

            secretsPerm1.IsGranted = false;
            Frames.Pump();
            row1.RefreshState();

            Assert.False(secretsPerm1.IsGranted);
            Assert.True(projectsPerm1.IsGranted);
            Assert.False(manager1.Find("octopus.builtin-demo")!.Grants.Has("secrets"));
            Assert.True(manager1.Find("octopus.builtin-demo")!.Grants.Has("projects"));

            // Second session (simulated restart from persisted plugins.json).
            var state2 = new JsonPluginStateStore(appPaths);
            state2.Load();
            var catalog2 = new PluginCatalog(paths, state2, PluginHostInfo.Current(new SemanticVersion(1, 0, 0)),
                new PluginCatalogOptions { BuiltinRoots = [builtinRoot] });
            await using var manager2 = new PluginManager(catalog2, state2, new JauntPluginRuntimeFactory(), [], paths);
            await manager2.StartAsync();

            using var vm2 = new PluginsSettingsViewModel(
                catalog2, state2, manager2, new PluginInstaller(paths), paths,
                AppHost.Get<IWindowAccessor>(), AppHost.Get<PluginThemes>(), new PluginConfigStore(paths),
                new PluginMarketplaceClient(http), new PluginSkillInstaller(null, http), settings, AppHost.Get<IProjectService>());

            var row2 = Assert.Single(vm2.Builtin, r => r.Id == "octopus.builtin-demo");
            var secretsPerm2 = Assert.Single(row2.Permissions, p => p.Key == "secrets");
            Assert.False(secretsPerm2.IsGranted);
            Assert.False(manager2.Find("octopus.builtin-demo")!.Grants.Has("secrets"));
            Assert.True(manager2.Find("octopus.builtin-demo")!.Grants.Has("projects"));

            // Re-enabling works again.
            secretsPerm2.IsGranted = true;
            Frames.Pump();
            row2.RefreshState();
            Assert.True(secretsPerm2.IsGranted);
            Assert.True(manager2.Find("octopus.builtin-demo")!.Grants.Has("secrets"));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Settings_marketplace_refresh_uses_configured_lan_http_relay()
    {
        var root = Directory.CreateTempSubdirectory("octopus-lan-vm-").FullName;
        try
        {
            var appPaths = new TempAppPaths(root);
            var paths = new PluginPaths(appPaths);
            var state = new JsonPluginStateStore(appPaths);
            var catalog = new PluginCatalog(paths, state, PluginHostInfo.Current(new SemanticVersion(1, 0, 0)), new PluginCatalogOptions());
            await using var manager = new PluginManager(catalog, state, new JauntPluginRuntimeFactory(), [], paths);
            var settings = new InMemorySettingsStore();
            settings.Update(s => s.Remote.RelayUrl = "http://192.168.1.50:8080");

            string? requestedUri = null;
            using var http = new HttpClient(new StubHandler(req =>
            {
                requestedUri = req.RequestUri!.AbsoluteUri;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = req,
                    Content = new StringContent("""{"total":0,"page":1,"pageSize":24,"items":[]}""", Encoding.UTF8, "application/json"),
                };
            }));

            using var vm = new PluginsSettingsViewModel(
                catalog, state, manager, new PluginInstaller(paths), paths,
                AppHost.Get<IWindowAccessor>(), AppHost.Get<PluginThemes>(), new PluginConfigStore(paths),
                new PluginMarketplaceClient(http), new PluginSkillInstaller(null, http), settings, AppHost.Get<IProjectService>());

            await vm.RefreshMarketplaceCommand.ExecuteAsync(null);
            Frames.Pump();

            Assert.Null(vm.MarketError);
            Assert.NotNull(requestedUri);
            Assert.StartsWith("http://192.168.1.50:8080/v1/plugins/catalog", requestedUri, StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task CommitStagedInstallAsync_upgrade_preserves_matching_optional_and_drops_broadened_optional()
    {
        var root = Directory.CreateTempSubdirectory("octopus-upgrade-commit-").FullName;
        try
        {
            var appPaths = new TempAppPaths(root);
            var paths = new PluginPaths(appPaths);
            var state = new JsonPluginStateStore(appPaths);
            var installer = new PluginInstaller(paths);
            var catalog = new PluginCatalog(paths, state, PluginHostInfo.Current(new SemanticVersion(1, 0, 0)), new PluginCatalogOptions());
            await using var manager = new PluginManager(catalog, state, new JauntPluginRuntimeFactory(), [], paths);

            var v1Zip = CreatePluginZip(root, "v1.octoplugin", """
                {
                  "schema": 1, "id": "acme.up", "name": "Up", "version": "1.0.0",
                  "engines": { "api": 0 }, "main": "main.js",
                  "permissions": {
                    "notifications": { "optional": true },
                    "net": { "hosts": ["api.example.com"], "optional": true }
                  }
                }
                """);
            var staged1 = installer.Stage(v1Zip);
            await PluginDeepLinkInstaller.CommitStagedInstallAsync(manager, installer, state, staged1);

            // User grants both optional permissions after v1 install.
            state.Update(d =>
            {
                var rec = d.Find("acme.up")!;
                foreach (var req in staged1.Manifest!.Permissions.Requests)
                {
                    PluginGrants.SetGrant(rec, staged1.Manifest, req, granted: true, PluginSource.File);
                }
            });

            var v2Zip = CreatePluginZip(root, "v2.octoplugin", """
                {
                  "schema": 1, "id": "acme.up", "name": "Up", "version": "2.0.0",
                  "engines": { "api": 0 }, "main": "main.js",
                  "permissions": {
                    "notifications": { "optional": true },
                    "net": { "hosts": ["api.example.com", "extra.example.com"], "optional": true }
                  }
                }
                """);
            var staged2 = installer.Stage(v2Zip);
            Assert.True(staged2.IsUpgrade);
            Assert.NotNull(staged2.InstalledManifest);
            await PluginDeepLinkInstaller.CommitStagedInstallAsync(manager, installer, state, staged2);

            var host = manager.Find("acme.up")!;
            Assert.True(host.Grants.Has("notifications"));
            Assert.False(host.Grants.Has("net"));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Settings_marketplace_refresh_surfaces_oversize_metadata_error()
    {
        var root = Directory.CreateTempSubdirectory("octopus-limit-vm-").FullName;
        try
        {
            var appPaths = new TempAppPaths(root);
            var paths = new PluginPaths(appPaths);
            var state = new JsonPluginStateStore(appPaths);
            var catalog = new PluginCatalog(paths, state, PluginHostInfo.Current(new SemanticVersion(1, 0, 0)), new PluginCatalogOptions());
            await using var manager = new PluginManager(catalog, state, new JauntPluginRuntimeFactory(), [], paths);
            var settings = new InMemorySettingsStore();
            settings.Update(s => s.Remote.RelayUrl = "http://192.168.1.50:8080");

            using var http = new HttpClient(new StubHandler(req => new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = req,
                Content = new RepeatingStreamContent(MarketplaceEndpointPolicy.MaxMetadataBytes + 1),
            }));

            using var vm = new PluginsSettingsViewModel(
                catalog, state, manager, new PluginInstaller(paths), paths,
                AppHost.Get<IWindowAccessor>(), AppHost.Get<PluginThemes>(), new PluginConfigStore(paths),
                new PluginMarketplaceClient(http), new PluginSkillInstaller(null, http), settings, AppHost.Get<IProjectService>());

            await vm.RefreshMarketplaceCommand.ExecuteAsync(null);
            Frames.Pump();

            Assert.False(vm.IsMarketLoading);
            Assert.True(vm.HasMarketError);
            Assert.Contains("maximum allowed size", vm.MarketError, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Deep_link_detail_oversize_metadata_shows_error_dialog()
    {
        var root = Directory.CreateTempSubdirectory("octopus-deeplink-limit-").FullName;
        var window = new Window { Width = 1000, Height = 700 };
        window.Show();
        Frames.Pump();
        try
        {
            var appPaths = new TempAppPaths(root);
            var paths = new PluginPaths(appPaths);
            var state = new JsonPluginStateStore(appPaths);
            var installer = new PluginInstaller(paths);
            var catalog = new PluginCatalog(paths, state, PluginHostInfo.Current(new SemanticVersion(1, 0, 0)), new PluginCatalogOptions());
            await using var manager = new PluginManager(catalog, state, new JauntPluginRuntimeFactory(), [], paths);
            var settings = new InMemorySettingsStore();
            settings.Update(s => s.Remote.RelayUrl = "http://192.168.1.50:8080");

            using var http = new HttpClient(new StubHandler(req => new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = req,
                Content = new RepeatingStreamContent(MarketplaceEndpointPolicy.MaxMetadataBytes + 1),
            }));

            var deepLink = new PluginDeepLinkInstaller(
                new PluginMarketplaceClient(http),
                installer,
                catalog,
                state,
                manager,
                new FixedWindowAccessor(window),
                settings);

            var handleTask = deepLink.HandleInstallUriAsync(
                new Uri("octopus://plugin/install?id=acme.demo&server=http%3A%2F%2F192.168.1.50%3A8080"));

            Assert.True(
                Frames.Until(() => handleTask.IsFaulted || window.GetVisualDescendants().OfType<DialogSurface>().Any()),
                "Expected deep-link oversize metadata to open an error dialog.");
            Assert.False(handleTask.IsFaulted, handleTask.Exception?.ToString());

            var dialogTexts = window.GetVisualDescendants()
                .OfType<TextBlock>()
                .Select(tb => tb.Text ?? "")
                .ToList();
            Assert.Contains(dialogTexts, t => t.Contains("maximum allowed size", StringComparison.OrdinalIgnoreCase));

            var closeButton = window.GetVisualDescendants()
                .OfType<TKCode.Arc.Button>()
                .First(b => string.Equals(b.Content?.ToString(), PluginStrings.Close, StringComparison.Ordinal));
            closeButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            Frames.Pump();

            await handleTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
        finally
        {
            window.Close();
            Frames.Pump();
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Deep_link_homepage_button_honors_configured_lan_origin_and_blocks_other_origins()
    {
        const string lanOrigin = "http://192.168.1.50:8080";
        const string configuredHomepage = $"{lanOrigin}/plugins/acme.demo";
        const string otherLanHomepage = "http://192.168.1.99:8080/plugins/acme.demo";

        Assert.NotNull(AppHost.Get<PluginDeepLinkInstaller>());

        var root = Directory.CreateTempSubdirectory("octopus-deeplink-home-").FullName;
        var recordingLauncher = new RecordingLauncher();
        var window = new Window { Width = 1000, Height = 700 };
        window.Show();
        Frames.Pump();
        try
        {
            var appPaths = new TempAppPaths(root);
            var paths = new PluginPaths(appPaths);
            var state = new JsonPluginStateStore(appPaths);
            var installer = new PluginInstaller(paths);
            var catalog = new PluginCatalog(paths, state, PluginHostInfo.Current(new SemanticVersion(1, 0, 0)), new PluginCatalogOptions());
            await using var manager = new PluginManager(catalog, state, new JauntPluginRuntimeFactory(), [], paths);
            var settings = new InMemorySettingsStore();
            settings.Update(s => s.Remote.RelayUrl = lanOrigin);

            var validSha = new string('a', 64);
            var currentHomepage = configuredHomepage;
            using var http = new HttpClient(new StubHandler(req =>
            {
                if (req.RequestUri!.AbsolutePath == "/api/plugins/acme.demo")
                {
                    var json = $$"""
                    {
                      "plugin": {
                        "id": "acme.demo",
                        "publisherSlug": "acme",
                        "publisherName": "Acme",
                        "publisherVerified": true,
                        "name": "Demo",
                        "description": "Demo plugin",
                        "category": "utility",
                        "tags": [],
                        "homepage": "{{currentHomepage}}",
                        "downloads": 1,
                        "featured": false,
                        "latestVersion": "1.0.0",
                        "updatedAt": "2026-11-25T00:00:00Z"
                      },
                      "readmeMd": "# Demo",
                      "versions": [
                        {
                          "pluginId": "acme.demo",
                          "version": "1.0.0",
                          "apiVersion": 0,
                          "permissions": [],
                          "riskLevel": "low",
                          "packageSize": 1024,
                          "sha256": "{{validSha}}",
                          "downloadUrl": "/plugins/download/acme.demo/1.0.0.octoplugin",
                          "reviewStatus": "approved",
                          "submittedAt": "2026-11-25T00:00:00Z",
                          "publishedAt": "2026-11-25T00:00:00Z"
                        }
                      ]
                    }
                    """;
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        RequestMessage = req,
                        Content = new StringContent(json, Encoding.UTF8, "application/json"),
                    };
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = req };
            }));

            var deepLink = new PluginDeepLinkInstaller(
                new PluginMarketplaceClient(http),
                installer,
                catalog,
                state,
                manager,
                new FixedWindowAccessor(window),
                settings,
                recordingLauncher);

            var uri = new Uri($"octopus://plugin/install?id=acme.demo&server={Uri.EscapeDataString(lanOrigin)}");

            // 1. Homepage on the explicitly configured HTTP LAN origin must open via the launcher.
            var handleTask = deepLink.HandleInstallUriAsync(uri);
            Assert.True(
                Frames.Until(() => handleTask.IsFaulted || window.GetVisualDescendants().OfType<MarketplacePluginDetailView>().Any()),
                "Expected deep-link install dialog to open.");
            Assert.False(handleTask.IsFaulted, handleTask.Exception?.ToString());

            var detailView = window.GetVisualDescendants().OfType<MarketplacePluginDetailView>().First();
            var rowVm = Assert.IsType<MarketplacePluginRowViewModel>(detailView.DataContext);
            await rowVm.OpenHomepageCommand.ExecuteAsync(null);
            Frames.Pump();

            Assert.Single(recordingLauncher.LaunchedUris, new Uri(configuredHomepage));

            var cancelButton = window.GetVisualDescendants()
                .OfType<TKCode.Arc.Button>()
                .First(b => string.Equals(b.Content?.ToString(), PluginText.Get("取消", "Cancel"), StringComparison.Ordinal));
            cancelButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            Frames.Pump();
            await handleTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.True(
                Frames.Until(() => !window.GetVisualDescendants().OfType<MarketplacePluginDetailView>().Any()),
                "Expected first deep-link dialog to leave the visual tree.");

            // 2. Homepage on a different HTTP LAN host must still be blocked.
            recordingLauncher.LaunchedUris.Clear();
            currentHomepage = otherLanHomepage;
            var blockedTask = deepLink.HandleInstallUriAsync(uri);
            Assert.True(
                Frames.Until(() => blockedTask.IsFaulted || window.GetVisualDescendants()
                    .OfType<MarketplacePluginDetailView>()
                    .Any(v => v.DataContext is MarketplacePluginRowViewModel vm && vm.Homepage == otherLanHomepage)),
                "Expected second deep-link install dialog to open.");
            Assert.False(blockedTask.IsFaulted, blockedTask.Exception?.ToString());

            var blockedDetailView = window.GetVisualDescendants()
                .OfType<MarketplacePluginDetailView>()
                .First(v => v.DataContext is MarketplacePluginRowViewModel vm && vm.Homepage == otherLanHomepage);
            var blockedRowVm = Assert.IsType<MarketplacePluginRowViewModel>(blockedDetailView.DataContext);
            await blockedRowVm.OpenHomepageCommand.ExecuteAsync(null);
            Frames.Pump();

            Assert.Empty(recordingLauncher.LaunchedUris);

            var cancelButton2 = window.GetVisualDescendants()
                .OfType<TKCode.Arc.Button>()
                .First(b => string.Equals(b.Content?.ToString(), PluginText.Get("取消", "Cancel"), StringComparison.Ordinal));
            cancelButton2.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            Frames.Pump();
            await blockedTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
        finally
        {
            window.Close();
            Frames.Pump();
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    private sealed class FixedWindowAccessor(TopLevel window) : IWindowAccessor
    {
        public TopLevel? Window { get; set; } = window;
    }

    private sealed class RecordingLauncher : ILauncher
    {
        public List<Uri> LaunchedUris { get; } = [];
        public Task<bool> LaunchUriAsync(Uri uri)
        {
            LaunchedUris.Add(uri);
            return Task.FromResult(true);
        }
        public Task<bool> LaunchFileAsync(IStorageItem storageItem) => Task.FromResult(false);
    }

    private sealed class RepeatingStreamContent(long totalBytes) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            var chunk = new byte[64 * 1024];
            var remaining = totalBytes;
            while (remaining > 0)
            {
                var toWrite = (int)Math.Min(chunk.Length, remaining);
                await stream.WriteAsync(chunk.AsMemory(0, toWrite), cancellationToken);
                remaining -= toWrite;
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private static string CreatePluginZip(string root, string fileName, string manifestJson)
    {
        var path = Path.Combine(root, fileName);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        using (var w = new StreamWriter(zip.CreateEntry("plugin.json").Open())) w.Write(manifestJson);
        using (var w = new StreamWriter(zip.CreateEntry("main.js").Open())) w.Write("export function activate() {}");
        return path;
    }

    private sealed class TempAppPaths(string root) : IAppPaths
    {
        public string DataDirectory => Path.Combine(root, "data");
        public string CacheDirectory => Path.Combine(root, "cache");
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
