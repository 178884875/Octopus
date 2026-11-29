using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Octopus.Agents;
using Octopus.Agents.Mcp;
using Octopus.App.Settings.Mcp;
using Octopus.Core.Mcp;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests.Settings;

/// <summary>Regression tests for Issue #77 (unified MCP registry, HTTP/JSON-RPC probe + tool call, multi-agent CLI/ACP injection).</summary>
public sealed class McpManagementTests : IDisposable
{
    private readonly string _cacheDir = Directory.CreateTempSubdirectory("octopus-mcp-test-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_cacheDir, true); } catch (IOException) { }
    }

    [Fact]
    public void Issue77_McpConfigInjector_FiltersByScopeAndAgentAndGeneratesClaudeCodexOpenCodeConfigs()
    {
        var injector = new McpConfigInjector();
        var servers = new List<McpServerRecord>
        {
            new()
            {
                Name = "company-docs",
                Transport = McpTransportKinds.Stdio,
                Scope = McpScopes.Global,
                Enabled = true,
                Command = "npx",
                Args = ["-y", "docs-mcp"],
                Env = new Dictionary<string, string> { ["DOCS_TOKEN"] = "secret123" },
                AssignMode = McpAssignModes.All,
            },
            new()
            {
                Name = "repo-only",
                Transport = McpTransportKinds.Http,
                Scope = McpScopes.Project,
                ProjectPath = "/work/repo-a",
                Enabled = true,
                Url = "https://mcp.internal/repo-a",
                AssignMode = McpAssignModes.Selected,
                AssignedAgentIds = ["claude"],
            },
        };

        // ACP resolution respects project scope and per-agent assignment.
        var forClaudeRepoA = injector.ResolveForAgent(servers, "claude", "/work/repo-a");
        Assert.Equal(2, forClaudeRepoA.Count);

        var forCodexRepoA = injector.ResolveForAgent(servers, "codex", "/work/repo-a");
        Assert.Single(forCodexRepoA);
        Assert.Equal("company-docs", forCodexRepoA[0].Name);

        var forClaudeRepoB = injector.ResolveForAgent(servers, "claude", "/work/repo-b");
        Assert.Single(forClaudeRepoB);

        // Claude CLI generates private --mcp-config JSON with env var indirection (no plaintext secrets on disk).
        var claudeAttach = injector.PlanCliAttachment("claude", servers, "/work/repo-a", _cacheDir);
        Assert.NotNull(claudeAttach);
        Assert.Equal("--mcp-config", claudeAttach!.Arguments[0]);
        var configJson = File.ReadAllText(claudeAttach.Arguments[1]);
        Assert.Contains("company-docs", configJson);
        Assert.Contains("repo-only", configJson);
        Assert.DoesNotContain("secret123", configJson);
        Assert.Contains("secret123", claudeAttach.Environment.Values);

        // Codex CLI generates -c mcp_servers.* arguments.
        var codexAttach = injector.PlanCliAttachment("codex", servers, "/work/repo-a", _cacheDir);
        Assert.NotNull(codexAttach);
        Assert.Contains(codexAttach!.Arguments, a => a.Contains("mcp_servers.company-docs.command="));

        // OpenCode CLI generates OPENCODE_CONFIG_CONTENT overlay.
        var opencodeAttach = injector.PlanCliAttachment("opencode", servers, "/work/repo-a", _cacheDir);
        Assert.NotNull(opencodeAttach);
        Assert.True(opencodeAttach!.Environment.TryGetValue("OPENCODE_CONFIG_CONTENT", out var ocJson));
        Assert.Contains("company-docs", ocJson);
    }

    [Fact]
    public async Task Issue77_McpJsonRpcClient_ProbesHttpServerAndExecutesToolCall()
    {
        var ct = TestContext.Current.CancellationToken;
        using var handler = new StubMcpHttpHandler();
        using var http = new HttpClient(handler);
        using var client = new McpJsonRpcClient(http);

        var server = new McpServerRecord
        {
            Name = "stub-http",
            Transport = McpTransportKinds.Http,
            Url = "http://127.0.0.1:9999/mcp",
            Enabled = true,
        };

        var probe = await client.ProbeAsync(server, ct);
        Assert.Equal(McpServerStatus.Connected, probe.Status);
        Assert.Equal("StubMcp", probe.ServerName);
        var tool = Assert.Single(probe.Tools);
        Assert.Equal("echo", tool.Name);

        var call = await client.CallToolAsync(server, "echo", """{"text":"hello"}""", ct);
        Assert.True(call.Succeeded);
        Assert.Contains("echo:hello", call.ResponseJson);
    }

    [Fact]
    public void Issue77_McpSettingsViewModel_AddsTemplatesAndTogglesCollabBus()
    {
        var settings = new InMemorySettingsStore();
        using var client = new McpJsonRpcClient();
        var catalog = Octopus.App.Composition.AppHost.Get<IAgentCatalog>();
        using var vm = new McpSettingsViewModel(settings, client, catalog);

        Assert.True(vm.CollabBusEnabled);
        vm.CollabBusEnabled = false;
        Assert.False(settings.Current.Agents.Collab.Enabled);

        vm.AddFromTemplateCommand.Execute(McpTemplateCatalog.BuiltIn[0]);
        Assert.Single(vm.Servers);
        Assert.Equal("filesystem", vm.Servers[0].Name);
        Assert.Single(settings.Current.Agents.McpServers);
    }

    private sealed class StubMcpHttpHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            var obj = JsonNode.Parse(body)!.AsObject();
            var method = obj["method"]?.GetValue<string>();
            var id = obj["id"]?.GetValue<int>() ?? 1;

            var respObj = method switch
            {
                "initialize" => new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["result"] = new JsonObject
                    {
                        ["protocolVersion"] = "2025-03-26",
                        ["serverInfo"] = new JsonObject { ["name"] = "StubMcp", ["version"] = "1.0" },
                    },
                },
                "tools/list" => new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["result"] = new JsonObject
                    {
                        ["tools"] = new JsonArray
                        {
                            new JsonObject { ["name"] = "echo", ["description"] = "Echo text", ["inputSchema"] = new JsonObject() },
                        },
                    },
                },
                "tools/call" => new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["result"] = new JsonObject
                    {
                        ["content"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["type"] = "text",
                                ["text"] = "echo:" + obj["params"]?["arguments"]?["text"]?.GetValue<string>(),
                            },
                        },
                    },
                },
                _ => new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject() },
            };

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(respObj.ToJsonString(), Encoding.UTF8, "application/json"),
            };
        }
    }
}
