namespace Octopus.Git;

/// <summary>Merge, rebase, cherry-pick, in-progress operation state detection (worktree-aware), and conflict resolution.</summary>
public sealed partial class GitService
{
    public async Task<GitOperationState> GetOperationStateAsync(string repositoryRoot, CancellationToken cancellationToken = default)
    {
        var dirs = await GetGitDirectoriesAsync(repositoryRoot, cancellationToken).ConfigureAwait(false);
        var conflicted = await ListConflictedPathsAsync(repositoryRoot, cancellationToken).ConfigureAwait(false);
        if (dirs is null)
        {
            return conflicted.Count == 0
                ? GitOperationState.Idle
                : new GitOperationState(GitOperationKind.None, null, conflicted);
        }

        // Always inspect the per-worktree GitDirectory so linked worktrees detect their own rebase/merge/cherry-pick state.
        var gitDir = dirs.GitDirectory;
        var rebaseMergeDir = Path.Combine(gitDir, "rebase-merge");
        var rebaseApplyDir = Path.Combine(gitDir, "rebase-apply");
        if (Directory.Exists(rebaseMergeDir) || Directory.Exists(rebaseApplyDir))
        {
            var dir = Directory.Exists(rebaseMergeDir) ? rebaseMergeDir : rebaseApplyDir;
            var step = ReadIntFile(Path.Combine(dir, "msgnum")) ?? ReadIntFile(Path.Combine(dir, "next"));
            var total = ReadIntFile(Path.Combine(dir, "end")) ?? ReadIntFile(Path.Combine(dir, "last"));
            var onto = ReadTrimmedFile(Path.Combine(dir, "head-name")) ?? ReadTrimmedFile(Path.Combine(dir, "onto"));
            if (onto is not null && onto.StartsWith("refs/heads/", StringComparison.Ordinal))
            {
                onto = onto["refs/heads/".Length..];
            }
            return new GitOperationState(GitOperationKind.Rebase, onto, conflicted, step, total);
        }

        if (File.Exists(Path.Combine(gitDir, "MERGE_HEAD")))
        {
            var target = ReadTrimmedFile(Path.Combine(gitDir, "MERGE_HEAD"));
            return new GitOperationState(GitOperationKind.Merge, target is { Length: > 7 } ? target[..7] : target, conflicted);
        }

        if (File.Exists(Path.Combine(gitDir, "CHERRY_PICK_HEAD")))
        {
            var target = ReadTrimmedFile(Path.Combine(gitDir, "CHERRY_PICK_HEAD"));
            return new GitOperationState(GitOperationKind.CherryPick, target is { Length: > 7 } ? target[..7] : target, conflicted);
        }

        return conflicted.Count == 0
            ? GitOperationState.Idle
            : new GitOperationState(GitOperationKind.None, null, conflicted);
    }

