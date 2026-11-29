using Octopus.Core.Agents;

namespace Octopus.Agents;

/// <summary>Reads model choices from a native ACP session without sending a prompt.</summary>
public interface IAcpModelDiscovery
{
    Task<IReadOnlyList<AgentOption>> DiscoverAsync(
        AgentDefinition definition, string executable, IReadOnlyDictionary<string, string> environment,
        CancellationToken cancellationToken);
}
