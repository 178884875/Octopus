using System.Text;
using Octopus.Agents;
using Octopus.App.Activity;
using Octopus.Core.Projects;
using Octopus.Git;

namespace Octopus.App.Services.Workspaces;

public enum WorkspaceTriageDecision
{
    Undecided,
    Keep,
    Discard,
    Later,
}

public enum ConvergenceStrategy
{
    /// <summary>Merge kept worktree branches sequentially into the target branch; halt on conflicts for manual or agent resolution.</summary>
    SequentialMerge,
    /// <summary>Create a single staging/integration branch from the target branch and merge all kept branches into it.</summary>
    CombineIntoBranch,
    /// <summary>Apply only user-selected files from kept worktree branches into the target branch.</summary>
    CherryPickFiles,
}

public sealed record WorktreeReviewSnapshot(
    ProjectWorkspace Workspace,
    string Branch,
    string BaseRef,
    string AgentName,
    ItemActivity Activity,
    DateTimeOffset? LastActivityAt,
    int UncommittedCount,
    GitBranchDiffSummary DiffSummary)
{
    public int ChangedFileCount => DiffSummary.Files.Count;
    public int AddedLines => DiffSummary.TotalAdded;
    public int DeletedLines => DiffSummary.TotalDeleted;
    public int CommitsAhead => DiffSummary.CommitsAhead;
    public int CommitsBehind => DiffSummary.CommitsBehind;
}

public sealed record ConvergencePreflightReport(
    string TargetBranch,
    bool TargetBranchClean,
    int TargetUncommittedCount,
    bool TargetHasActiveOperation,
    IReadOnlyList<string> WorktreesToRemove,
    IReadOnlyList<string> BranchesToDelete,
    string? BlockingReason,
    IReadOnlyList<string> Warnings)
{
    public bool CanProceed => string.IsNullOrEmpty(BlockingReason);
}

public sealed record ConvergenceRequest(
    Project Project,
    string TargetBranch,
    ConvergenceStrategy Strategy,
    bool RebaseBeforeMerge,
    IReadOnlyList<string> KeepWorkspaceIds,
    IReadOnlyList<string> DiscardWorkspaceIds,
    bool RemoveMergedWorkspaces = false,
    string? IntegrationBranchName = null,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? SelectedFilesByWorkspace = null);

public sealed record ConvergenceResult(
    bool Succeeded,
    bool HasConflicts,
    string? ConflictingBranch,
    IReadOnlyList<string> ConflictedPaths,
    IReadOnlyList<string> MergedBranches,
    IReadOnlyList<string> RemovedWorkspaces,
    string? CreatedBranch,
    string Summary,
    string? Error = null);

