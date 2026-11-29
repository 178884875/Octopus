using Octopus.Core.Sandboxes;

namespace Octopus.Sandbox.Security;

/// <summary>
/// Enforces sandbox isolation guardrails: blocks mounting sensitive host directories (<c>~/.ssh</c>, <c>~/.aws</c>,
/// <c>~/.octopus</c>, keychains, etc.) and filters host environment variables through an explicit allowlist.
/// </summary>
public static class SandboxSecurityBuilder
{
    private static readonly string[] SensitiveHomeSegments =
    [
        ".ssh",
        ".aws",
        ".kube",
        ".gnupg",
        ".octopus",
        ".claude",
        ".codex",
        ".gemini",
        ".config/gh",
        ".config/gcloud",
        ".azure",
        ".docker",
        "Library/Keychains",
        "AppData/Roaming/Microsoft/Credentials",
        "AppData/Local/Microsoft/Credentials",
    ];

    private static readonly string[] SensitiveSystemPrefixes =
    [
        "/etc/shadow",
        "/etc/gshadow",
        "/etc/sudoers",
        "/var/run/docker.sock",
        "/run/docker.sock",
    ];

    private static readonly HashSet<string> SafeDefaultHostEnvKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "TERM",
        "COLORTERM",
        "LANG",
        "LC_ALL",
        "TZ",
    };

    /// <summary>Returns true when <paramref name="hostPath"/> points to or inside a sensitive credential/system path.</summary>
    public static bool IsSensitiveHostPath(string hostPath, string? homeDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(hostPath))
        {
            return true;
        }

        var normalized = NormalizeForCompare(hostPath);
        if (normalized.Length == 0)
        {
            return true;
        }

        // Reject mounting root or the entire user home directory.
        var home = NormalizeForCompare(string.IsNullOrWhiteSpace(homeDirectory)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : homeDirectory);

        if (normalized is "/" or "c:/" or "c:")
        {
            return true;
        }

        if (!string.IsNullOrEmpty(home))
        {
            if (PathsEqual(normalized, home))
            {
                return true;
            }

            foreach (var segment in SensitiveHomeSegments)
            {
                var blocked = CombineNormalized(home, segment);
                if (IsSameOrChild(normalized, blocked))
                {
                    return true;
                }
            }
        }

        foreach (var sysPrefix in SensitiveSystemPrefixes)
        {
            if (IsSameOrChild(normalized, sysPrefix))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Builds validated mounts for a container, enforcing sensitive path blocking when enabled.</summary>
    public static IReadOnlyList<SandboxBindMount> BuildValidatedMounts(
        string workingDirectory,
        SandboxMountPolicy policy,
        IReadOnlyList<SandboxBindMount>? gitMounts = null,
        string? homeDirectory = null)
    {
        var mounts = new List<SandboxBindMount>();
        var seenContainerPaths = new HashSet<string>(StringComparer.Ordinal);

        if (policy.BlockSensitiveHostPaths && IsSensitiveHostPath(workingDirectory, homeDirectory))
        {
            throw new InvalidOperationException(
                $"Refusing to mount sensitive host directory '{workingDirectory}' into a sandbox.");
        }

        var workdir = string.IsNullOrWhiteSpace(policy.ContainerWorkdir) ? "/workspace" : policy.ContainerWorkdir.Trim();
        mounts.Add(new SandboxBindMount(Path.GetFullPath(workingDirectory), workdir, ReadOnly: false));
        seenContainerPaths.Add(workdir);

        if (gitMounts is not null)
        {
            foreach (var mount in gitMounts)
            {
                if (policy.BlockSensitiveHostPaths && IsSensitiveHostPath(mount.HostPath, homeDirectory))
                {
                    throw new InvalidOperationException(
                        $"Refusing to mount sensitive host directory '{mount.HostPath}' into a sandbox.");
                }
                if (seenContainerPaths.Add(mount.ContainerPath))
                {
                    mounts.Add(mount);
                }
            }
        }

        if (policy.ReadOnlyExtraMounts is { Count: > 0 })
        {
            foreach (var (hostPath, containerPath) in policy.ReadOnlyExtraMounts)
            {
                if (string.IsNullOrWhiteSpace(hostPath) || string.IsNullOrWhiteSpace(containerPath))
                {
                    continue;
                }
                if (policy.BlockSensitiveHostPaths && IsSensitiveHostPath(hostPath, homeDirectory))
                {
                    throw new InvalidOperationException(
                        $"Refusing to mount sensitive host directory '{hostPath}' into a sandbox.");
                }
                var target = containerPath.Trim();
                if (!target.StartsWith('/'))
                {
                    target = "/" + target;
                }
                if (seenContainerPaths.Add(target))
                {
                    mounts.Add(new SandboxBindMount(Path.GetFullPath(hostPath), target, ReadOnly: true));
                }
            }
        }

        return mounts;
    }

    /// <summary>
    /// Filters host environment variables through the profile allowlist, merges explicit static variables,
    /// and rewrites loopback proxy URLs to <paramref name="containerHostAlias"/> when provided.
    /// </summary>
    public static Dictionary<string, string> BuildEnvironment(
        SandboxProfile profile,
        IReadOnlyDictionary<string, string>? hostEnvironment = null,
        IReadOnlyDictionary<string, string>? sessionOverrides = null,
        string? containerHostAlias = "host.docker.internal")
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["TERM"] = "xterm-256color",
            ["COLORTERM"] = "truecolor",
            ["OCTOPUS_SANDBOX"] = "1",
            ["OCTOPUS_SANDBOX_PROVIDER"] = profile.ProviderKind.ToString().ToLowerInvariant(),
        };

        var allowlist = new HashSet<string>(SafeDefaultHostEnvKeys, StringComparer.OrdinalIgnoreCase);
        foreach (var key in profile.EnvAllowlist)
        {
            if (!string.IsNullOrWhiteSpace(key))
            {
                allowlist.Add(key.Trim());
            }
        }

        if (hostEnvironment is not null)
        {
            foreach (var (key, value) in hostEnvironment)
            {
                if (allowlist.Contains(key) && value is not null)
                {
                    result[key] = value;
                }
            }
        }

        foreach (var (key, value) in profile.ExtraEnv)
        {
            if (!string.IsNullOrWhiteSpace(key))
            {
                result[key.Trim()] = value ?? "";
            }
        }

        if (sessionOverrides is not null)
        {
            foreach (var (key, value) in sessionOverrides)
            {
                if (!string.IsNullOrWhiteSpace(key) && value is not null)
                {
                    result[key.Trim()] = RewriteLoopbackForContainer(value, containerHostAlias);
                }
            }
        }

        return result;
    }

    /// <summary>Rewrites <c>http://127.0.0.1:PORT</c> or <c>http://localhost:PORT</c> URLs so containers can reach host-side local proxies.</summary>
    public static string RewriteLoopbackForContainer(string value, string? containerHostAlias)
    {
        if (string.IsNullOrWhiteSpace(value)
            || string.IsNullOrWhiteSpace(containerHostAlias)
            || !Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || (uri.Scheme is not ("http" or "https")))
        {
            return value;
        }

        if (!uri.Host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
            && !uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return value;
        }

        var builder = new UriBuilder(uri) { Host = containerHostAlias };
        return builder.Uri.GetComponents(UriComponents.AbsoluteUri, UriFormat.Unescaped).TrimEnd('/');
    }

    private static string NormalizeForCompare(string path)
    {
        var trimmed = path.Trim();
        if (trimmed.Length == 0)
        {
            return "";
        }
        try
        {
            trimmed = Path.GetFullPath(trimmed);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // Fall back to raw trimmed string when path cannot be canonicalized.
        }
        return trimmed.Replace('\\', '/').TrimEnd('/');
    }

    private static string CombineNormalized(string root, string segment) =>
        root.TrimEnd('/') + "/" + segment.TrimStart('/');

    private static bool PathsEqual(string a, string b) =>
        string.Equals(a, b, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

    private static bool IsSameOrChild(string candidate, string prefix)
    {
        var cmp = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return candidate.Equals(prefix, cmp)
            || candidate.StartsWith(prefix + "/", cmp);
    }
}
