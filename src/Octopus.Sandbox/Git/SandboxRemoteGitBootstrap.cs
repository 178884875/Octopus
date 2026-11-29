namespace Octopus.Sandbox.Git;

/// <summary>
/// Discovers sanitized Git remote URL and branch metadata for remote/cloud sandboxes (where local bind mounts are not
/// available) while stripping any embedded HTTP(S) credentials so host tokens never leak into containers.
/// </summary>
public static class SandboxRemoteGitBootstrap
{
    public sealed record RemoteGitContext(string? SanitizedOriginUrl, string? Branch);

    public static RemoteGitContext Resolve(string? workingDirectory, string? explicitBranch = null)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory))
        {
            return new RemoteGitContext(null, explicitBranch);
        }

        var configPath = FindGitConfigPath(workingDirectory);
        var rawOrigin = configPath is not null ? TryReadOriginUrl(configPath) : null;
        var sanitized = rawOrigin is not null ? SanitizeRemoteUrl(rawOrigin) : null;
        return new RemoteGitContext(sanitized, string.IsNullOrWhiteSpace(explicitBranch) ? null : explicitBranch.Trim());
    }

    /// <summary>Strips embedded <c>user:password@</c> from HTTP(S) remote URLs so tokens never leak into containers.</summary>
    public static string SanitizeRemoteUrl(string rawUrl)
    {
        var trimmed = rawUrl.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return trimmed;
        }

        if (uri.Scheme is not ("http" or "https"))
        {
            return trimmed;
        }

        if (string.IsNullOrEmpty(uri.UserInfo))
        {
            return trimmed;
        }

        var builder = new UriBuilder(uri) { UserName = "", Password = "" };
        return builder.Uri.GetComponents(UriComponents.AbsoluteUri, UriFormat.Unescaped);
    }

    /// <summary>
    /// Builds an idempotent shell command that clones the sanitized origin repository and checks out the target branch
    /// into <paramref name="containerWorkdir"/> when running inside a remote/cloud sandbox without local bind mounts.
    /// </summary>
    public static string? BuildAutoCloneInitCommand(RemoteGitContext ctx, string containerWorkdir)
    {
        if (string.IsNullOrWhiteSpace(ctx.SanitizedOriginUrl))
        {
            return null;
        }

        var dir = string.IsNullOrWhiteSpace(containerWorkdir) ? "/workspace" : containerWorkdir.Trim();
        var qDir = QuoteSh(dir);
        var qUrl = QuoteSh(ctx.SanitizedOriginUrl);
        var branchArgs = string.IsNullOrWhiteSpace(ctx.Branch)
            ? ""
            : $" --branch {QuoteSh(ctx.Branch)}";

        return $"if [ ! -d {qDir}/.git ]; then git clone --depth 1{branchArgs} {qUrl} {qDir} || git clone --depth 1 {qUrl} {qDir} || true; fi";
    }

    private static string QuoteSh(string value) =>
        "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static string? FindGitConfigPath(string workingDirectory)
    {
        var dotGit = Path.Combine(workingDirectory, ".git");
        if (Directory.Exists(dotGit))
        {
            var cfg = Path.Combine(dotGit, "config");
            return File.Exists(cfg) ? cfg : null;
        }

        if (File.Exists(dotGit))
        {
            var gitDir = SandboxGitMountHelper.TryReadGitDirPointer(dotGit, workingDirectory);
            if (!string.IsNullOrWhiteSpace(gitDir))
            {
                var common = SandboxGitMountHelper.ResolveCommonGitDir(gitDir);
                if (!string.IsNullOrWhiteSpace(common))
                {
                    var cfg = Path.Combine(common, "config");
                    if (File.Exists(cfg))
                    {
                        return cfg;
                    }
                }
            }
        }

        return null;
    }

    private static string? TryReadOriginUrl(string configPath)
    {
        try
        {
            var inOrigin = false;
            foreach (var rawLine in File.ReadLines(configPath))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line[0] is '#' or ';')
                {
                    continue;
                }
                if (line.StartsWith('[') && line.EndsWith(']'))
                {
                    inOrigin = line.Equals("[remote \"origin\"]", StringComparison.OrdinalIgnoreCase);
                    continue;
                }
                if (inOrigin && line.StartsWith("url", StringComparison.OrdinalIgnoreCase))
                {
                    var eq = line.IndexOf('=');
                    if (eq > 0)
                    {
                        var url = line[(eq + 1)..].Trim();
                        if (url.Length > 0)
                        {
                            return url;
                        }
                    }
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
        return null;
    }
}
