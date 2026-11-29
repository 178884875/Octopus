using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.Core.Agents;
using Octopus.Core.Settings;

namespace Octopus.Acp.Process;

/// <summary>Uses the native adapter's session model catalog without prompting or installing anything.</summary>
internal sealed class AcpModelDiscovery(AcpLaunchResolver resolver, IAcpSessionFactory sessions) : IAcpModelDiscovery
{
    public async Task<IReadOnlyList<AgentOption>> DiscoverAsync(
        AgentDefinition definition, string executable, IReadOnlyDictionary<string, string> environment,
        CancellationToken cancellationToken)
    {
        if (definition.Acp is not { } acp
            || !string.Equals(acp.Mode, "native", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(acp.Transport, "stdio", StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        var directory = Directory.CreateTempSubdirectory("octopus-models-");
        try
        {
            var settings = new AgentSettings { AcpAdapterPolicy = AcpAdapterPolicy.NativeOnly, UseSystemProxy = false };
            var installation = File.Exists(executable) ? new AgentInstallation { AgentId = definition.Id, Path = executable } : null;
            if (installation is null && !string.IsNullOrWhiteSpace(executable))
            {
                settings.Profiles[definition.Id] = new AgentProfile { Command = executable };
            }
            var plan = await resolver.ResolveAsync(definition, installation, settings, directory.FullName, PermissionModes.Default,
                cancellationToken: cancellationToken, launchEnv: environment).ConfigureAwait(false);
            await using var session = sessions.Create(plan, new AcpSessionCallbacks
            {
                EnableFormElicitation = false,
                EnableUrlElicitation = false,
                EnableTerminalAuth = false,
            });
            var started = await session.StartAsync(directory.FullName, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            return ReadOptions(started);
        }
        finally
        {
            // Never delete anything the subprocess may have written in this directory.
            try { directory.Delete(); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal static IReadOnlyList<AgentOption> ReadOptions(AcpSessionStartResult started)
    {
        var choices = started.ConfigOptions.FirstOrDefault(option =>
            (option.Category == "model" || option.Id == "model") && option.Type == "select")?.Options;
        var options = choices is { Count: > 0 }
            ? choices.Select(choice => new AgentOption { Id = choice.Value, Label = choice.Name, Note = choice.Description })
            : (started.Models?.AvailableModels ?? []).Select(model =>
                new AgentOption { Id = model.ModelId, Label = model.Name, Note = model.Description });
        return options.Where(option => !string.IsNullOrWhiteSpace(option.Id))
            .DistinctBy(option => option.Id, StringComparer.Ordinal).ToArray();
    }
}
