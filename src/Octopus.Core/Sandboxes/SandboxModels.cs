namespace Octopus.Core.Sandboxes;

/// <summary>Supported sandbox runtime backends (design/22-沙盒与Worktree隔离执行环境.md §2.1).</summary>
public enum SandboxProviderKind
{
    /// <summary>Local Docker Engine (Docker Desktop, OrbStack, Colima, Linux daemon) via Engine REST API.</summary>
    Docker,
    /// <summary>Local Podman via Docker-compatible socket API.</summary>
    Podman,
    /// <summary>macOS native Apple Container CLI.</summary>
    AppleContainer,
    /// <summary>Remote Docker Engine reachable over TCP/TLS or an SSH host alias.</summary>
    RemoteDocker,
    /// <summary>Self-hosted OpenSandbox Server or ControlPlane (HTTP REST + WebSocket PTY).</summary>
    OpenSandbox,
    /// <summary>Official Octopus Cloud managed host (single cloud workspace; does not support per-worktree sandboxes).</summary>
    OctopusCloud,
}

/// <summary>Outbound/inbound network policy applied to a sandbox instance.</summary>
public enum SandboxNetworkPolicy
{
    /// <summary>Network enabled (default so agents can install packages).</summary>
    Allow,
    /// <summary>Outbound internet allowed; inbound/LAN blocked where supported.</summary>
    EgressOnly,
    /// <summary>Completely isolated with no network access.</summary>
    Deny,
}

/// <summary>Lifecycle policy controlling what happens when sessions end or worktrees close.</summary>
public enum SandboxLifecyclePolicy
{
    /// <summary>Destroy container/instance when worktree is deleted or idle timeout expires.</summary>
    Ephemeral,
    /// <summary>Stop container when idle and reuse it on next launch until manually reset or worktree removed.</summary>
    Reusable,
}

/// <summary>How sandboxes are allocated across a project's Git worktrees.</summary>
public enum SandboxWorktreeMode
{
    /// <summary>Each Git worktree (<c>ProjectWorkspace</c>) gets its own dedicated sandbox instance.</summary>
    PerWorktree,
    /// <summary>All sessions in the project share a single sandbox instance.</summary>
    SharedByProject,
}

/// <summary>How a Git worktree's <c>.git</c> metadata is exposed to a local container sandbox.</summary>
public enum SandboxGitMountMode
{
    /// <summary>Expose the minimal main-repo <c>.git</c> directory so <c>git status/diff/commit</c> work inside the container.</summary>
    WorktreeGitEnabled,
    /// <summary>Never mount the main repo <c>.git</c> directory into the container; Git commits/pushes stay on the host.</summary>
    HostGitOnly,
}

/// <summary>Observed runtime state of a bound sandbox instance.</summary>
public enum SandboxInstanceState
{
    NotCreated,
    Starting,
    Running,
    Stopped,
    Error,
}

/// <summary>Capability flags advertised by each <see cref="SandboxProviderKind"/>.</summary>
public sealed record SandboxProviderCapabilities(
    bool SupportsPerWorktreeSandbox,
    bool SupportsBindMount,
    bool SupportsDynamicPortMapping,
    bool SupportsNetworkPolicy,
    bool SupportsResourceLimits,
    bool SupportsPreviewUrl,
    bool SupportsAcpStdio = false)
{
    public static SandboxProviderCapabilities For(SandboxProviderKind kind) => kind switch
    {
        SandboxProviderKind.Docker => new(
            SupportsPerWorktreeSandbox: true,
            SupportsBindMount: true,
            SupportsDynamicPortMapping: true,
            SupportsNetworkPolicy: true,
            SupportsResourceLimits: true,
            SupportsPreviewUrl: false,
            SupportsAcpStdio: true),
        SandboxProviderKind.Podman => new(
            SupportsPerWorktreeSandbox: true,
            SupportsBindMount: true,
            SupportsDynamicPortMapping: true,
            SupportsNetworkPolicy: true,
            SupportsResourceLimits: true,
            SupportsPreviewUrl: false,
            SupportsAcpStdio: true),
        SandboxProviderKind.AppleContainer => new(
            SupportsPerWorktreeSandbox: true,
            SupportsBindMount: true,
            SupportsDynamicPortMapping: true,
            SupportsNetworkPolicy: true,
            SupportsResourceLimits: true,
            SupportsPreviewUrl: false),
        SandboxProviderKind.RemoteDocker => new(
            SupportsPerWorktreeSandbox: true,
            SupportsBindMount: false,
            SupportsDynamicPortMapping: true,
            SupportsNetworkPolicy: true,
            SupportsResourceLimits: true,
            SupportsPreviewUrl: false),
        SandboxProviderKind.OpenSandbox => new(
            SupportsPerWorktreeSandbox: true,
            SupportsBindMount: false,
            SupportsDynamicPortMapping: true,
            SupportsNetworkPolicy: true,
            SupportsResourceLimits: true,
            SupportsPreviewUrl: true),
        // Official Octopus Cloud free/hosted machines are single-workspace hosts and do not provision per-worktree sandboxes.
        SandboxProviderKind.OctopusCloud => new(
            SupportsPerWorktreeSandbox: false,
            SupportsBindMount: false,
            SupportsDynamicPortMapping: false,
            SupportsNetworkPolicy: false,
            SupportsResourceLimits: false,
            SupportsPreviewUrl: true),
        _ => new(false, false, false, false, false, false),
    };
}

