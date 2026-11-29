using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Octopus.Core.Projects;
using Octopus.Core.Sandboxes;
using Octopus.Platform;
using Octopus.Sandbox.DevContainer;
using Octopus.Sandbox.Git;
using Octopus.Sandbox.Providers.Cloud;
using Octopus.Sandbox.Security;
using Octopus.Storage;
using Octopus.Terminal;

namespace Octopus.Sandbox;

/// <summary>
/// Orchestrates sandbox profile resolution, per-worktree 1:1 container binding, concurrency locking,
/// security guardrails, and lifecycle cleanup across all registered <see cref="ISandboxProvider"/> backends.
/// </summary>
public sealed class SandboxManager : ISandboxManager, IDisposable
{
    public const string SecretService = "Octopus/Sandboxes";

    private readonly ISandboxStore _store;
    private readonly ISecretStore _secrets;
    private readonly Dictionary<SandboxProviderKind, ISandboxProvider> _providers;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _instanceLocks = new(StringComparer.Ordinal);
    private readonly string? _homeDirectoryOverride;
    private readonly SandboxEgressProxy? _egressProxy;

    public SandboxManager(
        ISandboxStore store,
        ISecretStore secrets,
        IEnumerable<ISandboxProvider> providers,
        string? homeDirectoryOverride = null,
        SandboxEgressProxy? egressProxy = null)
    {
        _store = store;
        _secrets = secrets;
        _providers = providers.ToDictionary(p => p.Kind);
        _homeDirectoryOverride = homeDirectoryOverride;
        _egressProxy = egressProxy;
    }

    public event EventHandler<SandboxBindingChangedEventArgs>? BindingChanged;

    public IReadOnlyList<ISandboxProvider> Providers => [.. _providers.Values];

    public ISandboxProvider? GetProvider(SandboxProviderKind kind) =>
        _providers.TryGetValue(kind, out var provider) ? provider : null;

    public bool IsSandboxed(Project project, ProjectWorkspace? workspace = null)
    {
        // Projects on SSH or Remote/Cloud hosts run on those hosts directly.
        if (!ProjectLocation.IsOnThisComputer(project))
        {
            return false;
        }

        if (project.Sandbox?.Enabled != true)
        {
            return false;
        }

        var profile = ResolveProfile(project, workspace);
        return profile is not null && profile.ProviderKind != SandboxProviderKind.OctopusCloud;
    }

    public SandboxProfile? ResolveProfile(Project project, ProjectWorkspace? workspace = null)
    {
        var profiles = _store.Current.Profiles;
        var overrideId = workspace?.Sandbox?.ProfileIdOverride;
        if (!string.IsNullOrWhiteSpace(overrideId))
        {
            var overridden = profiles.FirstOrDefault(p => string.Equals(p.Id, overrideId, StringComparison.Ordinal));
            if (overridden is not null)
            {
                return overridden;
            }
        }

        var projectProfileId = project.Sandbox?.ProfileId;
        if (!string.IsNullOrWhiteSpace(projectProfileId))
        {
            var configured = profiles.FirstOrDefault(p => string.Equals(p.Id, projectProfileId, StringComparison.Ordinal));
            if (configured is not null)
            {
                return configured;
            }
        }

        var defaultId = _store.Current.DefaultProfileId;
        return !string.IsNullOrWhiteSpace(defaultId)
            ? profiles.FirstOrDefault(p => string.Equals(p.Id, defaultId, StringComparison.Ordinal))
            : profiles.FirstOrDefault();
    }

    public bool SupportsPerWorktree(Project project, SandboxProfile? profile)
    {
        if (!ProjectLocation.IsOnThisComputer(project))
        {
            return false;
        }
        if (profile is null)
        {
            return false;
        }
        return SandboxProviderCapabilities.For(profile.ProviderKind).SupportsPerWorktreeSandbox;
    }

    public bool SupportsAcpStdio(Project project, ProjectWorkspace? workspace = null)
    {
        if (!IsSandboxed(project, workspace))
        {
            return false;
        }
        var profile = ResolveProfile(project, workspace);
        return profile is not null && SandboxProviderCapabilities.For(profile.ProviderKind).SupportsAcpStdio;
    }

