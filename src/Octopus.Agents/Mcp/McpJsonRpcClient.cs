using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Core.Mcp;

namespace Octopus.Agents.Mcp;

/// <summary>NativeAOT-safe MCP JSON-RPC 2.0 client for stdio and Streamable HTTP/SSE servers.</summary>
public interface IMcpClient
{
    Task<McpProbeResult> ProbeAsync(McpServerRecord server, CancellationToken cancellationToken = default);
    Task<McpToolCallResult> CallToolAsync(McpServerRecord server, string toolName, string argumentsJson, CancellationToken cancellationToken = default);
}

public sealed class McpJsonRpcClient : IMcpClient, IDisposable
{
    private const string ProtocolVersion = "2025-03-26";
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(12);
    private static readonly JsonSerializerOptions PrettyOptions = new() { WriteIndented = true };

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public McpJsonRpcClient(HttpClient? httpClient = null)
    {
        _ownsHttp = httpClient is null;
        _http = httpClient ?? new HttpClient { Timeout = DefaultTimeout };
    }

    public async Task<McpProbeResult> ProbeAsync(McpServerRecord server, CancellationToken cancellationToken = default)
    {
        if (!server.Enabled)
        {
            return new McpProbeResult(McpServerStatus.Disabled, "Disabled", []);
        }

        var transport = McpTransportKinds.Normalize(server.Transport);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(DefaultTimeout);

            return transport == McpTransportKinds.Stdio
                ? await ProbeStdioAsync(server, cts.Token)
                : await ProbeHttpAsync(server, cts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new McpProbeResult(McpServerStatus.Failed, $"Connection timed out after {(int)DefaultTimeout.TotalSeconds}s.", []);
        }
        catch (Exception ex)
        {
            return new McpProbeResult(McpServerStatus.Failed, ex.Message, []);
        }
    }

    public async Task<McpToolCallResult> CallToolAsync(
        McpServerRecord server,
        string toolName,
        string argumentsJson,
        CancellationToken cancellationToken = default)
    {
        JsonObject argsObj;
        try
        {
            var trimmed = string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson.Trim();
            argsObj = JsonNode.Parse(trimmed) as JsonObject ?? new JsonObject();
        }
        catch (Exception ex)
        {
            return new McpToolCallResult(false, argumentsJson, "", $"Invalid JSON arguments: {ex.Message}");
        }

        var callRequest = BuildJsonRpcRequest(3, "tools/call", new JsonObject
        {
            ["name"] = toolName,
            ["arguments"] = argsObj,
        });
        var requestPretty = callRequest.ToJsonString(PrettyOptions);

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(25));

            var transport = McpTransportKinds.Normalize(server.Transport);
            var response = transport == McpTransportKinds.Stdio
                ? await CallStdioToolAsync(server, callRequest, cts.Token)
                : await CallHttpToolAsync(server, callRequest, cts.Token);