/// <summary>Resource limits enforced on each sandbox container/instance.</summary>
public sealed class SandboxResourceLimits
{
    public const int DefaultCpuMilli = 2000;
    public const int DefaultMemoryMb = 4096;
    public const int DefaultPidsLimit = 512;
    public const int DefaultIdleStopMinutes = 30;

    /// <summary>CPU quota in millicores (1000 = 1 vCPU). 0 means unlimited.</summary>
    public int CpuMilli { get; set; } = DefaultCpuMilli;

    /// <summary>Memory limit in MiB. 0 means unlimited.</summary>
    public int MemoryMb { get; set; } = DefaultMemoryMb;

    /// <summary>Maximum number of processes/threads inside the container. 0 means unlimited.</summary>
    public int PidsLimit { get; set; } = DefaultPidsLimit;

    /// <summary>Idle minutes before an unused sandbox is stopped. 0 disables automatic idle stop.</summary>
    public int IdleStopMinutes { get; set; } = DefaultIdleStopMinutes;
}

/// <summary>Host-to-container filesystem mount policy.</summary>
public sealed class SandboxMountPolicy
{
    /// <summary>Container path where the project or worktree directory is mounted.</summary>
    public string ContainerWorkdir { get; set; } = "/workspace";

    /// <summary>How Git worktree metadata is exposed inside local containers.</summary>
    public SandboxGitMountMode GitMountMode { get; set; } = SandboxGitMountMode.WorktreeGitEnabled;

    /// <summary>Always refuse mounting sensitive host directories (~/.ssh, ~/.aws, ~/.kube, ~/.gnupg, ~/.octopus, Keychains).</summary>
    public bool BlockSensitiveHostPaths { get; set; } = true;

    /// <summary>Optional extra read-only host mounts (hostPath -> containerPath).</summary>
    public Dictionary<string, string> ReadOnlyExtraMounts { get; set; } = [];
}

/// <summary>User-configured sandbox template stored in <c>sandboxes.json</c>. Secrets live in <c>ISecretStore</c>.</summary>
public sealed class SandboxProfile
{
    public const string DefaultImage = "node:22-bookworm";
    public const string DefaultShell = "/bin/bash";

    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>Human-readable profile name shown in settings and project/worktree pickers.</summary>
    public string Name { get; set; } = "";

    public SandboxProviderKind ProviderKind { get; set; } = SandboxProviderKind.Docker;

    /// <summary>
    /// Optional provider endpoint: Docker/Podman socket path or <c>tcp://...</c> URL, or self-hosted OpenSandbox base URL.
    /// Null uses the platform default socket for local container providers.
    /// </summary>
    public string? Endpoint { get; set; }

    /// <summary>SSH host alias from <c>~/.ssh/config</c> when <see cref="ProviderKind"/> is <see cref="SandboxProviderKind.RemoteDocker"/>.</summary>
    public string? SshHost { get; set; }

    /// <summary>Optional tenant ID or pool name when connecting to an OpenSandbox ControlPlane.</summary>
    public string? CloudPool { get; set; }

    /// <summary>Whether an API key / token has been saved in <c>ISecretStore</c> for this profile.</summary>
    public bool HasSecret { get; set; }

    /// <summary>Container image name (e.g. <c>node:22-bookworm</c>, <c>ubuntu:24.04</c>, <c>ghcr.io/aidotnet/octopus-sandbox:latest</c>).</summary>
    public string Image { get; set; } = DefaultImage;

    /// <summary>Default shell executed inside the sandbox for interactive terminal tabs.</summary>
    public string Shell { get; set; } = DefaultShell;

    /// <summary>Optional setup commands executed once after creating a fresh sandbox instance.</summary>
    public List<string> InitCommands { get; set; } = [];

    public SandboxNetworkPolicy NetworkPolicy { get; set; } = SandboxNetworkPolicy.Allow;

    /// <summary>Optional domain allowlist enforced by <c>SandboxEgressProxy</c> when <see cref="NetworkPolicy"/> is <see cref="SandboxNetworkPolicy.EgressOnly"/> (e.g. <c>*.npmjs.org</c>, <c>github.com</c>).</summary>
    public List<string> AllowedDomains { get; set; } = [];

