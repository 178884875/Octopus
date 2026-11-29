using System.Globalization;

namespace Octopus.Git;

/// <summary>Branch-to-branch comparison and selective file checkout for parallel worktree convergence.</summary>
public sealed partial class GitService
{
    public async Task<GitBranchDiffSummary?> GetBranchDiffSummaryAsync(
        string repositoryRoot,
        string baseRef,
        string headRef,
        bool useThreeDot = true,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(baseRef) || string.IsNullOrWhiteSpace(headRef)) return null;
        var trimmedBase = baseRef.Trim();
        var trimmedHead = headRef.Trim();

        var range = useThreeDot ? $"{trimmedBase}...{trimmedHead}" : $"{trimmedBase}..{trimmedHead}";

        var countsTask = RunAsync(
            ["-C", repositoryRoot, "rev-list", "--left-right", "--count", $"{trimmedBase}...{trimmedHead}"],
            null,
            cancellationToken);
        var numstatTask = RunAsync(
            ["-C", repositoryRoot, "diff", "--numstat", "-M", range],
            null,
            cancellationToken);
        var nameStatusTask = RunAsync(
            ["-C", repositoryRoot, "diff", "--name-status", "-M", range],
            null,
            cancellationToken);

        await Task.WhenAll(countsTask, numstatTask, nameStatusTask).ConfigureAwait(false);

        var counts = await countsTask.ConfigureAwait(false);
        var numstat = await numstatTask.ConfigureAwait(false);
        var nameStatus = await nameStatusTask.ConfigureAwait(false);

        if (numstat is not { Succeeded: true } && nameStatus is not { Succeeded: true }) return null;

        var behind = 0;
        var ahead = 0;
        if (counts is { Succeeded: true })
        {
            var parts = counts.StandardOutput.Trim().Split(['\t', ' '], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
            {
                _ = int.TryParse(parts[0], CultureInfo.InvariantCulture, out behind);
                _ = int.TryParse(parts[1], CultureInfo.InvariantCulture, out ahead);
            }
        }

        var kinds = new Dictionary<string, (GitChangeKind Kind, string? OriginalPath)>(StringComparer.Ordinal);
        if (nameStatus is { Succeeded: true })
        {
            foreach (var rawLine in nameStatus.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var line = rawLine.TrimEnd('\r');
                var cols = line.Split('\t');
                if (cols.Length < 2) continue;
                var status = cols[0];
                var kind = ParseDiffStatusKind(status);
                if (kind == GitChangeKind.Renamed && cols.Length >= 3)
                {
                    kinds[cols[2]] = (kind, cols[1]);
                }
                else
                {
                    kinds[cols[1]] = (kind, null);
                }
            }
        }

        var files = new List<GitBranchDiffFile>();
        var totalAdded = 0;
        var totalDeleted = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);

        if (numstat is { Succeeded: true })
        {
            foreach (var rawLine in numstat.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var line = rawLine.TrimEnd('\r');
                var cols = line.Split('\t');
                if (cols.Length < 3) continue;

                var added = int.TryParse(cols[0], CultureInfo.InvariantCulture, out var a) ? a : 0;
                var deleted = int.TryParse(cols[1], CultureInfo.InvariantCulture, out var d) ? d : 0;
                var path = NormalizeNumstatPath(cols[2]);

                var (kind, originalPath) = kinds.TryGetValue(path, out var info)
                    ? info
                    : (GitChangeKind.Modified, null);

                seen.Add(path);
                totalAdded += added;
                totalDeleted += deleted;
                files.Add(new GitBranchDiffFile(path, kind, added, deleted, originalPath));
            }
        }

        foreach (var (path, (kind, originalPath)) in kinds)
        {
            if (seen.Contains(path)) continue;
            files.Add(new GitBranchDiffFile(path, kind, 0, 0, originalPath));
        }

