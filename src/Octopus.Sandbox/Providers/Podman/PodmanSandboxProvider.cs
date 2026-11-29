using Octopus.Core.Sandboxes;
using Octopus.Sandbox.Providers.Docker;

namespace Octopus.Sandbox.Providers.Podman;

/// <summary>
/// Local Podman sandbox provider using Podman's Docker-compatible REST socket API.
/// </summary>
public sealed class PodmanSandboxProvider : DockerSandboxProvider
{
    public PodmanSandboxProvider()
    {
    }

    internal PodmanSandboxProvider(Func<string?, DockerEngineClient> clientFactory) : base(clientFactory)
    {
    }

    public override SandboxProviderKind Kind => SandboxProviderKind.Podman;

    protected override bool IsPodman => true;
}