            var responsePretty = response.ToJsonString(PrettyOptions);
            var errMsg = ExtractJsonRpcError(response);
            return errMsg is null
                ? new McpToolCallResult(true, requestPretty, responsePretty)
                : new McpToolCallResult(false, requestPretty, responsePretty, errMsg);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new McpToolCallResult(false, requestPretty, "", "Tool call timed out.");
        }
        catch (Exception ex)
        {
            return new McpToolCallResult(false, requestPretty, "", ex.Message);
        }
    }

    private static async Task<McpProbeResult> ProbeStdioAsync(McpServerRecord server, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(server.Command))
        {
            return new McpProbeResult(McpServerStatus.Failed, "Command is required for stdio MCP server.", []);
        }

        using var process = StartStdioProcess(server);
        try
        {
            var initResp = await SendStdioRpcAsync(process, BuildInitializeRequest(1), 1, ct);
            var initErr = ExtractJsonRpcError(initResp);
            if (initErr is not null)
            {
                return new McpProbeResult(McpServerStatus.Failed, initErr, []);
            }

            var (srvName, srvVer) = ExtractServerInfo(initResp);
            await SendStdioNotificationAsync(process, "notifications/initialized", ct);

            var toolsResp = await SendStdioRpcAsync(process, BuildJsonRpcRequest(2, "tools/list", new JsonObject()), 2, ct);
            var toolsErr = ExtractJsonRpcError(toolsResp);
            if (toolsErr is not null)
            {
                return new McpProbeResult(McpServerStatus.Connected, $"Connected (tools/list: {toolsErr})", [], srvName, srvVer);
            }

            var tools = ParseTools(toolsResp);
            var msg = srvName is not null ? $"{srvName} {srvVer}".Trim() : "Connected";
            return new McpProbeResult(McpServerStatus.Connected, msg, tools, srvName, srvVer);
        }
        finally
        {
            TryKill(process);
        }
    }

    private static async Task<JsonObject> CallStdioToolAsync(McpServerRecord server, JsonObject callRequest, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(server.Command))
        {
            throw new InvalidOperationException("Command is required for stdio MCP server.");
        }

        using var process = StartStdioProcess(server);
        try
        {
            _ = await SendStdioRpcAsync(process, BuildInitializeRequest(1), 1, ct);
            await SendStdioNotificationAsync(process, "notifications/initialized", ct);
            return await SendStdioRpcAsync(process, callRequest, 3, ct);
        }
        finally
        {
            TryKill(process);
        }
    }

    private async Task<McpProbeResult> ProbeHttpAsync(McpServerRecord server, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(server.Url) || !Uri.TryCreate(server.Url.Trim(), UriKind.Absolute, out var uri))
        {
            return new McpProbeResult(McpServerStatus.Failed, "A valid http(s) URL is required.", []);
        }

        var (initResp, sessionId) = await SendHttpRpcAsync(uri, server.Headers, null, BuildInitializeRequest(1), ct);
        var initErr = ExtractJsonRpcError(initResp);
        if (initErr is not null)
        {
            return new McpProbeResult(McpServerStatus.Failed, initErr, []);
        }

        var (srvName, srvVer) = ExtractServerInfo(initResp);

        // Best-effort initialized notification
        try
        {
            await PostHttpNotificationAsync(uri, server.Headers, sessionId, "notifications/initialized", ct);
        }
        catch
        {
            // Some stateless MCP gateways reject notifications; proceed to tools/list.
        }

        var (toolsResp, _) = await SendHttpRpcAsync(uri, server.Headers, sessionId, BuildJsonRpcRequest(2, "tools/list", new JsonObject()), ct);
        var toolsErr = ExtractJsonRpcError(toolsResp);
        if (toolsErr is not null)
        {
            return new McpProbeResult(McpServerStatus.Connected, $"Connected (tools/list: {toolsErr})", [], srvName, srvVer);
        }

        var tools = ParseTools(toolsResp);
        var msg = srvName is not null ? $"{srvName} {srvVer}".Trim() : "Connected";
        return new McpProbeResult(McpServerStatus.Connected, msg, tools, srvName, srvVer);
    }

    private async Task<JsonObject> CallHttpToolAsync(McpServerRecord server, JsonObject callRequest, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(server.Url) || !Uri.TryCreate(server.Url.Trim(), UriKind.Absolute, out var uri))
        {
            throw new InvalidOperationException("A valid http(s) URL is required.");
        }

        var (_, sessionId) = await SendHttpRpcAsync(uri, server.Headers, null, BuildInitializeRequest(1), ct);
        try { await PostHttpNotificationAsync(uri, server.Headers, sessionId, "notifications/initialized", ct); } catch { }
        var (resp, _) = await SendHttpRpcAsync(uri, server.Headers, sessionId, callRequest, ct);
        return resp;
    }

    private async Task<(JsonObject Payload, string? SessionId)> SendHttpRpcAsync(
        Uri uri,
        IReadOnlyDictionary<string, string> headers,
        string? sessionId,
        JsonObject rpcBody,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, uri);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            req.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessionId);
        }
        foreach (var (k, v) in headers)
        {
            if (!string.IsNullOrWhiteSpace(k))
            {
                req.Headers.TryAddWithoutValidation(k.Trim(), v ?? "");
            }
        }
        req.Content = new StringContent(rpcBody.ToJsonString(), Encoding.UTF8, "application/json");

        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        var returnedSessionId = resp.Headers.TryGetValues("Mcp-Session-Id", out var vals)
            ? vals.FirstOrDefault() ?? sessionId
            : sessionId;

        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}: {Truncate(text, 240)}");
        }

        var parsed = ParseJsonOrSse(text);
        return (parsed, returnedSessionId);
    }

    private async Task PostHttpNotificationAsync(
        Uri uri,
        IReadOnlyDictionary<string, string> headers,
        string? sessionId,
        string method,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, uri);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            req.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessionId);
        }
        foreach (var (k, v) in headers)
        {
            if (!string.IsNullOrWhiteSpace(k))
            {
                req.Headers.TryAddWithoutValidation(k.Trim(), v ?? "");
            }
        }
        var body = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
        req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var _ = await _http.SendAsync(req, ct);
    }

    private static Process StartStdioProcess(McpServerRecord server)
    {
        var psi = new ProcessStartInfo
        {
            FileName = server.Command!.Trim(),
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in server.Args)
        {
            psi.ArgumentList.Add(arg);
        }
        foreach (var (k, v) in server.Env)
        {
            if (!string.IsNullOrWhiteSpace(k))
            {
                psi.Environment[k.Trim()] = v ?? "";
            }
        }
        var process = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start '{server.Command}'.");
        return process;
    }

    private static async Task SendStdioNotificationAsync(Process process, string method, CancellationToken ct)
    {
        var payload = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method }.ToJsonString();
        await process.StandardInput.WriteLineAsync(payload.AsMemory(), ct);
        await process.StandardInput.FlushAsync(ct);
    }

    private static async Task<JsonObject> SendStdioRpcAsync(Process process, JsonObject request, int expectedId, CancellationToken ct)
    {
        await process.StandardInput.WriteLineAsync(request.ToJsonString().AsMemory(), ct);
        await process.StandardInput.FlushAsync(ct);

        while (true)
        {
            var line = await process.StandardOutput.ReadLineAsync(ct);
            if (line is null)
            {
                var stderr = await process.StandardError.ReadToEndAsync(ct);
                throw new InvalidOperationException(
                    string.IsNullOrWhiteSpace(stderr)
                        ? "MCP server exited before responding."
                        : $"MCP server exited: {Truncate(stderr, 240)}");
            }
            if (string.IsNullOrWhiteSpace(line) || line[0] != '{') continue;
            JsonObject? obj;
            try { obj = JsonNode.Parse(line) as JsonObject; }
            catch { continue; }
            if (obj is null) continue;
            if (obj["id"] is JsonValue idVal && idVal.TryGetValue<int>(out var id) && id == expectedId)
            {
                return obj;
            }
        }
    }

    internal static JsonObject ParseJsonOrSse(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.StartsWith('{'))
        {
            return JsonNode.Parse(trimmed) as JsonObject
                ?? throw new InvalidOperationException("Unexpected non-object JSON response.");
        }

        // Parse Server-Sent Events (`data: {...}`)
        JsonObject? last = null;
        foreach (var line in trimmed.Split('\n'))
        {
            var clean = line.Trim();
            if (!clean.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) continue;
            var json = clean[5..].Trim();
            if (json.Length == 0 || json == "[DONE]") continue;
            try
            {
                if (JsonNode.Parse(json) is JsonObject obj)
                {
                    last = obj;
                }
            }
            catch
            {
                // Ignore malformed SSE fragment.
            }
        }

        return last ?? throw new InvalidOperationException($"Unrecognized MCP HTTP response: {Truncate(trimmed, 180)}");
    }

    private static JsonObject BuildInitializeRequest(int id) =>
        BuildJsonRpcRequest(id, "initialize", new JsonObject
        {
            ["protocolVersion"] = ProtocolVersion,
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject
            {
                ["name"] = "Octopus",
                ["version"] = "1.0.0",
            },
        });

    private static JsonObject BuildJsonRpcRequest(int id, string method, JsonObject parameters) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["method"] = method,
        ["params"] = parameters,
    };

    private static string? ExtractJsonRpcError(JsonObject response)
    {
        if (response["error"] is not JsonObject err) return null;
        var msg = err["message"]?.GetValue<string>() ?? "Unknown MCP error";
        var code = err["code"] is JsonValue cv && cv.TryGetValue<int>(out var c) ? $" ({c})" : "";
        return msg + code;
    }

    private static (string? Name, string? Version) ExtractServerInfo(JsonObject initResp)
    {
        if (initResp["result"] is not JsonObject res || res["serverInfo"] is not JsonObject info)
            return (null, null);
        return (info["name"]?.GetValue<string>(), info["version"]?.GetValue<string>());
    }

    internal static IReadOnlyList<McpToolInfo> ParseTools(JsonObject toolsResp)
    {
        var list = new List<McpToolInfo>();
        if (toolsResp["result"] is not JsonObject res || res["tools"] is not JsonArray arr)
            return list;
        foreach (var node in arr)
        {
            if (node is not JsonObject t) continue;
            var name = t["name"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(name)) continue;
            var desc = t["description"]?.GetValue<string>() ?? "";
            var schema = t["inputSchema"]?.ToJsonString(PrettyOptions) ?? "{}";
            list.Add(new McpToolInfo(name, desc, schema));
        }
        return list;
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Ignore cleanup errors.
        }
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..max] + "…";

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}
