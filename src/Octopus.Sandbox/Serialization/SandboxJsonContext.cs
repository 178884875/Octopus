using System.Text.Json.Serialization;

namespace Octopus.Sandbox.Serialization;

#region Docker Engine REST DTOs

internal sealed class DockerVersionResponse
{
    [JsonPropertyName("Version")]
    public string? Version { get; set; }

    [JsonPropertyName("ApiVersion")]
    public string? ApiVersion { get; set; }
}

internal sealed class DockerContainerCreateRequest
{
    [JsonPropertyName("Image")]
    public string Image { get; set; } = "";

    [JsonPropertyName("Cmd")]
    public List<string>? Cmd { get; set; }

    [JsonPropertyName("WorkingDir")]
    public string? WorkingDir { get; set; }

    [JsonPropertyName("Env")]
    public List<string>? Env { get; set; }

    [JsonPropertyName("Tty")]
    public bool Tty { get; set; }

    [JsonPropertyName("OpenStdin")]
    public bool OpenStdin { get; set; }

    [JsonPropertyName("Labels")]
    public Dictionary<string, string>? Labels { get; set; }

    [JsonPropertyName("ExposedPorts")]
    public Dictionary<string, DockerEmptyObject>? ExposedPorts { get; set; }

    [JsonPropertyName("HostConfig")]
    public DockerHostConfig? HostConfig { get; set; }
}

internal sealed class DockerEmptyObject;

internal sealed class DockerHostConfig
{
    [JsonPropertyName("Binds")]
    public List<string>? Binds { get; set; }

    [JsonPropertyName("CapDrop")]
    public List<string>? CapDrop { get; set; }

    [JsonPropertyName("SecurityOpt")]
    public List<string>? SecurityOpt { get; set; }

    [JsonPropertyName("NetworkMode")]
    public string? NetworkMode { get; set; }

    [JsonPropertyName("Memory")]
    public long? Memory { get; set; }

    [JsonPropertyName("NanoCpus")]
    public long? NanoCpus { get; set; }

    [JsonPropertyName("PidsLimit")]
    public long? PidsLimit { get; set; }

    [JsonPropertyName("ExtraHosts")]
    public List<string>? ExtraHosts { get; set; }

    [JsonPropertyName("PortBindings")]
    public Dictionary<string, List<DockerPortBinding>>? PortBindings { get; set; }

    [JsonPropertyName("Tmpfs")]
    public Dictionary<string, string>? Tmpfs { get; set; }
}

internal sealed class DockerPortBinding
{
    [JsonPropertyName("HostIp")]
    public string? HostIp { get; set; }

    [JsonPropertyName("HostPort")]
    public string? HostPort { get; set; }
}

internal sealed class DockerContainerCreateResponse
{
    [JsonPropertyName("Id")]
    public string? Id { get; set; }
}

internal sealed class DockerContainerInspectResponse
{
    [JsonPropertyName("Id")]
    public string? Id { get; set; }

    [JsonPropertyName("Name")]
    public string? Name { get; set; }

    [JsonPropertyName("Config")]
    public DockerContainerConfig? Config { get; set; }

    [JsonPropertyName("State")]
    public DockerContainerState? State { get; set; }

    [JsonPropertyName("NetworkSettings")]
    public DockerNetworkSettings? NetworkSettings { get; set; }
}

internal sealed class DockerContainerConfig
{
    [JsonPropertyName("WorkingDir")]
    public string? WorkingDir { get; set; }

    [JsonPropertyName("Labels")]
    public Dictionary<string, string>? Labels { get; set; }
}

internal sealed class DockerContainerState
{
    [JsonPropertyName("Status")]
    public string? Status { get; set; }

    [JsonPropertyName("Running")]
    public bool Running { get; set; }

    [JsonPropertyName("Error")]
    public string? Error { get; set; }
}

internal sealed class DockerNetworkSettings
{
    [JsonPropertyName("Ports")]
    public Dictionary<string, List<DockerPortBinding>?>? Ports { get; set; }
}

internal sealed class DockerContainerSummary
{
    [JsonPropertyName("Id")]
    public string? Id { get; set; }

    [JsonPropertyName("State")]
    public string? State { get; set; }

    [JsonPropertyName("Labels")]
    public Dictionary<string, string>? Labels { get; set; }

    [JsonPropertyName("Ports")]
    public List<DockerSummaryPort>? Ports { get; set; }
}

internal sealed class DockerSummaryPort
{
    [JsonPropertyName("PrivatePort")]
    public int PrivatePort { get; set; }

    [JsonPropertyName("PublicPort")]
    public int? PublicPort { get; set; }
}

internal sealed class DockerExecCreateRequest
{
    [JsonPropertyName("AttachStdin")]
    public bool AttachStdin { get; set; } = true;

    [JsonPropertyName("AttachStdout")]
    public bool AttachStdout { get; set; } = true;

    [JsonPropertyName("AttachStderr")]
    public bool AttachStderr { get; set; } = true;

    [JsonPropertyName("Tty")]
    public bool Tty { get; set; } = true;

    [JsonPropertyName("Cmd")]
    public List<string> Cmd { get; set; } = [];

    [JsonPropertyName("Env")]
    public List<string>? Env { get; set; }

    [JsonPropertyName("WorkingDir")]
    public string? WorkingDir { get; set; }

    [JsonPropertyName("User")]
    public string? User { get; set; }
}

internal sealed class DockerExecCreateResponse
{
    [JsonPropertyName("Id")]
    public string? Id { get; set; }
}

internal sealed class DockerExecStartRequest
{
    [JsonPropertyName("Detach")]
    public bool Detach { get; set; }

    [JsonPropertyName("Tty")]
    public bool Tty { get; set; } = true;
}

