using System.Net;
using System.Text;
using System.Text.Json;
using Octopus.Core.Sandboxes;
using Octopus.Sandbox.Providers.Cloud;
using Octopus.Sandbox.Providers.Docker;
using Octopus.Sandbox.Providers.OpenSandbox;
using Octopus.Sandbox.Providers.Podman;
using Octopus.Sandbox.Providers.RemoteDocker;
using Xunit;

namespace Octopus.Sandbox.Tests;

public sealed class SandboxProvidersTests
{
    [Fact]
    public async Task DockerProvider_BuildsHardenedPayload_PullsOnMissingImage_AndParsesDynamicPorts()
    {
        var requests = new List<(HttpMethod Method, string Path, string? Body)>();
        var createdCount = 0;

        using var handler = new StubHttpMessageHandler((req, body) =>
        {
            var path = req.RequestUri?.PathAndQuery ?? "";
            requests.Add((req.Method, path, body));

            if (req.Method == HttpMethod.Get && path.Contains("/containers/octo-sbx-w-1/json"))
            {
                return JsonResponse(HttpStatusCode.NotFound, """{"message":"no such container"}""");
            }
            if (req.Method == HttpMethod.Post && path.Contains("/containers/create"))
            {
                createdCount++;
                if (createdCount == 1)
                {
                    return JsonResponse(HttpStatusCode.NotFound, """{"message":"No such image"}""");
                }
                return JsonResponse(HttpStatusCode.Created, """{"Id":"cid-999"}""");
            }
            if (req.Method == HttpMethod.Post && path.Contains("/images/create"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"status\":\"Pulling fs layer\"}\n{\"status\":\"Download complete\"}\n", Encoding.UTF8, "application/json"),
                };
            }
            if (req.Method == HttpMethod.Post && path.Contains("/containers/cid-999/start"))
            {
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            if (req.Method == HttpMethod.Get && path.Contains("/containers/cid-999/json"))
            {
                return JsonResponse(HttpStatusCode.OK, """
                {
                  "Id": "cid-999",
                  "Config": { "WorkingDir": "/workspace", "Labels": { "octopus.managed": "true" } },
                  "State": { "Status": "running", "Running": true },
                  "NetworkSettings": {
                    "Ports": {
                      "3000/tcp": [ { "HostIp": "127.0.0.1", "HostPort": "54321" } ]
                    }
                  }
                }
                """);
            }
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var provider = new DockerSandboxProvider(_ => new DockerEngineClient(handler));
        var profile = new SandboxProfile
        {
            Id = "p-docker",
            Name = "Docker",
            ProviderKind = SandboxProviderKind.Docker,
            Image = "node:22-bookworm",
            NetworkPolicy = SandboxNetworkPolicy.Deny,
            ExposedPorts = [3000],
        };
        var spec = new SandboxInstanceSpec(
            InstanceName: "octo-sbx-w-1",
            ProjectId: "proj-1",
            WorkspaceId: "ws-1",
            ProfileId: profile.Id,
            Profile: profile,
            HostWorkingDirectory: "/tmp/ws-1",
            ContainerWorkdir: "/workspace",
            Image: profile.Image,
            Shell: "/bin/bash",
            NetworkPolicy: SandboxNetworkPolicy.Deny,
            GitMountMode: SandboxGitMountMode.HostGitOnly,
            Resources: new SandboxResourceLimits { CpuMilli = 2000, MemoryMb = 2048, PidsLimit = 256 },
            ExposedPorts: [3000],
            Mounts: [new SandboxBindMount("/tmp/ws-1", "/workspace", ReadOnly: false)],
            Environment: new Dictionary<string, string> { ["OCTOPUS_SANDBOX"] = "1" },
            InitCommands: [],
            Labels: new Dictionary<string, string>
            {
                [SandboxLabels.Managed] = SandboxLabels.ManagedValue,
                [SandboxLabels.ProjectId] = "proj-1",
                [SandboxLabels.WorkspaceId] = "ws-1",
            });

        var progress = new List<string>();
        var info = await provider.EnsureInstanceAsync(spec, progress.Add);

        Assert.Equal("cid-999", info.InstanceId);
        Assert.Equal(SandboxInstanceState.Running, info.State);
        var port = Assert.Single(info.PortMappings);
        Assert.Equal(3000, port.ContainerPort);
        Assert.Equal(54321, port.HostPort);
        Assert.Equal("http://127.0.0.1:54321", port.PreviewUrl);
        Assert.Contains(requests, r => r.Method == HttpMethod.Post && r.Path.Contains("/images/create"));

        var createBody = requests.First(r => r.Method == HttpMethod.Post && r.Path.Contains("/containers/create")).Body!;
        using var doc = JsonDocument.Parse(createBody);
        var hostConfig = doc.RootElement.GetProperty("HostConfig");
        Assert.Equal("none", hostConfig.GetProperty("NetworkMode").GetString());
        Assert.Equal("ALL", hostConfig.GetProperty("CapDrop")[0].GetString());
        Assert.Equal("no-new-privileges:true", hostConfig.GetProperty("SecurityOpt")[0].GetString());
        Assert.Equal(256, hostConfig.GetProperty("PidsLimit").GetInt64());
    }

    [Fact]
    public async Task DockerProvider_AttachTerminal_ReadsWritesAndResizes()
    {
        var resized = false;
        var stream = new MemoryStream(Encoding.UTF8.GetBytes("hello from container\r\n"));
        using var handler = new StubHttpMessageHandler((req, _) =>
        {
            var path = req.RequestUri?.PathAndQuery ?? "";
            if (req.Method == HttpMethod.Post && path.Contains("/containers/cid-1/exec"))
            {
                return JsonResponse(HttpStatusCode.Created, """{"Id":"exec-1"}""");
            }
            if (req.Method == HttpMethod.Post && path.Contains("/exec/exec-1/resize"))
            {
                resized = true;
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            if (req.Method == HttpMethod.Get && path.Contains("/exec/exec-1/json"))
            {
                return JsonResponse(HttpStatusCode.OK, """{"Running":false,"ExitCode":0,"Pid":42}""");
            }
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var provider = new DockerSandboxProvider(_ => new DockerEngineClient(
            handler,
            (_, _) => Task.FromResult(new DockerHijackedStream(stream))));

        await using var conn = await provider.AttachTerminalAsync(
            new SandboxProfile { ProviderKind = SandboxProviderKind.Docker },
            "cid-1",
            new SandboxExecSpec(["/bin/bash", "-l"], "/workspace", new Dictionary<string, string>()),
            columns: 120,
            rows: 40);

        Assert.True(resized);
        var chunks = new List<string>();
        await foreach (var chunk in conn.ReadOutputAsync())
        {
            chunks.Add(Encoding.UTF8.GetString(chunk.Span));
        }
        Assert.Contains("hello from container", string.Concat(chunks));
        var exit = await conn.Exited;
        Assert.Equal(0, exit.ExitCode);
    }

    [Fact]
    public async Task OpenSandboxProvider_ProvisionsWithApiKeyAndPreviewUrl()
    {
        string? seenApiKey = null;
        string? createBody = null;
        using var handler = new StubHttpMessageHandler((req, body) =>
        {
            if (req.Headers.TryGetValues("OPEN-SANDBOX-API-KEY", out var vals))
            {
                seenApiKey = vals.FirstOrDefault();
            }
            var path = req.RequestUri?.AbsolutePath ?? "";
            if (req.Method == HttpMethod.Post && path == "/v1/sandboxes")
            {
                createBody = body;
                return JsonResponse(HttpStatusCode.Created, """{"id":"sbx-cloud-1","status":{"state":"Running"}}""");
            }
            if (req.Method == HttpMethod.Get && path == "/v1/sandboxes/sbx-cloud-1/endpoints/3000")
            {
                return JsonResponse(HttpStatusCode.OK, """{"url":"https://3000-sbx-cloud-1.preview.example.com"}""");
            }
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var provider = new OpenSandboxProvider(handler);
        var profile = new SandboxProfile
        {
            Id = "p-osb",
            Name = "Self-hosted OpenSandbox",
            ProviderKind = SandboxProviderKind.OpenSandbox,
            Endpoint = "https://osb.example.com",
            HasSecret = true,
            ExposedPorts = [3000],
        };
        var spec = new SandboxInstanceSpec(
            InstanceName: "octo-sbx-w-2",
            ProjectId: "proj-1",
            WorkspaceId: "ws-2",
            ProfileId: profile.Id,
            Profile: profile,
            HostWorkingDirectory: "/tmp/ws-2",
            ContainerWorkdir: "/workspace",
            Image: "node:22-bookworm",
            Shell: "/bin/bash",
            NetworkPolicy: SandboxNetworkPolicy.Allow,
            GitMountMode: SandboxGitMountMode.HostGitOnly,
            Resources: new SandboxResourceLimits { CpuMilli = 2000, MemoryMb = 4096 },
            ExposedPorts: [3000],
            Mounts: [],
            Environment: new Dictionary<string, string>(),
            InitCommands: [],
            Labels: new Dictionary<string, string> { [SandboxLabels.Managed] = SandboxLabels.ManagedValue },
            ApiKey: "secret-key-123");

        var info = await provider.EnsureInstanceAsync(spec);

        Assert.Equal("sbx-cloud-1", info.InstanceId);
        Assert.Equal("secret-key-123", seenApiKey);
        Assert.NotNull(createBody);
        Assert.Contains("\"node:22-bookworm\"", createBody);
        var mapping = Assert.Single(info.PortMappings);
        Assert.Equal("https://3000-sbx-cloud-1.preview.example.com", mapping.PreviewUrl);
    }

    [Fact]
    public async Task OctopusCloudProvider_ExplicitlyDisablesPerWorktreeSandboxes()
    {
        var provider = new OctopusCloudSandboxProvider();
        Assert.False(provider.Capabilities.SupportsPerWorktreeSandbox);
        Assert.True(new PodmanSandboxProvider().Capabilities.SupportsPerWorktreeSandbox);
        Assert.True(new RemoteDockerSandboxProvider().Capabilities.SupportsPerWorktreeSandbox);

        var spec = new SandboxInstanceSpec(
            "octo-cloud", "p", "w", "prof",
            new SandboxProfile { ProviderKind = SandboxProviderKind.OctopusCloud },
            "/tmp/p", "/workspace", "img", "/bin/bash",
            SandboxNetworkPolicy.Allow, SandboxGitMountMode.HostGitOnly,
            new SandboxResourceLimits(), [], [], new Dictionary<string, string>(), [], new Dictionary<string, string>());

        await Assert.ThrowsAsync<NotSupportedException>(() => provider.EnsureInstanceAsync(spec));
    }

    [Fact]
    public async Task DockerAndOpenSandboxProviders_ReadAndDecodeLogs()
    {
        // Build Docker multiplexed log frame: stdout(1) + "hello\n", stderr(2) + "warn\n".
        var line1 = Encoding.UTF8.GetBytes("hello\n");
        var line2 = Encoding.UTF8.GetBytes("warn\n");
        var mux = new byte[8 + line1.Length + 8 + line2.Length];
        mux[0] = 1;
        mux[7] = (byte)line1.Length;
        Buffer.BlockCopy(line1, 0, mux, 8, line1.Length);
        var off = 8 + line1.Length;
        mux[off] = 2;
        mux[off + 7] = (byte)line2.Length;
        Buffer.BlockCopy(line2, 0, mux, off + 8, line2.Length);

        using var dockerHandler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri?.PathAndQuery.Contains("/containers/cid-log/logs") == true)
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(mux) };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var docker = new DockerSandboxProvider(_ => new DockerEngineClient(dockerHandler));
        var dockerLogs = await docker.GetLogsAsync(new SandboxProfile { ProviderKind = SandboxProviderKind.Docker }, "cid-log");
        Assert.Equal("hello\nwarn\n", dockerLogs);

        using var osbHandler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri?.AbsolutePath == "/v1/sandboxes/sbx-1/logs")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("cloud sandbox ready\n", Encoding.UTF8) };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var osb = new OpenSandboxProvider(osbHandler);
        var osbLogs = await osb.GetLogsAsync(
            new SandboxProfile { ProviderKind = SandboxProviderKind.OpenSandbox, Endpoint = "https://osb.example.com" },
            "sbx-1");
        Assert.Equal("cloud sandbox ready\n", osbLogs);
    }

    [Fact]
    public async Task OpenSandboxProvider_SupportsControlPlaneDualProtocol_WithPoolAndPreview()
    {
        var calledPaths = new List<string>();
        string? createBody = null;
        using var handler = new StubHttpMessageHandler((req, body) =>
        {
            var path = req.RequestUri?.AbsolutePath ?? "";
            calledPaths.Add($"{req.Method} {path}");
            if (req.Method == HttpMethod.Post && path == "/api/v1/instances")
            {
                createBody = body;
                return JsonResponse(HttpStatusCode.Created, """{"id":"inst-cp-1","state":"Running"}""");
            }
            if (req.Method == HttpMethod.Get && path == "/api/v1/instances/inst-cp-1/previews/5173")
            {
                return JsonResponse(HttpStatusCode.OK, """{"url":"https://5173-inst-cp-1.cloud.example.com"}""");
            }
            if (req.Method == HttpMethod.Post && path == "/api/v1/instances/inst-cp-1/stop")
            {
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            if (req.Method == HttpMethod.Delete && path == "/api/v1/instances/inst-cp-1")
            {
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var provider = new OpenSandboxProvider(handler);
        var profile = new SandboxProfile
        {
            Id = "p-cp",
            Name = "OpenSandbox ControlPlane",
            ProviderKind = SandboxProviderKind.OpenSandbox,
            Endpoint = "https://cp.example.com",
            CloudPool = "dev-pool",
            ExposedPorts = [5173],
        };
        var spec = new SandboxInstanceSpec(
            InstanceName: "octo-sbx-w-cp",
            ProjectId: "proj-1",
            WorkspaceId: "ws-cp",
            ProfileId: profile.Id,
            Profile: profile,
            HostWorkingDirectory: "/tmp/ws-cp",
            ContainerWorkdir: "/workspace",
            Image: "ghcr.io/aidotnet/octopus-sandbox:latest",
            Shell: "/bin/bash",
            NetworkPolicy: SandboxNetworkPolicy.EgressOnly,
            GitMountMode: SandboxGitMountMode.HostGitOnly,
            Resources: new SandboxResourceLimits { CpuMilli = 2000, MemoryMb = 4096, PidsLimit = 512 },
            ExposedPorts: [5173],
            Mounts: [],
            Environment: new Dictionary<string, string>(),
            InitCommands: [],
            Labels: new Dictionary<string, string> { [SandboxLabels.Managed] = SandboxLabels.ManagedValue },
            ApiKey: "cp-key");

        var info = await provider.EnsureInstanceAsync(spec);
        Assert.Equal("inst-cp-1", info.InstanceId);
        Assert.Equal(SandboxInstanceState.Running, info.State);
        Assert.Contains("\"pool\":\"dev-pool\"", createBody);
        Assert.Equal("https://5173-inst-cp-1.cloud.example.com", Assert.Single(info.PortMappings).PreviewUrl);

        await provider.StopInstanceAsync(profile, "inst-cp-1", "cp-key");
        await provider.DestroyInstanceAsync(profile, "inst-cp-1", "cp-key");
        Assert.Contains("POST /api/v1/instances/inst-cp-1/stop", calledPaths);
        Assert.Contains("DELETE /api/v1/instances/inst-cp-1", calledPaths);
    }

    [Fact]
    public async Task OpenSandboxProvider_ExecutesInitCommands_AndDockerShadowsDotGitUnderHostGitOnly()
    {
        var executedCommands = new List<string>();
        using var handler = new StubHttpMessageHandler((req, body) =>
        {
            var path = req.RequestUri?.AbsolutePath ?? "";
            if (req.Method == HttpMethod.Post && path == "/v1/sandboxes")
            {
                return JsonResponse(HttpStatusCode.Created, """{"id":"sbx-init-1","status":{"state":"Running"}}""");
            }
            if (req.Method == HttpMethod.Post && path == "/v1/sandboxes/sbx-init-1/exec")
            {
                executedCommands.Add(body ?? "");
                return JsonResponse(HttpStatusCode.OK, """{"exitCode":0,"stdOut":"ok"}""");
            }
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var osb = new OpenSandboxProvider(handler);
        var profile = new SandboxProfile
        {
            Id = "p-osb",
            Name = "OSB",
            ProviderKind = SandboxProviderKind.OpenSandbox,
            Endpoint = "https://osb.example.com",
        };
        var spec = new SandboxInstanceSpec(
            "octo-init", "p1", "w1", "p-osb", profile, "/tmp/w1", "/workspace", "img", "/bin/bash",
            SandboxNetworkPolicy.Allow, SandboxGitMountMode.HostGitOnly, new SandboxResourceLimits(), [], [],
            new Dictionary<string, string>(), ["git clone https://example.com/repo.git /workspace", "npm ci"],
            new Dictionary<string, string>());

        await osb.EnsureInstanceAsync(spec);
        Assert.Equal(2, executedCommands.Count);
        Assert.Contains("git clone", executedCommands[0]);
        Assert.Contains("npm ci", executedCommands[1]);

        // Verify Docker shadows /workspace/.git with a read-only tmpfs when HostGitOnly is used on a regular repo.
        var repoDir = Path.Combine(Path.GetTempPath(), "octopus-hostgit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(repoDir, ".git"));
        try
        {
            var dockerSpec = spec with
            {
                HostWorkingDirectory = repoDir,
                Profile = new SandboxProfile { ProviderKind = SandboxProviderKind.Docker },
                GitMountMode = SandboxGitMountMode.HostGitOnly,
            };
            var payload = DockerSandboxProvider.BuildCreatePayload(dockerSpec);
            Assert.NotNull(payload.HostConfig?.Tmpfs);
            Assert.True(payload.HostConfig!.Tmpfs!.TryGetValue("/workspace/.git", out var opts));
            Assert.Contains("ro", opts);
        }
        finally
        {
            Directory.Delete(repoDir, recursive: true);
        }
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode code, string json) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is not null
                ? await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)
                : null;
            return responder(request, body);
        }
    }
}
