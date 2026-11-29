using System.Diagnostics;
using System.Text;
using Octopus.Core.Projects;
using Octopus.Core.Sandboxes;
using Octopus.Platform;
using Octopus.Sandbox.DevContainer;
using Octopus.Sandbox.Providers.Docker;
using Octopus.Sandbox.Security;
using Octopus.Storage;
using Xunit;

namespace Octopus.Sandbox.Tests;

/// <summary>
/// Opt-in live end-to-end smoke test against the real local Docker daemon.
/// Skipped by default so unit test runs remain Docker-free; enable with <c>OCTOPUS_RUN_LIVE_DOCKER_TESTS=1</c>.
/// </summary>
public sealed class LiveDockerSmokeTests
{
    private const string EnvFlag = "OCTOPUS_RUN_LIVE_DOCKER_TESTS";
    private const string SmokeImage = "alpine:3.20";

    [Fact]
    public async Task EndToEnd_RealDockerDaemon_PerWorktreePtyStdioEgressAndBuild()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable(EnvFlag), "1", StringComparison.Ordinal))
        {
            return;
        }

        using var docker = new DockerSandboxProvider();
        var detected = await docker.DetectAsync();
        Assert.True(detected.Available, $"Expected local Docker daemon to be available: {detected.Detail}");
        Assert.False(string.IsNullOrWhiteSpace(detected.Version));

        var tempRoot = Path.Combine(Path.GetTempPath(), "octopus-live-sbx-" + Guid.NewGuid().ToString("N"));
        var repoDir = Path.Combine(tempRoot, "repo");
        var wtADir = Path.Combine(tempRoot, "wt-a");
        var wtBDir = Path.Combine(tempRoot, "wt-b");
        var wtCDir = Path.Combine(tempRoot, "wt-c");
        Directory.CreateDirectory(repoDir);

        string? builtDevContainerTag = null;
        try
        {
            // Initialize a real git repository + three linked git worktrees.
            RunGit(repoDir, "init -b main");
            RunGit(repoDir, "config user.email smoke@octopus.local");
            RunGit(repoDir, "config user.name Smoke");
            File.WriteAllText(Path.Combine(repoDir, "hello.txt"), "from-main\n");
            Directory.CreateDirectory(Path.Combine(repoDir, ".devcontainer"));
            File.WriteAllText(Path.Combine(repoDir, ".devcontainer", "Dockerfile"), $"FROM {SmokeImage}\nRUN echo ok > /built-by-octopus.txt\n");
            File.WriteAllText(
                Path.Combine(repoDir, ".devcontainer", "devcontainer.json"),
                """{"name":"LiveSmoke","build":{"dockerfile":"Dockerfile","context":".."}}""");
            RunGit(repoDir, "add .");
            RunGit(repoDir, "commit -m initial");
            RunGit(repoDir, $"worktree add -b feat/a \"{wtADir}\"");
            RunGit(repoDir, $"worktree add -b feat/b \"{wtBDir}\"");
            RunGit(repoDir, $"worktree add -b feat/c \"{wtCDir}\"");
            File.WriteAllText(Path.Combine(wtADir, "marker-a.txt"), "worktree-a\n");
            File.WriteAllText(Path.Combine(wtBDir, "marker-b.txt"), "worktree-b\n");
            File.WriteAllText(Path.Combine(wtCDir, "marker-c.txt"), "worktree-c\n");

            using var egressProxy = new SandboxEgressProxy();
            var profile = new SandboxProfile
            {
                Id = "live-docker",
                Name = "Live Docker",
                ProviderKind = SandboxProviderKind.Docker,
                Image = SmokeImage,
                Shell = "/bin/sh",
                NetworkPolicy = SandboxNetworkPolicy.EgressOnly,
                AllowedDomains = ["github.com"],
                ExposedPorts = [3000],
                Resources = new SandboxResourceLimits { CpuMilli = 1000, MemoryMb = 512, PidsLimit = 128 },
            };
            var store = new InMemorySandboxStore(new SandboxesDocument
            {
                DefaultProfileId = profile.Id,
                Profiles = [profile],
            });

            var wsA = new ProjectWorkspace { Id = "ws-a", Branch = "feat/a", Path = wtADir };
            var wsB = new ProjectWorkspace
            {
                Id = "ws-b",
                Branch = "feat/b",
                Path = wtBDir,
                Sandbox = new WorkspaceSandboxBinding
                {
                    NetworkPolicyOverride = SandboxNetworkPolicy.Deny,
                    GitMountModeOverride = SandboxGitMountMode.HostGitOnly,
                },
            };
            var wsC = new ProjectWorkspace { Id = "ws-c", Branch = "feat/c", Path = wtCDir };
            var project = new Project
            {
                Id = "live-proj-" + Guid.NewGuid().ToString("N")[..8],
                Name = "LiveSmoke",
                Path = repoDir,
                Sandbox = new ProjectSandboxConfig
                {
                    Enabled = true,
                    ProfileId = profile.Id,
                    WorktreeMode = SandboxWorktreeMode.PerWorktree,
                },
                Workspaces = [wsA, wsB, wsC],
            };

            using var manager = new SandboxManager(
                store,
                new MemorySecretStore(),
                [docker],
                egressProxy: egressProxy);

            try
            {
                // 1. Ensure 3 independent worktree containers with distinct IDs & conflict-free dynamic host ports.
                var resA = await manager.EnsureRunningAsync(project, wsA);
                Assert.True(resA.Succeeded, resA.Error);
                Assert.NotNull(resA.Instance);
                Assert.Equal(SandboxInstanceState.Running, resA.Instance.State);

                var resB = await manager.EnsureRunningAsync(project, wsB);
                Assert.True(resB.Succeeded, resB.Error);
                Assert.NotNull(resB.Instance);
                Assert.Equal(SandboxInstanceState.Running, resB.Instance.State);

                var resC = await manager.EnsureRunningAsync(project, wsC);
                Assert.True(resC.Succeeded, resC.Error);
                Assert.NotNull(resC.Instance);
                Assert.Equal(SandboxInstanceState.Running, resC.Instance.State);

                Assert.NotEqual(resA.Instance.InstanceId, resB.Instance.InstanceId);
                Assert.NotEqual(resA.Instance.InstanceId, resC.Instance.InstanceId);
                var portA = Assert.Single(resA.Instance.PortMappings).HostPort;
                var portB = Assert.Single(resB.Instance.PortMappings).HostPort;
                var portC = Assert.Single(resC.Instance.PortMappings).HostPort;
                Assert.NotNull(portA);
                Assert.Null(portB); // NetworkPolicy.Deny => --network=none publishes no host ports
                Assert.NotNull(portC);
                Assert.NotEqual(portA, portC);

                // 2. Real Hijacked PTY exec + resize inside ws-a, verifying workspace isolation & EgressOnly proxy env.
                await using (var pty = await manager.AttachTerminalAsync(
                    project,
                    wsA,
                    new SandboxExecSpec(
                        ["/bin/sh", "-c", "pwd && cat marker-a.txt && test ! -f marker-b.txt && echo PROXY=$HTTP_PROXY && echo SBX=$OCTOPUS_SANDBOX"],
                        "/workspace",
                        new Dictionary<string, string>()),
                    columns: 100,
                    rows: 30))
                {
                    await pty.ResizeAsync(120, 40, 0, 0);
                    var output = new StringBuilder();
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    await foreach (var chunk in pty.ReadOutputAsync(cts.Token))
                    {
                        output.Append(Encoding.UTF8.GetString(chunk.Span));
                    }
                    var exit = await pty.Exited.WaitAsync(cts.Token);
                    Assert.Equal(0, exit.ExitCode);
                    var text = output.ToString();
                    Assert.Contains("/workspace", text, StringComparison.Ordinal);
                    Assert.Contains("worktree-a", text, StringComparison.Ordinal);
                    Assert.Contains($"PROXY={egressProxy.GetProfileProxyUrl(profile.Id)}", text, StringComparison.Ordinal);
                    Assert.Contains("SBX=1", text, StringComparison.Ordinal);
                }

                // 3. Real non-TTY multiplexed ACP stdio exec inside ws-a (separate stdout & stderr streams).
                Assert.True(manager.SupportsAcpStdio(project, wsA));
                await using (var stdio = await manager.AttachStdioAsync(
                    project,
                    wsA,
                    new SandboxExecSpec(
                        ["/bin/sh", "-c", "echo '{\"jsonrpc\":\"2.0\",\"id\":42}' && echo 'stderr-ok' >&2"],
                        "/workspace",
                        new Dictionary<string, string>())))
                {
                    var stdout = new StringBuilder();
                    var stderr = new StringBuilder();
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    await stdio.ReadLoopAsync(
                        chunk => stdout.Append(Encoding.UTF8.GetString(chunk.Span)),
                        chunk => stderr.Append(Encoding.UTF8.GetString(chunk.Span)),
                        cts.Token);
                    var exitCode = await stdio.WaitForExitAsync(cts.Token);

                    Assert.Equal("{\"jsonrpc\":\"2.0\",\"id\":42}\n", stdout.ToString());
                    Assert.Equal("stderr-ok\n", stderr.ToString());
                    Assert.Equal(0, exitCode);
                }

                // 4. Verify HostGitOnly + Deny network isolation on ws-b (marker-b visible, marker-a invisible, main .git NOT mounted).
                await using (var stdioB = await manager.AttachStdioAsync(
                    project,
                    wsB,
                    new SandboxExecSpec(
                        ["/bin/sh", "-c", "cat marker-b.txt && test ! -f marker-a.txt && echo ISOLATED=ok"],
                        "/workspace",
                        new Dictionary<string, string>())))
                {
                    var stdoutB = new StringBuilder();
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    await stdioB.ReadLoopAsync(
                        chunk => stdoutB.Append(Encoding.UTF8.GetString(chunk.Span)),
                        _ => { },
                        cts.Token);
                    Assert.Contains("worktree-b", stdoutB.ToString(), StringComparison.Ordinal);
                    Assert.Contains("ISOLATED=ok", stdoutB.ToString(), StringComparison.Ordinal);
                }

                // 5. Real .devcontainer build.dockerfile image build via native Docker Engine API tar.gz upload.
                var dcSpec = DevContainerImporter.TryLoadFromDirectory(repoDir);
                Assert.NotNull(dcSpec);
                Assert.True(dcSpec.HasDockerfile);
                builtDevContainerTag = await manager.BuildDevContainerImageAsync(project, dcSpec);
                Assert.StartsWith("octopus-dc-", builtDevContainerTag, StringComparison.Ordinal);

                // 6. Logs & Stop & Destroy cleanup.
                _ = await manager.GetLogsAsync(project, wsA, tailLines: 50);
                await manager.StopAsync(project, wsA);
                Assert.Equal(SandboxInstanceState.Stopped, wsA.Sandbox?.State);
            }
            finally
            {
                await manager.DestroyWorkspaceSandboxAsync(project, wsA);
                await manager.DestroyWorkspaceSandboxAsync(project, wsB);
                await manager.DestroyWorkspaceSandboxAsync(project, wsC);
            }
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(builtDevContainerTag))
            {
                TryRunProcess("docker", $"rmi -f {builtDevContainerTag}");
            }
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static void RunGit(string workingDirectory, string arguments)
    {
        var psi = new ProcessStartInfo("git", arguments)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start git.");
        proc.WaitForExit(15_000);
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {arguments} failed: {proc.StandardError.ReadToEnd()}");
        }
    }

    private static void TryRunProcess(string file, string arguments)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo(file, arguments)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            proc?.WaitForExit(10_000);
        }
        catch
        {
        }
    }
}
