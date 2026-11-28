using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.App.Activity;
using Octopus.App.AgentGui;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Launcher;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.App.Settings.Remote;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Octopus.Storage;
using Octopus.Terminal;
using Octopus.Terminal.Avalonia;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// End-to-end desktop remote GUI (ACP) conversation support for paired remote hosts and Octopus Cloud:
/// launcher GUI option &amp; dual buttons, CreateItem surface forwarding, Sync surface preservation,
/// TabContentRegistry routing to <see cref="RemoteAgentGuiTabView"/>, and live streaming/options/permissions.
/// </summary>
public class RemoteAgentGuiTests
{
    private sealed class RemoteHostFixture : IAsyncDisposable
    {
        public DeviceIdentity Identity { get; } = DeviceIdentity.Create();
        public ProjectService Projects { get; }
        public TerminalSessionRegistry Sessions { get; } = new();
        public TabContentRegistry HostTabs { get; }
        public HostWorkspace Workspace { get; }
        public RemoteHostService Service { get; }

        public RemoteHostFixture()
        {
            Projects = new ProjectService(new InMemoryProjectStore(), AppHost.Get<PathComparer>());
            HostTabs = new TabContentRegistry(
                AppHost.Get<IItemLaunchService>(),
                AppHost.Get<ITerminalConnectionFactory>(),
                AppHost.Get<ISettingsStore>(),
                AppHost.Get<Octopus.Git.IGitService>(),
                AppHost.Get<Octopus.FileSystem.IFileTreeService>(),
                AppHost.Get<IDialogService>(),
                AppHost.Services,
                Sessions);
            Workspace = new HostWorkspace(
                Projects,
                AppHost.Get<IItemLaunchService>(),
                AppHost.Get<ITerminalConnectionFactory>(),
                Sessions,
                HostTabs,
                AppHost.Get<IItemActivityService>(),
                AppHost.Get<IAgentCatalog>(),
                AppHost.Get<IAgentScanner>(),
                AppHost.Get<ISettingsStore>(),
                AppHost.Get<IShellResolver>(),
                AppHost.Get<Octopus.FileSystem.IFileTreeService>(),
                AppHost.Get<Octopus.Git.IGitService>(),
                AppHost.Get<PathComparer>());
            Service = new RemoteHostService(
                Identity,
                () => new DeviceDescription("Cloud Server", DeviceKind.Desktop),
                new PairedPeerStore(null),
                Workspace,
                RemoteHostRuntime.Hello);
        }

        public Task<IMessageTransport> Dial(Uri address, CancellationToken cancellationToken)
        {
            var (device, host) = InMemoryTransport.CreatePair();
            _ = Service.ServeAsync(host);
            return Task.FromResult<IMessageTransport>(device);
        }

        public async ValueTask DisposeAsync()
        {
            await Service.DisposeAsync();
            Workspace.Dispose();
            await HostTabs.ReleaseAllAsync();
            await Sessions.CloseAllAsync();
            Identity.Dispose();
        }
    }

    private static async Task<T> Wait<T>(Task<T> task, int milliseconds = 8000)
    {
        var end = Environment.TickCount64 + milliseconds;
        while (!task.IsCompleted && Environment.TickCount64 < end)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
        Assert.True(task.IsCompleted, "The operation did not finish in time.");
        return await task;
    }

    private static Task Wait(Task task, int milliseconds = 8000) =>
        Wait(task.ContinueWith(t => { t.GetAwaiter().GetResult(); return true; }), milliseconds);

    private static async Task Until(Func<bool> done, string what, int milliseconds = 8000)
    {
        var end = Environment.TickCount64 + milliseconds;
        while (!done() && Environment.TickCount64 < end)
        {
            Frames.Pump();
            await Task.Delay(5);
        }
        Assert.True(done(), what);
    }