        return new GitBranchDiffSummary(trimmedBase, trimmedHead, ahead, behind, totalAdded, totalDeleted, files);
    }

    public async Task<GitFileDiff?> GetRefFileDiffAsync(
        string repositoryRoot,
        string baseRef,
        string headRef,
        string path,
        string? originalPath = null,
        bool useThreeDot = true,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(baseRef) || string.IsNullOrWhiteSpace(headRef) || string.IsNullOrWhiteSpace(path)) return null;
        var range = useThreeDot ? $"{baseRef.Trim()}...{headRef.Trim()}" : $"{baseRef.Trim()}..{headRef.Trim()}";
        string[] paths = originalPath is not null ? ["--", originalPath, path] : ["--", path];
        var diff = await RunAsync(["-C", repositoryRoot, "diff", .. DiffOptions, range, .. paths], null, cancellationToken).ConfigureAwait(false);
        return diff is { Succeeded: true } ? GitDiffParser.Parse(diff.StandardOutput) : null;
    }

    public async Task<GitFileDiffPair?> GetRefFileDiffPairAsync(
        string repositoryRoot,
        string baseRef,
        string headRef,
        string path,
        string? originalPath = null,
        bool useThreeDot = true,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(baseRef) || string.IsNullOrWhiteSpace(headRef) || string.IsNullOrWhiteSpace(path)) return null;
        var trimmedBase = baseRef.Trim();
        var trimmedHead = headRef.Trim();

        var effectiveBase = trimmedBase;
        if (useThreeDot)
        {
            var mb = await RunAsync(["-C", repositoryRoot, "merge-base", trimmedBase, trimmedHead], null, cancellationToken).ConfigureAwait(false);
            if (mb is { Succeeded: true } && !string.IsNullOrWhiteSpace(mb.StandardOutput))
            {
                effectiveBase = mb.StandardOutput.Trim();
            }
        }

        var oldPath = originalPath ?? path;
        var orig = await ReadGitObjectTextAsync(repositoryRoot, $"{effectiveBase}:{oldPath}", cancellationToken).ConfigureAwait(false);
        if (orig is null) return null;
        var mod = await ReadGitObjectTextAsync(repositoryRoot, $"{trimmedHead}:{path}", cancellationToken).ConfigureAwait(false);
        return mod is null ? null : new GitFileDiffPair(orig, mod, CanEditModified: false);
    }

    public async Task<GitCommandResult> CheckoutFilesFromRefAsync(
        string repositoryRoot,
        string sourceRef,
        IReadOnlyList<string> paths,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceRef)) return new GitCommandResult(false, "Source ref is required.");
        if (paths is null || paths.Count == 0) return new GitCommandResult(false, "At least one file path is required.");

        var trimmedRef = sourceRef.Trim();
        var existingInRef = new List<string>();
        var deletedInRef = new List<string>();

        foreach (var rawPath in paths)
        {
            if (string.IsNullOrWhiteSpace(rawPath)) continue;
            var path = rawPath.Trim();
            var exists = await RunAsync(["-C", repositoryRoot, "cat-file", "-e", $"{trimmedRef}:{path}"], null, cancellationToken).ConfigureAwait(false);
            if (exists is { Succeeded: true })
            {
                existingInRef.Add(path);
            }
            else
            {
                deletedInRef.Add(path);
            }
        }

        if (existingInRef.Count > 0)
        {
            var checkout = await RunLongAsync(["-C", repositoryRoot, "checkout", trimmedRef, "--", .. existingInRef], cancellationToken).ConfigureAwait(false);
            if (!checkout.Succeeded) return checkout;
        }

        if (deletedInRef.Count > 0)
        {
            var rm = await RunLongAsync(["-C", repositoryRoot, "rm", "--ignore-unmatch", "--force", "--", .. deletedInRef], cancellationToken).ConfigureAwait(false);
            if (!rm.Succeeded) return rm;
        }

        return new GitCommandResult(true, null);
    }

    private static GitChangeKind ParseDiffStatusKind(string status) => status.Length == 0
        ? GitChangeKind.Modified
        : status[0] switch
        {
            'A' => GitChangeKind.Added,
            'D' => GitChangeKind.Deleted,
            'R' => GitChangeKind.Renamed,
            'U' => GitChangeKind.Conflicted,
            _ => GitChangeKind.Modified,
        };

    private static string NormalizeNumstatPath(string raw)
    {
        // git diff --numstat formats renames as "dir/{old => new}/file" or "old => new".
        var arrow = raw.IndexOf(" => ", StringComparison.Ordinal);
        if (arrow < 0) return raw;
        var openBrace = raw.IndexOf('{');
        var closeBrace = raw.IndexOf('}');
        if (openBrace >= 0 && closeBrace > arrow)
        {
            var prefix = raw[..openBrace];
            var newSegment = raw[(arrow + 4)..closeBrace];
            var suffix = raw[(closeBrace + 1)..];
            return (prefix + newSegment + suffix).Replace("//", "/", StringComparison.Ordinal);
        }
        return raw[(arrow + 4)..];
    }
}
