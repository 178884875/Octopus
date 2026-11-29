using System.Text;
using Octopus.App.Common;
using Octopus.App.Dialogs;
using Octopus.App.Services;
using Octopus.App.Services.Sandboxes;
using Octopus.Core.Projects;
using Octopus.Core.Sandboxes;
using Octopus.Platform;
using Octopus.Sandbox;
using Octopus.Storage;
using Octopus.Terminal;
using Xunit;

namespace Octopus.App.Tests;

public sealed class SandboxUiViewModelTests
{
    [Fact]
    public void ProjectSandboxViewModel_EnablesPerWorktreeForDocker_BlocksForOctopusCloud()
    {
        var store = new InMemorySandboxStore(new SandboxesDocument
        {
            DefaultProfileId = "docker-1",
            Profiles =
            [
                new SandboxProfile { Id = "docker-1", Name = "Docker", ProviderKind = SandboxProviderKind.Docker },
                new SandboxProfile { Id = "cloud-1", Name = "Octopus Cloud", ProviderKind = SandboxProviderKind.OctopusCloud },
            ],
        });

        var localProject = new Project { Id = "p1", Name = "Local", Path = "/tmp/local" };
        var vm = new ProjectSandboxViewModel(localProject, store)
        {
            Enabled = true,
            SelectedProfileId = "docker-1",
            SelectedWorktreeMode = SandboxWorktreeMode.PerWorktree,
        };

        Assert.True(vm.CanConfigureLocalSandbox);
        Assert.True(vm.CanChoosePerWorktree);
        Assert.False(vm.ShowCloudWarning);

        var dockerConfig = vm.BuildConfig();
        Assert.NotNull(dockerConfig);
        Assert.True(dockerConfig.Enabled);
        Assert.Equal("docker-1", dockerConfig.ProfileId);
        Assert.Equal(SandboxWorktreeMode.PerWorktree, dockerConfig.WorktreeMode);

        // Switching to Octopus Cloud disables per-worktree isolation and shows the cloud guardrail notice.
        vm.SelectedProfileId = "cloud-1";
        Assert.False(vm.CanChoosePerWorktree);
        Assert.True(vm.ShowCloudWarning);
        var cloudConfig = vm.BuildConfig();
        Assert.NotNull(cloudConfig);
        Assert.Equal(SandboxWorktreeMode.SharedByProject, cloudConfig.WorktreeMode);
    }

    [Fact]
    public void ProjectSandboxViewModel_DisablesLocalSandboxForRemoteCloudProject()
    {
        var store = new InMemorySandboxStore(new SandboxesDocument
        {
            Profiles = [new SandboxProfile { Id = "docker-1", Name = "Docker", ProviderKind = SandboxProviderKind.Docker }],
        });

        var cloudProject = new Project
        {
            Id = "p-cloud",
            Name = "Cloud",
            Path = "/home/octo/app",
            RemoteHost = "cloud-device-1",
            RemoteId = "remote-1",
        };
        var vm = new ProjectSandboxViewModel(cloudProject, store);

        Assert.True(vm.IsCloudOrRemoteProject);
        Assert.False(vm.CanConfigureLocalSandbox);
        Assert.True(vm.ShowCloudWarning);
        Assert.False(vm.CanChoosePerWorktree);
    }

