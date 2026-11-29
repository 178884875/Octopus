using Octopus.Core.Projects;
using Octopus.Core.Sandboxes;
using Octopus.Sandbox.DevContainer;
using Octopus.Terminal;

namespace Octopus.Sandbox;

/// <summary>Labels applied to every sandbox instance managed by Octopus.</summary>
public static class SandboxLabels
{
    public const string Managed = "octopus.managed";
    public const string ManagedValue = "true";
    public const string ProjectId = "octopus.project";
    public const string WorkspaceId = "octopus.workspace";
    public const string ProfileId = "octopus.profile";
}

/// <summary>Result of probing whether a sandbox provider is installed and reachable.</summary>
public sealed record SandboxDetectionResult(
    SandboxProviderKind Kind,
    bool Available,
    string? Version = null,
    string? Endpoint = null,
    string? Detail = null);

/// <summary>Validated host-to-container bind mount specification.</summary>
public sealed record SandboxBindMount(
    string HostPath,
    string ContainerPath,
    bool ReadOnly = false);

/// <summary>Fully resolved specification used by a provider to create or start a sandbox instance.</summary>
public sealed record SandboxInstanceSpec(
    string InstanceName,
    string ProjectId,
    string? WorkspaceId,
    string ProfileId,
    SandboxProfile Profile,
    string HostWorkingDirectory,
    string ContainerWorkdir,
    string Image,
    string Shell,
    SandboxNetworkPolicy NetworkPolicy,
    SandboxGitMountMode GitMountMode,
    SandboxResourceLimits Resources,
    IReadOnlyList<int> ExposedPorts,
    IReadOnlyList<SandboxBindMount> Mounts,
    IReadOnlyDictionary<string, string> Environment,
    IReadOnlyList<string> InitCommands,
    IReadOnlyDictionary<string, string> Labels,
    string? ApiKey = null,
    string? ExistingInstanceId = null);

/// <summary>Live runtime information returned by a provider for an instance.</summary>
public sealed record SandboxInstanceInfo(
    string InstanceId,
    SandboxProviderKind ProviderKind,
    SandboxInstanceState State,
    IReadOnlyList<SandboxPortMapping> PortMappings,
    string ContainerWorkdir,
    IReadOnlyDictionary<string, string>? Labels = null,
    string? Detail = null);

/// <summary>Command executed inside a running sandbox instance via PTY.</summary>
public sealed record SandboxExecSpec(
    IReadOnlyList<string> Command,
    string WorkingDirectory,
    IReadOnlyDictionary<string, string> Environment,
    string? User = null);

/// <summary>Outcome of ensuring a sandbox instance is ready for a project or worktree.</summary>
public sealed record SandboxEnsureResult(
    bool Succeeded,
    SandboxInstanceInfo? Instance = null,
    SandboxProfile? Profile = null,
    string? Error = null,
    bool UnsupportedByProvider = false);

/// <summary>Bidirectional non-TTY stdio stream attached to a process inside a running sandbox (used for ACP JSON-RPC).</summary>
public interface ISandboxStdioConnection : IAsyncDisposable
{
    Task WriteStdinAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default);

    Task ReadLoopAsync(
        Action<ReadOnlyMemory<byte>> onStdout,
        Action<ReadOnlyMemory<byte>> onStderr,
        CancellationToken cancellationToken = default);

    Task<int?> WaitForExitAsync(CancellationToken cancellationToken = default);
}

/// <summary>Pluggable runtime backend for creating, inspecting, destroying, and attaching PTYs to sandboxes.</summary>
public interface ISandboxProvider
{
    SandboxProviderKind Kind { get; }

    SandboxProviderCapabilities Capabilities { get; }

    Task<SandboxDetectionResult> DetectAsync(
        string? endpointOverride = null,
        string? apiKey = null,
        string? sshHost = null,
        CancellationToken cancellationToken = default);

    Task<SandboxInstanceInfo> EnsureInstanceAsync(
        SandboxInstanceSpec spec,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default);

    Task<SandboxInstanceInfo?> InspectInstanceAsync(
        SandboxProfile profile,
        string instanceId,
        string? apiKey = null,
        CancellationToken cancellationToken = default);

    Task StopInstanceAsync(
        SandboxProfile profile,
        string instanceId,
        string? apiKey = null,
        CancellationToken cancellationToken = default);

