using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using Octopus.Core.Sandboxes;
using Octopus.Sandbox.Serialization;
using Octopus.Terminal;

namespace Octopus.Sandbox.Providers.Docker;

/// <summary>
/// Local Docker Engine sandbox provider talking natively to Docker Engine REST API over Unix socket / Named pipe / HTTP.
/// Pools <see cref="DockerEngineClient"/> instances per resolved endpoint to avoid socket/handler churn.
/// </summary>
public class DockerSandboxProvider : ISandboxProvider, IDisposable
{
    private readonly Func<string?, DockerEngineClient>? _clientFactory;
    private readonly ConcurrentDictionary<string, DockerEngineClient> _clientPool = new(StringComparer.Ordinal);

    public DockerSandboxProvider()
    {
    }

    internal DockerSandboxProvider(Func<string?, DockerEngineClient> clientFactory)
    {
        _clientFactory = clientFactory;
    }

    public virtual SandboxProviderKind Kind => SandboxProviderKind.Docker;

    public virtual SandboxProviderCapabilities Capabilities => SandboxProviderCapabilities.For(Kind);

    protected virtual bool IsPodman => false;

    internal (DockerEngineClient Client, bool DisposeAfterUse) AcquireClient(string? endpointOverride)
    {
        if (_clientFactory is not null)
        {
            return (_clientFactory(endpointOverride), true);
        }

        var endpoint = DockerEndpoint.Resolve(endpointOverride, podman: IsPodman);
        var pooled = _clientPool.GetOrAdd(endpoint.DisplayAddress, _ => new DockerEngineClient(endpoint));
        return (pooled, false);
    }

    public void Dispose()
    {
        foreach (var client in _clientPool.Values)
        {
            client.Dispose();
        }
        _clientPool.Clear();
        GC.SuppressFinalize(this);
    }

