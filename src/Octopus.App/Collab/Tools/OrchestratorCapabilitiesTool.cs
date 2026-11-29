using System.Text.Json.Nodes;

namespace Octopus.App.Collab.Tools;

/// <summary>MCP tool <c>orchestrator_capabilities</c>: what this bus guarantees about orchestration, read-only.</summary>
public sealed class OrchestratorCapabilitiesTool : ICollabTool
{
    public string Name => "orchestrator_capabilities";

    public string Description => "Read-only report of orchestration guarantees. 'strict_isolation' is true only when the host can guarantee a delegated task cannot escape its isolation workspace; false means worktree and read_only isolation are best-effort.";

    public JsonObject InputSchema => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject(),
    };

    public Task<JsonObject> CallAsync(ICollabOperations ops, string callerItemId, CollabToolArgs args, CancellationToken ct) =>
        Task.FromResult(CollabToolResult.Ok(ops.DescribeCapabilities()));
}
