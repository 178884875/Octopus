using Octopus.Core.Sandboxes;

namespace Octopus.Sandbox.Git;

/// <summary>
/// Resolves Git worktree metadata mounts so <c>git status / diff / commit</c> work cleanly inside local containers
/// when <see cref="SandboxGitMountMode.WorktreeGitEnabled"/> is selected, or stays isolated on the host under
/// <see cref="SandboxGitMountMode.HostGitOnly"/>.
/// </summary>
public static class SandboxGitMountHelper
{
    /// <summary>
    /// Computes any extra bind mounts needed for Git inside a local container for <paramref name="workingDirectory"/>.
    /// For a Git worktree, the <c>.git</c> file contains <c>gitdir: &lt;mainRepo&gt;/.git/worktrees/&lt;name&gt;</c>.
    /// Mounting the main <c>.git</c> directory at its identical absolute POSIX path allows Git inside the container to
    /// resolve the worktree pointer without exposing any other host files outside <c>.git</c>.
    /// </summary>
    public static IReadOnlyList<SandboxBindMount> ResolveWorktreeGitMounts(
        string workingDirectory,
        SandboxGitMountMode mode)
    {
        if (mode == SandboxGitMountMode.HostGitOnly || string.IsNullOrWhiteSpace(workingDirectory))
        {
            return [];
        }

        var dotGitPath = Path.Combine(workingDirectory, ".git");
        if (!File.Exists(dotGitPath))
        {
            // Regular repository (.git is a directory inside workingDirectory) or non-git folder: already mounted.
            return [];
        }

        var gitDir = TryReadGitDirPointer(dotGitPath, workingDirectory);
        if (string.IsNullOrWhiteSpace(gitDir))
        {
            return [];
        }

        // A worktree gitdir lives at <mainRepo>/.git/worktrees/<name>; its commondir is <mainRepo>/.git.
        var commonGitDir = ResolveCommonGitDir(gitDir);
        if (string.IsNullOrWhiteSpace(commonGitDir) || !Directory.Exists(commonGitDir))
        {
            return [];
        }

        var containerPath = ToContainerPosixPath(commonGitDir);
        return [new SandboxBindMount(commonGitDir, containerPath, ReadOnly: false)];
    }

    internal static string? TryReadGitDirPointer(string dotGitFilePath, string baseDirectory)
    {
        try
        {
            foreach (var rawLine in File.ReadLines(dotGitFilePath))
            {
                var line = rawLine.Trim();
                if (!line.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var target = line["gitdir:".Length..].Trim();
                if (target.Length == 0)
                {
                    return null;
                }

                return Path.IsPathFullyQualified(target)
                    ? Path.GetFullPath(target)
                    : Path.GetFullPath(Path.Combine(baseDirectory, target));
            }
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }

        return null;
    }

    internal static string? ResolveCommonGitDir(string gitDir)
    {
        var commondirFile = Path.Combine(gitDir, "commondir");
        if (File.Exists(commondirFile))
        {
            try
            {
                var relative = File.ReadAllText(commondirFile).Trim();
                if (!string.IsNullOrWhiteSpace(relative))
                {
                    return Path.IsPathFullyQualified(relative)
                        ? Path.GetFullPath(relative)
                        : Path.GetFullPath(Path.Combine(gitDir, relative));
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        // Standard layout: <repo>/.git/worktrees/<name> -> climb two levels to <repo>/.git.
        var parent = Directory.GetParent(gitDir);
        if (parent is not null && string.Equals(parent.Name, "worktrees", StringComparison.OrdinalIgnoreCase))
        {
            return parent.Parent?.FullName;
        }

        return gitDir;
    }

    private static string ToContainerPosixPath(string hostPath)
    {
        var normalized = hostPath.Replace('\\', '/');
        if (normalized.Length >= 2 && normalized[1] == ':')
        {
            // Windows drive path (e.g. C:/repo/.git -> /mnt/c/repo/.git).
            var drive = char.ToLowerInvariant(normalized[0]);
            return $"/mnt/{drive}{normalized[2..]}";
        }
        return normalized.StartsWith('/') ? normalized : "/" + normalized;
    }
}