internal sealed class DockerExecInspectResponse
{
    [JsonPropertyName("Running")]
    public bool Running { get; set; }

    [JsonPropertyName("ExitCode")]
    public int? ExitCode { get; set; }

    [JsonPropertyName("Pid")]
    public int Pid { get; set; }
}

#endregion

#region OpenSandbox REST & Terminal WS DTOs

internal sealed class OpenSandboxCreateRequest
{
    [JsonPropertyName("image")]
    public OpenSandboxImageSpec Image { get; set; } = new();

    [JsonPropertyName("env")]
    public Dictionary<string, string>? Env { get; set; }

    [JsonPropertyName("metadata")]
    public Dictionary<string, string>? Metadata { get; set; }

    [JsonPropertyName("resourceLimits")]
    public Dictionary<string, string>? ResourceLimits { get; set; }

    [JsonPropertyName("networkPolicy")]
    public OpenSandboxNetworkPolicyDto? NetworkPolicy { get; set; }

    [JsonPropertyName("timeout")]
    public int? Timeout { get; set; }
}

internal sealed class OpenSandboxImageSpec
{
    [JsonPropertyName("uri")]
    public string Uri { get; set; } = "";
}

internal sealed class OpenSandboxNetworkPolicyDto
{
    [JsonPropertyName("defaultAction")]
    public string DefaultAction { get; set; } = "Allow";
}

internal sealed class OpenSandboxInfoResponse
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("status")]
    public OpenSandboxStatusDto? Status { get; set; }

    [JsonPropertyName("metadata")]
    public Dictionary<string, string>? Metadata { get; set; }
}

internal sealed class OpenSandboxStatusDto
{
    [JsonPropertyName("state")]
    public string? State { get; set; }

    [JsonPropertyName("message")]
    public string? Message { get; set; }
}

internal sealed class OpenSandboxListResponse
{
    [JsonPropertyName("items")]
    public List<OpenSandboxInfoResponse>? Items { get; set; }
}

internal sealed class OpenSandboxEndpointResponse
{
    [JsonPropertyName("endpoint")]
    public string? Endpoint { get; set; }

    [JsonPropertyName("url")]
    public string? Url { get; set; }
}

internal sealed class OpenSandboxTerminalInputFrame
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "input";

    [JsonPropertyName("data")]
    public string Data { get; set; } = "";
}

internal sealed class OpenSandboxTerminalResizeFrame
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "resize";

    [JsonPropertyName("cols")]
    public int Cols { get; set; }

    [JsonPropertyName("rows")]
    public int Rows { get; set; }
}

internal sealed class OpenSandboxControlPlaneCreateRequest
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("image")]
    public string Image { get; set; } = "";

    [JsonPropertyName("cpu")]
    public string? Cpu { get; set; }

    [JsonPropertyName("memory")]
    public string? Memory { get; set; }

    [JsonPropertyName("pidsLimit")]
    public long? PidsLimit { get; set; }

    [JsonPropertyName("networkPolicyAction")]
    public string? NetworkPolicyAction { get; set; }

    [JsonPropertyName("pool")]
    public string? Pool { get; set; }

    [JsonPropertyName("env")]
    public Dictionary<string, string>? Env { get; set; }

    [JsonPropertyName("metadata")]
    public Dictionary<string, string>? Metadata { get; set; }
}

internal sealed class OpenSandboxControlPlaneInstanceResponse
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("state")]
    public string? State { get; set; }

    [JsonPropertyName("metadata")]
    public Dictionary<string, string>? Metadata { get; set; }
}

internal sealed class OpenSandboxControlPlanePreviewResponse
{
    [JsonPropertyName("url")]
    public string? Url { get; set; }

    [JsonPropertyName("hostOrPath")]
    public string? HostOrPath { get; set; }
}

internal sealed class OpenSandboxExecRequest
{
    [JsonPropertyName("command")]
    public string Command { get; set; } = "";

    [JsonPropertyName("workingDirectory")]
    public string? WorkingDirectory { get; set; }

    [JsonPropertyName("timeoutSeconds")]
    public int? TimeoutSeconds { get; set; }
}

#endregion

[JsonSourceGenerationOptions(
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(DockerVersionResponse))]
[JsonSerializable(typeof(DockerContainerCreateRequest))]
[JsonSerializable(typeof(DockerContainerCreateResponse))]
[JsonSerializable(typeof(DockerContainerInspectResponse))]
[JsonSerializable(typeof(List<DockerContainerSummary>))]
[JsonSerializable(typeof(DockerExecCreateRequest))]
[JsonSerializable(typeof(DockerExecCreateResponse))]
[JsonSerializable(typeof(DockerExecStartRequest))]
[JsonSerializable(typeof(DockerExecInspectResponse))]
[JsonSerializable(typeof(OpenSandboxCreateRequest))]
[JsonSerializable(typeof(OpenSandboxInfoResponse))]
[JsonSerializable(typeof(OpenSandboxListResponse))]
[JsonSerializable(typeof(OpenSandboxEndpointResponse))]
[JsonSerializable(typeof(OpenSandboxTerminalInputFrame))]
[JsonSerializable(typeof(OpenSandboxTerminalResizeFrame))]
[JsonSerializable(typeof(OpenSandboxControlPlaneCreateRequest))]
[JsonSerializable(typeof(OpenSandboxControlPlaneInstanceResponse))]
[JsonSerializable(typeof(List<OpenSandboxControlPlaneInstanceResponse>))]
[JsonSerializable(typeof(OpenSandboxControlPlanePreviewResponse))]
[JsonSerializable(typeof(OpenSandboxExecRequest))]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal sealed partial class SandboxJsonContext : JsonSerializerContext;
