using Octopus.Core.Sandboxes;
using Octopus.Sandbox.Git;
using Octopus.Sandbox.Security;
using Xunit;

namespace Octopus.Sandbox.Tests;

public sealed class SandboxSecurityAndGitTests
{
    [Theory]
    [InlineData(".ssh")]
    [InlineData(".aws")]
    [InlineData(".kube")]
    [InlineData(".gnupg")]
    [InlineData(".octopus")]
    [InlineData(".claude")]
    [InlineData(".codex")]
    [InlineData("Library/Keychains")]
    public void IsSensitiveHostPath_BlocksCredentialDirectories(string relativeSegment)
    {
        var home = Path.Combine(Path.GetTempPath(), "fake-home");
        var candidate = Path.Combine(home, relativeSegment);

        Assert.True(SandboxSecurityBuilder.IsSensitiveHostPath(candidate, home));
        Assert.True(SandboxSecurityBuilder.IsSensitiveHostPath(Path.Combine(candidate, "nested"), home));
    }

    [Fact]
    public void IsSensitiveHostPath_BlocksHomeRootAndDockerSocket_AllowsProjectFolder()
    {
        var home = Path.Combine(Path.GetTempPath(), "fake-home");
        var projectDir = Path.Combine(home, "code", "my-app");

        Assert.True(SandboxSecurityBuilder.IsSensitiveHostPath(home, home));
        Assert.True(SandboxSecurityBuilder.IsSensitiveHostPath("/var/run/docker.sock", home));
        Assert.False(SandboxSecurityBuilder.IsSensitiveHostPath(projectDir, home));
    }

    [Fact]
    public void BuildValidatedMounts_RejectsSensitiveExtraMount()
    {
        var home = Path.Combine(Path.GetTempPath(), "fake-home");
        var projectDir = Path.Combine(home, "code", "my-app");
        var policy = new SandboxMountPolicy
        {
            ContainerWorkdir = "/workspace",
            BlockSensitiveHostPaths = true,
            ReadOnlyExtraMounts = new Dictionary<string, string>
            {
                [Path.Combine(home, ".ssh")] = "/root/.ssh",
            },
        };

        Assert.Throws<InvalidOperationException>(() =>
            SandboxSecurityBuilder.BuildValidatedMounts(projectDir, policy, null, home));
    }

    [Fact]
    public void BuildEnvironment_FiltersThroughAllowlistAndRewritesLoopback()
    {
        var profile = new SandboxProfile
        {
            ProviderKind = SandboxProviderKind.Docker,
            EnvAllowlist = ["HTTP_PROXY"],
            ExtraEnv = new Dictionary<string, string> { ["NODE_ENV"] = "development" },
        };
        var hostEnv = new Dictionary<string, string>
        {
            ["AWS_SECRET_ACCESS_KEY"] = "super-secret",
            ["HTTP_PROXY"] = "http://127.0.0.1:7890",
            ["LANG"] = "en_US.UTF-8",
        };
        var sessionOverrides = new Dictionary<string, string>
        {
            ["ANTHROPIC_BASE_URL"] = "http://127.0.0.1:43210/v1",
        };

        var env = SandboxSecurityBuilder.BuildEnvironment(profile, hostEnv, sessionOverrides, "host.docker.internal");

        Assert.False(env.ContainsKey("AWS_SECRET_ACCESS_KEY"));
        Assert.Equal("http://127.0.0.1:7890", env["HTTP_PROXY"]);
        Assert.Equal("development", env["NODE_ENV"]);
        Assert.Equal("http://host.docker.internal:43210/v1", env["ANTHROPIC_BASE_URL"]);
        Assert.Equal("1", env["OCTOPUS_SANDBOX"]);
    }

    [Fact]
    public void ResolveWorktreeGitMounts_ResolvesMainGitDir_AndRespectsHostGitOnly()
    {
        var root = Path.Combine(Path.GetTempPath(), "octopus-git-mount-" + Guid.NewGuid().ToString("N"));
        var mainGit = Path.Combine(root, "repo", ".git");
        var worktreeGitDir = Path.Combine(mainGit, "worktrees", "feat-a");
        var worktreeDir = Path.Combine(root, "workspaces", "feat-a");
        Directory.CreateDirectory(worktreeGitDir);
        Directory.CreateDirectory(worktreeDir);
        File.WriteAllText(Path.Combine(worktreeGitDir, "commondir"), "../..");
        File.WriteAllText(Path.Combine(worktreeDir, ".git"), $"gitdir: {worktreeGitDir}\n");

        try
        {
            var enabledMounts = SandboxGitMountHelper.ResolveWorktreeGitMounts(worktreeDir, SandboxGitMountMode.WorktreeGitEnabled);
            var gitMount = Assert.Single(enabledMounts);
            Assert.Equal(Path.GetFullPath(mainGit), Path.GetFullPath(gitMount.HostPath));
            Assert.False(gitMount.ReadOnly);

            var hostOnlyMounts = SandboxGitMountHelper.ResolveWorktreeGitMounts(worktreeDir, SandboxGitMountMode.HostGitOnly);
            Assert.Empty(hostOnlyMounts);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void SandboxRemoteGitBootstrap_SanitizesCredentialsFromOriginUrl()
    {
        Assert.Equal(
            "https://github.com/AIDotNet/Octopus.git",
            SandboxRemoteGitBootstrap.SanitizeRemoteUrl("https://token:ghp_secret123@github.com/AIDotNet/Octopus.git"));
        Assert.Equal(
            "git@github.com:AIDotNet/Octopus.git",
            SandboxRemoteGitBootstrap.SanitizeRemoteUrl("git@github.com:AIDotNet/Octopus.git"));

        var root = Path.Combine(Path.GetTempPath(), "octopus-rgit-" + Guid.NewGuid().ToString("N"));
        var gitDir = Path.Combine(root, ".git");
        Directory.CreateDirectory(gitDir);
        File.WriteAllText(
            Path.Combine(gitDir, "config"),
            "[remote \"origin\"]\n\turl = https://user:secret@github.com/AIDotNet/Octopus.git\n");
        try
        {
            var ctx = SandboxRemoteGitBootstrap.Resolve(root, "feat/sandbox");
            Assert.Equal("https://github.com/AIDotNet/Octopus.git", ctx.SanitizedOriginUrl);
            Assert.Equal("feat/sandbox", ctx.Branch);

            var cloneCmd = SandboxRemoteGitBootstrap.BuildAutoCloneInitCommand(ctx, "/workspace");
            Assert.NotNull(cloneCmd);
            Assert.Contains("git clone --depth 1 --branch 'feat/sandbox'", cloneCmd);
            Assert.Contains("'https://github.com/AIDotNet/Octopus.git'", cloneCmd);
            Assert.DoesNotContain("secret", cloneCmd);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