/// <summary>
/// Inspects all parallel worktrees in a project, runs convergence pre-flight checks, executes multi-branch
/// merge/combine/selective-file convergence strategies, and formats review/conflict prompts for agent handoff.
/// </summary>
public interface IWorkspaceConvergenceService
{
    Task<string> ResolveDefaultTargetBranchAsync(Project project, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<WorktreeReviewSnapshot>> InspectProjectAsync(Project project, string? baseRefOverride = null, CancellationToken cancellationToken = default);
    Task<GitBranchDiffSummary?> CompareBranchesAsync(string repositoryRoot, string branchA, string branchB, CancellationToken cancellationToken = default);
    Task<ConvergencePreflightReport> EvaluatePreflightAsync(ConvergenceRequest request, CancellationToken cancellationToken = default);
    Task<ConvergenceResult> ExecuteAsync(ConvergenceRequest request, CancellationToken cancellationToken = default);
    string BuildAgentComparisonPrompt(WorktreeReviewSnapshot first, WorktreeReviewSnapshot second, GitBranchDiffSummary? directDiff = null);
    string BuildConflictResolutionPrompt(string targetBranch, string sourceBranch, IReadOnlyList<string> conflictedPaths);
}

public sealed class WorkspaceConvergenceService(
    IGitService git,
    IWorkspaceManager workspaces,
    IItemActivityService activity,
    IAgentCatalog catalog) : IWorkspaceConvergenceService
{
    public async Task<string> ResolveDefaultTargetBranchAsync(Project project, CancellationToken cancellationToken = default)
    {
        var status = await git.GetStatusAsync(project.Path, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(status?.Branch)) return status.Branch;

        var branches = await git.GetBranchesAsync(project.Path, cancellationToken).ConfigureAwait(false);
        var current = branches.FirstOrDefault(b => b.IsCurrent && !b.IsRemote);
        if (current is not null) return current.Name;

        var main = branches.FirstOrDefault(b => !b.IsRemote && (string.Equals(b.Name, "main", StringComparison.OrdinalIgnoreCase) || string.Equals(b.Name, "master", StringComparison.OrdinalIgnoreCase)));
        return main?.Name ?? "main";
    }

    public async Task<IReadOnlyList<WorktreeReviewSnapshot>> InspectProjectAsync(
        Project project,
        string? baseRefOverride = null,
        CancellationToken cancellationToken = default)
    {
        var defaultBase = string.IsNullOrWhiteSpace(baseRefOverride)
            ? await ResolveDefaultTargetBranchAsync(project, cancellationToken).ConfigureAwait(false)
            : baseRefOverride.Trim();

        var results = new List<WorktreeReviewSnapshot>(project.Workspaces.Count);
        foreach (var ws in project.Workspaces)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var baseRef = string.IsNullOrWhiteSpace(baseRefOverride)
                ? (string.IsNullOrWhiteSpace(ws.BaseRef) ? defaultBase : ws.BaseRef!)
                : baseRefOverride.Trim();

            var wsItems = project.Items.Where(i => string.Equals(i.WorkspaceId, ws.Id, StringComparison.Ordinal)).ToList();
            var agentName = ResolveAgentDisplayName(wsItems);
            var aggregateActivity = AggregateActivity(wsItems);

            var uncommittedCount = 0;
            if (!string.IsNullOrWhiteSpace(ws.Path) && Directory.Exists(ws.Path))
            {
                var wsStatus = await git.GetStatusAsync(ws.Path, cancellationToken).ConfigureAwait(false);
                if (wsStatus is not null) uncommittedCount = wsStatus.Changes.Count;
            }

            var diffSummary = await git.GetBranchDiffSummaryAsync(project.Path, baseRef, ws.Branch, useThreeDot: true, cancellationToken).ConfigureAwait(false)
                ?? new GitBranchDiffSummary(baseRef, ws.Branch, 0, 0, 0, 0, []);

            results.Add(new WorktreeReviewSnapshot(
                ws,
                ws.Branch,
                baseRef,
                agentName,
                aggregateActivity,
                ws.LastActivityAt ?? ws.CreatedAt,
                uncommittedCount,
                diffSummary));
        }

        return results;
    }

    public Task<GitBranchDiffSummary?> CompareBranchesAsync(
        string repositoryRoot,
        string branchA,
        string branchB,
        CancellationToken cancellationToken = default) =>
        git.GetBranchDiffSummaryAsync(repositoryRoot, branchA, branchB, useThreeDot: false, cancellationToken);

    public async Task<ConvergencePreflightReport> EvaluatePreflightAsync(
        ConvergenceRequest request,
        CancellationToken cancellationToken = default)
    {
        var warnings = new List<string>();
        var targetBranch = string.IsNullOrWhiteSpace(request.TargetBranch)
            ? await ResolveDefaultTargetBranchAsync(request.Project, cancellationToken).ConfigureAwait(false)
            : request.TargetBranch.Trim();

        var status = await git.GetStatusAsync(request.Project.Path, cancellationToken).ConfigureAwait(false);
        var opState = await git.GetOperationStateAsync(request.Project.Path, cancellationToken).ConfigureAwait(false);

        var uncommitted = status?.Changes.Count ?? 0;
        var clean = uncommitted == 0 && !opState.IsActive;

        string? blocking = null;
        if (request.KeepWorkspaceIds.Count == 0 && request.DiscardWorkspaceIds.Count == 0)
        {
            blocking = "Select at least one worktree to Keep or Discard before converging.";
        }
        else if (request.KeepWorkspaceIds.Count > 0 && opState.IsActive)
        {
            blocking = $"Repository has an active {opState.Kind} operation in progress. Finish or abort it first.";
        }
        else if (request.KeepWorkspaceIds.Count > 0 && uncommitted > 0)
        {
            blocking = $"Target repository has {uncommitted} uncommitted change(s). Commit or stash them before merging.";
        }
        else if (request.Strategy == ConvergenceStrategy.CombineIntoBranch && request.KeepWorkspaceIds.Count > 0)
        {
            var integrationName = request.IntegrationBranchName?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(integrationName))
            {
                blocking = "Provide a name for the combined integration branch.";
            }
            else if (!await git.IsValidBranchNameAsync(request.Project.Path, integrationName, cancellationToken).ConfigureAwait(false))
            {
                blocking = $"Invalid branch name: {integrationName}";
            }
        }
        else if (request.Strategy == ConvergenceStrategy.CherryPickFiles && request.KeepWorkspaceIds.Count > 0)
        {
            var totalSelected = request.SelectedFilesByWorkspace?.Values.Sum(v => v.Count) ?? 0;
            if (totalSelected == 0)
            {
                blocking = "Select at least one file to apply in selective-file mode.";
            }
        }

