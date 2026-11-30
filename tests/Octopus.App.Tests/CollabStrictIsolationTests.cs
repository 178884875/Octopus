using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Octopus.Agents;
using Octopus.App.Collab;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Remote.Protocol;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// The opt-in <c>delegate_task.strict_isolation</c> guard: a strict request is either honoured by a host that can
/// substantiate confinement or refused with <c>isolation_unavailable</c> before any task, delivery or remote request.
/// </summary>
public sealed class CollabStrictIsolationTests
{
    private sealed class RecordingBridge(string itemId, string agentId, string title, string cwd) : ICollabSessionBridge
    {
        public string ItemId => itemId;
        public string AgentId => agentId;
        public string DisplayTitle => title;
        public string WorkingDirectory => cwd;
        public bool IsBusy => false;
        public bool IsConnected => true;
        public string? CurrentStatusDetail => null;
        public List<string> DeliveredPrompts { get; } = [];

        public Task<bool> DeliverCollabPromptAsync(string promptText, string? threadId = null, string? taskId = null, CancellationToken cancellationToken = default)
        {
            DeliveredPrompts.Add(promptText);
            return Task.FromResult(true);
        }

        public string ReadRecentSummary(int maxTurns = 5) => "";
    }

    private sealed class FakeRemoteHosts : ICollabRemoteHosts
    {
        public List<string> ConnectCalls { get; } = [];
        public FakeRemoteHost Host { get; } = new();

        public Task<ICollabRemoteHost> ConnectAsync(string hostId, CancellationToken ct)
        {
            ConnectCalls.Add(hostId);
            return Task.FromResult<ICollabRemoteHost>(Host);
        }

        public string HostName(string hostId) => "Build Server";

        public void RequestSync(string hostId) { }
    }

    private sealed class FakeRemoteHost : ICollabRemoteHost
    {
        public string Name => "Build Server";
        public bool SupportsAcpGui => true;
        public bool SupportsScopedCancel => true;
        public Task Completion => Task.CompletedTask;
        public event Action<AcpUpdateMessage>? AcpUpdated { add { } remove { } }

        public Task<ItemMessage> CreateItemAsync(CreateItemMessage request, CancellationToken ct) =>
            throw new InvalidOperationException("A refused delegation must not create a remote item.");

        public Task<AcpSnapshotMessage> AttachConversationAsync(string itemId, CancellationToken ct) =>
            throw new InvalidOperationException("A refused delegation must not attach a remote conversation.");

        public Task DetachConversationAsync(string itemId, CancellationToken ct) => Task.CompletedTask;
        public Task SendPromptAsync(string itemId, string text, CancellationToken ct) => Task.CompletedTask;
        public Task CancelTurnAsync(string itemId, CancellationToken ct) => Task.CompletedTask;

        public Task CancelTurnAsync(string itemId, string? collabThreadId, string? collabTaskId, string? collabDeliveryId, CancellationToken ct) =>
            Task.CompletedTask;

        public Task RespondAsync(AcpRespondMessage answer, CancellationToken ct) => Task.CompletedTask;
    }

    private static async Task<(Project Project, ProjectItem Parent, CollabCoordinator Coordinator, string Dir)> SetUpAsync(string prefix)
    {
        await Task.Yield();
        var dir = Directory.CreateTempSubdirectory(prefix).FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Main", Surface = AgentSurface.Gui };
        projects.AddItem(project, parent);
        var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();
        Assert.True(coordinator.Server.Start());
        return (project, parent, coordinator, dir);
    }

    private static JsonObject ErrorBody(JsonObject toolResult) =>
        JsonNode.Parse(toolResult["content"]![0]!["text"]!.GetValue<string>())!.AsObject();

    [AvaloniaFact, FreshApp]
    public async Task Strict_isolation_for_a_fresh_target_is_refused_before_any_task_or_spawn()
    {
        var ct = TestContext.Current.CancellationToken;
        var (project, parent, coordinator, _) = await SetUpAsync("octopus-strict-fresh-");
        var itemsBefore = project.Items.Count;

        var result = await coordinator.CallToolAsync(parent.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "Edit the auth module.",
            ["isolation"] = "worktree",
            ["strict_isolation"] = true,
            ["surface"] = "gui",
        }, ct);

        Assert.True(result["isError"]?.GetValue<bool>());
        var error = ErrorBody(result);
        Assert.Equal("isolation_unavailable", error["error"]!.GetValue<string>());
        Assert.Contains("strict_isolation", error["message"]!.GetValue<string>(), StringComparison.Ordinal);