    public virtual async Task<SandboxDetectionResult> DetectAsync(
        string? endpointOverride = null,
        string? apiKey = null,
        string? sshHost = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var (client, dispose) = AcquireClient(endpointOverride);
            try
            {
                var version = await client.GetVersionAsync(cancellationToken).ConfigureAwait(false);
                return new SandboxDetectionResult(
                    Kind,
                    Available: true,
                    Version: version.Version ?? version.ApiVersion,
                    Endpoint: client.EndpointDisplay);
            }
            finally
            {
                if (dispose) client.Dispose();
            }
        }
        catch (Exception e)
        {
            return new SandboxDetectionResult(Kind, Available: false, Endpoint: endpointOverride, Detail: e.Message);
        }
    }

    public virtual async Task<SandboxInstanceInfo> EnsureInstanceAsync(
        SandboxInstanceSpec spec,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        var (client, dispose) = AcquireClient(spec.Profile.Endpoint);
        try
        {
            // Reuse existing container by ID or deterministic container name when available.
            var existingKey = !string.IsNullOrWhiteSpace(spec.ExistingInstanceId) ? spec.ExistingInstanceId : spec.InstanceName;
            var existing = await client.InspectContainerAsync(existingKey, cancellationToken).ConfigureAwait(false);
            if (existing is not null && !string.IsNullOrWhiteSpace(existing.Id))
            {
                if (existing.State?.Running != true)
                {
                    onProgress?.Invoke($"Starting sandbox container {spec.InstanceName}...");
                    await client.StartContainerAsync(existing.Id, cancellationToken).ConfigureAwait(false);
                    existing = await client.InspectContainerAsync(existing.Id, cancellationToken).ConfigureAwait(false) ?? existing;
                }
                return ToInstanceInfo(existing, Kind, spec.ContainerWorkdir);
            }

            var payload = BuildCreatePayload(spec);
            string containerId;
            try
            {
                onProgress?.Invoke($"Creating sandbox container ({spec.Image})...");
                containerId = await client.CreateContainerAsync(spec.InstanceName, payload, cancellationToken).ConfigureAwait(false);
            }
            catch (DockerEngineException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                onProgress?.Invoke($"Pulling image {spec.Image}...");
                await client.PullImageAsync(spec.Image, onProgress, cancellationToken).ConfigureAwait(false);
                onProgress?.Invoke($"Creating sandbox container ({spec.Image})...");
                containerId = await client.CreateContainerAsync(spec.InstanceName, payload, cancellationToken).ConfigureAwait(false);
            }

            onProgress?.Invoke("Starting sandbox container...");
            await client.StartContainerAsync(containerId, cancellationToken).ConfigureAwait(false);

            if (spec.InitCommands is { Count: > 0 })
            {
                foreach (var cmd in spec.InitCommands)
                {
                    onProgress?.Invoke($"Running init command: {cmd}");
                    await client.RunDetachedCommandAsync(containerId, spec.Shell, cmd, spec.ContainerWorkdir, cancellationToken).ConfigureAwait(false);
                }
            }

            var inspected = await client.InspectContainerAsync(containerId, cancellationToken).ConfigureAwait(false);
            return inspected is not null
                ? ToInstanceInfo(inspected, Kind, spec.ContainerWorkdir)
                : new SandboxInstanceInfo(containerId, Kind, SandboxInstanceState.Running, [], spec.ContainerWorkdir, spec.Labels);
        }
        finally
        {
            if (dispose) client.Dispose();
        }
    }

    public async Task<SandboxInstanceInfo?> InspectInstanceAsync(
        SandboxProfile profile,
        string instanceId,
        string? apiKey = null,
        CancellationToken cancellationToken = default)
    {
        var (client, dispose) = AcquireClient(profile.Endpoint);
        try
        {
            var inspected = await client.InspectContainerAsync(instanceId, cancellationToken).ConfigureAwait(false);
            return inspected is null ? null : ToInstanceInfo(inspected, Kind, profile.MountPolicy.ContainerWorkdir);
        }
        finally
        {
            if (dispose) client.Dispose();
        }
    }

    public virtual async Task StopInstanceAsync(
        SandboxProfile profile,
        string instanceId,
        string? apiKey = null,
        CancellationToken cancellationToken = default)
    {
        var (client, dispose) = AcquireClient(profile.Endpoint);
        try
        {
            await client.StopContainerAsync(instanceId, timeoutSeconds: 10, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (dispose) client.Dispose();
        }
    }

    public virtual async Task DestroyInstanceAsync(
        SandboxProfile profile,
        string instanceId,
        string? apiKey = null,
        CancellationToken cancellationToken = default)
    {
        var (client, dispose) = AcquireClient(profile.Endpoint);
        try
        {
            await client.RemoveContainerAsync(instanceId, force: true, removeVolumes: true, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (dispose) client.Dispose();
        }
    }

    public async Task<IReadOnlyList<SandboxInstanceInfo>> ListManagedInstancesAsync(
        SandboxProfile profile,
        string? apiKey = null,
        CancellationToken cancellationToken = default)
    {
        var (client, dispose) = AcquireClient(profile.Endpoint);
        try
        {
            var list = await client.ListContainersByLabelAsync(SandboxLabels.Managed, SandboxLabels.ManagedValue, cancellationToken).ConfigureAwait(false);
            var results = new List<SandboxInstanceInfo>(list.Count);
            foreach (var item in list)
            {
                if (string.IsNullOrWhiteSpace(item.Id))
                {
                    continue;
                }
                var ports = (item.Ports ?? [])
                    .Where(p => p.PrivatePort > 0)
                    .Select(p => new SandboxPortMapping { ContainerPort = p.PrivatePort, HostPort = p.PublicPort })
                    .ToList();
                results.Add(new SandboxInstanceInfo(
                    item.Id,
                    Kind,
                    MapState(item.State),
                    ports,
                    profile.MountPolicy.ContainerWorkdir,
                    item.Labels));
            }
            return results;
        }
        finally
        {
            if (dispose) client.Dispose();
        }
    }

    public virtual async Task<ITerminalConnection> AttachTerminalAsync(
        SandboxProfile profile,
        string instanceId,
        SandboxExecSpec exec,
        int columns,
        int rows,
        string? apiKey = null,
        CancellationToken cancellationToken = default)
    {
        var (client, ownsClient) = AcquireClient(profile.Endpoint);
        try
        {
            var envList = exec.Environment.Select(kv => $"{kv.Key}={kv.Value}").ToList();
            var execId = await client.CreateExecAsync(instanceId, new DockerExecCreateRequest
            {
                AttachStdin = true,
                AttachStdout = true,
                AttachStderr = true,
                Tty = true,
                Cmd = [.. exec.Command],
                Env = envList,
                WorkingDir = string.IsNullOrWhiteSpace(exec.WorkingDirectory) ? profile.MountPolicy.ContainerWorkdir : exec.WorkingDirectory,
                User = exec.User,
            }, cancellationToken).ConfigureAwait(false);

            var hijacked = await client.StartExecHijackedAsync(execId, cancellationToken).ConfigureAwait(false);
            try
            {
                await client.ResizeExecAsync(execId, columns, rows, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // Initial resize is best-effort if the process exits immediately.
            }

            return new DockerPtyConnection(client, ownsClient, execId, hijacked);
        }
        catch
        {
            if (ownsClient) client.Dispose();
            throw;
        }
    }

    public virtual async Task<ISandboxStdioConnection> AttachStdioAsync(
        SandboxProfile profile,
        string instanceId,
        SandboxExecSpec exec,
        string? apiKey = null,
        CancellationToken cancellationToken = default)
    {
        var (client, ownsClient) = AcquireClient(profile.Endpoint);
        try
        {
            var envList = exec.Environment.Select(kv => $"{kv.Key}={kv.Value}").ToList();
            var execId = await client.CreateExecAsync(instanceId, new DockerExecCreateRequest
            {
                AttachStdin = true,
                AttachStdout = true,
                AttachStderr = true,
                Tty = false,
                Cmd = [.. exec.Command],
                Env = envList,
                WorkingDir = string.IsNullOrWhiteSpace(exec.WorkingDirectory) ? profile.MountPolicy.ContainerWorkdir : exec.WorkingDirectory,
                User = exec.User,
            }, cancellationToken).ConfigureAwait(false);

            var hijacked = await client.StartExecHijackedAsync(execId, cancellationToken, tty: false).ConfigureAwait(false);
            return new DockerStdioConnection(client, ownsClient, execId, hijacked);
        }
        catch
        {
            if (ownsClient) client.Dispose();
            throw;
        }
    }

    public virtual async Task<string> GetLogsAsync(
        SandboxProfile profile,
        string instanceId,
        int tailLines = 200,
        string? apiKey = null,
        CancellationToken cancellationToken = default)
    {
        var (client, dispose) = AcquireClient(profile.Endpoint);
        try
        {
            return await client.GetContainerLogsAsync(instanceId, tailLines, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (dispose) client.Dispose();
        }
    }

    public virtual async Task BuildImageAsync(
        SandboxProfile profile,
        string contextDirectory,
        string dockerfileRelativePath,
        string imageTag,
        IReadOnlyDictionary<string, string>? buildArgs = null,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        var (client, dispose) = AcquireClient(profile.Endpoint);
        try
        {
            await client.BuildImageAsync(contextDirectory, dockerfileRelativePath, imageTag, buildArgs, onProgress, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (dispose) client.Dispose();
        }
    }

    internal static DockerContainerCreateRequest BuildCreatePayload(SandboxInstanceSpec spec)
    {
        var binds = spec.Mounts
            .Select(m => $"{m.HostPath}:{m.ContainerPath}{(m.ReadOnly ? ":ro" : ":rw")}")
            .ToList();

        var exposedPorts = new Dictionary<string, DockerEmptyObject>(StringComparer.Ordinal);
        var portBindings = new Dictionary<string, List<DockerPortBinding>>(StringComparer.Ordinal);
        foreach (var port in spec.ExposedPorts)
        {
            var key = $"{port}/tcp";
            exposedPorts[key] = new DockerEmptyObject();
            // Empty HostPort asks Docker to allocate a conflict-free ephemeral host port per worktree sandbox.
            portBindings[key] = [new DockerPortBinding { HostIp = "127.0.0.1", HostPort = "" }];
        }

        var networkMode = spec.NetworkPolicy switch
        {
            SandboxNetworkPolicy.Deny => "none",
            _ => "bridge",
        };

        // Under HostGitOnly on a regular repository (where .git is a folder inside workingDirectory), shadow
        // /workspace/.git with an empty read-only tmpfs so the container cannot inspect or mutate host Git state.
        Dictionary<string, string>? tmpfs = null;
        if (spec.GitMountMode == SandboxGitMountMode.HostGitOnly
            && !string.IsNullOrWhiteSpace(spec.HostWorkingDirectory)
            && Directory.Exists(Path.Combine(spec.HostWorkingDirectory, ".git")))
        {
            var containerGitPath = spec.ContainerWorkdir.TrimEnd('/') + "/.git";
            tmpfs = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [containerGitPath] = "ro,noexec,nosuid,size=1m",
            };
        }

        var hostConfig = new DockerHostConfig
        {
            Binds = binds.Count > 0 ? binds : null,
            CapDrop = ["ALL"],
            SecurityOpt = ["no-new-privileges:true"],
            NetworkMode = networkMode,
            Memory = spec.Resources.MemoryMb > 0 ? spec.Resources.MemoryMb * 1024L * 1024L : null,
            NanoCpus = spec.Resources.CpuMilli > 0 ? spec.Resources.CpuMilli * 1_000_000L : null,
            PidsLimit = spec.Resources.PidsLimit > 0 ? spec.Resources.PidsLimit : null,
            ExtraHosts = spec.NetworkPolicy == SandboxNetworkPolicy.Deny ? null : ["host.docker.internal:host-gateway"],
            PortBindings = portBindings.Count > 0 ? portBindings : null,
            Tmpfs = tmpfs,
        };

        return new DockerContainerCreateRequest
        {
            Image = spec.Image,
            // Keep container alive cleanly until stopped/removed; sessions attach via docker exec PTY.
            Cmd = ["/bin/sh", "-c", "trap 'exit 0' TERM INT; while true; do sleep 3600 & wait $!; done"],
            WorkingDir = spec.ContainerWorkdir,
            Env = spec.Environment.Select(kv => $"{kv.Key}={kv.Value}").ToList(),
            Tty = false,
            OpenStdin = false,
            Labels = new Dictionary<string, string>(spec.Labels, StringComparer.Ordinal),
            ExposedPorts = exposedPorts.Count > 0 ? exposedPorts : null,
            HostConfig = hostConfig,
        };
    }

    private static SandboxInstanceInfo ToInstanceInfo(
        DockerContainerInspectResponse inspected,
        SandboxProviderKind kind,
        string fallbackWorkdir)
    {
        var mappings = new List<SandboxPortMapping>();
        if (inspected.NetworkSettings?.Ports is { Count: > 0 } ports)
        {
            foreach (var (key, bindings) in ports)
            {
                var slash = key.IndexOf('/');
                var portStr = slash > 0 ? key[..slash] : key;
                if (!int.TryParse(portStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var containerPort))
                {
                    continue;
                }
                int? hostPort = null;
                if (bindings is { Count: > 0 }
                    && int.TryParse(bindings[0].HostPort, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedHost))
                {
                    hostPort = parsedHost;
                }
                mappings.Add(new SandboxPortMapping
                {
                    ContainerPort = containerPort,
                    HostPort = hostPort,
                    PreviewUrl = hostPort is > 0 ? $"http://127.0.0.1:{hostPort}" : null,
                });
            }
        }

        var state = inspected.State?.Running == true
            ? SandboxInstanceState.Running
            : MapState(inspected.State?.Status);

        return new SandboxInstanceInfo(
            inspected.Id ?? "",
            kind,
            state,
            mappings,
            string.IsNullOrWhiteSpace(inspected.Config?.WorkingDir) ? fallbackWorkdir : inspected.Config!.WorkingDir!,
            inspected.Config?.Labels,
            inspected.State?.Error);
    }

    private static SandboxInstanceState MapState(string? status) =>
        (status ?? "").ToLowerInvariant() switch
        {
            "running" => SandboxInstanceState.Running,
            "created" or "restarting" => SandboxInstanceState.Starting,
            "exited" or "paused" or "stopped" => SandboxInstanceState.Stopped,
            "dead" => SandboxInstanceState.Error,
            _ => SandboxInstanceState.NotCreated,
        };
}
