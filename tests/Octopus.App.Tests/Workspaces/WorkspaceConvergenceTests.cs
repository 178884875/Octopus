using System.Diagnostics;
using Octopus.Agents;
using Octopus.App.Activity;
using Octopus.App.Services.Workspaces;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Git;
using Octopus.Platform;
using Octopus.Platform.Unix;
using Xunit;

namespace Octopus.App.Tests.Workspaces;

/// <summary>Tests for Issue #76 multi-worktree convergence service (preflight checks, merge/combine/cherry-pick strategies, conflicts, and agent prompts).</summary>
public sealed class WorkspaceConvergenceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("octopus-converge-app-").FullName;
    private readonly string _repo;
    private readonly string? _gitExe;
    private readonly GitService _git;

    public WorkspaceConvergenceTests()
    {
        _repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(_repo);
        var locator = new UnixExecutableLocator();
        _gitExe = locator.FindAll("git", Environment.GetEnvironmentVariable("PATH")).FirstOrDefault();
        _git = new GitService(new ProcessRunner(), locator, new StubLoginEnvironment());
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    [Fact]
    public async Task Issue76_Preflight_BlocksDirtyTarget_And_ListsWorktreesToDelete()
    {
        if (_gitExe is null) return;
        var ct = TestContext.Current.CancellationToken;

        InitRepo();
        WriteAndCommit(_repo, "base.txt", "v1\n", "init");

        var wsKeep = await CreateWorktreeAsync("feat-keep", ct);
        var wsDiscard = await CreateWorktreeAsync("feat-discard", ct);
        var project = new Project { Name = "demo", Path = _repo, Workspaces = [wsKeep, wsDiscard] };

        var service = CreateService();

        // Dirty the target repo
        await File.WriteAllTextAsync(Path.Combine(_repo, "base.txt"), "dirty\n", ct);

        var blocked = await service.EvaluatePreflightAsync(new ConvergenceRequest(
            project,
            "main",
            ConvergenceStrategy.SequentialMerge,
            RebaseBeforeMerge: false,
            KeepWorkspaceIds: [wsKeep.Id],
            DiscardWorkspaceIds: [wsDiscard.Id],
            RemoveMergedWorkspaces: true), ct);

        Assert.False(blocked.CanProceed);
        Assert.False(blocked.TargetBranchClean);
        Assert.Contains("feat-keep", blocked.BranchesToDelete);
        Assert.Contains("feat-discard", blocked.BranchesToDelete);
    }

    [Fact]
    public async Task Issue76_SequentialMerge_MergesKeptBranches_And_RemovesDiscardedWorktree()
    {
        if (_gitExe is null) return;
        var ct = TestContext.Current.CancellationToken;

        InitRepo();
        WriteAndCommit(_repo, "base.txt", "v1\n", "init");

        var wsKeep = await CreateWorktreeAsync("feat-keep", ct);
        WriteAndCommit(wsKeep.Path, "feature.txt", "hello from keep\n", "add feature");

        var wsDiscard = await CreateWorktreeAsync("feat-discard", ct);
        WriteAndCommit(wsDiscard.Path, "unused.txt", "discard me\n", "add unused");

        var project = new Project { Name = "demo", Path = _repo, Workspaces = [wsKeep, wsDiscard] };
        var fakeWsMgr = new StubWorkspaceManager(_git);
        var service = CreateService(fakeWsMgr);

        var res = await service.ExecuteAsync(new ConvergenceRequest(
            project,
            "main",
            ConvergenceStrategy.SequentialMerge,
            RebaseBeforeMerge: false,
            KeepWorkspaceIds: [wsKeep.Id],
            DiscardWorkspaceIds: [wsDiscard.Id],
            RemoveMergedWorkspaces: false), ct);

        Assert.True(res.Succeeded, res.Error);
        Assert.False(res.HasConflicts);
        Assert.Contains("feat-keep", res.MergedBranches);
        Assert.Contains("feat-discard", res.RemovedWorkspaces);
        Assert.True(File.Exists(Path.Combine(_repo, "feature.txt")));
        Assert.False(File.Exists(Path.Combine(_repo, "unused.txt")));
    }

    [Fact]
    public async Task Issue76_SequentialMerge_HaltsAndReportsConflictDetails()
    {
        if (_gitExe is null) return;
        var ct = TestContext.Current.CancellationToken;

        InitRepo();
        WriteAndCommit(_repo, "conflict.txt", "base\n", "init");

        var wsA = await CreateWorktreeAsync("feat-a", ct);
        WriteAndCommit(wsA.Path, "conflict.txt", "version A\n", "edit A");

        var wsB = await CreateWorktreeAsync("feat-b", ct);
        WriteAndCommit(wsB.Path, "conflict.txt", "version B\n", "edit B");

        var project = new Project { Name = "demo", Path = _repo, Workspaces = [wsA, wsB] };
        var service = CreateService();

        var res = await service.ExecuteAsync(new ConvergenceRequest(
            project,
            "main",
            ConvergenceStrategy.SequentialMerge,
            RebaseBeforeMerge: false,
            KeepWorkspaceIds: [wsA.Id, wsB.Id],
            DiscardWorkspaceIds: []), ct);

        Assert.False(res.Succeeded);
        Assert.True(res.HasConflicts);
        Assert.Equal("feat-b", res.ConflictingBranch);
        Assert.Contains("conflict.txt", res.ConflictedPaths);

        var prompt = service.BuildConflictResolutionPrompt("main", res.ConflictingBranch!, res.ConflictedPaths);
        Assert.Contains("conflict.txt", prompt);
        Assert.Contains("feat-b", prompt);
    }

    [Fact]
    public async Task Issue76_CombineIntoBranch_CreatesIntegrationBranchAndMergesAll()
    {
        if (_gitExe is null) return;
        var ct = TestContext.Current.CancellationToken;

        InitRepo();
        WriteAndCommit(_repo, "base.txt", "v1\n", "init");

        var wsA = await CreateWorktreeAsync("feat-a", ct);
        WriteAndCommit(wsA.Path, "a.txt", "a\n", "add a");

        var wsB = await CreateWorktreeAsync("feat-b", ct);
        WriteAndCommit(wsB.Path, "b.txt", "b\n", "add b");

        var project = new Project { Name = "demo", Path = _repo, Workspaces = [wsA, wsB] };
        var service = CreateService();

        var res = await service.ExecuteAsync(new ConvergenceRequest(
            project,
            "main",
            ConvergenceStrategy.CombineIntoBranch,
            RebaseBeforeMerge: false,
            KeepWorkspaceIds: [wsA.Id, wsB.Id],
            DiscardWorkspaceIds: [],
            IntegrationBranchName: "converge/combined"), ct);

        Assert.True(res.Succeeded, res.Error);
        Assert.Equal("converge/combined", res.CreatedBranch);
        Assert.True(File.Exists(Path.Combine(_repo, "a.txt")));
        Assert.True(File.Exists(Path.Combine(_repo, "b.txt")));
    }

    [Fact]
    public void Issue76_BuildAgentComparisonPrompt_IncludesBothBranchesAndDiffStats()
    {
        var service = CreateService();
        var snapA = new WorktreeReviewSnapshot(
            new ProjectWorkspace { Name = "jwt", Branch = "feat-jwt", Path = "/tmp/jwt" },
            "feat-jwt",
            "main",
            "Claude Code",
            ItemActivity.Done,
            DateTimeOffset.UtcNow,
            0,
            new GitBranchDiffSummary("main", "feat-jwt", 2, 0, 52, 11, [new GitBranchDiffFile("auth.cs", GitChangeKind.Modified, 52, 11)]));
        var snapB = new WorktreeReviewSnapshot(
            new ProjectWorkspace { Name = "oauth", Branch = "feat-oauth", Path = "/tmp/oauth" },
            "feat-oauth",
            "main",
            "Codex CLI",
            ItemActivity.Waiting,
            DateTimeOffset.UtcNow,
            0,
            new GitBranchDiffSummary("main", "feat-oauth", 1, 0, 30, 5, [new GitBranchDiffFile("oauth.cs", GitChangeKind.Added, 30, 5)]));

        var prompt = service.BuildAgentComparisonPrompt(snapA, snapB);
        Assert.Contains("feat-jwt", prompt);
        Assert.Contains("feat-oauth", prompt);
        Assert.Contains("Claude Code", prompt);
        Assert.Contains("Codex CLI", prompt);
        Assert.Contains("auth.cs", prompt);
        Assert.Contains("oauth.cs", prompt);
    }

    private WorkspaceConvergenceService CreateService(IWorkspaceManager? wsMgr = null) =>
        new(_git, wsMgr ?? new StubWorkspaceManager(_git), new StubActivityService(), new StubAgentCatalog());

    private async Task<ProjectWorkspace> CreateWorktreeAsync(string branch, CancellationToken ct)
    {
        var path = Path.Combine(_root, "wt-" + branch);
        var added = await _git.AddWorktreeAsync(_repo, path, branch, "main", createBranch: true, isRemote: false, ct);
        Assert.True(added.Succeeded, added.Error);
        return new ProjectWorkspace { Name = branch, Branch = branch, BaseRef = "main", Path = path };
    }

    private void InitRepo()
    {
        Git(_repo, "init -b main");
        Git(_repo, "config user.email test@octopus.local");
        Git(_repo, "config user.name OctopusTest");
    }

    private void WriteAndCommit(string dir, string relativePath, string content, string message)
    {
        var full = Path.Combine(dir, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        Git(dir, $"add \"{relativePath}\"");
        Git(dir, $"commit -m \"{message}\"");
    }

    private void Git(string dir, string args)
    {
        using var proc = Process.Start(new ProcessStartInfo(_gitExe!, args)
        {
            WorkingDirectory = dir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        })!;
        proc.WaitForExit();
        if (proc.ExitCode != 0) throw new InvalidOperationException($"git {args} failed: {proc.StandardError.ReadToEnd()}");
    }

    private sealed class StubLoginEnvironment : ILoginEnvironment
    {
        public Task<IReadOnlyDictionary<string, string>> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>
            {
                ["PATH"] = Environment.GetEnvironmentVariable("PATH") ?? "",
            });
    }

    private sealed class StubActivityService : IItemActivityService
    {
        public event EventHandler<string>? Changed { add { } remove { } }
        public ItemActivity Of(string itemId) => ItemActivity.Idle;
        public void ReportTitle(string itemId, string? rawTitle) { }
        public void ReportRemote(string itemId, ItemActivity activity) { }
        public void ReportStatus(string itemId, ItemActivity activity) { }
        public void MarkSeen(string itemId) { }
        public void ReportExit(string itemId) { }
    }

    private sealed class StubAgentCatalog : IAgentCatalog
    {
        public IReadOnlyList<AgentDefinition> Definitions => [];
        public AgentDefinition? Find(string id) => null;
        public event EventHandler? Changed { add { } remove { } }
        public void Reload() { }
    }

    private sealed class StubWorkspaceManager(IGitService git) : IWorkspaceManager
    {
        public string HomeDirectory => "";
        public string DefaultWorkspacesRootDirectory => "";
        public string WorkspacesRootDirectory => "";
        public string ComputeWorkspacePath(Project project, string branchName) => "";
        public string ProjectWorkspacesDirectory(Project project) => "";
        public Task SyncAsync(Project project, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<ProjectWorkspace?> PromptAndCreateAsync(Project? project = null, CancellationToken cancellationToken = default) => Task.FromResult<ProjectWorkspace?>(null);
        public Task<CreateWorkspaceResult> CreateAsync(Project project, CreateWorkspaceRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CreateWorkspaceResult(false, null, "Not implemented"));
        public Task<bool> RemoveWithConfirmAsync(Project project, ProjectWorkspace workspace, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<GitCommandResult> RemoveAsync(Project project, ProjectWorkspace workspace, bool force = false, CancellationToken cancellationToken = default) =>
            Task.FromResult(GitCommandResult.Ok);
        public async Task<RemoveWorkspaceResult> RemoveWorkspaceAsync(Project project, ProjectWorkspace workspace, bool force = false, bool deleteBranch = false, bool forceDeleteBranch = false, CancellationToken cancellationToken = default)
        {
            var rm = await git.RemoveWorktreeAsync(project.Path, workspace.Path, force, cancellationToken);
            if (!rm.Succeeded) return new RemoveWorkspaceResult(false, false, rm.Error);
            var branchDeleted = false;
            if (deleteBranch)
            {
                var del = await git.DeleteBranchAsync(project.Path, workspace.Branch, forceDeleteBranch, cancellationToken);
                branchDeleted = del.Succeeded;
            }
            project.Workspaces.Remove(workspace);
            return new RemoveWorkspaceResult(true, branchDeleted);
        }
        public string? DefaultAgentDisplayName() => null;
    }
}