    public async Task<IReadOnlyList<SandboxDetectionResult>> DetectLocalProvidersAsync(CancellationToken cancellationToken = default)
    {
        SandboxProviderKind[] localKinds =
        [
            SandboxProviderKind.Docker,
            SandboxProviderKind.Podman,
            SandboxProviderKind.AppleContainer,
        ];

        var tasks = localKinds
            .Select(kind => GetProvider(kind) is { } p
                ? p.DetectAsync(cancellationToken: cancellationToken)
                : Task.FromResult(new SandboxDetectionResult(kind, Available: false, Detail: "Provider not registered.")))
            .ToArray();

        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    public async Task<SandboxDetectionResult> TestProfileAsync(
        SandboxProfile profile,
        string? overrideApiKey = null,
        CancellationToken cancellationToken = default)
    {
        var provider = GetProvider(profile.ProviderKind);
        if (provider is null)
        {
            return new SandboxDetectionResult(profile.ProviderKind, Available: false, Detail: $"Provider '{profile.ProviderKind}' is not registered.");
        }

        var apiKey = overrideApiKey ?? await TryGetProfileSecretAsync(profile, cancellationToken).ConfigureAwait(false);
        return await provider.DetectAsync(profile.Endpoint, apiKey, profile.SshHost, cancellationToken).ConfigureAwait(false);
    }

    public async Task SaveProfileSecretAsync(string profileId, string? apiKey, CancellationToken cancellationToken = default)
    {
        if (!_secrets.IsAvailable)
        {
            return;
        }

        var key = SandboxProfile.SecretKeyFor(profileId);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            await _secrets.DeleteAsync(SecretService, key, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await _secrets.SetAsync(SecretService, key, apiKey.Trim(), cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<SandboxEnsureResult> EnsureRunningAsync(
        Project project,
        ProjectWorkspace? workspace = null,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        if (!ProjectLocation.IsOnThisComputer(project))
        {
            return new SandboxEnsureResult(
                Succeeded: false,
                Error: OctopusCloudSandboxProvider.UnsupportedPerWorktreeMessage,
                UnsupportedByProvider: true);
        }

        var config = project.Sandbox;
        if (config?.Enabled != true)
        {
            return new SandboxEnsureResult(Succeeded: false, Error: "Sandbox is not enabled on this project.");
        }

        var profile = ResolveProfile(project, workspace);
        if (profile is null)
        {
            return new SandboxEnsureResult(Succeeded: false, Error: "No sandbox profile is configured. Add one in Settings → Sandboxes.");
        }

        var provider = GetProvider(profile.ProviderKind);
        if (provider is null)
        {
            return new SandboxEnsureResult(Succeeded: false, Error: $"Sandbox provider '{profile.ProviderKind}' is unavailable.");
        }

        var isPerWorktree = workspace is not null && config.WorktreeMode == SandboxWorktreeMode.PerWorktree;
        if (profile.ProviderKind == SandboxProviderKind.OctopusCloud || (isPerWorktree && !provider.Capabilities.SupportsPerWorktreeSandbox))
        {
            return new SandboxEnsureResult(
                Succeeded: false,
                Profile: profile,
                Error: OctopusCloudSandboxProvider.UnsupportedPerWorktreeMessage,
                UnsupportedByProvider: true);
        }

        var targetWorkspace = isPerWorktree ? workspace : null;
        var lockKey = LockKeyOf(project.Id, targetWorkspace?.Id);
        var gate = _instanceLocks.GetOrAdd(lockKey, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            NotifyState(project, targetWorkspace, SandboxInstanceState.Starting, [], null, null);
            var apiKey = await TryGetProfileSecretAsync(profile, cancellationToken).ConfigureAwait(false);
            var spec = BuildInstanceSpec(project, targetWorkspace, config, profile, provider.Capabilities, apiKey);
            var info = await provider.EnsureInstanceAsync(spec, onProgress, cancellationToken).ConfigureAwait(false);

            UpdateBinding(project, targetWorkspace, info, error: null);
            return new SandboxEnsureResult(Succeeded: true, Instance: info, Profile: profile);
        }
        catch (Exception e)
        {
            UpdateBindingError(project, targetWorkspace, profile.ProviderKind, e.Message);
            return new SandboxEnsureResult(Succeeded: false, Profile: profile, Error: e.Message);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<ITerminalConnection> AttachTerminalAsync(
        Project project,
        ProjectWorkspace? workspace,
        SandboxExecSpec exec,
        int columns,
        int rows,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        var ensured = await EnsureRunningAsync(project, workspace, onProgress, cancellationToken).ConfigureAwait(false);
        if (!ensured.Succeeded || ensured.Instance is null || ensured.Profile is null)
        {
            throw new InvalidOperationException(ensured.Error ?? "Failed to start sandbox.");
        }

        var provider = GetProvider(ensured.Profile.ProviderKind)
            ?? throw new InvalidOperationException($"Sandbox provider '{ensured.Profile.ProviderKind}' is unavailable.");
        var apiKey = await TryGetProfileSecretAsync(ensured.Profile, cancellationToken).ConfigureAwait(false);

        var filteredEnv = BuildExecEnvironment(project, workspace, ensured.Profile, provider.Capabilities, exec.Environment);

        var effectiveExec = exec with
        {
            WorkingDirectory = string.IsNullOrWhiteSpace(exec.WorkingDirectory) ? ensured.Instance.ContainerWorkdir : exec.WorkingDirectory,
            Environment = filteredEnv,
        };

        return await provider.AttachTerminalAsync(
            ensured.Profile,
            ensured.Instance.InstanceId,
            effectiveExec,
            columns,
            rows,
            apiKey,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<ISandboxStdioConnection> AttachStdioAsync(
        Project project,
        ProjectWorkspace? workspace,
        SandboxExecSpec exec,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        var ensured = await EnsureRunningAsync(project, workspace, onProgress, cancellationToken).ConfigureAwait(false);
        if (!ensured.Succeeded || ensured.Instance is null || ensured.Profile is null)
        {
            throw new InvalidOperationException(ensured.Error ?? "Failed to start sandbox.");
        }

        var provider = GetProvider(ensured.Profile.ProviderKind)
            ?? throw new InvalidOperationException($"Sandbox provider '{ensured.Profile.ProviderKind}' is unavailable.");
        if (!provider.Capabilities.SupportsAcpStdio)
        {
            throw new NotSupportedException($"Sandbox provider '{ensured.Profile.ProviderKind}' does not support ACP stdio attachment.");
        }

        var apiKey = await TryGetProfileSecretAsync(ensured.Profile, cancellationToken).ConfigureAwait(false);
        var filteredEnv = BuildExecEnvironment(project, workspace, ensured.Profile, provider.Capabilities, exec.Environment);

        var effectiveExec = exec with
        {
            WorkingDirectory = string.IsNullOrWhiteSpace(exec.WorkingDirectory) ? ensured.Instance.ContainerWorkdir : exec.WorkingDirectory,
            Environment = filteredEnv,
        };

        return await provider.AttachStdioAsync(
            ensured.Profile,
            ensured.Instance.InstanceId,
            effectiveExec,
            apiKey,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task StopAsync(Project project, ProjectWorkspace? workspace = null, CancellationToken cancellationToken = default)
    {
        var profile = ResolveProfile(project, workspace);
        if (profile is null) return;
        var provider = GetProvider(profile.ProviderKind);
        if (provider is null) return;

        var isPerWorktree = workspace is not null && project.Sandbox?.WorktreeMode == SandboxWorktreeMode.PerWorktree;
        var targetWorkspace = isPerWorktree ? workspace : null;
        var instanceId = targetWorkspace is not null
            ? targetWorkspace.Sandbox?.InstanceId
            : project.Sandbox?.SharedInstanceId;
        if (string.IsNullOrWhiteSpace(instanceId))
        {
            return;
        }

        var apiKey = await TryGetProfileSecretAsync(profile, cancellationToken).ConfigureAwait(false);
        await provider.StopInstanceAsync(profile, instanceId, apiKey, cancellationToken).ConfigureAwait(false);
        if (targetWorkspace?.Sandbox is not null)
        {
            targetWorkspace.Sandbox.State = SandboxInstanceState.Stopped;
            targetWorkspace.Sandbox.PortMappings.Clear();
        }
        else if (project.Sandbox is not null)
        {
            project.Sandbox.SharedState = SandboxInstanceState.Stopped;
            project.Sandbox.SharedPortMappings.Clear();
        }
        NotifyState(project, targetWorkspace, SandboxInstanceState.Stopped, [], instanceId, null);
    }

    public async Task<SandboxEnsureResult> ResetAsync(
        Project project,
        ProjectWorkspace? workspace = null,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        var isPerWorktree = workspace is not null && project.Sandbox?.WorktreeMode == SandboxWorktreeMode.PerWorktree;
        var targetWorkspace = isPerWorktree ? workspace : null;

        if (targetWorkspace is not null)
        {
            await DestroyWorkspaceSandboxAsync(project, targetWorkspace, cancellationToken).ConfigureAwait(false);
        }
        else if (!string.IsNullOrWhiteSpace(project.Sandbox?.SharedInstanceId))
        {
            var profile = ResolveProfile(project, null);
            var provider = profile is not null ? GetProvider(profile.ProviderKind) : null;
            if (profile is not null && provider is not null)
            {
                var apiKey = await TryGetProfileSecretAsync(profile, cancellationToken).ConfigureAwait(false);
                await provider.DestroyInstanceAsync(profile, project.Sandbox.SharedInstanceId, apiKey, cancellationToken).ConfigureAwait(false);
            }
            project.Sandbox.SharedInstanceId = null;
        }

        return await EnsureRunningAsync(project, workspace, onProgress, cancellationToken).ConfigureAwait(false);
    }

    public async Task DestroyWorkspaceSandboxAsync(Project project, ProjectWorkspace workspace, CancellationToken cancellationToken = default)
    {
        var binding = workspace.Sandbox;
        var instanceId = binding?.InstanceId;
        var profile = ResolveProfile(project, workspace);
        var providerKind = binding?.ProviderKind ?? profile?.ProviderKind;
        if (providerKind is null)
        {
            return;
        }

        var provider = GetProvider(providerKind.Value);
        if (provider is null || !provider.Capabilities.SupportsPerWorktreeSandbox)
        {
            return;
        }

        var effectiveProfile = profile ?? new SandboxProfile { ProviderKind = providerKind.Value };
        var idToDestroy = !string.IsNullOrWhiteSpace(instanceId)
            ? instanceId
            : BuildDeterministicInstanceName(project.Id, workspace.Id);

        try
        {
            var apiKey = profile is not null ? await TryGetProfileSecretAsync(profile, cancellationToken).ConfigureAwait(false) : null;
            await provider.DestroyInstanceAsync(effectiveProfile, idToDestroy, apiKey, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Destroying a missing or unreachable container must never block removing the git worktree.
        }

        if (workspace.Sandbox is not null)
        {
            workspace.Sandbox.InstanceId = null;
            workspace.Sandbox.State = SandboxInstanceState.NotCreated;
            workspace.Sandbox.PortMappings.Clear();
            workspace.Sandbox.LastError = null;
        }
        NotifyState(project, workspace, SandboxInstanceState.NotCreated, [], null, null);
    }

    public async Task DestroyProjectSandboxesAsync(Project project, CancellationToken cancellationToken = default)
    {
        foreach (var workspace in project.Workspaces)
        {
            if (workspace.Sandbox is not null)
            {
                await DestroyWorkspaceSandboxAsync(project, workspace, cancellationToken).ConfigureAwait(false);
            }
        }

        if (!string.IsNullOrWhiteSpace(project.Sandbox?.SharedInstanceId))
        {
            var profile = ResolveProfile(project, null);
            var provider = profile is not null ? GetProvider(profile.ProviderKind) : null;
            if (profile is not null && provider is not null)
            {
                try
                {
                    var apiKey = await TryGetProfileSecretAsync(profile, cancellationToken).ConfigureAwait(false);
                    await provider.DestroyInstanceAsync(profile, project.Sandbox.SharedInstanceId, apiKey, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                }
            }
            project.Sandbox.SharedInstanceId = null;
        }
    }

    public async Task<int> ReconcileOrphansAsync(IReadOnlyList<Project> liveProjects, CancellationToken cancellationToken = default)
    {
        var liveProjectIds = liveProjects.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        var liveWorkspaceIds = liveProjects
            .SelectMany(p => p.Workspaces.Select(w => (p.Id, w.Id)))
            .ToHashSet();

        var removed = 0;
        foreach (var profile in _store.Current.Profiles)
        {
            var provider = GetProvider(profile.ProviderKind);
            if (provider is null || !provider.Capabilities.SupportsPerWorktreeSandbox)
            {
                continue;
            }

            IReadOnlyList<SandboxInstanceInfo> instances;
            string? apiKey;
            try
            {
                apiKey = await TryGetProfileSecretAsync(profile, cancellationToken).ConfigureAwait(false);
                instances = await provider.ListManagedInstancesAsync(profile, apiKey, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                continue;
            }

            foreach (var instance in instances)
            {
                var labels = instance.Labels;
                if (labels is null || !labels.TryGetValue(SandboxLabels.ProjectId, out var projId))
                {
                    continue;
                }

                var hasWorkspace = labels.TryGetValue(SandboxLabels.WorkspaceId, out var wsId) && !string.IsNullOrWhiteSpace(wsId);
                var isOrphan = !liveProjectIds.Contains(projId)
                    || (hasWorkspace && !liveWorkspaceIds.Contains((projId, wsId!)));

                if (!isOrphan)
                {
                    continue;
                }

                try
                {
                    await provider.DestroyInstanceAsync(profile, instance.InstanceId, apiKey, cancellationToken).ConfigureAwait(false);
                    removed++;
                }
                catch
                {
                }
            }
        }

        return removed;
    }

    public async Task<string> GetLogsAsync(
        Project project,
        ProjectWorkspace? workspace = null,
        int tailLines = 200,
        CancellationToken cancellationToken = default)
    {
        var profile = ResolveProfile(project, workspace);
        if (profile is null) return "";
        var provider = GetProvider(profile.ProviderKind);
        if (provider is null) return "";

        var isPerWorktree = workspace is not null && project.Sandbox?.WorktreeMode == SandboxWorktreeMode.PerWorktree;
        var targetWorkspace = isPerWorktree ? workspace : null;
        var instanceId = targetWorkspace is not null
            ? targetWorkspace.Sandbox?.InstanceId
            : project.Sandbox?.SharedInstanceId;
        if (string.IsNullOrWhiteSpace(instanceId))
        {
            return "";
        }

        var apiKey = await TryGetProfileSecretAsync(profile, cancellationToken).ConfigureAwait(false);
        return await provider.GetLogsAsync(profile, instanceId, tailLines, apiKey, cancellationToken).ConfigureAwait(false);
    }

    public async Task<string> BuildDevContainerImageAsync(
        Project project,
        DevContainerSpec spec,
        string? profileIdOverride = null,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        if (!spec.HasDockerfile || string.IsNullOrWhiteSpace(spec.BuildContextPath))
        {
            throw new InvalidOperationException("The detected .devcontainer configuration does not specify a Dockerfile.");
        }

        var profile = !string.IsNullOrWhiteSpace(profileIdOverride)
            ? _store.Current.Profiles.FirstOrDefault(p => string.Equals(p.Id, profileIdOverride, StringComparison.Ordinal))
            : ResolveProfile(project, null);
        profile ??= _store.Current.Profiles.FirstOrDefault(p => p.ProviderKind is SandboxProviderKind.Docker or SandboxProviderKind.Podman);
        if (profile is null)
        {
            throw new InvalidOperationException("No Docker or Podman sandbox profile is configured to build the Dockerfile.");
        }

        var provider = GetProvider(profile.ProviderKind)
            ?? throw new InvalidOperationException($"Sandbox provider '{profile.ProviderKind}' is unavailable.");
        var tag = DevContainerImporter.BuildDeterministicImageTag(project.Id, spec);
        var relDockerfile = DevContainerImporter.GetDockerfileRelativeToContext(spec);

        await provider.BuildImageAsync(
            profile,
            spec.BuildContextPath,
            relDockerfile,
            tag,
            spec.BuildArgs,
            onProgress,
            cancellationToken).ConfigureAwait(false);

        return tag;
    }

    public void Dispose()
    {
        foreach (var gate in _instanceLocks.Values)
        {
            gate.Dispose();
        }
        _instanceLocks.Clear();
    }

    internal SandboxInstanceSpec BuildInstanceSpec(
        Project project,
        ProjectWorkspace? targetWorkspace,
        ProjectSandboxConfig config,
        SandboxProfile profile,
        SandboxProviderCapabilities capabilities,
        string? apiKey)
    {
        var binding = targetWorkspace?.Sandbox;
        var workingDir = targetWorkspace is not null ? targetWorkspace.Path : project.Path;
        var image = FirstNonEmpty(binding?.ImageOverride, config.ImageOverride, profile.Image, SandboxProfile.DefaultImage);
        var network = binding?.NetworkPolicyOverride ?? config.NetworkPolicyOverride ?? profile.NetworkPolicy;
        var gitMode = binding?.GitMountModeOverride ?? config.GitMountModeOverride ?? profile.MountPolicy.GitMountMode;

        var ports = profile.ExposedPorts
            .Concat(config.ExtraExposedPorts ?? [])
            .Where(p => p is >= 1 and <= 65535)
            .Distinct()
            .Order()
            .ToList();

        IReadOnlyList<SandboxBindMount> mounts = [];
        if (capabilities.SupportsBindMount && !string.IsNullOrWhiteSpace(workingDir))
        {
            var gitMounts = SandboxGitMountHelper.ResolveWorktreeGitMounts(workingDir, gitMode);
            mounts = SandboxSecurityBuilder.BuildValidatedMounts(
                workingDir,
                profile.MountPolicy,
                gitMounts,
                _homeDirectoryOverride);
        }

        var env = SandboxSecurityBuilder.BuildEnvironment(
            profile,
            hostEnvironment: ReadProcessEnvironment(),
            sessionOverrides: null,
            containerHostAlias: capabilities.SupportsBindMount ? "host.docker.internal" : null);

        // Under EgressOnly on local containers, route outbound HTTP/HTTPS through the host SandboxEgressProxy
        // which blocks RFC1918 LAN / loopback / cloud metadata IPs and enforces profile.AllowedDomains.
        ApplyEgressProxyEnvironment(profile, network, capabilities, env);

        // For remote/cloud sandboxes without local bind mounts, expose sanitized git remote & branch metadata
        // and prepend a safe idempotent auto-clone init command so /workspace is populated automatically.
        var initCommands = new List<string>(profile.InitCommands);
        if (!capabilities.SupportsBindMount)
        {
            var gitCtx = SandboxRemoteGitBootstrap.Resolve(workingDir, targetWorkspace?.Branch);
            if (!string.IsNullOrWhiteSpace(gitCtx.SanitizedOriginUrl))
            {
                env["OCTOPUS_GIT_REMOTE"] = gitCtx.SanitizedOriginUrl;
            }
            if (!string.IsNullOrWhiteSpace(gitCtx.Branch))
            {
                env["OCTOPUS_GIT_BRANCH"] = gitCtx.Branch;
            }
            if (SandboxRemoteGitBootstrap.BuildAutoCloneInitCommand(gitCtx, profile.MountPolicy.ContainerWorkdir) is { } autoClone)
            {
                initCommands.Insert(0, autoClone);
            }
        }

        var labels = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [SandboxLabels.Managed] = SandboxLabels.ManagedValue,
            [SandboxLabels.ProjectId] = project.Id,
            [SandboxLabels.ProfileId] = profile.Id,
        };
        if (targetWorkspace is not null)
        {
            labels[SandboxLabels.WorkspaceId] = targetWorkspace.Id;
        }

        var existingId = targetWorkspace is not null ? binding?.InstanceId : config.SharedInstanceId;
        var instanceName = BuildDeterministicInstanceName(project.Id, targetWorkspace?.Id);

        return new SandboxInstanceSpec(
            InstanceName: instanceName,
            ProjectId: project.Id,
            WorkspaceId: targetWorkspace?.Id,
            ProfileId: profile.Id,
            Profile: profile,
            HostWorkingDirectory: workingDir,
            ContainerWorkdir: profile.MountPolicy.ContainerWorkdir,
            Image: image,
            Shell: string.IsNullOrWhiteSpace(profile.Shell) ? SandboxProfile.DefaultShell : profile.Shell,
            NetworkPolicy: network,
            GitMountMode: gitMode,
            Resources: profile.Resources,
            ExposedPorts: ports,
            Mounts: mounts,
            Environment: env,
            InitCommands: initCommands,
            Labels: labels,
            ApiKey: apiKey,
            ExistingInstanceId: existingId);
    }

    internal static string BuildDeterministicInstanceName(string projectId, string? workspaceId)
    {
        var input = string.IsNullOrWhiteSpace(workspaceId) ? projectId : $"{projectId}:{workspaceId}";
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)))[..12];
        return string.IsNullOrWhiteSpace(workspaceId)
            ? $"octo-sbx-p-{hash}"
            : $"octo-sbx-w-{hash}";
    }

    private async Task<string?> TryGetProfileSecretAsync(SandboxProfile profile, CancellationToken cancellationToken)
    {
        if (!profile.HasSecret || !_secrets.IsAvailable)
        {
            return null;
        }
        try
        {
            return await _secrets.GetAsync(SecretService, SandboxProfile.SecretKeyFor(profile.Id), cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    private void UpdateBinding(Project project, ProjectWorkspace? workspace, SandboxInstanceInfo info, string? error)
    {
        if (workspace is not null)
        {
            workspace.Sandbox ??= new WorkspaceSandboxBinding();
            workspace.Sandbox.ProviderKind = info.ProviderKind;
            workspace.Sandbox.InstanceId = info.InstanceId;
            workspace.Sandbox.State = info.State;
            workspace.Sandbox.PortMappings = [.. info.PortMappings];
            workspace.Sandbox.LastError = error;
            workspace.Sandbox.LastActiveAt = DateTimeOffset.UtcNow;
        }
        else if (project.Sandbox is not null)
        {
            project.Sandbox.SharedInstanceId = info.InstanceId;
            project.Sandbox.SharedState = info.State;
            project.Sandbox.SharedPortMappings = [.. info.PortMappings];
        }

        NotifyState(project, workspace, info.State, info.PortMappings, info.InstanceId, error);
    }

    private void UpdateBindingError(Project project, ProjectWorkspace? workspace, SandboxProviderKind kind, string error)
    {
        if (workspace is not null)
        {
            workspace.Sandbox ??= new WorkspaceSandboxBinding();
            workspace.Sandbox.ProviderKind = kind;
            workspace.Sandbox.State = SandboxInstanceState.Error;
            workspace.Sandbox.LastError = error;
        }
        else
        {
            project.Sandbox?.SharedState = SandboxInstanceState.Error;
        }
        NotifyState(project, workspace, SandboxInstanceState.Error, [], workspace?.Sandbox?.InstanceId ?? project.Sandbox?.SharedInstanceId, error);
    }

    private void NotifyState(
        Project project,
        ProjectWorkspace? workspace,
        SandboxInstanceState state,
        IReadOnlyList<SandboxPortMapping> ports,
        string? instanceId,
        string? error) =>
        BindingChanged?.Invoke(this, new SandboxBindingChangedEventArgs(project.Id, workspace?.Id, state, ports, instanceId, error));

    private static string LockKeyOf(string projectId, string? workspaceId) =>
        string.IsNullOrWhiteSpace(workspaceId) ? projectId : $"{projectId}:{workspaceId}";

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (var v in values)
        {
            if (!string.IsNullOrWhiteSpace(v))
            {
                return v.Trim();
            }
        }
        return SandboxProfile.DefaultImage;
    }

    private Dictionary<string, string> BuildExecEnvironment(
        Project project,
        ProjectWorkspace? workspace,
        SandboxProfile profile,
        SandboxProviderCapabilities capabilities,
        IReadOnlyDictionary<string, string>? sessionOverrides)
    {
        var hostAlias = capabilities.SupportsBindMount ? "host.docker.internal" : null;
        var filteredEnv = SandboxSecurityBuilder.BuildEnvironment(
            profile,
            hostEnvironment: ReadProcessEnvironment(),
            sessionOverrides: sessionOverrides,
            containerHostAlias: hostAlias);

        var binding = workspace?.Sandbox;
        var network = binding?.NetworkPolicyOverride ?? project.Sandbox?.NetworkPolicyOverride ?? profile.NetworkPolicy;
        ApplyEgressProxyEnvironment(profile, network, capabilities, filteredEnv);
        return filteredEnv;
    }

    private void ApplyEgressProxyEnvironment(
        SandboxProfile profile,
        SandboxNetworkPolicy network,
        SandboxProviderCapabilities capabilities,
        Dictionary<string, string> env)
    {
        if (network == SandboxNetworkPolicy.EgressOnly
            && capabilities.SupportsBindMount
            && _egressProxy is not null
            && (_egressProxy.IsRunning || _egressProxy.Start(profile.AllowedDomains, requireAuthentication: true)))
        {
            var proxyUrl = _egressProxy.RegisterProfilePolicy(profile.Id, profile.AllowedDomains);
            env["HTTP_PROXY"] = proxyUrl;
            env["HTTPS_PROXY"] = proxyUrl;
            env["http_proxy"] = proxyUrl;
            env["https_proxy"] = proxyUrl;
            env["NO_PROXY"] = "host.docker.internal,localhost,127.0.0.1";
            env["no_proxy"] = "host.docker.internal,localhost,127.0.0.1";
        }
    }

    private static Dictionary<string, string> ReadProcessEnvironment()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key && entry.Value is string val)
            {
                result[key] = val;
            }
        }
        return result;
    }
}