    Task DestroyInstanceAsync(
        SandboxProfile profile,
        string instanceId,
        string? apiKey = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SandboxInstanceInfo>> ListManagedInstancesAsync(
        SandboxProfile profile,
        string? apiKey = null,
        CancellationToken cancellationToken = default);

    Task<ITerminalConnection> AttachTerminalAsync(
        SandboxProfile profile,
        string instanceId,
        SandboxExecSpec exec,
        int columns,
        int rows,
        string? apiKey = null,
        CancellationToken cancellationToken = default);

    Task<ISandboxStdioConnection> AttachStdioAsync(
        SandboxProfile profile,
        string instanceId,
        SandboxExecSpec exec,
        string? apiKey = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"Sandbox provider '{Kind}' does not support non-TTY ACP stdio attachment.");

    Task<string> GetLogsAsync(
        SandboxProfile profile,
        string instanceId,
        int tailLines = 200,
        string? apiKey = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult("");

    Task BuildImageAsync(
        SandboxProfile profile,
        string contextDirectory,
        string dockerfileRelativePath,
        string imageTag,
        IReadOnlyDictionary<string, string>? buildArgs = null,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"Sandbox provider '{Kind}' does not support building local Dockerfile images.");
}

/// <summary>High-level coordinator bridging Octopus projects/worktrees with configured sandbox providers.</summary>
public interface ISandboxManager
{
    event EventHandler<SandboxBindingChangedEventArgs>? BindingChanged;

    IReadOnlyList<ISandboxProvider> Providers { get; }

    ISandboxProvider? GetProvider(SandboxProviderKind kind);

    /// <summary>Returns true when this project/workspace should execute inside a sandbox.</summary>
    bool IsSandboxed(Project project, ProjectWorkspace? workspace = null);

    /// <summary>Resolves the effective sandbox profile for a project or worktree, or null when not configured.</summary>
    SandboxProfile? ResolveProfile(Project project, ProjectWorkspace? workspace = null);

    /// <summary>Returns whether a project + profile combination allows 1-worktree-1-sandbox isolation.</summary>
    bool SupportsPerWorktree(Project project, SandboxProfile? profile);

    /// <summary>Returns whether the effective sandbox provider supports non-TTY ACP GUI stdio transport.</summary>
    bool SupportsAcpStdio(Project project, ProjectWorkspace? workspace = null);

    /// <summary>Probes all registered local providers for installation/availability.</summary>
    Task<IReadOnlyList<SandboxDetectionResult>> DetectLocalProvidersAsync(CancellationToken cancellationToken = default);

    /// <summary>Tests connectivity to a specific user-configured profile.</summary>
    Task<SandboxDetectionResult> TestProfileAsync(SandboxProfile profile, string? overrideApiKey = null, CancellationToken cancellationToken = default);

    /// <summary>Saves or deletes the secret API key for a profile in <c>ISecretStore</c>.</summary>
    Task SaveProfileSecretAsync(string profileId, string? apiKey, CancellationToken cancellationToken = default);

    /// <summary>Ensures the sandbox instance for a project (or its specific worktree) is running and returns live state.</summary>
    Task<SandboxEnsureResult> EnsureRunningAsync(
        Project project,
        ProjectWorkspace? workspace = null,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default);

    /// <summary>Attaches a PTY connection inside the running sandbox for a project or worktree.</summary>
    Task<ITerminalConnection> AttachTerminalAsync(
        Project project,
        ProjectWorkspace? workspace,
        SandboxExecSpec exec,
        int columns,
        int rows,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default);

    /// <summary>Attaches a non-TTY stdio connection inside the running sandbox for ACP GUI conversations.</summary>
    Task<ISandboxStdioConnection> AttachStdioAsync(
        Project project,
        ProjectWorkspace? workspace,
        SandboxExecSpec exec,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default);

    /// <summary>Stops the sandbox instance bound to a project or worktree without deleting it.</summary>
    Task StopAsync(Project project, ProjectWorkspace? workspace = null, CancellationToken cancellationToken = default);

    /// <summary>Destroys and recreates a clean sandbox instance for a project or worktree.</summary>
    Task<SandboxEnsureResult> ResetAsync(
        Project project,
        ProjectWorkspace? workspace = null,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default);

    /// <summary>Destroys the dedicated sandbox instance bound to a worktree when the worktree is removed.</summary>
    Task DestroyWorkspaceSandboxAsync(Project project, ProjectWorkspace workspace, CancellationToken cancellationToken = default);

    /// <summary>Destroys all sandbox instances associated with a project.</summary>
    Task DestroyProjectSandboxesAsync(Project project, CancellationToken cancellationToken = default);

    /// <summary>Reconciles managed container instances against live projects/worktrees and removes orphaned ones.</summary>
    Task<int> ReconcileOrphansAsync(IReadOnlyList<Project> liveProjects, CancellationToken cancellationToken = default);

    /// <summary>Reads recent stdout/stderr logs from the sandbox bound to a project or worktree.</summary>
    Task<string> GetLogsAsync(Project project, ProjectWorkspace? workspace = null, int tailLines = 200, CancellationToken cancellationToken = default);

    /// <summary>Builds a local container image from a <c>.devcontainer</c> Dockerfile and returns the resulting tag.</summary>
    Task<string> BuildDevContainerImageAsync(
        Project project,
        DevContainerSpec spec,
        string? profileIdOverride = null,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default);
}

public sealed class SandboxBindingChangedEventArgs(
    string projectId,
    string? workspaceId,
    SandboxInstanceState state,
    IReadOnlyList<SandboxPortMapping> portMappings,
    string? instanceId = null,
    string? error = null) : EventArgs
{
    public string ProjectId { get; } = projectId;
    public string? WorkspaceId { get; } = workspaceId;
    public SandboxInstanceState State { get; } = state;
    public IReadOnlyList<SandboxPortMapping> PortMappings { get; } = portMappings;
    public string? InstanceId { get; } = instanceId;
    public string? Error { get; } = error;
}
