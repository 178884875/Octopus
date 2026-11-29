using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Octopus.Core.Sandboxes;
using Octopus.Sandbox.Serialization;
using Octopus.Terminal;

namespace Octopus.Sandbox.Providers.OpenSandbox;

/// <summary>
/// Self-hosted OpenSandbox provider supporting BOTH single-node <c>OpenSandbox.Server</c> (<c>/v1/sandboxes</c>)
/// and multi-node <c>OpenSandbox.ControlPlane</c> (<c>/api/v1/instances</c>), with WebSocket PTY and signed preview URLs.
/// </summary>
public sealed class OpenSandboxProvider : ISandboxProvider
{
    private const string ApiKeyHeader = "OPEN-SANDBOX-API-KEY";
    private readonly Func<HttpClient> _httpFactory;

    public OpenSandboxProvider()
        : this(() => new HttpClient { Timeout = TimeSpan.FromSeconds(60) })
    {
    }

    internal OpenSandboxProvider(HttpMessageHandler handler)
        : this(() => new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(60) })
    {
    }

    private OpenSandboxProvider(Func<HttpClient> httpFactory)
    {
        _httpFactory = httpFactory;
    }

    public SandboxProviderKind Kind => SandboxProviderKind.OpenSandbox;

    public SandboxProviderCapabilities Capabilities => SandboxProviderCapabilities.For(Kind);

    public async Task<SandboxDetectionResult> DetectAsync(
        string? endpointOverride = null,
        string? apiKey = null,
        string? sshHost = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(endpointOverride))
        {
            return new SandboxDetectionResult(Kind, Available: false, Detail: "OpenSandbox endpoint URL is not configured.");
        }

        if (!TryNormalizeBaseUri(endpointOverride, out var baseUri))
        {
            return new SandboxDetectionResult(Kind, Available: false, Endpoint: endpointOverride, Detail: "Invalid OpenSandbox URL.");
        }

        try
        {
            using var http = _httpFactory();
            using var healthReq = new HttpRequestMessage(HttpMethod.Get, new Uri(baseUri, "health"));
            using var healthRes = await http.SendAsync(healthReq, cancellationToken).ConfigureAwait(false);
            if (!healthRes.IsSuccessStatusCode)
            {
                return new SandboxDetectionResult(Kind, Available: false, Endpoint: baseUri.ToString(), Detail: $"Health check returned {(int)healthRes.StatusCode}.");
            }

            // Probe DataPlane (/v1/sandboxes) first, then ControlPlane (/api/v1/instances).
            using var dpReq = BuildRequest(HttpMethod.Get, new Uri(baseUri, "v1/sandboxes"), apiKey);
            using var dpRes = await http.SendAsync(dpReq, cancellationToken).ConfigureAwait(false);
            if (dpRes.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return new SandboxDetectionResult(Kind, Available: false, Endpoint: baseUri.ToString(), Detail: "Authentication failed: check OPEN-SANDBOX-API-KEY.");
            }
            if (dpRes.IsSuccessStatusCode)
            {
                return new SandboxDetectionResult(Kind, Available: true, Version: "OpenSandbox Server", Endpoint: baseUri.ToString());
            }

            using var cpReq = BuildRequest(HttpMethod.Get, new Uri(baseUri, "api/v1/instances"), apiKey);
            using var cpRes = await http.SendAsync(cpReq, cancellationToken).ConfigureAwait(false);
            if (cpRes.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return new SandboxDetectionResult(Kind, Available: false, Endpoint: baseUri.ToString(), Detail: "Authentication failed: check OPEN-SANDBOX-API-KEY.");
            }
            if (cpRes.IsSuccessStatusCode)
            {
                return new SandboxDetectionResult(Kind, Available: true, Version: "OpenSandbox ControlPlane", Endpoint: baseUri.ToString());
            }

            return new SandboxDetectionResult(Kind, Available: true, Version: "OpenSandbox", Endpoint: baseUri.ToString());
        }
        catch (Exception e)
        {
            return new SandboxDetectionResult(Kind, Available: false, Endpoint: baseUri.ToString(), Detail: e.Message);
        }
    }

    public async Task<SandboxInstanceInfo> EnsureInstanceAsync(
        SandboxInstanceSpec spec,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        var baseUri = RequireBaseUri(spec.Profile.Endpoint);
        using var http = _httpFactory();
        var isControlPlane = IsControlPlaneProfile(spec.Profile, baseUri);

        if (!string.IsNullOrWhiteSpace(spec.ExistingInstanceId))
        {
            var existing = isControlPlane
                ? await InspectControlPlaneAsync(http, baseUri, spec.ExistingInstanceId, spec.ApiKey, spec.ExposedPorts, spec.ContainerWorkdir, cancellationToken).ConfigureAwait(false)
                : await InspectDataPlaneAsync(http, baseUri, spec.ExistingInstanceId, spec.ApiKey, spec.ExposedPorts, spec.ContainerWorkdir, cancellationToken).ConfigureAwait(false);

            if (existing is not null)
            {
                if (existing.State == SandboxInstanceState.Stopped)
                {
                    onProgress?.Invoke($"Resuming OpenSandbox {existing.InstanceId}...");
                    var resumePath = isControlPlane
                        ? $"api/v1/instances/{Uri.EscapeDataString(existing.InstanceId)}/start"
                        : $"v1/sandboxes/{Uri.EscapeDataString(existing.InstanceId)}/resume";
                    using var resumeReq = BuildRequest(HttpMethod.Post, new Uri(baseUri, resumePath), spec.ApiKey, "{}");
                    using var resumeRes = await http.SendAsync(resumeReq, cancellationToken).ConfigureAwait(false);
                    if (resumeRes.IsSuccessStatusCode)
                    {
                        var resumed = isControlPlane
                            ? await InspectControlPlaneAsync(http, baseUri, existing.InstanceId, spec.ApiKey, spec.ExposedPorts, spec.ContainerWorkdir, cancellationToken).ConfigureAwait(false)
                            : await InspectDataPlaneAsync(http, baseUri, existing.InstanceId, spec.ApiKey, spec.ExposedPorts, spec.ContainerWorkdir, cancellationToken).ConfigureAwait(false);
                        if (resumed is not null)
                        {
                            return resumed;
                        }
                    }
                }
                else if (existing.State == SandboxInstanceState.Running)
                {
                    return existing;
                }
            }
        }

        if (isControlPlane)
        {
            return await CreateControlPlaneAsync(http, baseUri, spec, onProgress, cancellationToken).ConfigureAwait(false);
        }

        return await CreateDataPlaneAsync(http, baseUri, spec, onProgress, cancellationToken).ConfigureAwait(false);
    }

    public async Task<SandboxInstanceInfo?> InspectInstanceAsync(
        SandboxProfile profile,
        string instanceId,
        string? apiKey = null,
        CancellationToken cancellationToken = default)
    {
        var baseUri = RequireBaseUri(profile.Endpoint);
        using var http = _httpFactory();
        return IsControlPlaneProfile(profile, baseUri)
            ? await InspectControlPlaneAsync(http, baseUri, instanceId, apiKey, profile.ExposedPorts, profile.MountPolicy.ContainerWorkdir, cancellationToken).ConfigureAwait(false)
            : await InspectDataPlaneAsync(http, baseUri, instanceId, apiKey, profile.ExposedPorts, profile.MountPolicy.ContainerWorkdir, cancellationToken).ConfigureAwait(false);
    }

    public async Task StopInstanceAsync(
        SandboxProfile profile,
        string instanceId,
        string? apiKey = null,
        CancellationToken cancellationToken = default)
    {
        var baseUri = RequireBaseUri(profile.Endpoint);
        using var http = _httpFactory();
        var path = IsControlPlaneProfile(profile, baseUri)
            ? $"api/v1/instances/{Uri.EscapeDataString(instanceId)}/stop"
            : $"v1/sandboxes/{Uri.EscapeDataString(instanceId)}/pause";
        using var req = BuildRequest(HttpMethod.Post, new Uri(baseUri, path), apiKey, "{}");
        using var res = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        if (res.StatusCode == HttpStatusCode.NotFound)
        {
            return;
        }
        res.EnsureSuccessStatusCode();
    }

    public async Task DestroyInstanceAsync(
        SandboxProfile profile,
        string instanceId,
        string? apiKey = null,
        CancellationToken cancellationToken = default)
    {
        var baseUri = RequireBaseUri(profile.Endpoint);
        using var http = _httpFactory();
        var path = IsControlPlaneProfile(profile, baseUri)
            ? $"api/v1/instances/{Uri.EscapeDataString(instanceId)}"
            : $"v1/sandboxes/{Uri.EscapeDataString(instanceId)}";
        using var req = BuildRequest(HttpMethod.Delete, new Uri(baseUri, path), apiKey);
        using var res = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        if (res.StatusCode == HttpStatusCode.NotFound)
        {
            return;
        }
        res.EnsureSuccessStatusCode();
    }

    public async Task<IReadOnlyList<SandboxInstanceInfo>> ListManagedInstancesAsync(
        SandboxProfile profile,
        string? apiKey = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryNormalizeBaseUri(profile.Endpoint, out var baseUri))
        {
            return [];
        }

        using var http = _httpFactory();
        if (IsControlPlaneProfile(profile, baseUri))
        {
            using var cpReq = BuildRequest(HttpMethod.Get, new Uri(baseUri, "api/v1/instances"), apiKey);
            using var cpRes = await http.SendAsync(cpReq, cancellationToken).ConfigureAwait(false);
            if (!cpRes.IsSuccessStatusCode) return [];
            var cpBody = await cpRes.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var cpItems = JsonSerializer.Deserialize(cpBody, SandboxJsonContext.Default.ListOpenSandboxControlPlaneInstanceResponse) ?? [];
            return cpItems
                .Where(i => !string.IsNullOrWhiteSpace(i.Id)
                    && i.Metadata is not null
                    && i.Metadata.TryGetValue(SandboxLabels.Managed, out var f)
                    && string.Equals(f, SandboxLabels.ManagedValue, StringComparison.OrdinalIgnoreCase))
                .Select(i => new SandboxInstanceInfo(i.Id!, Kind, MapState(i.State), [], profile.MountPolicy.ContainerWorkdir, i.Metadata))
                .ToList();
        }

        using var req = BuildRequest(HttpMethod.Get, new Uri(baseUri, "v1/sandboxes"), apiKey);
        using var res = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            return [];
        }

        var body = await res.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var list = JsonSerializer.Deserialize(body, SandboxJsonContext.Default.OpenSandboxListResponse);
        var items = list?.Items ?? [];
        var managed = new List<SandboxInstanceInfo>();
        foreach (var item in items)
        {
            if (string.IsNullOrWhiteSpace(item.Id))
            {
                continue;
            }
            if (item.Metadata is not null
                && item.Metadata.TryGetValue(SandboxLabels.Managed, out var flag)
                && string.Equals(flag, SandboxLabels.ManagedValue, StringComparison.OrdinalIgnoreCase))
            {
                managed.Add(new SandboxInstanceInfo(
                    item.Id,
                    Kind,
                    MapState(item.Status?.State),
                    [],
                    profile.MountPolicy.ContainerWorkdir,
                    item.Metadata,
                    item.Status?.Message));
            }
        }
        return managed;
    }

    public async Task<ITerminalConnection> AttachTerminalAsync(
        SandboxProfile profile,
        string instanceId,
        SandboxExecSpec exec,
        int columns,
        int rows,
        string? apiKey = null,
        CancellationToken cancellationToken = default)
    {
        var baseUri = RequireBaseUri(profile.Endpoint);
        var wsScheme = baseUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ? "wss" : "ws";
        var wsPath = IsControlPlaneProfile(profile, baseUri)
            ? $"{baseUri.AbsolutePath.TrimEnd('/')}/api/v1/instances/{Uri.EscapeDataString(instanceId)}/terminal"
            : $"{baseUri.AbsolutePath.TrimEnd('/')}/v1/sandboxes/{Uri.EscapeDataString(instanceId)}/terminal";
        var wsBuilder = new UriBuilder(baseUri)
        {
            Scheme = wsScheme,
            Path = wsPath,
        };
        if (exec.Command.Count > 0)
        {
            var shellCmd = string.Join(' ', exec.Command);
            wsBuilder.Query = $"shell={Uri.EscapeDataString(shellCmd)}";
        }

        var socket = new ClientWebSocket();
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            socket.Options.SetRequestHeader(ApiKeyHeader, apiKey.Trim());
        }

        try
        {
            await socket.ConnectAsync(wsBuilder.Uri, cancellationToken).ConfigureAwait(false);
            var connection = new OpenSandboxPtyConnection(socket);
            await connection.ResizeAsync(columns, rows, 0, 0).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public async Task<string> GetLogsAsync(
        SandboxProfile profile,
        string instanceId,
        int tailLines = 200,
        string? apiKey = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryNormalizeBaseUri(profile.Endpoint, out var baseUri))
        {
            return "";
        }
        using var http = _httpFactory();
        var tail = Math.Clamp(tailLines, 1, 2000);
        var path = IsControlPlaneProfile(profile, baseUri)
            ? $"api/v1/instances/{Uri.EscapeDataString(instanceId)}/logs?tail={tail}"
            : $"v1/sandboxes/{Uri.EscapeDataString(instanceId)}/logs?tail={tail}";
        using var req = BuildRequest(HttpMethod.Get, new Uri(baseUri, path), apiKey);
        using var res = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            return "";
        }
        return await res.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static bool IsControlPlaneProfile(SandboxProfile profile, Uri baseUri) =>
        !string.IsNullOrWhiteSpace(profile.CloudPool)
        || baseUri.AbsolutePath.Contains("/api/v1", StringComparison.OrdinalIgnoreCase);

    internal static OpenSandboxCreateRequest BuildCreatePayload(SandboxInstanceSpec spec)
    {
        var limits = new Dictionary<string, string>(StringComparer.Ordinal);
        if (spec.Resources.CpuMilli > 0)
        {
            limits["cpu"] = $"{spec.Resources.CpuMilli}m";
        }
        if (spec.Resources.MemoryMb > 0)
        {
            limits["memory"] = $"{spec.Resources.MemoryMb}Mi";
        }

        var metadata = new Dictionary<string, string>(spec.Labels, StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(spec.Profile.CloudPool))
        {
            metadata["pool"] = spec.Profile.CloudPool.Trim();
        }

        return new OpenSandboxCreateRequest
        {
            Image = new OpenSandboxImageSpec { Uri = spec.Image },
            Env = new Dictionary<string, string>(spec.Environment, StringComparer.Ordinal),
            Metadata = metadata,
            ResourceLimits = limits.Count > 0 ? limits : null,
            NetworkPolicy = new OpenSandboxNetworkPolicyDto { DefaultAction = MapNetworkAction(spec.NetworkPolicy) },
            Timeout = spec.Resources.IdleStopMinutes > 0 ? spec.Resources.IdleStopMinutes * 60 : null,
        };
    }

    internal static OpenSandboxControlPlaneCreateRequest BuildControlPlaneCreatePayload(SandboxInstanceSpec spec) =>
        new()
        {
            Name = spec.InstanceName,
            Image = spec.Image,
            Cpu = spec.Resources.CpuMilli > 0 ? $"{spec.Resources.CpuMilli}m" : null,
            Memory = spec.Resources.MemoryMb > 0 ? $"{spec.Resources.MemoryMb}Mi" : null,
            PidsLimit = spec.Resources.PidsLimit > 0 ? spec.Resources.PidsLimit : null,
            NetworkPolicyAction = MapNetworkAction(spec.NetworkPolicy),
            Pool = string.IsNullOrWhiteSpace(spec.Profile.CloudPool) ? null : spec.Profile.CloudPool.Trim(),
            Env = new Dictionary<string, string>(spec.Environment, StringComparer.Ordinal),
            Metadata = new Dictionary<string, string>(spec.Labels, StringComparer.Ordinal),
        };

    private static string MapNetworkAction(SandboxNetworkPolicy policy) => policy switch
    {
        SandboxNetworkPolicy.Deny => "Deny",
        SandboxNetworkPolicy.EgressOnly => "Internal",
        _ => "Allow",
    };

    private async Task<SandboxInstanceInfo> CreateDataPlaneAsync(
        HttpClient http,
        Uri baseUri,
        SandboxInstanceSpec spec,
        Action<string>? onProgress,
        CancellationToken cancellationToken)
    {
        onProgress?.Invoke($"Provisioning OpenSandbox ({spec.Image})...");
        var payload = BuildCreatePayload(spec);
        var json = JsonSerializer.Serialize(payload, SandboxJsonContext.Default.OpenSandboxCreateRequest);
        using var req = BuildRequest(HttpMethod.Post, new Uri(baseUri, "v1/sandboxes"), spec.ApiKey, json);
        using var res = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        var body = await res.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"OpenSandbox create failed ({(int)res.StatusCode}): {body}");
        }

        var created = JsonSerializer.Deserialize(body, SandboxJsonContext.Default.OpenSandboxInfoResponse);
        if (string.IsNullOrWhiteSpace(created?.Id))
        {
            throw new InvalidOperationException("OpenSandbox returned an empty sandbox ID.");
        }

        await RunInitCommandsAsync(http, baseUri, $"v1/sandboxes/{Uri.EscapeDataString(created.Id)}/exec", spec, onProgress, cancellationToken).ConfigureAwait(false);

        var ports = await ResolveDataPlanePortsAsync(http, baseUri, created.Id, spec.ApiKey, spec.ExposedPorts, cancellationToken).ConfigureAwait(false);
        return new SandboxInstanceInfo(
            created.Id,
            Kind,
            MapState(created.Status?.State),
            ports,
            spec.ContainerWorkdir,
            created.Metadata ?? spec.Labels,
            created.Status?.Message);
    }

    private async Task<SandboxInstanceInfo> CreateControlPlaneAsync(
        HttpClient http,
        Uri baseUri,
        SandboxInstanceSpec spec,
        Action<string>? onProgress,
        CancellationToken cancellationToken)
    {
        onProgress?.Invoke($"Scheduling OpenSandbox ControlPlane instance ({spec.Image})...");
        var payload = BuildControlPlaneCreatePayload(spec);
        var json = JsonSerializer.Serialize(payload, SandboxJsonContext.Default.OpenSandboxControlPlaneCreateRequest);
        using var req = BuildRequest(HttpMethod.Post, new Uri(baseUri, "api/v1/instances"), spec.ApiKey, json);
        using var res = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        var body = await res.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"OpenSandbox ControlPlane create failed ({(int)res.StatusCode}): {body}");
        }

        var created = JsonSerializer.Deserialize(body, SandboxJsonContext.Default.OpenSandboxControlPlaneInstanceResponse);
        if (string.IsNullOrWhiteSpace(created?.Id))
        {
            throw new InvalidOperationException("OpenSandbox ControlPlane returned an empty instance ID.");
        }

        await RunInitCommandsAsync(http, baseUri, $"api/v1/instances/{Uri.EscapeDataString(created.Id)}/exec", spec, onProgress, cancellationToken).ConfigureAwait(false);

        var ports = await ResolveControlPlanePortsAsync(http, baseUri, created.Id, spec.ApiKey, spec.ExposedPorts, cancellationToken).ConfigureAwait(false);
        return new SandboxInstanceInfo(
            created.Id,
            Kind,
            MapState(created.State),
            ports,
            spec.ContainerWorkdir,
            created.Metadata ?? spec.Labels);
    }

    private static async Task RunInitCommandsAsync(
        HttpClient http,
        Uri baseUri,
        string execRelativePath,
        SandboxInstanceSpec spec,
        Action<string>? onProgress,
        CancellationToken cancellationToken)
    {
        if (spec.InitCommands is not { Count: > 0 })
        {
            return;
        }

        foreach (var cmd in spec.InitCommands)
        {
            if (string.IsNullOrWhiteSpace(cmd))
            {
                continue;
            }
            onProgress?.Invoke($"Running init command: {cmd}");
            var payload = new OpenSandboxExecRequest
            {
                Command = cmd,
                WorkingDirectory = spec.ContainerWorkdir,
                TimeoutSeconds = 120,
            };
            var json = JsonSerializer.Serialize(payload, SandboxJsonContext.Default.OpenSandboxExecRequest);
            try
            {
                using var req = BuildRequest(HttpMethod.Post, new Uri(baseUri, execRelativePath), spec.ApiKey, json);
                using var res = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
                _ = await res.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort init execution; never block terminal attach if remote exec endpoint is unavailable.
            }
        }
    }

    private static async Task<SandboxInstanceInfo?> InspectDataPlaneAsync(
        HttpClient http,
        Uri baseUri,
        string instanceId,
        string? apiKey,
        IReadOnlyList<int> exposedPorts,
        string workdir,
        CancellationToken cancellationToken)
    {
        using var req = BuildRequest(HttpMethod.Get, new Uri(baseUri, $"v1/sandboxes/{Uri.EscapeDataString(instanceId)}"), apiKey);
        using var res = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        if (res.StatusCode == HttpStatusCode.NotFound) return null;
        res.EnsureSuccessStatusCode();
        var body = await res.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var info = JsonSerializer.Deserialize(body, SandboxJsonContext.Default.OpenSandboxInfoResponse);
        if (string.IsNullOrWhiteSpace(info?.Id)) return null;

        var ports = await ResolveDataPlanePortsAsync(http, baseUri, info.Id, apiKey, exposedPorts, cancellationToken).ConfigureAwait(false);
        return new SandboxInstanceInfo(
            info.Id,
            SandboxProviderKind.OpenSandbox,
            MapState(info.Status?.State),
            ports,
            workdir,
            info.Metadata,
            info.Status?.Message);
    }

    private static async Task<SandboxInstanceInfo?> InspectControlPlaneAsync(
        HttpClient http,
        Uri baseUri,
        string instanceId,
        string? apiKey,
        IReadOnlyList<int> exposedPorts,
        string workdir,
        CancellationToken cancellationToken)
    {
        using var req = BuildRequest(HttpMethod.Get, new Uri(baseUri, $"api/v1/instances/{Uri.EscapeDataString(instanceId)}"), apiKey);
        using var res = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        if (res.StatusCode == HttpStatusCode.NotFound) return null;
        res.EnsureSuccessStatusCode();
        var body = await res.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var info = JsonSerializer.Deserialize(body, SandboxJsonContext.Default.OpenSandboxControlPlaneInstanceResponse);
        if (string.IsNullOrWhiteSpace(info?.Id)) return null;

        var ports = await ResolveControlPlanePortsAsync(http, baseUri, info.Id, apiKey, exposedPorts, cancellationToken).ConfigureAwait(false);
        return new SandboxInstanceInfo(
            info.Id,
            SandboxProviderKind.OpenSandbox,
            MapState(info.State),
            ports,
            workdir,
            info.Metadata);
    }

    private static async Task<IReadOnlyList<SandboxPortMapping>> ResolveDataPlanePortsAsync(
        HttpClient http,
        Uri baseUri,
        string sandboxId,
        string? apiKey,
        IReadOnlyList<int> exposedPorts,
        CancellationToken cancellationToken)
    {
        if (exposedPorts.Count == 0) return [];
        var mappings = new List<SandboxPortMapping>(exposedPorts.Count);
        foreach (var port in exposedPorts)
        {
            string? previewUrl = null;
            try
            {
                using var req = BuildRequest(
                    HttpMethod.Get,
                    new Uri(baseUri, $"v1/sandboxes/{Uri.EscapeDataString(sandboxId)}/endpoints/{port.ToString(CultureInfo.InvariantCulture)}"),
                    apiKey);
                using var res = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
                if (res.IsSuccessStatusCode)
                {
                    var body = await res.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    var endpoint = JsonSerializer.Deserialize(body, SandboxJsonContext.Default.OpenSandboxEndpointResponse);
                    previewUrl = !string.IsNullOrWhiteSpace(endpoint?.Url) ? endpoint.Url : endpoint?.Endpoint;
                }
            }
            catch
            {
            }

            mappings.Add(new SandboxPortMapping { ContainerPort = port, PreviewUrl = previewUrl });
        }
        return mappings;
    }

    private static async Task<IReadOnlyList<SandboxPortMapping>> ResolveControlPlanePortsAsync(
        HttpClient http,
        Uri baseUri,
        string instanceId,
        string? apiKey,
        IReadOnlyList<int> exposedPorts,
        CancellationToken cancellationToken)
    {
        if (exposedPorts.Count == 0) return [];
        var mappings = new List<SandboxPortMapping>(exposedPorts.Count);
        foreach (var port in exposedPorts)
        {
            string? previewUrl = null;
            try
            {
                using var req = BuildRequest(
                    HttpMethod.Get,
                    new Uri(baseUri, $"api/v1/instances/{Uri.EscapeDataString(instanceId)}/previews/{port.ToString(CultureInfo.InvariantCulture)}"),
                    apiKey);
                using var res = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
                if (res.IsSuccessStatusCode)
                {
                    var body = await res.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    var preview = JsonSerializer.Deserialize(body, SandboxJsonContext.Default.OpenSandboxControlPlanePreviewResponse);
                    previewUrl = !string.IsNullOrWhiteSpace(preview?.Url) ? preview.Url : preview?.HostOrPath;
                }
            }
            catch
            {
            }

            mappings.Add(new SandboxPortMapping { ContainerPort = port, PreviewUrl = previewUrl });
        }
        return mappings;
    }

    private static HttpRequestMessage BuildRequest(HttpMethod method, Uri uri, string? apiKey, string? jsonBody = null)
    {
        var req = new HttpRequestMessage(method, uri);
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            req.Headers.TryAddWithoutValidation(ApiKeyHeader, apiKey.Trim());
        }
        if (jsonBody is not null)
        {
            req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }
        return req;
    }

    private static Uri RequireBaseUri(string? endpoint)
    {
        if (!TryNormalizeBaseUri(endpoint, out var uri))
        {
            throw new InvalidOperationException("OpenSandbox profile requires a valid http(s):// endpoint URL.");
        }
        return uri;
    }

    private static bool TryNormalizeBaseUri(string? endpoint, out Uri uri)
    {
        uri = default!;
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            return false;
        }
        var trimmed = endpoint.Trim().TrimEnd('/') + "/";
        return Uri.TryCreate(trimmed, UriKind.Absolute, out uri!)
            && uri.Scheme is "http" or "https";
    }

    private static SandboxInstanceState MapState(string? state) =>
        (state ?? "").ToLowerInvariant() switch
        {
            "running" => SandboxInstanceState.Running,
            "pending" or "starting" or "creating" or "scheduling" => SandboxInstanceState.Starting,
            "paused" or "stopped" or "hibernated" => SandboxInstanceState.Stopped,
            "failed" or "error" => SandboxInstanceState.Error,
            _ => SandboxInstanceState.NotCreated,
        };
}
