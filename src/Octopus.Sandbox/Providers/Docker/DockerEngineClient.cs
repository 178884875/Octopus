using System.Formats.Tar;
using System.IO.Compression;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Octopus.Sandbox.Serialization;

namespace Octopus.Sandbox.Providers.Docker;

internal enum DockerTransportKind
{
    UnixSocket,
    NamedPipe,
    Http,
}

internal sealed record DockerEndpoint(
    DockerTransportKind Kind,
    string DisplayAddress,
    string? SocketPath,
    string? PipeName,
    Uri? BaseUri)
{
    public static DockerEndpoint Resolve(string? configuredEndpoint, bool podman = false)
    {
        if (!string.IsNullOrWhiteSpace(configuredEndpoint))
        {
            return Parse(configuredEndpoint.Trim());
        }

        if (!podman)
        {
            var dockerHost = Environment.GetEnvironmentVariable("DOCKER_HOST");
            if (!string.IsNullOrWhiteSpace(dockerHost))
            {
                return Parse(dockerHost.Trim());
            }
        }

        if (OperatingSystem.IsWindows())
        {
            var pipe = podman ? "podman-machine-default" : "docker_engine";
            return new DockerEndpoint(DockerTransportKind.NamedPipe, $@"npipe:////./pipe/{pipe}", null, pipe, null);
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var candidates = podman
            ? GetPodmanSocketCandidates(home)
            : GetDockerSocketCandidates(home);

        foreach (var path in candidates)
        {
            if (File.Exists(path))
            {
                return new DockerEndpoint(DockerTransportKind.UnixSocket, $"unix://{path}", path, null, null);
            }
        }

        var fallback = candidates[0];
        return new DockerEndpoint(DockerTransportKind.UnixSocket, $"unix://{fallback}", fallback, null, null);
    }

    public static DockerEndpoint Parse(string endpoint)
    {
        if (endpoint.StartsWith("unix://", StringComparison.OrdinalIgnoreCase))
        {
            var socketPath = endpoint["unix://".Length..];
            return new DockerEndpoint(DockerTransportKind.UnixSocket, endpoint, socketPath, null, null);
        }

        if (endpoint.StartsWith("npipe://", StringComparison.OrdinalIgnoreCase))
        {
            var pipe = endpoint["npipe://".Length..].TrimStart('/');
            if (pipe.StartsWith("./pipe/", StringComparison.OrdinalIgnoreCase))
            {
                pipe = pipe["./pipe/".Length..];
            }
            else if (pipe.StartsWith("pipe/", StringComparison.OrdinalIgnoreCase))
            {
                pipe = pipe["pipe/".Length..];
            }
            return new DockerEndpoint(DockerTransportKind.NamedPipe, endpoint, null, pipe, null);
        }

        if (endpoint.StartsWith("tcp://", StringComparison.OrdinalIgnoreCase))
        {
            var httpUrl = "http://" + endpoint["tcp://".Length..];
            var uri = new Uri(httpUrl.EndsWith('/') ? httpUrl : httpUrl + "/");
            return new DockerEndpoint(DockerTransportKind.Http, endpoint, null, null, uri);
        }

        if (endpoint.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || endpoint.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            var uri = new Uri(endpoint.EndsWith('/') ? endpoint : endpoint + "/");
            return new DockerEndpoint(DockerTransportKind.Http, endpoint, null, null, uri);
        }

        if (endpoint.StartsWith('/'))
        {
            return new DockerEndpoint(DockerTransportKind.UnixSocket, $"unix://{endpoint}", endpoint, null, null);
        }

        throw new ArgumentException($"Unsupported Docker endpoint '{endpoint}'. Expected unix://, npipe://, tcp://, or http(s)://.");
    }

    private static string[] GetDockerSocketCandidates(string home) =>
    [
        "/var/run/docker.sock",
        Path.Combine(home, ".orbstack", "run", "docker.sock"),
        Path.Combine(home, ".docker", "run", "docker.sock"),
        Path.Combine(home, ".colima", "default", "docker.sock"),
        Path.Combine(home, ".rd", "docker.sock"),
    ];

    private static string[] GetPodmanSocketCandidates(string home)
    {
        var list = new List<string>();
        var xdgRuntime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (!string.IsNullOrWhiteSpace(xdgRuntime))
        {
            list.Add(Path.Combine(xdgRuntime, "podman", "podman.sock"));
        }
        list.Add("/run/podman/podman.sock");
        list.Add(Path.Combine(home, ".local", "share", "containers", "podman", "machine", "podman.sock"));
        list.Add("/var/run/podman/podman.sock");
        return [.. list];
    }
}

internal sealed class DockerHijackedStream(Stream stream, IDisposable? owner = null) : IAsyncDisposable, IDisposable
{
    public Stream Stream { get; } = stream;

    public void Dispose()
    {
        Stream.Dispose();
        owner?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await Stream.DisposeAsync().ConfigureAwait(false);
        if (owner is IAsyncDisposable asyncOwner)
        {
            await asyncOwner.DisposeAsync().ConfigureAwait(false);
        }
        else
        {
            owner?.Dispose();
        }
    }
}

internal sealed class DockerEngineException(string message, HttpStatusCode statusCode)
    : InvalidOperationException(message)
{
    public HttpStatusCode StatusCode { get; } = statusCode;
}

/// <summary>
/// Lightweight NativeAOT-compatible Docker Engine REST API client supporting Unix sockets, Windows named pipes,
/// HTTP endpoints, and raw HTTP Upgrade hijacked PTY streams.
/// </summary>
internal sealed class DockerEngineClient : IDisposable
{
    private const string ApiVersion = "v1.43";
    private readonly DockerEndpoint _endpoint;
    private readonly HttpClient _http;
    private readonly Func<string, CancellationToken, Task<DockerHijackedStream>>? _hijackedFactory;

    public DockerEngineClient(DockerEndpoint endpoint)
    {
        _endpoint = endpoint;
        _http = CreateHttpClient(endpoint);
    }

    internal DockerEngineClient(
        HttpMessageHandler handler,
        Func<string, CancellationToken, Task<DockerHijackedStream>>? hijackedFactory = null)
    {
        _endpoint = new DockerEndpoint(DockerTransportKind.Http, "http://docker.local", null, null, new Uri("http://docker.local/"));
        _http = new HttpClient(handler, disposeHandler: false)
        {
            BaseAddress = _endpoint.BaseUri,
            Timeout = Timeout.InfiniteTimeSpan,
        };
        _hijackedFactory = hijackedFactory;
    }

    public string EndpointDisplay => _endpoint.DisplayAddress;

    public async Task<DockerVersionResponse> GetVersionAsync(CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync(BuildPath("version"), cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        return await ReadJsonAsync(response, SandboxJsonContext.Default.DockerVersionResponse, cancellationToken).ConfigureAwait(false)
            ?? new DockerVersionResponse();
    }

    public async Task PullImageAsync(string image, Action<string>? onProgress, CancellationToken cancellationToken)
    {
        var path = BuildPath($"images/create?fromImage={Uri.EscapeDataString(image)}");
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String)
                {
                    throw new DockerEngineException($"Failed to pull image '{image}': {err.GetString()}", HttpStatusCode.InternalServerError);
                }
                if (onProgress is not null
                    && doc.RootElement.TryGetProperty("status", out var status)
                    && status.ValueKind == JsonValueKind.String)
                {
                    var text = status.GetString();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        onProgress(text);
                    }
                }
            }
            catch (JsonException)
            {
                // Ignore malformed NDJSON status lines.
            }
        }
    }

    private static readonly HashSet<string> SkippedBuildDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", "bin", "obj", ".vs", ".idea", ".venv", "__pycache__", ".next", "dist", "target",
    };

    public async Task BuildImageAsync(
        string contextDirectory,
        string dockerfileRelativePath,
        string imageTag,
        IReadOnlyDictionary<string, string>? buildArgs,
        Action<string>? onProgress,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(contextDirectory) || !Directory.Exists(contextDirectory))
        {
            throw new DirectoryNotFoundException($"Build context directory '{contextDirectory}' does not exist.");
        }

        onProgress?.Invoke($"Packing build context from {contextDirectory}…");
        var archiveStream = await CreateBuildContextTarGzAsync(contextDirectory, cancellationToken).ConfigureAwait(false);
        await using (archiveStream)
        {
            var query = new StringBuilder();
            query.Append("build?t=").Append(Uri.EscapeDataString(imageTag));
            query.Append("&dockerfile=").Append(Uri.EscapeDataString(dockerfileRelativePath.Replace('\\', '/')));
            query.Append("&rm=true");
            if (buildArgs is { Count: > 0 })
            {
                var dict = new Dictionary<string, string>(buildArgs, StringComparer.Ordinal);
                var argsJson = JsonSerializer.Serialize(dict, SandboxJsonContext.Default.DictionaryStringString);
                query.Append("&buildargs=").Append(Uri.EscapeDataString(argsJson));
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, BuildPath(query.ToString()))
            {
                Content = new StreamContent(archiveStream),
            };
            request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/x-tar");

            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    if (doc.RootElement.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String)
                    {
                        throw new DockerEngineException($"Failed to build image '{imageTag}': {err.GetString()}", HttpStatusCode.InternalServerError);
                    }
                    if (doc.RootElement.TryGetProperty("errorDetail", out var detail)
                        && detail.ValueKind == JsonValueKind.Object
                        && detail.TryGetProperty("message", out var detailMsg)
                        && detailMsg.ValueKind == JsonValueKind.String)
                    {
                        throw new DockerEngineException($"Failed to build image '{imageTag}': {detailMsg.GetString()}", HttpStatusCode.InternalServerError);
                    }
                    if (onProgress is not null
                        && doc.RootElement.TryGetProperty("stream", out var streamEl)
                        && streamEl.ValueKind == JsonValueKind.String)
                    {
                        var text = streamEl.GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(text))
                        {
                            onProgress(text);
                        }
                    }
                }
                catch (JsonException)
                {
                }
            }
        }
    }

    internal static async Task<MemoryStream> CreateBuildContextTarGzAsync(string contextDirectory, CancellationToken cancellationToken)
    {
        const long maxSingleFileBytes = 50L * 1024 * 1024;
        var root = Path.GetFullPath(contextDirectory);
        var output = new MemoryStream();
        await using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
        await using (var tar = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: true))
        {
            await AddDirectoryToTarAsync(tar, root, root, maxSingleFileBytes, cancellationToken).ConfigureAwait(false);
        }
        output.Position = 0;
        return output;
    }

    private static async Task AddDirectoryToTarAsync(
        TarWriter tar,
        string rootDir,
        string currentDir,
        long maxFileBytes,
        CancellationToken ct)
    {
        foreach (var entryPath in Directory.EnumerateFileSystemEntries(currentDir))
        {
            ct.ThrowIfCancellationRequested();
            var info = new FileInfo(entryPath);
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                continue;
            }

            if (Directory.Exists(entryPath))
            {
                var name = Path.GetFileName(entryPath);
                if (SkippedBuildDirectories.Contains(name))
                {
                    continue;
                }
                await AddDirectoryToTarAsync(tar, rootDir, entryPath, maxFileBytes, ct).ConfigureAwait(false);
            }
            else if (File.Exists(entryPath))
            {
                if (info.Length > maxFileBytes)
                {
                    continue;
                }
                var relPath = Path.GetRelativePath(rootDir, entryPath).Replace('\\', '/');
                await tar.WriteEntryAsync(entryPath, relPath, ct).ConfigureAwait(false);
            }
        }
    }

    public async Task<string> CreateContainerAsync(
        string containerName,
        DockerContainerCreateRequest payload,
        CancellationToken cancellationToken)
    {
        var path = BuildPath($"containers/create?name={Uri.EscapeDataString(containerName)}");
        using var response = await SendJsonAsync(HttpMethod.Post, path, payload, SandboxJsonContext.Default.DockerContainerCreateRequest, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        var created = await ReadJsonAsync(response, SandboxJsonContext.Default.DockerContainerCreateResponse, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(created?.Id))
        {
            throw new InvalidOperationException("Docker Engine returned an empty container ID.");
        }
        return created.Id;
    }

    public async Task StartContainerAsync(string containerId, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, BuildPath($"containers/{Uri.EscapeDataString(containerId)}/start"));
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotModified)
        {
            return;
        }
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
    }

    public async Task StopContainerAsync(string containerId, int timeoutSeconds, CancellationToken cancellationToken)
    {
        var timeout = Math.Clamp(timeoutSeconds, 0, 120);
        using var request = new HttpRequestMessage(HttpMethod.Post, BuildPath($"containers/{Uri.EscapeDataString(containerId)}/stop?t={timeout}"));
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.NotModified or HttpStatusCode.NotFound)
        {
            return;
        }
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
    }

    public async Task RemoveContainerAsync(string containerId, bool force, bool removeVolumes, CancellationToken cancellationToken)
    {
        var path = BuildPath($"containers/{Uri.EscapeDataString(containerId)}?force={(force ? "true" : "false")}&v={(removeVolumes ? "true" : "false")}");
        using var request = new HttpRequestMessage(HttpMethod.Delete, path);
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return;
        }
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
    }

    public async Task<DockerContainerInspectResponse?> InspectContainerAsync(string containerId, CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync(BuildPath($"containers/{Uri.EscapeDataString(containerId)}/json"), cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        return await ReadJsonAsync(response, SandboxJsonContext.Default.DockerContainerInspectResponse, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<DockerContainerSummary>> ListContainersByLabelAsync(
        string labelKey,
        string labelValue,
        CancellationToken cancellationToken)
    {
        var filterJson = $"{{\"label\":[\"{labelKey}={labelValue}\"]}}";
        var path = BuildPath($"containers/json?all=true&filters={Uri.EscapeDataString(filterJson)}");
        using var response = await _http.GetAsync(path, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        return await ReadJsonAsync(response, SandboxJsonContext.Default.ListDockerContainerSummary, cancellationToken).ConfigureAwait(false)
            ?? [];
    }

    public async Task<string> CreateExecAsync(string containerId, DockerExecCreateRequest payload, CancellationToken cancellationToken)
    {
        var path = BuildPath($"containers/{Uri.EscapeDataString(containerId)}/exec");
        using var response = await SendJsonAsync(HttpMethod.Post, path, payload, SandboxJsonContext.Default.DockerExecCreateRequest, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        var created = await ReadJsonAsync(response, SandboxJsonContext.Default.DockerExecCreateResponse, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(created?.Id))
        {
            throw new InvalidOperationException("Docker Engine returned an empty exec ID.");
        }
        return created.Id;
    }

    public async Task ResizeExecAsync(string execId, int columns, int rows, CancellationToken cancellationToken)
    {
        var w = Math.Max(1, columns);
        var h = Math.Max(1, rows);
        using var request = new HttpRequestMessage(HttpMethod.Post, BuildPath($"exec/{Uri.EscapeDataString(execId)}/resize?h={h}&w={w}"));
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return;
        }
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
    }

    public async Task<DockerExecInspectResponse?> InspectExecAsync(string execId, CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync(BuildPath($"exec/{Uri.EscapeDataString(execId)}/json"), cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        return await ReadJsonAsync(response, SandboxJsonContext.Default.DockerExecInspectResponse, cancellationToken).ConfigureAwait(false);
    }

    public async Task<DockerHijackedStream> StartExecHijackedAsync(string execId, CancellationToken cancellationToken, bool tty = true)
    {
        if (_hijackedFactory is not null)
        {
            return await _hijackedFactory(execId, cancellationToken).ConfigureAwait(false);
        }

        var (rawStream, owner) = await OpenRawTransportStreamAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var body = JsonSerializer.Serialize(new DockerExecStartRequest { Detach = false, Tty = tty }, SandboxJsonContext.Default.DockerExecStartRequest);
            var bodyBytes = Encoding.UTF8.GetBytes(body);
            var hostHeader = _endpoint.BaseUri is not null ? _endpoint.BaseUri.Authority : "localhost";
            var reqText =
                $"POST /{ApiVersion}/exec/{Uri.EscapeDataString(execId)}/start HTTP/1.1\r\n" +
                $"Host: {hostHeader}\r\n" +
                "Content-Type: application/json\r\n" +
                "Connection: Upgrade\r\n" +
                "Upgrade: tcp\r\n" +
                $"Content-Length: {bodyBytes.Length}\r\n\r\n";

            var headerBytes = Encoding.ASCII.GetBytes(reqText);
            await rawStream.WriteAsync(headerBytes, cancellationToken).ConfigureAwait(false);
            await rawStream.WriteAsync(bodyBytes, cancellationToken).ConfigureAwait(false);
            await rawStream.FlushAsync(cancellationToken).ConfigureAwait(false);

            // Read HTTP upgrade response headers byte-by-byte so we never over-read into the upgraded PTY stream.
            var statusLine = await ReadHttpHeadersAsync(rawStream, cancellationToken).ConfigureAwait(false);
            if (!statusLine.Contains(" 101 ", StringComparison.Ordinal) && !statusLine.Contains(" 200 ", StringComparison.Ordinal))
            {
                throw new DockerEngineException($"Docker exec upgrade failed: {statusLine}", HttpStatusCode.BadGateway);
            }

            return new DockerHijackedStream(rawStream, owner);
        }
        catch
        {
            await rawStream.DisposeAsync().ConfigureAwait(false);
            owner?.Dispose();
            throw;
        }
    }

    public async Task RunDetachedCommandAsync(string containerId, string shell, string command, string workdir, CancellationToken cancellationToken)
    {
        var execId = await CreateExecAsync(containerId, new DockerExecCreateRequest
        {
            AttachStdin = false,
            AttachStdout = true,
            AttachStderr = true,
            Tty = false,
            Cmd = [shell, "-lc", command],
            WorkingDir = workdir,
        }, cancellationToken).ConfigureAwait(false);

        using var response = await SendJsonAsync(
            HttpMethod.Post,
            BuildPath($"exec/{Uri.EscapeDataString(execId)}/start"),
            new DockerExecStartRequest { Detach = false, Tty = false },
            SandboxJsonContext.Default.DockerExecStartRequest,
            cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        _ = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<string> GetContainerLogsAsync(string containerId, int tailLines, CancellationToken cancellationToken)
    {
        var tail = Math.Clamp(tailLines, 1, 2000);
        var path = BuildPath($"containers/{Uri.EscapeDataString(containerId)}/logs?stdout=true&stderr=true&tail={tail}");
        using var response = await _http.GetAsync(path, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return "";
        }
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        return DecodeDockerLogStream(bytes);
    }

    internal static string DecodeDockerLogStream(byte[] bytes)
    {
        if (bytes.Length == 0)
        {
            return "";
        }

        // Non-TTY Docker logs use 8-byte multiplexed headers: [streamType(1), 0, 0, 0, sizeBE(4), payload...].
        if (bytes.Length >= 8 && bytes[0] is 1 or 2 && bytes[1] == 0 && bytes[2] == 0 && bytes[3] == 0)
        {
            var sb = new StringBuilder(bytes.Length);
            var pos = 0;
            while (pos + 8 <= bytes.Length)
            {
                if (bytes[pos] is not (0 or 1 or 2) || bytes[pos + 1] != 0 || bytes[pos + 2] != 0 || bytes[pos + 3] != 0)
                {
                    return Encoding.UTF8.GetString(bytes);
                }
                var len = (bytes[pos + 4] << 24) | (bytes[pos + 5] << 16) | (bytes[pos + 6] << 8) | bytes[pos + 7];
                pos += 8;
                if (len < 0 || pos + len > bytes.Length)
                {
                    return Encoding.UTF8.GetString(bytes);
                }
                sb.Append(Encoding.UTF8.GetString(bytes, pos, len));
                pos += len;
            }
            return sb.ToString();
        }

        return Encoding.UTF8.GetString(bytes);
    }

    public void Dispose() => _http.Dispose();

    private static string BuildPath(string relative) => $"{ApiVersion}/{relative.TrimStart('/')}";

    private async Task<HttpResponseMessage> SendJsonAsync<T>(
        HttpMethod method,
        string path,
        T payload,
        JsonTypeInfo<T> typeInfo,
        CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(payload, typeInfo);
        using var request = new HttpRequestMessage(method, path)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        return await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<T?> ReadJsonAsync<T>(HttpResponseMessage response, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync(stream, typeInfo, cancellationToken).ConfigureAwait(false);
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var message = ExtractDockerErrorMessage(body);
        throw new DockerEngineException(
            string.IsNullOrWhiteSpace(message)
                ? $"Docker Engine API returned {(int)response.StatusCode} ({response.ReasonPhrase})."
                : message,
            response.StatusCode);
    }

    private static string ExtractDockerErrorMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return "";
        }
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.String)
            {
                return msg.GetString() ?? body;
            }
        }
        catch (JsonException)
        {
        }
        return body.Length > 400 ? body[..400] : body;
    }

    private static HttpClient CreateHttpClient(DockerEndpoint endpoint)
    {
        if (endpoint.Kind == DockerTransportKind.Http && endpoint.BaseUri is not null)
        {
            return new HttpClient
            {
                BaseAddress = endpoint.BaseUri,
                Timeout = Timeout.InfiniteTimeSpan,
            };
        }

        var handler = new SocketsHttpHandler
        {
            ConnectCallback = async (_, ct) =>
            {
                var (stream, _) = await OpenRawTransportStreamForEndpointAsync(endpoint, ct).ConfigureAwait(false);
                return stream;
            },
        };

        return new HttpClient(handler)
        {
            BaseAddress = new Uri("http://localhost/"),
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    private Task<(Stream Stream, IDisposable? Owner)> OpenRawTransportStreamAsync(CancellationToken cancellationToken) =>
        OpenRawTransportStreamForEndpointAsync(_endpoint, cancellationToken);

    private static async Task<(Stream Stream, IDisposable? Owner)> OpenRawTransportStreamForEndpointAsync(
        DockerEndpoint endpoint,
        CancellationToken cancellationToken)
    {
        switch (endpoint.Kind)
        {
            case DockerTransportKind.UnixSocket:
            {
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    await socket.ConnectAsync(new UnixDomainSocketEndPoint(endpoint.SocketPath!), cancellationToken).ConfigureAwait(false);
                    return (new NetworkStream(socket, ownsSocket: true), null);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
            case DockerTransportKind.NamedPipe:
            {
                var pipe = new NamedPipeClientStream(".", endpoint.PipeName!, PipeDirection.InOut, PipeOptions.Asynchronous);
                try
                {
                    await pipe.ConnectAsync(10_000, cancellationToken).ConfigureAwait(false);
                    return (pipe, null);
                }
                catch
                {
                    await pipe.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
            }
            case DockerTransportKind.Http:
            {
                var uri = endpoint.BaseUri ?? throw new InvalidOperationException("Missing HTTP URI for Docker endpoint.");
                var tcp = new TcpClient();
                try
                {
                    await tcp.ConnectAsync(uri.Host, uri.Port, cancellationToken).ConfigureAwait(false);
                    return (tcp.GetStream(), tcp);
                }
                catch
                {
                    tcp.Dispose();
                    throw;
                }
            }
            default:
                throw new NotSupportedException($"Unsupported Docker transport: {endpoint.Kind}");
        }
    }

    private static async Task<string> ReadHttpHeadersAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new List<byte>(256);
        var one = new byte[1];
        while (buffer.Count < 16_384)
        {
            var read = await stream.ReadAsync(one.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }
            buffer.Add(one[0]);
            var n = buffer.Count;
            if (n >= 4
                && buffer[n - 4] == (byte)'\r'
                && buffer[n - 3] == (byte)'\n'
                && buffer[n - 2] == (byte)'\r'
                && buffer[n - 1] == (byte)'\n')
            {
                break;
            }
        }

        var text = Encoding.ASCII.GetString(buffer.ToArray());
        var nl = text.IndexOf("\r\n", StringComparison.Ordinal);
        return nl >= 0 ? text[..nl] : text;
    }
}