        var worktreesToRemove = new List<string>();
        var branchesToDelete = new List<string>();
        var workspaceById = request.Project.Workspaces.ToDictionary(w => w.Id, StringComparer.Ordinal);

        foreach (var keepId in request.KeepWorkspaceIds)
        {
            if (!workspaceById.TryGetValue(keepId, out var ws)) continue;
            if (Directory.Exists(ws.Path))
            {
                var wsStatus = await git.GetStatusAsync(ws.Path, cancellationToken).ConfigureAwait(false);
                if (wsStatus is { Changes.Count: > 0 })
                {
                    warnings.Add($"Worktree '{ws.Branch}' has {wsStatus.Changes.Count} uncommitted file(s) that will not be included in git merge.");
                }
            }
            if (request.RemoveMergedWorkspaces)
            {
                worktreesToRemove.Add(ws.Path);
                branchesToDelete.Add(ws.Branch);
            }
        }

        foreach (var discardId in request.DiscardWorkspaceIds)
        {
            if (!workspaceById.TryGetValue(discardId, out var ws)) continue;
            worktreesToRemove.Add(ws.Path);
            branchesToDelete.Add(ws.Branch);
        }

        return new ConvergencePreflightReport(
            targetBranch,
            clean,
            uncommitted,
            opState.IsActive,
            worktreesToRemove,
            branchesToDelete,
            blocking,
            warnings);
    }

    public async Task<ConvergenceResult> ExecuteAsync(ConvergenceRequest request, CancellationToken cancellationToken = default)
    {
        var preflight = await EvaluatePreflightAsync(request, cancellationToken).ConfigureAwait(false);
        if (!preflight.CanProceed)
        {
            return new ConvergenceResult(false, false, null, [], [], [], null, preflight.BlockingReason!, preflight.BlockingReason);
        }

        var workspaceById = request.Project.Workspaces.ToDictionary(w => w.Id, StringComparer.Ordinal);
        var keptWorkspaces = request.KeepWorkspaceIds
            .Select(id => workspaceById.GetValueOrDefault(id))
            .Where(w => w is not null)
            .Cast<ProjectWorkspace>()
            .ToList();
        var discardedWorkspaces = request.DiscardWorkspaceIds
            .Select(id => workspaceById.GetValueOrDefault(id))
            .Where(w => w is not null)
            .Cast<ProjectWorkspace>()
            .ToList();

        var mergedBranches = new List<string>();
        var removedWorkspaces = new List<string>();
        string? createdBranch = null;

        if (keptWorkspaces.Count > 0)
        {
            var currentStatus = await git.GetStatusAsync(request.Project.Path, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(currentStatus?.Branch, preflight.TargetBranch, StringComparison.Ordinal))
            {
                var sw = await git.SwitchBranchAsync(request.Project.Path, preflight.TargetBranch, isRemote: false, cancellationToken).ConfigureAwait(false);
                if (!sw.Succeeded)
                {
                    var err = sw.Error ?? $"Failed to switch to target branch '{preflight.TargetBranch}'.";
                    return new ConvergenceResult(false, false, null, [], mergedBranches, removedWorkspaces, createdBranch, err, err);
                }
            }

            if (request.RebaseBeforeMerge)
            {
                foreach (var ws in keptWorkspaces)
                {
                    if (string.IsNullOrWhiteSpace(ws.Path) || !Directory.Exists(ws.Path)) continue;
                    var rebase = await git.RebaseAsync(ws.Path, preflight.TargetBranch, cancellationToken).ConfigureAwait(false);
                    if (!rebase.Succeeded)
                    {
                        var op = await git.GetOperationStateAsync(ws.Path, cancellationToken).ConfigureAwait(false);
                        if (op.ConflictedPaths.Count > 0 || op.Kind == GitOperationKind.Rebase)
                        {
                            var msg = $"Rebase conflict on '{ws.Branch}' onto '{preflight.TargetBranch}' ({op.ConflictedPaths.Count} conflicted file(s)).";
                            return new ConvergenceResult(false, true, ws.Branch, op.ConflictedPaths, mergedBranches, removedWorkspaces, createdBranch, msg, rebase.Error ?? msg);
                        }
                        var err = rebase.Error ?? $"Failed to rebase '{ws.Branch}' onto '{preflight.TargetBranch}'.";
                        return new ConvergenceResult(false, false, ws.Branch, [], mergedBranches, removedWorkspaces, createdBranch, err, err);
                    }
                }
            }

            if (request.Strategy == ConvergenceStrategy.CombineIntoBranch)
            {
                var integrationName = request.IntegrationBranchName!.Trim();
                var create = await git.CreateBranchAsync(request.Project.Path, integrationName, cancellationToken).ConfigureAwait(false);
                if (!create.Succeeded)
                {
                    var err = create.Error ?? $"Failed to create integration branch '{integrationName}'.";
                    return new ConvergenceResult(false, false, null, [], mergedBranches, removedWorkspaces, null, err, err);
                }
                createdBranch = integrationName;
            }

            foreach (var ws in keptWorkspaces)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (request.Strategy == ConvergenceStrategy.CherryPickFiles)
                {
                    if (request.SelectedFilesByWorkspace is null
                        || !request.SelectedFilesByWorkspace.TryGetValue(ws.Id, out var files)
                        || files.Count == 0)
                    {
                        continue;
                    }

                    var apply = await git.CheckoutFilesFromRefAsync(request.Project.Path, ws.Branch, files, cancellationToken).ConfigureAwait(false);
                    if (!apply.Succeeded)
                    {
                        var err = apply.Error ?? $"Failed to apply selected files from '{ws.Branch}'.";
                        return new ConvergenceResult(false, false, ws.Branch, [], mergedBranches, removedWorkspaces, createdBranch, err, err);
                    }
                    mergedBranches.Add(ws.Branch);
                }
                else
                {
                    var merge = await git.MergeAsync(request.Project.Path, ws.Branch, cancellationToken).ConfigureAwait(false);
                    if (!merge.Succeeded)
                    {
                        var op = await git.GetOperationStateAsync(request.Project.Path, cancellationToken).ConfigureAwait(false);
                        if (op.ConflictedPaths.Count > 0 || op.Kind == GitOperationKind.Merge)
                        {
                            var msg = $"Merge conflict while merging '{ws.Branch}' ({op.ConflictedPaths.Count} conflicted file(s)). Resolve conflicts in the Git panel or hand off to an agent.";
                            return new ConvergenceResult(false, true, ws.Branch, op.ConflictedPaths, mergedBranches, removedWorkspaces, createdBranch, msg, merge.Error ?? msg);
                        }
                        var err = merge.Error ?? $"Failed to merge '{ws.Branch}'.";
                        return new ConvergenceResult(false, false, ws.Branch, [], mergedBranches, removedWorkspaces, createdBranch, err, err);
                    }
                    mergedBranches.Add(ws.Branch);
                }
            }
        }

        // Cleanup discarded worktrees (and merged ones when explicitly confirmed).
        var toRemove = new List<(ProjectWorkspace Workspace, bool ForceDeleteBranch)>();
        foreach (var ws in discardedWorkspaces)
        {
            toRemove.Add((ws, ForceDeleteBranch: true));
        }
        if (request.RemoveMergedWorkspaces)
        {
            foreach (var ws in keptWorkspaces)
            {
                if (mergedBranches.Contains(ws.Branch, StringComparer.Ordinal))
                {
                    toRemove.Add((ws, ForceDeleteBranch: request.Strategy == ConvergenceStrategy.CherryPickFiles));
                }
            }
        }

        foreach (var (ws, forceDeleteBranch) in toRemove)
        {
            var rm = await workspaces.RemoveWorkspaceAsync(
                request.Project,
                ws,
                force: true,
                deleteBranch: true,
                forceDeleteBranch: forceDeleteBranch,
                cancellationToken).ConfigureAwait(false);
            if (rm.Succeeded)
            {
                removedWorkspaces.Add(ws.Branch);
            }
        }

        var summaryParts = new List<string>();
        if (createdBranch is not null) summaryParts.Add($"created integration branch '{createdBranch}'");
        if (mergedBranches.Count > 0)
        {
            var verb = request.Strategy == ConvergenceStrategy.CherryPickFiles ? "applied files from" : "merged";
            summaryParts.Add($"{verb} {mergedBranches.Count} branch(es): {string.Join(", ", mergedBranches)}");
        }
        if (removedWorkspaces.Count > 0)
        {
            summaryParts.Add($"cleaned up {removedWorkspaces.Count} worktree(s): {string.Join(", ", removedWorkspaces)}");
        }

        var summary = summaryParts.Count > 0
            ? string.Join("; ", summaryParts)
            : "Convergence finished with no changes.";

        return new ConvergenceResult(true, false, null, [], mergedBranches, removedWorkspaces, createdBranch, summary);
    }

    public string BuildAgentComparisonPrompt(
        WorktreeReviewSnapshot first,
        WorktreeReviewSnapshot second,
        GitBranchDiffSummary? directDiff = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Please compare two parallel worktree implementations and recommend which one to keep (or which parts to combine):");
        sb.AppendLine();
        sb.AppendLine($"### Branch A: `{first.Branch}` (Agent: {first.AgentName})");
        sb.AppendLine($"- Base: `{first.BaseRef}` | Commits ahead: {first.CommitsAhead} | Files: {first.ChangedFileCount} (+{first.AddedLines} -{first.DeletedLines})");
        foreach (var file in first.DiffSummary.Files.Take(25))
        {
            sb.AppendLine($"  - `{file.Path}` ({file.Kind}, +{file.AddedLines} -{file.DeletedLines})");
        }
        sb.AppendLine();
        sb.AppendLine($"### Branch B: `{second.Branch}` (Agent: {second.AgentName})");
        sb.AppendLine($"- Base: `{second.BaseRef}` | Commits ahead: {second.CommitsAhead} | Files: {second.ChangedFileCount} (+{second.AddedLines} -{second.DeletedLines})");
        foreach (var file in second.DiffSummary.Files.Take(25))
        {
            sb.AppendLine($"  - `{file.Path}` ({file.Kind}, +{file.AddedLines} -{file.DeletedLines})");
        }
        if (directDiff is { Files.Count: > 0 })
        {
            sb.AppendLine();
            sb.AppendLine($"### Direct Differences (`{first.Branch}..{second.Branch}`): {directDiff.Files.Count} file(s)");
            foreach (var file in directDiff.Files.Take(25))
            {
                sb.AppendLine($"  - `{file.Path}` (+{file.AddedLines} -{file.DeletedLines})");
            }
        }
        sb.AppendLine();
        sb.AppendLine($"You can inspect exact diffs with `git diff {first.BaseRef}...{first.Branch}`, `git diff {second.BaseRef}...{second.Branch}`, and `git diff {first.Branch}..{second.Branch}`.");
        sb.AppendLine("Compare correctness, edge cases, code simplicity, and test coverage, then give a clear Keep / Discard / Combine recommendation.");
        return sb.ToString();
    }

    public string BuildConflictResolutionPrompt(string targetBranch, string sourceBranch, IReadOnlyList<string> conflictedPaths)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Help resolve git merge conflicts from merging `{sourceBranch}` into `{targetBranch}`.");
        sb.AppendLine();
        sb.AppendLine("Conflicted files:");
        foreach (var path in conflictedPaths)
        {
            sb.AppendLine($"- `{path}`");
        }
        sb.AppendLine();
        sb.AppendLine("Inspect the conflict markers in each file, preserve the intent of both changes cleanly, run tests to verify, and stage the resolved files (`git add`). Do not force-push.");
        return sb.ToString();
    }

    private string ResolveAgentDisplayName(List<ProjectItem> wsItems)
    {
        var agentItem = wsItems.FirstOrDefault(i => i.Kind == ProjectItemKind.Agent && !string.IsNullOrWhiteSpace(i.AgentId));
        if (agentItem?.AgentId is { } id)
        {
            var def = catalog.Definitions.FirstOrDefault(d => string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase));
            return def?.Name ?? id;
        }
        if (wsItems.Any(i => i.Kind == ProjectItemKind.Terminal)) return "Terminal";
        return "—";
    }

    private ItemActivity AggregateActivity(List<ProjectItem> wsItems)
    {
        var current = ItemActivity.Idle;
        foreach (var item in wsItems)
        {
            var state = activity.Of(item.Id);
            if (state == ItemActivity.Working) return ItemActivity.Working;
            if (state == ItemActivity.Waiting) current = ItemActivity.Waiting;
            else if (state == ItemActivity.Error && current != ItemActivity.Waiting) current = ItemActivity.Error;
            else if (state == ItemActivity.Done && current == ItemActivity.Idle) current = ItemActivity.Done;
        }
        return current;
    }
}