        // Refused before a task, thread, child item, worktree or agent process exists.
        Assert.Empty(coordinator.GetTasksForItem(parent.Id));
        Assert.Empty(coordinator.GetThreadsForItem(parent.Id));
        Assert.Equal(itemsBefore, project.Items.Count);
        Assert.Equal("""{"strict_isolation":false}""", coordinator.DescribeCapabilities().ToJsonString());
    }

    [AvaloniaFact, FreshApp]
    public async Task Strict_isolation_for_a_reused_target_is_refused_before_delivery()
    {
        var ct = TestContext.Current.CancellationToken;
        var (project, parent, coordinator, dir) = await SetUpAsync("octopus-strict-reuse-");
        var peer = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Peer Codex", Surface = AgentSurface.Gui };
        AppHost.Get<IProjectService>().AddItem(project, peer, activate: false);
        var bridge = new RecordingBridge(peer.Id, "codex", peer.Title, dir);
        coordinator.RegisterGuiSession(bridge);

        var result = await coordinator.CallToolAsync(parent.Id, "delegate_task", new JsonObject
        {
            ["target"] = peer.Id,
            ["goal"] = "Review the diff.",
            ["strict_isolation"] = true,
        }, ct);

        Assert.True(result["isError"]?.GetValue<bool>());
        Assert.Equal("isolation_unavailable", ErrorBody(result)["error"]!.GetValue<string>());
        Assert.Empty(bridge.DeliveredPrompts);
        Assert.Empty(coordinator.GetTasksForItem(parent.Id));
        Assert.Empty(coordinator.GetThreadsForItem(parent.Id));
    }

    [AvaloniaFact, FreshApp]
    public async Task Strict_isolation_for_a_remote_project_is_refused_before_connecting()
    {
        var ct = TestContext.Current.CancellationToken;
        await Task.Yield();
        var dir = Directory.CreateTempSubdirectory("octopus-strict-remote-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var local = projects.AddProject(dir);
        var parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Lead", Surface = AgentSurface.Gui };
        projects.AddItem(local, parent);
        var remote = projects.AddProject(Directory.CreateTempSubdirectory("octopus-strict-remote-target-").FullName);
        remote.RemoteHost = "host-1";
        remote.RemoteId = "rp-1";
        remote.Name = "App on server";
        projects.SetCurrent(local.Id);

        var hosts = new FakeRemoteHosts();
        using var coordinator = new CollabCoordinator(
            projects,
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            new CollabMcpServer(),
            remoteHostsFactory: () => hosts);

        var result = await coordinator.CallToolAsync(parent.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "Run the integration suite.",
            ["project_id"] = remote.Id,
            ["strict_isolation"] = true,
        }, ct);

        Assert.True(result["isError"]?.GetValue<bool>());
        Assert.Equal("isolation_unavailable", ErrorBody(result)["error"]!.GetValue<string>());
        Assert.Empty(hosts.ConnectCalls);
        Assert.Empty(coordinator.GetTasksForItem(parent.Id));
        Assert.Empty(coordinator.GetThreadsForItem(parent.Id));
    }

    [AvaloniaFact, FreshApp]
    public async Task Malformed_strict_isolation_values_are_rejected_without_side_effects()
    {
        var ct = TestContext.Current.CancellationToken;
        var (project, parent, coordinator, _) = await SetUpAsync("octopus-strict-malformed-");
        var itemsBefore = project.Items.Count;

        foreach (var malformed in new JsonNode?[] { JsonValue.Create("true"), JsonValue.Create(1), null })
        {
            var result = await coordinator.CallToolAsync(parent.Id, "delegate_task", new JsonObject
            {
                ["target"] = "codex",
                ["goal"] = "Edit the auth module.",
                ["strict_isolation"] = malformed,
            }, ct);

            Assert.True(result["isError"]?.GetValue<bool>());
            Assert.Contains("must be a boolean", result["content"]![0]!["text"]!.GetValue<string>(), StringComparison.Ordinal);
        }

        Assert.Empty(coordinator.GetTasksForItem(parent.Id));
        Assert.Empty(coordinator.GetThreadsForItem(parent.Id));
        Assert.Equal(itemsBefore, project.Items.Count);
    }

    [AvaloniaFact, FreshApp]
    public async Task Strict_isolation_false_keeps_existing_reused_target_behavior()
    {
        var ct = TestContext.Current.CancellationToken;
        var (project, parent, coordinator, dir) = await SetUpAsync("octopus-strict-false-");
        var peer = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Peer Codex", Surface = AgentSurface.Gui };
        AppHost.Get<IProjectService>().AddItem(project, peer, activate: false);
        var bridge = new RecordingBridge(peer.Id, "codex", peer.Title, dir);
        coordinator.RegisterGuiSession(bridge);

        var result = await coordinator.CallToolAsync(parent.Id, "delegate_task", new JsonObject
        {
            ["target"] = peer.Id,
            ["goal"] = "Review the diff.",
            ["strict_isolation"] = false,
        }, ct);

        Assert.Null(result["isError"]);
        var body = JsonNode.Parse(result["content"]![0]!["text"]!.GetValue<string>())!.AsObject();
        Assert.Equal("running", body["status"]!.GetValue<string>());
        Assert.Single(bridge.DeliveredPrompts);
        Assert.Single(coordinator.GetTasksForItem(parent.Id));
    }
}
