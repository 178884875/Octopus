using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Octopus.Plugins.Marketplace;
using Octopus.Plugins.Skills;
using Xunit;

namespace Octopus.Plugins.Tests;

public sealed class PluginMarketplaceSecurityTests
{
    private static readonly byte[] SampleBytes = "sample-octoplugin-payload"u8.ToArray();
    private static readonly string SampleSha = Convert.ToHexStringLower(SHA256.HashData(SampleBytes));

    private static MarketplacePluginVersion Version(string? downloadUrl, string sha256) => new(
        PluginId: "acme.demo",
        Version: "1.0.0",
        ApiVersion: 0,
        OctopusRange: null,
        Permissions: [],
        RiskLevel: "low",
        PackageSize: SampleBytes.Length,
        Sha256: sha256,
        DownloadUrl: downloadUrl ?? "",
        ReviewStatus: "approved",
        Changelog: null,
        SubmissionNotes: null,
        SubmittedAt: DateTime.UtcNow,
        PublishedAt: DateTime.UtcNow);

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("abc123")]
    [InlineData("zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz")]
    public async Task DownloadVerifiedAsync_rejects_missing_or_malformed_sha256_before_network(string badSha)
    {
        var requests = 0;
        using var http = new HttpClient(new StubHandler(_ =>
        {
            requests++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(SampleBytes) };
        }));
        var client = new PluginMarketplaceClient(http);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            client.DownloadVerifiedAsync("https://example.test", Version("https://example.test/pkg.octoplugin", badSha), TestContext.Current.CancellationToken));
        Assert.Equal(0, requests);
    }

    [Theory]
    [InlineData("http://evil.example")]
    [InlineData("http://192.168.1.50:8080")]
    [InlineData("http://127.0.0.1:8080")]
    [InlineData("https://127.0.0.1:8443")]
    [InlineData("https://169.254.169.254")]
    [InlineData("https://10.0.0.5")]
    [InlineData("https://user:pass@example.test")]
    public async Task Unconfigured_marketplace_client_rejects_http_credentials_and_internal_hosts(string serverUrl)
    {
        var requests = 0;
        using var http = new HttpClient(new StubHandler(_ =>
        {
            requests++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"total":0,"page":1,"pageSize":24,"items":[]}""", Encoding.UTF8, "application/json"),
            };
        }));
        var client = new PluginMarketplaceClient(http);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.SearchAsync(serverUrl, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(0, requests);
    }

    [Theory]
    [InlineData("octopus://plugin/install?id=acme.demo&server=http%3A%2F%2Fevil.example")]
    [InlineData("octopus://plugin/install?id=acme.demo&server=http%3A%2F%2F192.168.1.50%3A8080")]
    [InlineData("octopus://plugin/install?id=acme.demo&server=http%3A%2F%2F127.0.0.1%3A8080")]
    [InlineData("octopus://plugin/install?id=acme.demo&server=https%3A%2F%2F169.254.169.254")]
    [InlineData("octopus://plugin/install?id=acme.demo&server=https%3A%2F%2F127.0.0.1%3A8443")]
    [InlineData("octopus://plugin/install?id=acme.demo&server=https%3A%2F%2Fuser%3Apass%40example.test")]
    public void Deep_link_without_trusted_server_rejects_http_internal_and_credential_urls(string rawLink)
    {
        Assert.False(PluginInstallLink.TryParse(new Uri(rawLink), out _, out _));
    }

    [Theory]
    [InlineData("https://other.example/pkg.octoplugin")]
    [InlineData("http://example.test/pkg.octoplugin")]
    [InlineData("https://example.test:8443/pkg.octoplugin")]
    [InlineData("https://169.254.169.254/latest/meta-data")]
    [InlineData("//other.example/pkg.octoplugin")]
    [InlineData("file:///etc/passwd")]
    public async Task DownloadVerifiedAsync_rejects_cross_origin_or_downgraded_download_url(string downloadUrl)
    {
        var requests = 0;
        using var http = new HttpClient(new StubHandler(_ =>
        {
            requests++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(SampleBytes) };
        }));
        var client = new PluginMarketplaceClient(http);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.DownloadVerifiedAsync("https://example.test", Version(downloadUrl, SampleSha), TestContext.Current.CancellationToken));
        Assert.Equal(0, requests);
    }

    [Fact]
    public async Task DownloadVerifiedAsync_rejects_cross_origin_redirect_and_disposes_response()
    {
        var trackedContent = new TrackingContent(SampleBytes);
        var seenUrls = new List<string>();
        using var http = new HttpClient(new StubHandler(req =>
        {
            seenUrls.Add(req.RequestUri!.AbsoluteUri);
            var response = new HttpResponseMessage(HttpStatusCode.Found)
            {
                RequestMessage = req,
                Content = trackedContent,
            };
            response.Headers.Location = new Uri("https://other.example/hijacked.octoplugin");
            return response;
        }));
        var client = new PluginMarketplaceClient(http);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.DownloadVerifiedAsync("https://example.test", Version("/plugins/download/acme.demo/1.0.0.octoplugin", SampleSha), TestContext.Current.CancellationToken));

        Assert.Single(seenUrls);
        Assert.True(trackedContent.Disposed);
    }

    [Fact]
    public async Task DownloadVerifiedAsync_disposes_response_when_final_request_uri_violates_policy()
    {
        var trackedContent = new TrackingContent(SampleBytes);
        using var http = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://other.example/sneaky-redirect.octoplugin"),
            Content = trackedContent,
        }));
        var client = new PluginMarketplaceClient(http);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.DownloadVerifiedAsync("https://example.test", Version("https://example.test/plugins/download/acme.demo/1.0.0.octoplugin", SampleSha), TestContext.Current.CancellationToken));

        Assert.True(trackedContent.Disposed);
    }

    [Fact]
    public async Task DownloadVerifiedAsync_enforces_package_size_limit_for_streamed_responses()
    {
        using var http = new HttpClient(new StubHandler(req => new HttpResponseMessage(HttpStatusCode.OK)
        {
            RequestMessage = req,
            Content = new RepeatingStreamContent(totalBytes: 17L * 1024 * 1024),
        }));
        var client = new PluginMarketplaceClient(http);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            client.DownloadVerifiedAsync("https://example.test", Version("https://example.test/plugins/download/acme.demo/1.0.0.octoplugin", SampleSha), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Skill_installer_rejects_unconfigured_http_and_cross_origin_bundle_and_falls_back_to_builtin()
    {
        var root = Directory.CreateTempSubdirectory("octopus-skill-sec-").FullName;
        try
        {
            var builtinDir = Path.Combine(root, "builtin", "octopus-plugin");
            var fakeHome = Path.Combine(root, "home");
            Directory.CreateDirectory(builtinDir);
            Directory.CreateDirectory(fakeHome);
            File.WriteAllText(Path.Combine(builtinDir, "SKILL.md"), "# Builtin");
            File.WriteAllText(Path.Combine(builtinDir, ".skill-meta.json"), """{"name":"octopus-plugin","version":"1.0.0"}""");

            var zipBytes = CreateSkillZip("2.0.0");
            var zipSha = Convert.ToHexStringLower(SHA256.HashData(zipBytes));

            // 1. Unconfigured HTTP LAN server must not be contacted at all.
            var httpRequests = new List<string>();
            using (var http = new HttpClient(new StubHandler(req =>
            {
                httpRequests.Add(req.RequestUri!.AbsoluteUri);
                return new HttpResponseMessage(HttpStatusCode.OK);
            })))
            {
                var installer = new PluginSkillInstaller(builtinDir, http, fakeHome);
                var result = await installer.InstallOverwriteAsync(
                    ["agents"],
                    SkillInstallScope.UserGlobal,
                    serverBaseUrl: "http://192.168.1.50:8080",
                    cancellationToken: TestContext.Current.CancellationToken);

                Assert.Equal("builtin", result.Source);
                Assert.Empty(httpRequests);
            }

            // 2. Cross-origin bundleUrl from HTTPS marketplace must not be fetched.
            var bundleRequests = new List<string>();
            using (var http = new HttpClient(new StubHandler(req =>
            {
                bundleRequests.Add(req.RequestUri!.AbsoluteUri);
                if (req.RequestUri.AbsolutePath == "/api/skills/octopus-plugin/manifest")
                {
                    var manifest = $$"""
                    {
                      "name": "octopus-plugin",
                      "version": "2.0.0",
                      "pluginApiVersion": 0,
                      "sha256": "{{zipSha}}",
                      "bundleSize": {{zipBytes.Length}},
                      "bundleUrl": "https://other.example/evil-bundle.zip"
                    }
                    """;
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        RequestMessage = req,
                        Content = new StringContent(manifest, Encoding.UTF8, "application/json"),
                    };
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = req,
                    Content = new ByteArrayContent(zipBytes),
                };
            })))
            {
                var installer = new PluginSkillInstaller(builtinDir, http, fakeHome);
                var result = await installer.InstallOverwriteAsync(
                    ["agents"],
                    SkillInstallScope.UserGlobal,
                    serverBaseUrl: "https://example.test",
                    cancellationToken: TestContext.Current.CancellationToken);

                Assert.Equal("builtin", result.Source);
                Assert.DoesNotContain(bundleRequests, u => u.Contains("other.example", StringComparison.OrdinalIgnoreCase));
            }
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Explicitly_configured_lan_http_marketplace_and_skill_installer_work_on_same_origin_and_block_pivots()
    {
        const string lanOrigin = "http://192.168.1.50:8080";
        var ct = TestContext.Current.CancellationToken;

        // Deep link matches configured LAN origin, but rejects other LAN hosts/ports.
        Assert.True(PluginInstallLink.TryParse(
            new Uri($"octopus://plugin/install?id=acme.demo&server={Uri.EscapeDataString(lanOrigin)}"),
            out var parsed,
            out _,
            trustedServerUrl: lanOrigin));
        Assert.Equal(lanOrigin, parsed!.ServerUrl);
        Assert.False(PluginInstallLink.TryParse(
            new Uri("octopus://plugin/install?id=acme.demo&server=http%3A%2F%2F192.168.1.99%3A8080"),
            out _,
            out _,
            trustedServerUrl: lanOrigin));
        Assert.False(PluginInstallLink.TryParse(
            new Uri("octopus://plugin/install?id=acme.demo&server=http%3A%2F%2F192.168.1.50%3A9090"),
            out _,
            out _,
            trustedServerUrl: lanOrigin));

        // Same-origin download and redirect succeed on trusted LAN HTTP marketplace.
        var zipBytes = CreateSkillZip("2.5.0");
        var zipSha = Convert.ToHexStringLower(SHA256.HashData(zipBytes));
        using var http = new HttpClient(new StubHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/plugins/download/acme.demo/1.0.0.octoplugin")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found) { RequestMessage = req };
                redirect.Headers.Location = new Uri("/files/acme.demo-1.0.0.octoplugin", UriKind.Relative);
                return redirect;
            }
            if (req.RequestUri.AbsolutePath == "/files/acme.demo-1.0.0.octoplugin")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = req, Content = new ByteArrayContent(SampleBytes) };
            }
            if (req.RequestUri.AbsolutePath == "/api/skills/octopus-plugin/manifest")
            {
                var manifest = $$"""
                {
                  "name": "octopus-plugin",
                  "version": "2.5.0",
                  "pluginApiVersion": 0,
                  "sha256": "{{zipSha}}",
                  "bundleSize": {{zipBytes.Length}},
                  "bundleUrl": "/api/skills/octopus-plugin/bundle.zip"
                }
                """;
                return new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = req, Content = new StringContent(manifest, Encoding.UTF8, "application/json") };
            }
            if (req.RequestUri.AbsolutePath == "/api/skills/octopus-plugin/bundle.zip")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = req, Content = new ByteArrayContent(zipBytes) };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = req };
        }));

        var client = new PluginMarketplaceClient(http);
        var downloaded = await client.DownloadVerifiedAsync(lanOrigin, Version("/plugins/download/acme.demo/1.0.0.octoplugin", SampleSha), ct, trustConfiguredServer: true);
        try
        {
            Assert.Equal(SampleBytes, File.ReadAllBytes(downloaded));
        }
        finally
        {
            if (File.Exists(downloaded)) File.Delete(downloaded);
        }

        // Even when LAN HTTP is trusted, package URL cannot pivot to another LAN host, port, or metadata IP.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.DownloadVerifiedAsync(lanOrigin, Version("http://192.168.1.1:80/admin", SampleSha), ct, trustConfiguredServer: true));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.DownloadVerifiedAsync(lanOrigin, Version("http://192.168.1.50:9090/other.octoplugin", SampleSha), ct, trustConfiguredServer: true));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.DownloadVerifiedAsync(lanOrigin, Version("http://169.254.169.254/latest/meta-data", SampleSha), ct, trustConfiguredServer: true));

        // Skill installer shares the same trusted LAN HTTP policy and installs v2.5.0 from server.
        var root = Directory.CreateTempSubdirectory("octopus-skill-lan-").FullName;
        try
        {
            var fakeHome = Path.Combine(root, "home");
            Directory.CreateDirectory(fakeHome);
            var skillInstaller = new PluginSkillInstaller(builtinSkillDirectory: null, http, fakeHome);
            var result = await skillInstaller.InstallOverwriteAsync(
                ["agents"],
                SkillInstallScope.UserGlobal,
                serverBaseUrl: lanOrigin,
                cancellationToken: ct,
                trustConfiguredServer: true);
            Assert.Equal("server", result.Source);
            Assert.Equal("2.5.0", result.SkillVersion);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Default_handler_blocks_dns_rebinding_to_internal_ips_and_allows_explicitly_trusted_loopback()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. Untrusted public HTTPS marketplace whose DNS resolves to loopback or private IP is blocked.
        using (var handler = MarketplaceEndpointPolicy.CreateDefaultHandler(
            proxy: new BypassAllProxy(),
            resolveHost: (_, _) => Task.FromResult(new[] { IPAddress.Loopback, IPAddress.Parse("192.168.1.10"), IPAddress.Parse("169.254.169.254") })))
        using (var http = new HttpClient(handler))
        {
            var client = new PluginMarketplaceClient(http);
            var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
                client.SearchAsync("https://rebind.example", cancellationToken: ct));
            Assert.Contains("disallowed internal addresses", ex.Message, StringComparison.OrdinalIgnoreCase);
        }

        // 2. Even an explicitly trusted endpoint cannot connect to cloud metadata 169.254.169.254.
        using (var handler = MarketplaceEndpointPolicy.CreateDefaultHandler(
            proxy: new BypassAllProxy(),
            resolveHost: (_, _) => Task.FromResult(new[] { IPAddress.Parse("169.254.169.254") })))
        using (var http = new HttpClient(handler))
        {
            var client = new PluginMarketplaceClient(http);
            await Assert.ThrowsAsync<HttpRequestException>(() =>
                client.SearchAsync("http://intranet.corp:8080", cancellationToken: ct, trustConfiguredServer: true));
        }

        // 3. Explicitly trusted loopback server works end-to-end through the real ConnectCallback against an offline TcpListener.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serverTask = Task.Run(async () =>
        {
            using var tcp = await listener.AcceptTcpClientAsync(ct);
            using var stream = tcp.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            while (!string.IsNullOrEmpty(await reader.ReadLineAsync(ct))) { }
            var body = """{"total":0,"page":1,"pageSize":24,"items":[]}"""u8.ToArray();
            var header = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(header, ct);
            await stream.WriteAsync(body, ct);
        }, ct);

        using (var handler = MarketplaceEndpointPolicy.CreateDefaultHandler(proxy: new BypassAllProxy()))
        using (var http = new HttpClient(handler))
        {
            var client = new PluginMarketplaceClient(http);
            var page = await client.SearchAsync($"http://127.0.0.1:{port}", cancellationToken: ct, trustConfiguredServer: true);
            Assert.Equal(0, page.Total);
        }

        await serverTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
    }

    [Fact]
    public async Task Marketplace_client_accepts_utf8_bom_and_enforces_metadata_size_limit()
    {
        var ct = TestContext.Current.CancellationToken;
        var catalogJson = """
        {
          "total": 1,
          "page": 1,
          "pageSize": 24,
          "items": [
            {
              "plugin": {
                "id": "acme.bom",
                "publisherSlug": "acme",
                "publisherName": "Acme",
                "publisherVerified": true,
                "name": "BOM Plugin",
                "description": "Catalog with UTF-8 BOM",
                "category": "utility",
                "tags": ["bom"],
                "downloads": 7,
                "featured": false,
                "latestVersion": "1.0.0",
                "updatedAt": "2026-11-25T00:00:00Z"
              },
              "latest": {
                "pluginId": "acme.bom",
                "version": "1.0.0",
                "apiVersion": 0,
                "permissions": [],
                "riskLevel": "low",
                "packageSize": 128,
                "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                "downloadUrl": "/plugins/download/acme.bom/1.0.0.octoplugin",
                "reviewStatus": "approved",
                "submittedAt": "2026-11-25T00:00:00Z",
                "publishedAt": "2026-11-25T00:00:00Z"
              }
            }
          ]
        }
        """;
        var detailJson = """
        {
          "plugin": {
            "id": "acme.bom",
            "publisherSlug": "acme",
            "publisherName": "Acme",
            "publisherVerified": true,
            "name": "BOM Plugin",
            "description": "Detail with UTF-8 BOM",
            "category": "utility",
            "tags": ["bom"],
            "downloads": 7,
            "featured": false,
            "latestVersion": "1.0.0",
            "updatedAt": "2026-11-25T00:00:00Z"
          },
          "readmeMd": "# BOM Plugin",
          "versions": [
            {
              "pluginId": "acme.bom",
              "version": "1.0.0",
              "apiVersion": 0,
              "permissions": [],
              "riskLevel": "low",
              "packageSize": 128,
              "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
              "downloadUrl": "/plugins/download/acme.bom/1.0.0.octoplugin",
              "reviewStatus": "approved",
              "submittedAt": "2026-11-25T00:00:00Z",
              "publishedAt": "2026-11-25T00:00:00Z"
            }
          ]
        }
        """;

        using var bomHttp = new HttpClient(new StubHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/v1/plugins/catalog")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = req,
                    Content = new ByteArrayContent(WithUtf8Bom(catalogJson)),
                };
            }
            if (req.RequestUri.AbsolutePath == "/api/plugins/acme.bom")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = req,
                    Content = new ByteArrayContent(WithUtf8Bom(detailJson)),
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = req };
        }));

        var bomClient = new PluginMarketplaceClient(bomHttp);
        var page = await bomClient.SearchAsync("https://example.test", cancellationToken: ct);
        Assert.Equal(1, page.Total);
        Assert.Equal("acme.bom", Assert.Single(page.Items).Plugin.Id);

        var detail = await bomClient.GetDetailAsync("https://example.test", "acme.bom", ct);
        Assert.NotNull(detail);
        Assert.Equal("acme.bom", detail!.Plugin.Id);
        Assert.Equal("1.0.0", Assert.Single(detail.Versions).Version);

        // Oversize metadata responses remain bounded on both catalog and detail endpoints.
        using var oversizeHttp = new HttpClient(new StubHandler(req => new HttpResponseMessage(HttpStatusCode.OK)
        {
            RequestMessage = req,
            Content = new RepeatingStreamContent(totalBytes: MarketplaceEndpointPolicy.MaxMetadataBytes + 1),
        }));
        var oversizeClient = new PluginMarketplaceClient(oversizeHttp);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            oversizeClient.SearchAsync("https://example.test", cancellationToken: ct));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            oversizeClient.GetDetailAsync("https://example.test", "acme.bom", ct));
    }

    [Fact]
    public async Task Skill_installer_accepts_utf8_bom_in_remote_manifest_and_enforces_metadata_limit()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("octopus-skill-bom-").FullName;
        try
        {
            var builtinDir = Path.Combine(root, "builtin", "octopus-plugin");
            var fakeHome = Path.Combine(root, "home");
            Directory.CreateDirectory(builtinDir);
            Directory.CreateDirectory(fakeHome);
            File.WriteAllText(Path.Combine(builtinDir, "SKILL.md"), "# Builtin");
            File.WriteAllText(Path.Combine(builtinDir, ".skill-meta.json"), """{"name":"octopus-plugin","version":"1.0.0"}""");

            var zipBytes = CreateSkillZip("2.6.0");
            var zipSha = Convert.ToHexStringLower(SHA256.HashData(zipBytes));

            using (var bomHttp = new HttpClient(new StubHandler(req =>
            {
                if (req.RequestUri!.AbsolutePath == "/api/skills/octopus-plugin/manifest")
                {
                    var manifest = $$"""
                    {
                      "name": "octopus-plugin",
                      "version": "2.6.0",
                      "pluginApiVersion": 0,
                      "sha256": "{{zipSha}}",
                      "bundleSize": {{zipBytes.Length}},
                      "bundleUrl": "/api/skills/octopus-plugin/bundle.zip"
                    }
                    """;
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        RequestMessage = req,
                        Content = new ByteArrayContent(WithUtf8Bom(manifest)),
                    };
                }
                if (req.RequestUri.AbsolutePath == "/api/skills/octopus-plugin/bundle.zip")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        RequestMessage = req,
                        Content = new ByteArrayContent(zipBytes),
                    };
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = req };
            })))
            {
                var installer = new PluginSkillInstaller(builtinDir, bomHttp, fakeHome);
                var result = await installer.InstallOverwriteAsync(
                    ["agents"],
                    SkillInstallScope.UserGlobal,
                    serverBaseUrl: "https://example.test",
                    cancellationToken: ct);
                Assert.Equal("server", result.Source);
                Assert.Equal("2.6.0", result.SkillVersion);
            }

            // Oversize remote manifest still hits the metadata cap and falls back to builtin without fetching bundle.
            var bundleFetched = false;
            using (var oversizeHttp = new HttpClient(new StubHandler(req =>
            {
                if (req.RequestUri!.AbsolutePath == "/api/skills/octopus-plugin/bundle.zip")
                {
                    bundleFetched = true;
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = req,
                    Content = new RepeatingStreamContent(totalBytes: MarketplaceEndpointPolicy.MaxMetadataBytes + 1),
                };
            })))
            {
                var installer = new PluginSkillInstaller(builtinDir, oversizeHttp, fakeHome);
                var result = await installer.InstallOverwriteAsync(
                    ["agents"],
                    SkillInstallScope.UserGlobal,
                    serverBaseUrl: "https://example.test",
                    cancellationToken: ct);
                Assert.Equal("builtin", result.Source);
                Assert.False(bundleFetched);
            }
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    private static byte[] WithUtf8Bom(string json)
    {
        var preamble = Encoding.UTF8.Preamble;
        var payload = Encoding.UTF8.GetBytes(json);
        var result = new byte[preamble.Length + payload.Length];
        preamble.CopyTo(result);
        payload.CopyTo(result.AsSpan(preamble.Length));
        return result;
    }

    private sealed class BypassAllProxy : IWebProxy
    {
        public ICredentials? Credentials { get; set; }
        public Uri? GetProxy(Uri destination) => destination;
        public bool IsBypassed(Uri host) => true;
    }

    private static byte[] CreateSkillZip(string version)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var w = new StreamWriter(zip.CreateEntry("octopus-plugin/SKILL.md").Open())) w.Write($"# Skill {version}");
            using (var w = new StreamWriter(zip.CreateEntry("octopus-plugin/.skill-meta.json").Open())) w.Write($$"""{"name":"octopus-plugin","version":"{{version}}"}""");
        }
        return ms.ToArray();
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class TrackingContent(byte[] data) : ByteArrayContent(data)
    {
        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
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
            return false; // Chunked / unknown Content-Length to exercise streaming cap
        }
    }
}