    public SandboxMountPolicy MountPolicy { get; set; } = new();

    /// <summary>Host environment variable names explicitly allowed to pass through into the sandbox.</summary>
    public List<string> EnvAllowlist { get; set; } = [];

    /// <summary>Explicit static environment variables injected into the sandbox.</summary>
    public Dictionary<string, string> ExtraEnv { get; set; } = [];

    public SandboxResourceLimits Resources { get; set; } = new();

    /// <summary>Container ports automatically published to dynamic host ports or preview URLs (e.g. 3000, 5173).</summary>
    public List<int> ExposedPorts { get; set; } = [];

    public SandboxLifecyclePolicy LifecyclePolicy { get; set; } = SandboxLifecyclePolicy.Ephemeral;

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Secret store key used for this profile's API key or token.</summary>
    public static string SecretKeyFor(string profileId) => $"sandbox:{profileId}:apikey";
}

/// <summary>Root document persisted in <c>&lt;DataDirectory&gt;/sandboxes.json</c>.</summary>
public sealed class SandboxesDocument
{
    public int Version { get; set; } = 1;

    /// <summary>Default sandbox profile id preselected when enabling sandbox on a project.</summary>
    public string? DefaultProfileId { get; set; }

    public List<SandboxProfile> Profiles { get; set; } = [];
}

/// <summary>Project-level sandbox configuration persisted on <see cref="Projects.Project"/>.</summary>
public sealed class ProjectSandboxConfig
{
    public bool Enabled { get; set; }

    /// <summary>Selected <see cref="SandboxProfile.Id"/>.</summary>
    public string? ProfileId { get; set; }

    /// <summary>Whether each Git worktree gets its own sandbox instance or shares one project-level instance.</summary>
    public SandboxWorktreeMode WorktreeMode { get; set; } = SandboxWorktreeMode.PerWorktree;

    /// <summary>Optional project-level container image override.</summary>
    public string? ImageOverride { get; set; }

    /// <summary>Optional project-level network policy override.</summary>
    public SandboxNetworkPolicy? NetworkPolicyOverride { get; set; }

    /// <summary>Optional project-level Git mount mode override.</summary>
    public SandboxGitMountMode? GitMountModeOverride { get; set; }

    /// <summary>Optional additional container ports to publish for this project.</summary>
    public List<int> ExtraExposedPorts { get; set; } = [];

    /// <summary>Instance ID when running in <see cref="SandboxWorktreeMode.SharedByProject"/> or on the project root.</summary>
    public string? SharedInstanceId { get; set; }

    /// <summary>Observed runtime state of <see cref="SharedInstanceId"/>.</summary>
    public SandboxInstanceState SharedState { get; set; } = SandboxInstanceState.NotCreated;

    /// <summary>Currently exposed port mappings for <see cref="SharedInstanceId"/>.</summary>
    public List<SandboxPortMapping> SharedPortMappings { get; set; } = [];
}

/// <summary>Observed port mapping from a sandbox container port to a host port or cloud preview URL.</summary>
public sealed class SandboxPortMapping
{
    public int ContainerPort { get; set; }
    public int? HostPort { get; set; }
    public string? PreviewUrl { get; set; }
}

/// <summary>Per-worktree sandbox binding persisted on <see cref="Projects.ProjectWorkspace"/>.</summary>
public sealed class WorkspaceSandboxBinding
{
    /// <summary>Optional override of <see cref="ProjectSandboxConfig.ProfileId"/> for this specific worktree.</summary>
    public string? ProfileIdOverride { get; set; }

    /// <summary>Optional override of container image for this specific worktree.</summary>
    public string? ImageOverride { get; set; }

    /// <summary>Optional override of network policy for this specific worktree.</summary>
    public SandboxNetworkPolicy? NetworkPolicyOverride { get; set; }

    /// <summary>Optional override of Git mount mode for this specific worktree.</summary>
    public SandboxGitMountMode? GitMountModeOverride { get; set; }

    /// <summary>Provider that owns <see cref="InstanceId"/>.</summary>
    public SandboxProviderKind? ProviderKind { get; set; }

    /// <summary>Underlying container ID or OpenSandbox instance ID.</summary>
    public string? InstanceId { get; set; }

    public SandboxInstanceState State { get; set; } = SandboxInstanceState.NotCreated;

    /// <summary>Currently exposed port mappings for this worktree's sandbox.</summary>
    public List<SandboxPortMapping> PortMappings { get; set; } = [];

    /// <summary>Last error message when provisioning or starting this worktree's sandbox failed.</summary>
    public string? LastError { get; set; }

    public DateTimeOffset? LastActiveAt { get; set; }
}