    public async Task<GitCommandResult> MergeAsync(string repositoryRoot, string branchName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(branchName)) return new GitCommandResult(false, "Branch name is required.");
        return await RunLongAsync(["-C", repositoryRoot, "merge", "--no-edit", branchName.Trim()], cancellationToken).ConfigureAwait(false);
    }

    public Task<GitCommandResult> MergeContinueAsync(string repositoryRoot, CancellationToken cancellationToken = default) =>
        RunLongAsync(["-C", repositoryRoot, "merge", "--continue"], cancellationToken);

    public Task<GitCommandResult> MergeAbortAsync(string repositoryRoot, CancellationToken cancellationToken = default) =>
        RunLongAsync(["-C", repositoryRoot, "merge", "--abort"], cancellationToken);

    public async Task<GitCommandResult> RebaseAsync(string repositoryRoot, string ontoRef, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ontoRef)) return new GitCommandResult(false, "Target branch or ref is required.");
        return await RunLongAsync(["-C", repositoryRoot, "rebase", ontoRef.Trim()], cancellationToken).ConfigureAwait(false);
    }

    public Task<GitCommandResult> RebaseContinueAsync(string repositoryRoot, CancellationToken cancellationToken = default) =>
        RunLongAsync(["-C", repositoryRoot, "rebase", "--continue"], cancellationToken);

    public Task<GitCommandResult> RebaseAbortAsync(string repositoryRoot, CancellationToken cancellationToken = default) =>
        RunLongAsync(["-C", repositoryRoot, "rebase", "--abort"], cancellationToken);

    public Task<GitCommandResult> RebaseSkipAsync(string repositoryRoot, CancellationToken cancellationToken = default) =>
        RunLongAsync(["-C", repositoryRoot, "rebase", "--skip"], cancellationToken);

    public async Task<GitCommandResult> CherryPickAsync(string repositoryRoot, string commitHash, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(commitHash)) return new GitCommandResult(false, "Commit hash is required.");
        return await RunLongAsync(["-C", repositoryRoot, "cherry-pick", commitHash.Trim()], cancellationToken).ConfigureAwait(false);
    }

    public Task<GitCommandResult> CherryPickContinueAsync(string repositoryRoot, CancellationToken cancellationToken = default) =>
        RunLongAsync(["-C", repositoryRoot, "cherry-pick", "--continue"], cancellationToken);

    public Task<GitCommandResult> CherryPickAbortAsync(string repositoryRoot, CancellationToken cancellationToken = default) =>
        RunLongAsync(["-C", repositoryRoot, "cherry-pick", "--abort"], cancellationToken);

    public async Task<GitConflictVersions?> GetConflictVersionsAsync(string repositoryRoot, string path, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var baseText = await ReadGitObjectTextAsync(repositoryRoot, $":1:{path}", cancellationToken).ConfigureAwait(false);
        var oursText = await ReadGitObjectTextAsync(repositoryRoot, $":2:{path}", cancellationToken).ConfigureAwait(false);
        var theirsText = await ReadGitObjectTextAsync(repositoryRoot, $":3:{path}", cancellationToken).ConfigureAwait(false);
        var working = await ReadWorktreeTextAsync(repositoryRoot, path, cancellationToken).ConfigureAwait(false);
        var workingText = working?.Text;
        if (baseText is null && oursText is null && theirsText is null && workingText is null)
        {
            return null;
        }
        return new GitConflictVersions(
            Path: path,
            BaseText: baseText ?? "",
            OursText: oursText ?? "",
            TheirsText: theirsText ?? "",
            WorkingText: workingText ?? "",
            HasBase: baseText is not null,
            HasOurs: oursText is not null,
            HasTheirs: theirsText is not null);
    }

    public Task<GitCommandResult> ResolveConflictUseOursAsync(string repositoryRoot, string path, CancellationToken cancellationToken = default) =>
        ResolveConflictSideAsync(repositoryRoot, path, "--ours", cancellationToken);

    public Task<GitCommandResult> ResolveConflictUseTheirsAsync(string repositoryRoot, string path, CancellationToken cancellationToken = default) =>
        ResolveConflictSideAsync(repositoryRoot, path, "--theirs", cancellationToken);

    public Task<GitCommandResult> MarkConflictResolvedAsync(string repositoryRoot, string path, CancellationToken cancellationToken = default) =>
        StageAsync(repositoryRoot, [path], cancellationToken);

    private async Task<GitCommandResult> ResolveConflictSideAsync(string repositoryRoot, string path, string sideFlag, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(path)) return new GitCommandResult(false, "Path is required.");
        var checkout = await RunAsync(["-C", repositoryRoot, "checkout", sideFlag, "--", path], null, cancellationToken).ConfigureAwait(false);
        if (checkout is not { ExitCode: 0 })
        {
            // Delete/modify conflict where the chosen side deleted the file: remove it from index & worktree.
            var stage = sideFlag == "--ours" ? ":2:" : ":3:";
            var checkObj = await RunAsync(["-C", repositoryRoot, "cat-file", "-e", stage + path], null, cancellationToken).ConfigureAwait(false);
            if (checkObj is not { ExitCode: 0 })
            {
                var rm = await RunAsync(["-C", repositoryRoot, "rm", "-f", "--", path], null, cancellationToken).ConfigureAwait(false);
                return rm is { ExitCode: 0 } ? GitCommandResult.Ok : (Failure(rm) ?? new GitCommandResult(false, "git rm failed."));
            }
            return Failure(checkout) ?? new GitCommandResult(false, "git checkout failed.");
        }
        return await StageAsync(repositoryRoot, [path], cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<string>> ListConflictedPathsAsync(string repositoryRoot, CancellationToken cancellationToken)
    {
        var result = await RunAsync(["-C", repositoryRoot, "diff", "--name-only", "--diff-filter=U", "-z"], null, cancellationToken).ConfigureAwait(false);
        if (result is not { ExitCode: 0 } || string.IsNullOrEmpty(result.StandardOutput)) return [];
        return result.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    private static string? ReadTrimmedFile(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path).Trim() : null;
        }
        catch
        {
            return null;
        }
    }

    private static int? ReadIntFile(string path) =>
        int.TryParse(ReadTrimmedFile(path), out var n) ? n : null;
}
