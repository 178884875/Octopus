using Octopus.Core.Projects;
using Octopus.Core.Sandboxes;
using Octopus.Platform;
using Octopus.Sandbox.Providers.Cloud;
using Octopus.Storage;
using Octopus.Terminal;
using Xunit;

namespace Octopus.Sandbox.Tests;

public sealed class SandboxManagerTests
{
    [Fact]
    public async Task EnsureRunningAsync_CreatesDistinctSandboxPerWorktree_AndDestroysOnRemoval()
    {
        var fakeDocker = new FakeSandboxProvider(SandboxProviderKind.Docker);
        var store = new InMemorySandboxStore(new SandboxesDocument
        {
            DefaultProfileId = "docker-default",
            Profiles =
            [
                new SandboxProfile
                {
                    Id = "docker-default",
                    Name = "Docker",
                    ProviderKind = SandboxProviderKind.Docker,
                    ExposedPorts = [3000],
                },
                new SandboxProfile
                {
                    Id = "docker-offline",
                    Name = "Docker Offline",
                    ProviderKind = SandboxProviderKind.Docker,
                    NetworkPolicy = SandboxNetworkPolicy.Deny,
                },
            ],
        });

        var tempRoot = Path.Combine(Path.GetTempPath(), "octopus-sbx-mgr-" + Guid.NewGuid().ToString("N"));
        var ws1Path = Path.Combine(tempRoot, "ws-1");
        var ws2Path = Path.Combine(tempRoot, "ws-2");
        Directory.CreateDirectory(ws1Path);
        Directory.CreateDirectory(ws2Path);

        try
        {
            using var manager = new SandboxManager(
                store,
                new MemorySecretStore(),
                [fakeDocker, new OctopusCloudSandboxProvider()],
                homeDirectoryOverride: Path.Combine(tempRoot, "home"));

            var ws1 = new ProjectWorkspace { Id = "ws-1", Branch = "feat/a", Path = ws1Path };
            var ws2 = new ProjectWorkspace
            {
                Id = "ws-2",
                Branch = "feat/b",
                Path = ws2Path,
                Sandbox = new WorkspaceSandboxBinding { ProfileIdOverride = "docker-offline" },
            };
            var project = new Project
            {
                Id = "proj-1",
                Name = "demo",
                Path = tempRoot,
                Sandbox = new ProjectSandboxConfig
                {
                    Enabled = true,
                    ProfileId = "docker-default",
                    WorktreeMode = SandboxWorktreeMode.PerWorktree,
                },
                Workspaces = [ws1, ws2],
            };

            var res1 = await manager.EnsureRunningAsync(project, ws1);
            var res2 = await manager.EnsureRunningAsync(project, ws2);

            Assert.True(res1.Succeeded);
            Assert.True(res2.Succeeded);
            Assert.NotEqual(res1.Instance!.InstanceId, res2.Instance!.InstanceId);
            Assert.Equal(res1.Instance.InstanceId, ws1.Sandbox?.InstanceId);
            Assert.Equal(res2.Instance.InstanceId, ws2.Sandbox?.InstanceId);
            Assert.Equal(SandboxNetworkPolicy.Allow, fakeDocker.LastSpecs[ws1.Id].NetworkPolicy);
            Assert.Equal(SandboxNetworkPolicy.Deny, fakeDocker.LastSpecs[ws2.Id].NetworkPolicy);

            // Removing worktree 1 destroys only worktree 1's sandbox.
            await manager.DestroyWorkspaceSandboxAsync(project, ws1);
            Assert.Contains(res1.Instance.InstanceId, fakeDocker.DestroyedIds);
            Assert.DoesNotContain(res2.Instance.InstanceId, fakeDocker.DestroyedIds);
            Assert.Null(ws1.Sandbox?.InstanceId);
            Assert.Equal(SandboxInstanceState.NotCreated, ws1.Sandbox?.State);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task EnsureRunningAsync_BlocksPerWorktreeOnOctopusCloudAndRemoteProjects()
    {
        var cloudProvider = new OctopusCloudSandboxProvider();
        var store = new InMemorySandboxStore(new SandboxesDocument
        {
            DefaultProfileId = "cloud",
            Profiles =
            [
                new SandboxProfile { Id = "cloud", Name = "Octopus Cloud", ProviderKind = SandboxProviderKind.OctopusCloud },
            ],
        });

        using var manager = new SandboxManager(store, new MemorySecretStore(), [cloudProvider]);
        var ws = new ProjectWorkspace { Id = "ws-1", Branch = "feat/a", Path = "/tmp/ws-1" };
        var project = new Project
        {
            Id = "proj-1",
            Name = "demo",
            Path = "/tmp/demo",
            Sandbox = new ProjectSandboxConfig
            {
                Enabled = true,
                ProfileId = "cloud",
                WorktreeMode = SandboxWorktreeMode.PerWorktree,
            },
            Workspaces = [ws],
        };

        Assert.False(manager.SupportsPerWorktree(project, store.Current.Profiles[0]));
        Assert.False(manager.IsSandboxed(project, ws));

        var result = await manager.EnsureRunningAsync(project, ws);
        Assert.False(result.Succeeded);
        Assert.True(result.UnsupportedByProvider);
    }

    [Fact]
    public async Task ReconcileOrphansAsync_RemovesOnlyOrphanedInstances()
    {
        var fakeDocker = new FakeSandboxProvider(SandboxProviderKind.Docker);
        fakeDocker.ManagedInstances.AddRange([
            new SandboxInstanceInfo("ctr-live", SandboxProviderKind.Docker, SandboxInstanceState.Running, [], "/workspace",
                new Dictionary<string, string>
                {
                    [SandboxLabels.Managed] = SandboxLabels.ManagedValue,
                    [SandboxLabels.ProjectId] = "proj-1",
                    [SandboxLabels.WorkspaceId] = "ws-live",
                }),
            new SandboxInstanceInfo("ctr-orphan-ws", SandboxProviderKind.Docker, SandboxInstanceState.Stopped, [], "/workspace",
                new Dictionary<string, string>
                {
                    [SandboxLabels.Managed] = SandboxLabels.ManagedValue,
                    [SandboxLabels.ProjectId] = "proj-1",
                    [SandboxLabels.WorkspaceId] = "ws-deleted",
                }),
            new SandboxInstanceInfo("ctr-orphan-proj", SandboxProviderKind.Docker, SandboxInstanceState.Stopped, [], "/workspace",
                new Dictionary<string, string>
                {
                    [SandboxLabels.Managed] = SandboxLabels.ManagedValue,
                    [SandboxLabels.ProjectId] = "proj-deleted",
                }),
        ]);

        var store = new InMemorySandboxStore(new SandboxesDocument
        {
            Profiles = [new SandboxProfile { Id = "p1", Name = "Docker", ProviderKind = SandboxProviderKind.Docker }],
        });
        using var manager = new SandboxManager(store, new MemorySecretStore(), [fakeDocker]);

        var liveProject = new Project
        {
            Id = "proj-1",
            Name = "demo",
            Path = "/tmp/demo",
            Workspaces = [new ProjectWorkspace { Id = "ws-live", Path = "/tmp/ws-live" }],
        };

        var removed = await manager.ReconcileOrphansAsync([liveProject]);
        Assert.Equal(2, removed);
        Assert.DoesNotContain("ctr-live", fakeDocker.DestroyedIds);
        Assert.Contains("ctr-orphan-ws", fakeDocker.DestroyedIds);
        Assert.Contains("ctr-orphan-proj", fakeDocker.DestroyedIds);
    }

    [Fact]
    public async Task EnsureRunningAsync_TracksSharedStateAndPortMappingsForSharedByProjectMode()
    {
        var fakeDocker = new FakeSandboxProvider(SandboxProviderKind.Docker);
        var store = new InMemorySandboxStore(new SandboxesDocument
        {
            DefaultProfileId = "docker-default",
            Profiles = [new SandboxProfile { Id = "docker-default", Name = "Docker", ProviderKind = SandboxProviderKind.Docker, ExposedPorts = [3000] }],
        });
        var tempRoot = Path.Combine(Path.GetTempPath(), "octopus-sbx-shared-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            using var manager = new SandboxManager(store, new MemorySecretStore(), [fakeDocker], homeDirectoryOverride: Path.Combine(tempRoot, "home"));
            var project = new Project
            {
                Id = "proj-shared",
                Name = "shared",
                Path = tempRoot,
                Sandbox = new ProjectSandboxConfig
                {
                    Enabled = true,
                    ProfileId = "docker-default",
                    WorktreeMode = SandboxWorktreeMode.SharedByProject,
                },
            };

            var res = await manager.EnsureRunningAsync(project, null);
            Assert.True(res.Succeeded);
            Assert.Equal(SandboxInstanceState.Running, project.Sandbox.SharedState);
            Assert.Single(project.Sandbox.SharedPortMappings);

            await manager.StopAsync(project, null);
            Assert.Equal(SandboxInstanceState.Stopped, project.Sandbox.SharedState);
            Assert.Empty(project.Sandbox.SharedPortMappings);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    private sealed class FakeSandboxProvider(SandboxProviderKind kind) : ISandboxProvider
    {
        private int _seq;
        public Dictionary<string, SandboxInstanceSpec> LastSpecs { get; } = [];
        public List<string> DestroyedIds { get; } = [];
        public List<SandboxInstanceInfo> ManagedInstances { get; } = [];

        public SandboxProviderKind Kind { get; } = kind;
        public SandboxProviderCapabilities Capabilities => SandboxProviderCapabilities.For(Kind);

        public Task<SandboxDetectionResult> DetectAsync(string? endpointOverride = null, string? apiKey = null, string? sshHost = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SandboxDetectionResult(Kind, true, "1.0"));

        public Task<SandboxInstanceInfo> EnsureInstanceAsync(SandboxInstanceSpec spec, Action<string>? onProgress = null, CancellationToken cancellationToken = default)
        {
            var id = spec.ExistingInstanceId ?? $"fake-{Interlocked.Increment(ref _seq)}";
            LastSpecs[spec.WorkspaceId ?? spec.ProjectId] = spec;
            return Task.FromResult(new SandboxInstanceInfo(
                id,
                Kind,
                SandboxInstanceState.Running,
                [new SandboxPortMapping { ContainerPort = 3000, HostPort = 50000 + _seq, PreviewUrl = $"http://127.0.0.1:{50000 + _seq}" }],
                spec.ContainerWorkdir,
                spec.Labels));
        }

        public Task<SandboxInstanceInfo?> InspectInstanceAsync(SandboxProfile profile, string instanceId, string? apiKey = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<SandboxInstanceInfo?>(null);

        public Task StopInstanceAsync(SandboxProfile profile, string instanceId, string? apiKey = null, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task DestroyInstanceAsync(SandboxProfile profile, string instanceId, string? apiKey = null, CancellationToken cancellationToken = default)
        {
            DestroyedIds.Add(instanceId);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<SandboxInstanceInfo>> ListManagedInstancesAsync(SandboxProfile profile, string? apiKey = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SandboxInstanceInfo>>(ManagedInstances);

        public Task<ITerminalConnection> AttachTerminalAsync(SandboxProfile profile, string instanceId, SandboxExecSpec exec, int columns, int rows, string? apiKey = null, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();
    }
}