    [Fact]
    public void ProjectSandboxViewModel_ImportsDevContainerJson()
    {
        var dir = Path.Combine(Path.GetTempPath(), "octopus-dc-vm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, ".devcontainer"));
        File.WriteAllText(
            Path.Combine(dir, ".devcontainer", "devcontainer.json"),
            """{"image":"python:3.12-bookworm","forwardPorts":[8000,5173]}""");

        try
        {
            var store = new InMemorySandboxStore(new SandboxesDocument
            {
                DefaultProfileId = "docker-1",
                Profiles = [new SandboxProfile { Id = "docker-1", Name = "Docker", ProviderKind = SandboxProviderKind.Docker }],
            });
            var project = new Project { Id = "p1", Name = "PyApp", Path = dir };
            var vm = new ProjectSandboxViewModel(project, store);

            Assert.True(vm.HasDevContainer);
            vm.ImportDevContainerCommand.Execute(null);

            Assert.True(vm.Enabled);
            Assert.Equal("python:3.12-bookworm", vm.ImageOverride);
            var cfg = vm.BuildConfig();
            Assert.NotNull(cfg);
            Assert.Equal("python:3.12-bookworm", cfg.ImageOverride);
            Assert.Equal([5173, 8000], cfg.ExtraExposedPorts);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task SandboxLifecycleCoordinator_SweepsIdleEphemeralAndReusableSandboxes()
    {
        var provider = new RecordingSandboxProvider();
        var sandboxStore = new InMemorySandboxStore(new SandboxesDocument
        {
            DefaultProfileId = "ephemeral",
            Profiles =
            [
                new SandboxProfile
                {
                    Id = "ephemeral",
                    Name = "Ephemeral Docker",
                    ProviderKind = SandboxProviderKind.Docker,
                    LifecyclePolicy = SandboxLifecyclePolicy.Ephemeral,
                    Resources = new SandboxResourceLimits { IdleStopMinutes = 10 },
                },
                new SandboxProfile
                {
                    Id = "reusable",
                    Name = "Reusable Docker",
                    ProviderKind = SandboxProviderKind.Docker,
                    LifecyclePolicy = SandboxLifecyclePolicy.Reusable,
                    Resources = new SandboxResourceLimits { IdleStopMinutes = 10 },
                },
            ],
        });

        var now = DateTimeOffset.UtcNow;
        var wsEphemeral = new ProjectWorkspace
        {
            Id = "ws-eph",
            Branch = "feat/eph",
            Path = "/tmp/ws-eph",
            Sandbox = new WorkspaceSandboxBinding
            {
                ProfileIdOverride = "ephemeral",
                ProviderKind = SandboxProviderKind.Docker,
                InstanceId = "ctr-eph",
                State = SandboxInstanceState.Running,
                LastActiveAt = now.AddMinutes(-20),
            },
        };
        var wsReusable = new ProjectWorkspace
        {
            Id = "ws-reuse",
            Branch = "feat/reuse",
            Path = "/tmp/ws-reuse",
            Sandbox = new WorkspaceSandboxBinding
            {
                ProfileIdOverride = "reusable",
                ProviderKind = SandboxProviderKind.Docker,
                InstanceId = "ctr-reuse",
                State = SandboxInstanceState.Running,
                LastActiveAt = now.AddMinutes(-20),
            },
        };
        var project = new Project
        {
            Id = "proj-1",
            Name = "demo",
            Path = "/tmp/demo",
            Sandbox = new ProjectSandboxConfig
            {
                Enabled = true,
                ProfileId = "ephemeral",
                WorktreeMode = SandboxWorktreeMode.PerWorktree,
            },
            Workspaces = [wsEphemeral, wsReusable],
        };

        var projectService = new ProjectService(
            new InMemoryProjectStore(new ProjectsDocument { Projects = [project] }),
            new PathComparer(false));
        await projectService.LoadAsync();
        using var manager = new SandboxManager(sandboxStore, new MemorySecretStore(), [provider]);
        using var coordinator = new SandboxLifecycleCoordinator(projectService, manager);

        await coordinator.SweepIdleOnceAsync(TestContext.Current.CancellationToken);

        Assert.Contains("ctr-eph", provider.DestroyedIds);
        Assert.Contains("ctr-reuse", provider.StoppedIds);
        Assert.DoesNotContain("ctr-reuse", provider.DestroyedIds);
    }

    [Fact]
    public async Task SandboxAcpTransport_FramesJsonRpcOverStdio_AndCapturesStderr()
    {
        var stdio = new FakeStdioConnection(
            stdoutChunks: ["{\"jsonrpc\":\"2.0\",\"id\":1,", "\"result\":{\"ok\":true}}\n"],
            stderrChunks: ["adapter initialized\n"]);
        var stderr = new StringBuilder();
        await using var transport = new SandboxAcpTransport(stdio, chunk => stderr.Append(chunk));

        await transport.SendAsync("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\"}", TestContext.Current.CancellationToken);

        var receivedIds = new List<int>();
        await transport.RunReceiveLoopAsync(
            doc =>
            {
                using (doc)
                {
                    receivedIds.Add(doc.RootElement.GetProperty("id").GetInt32());
                }
            },
            _ => { },
            _ => { },
            TestContext.Current.CancellationToken);

        Assert.Equal([1], receivedIds);
        Assert.Equal("adapter initialized\n", stderr.ToString());
        Assert.Equal("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\"}\n", Encoding.UTF8.GetString(stdio.WrittenStdin));
    }

    [Fact]
    public void SandboxAcpSession_ResolvesContainerExecutable_AndFiltersHostPaths()
    {
        Assert.Equal("claude-agent-acp", SandboxAcpSession.ResolveContainerExecutableName("/Users/dev/.local/bin/claude-agent-acp"));
        Assert.Equal("codex-acp", SandboxAcpSession.ResolveContainerExecutableName(@"C:\Users\dev\AppData\Roaming\npm\codex-acp.cmd"));

        var filtered = SandboxAcpSession.FilterPlanEnvironment(new Dictionary<string, string>
        {
            ["PATH"] = "/Users/dev/.local/bin:/usr/bin",
            ["HOME"] = "/Users/dev",
            ["SSH_AUTH_SOCK"] = "/tmp/ssh-agent.sock",
            ["ANTHROPIC_API_KEY"] = "sk-ant-test",
            ["CUSTOM_AGENT_FLAG"] = "enabled",
        });

        Assert.False(filtered.ContainsKey("PATH"));
        Assert.False(filtered.ContainsKey("HOME"));
        Assert.False(filtered.ContainsKey("SSH_AUTH_SOCK"));
        Assert.Equal("sk-ant-test", filtered["ANTHROPIC_API_KEY"]);
        Assert.Equal("enabled", filtered["CUSTOM_AGENT_FLAG"]);
    }

    private sealed class FakeStdioConnection(string[] stdoutChunks, string[] stderrChunks) : ISandboxStdioConnection
    {
        private readonly MemoryStream _stdin = new();
        public byte[] WrittenStdin => _stdin.ToArray();

        public Task WriteStdinAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
        {
            _stdin.Write(data.Span);
            return Task.CompletedTask;
        }

        public Task ReadLoopAsync(Action<ReadOnlyMemory<byte>> onStdout, Action<ReadOnlyMemory<byte>> onStderr, CancellationToken cancellationToken = default)
        {
            foreach (var chunk in stderrChunks)
            {
                onStderr(Encoding.UTF8.GetBytes(chunk));
            }
            foreach (var chunk in stdoutChunks)
            {
                onStdout(Encoding.UTF8.GetBytes(chunk));
            }
            return Task.CompletedTask;
        }

        public Task<int?> WaitForExitAsync(CancellationToken cancellationToken = default) => Task.FromResult<int?>(0);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class RecordingSandboxProvider : ISandboxProvider
    {
        public List<string> StoppedIds { get; } = [];
        public List<string> DestroyedIds { get; } = [];

        public SandboxProviderKind Kind => SandboxProviderKind.Docker;
        public SandboxProviderCapabilities Capabilities => SandboxProviderCapabilities.For(Kind);

        public Task<SandboxDetectionResult> DetectAsync(string? endpointOverride = null, string? apiKey = null, string? sshHost = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SandboxDetectionResult(Kind, true));

        public Task<SandboxInstanceInfo> EnsureInstanceAsync(SandboxInstanceSpec spec, Action<string>? onProgress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SandboxInstanceInfo(spec.InstanceName, Kind, SandboxInstanceState.Running, [], spec.ContainerWorkdir));

        public Task<SandboxInstanceInfo?> InspectInstanceAsync(SandboxProfile profile, string instanceId, string? apiKey = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<SandboxInstanceInfo?>(null);

        public Task StopInstanceAsync(SandboxProfile profile, string instanceId, string? apiKey = null, CancellationToken cancellationToken = default)
        {
            StoppedIds.Add(instanceId);
            return Task.CompletedTask;
        }

        public Task DestroyInstanceAsync(SandboxProfile profile, string instanceId, string? apiKey = null, CancellationToken cancellationToken = default)
        {
            DestroyedIds.Add(instanceId);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<SandboxInstanceInfo>> ListManagedInstancesAsync(SandboxProfile profile, string? apiKey = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SandboxInstanceInfo>>([]);

        public Task<ITerminalConnection> AttachTerminalAsync(SandboxProfile profile, string instanceId, SandboxExecSpec exec, int columns, int rows, string? apiKey = null, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();
    }
}