    private static async Task<string> PairAsync(RemoteHostFixture other)
    {
        var runtime = AppHost.Get<RemoteClientRuntime>();
        runtime.Dial = other.Dial;
        using var page = ActivatorUtilities.CreateInstance<RemoteHostsSettingsViewModel>(AppHost.Services);
        other.Service.OpenPairing(TimeSpan.FromMinutes(5));
        page.Target = "192.168.1.9";
        page.PairCommand.Execute(null);
        await Until(() => other.Service.PairingRequests.Count == 1 && page.HasSas, "both sides show pairing code");
        other.Service.PairingRequests[0].Allow();
        await Wait(page.Pairing);
        other.Service.ClosePairing();
        return other.Identity.Id;
    }

    [AvaloniaFact]
    public async Task Launcher_enables_gui_launch_on_remote_host_and_opens_remote_gui_tab()
    {
        var fakes = AppHost.Get<FakeAcpSessionFactory>();
        fakes.ConfigureNext = session =>
        {
            session.Models = new AcpSessionModelState
            {
                CurrentModelId = "claude-sonnet-4",
                AvailableModels =
                [
                    new AcpModelInfo { ModelId = "claude-sonnet-4", Name = "Claude Sonnet 4" },
                    new AcpModelInfo { ModelId = "claude-opus-4", Name = "Claude Opus 4" },
                ],
            };
            session.PromptHandler = (s, prompt, _, _) =>
            {
                s.Emit(new AcpTextDeltaEvent("reasoning", "Thinking remotely", null));
                s.Emit(new AcpTextDeltaEvent("assistant", $"Echo from remote: {prompt}", null));
                s.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
                {
                    ToolCallId = "tc-remote-1",
                    Kind = "execute",
                    Title = "Run uname",
                    Command = "uname -a",
                    Status = "completed",
                    Stdout = "Linux cloud-sandbox",
                }));
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            };
        };

        await using var other = new RemoteHostFixture();
        var hostId = await PairAsync(other);
        var runtime = AppHost.Get<RemoteClientRuntime>();
        var remoteProjects = AppHost.Get<RemoteProjects>();
        var folder = Path.Combine(Directory.CreateTempSubdirectory("octopus-remote-gui-").FullName, "app");
        var project = await Wait(remoteProjects.AddAsync(hostId, folder, "RemoteApp"));
        await Until(() => runtime.AgentsOf(hostId).Count > 0, "remote agent catalog loaded");

        // Launcher should enable GUI (ACP) for ACP-capable remote agents (claude, opencode, codex).
        var launcher = AppHost.Get<LauncherViewModel>();
        launcher.Refresh();
        var claude = Assert.Single(launcher.Agents, a => a.Id == "claude");
        Assert.True(claude.SupportsAcp);
        var opencode = Assert.Single(launcher.Agents, a => a.Id == "opencode");
        Assert.True(opencode.SupportsAcp);

        launcher.Expand(opencode);
        Assert.NotNull(launcher.Panel);
        Assert.True(launcher.Panel!.SupportsAcp);
        Assert.True(launcher.Panel.ShowDualLaunchButtons);

        // Launch in GUI mode from the launcher panel.
        launcher.Panel.LaunchGuiCommand.Execute(null);
        await Until(() => project.Items.Count == 1, "remote GUI item synced to desktop");
        var remoteItem = project.Items[0];
        Assert.Equal(ProjectItemKind.Agent, remoteItem.Kind);
        Assert.Equal("opencode", remoteItem.AgentId);
        Assert.Equal(AgentSurface.Gui, remoteItem.Surface);

        // Host item should also have Surface == Gui.
        var hostItem = Assert.Single(other.Projects.Projects.Single().Items);
        Assert.Equal(AgentSurface.Gui, hostItem.Surface);

        // TabContentRegistry must create RemoteAgentGuiTabView (not TerminalTabView).
        var tabs = AppHost.Get<ITabContentRegistry>();
        var control = tabs.GetOrCreate(project, remoteItem);
        var view = Assert.IsType<RemoteAgentGuiTabView>(control);
        var vm = Assert.IsType<RemoteAgentGuiTabViewModel>(view.DataContext);

        vm.EnsureStarted();
        await Until(() => vm.State == AgentGuiState.Ready, $"remote GUI tab attaches and becomes ready (state={vm.State}, error={vm.ErrorBanner})");
        await Until(() => vm.ModelChoices.Count == 2 && vm.SelectedModelId == "claude-sonnet-4", "composer models synced from host");

        // Send a prompt from the desktop remote GUI tab and verify streamed response + tool call.
        vm.InputText = "hello cloud";
        Assert.True(vm.CanSend);
        await Wait(vm.SendPromptAsync());

        await Until(
            () => vm.Timeline.OfType<AssistantTurnItem>().Any(t => !t.IsStreaming && t.MarkdownText.Contains("Echo from remote: hello cloud")),
            "assistant reply streamed into desktop RemoteAgentGuiTabViewModel");
        Assert.Contains(vm.Timeline.OfType<UserTurnItem>(), u => u.Text == "hello cloud");
        var assistant = vm.Timeline.OfType<AssistantTurnItem>().Last();
        Assert.Contains("Thinking remotely", assistant.ThoughtText);
        var tool = Assert.Single(assistant.ToolCalls);
        Assert.Equal("uname -a", tool.CommandText);
        Assert.Contains("Linux cloud-sandbox", tool.OutputText);

        // Switch model from the remote GUI composer and verify it propagates to the host.
        var opus = vm.ModelChoices.Single(c => c.Id == "claude-opus-4");
        opus.SelectCommand.Execute(null);
        await Until(() => fakes.Created[^1].SetModels.Contains("claude-opus-4"), "model switch reached host ACP session");

        await Wait(tabs.ReleaseAsync(remoteItem.Id));
    }

    [AvaloniaFact]
    public void Remote_gui_view_model_applies_snapshots_updates_and_detects_sequence_gaps()
    {
        var runtime = AppHost.Get<RemoteClientRuntime>();
        var project = new Project { Name = "Cloud", Path = "/home/octo/workspace", RemoteHost = "cloud-1", RemoteId = "p1" };
        var item = new ProjectItem { Id = "item-1", Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Claude Code", Surface = AgentSurface.Gui };
        using var vm = new RemoteAgentGuiTabViewModel(project, item, runtime, isCloudHost: true);

        Assert.True(vm.IsCloudHost);

        // Snapshot with one user entry, one streaming assistant entry, and workflow tasks.
        var applied = vm.ApplySnapshot(new AcpSnapshotMessage
        {
            ItemId = "item-1",
            Sequence = 10,
            State = AcpStates.Working,
            AgentName = "Claude Code",
            Entries =
            [
                new AcpEntryMessage { Id = "u1", Kind = AcpEntryKinds.User, Text = "Fix bug" },
                new AcpEntryMessage { Id = "a1", Kind = AcpEntryKinds.Assistant, Text = "Working", IsStreaming = true },
            ],
            Tasks =
            [
                new AcpWorkflowTaskMessage { Id = "1", Title = "Inspect", Status = "completed" },
                new AcpWorkflowTaskMessage { Id = "2", Title = "Patch", Status = "in_progress" },
            ],
        });
        Assert.True(applied);
        Assert.Equal(AgentGuiState.Working, vm.State);
        Assert.Equal(2, vm.Timeline.Count);
        Assert.Equal(2, vm.WorkflowTasks.Count);
        Assert.Equal("1/2", vm.WorkflowProgressRatioText);

        // Sequential update (11) appends answer and completes turn.
        Assert.True(vm.ApplyUpdate(new AcpUpdateMessage
        {
            ItemId = "item-1",
            Sequence = 11,
            State = AcpStates.Ready,
            Upserts =
            [
                new AcpEntryMessage { Id = "a1", Kind = AcpEntryKinds.Assistant, Text = "Working on it — done!", IsStreaming = false, Duration = "2s" },
            ],
        }));
        Assert.Equal(AgentGuiState.Ready, vm.State);
        var turn = Assert.IsType<AssistantTurnItem>(vm.Timeline[1]);
        Assert.False(turn.IsStreaming);
        Assert.Equal("Working on it — done!", turn.MarkdownText);
        Assert.Equal("2s", turn.DurationText);

        // Sequence gap (15 after 11) signals caller to re-attach.
        Assert.False(vm.ApplyUpdate(new AcpUpdateMessage
        {
            ItemId = "item-1",
            Sequence = 15,
            State = AcpStates.Ready,
        }));
    }
}
