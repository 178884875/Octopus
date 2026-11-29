using Octopus.Core.Terminals;
using Octopus.Platform;

namespace Octopus.Terminal.ShellIntegration;

/// <summary>Enriches interactive local shell <see cref="LaunchSpec"/> instances with OSC 133 shell integration hooks.</summary>
public static class ShellIntegrationPlanner
{
    public static LaunchSpec Enrich(ShellInfo shell, LaunchSpec spec, string scriptRootDirectory)
    {
        if (string.IsNullOrWhiteSpace(scriptRootDirectory)) return spec;

        var name = shell.Name.Trim().ToLowerInvariant();
        if (name == "zsh")
        {
            var zdotdir = ShellIntegrationScripts.MaterializeZshDirectory(scriptRootDirectory);
            var env = CopyEnv(spec.Environment);
            if (env.TryGetValue("ZDOTDIR", out var orig) && !string.IsNullOrWhiteSpace(orig) && !string.Equals(orig, zdotdir, StringComparison.Ordinal))
            {
                env["OCTOPUS_ORIG_ZDOTDIR"] = orig;
            }
            env["OCTOPUS_ZDOTDIR"] = zdotdir;
            env["ZDOTDIR"] = zdotdir;
            env["OCTOPUS_SHELL_INTEGRATION"] = "1";
            return spec with { Environment = env };
        }

        if (name == "bash")
        {
            var script = ShellIntegrationScripts.MaterializeBashScript(scriptRootDirectory);
            var env = CopyEnv(spec.Environment);
            env["OCTOPUS_SHELL_INTEGRATION"] = "1";
            // Bash ignores --init-file when -l/--login is passed; our init script sources login profiles itself.
            var args = new List<string> { "--init-file", script };
            return spec with { Arguments = args, Environment = env };
        }

        if (shell.Kind == ShellKind.Fish || name == "fish")
        {
            var script = ShellIntegrationScripts.MaterializeFishScript(scriptRootDirectory);
            var env = CopyEnv(spec.Environment);
            env["OCTOPUS_SHELL_INTEGRATION"] = "1";
            var quoted = script.Replace("'", "\\'", StringComparison.Ordinal);
            var args = new List<string>(spec.Arguments) { "-C", $"source '{quoted}'" };
            return spec with { Arguments = args, Environment = env };
        }

        if (shell.Kind == ShellKind.PowerShell || name is "pwsh" or "powershell")
        {
            var script = ShellIntegrationScripts.MaterializePowerShellScript(scriptRootDirectory);
            var env = CopyEnv(spec.Environment);
            env["OCTOPUS_SHELL_INTEGRATION"] = "1";
            var quoted = script.Replace("'", "''", StringComparison.Ordinal);
            var args = new List<string>(spec.Arguments) { "-NoExit", "-Command", $". '{quoted}'" };
            return spec with { Arguments = args, Environment = env };
        }

        return spec;
    }

    private static Dictionary<string, string> CopyEnv(IReadOnlyDictionary<string, string> source) =>
        new(source, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
}
