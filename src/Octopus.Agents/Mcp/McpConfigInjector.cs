using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Agents.Signals;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Mcp;

namespace Octopus.Agents.Mcp;

/// <summary>
/// Resolves unified <see cref="McpServerRecord"/> entries for a given agent and project,
/// translating them both to ACP <see cref="AcpMcpServerConfig"/> and to per-CLI formats
/// (Claude <c>--mcp-config</c>, Codex <c>-c mcp_servers.*</c>, OpenCode <c>OPENCODE_CONFIG_CONTENT</c>).
/// </summary>
public sealed class McpConfigInjector
{
    public IReadOnlyList<AcpMcpServerConfig> ResolveForAgent(
        IEnumerable<McpServerRecord>? servers,
        string agentId,
        string? projectPath = null)
    {
        if (servers is null || string.IsNullOrWhiteSpace(agentId)) return [];
        var resolved = new List<AcpMcpServerConfig>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var server in servers)
        {
            if (!server.AppliesTo(agentId, projectPath)) continue;
            var cfg = server.ToAcpConfig();
            if (string.IsNullOrWhiteSpace(cfg.Name) || !seen.Add(cfg.Name)) continue;
            resolved.Add(cfg);
        }
        return resolved;
    }

    /// <summary>Builds CLI arguments and environment variables to inject user MCP servers into terminal agents.</summary>
    public SignalAttachment? PlanCliAttachment(
        string agentId,
        IEnumerable<McpServerRecord>? servers,
        string? projectPath,
        string cacheDirectory)
    {
        var applicable = ResolveForAgent(servers, agentId, projectPath);
        if (applicable.Count == 0) return null;

        var id = agentId.Trim().ToLowerInvariant();
        return id switch
        {
            "claude" => BuildClaudeAttachment(applicable, cacheDirectory),
            "codex" => BuildCodexAttachment(applicable),
            "opencode" => BuildOpenCodeAttachment(applicable),
            _ => null,
        };
    }

    private static SignalAttachment? BuildClaudeAttachment(IReadOnlyList<AcpMcpServerConfig> servers, string cacheDirectory)
    {
        var mcpServers = new JsonObject();
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        var idx = 0;

        foreach (var s in servers)
        {
            var entry = new JsonObject();
            if (s.Transport == McpTransportKinds.Stdio)
            {
                if (string.IsNullOrWhiteSpace(s.Command)) continue;
                entry["command"] = s.Command;
                if (s.Args is { Count: > 0 })
                {
                    var arr = new JsonArray();
                    foreach (var a in s.Args) arr.Add((JsonNode?)JsonValue.Create(a));
                    entry["args"] = arr;
                }
                if (s.Env is { Count: > 0 })
                {
                    var envObj = new JsonObject();
                    foreach (var (k, v) in s.Env)
                    {
                        var varName = $"OCTOPUS_MCP_{idx}_{SanitizeEnvKey(k)}";
                        env[varName] = v;
                        envObj[k] = $"${{{varName}}}";
                    }
                    entry["env"] = envObj;
                }
            }
            else
            {
                if (string.IsNullOrWhiteSpace(s.Url)) continue;
                entry["type"] = s.Transport;
                entry["url"] = s.Url;
                if (s.Headers is { Count: > 0 })
                {
                    var hdrObj = new JsonObject();
                    foreach (var (k, v) in s.Headers)
                    {
                        var varName = $"OCTOPUS_MCP_{idx}_HDR_{SanitizeEnvKey(k)}";
                        env[varName] = v;
                        hdrObj[k] = $"${{{varName}}}";
                    }
                    entry["headers"] = hdrObj;
                }
            }
            mcpServers[s.Name] = entry;
            idx++;
        }

        if (mcpServers.Count == 0) return null;

        var doc = new JsonObject { ["mcpServers"] = mcpServers };
        var json = doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)))[..16].ToLowerInvariant();
        var dir = Path.Combine(cacheDirectory, "user-mcp");
        Directory.CreateDirectory(dir);
        var filePath = Path.Combine(dir, $"claude-{hash}.json");
        if (!File.Exists(filePath) || !string.Equals(File.ReadAllText(filePath), json, StringComparison.Ordinal))
        {
            File.WriteAllText(filePath, json, new UTF8Encoding(false));
        }

        return new SignalAttachment(["--mcp-config", filePath], env);
    }

    private static SignalAttachment? BuildCodexAttachment(IReadOnlyList<AcpMcpServerConfig> servers)
    {
        var args = new List<string>();
        var env = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var s in servers)
        {
            var key = BotCatalog.NormalizeMcpServerName(s.Name);
            if (s.Transport == McpTransportKinds.Stdio)
            {
                if (string.IsNullOrWhiteSpace(s.Command)) continue;
                args.Add("-c");
                args.Add($"mcp_servers.{key}.command={TomlString(s.Command)}");
                if (s.Args is { Count: > 0 })
                {
                    var items = string.Join(", ", s.Args.Select(TomlString));
                    args.Add("-c");
                    args.Add($"mcp_servers.{key}.args=[{items}]");
                }
                if (s.Env is { Count: > 0 })
                {
                    var envNames = new List<string>();
                    foreach (var (k, v) in s.Env)
                    {
                        env[k] = v;
                        envNames.Add(TomlString(k));
                    }
                    args.Add("-c");
                    args.Add($"mcp_servers.{key}.env_vars=[{string.Join(", ", envNames)}]");
                }
            }
            else if (!string.IsNullOrWhiteSpace(s.Url))
            {
                args.Add("-c");
                args.Add($"mcp_servers.{key}.url={TomlString(s.Url)}");
            }
        }

        return args.Count == 0 ? null : new SignalAttachment(args, env);
    }

    private static SignalAttachment? BuildOpenCodeAttachment(IReadOnlyList<AcpMcpServerConfig> servers)
    {
        var mcp = new JsonObject();
        foreach (var s in servers)
        {
            var entry = new JsonObject { ["enabled"] = true };
            if (s.Transport == McpTransportKinds.Stdio)
            {
                if (string.IsNullOrWhiteSpace(s.Command)) continue;
                entry["type"] = "local";
                var cmd = new JsonArray { (JsonNode?)JsonValue.Create(s.Command) };
                if (s.Args is not null)
                {
                    foreach (var a in s.Args) cmd.Add((JsonNode?)JsonValue.Create(a));
                }
                entry["command"] = cmd;
                if (s.Env is { Count: > 0 })
                {
                    var envObj = new JsonObject();
                    foreach (var (k, v) in s.Env) envObj[k] = v;
                    entry["environment"] = envObj;
                }
            }
            else
            {
                if (string.IsNullOrWhiteSpace(s.Url)) continue;
                entry["type"] = "remote";
                entry["url"] = s.Url;
                if (s.Headers is { Count: > 0 })
                {
                    var hdrObj = new JsonObject();
                    foreach (var (k, v) in s.Headers) hdrObj[k] = v;
                    entry["headers"] = hdrObj;
                }
            }
            mcp[s.Name] = entry;
        }

        if (mcp.Count == 0) return null;
        var overlay = new JsonObject { ["mcp"] = mcp }.ToJsonString();
        return new SignalAttachment([], new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["OPENCODE_CONFIG_CONTENT"] = overlay,
        });
    }

    private static string TomlString(string value) =>
        "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    private static string SanitizeEnvKey(string key)
    {
        var sb = new StringBuilder(key.Length);
        foreach (var ch in key)
        {
            sb.Append(char.IsLetterOrDigit(ch) ? char.ToUpperInvariant(ch) : '_');
        }
        return sb.Length > 0 ? sb.ToString() : "VAL";
    }
}
