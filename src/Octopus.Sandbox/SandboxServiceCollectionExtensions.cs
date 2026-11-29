using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Sandbox.Providers.AppleContainer;
using Octopus.Sandbox.Providers.Cloud;
using Octopus.Sandbox.Providers.Docker;
using Octopus.Sandbox.Providers.OpenSandbox;
using Octopus.Sandbox.Providers.Podman;
using Octopus.Sandbox.Providers.RemoteDocker;
using Octopus.Sandbox.Security;
using Octopus.Sandbox.Signals;

namespace Octopus.Sandbox;

/// <summary>DI registration for the Octopus multi-provider sandbox subsystem.</summary>
public static class SandboxServiceCollectionExtensions
{
    public static IServiceCollection AddOctopusSandbox(this IServiceCollection services)
    {
        services.AddSingleton<ISandboxProvider, DockerSandboxProvider>();
        services.AddSingleton<ISandboxProvider, PodmanSandboxProvider>();
        services.AddSingleton<ISandboxProvider, AppleContainerSandboxProvider>();
        services.AddSingleton<ISandboxProvider, RemoteDockerSandboxProvider>();
        services.AddSingleton<ISandboxProvider, OpenSandboxProvider>();
        services.AddSingleton<ISandboxProvider, OctopusCloudSandboxProvider>();
        services.TryAddSingleton<SandboxSignalBridge>();
        services.TryAddSingleton<SandboxEgressProxy>();
        services.TryAddSingleton<ISandboxManager, SandboxManager>();
        return services;
    }
}
