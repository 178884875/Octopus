using System.Text.Json;
using Octopus.Core.Projects;
using Octopus.Core.Sandboxes;
using Octopus.Platform;
using Octopus.Storage;
using Xunit;

namespace Octopus.Sandbox.Tests;

public sealed class SandboxStorageAndModelTests
{
    [Fact]
    public void SandboxesDocument_RoundTripsThroughSourceGeneratedContext()
    {
        var doc = new SandboxesDocument
        {
            DefaultProfileId = "docker-dev",
            Profiles =
            [
                new SandboxProfile
                {
                    Id = "docker-dev",
                    Name = "Local Docker",
                    ProviderKind = SandboxProviderKind.Docker,
                    Image = "node:22-bookworm",
                    NetworkPolicy = SandboxNetworkPolicy.EgressOnly,
                    LifecyclePolicy = SandboxLifecyclePolicy.Ephemeral,
                    ExposedPorts = [3000, 5173],
                    EnvAllowlist = ["HTTP_PROXY"],
                    MountPolicy = new SandboxMountPolicy { GitMountMode = SandboxGitMountMode.HostGitOnly },
                },
                new SandboxProfile
                {
                    Id = "cloud-osb",
                    Name = "Self-hosted OpenSandbox",
                    ProviderKind = SandboxProviderKind.OpenSandbox,
                    Endpoint = "https://sandbox.example.com",
                    HasSecret = true,
                },
            ],
        };

        var json = JsonSerializer.Serialize(doc, OctopusJsonContext.FileTypeInfo<SandboxesDocument>());
        var roundTripped = JsonSerializer.Deserialize(json, OctopusJsonContext.FileTypeInfo<SandboxesDocument>());

        Assert.NotNull(roundTripped);
        Assert.Equal("docker-dev", roundTripped.DefaultProfileId);
        Assert.Equal(2, roundTripped.Profiles.Count);
        Assert.Equal(SandboxProviderKind.Docker, roundTripped.Profiles[0].ProviderKind);
        Assert.Equal(SandboxNetworkPolicy.EgressOnly, roundTripped.Profiles[0].NetworkPolicy);
        Assert.Equal(SandboxGitMountMode.HostGitOnly, roundTripped.Profiles[0].MountPolicy.GitMountMode);
        Assert.Equal([3000, 5173], roundTripped.Profiles[0].ExposedPorts);
        Assert.Equal(SandboxProviderKind.OpenSandbox, roundTripped.Profiles[1].ProviderKind);
        Assert.True(roundTripped.Profiles[1].HasSecret);
    }

    [Fact]
    public void ProjectsDocument_PreservesProjectAndWorkspaceSandboxConfig()
    {
        var project = new Project
        {
            Id = "proj-1",
            Name = "demo",
            Path = "/tmp/demo",
            Sandbox = new ProjectSandboxConfig
            {
                Enabled = true,
                ProfileId = "docker-dev",
                WorktreeMode = SandboxWorktreeMode.PerWorktree,
                ExtraExposedPorts = [8080],
            },
            Workspaces =
            [
                new ProjectWorkspace
                {
                    Id = "ws-1",
                    Branch = "feat/sandbox",
                    Path = "/tmp/ws-1",
                    Sandbox = new WorkspaceSandboxBinding
                    {
                        ProfileIdOverride = "docker-offline",
                        NetworkPolicyOverride = SandboxNetworkPolicy.Deny,
                        ProviderKind = SandboxProviderKind.Docker,
                        InstanceId = "ctr-123",
                        State = SandboxInstanceState.Running,
                        PortMappings = [new SandboxPortMapping { ContainerPort = 3000, HostPort = 49152, PreviewUrl = "http://127.0.0.1:49152" }],
                    },
                },
            ],
        };

        var doc = new ProjectsDocument { Projects = [project] };
        var json = JsonSerializer.Serialize(doc, OctopusJsonContext.FileTypeInfo<ProjectsDocument>());
        var loaded = JsonSerializer.Deserialize(json, OctopusJsonContext.FileTypeInfo<ProjectsDocument>());

        Assert.NotNull(loaded);
        var loadedProj = Assert.Single(loaded.Projects);
        Assert.NotNull(loadedProj.Sandbox);
        Assert.True(loadedProj.Sandbox.Enabled);
        Assert.Equal(SandboxWorktreeMode.PerWorktree, loadedProj.Sandbox.WorktreeMode);
        var loadedWs = Assert.Single(loadedProj.Workspaces);
        Assert.NotNull(loadedWs.Sandbox);
        Assert.Equal("ctr-123", loadedWs.Sandbox.InstanceId);
        Assert.Equal(SandboxNetworkPolicy.Deny, loadedWs.Sandbox.NetworkPolicyOverride);
        Assert.Equal(49152, Assert.Single(loadedWs.Sandbox.PortMappings).HostPort);
    }

    [Fact]
    public void JsonSandboxStore_PersistsAndNormalizesProfiles()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "octopus-sbx-store-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new JsonSandboxStore(new TempAppPaths(tempDir));
            store.Update(doc =>
            {
                doc.Profiles.Add(new SandboxProfile
                {
                    Id = " p1 ",
                    Name = "  My Docker  ",
                    ProviderKind = SandboxProviderKind.Docker,
                    ExposedPorts = [5173, 3000, 3000, -1, 70000],
                    MountPolicy = new SandboxMountPolicy { ContainerWorkdir = "workspace" },
                });
            });

            var reloaded = new JsonSandboxStore(new TempAppPaths(tempDir));
            reloaded.Load();
            var profile = Assert.Single(reloaded.Current.Profiles);
            Assert.Equal("p1", profile.Id);
            Assert.Equal("My Docker", profile.Name);
            Assert.Equal("p1", reloaded.Current.DefaultProfileId);
            Assert.Equal("/workspace", profile.MountPolicy.ContainerWorkdir);
            Assert.Equal([3000, 5173], profile.ExposedPorts);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private sealed class TempAppPaths(string dir) : IAppPaths
    {
        public string DataDirectory => dir;
        public string LogDirectory => dir;
        public string CacheDirectory => dir;
    }
}
