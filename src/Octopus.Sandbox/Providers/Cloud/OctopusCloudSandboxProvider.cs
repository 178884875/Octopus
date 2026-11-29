using Octopus.Core.Sandboxes;
using Octopus.Terminal;

namespace Octopus.Sandbox.Providers.Cloud;

/// <summary>
/// Capability descriptor for official Octopus Cloud managed hosts.
/// Official Octopus Cloud provides a free single-instance containerized cloud workspace (2C/4G/20G) via Octopus.Host
/// and intentionally does not provision per-worktree sandboxes.
/// </summary>
public sealed class OctopusCloudSandboxProvider : ISandboxProvider
{
    public const string UnsupportedPerWorktreeMessage =
        "Official Octopus Cloud currently runs as a single managed cloud host and does not support per-worktree sandboxes. " +
        "Use a local container provider (Docker, Podman, Apple Container) or a self-hosted OpenSandbox profile for 1-worktree-1-sandbox isolation.";

    public SandboxProviderKind Kind => SandboxProviderKind.OctopusCloud;

    public SandboxProviderCapabilities Capabilities => SandboxProviderCapabilities.For(SandboxProviderKind.OctopusCloud);

    public Task<SandboxDetectionResult> DetectAsync(
        string? endpointOverride = null,
        string? apiKey = null,
        string? sshHost = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new SandboxDetectionResult(
            Kind,
            Available: true,
            Version: "Octopus Cloud (Single Host)",
            Detail: UnsupportedPerWorktreeMessage));

    public Task<SandboxInstanceInfo> EnsureInstanceAsync(
        SandboxInstanceSpec spec,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException(UnsupportedPerWorktreeMessage);

    public Task<SandboxInstanceInfo?> InspectInstanceAsync(
        SandboxProfile profile,
        string instanceId,
        string? apiKey = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<SandboxInstanceInfo?>(null);

    public Task StopInstanceAsync(
        SandboxProfile profile,
        string instanceId,
        string? apiKey = null,
        CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task DestroyInstanceAsync(
        SandboxProfile profile,
        string instanceId,
        string? apiKey = null,
        CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task<IReadOnlyList<SandboxInstanceInfo>> ListManagedInstancesAsync(
        SandboxProfile profile,
        string? apiKey = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SandboxInstanceInfo>>([]);

    public Task<ITerminalConnection> AttachTerminalAsync(
        SandboxProfile profile,
        string instanceId,
        SandboxExecSpec exec,
        int columns,
        int rows,
        string? apiKey = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException(UnsupportedPerWorktreeMessage);
}
