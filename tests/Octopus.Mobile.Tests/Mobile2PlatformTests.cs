using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Projects;
using Octopus.Remote.Protocol;
using Octopus.Remote.Tests;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>
/// End-to-end UI &amp; real remote-protocol tests for Octopus Mobile 2.0:
/// Active Desktop Workspace card + Device Switcher, Global Quick Search, Inline Activity ACP Approvals,
/// Unified Project Hub (Sessions / Files / Git Changes / Branches), Usage &amp; Quota Dashboard,
/// SSH Tunnels &amp; Hosts Manager, and Remote Desktop Settings Hub.
/// </summary>
public class Mobile2PlatformTests
{
    [AvaloniaFact]
    public void Root_workspace_card_device_switcher_quick_search_and_inline_approvals_work_in_demo()
    {
        using var phone = new Phone();
        var page = phone.Top<HostsPage>();
        var hosts = (HostsViewModel)page.DataContext!;

        // 1. Active Desktop Workspace hero card starts on first online paired host ("MacBook Pro") with 1-tap chips.
        Assert.True(hosts.HasActiveWorkspaceHost);
        Assert.Equal("MacBook Pro", hosts.ActiveWorkspaceHostName);
        Assert.True(hosts.CanSwitchDevices);
        Assert.True(hosts.HasWorkspaceQuickChips);
        Assert.Contains(hosts.WorkspaceQuickChips, c => c.Label == "Octopus");

        // 2. Device Switcher sheet switches the active workspace host and refreshes its quick chips.
        hosts.OpenDeviceSwitcherCommand.Execute(null);
        Assert.True(hosts.IsDeviceSwitcherOpen);
        Assert.Equal(2, hosts.DeviceSwitcherRows.Count);
        hosts.DeviceSwitcherRows.Single(r => r.Name == "工作站").SelectCommand.Execute(null);
        Assert.False(hosts.IsDeviceSwitcherOpen);
        Assert.Equal("工作站", hosts.ActiveWorkspaceHostName);

        // Switch back to MacBook Pro and jump via a project quick chip directly to ProjectHubPage.
        hosts.DeviceSwitcherRows.Single(r => r.Name == "MacBook Pro").SelectCommand.Execute(null);
        var octopusChip = hosts.WorkspaceQuickChips.Single(c => c.Label == "Octopus");
        octopusChip.OpenCommand.Execute(null);
        Phone.Settle();

        var hub = (ProjectHubViewModel)phone.Top<ProjectHubPage>().DataContext!;
        Assert.Equal("Octopus", hub.Title);
        Assert.Equal(ProjectHubViewModel.TabSessions, hub.SelectedTab);
        Assert.True(hub.HasSessions);

        // Lazy-load Files tab and Git Changes tab inside Project Hub.
        hub.SelectedTab = ProjectHubViewModel.TabFiles;
        Assert.True(Phone.Until(() => hub.HasFiles && !hub.IsLoadingFiles), "Project Hub loads files lazily");
        hub.SelectedTab = ProjectHubViewModel.TabChanges;
        Assert.True(Phone.Until(() => !hub.IsLoadingChanges && (hub.HasChanges || hub.IsChangesClean)), "Project Hub loads git status lazily");
        hub.SelectedTab = ProjectHubViewModel.TabWorkspaces;
        Phone.Pump();

        hub.BackCommand.Execute(null);
        Phone.Settle();
        phone.Top<HostsPage>();

        // 3. Inline Activity Inbox Quick-Approval card answers in 1 tap and clears.
        Assert.True(Phone.Until(() => hosts.HasPendingApprovals), "Demo seeds an inline pending ACP approval card");
        var approvalCard = hosts.PendingApprovals[0];
        Assert.NotEmpty(approvalCard.Options);
        approvalCard.Options[0].ChooseCommand.Execute(null);
        Assert.True(Phone.Until(() => !hosts.HasPendingApprovals), "1-tap inline approval resolves and removes the card");

        // 4. Global Quick Search searches across projects, sessions, hosts, and navigates cleanly.
        hosts.OpenQuickSearchCommand.Execute(null);
        Assert.True(hosts.QuickSearch.IsOpen);
        hosts.QuickSearch.Query = "OctopusServer";
        Assert.True(hosts.QuickSearch.HasResults);
        var projectHit = hosts.QuickSearch.Results.First(h => h.Title == "OctopusServer");
        projectHit.OpenCommand.Execute(null);
        Phone.Settle();
        Assert.False(hosts.QuickSearch.IsOpen);
        var serverHub = (ProjectHubViewModel)phone.Top<ProjectHubPage>().DataContext!;
        Assert.Equal("OctopusServer", serverHub.Title);
    }

    [AvaloniaFact]
    public void Me_tab_module_grid_opens_usage_tunnels_and_desktop_settings_in_demo()
    {
        using var phone = new Phone();
        var page = phone.Top<HostsPage>();
        var hosts = (HostsViewModel)page.DataContext!;

        hosts.SelectedTab = HostsViewModel.TabAccount;
        Phone.Pump();
        Assert.True(page.FindControl<Control>("MeQuickModulesGrid")!.IsEffectivelyVisible);

        // 1. Usage & Quota Dashboard
        hosts.OpenUsageCommand.Execute(null);
        Phone.Settle();
        var usage = (UsageViewModel)phone.Top<UsagePage>().DataContext!;
        Assert.True(Phone.Until(() => usage.HasAgents && !usage.IsLoading), "Usage page loads demo agent quotas");
        Assert.True(usage.HasAccounts);
        Assert.Contains(usage.Agents, a => a.AgentName.Contains("Claude", StringComparison.OrdinalIgnoreCase));
        usage.BackCommand.Execute(null);
        Phone.Settle();

        // 2. SSH Tunnels & Hosts Manager
        hosts.OpenTunnelsCommand.Execute(null);
        Phone.Settle();
        var tunnels = (TunnelsViewModel)phone.Top<TunnelsPage>().DataContext!;
        Assert.True(Phone.Until(() => tunnels.HasTunnels && tunnels.HasSshHosts && !tunnels.IsLoading), "Tunnels page loads demo tunnels & SSH hosts");
        var initialCount = tunnels.Tunnels.Count;

        // Test first SSH host
        tunnels.SshHosts[0].TestCommand.Execute(null);
        Assert.True(Phone.Until(() => tunnels.SshHosts[0].HasTestStatus && tunnels.SshHosts[0].TestSucceeded), "SSH host test reports connected");

        // Create a new tunnel, stop it, then delete it
        tunnels.OpenNewTunnelCommand.Execute(null);
        Assert.True(tunnels.IsNewOpen);
        tunnels.NewName = "Demo Metrics";
        tunnels.NewListenPort = "9090";
        tunnels.NewTargetPort = "9090";
        tunnels.CreateTunnelCommand.Execute(null);
        Assert.True(Phone.Until(() => !tunnels.IsNewOpen && tunnels.Tunnels.Count == initialCount + 1), "Created tunnel appears in list");
        var added = tunnels.Tunnels.Single(t => t.Name == "Demo Metrics");
        Assert.True(added.IsActive);
        added.ToggleCommand.Execute(null);
        Assert.True(Phone.Until(() => !added.IsActive), "Stop tunnel updates state");
        added.DeleteCommand.Execute(null);
        Assert.True(Phone.Until(() => tunnels.Tunnels.Count == initialCount), "Delete tunnel removes row");
        tunnels.BackCommand.Execute(null);
        Phone.Settle();

        // 3. Remote Desktop Settings Hub
        hosts.OpenDesktopSettingsCommand.Execute(null);
        Phone.Settle();
        var desktop = (DesktopSettingsViewModel)phone.Top<DesktopSettingsPage>().DataContext!;
        Assert.True(Phone.Until(() => desktop.IsLoaded && !desktop.IsLoading), "Desktop settings snapshot loads");
        Assert.True(desktop.HasAgents);
        Assert.True(desktop.HasProviders);
        Assert.True(desktop.HasPlugins);

        // Search filters sections live
        desktop.SearchQuery = "plugin";
        Assert.True(desktop.ShowPluginsSection);
        Assert.False(desktop.ShowGeneralSection);
        desktop.SearchQuery = "";
        Assert.True(desktop.ShowGeneralSection);

        // Run workspace cleanup
        desktop.RunCleanupNowCommand.Execute(null);
        Assert.True(Phone.Until(() => !desktop.IsRunningCleanup && desktop.CleanupCandidateCount == 0), "Workspace cleanup clears candidates");
        desktop.BackCommand.Execute(null);
        Phone.Settle();
        phone.Top<HostsPage>();
    }

    [AvaloniaFact]
    public async Task Real_remote_protocol_supports_inline_approvals_usage_tunnels_and_desktop_settings_end_to_end()
    {
        await using var relay = new FakeRelay();
        await using var computer = await Computer.StartAsync(relay, name: "Studio");
        var project = computer.Workspace.AddProject("Octopus", "/home/ada/Octopus", isGitRepository: true, defaultBranch: "main");
        var guiItem = computer.Workspace.AddItem(project, "重构远程协议", agentId: "claude", activity: ItemActivities.Waiting, surface: ItemSurfaces.Gui);
        var conversation = computer.Workspace.ConversationOf(guiItem.Id);

        using var phone = new RealPhone(relay);
        phone.SignIn(relay);
        phone.Pair(computer);

        var hosts = phone.Model<HostsViewModel>();

        // 1. Inline ACP Pending Approvals over real encrypted relay (acp/pendingApprovals + acp/respond)
        await hosts.RefreshPendingApprovalsAsync();
        Assert.True(Phone.Until(() => hosts.HasPendingApprovals), "Remote host's unresolved GUI permission card appears inline in Activity");
        var card = hosts.PendingApprovals.Single(c => c.Approval.ItemId == guiItem.Id && c.Approval.EntryId == "p1");
        Assert.Equal("运行测试", card.Title);

        card.Options[0].ChooseCommand.Execute(null);
        Assert.True(Phone.Until(() => conversation.Responses.Count == 1 && !hosts.HasPendingApprovals), "1-tap inline approval delivers acp/respond to Desktop host");
        Assert.True(conversation.Responses.TryPeek(out var answer));
        Assert.Equal("p1", answer!.EntryId);
        Assert.Equal("allow_once", answer.OptionId);

        // 2. Usage & Quota Dashboard over real relay (usage/summary)
        hosts.OpenUsageCommand.Execute(null);
        Phone.Settle();
        var usage = phone.Model<UsageViewModel>();
        Assert.True(Phone.Until(() => usage.Agents.Count == 2 && usage.Accounts.Count == 2), "Usage page fetches Claude & Codex windows over relay");
        Assert.Equal("Claude Code", usage.Agents[0].AgentName);
        Assert.Equal("42%", usage.Agents[0].Windows[0].PercentText);
        usage.BackCommand.Execute(null);
        Phone.Settle();

        // 3. SSH Tunnels & Hosts over real relay (ssh/hosts, ssh/host/test, tunnel/list|create|stop|start|delete)
        hosts.OpenTunnelsCommand.Execute(null);
        Phone.Settle();
        var tunnels = phone.Model<TunnelsViewModel>();
        Assert.True(Phone.Until(() => tunnels.Tunnels.Count == 1 && tunnels.SshHosts.Count == 2), "Tunnels & SSH hosts load over relay");

        tunnels.SshHosts[0].TestCommand.Execute(null);
        Assert.True(Phone.Until(() => tunnels.SshHosts[0].HasTestStatus && tunnels.SshHosts[0].TestSucceeded), "ssh/host/test succeeds over relay");

        tunnels.OpenNewTunnelForAlias("gpu-prod");
        tunnels.NewName = "Remote Postgres";
        tunnels.NewListenPort = "5432";
        tunnels.NewTargetPort = "5432";
        tunnels.CreateTunnelCommand.Execute(null);
        Assert.True(Phone.Until(() => !tunnels.IsNewOpen && tunnels.Tunnels.Count == 2 && computer.Workspace.Tunnels.Count == 2), "tunnel/create creates tunnel on Desktop host");

        var created = tunnels.Tunnels.Single(t => t.Name == "Remote Postgres");
        created.ToggleCommand.Execute(null);
        Assert.True(Phone.Until(() => !created.IsActive && !computer.Workspace.Tunnels.Single(t => t.Name == "Remote Postgres").IsActive), "tunnel/stop stops tunnel on host");
        created.ToggleCommand.Execute(null);
        Assert.True(Phone.Until(() => created.IsActive && computer.Workspace.Tunnels.Single(t => t.Name == "Remote Postgres").IsActive), "tunnel/start restarts tunnel on host");
        created.DeleteCommand.Execute(null);
        Assert.True(Phone.Until(() => tunnels.Tunnels.Count == 1 && computer.Workspace.Tunnels.Count == 1), "tunnel/delete removes tunnel on host");
        tunnels.BackCommand.Execute(null);
        Phone.Settle();

        // 4. Remote Desktop Settings & Workspace Cleanup over real relay (host/settings/get|update, host/cleanup/run)
        hosts.OpenDesktopSettingsCommand.Execute(null);
        Phone.Settle();
        var desktop = phone.Model<DesktopSettingsViewModel>();
        Assert.True(Phone.Until(() => desktop.IsLoaded && desktop.Agents.Count == 2 && desktop.Providers.Count == 2 && desktop.Plugins.Count == 1), "host/settings/get loads full Desktop config over relay");

        desktop.CollabEnabled = false;
        Assert.True(Phone.Until(() => !computer.Workspace.HostSettings.CollabEnabled), "host/settings/update syncs CollabEnabled to Desktop");

        desktop.SelectedSurfaceIndex = 1;
        Assert.True(Phone.Until(() => computer.Workspace.HostSettings.DefaultSurface == "terminal"), "host/settings/update syncs DefaultSurface to Desktop");

        desktop.Agents.Single(a => a.Agent.Id == "codex").IsEnabled = false;
        Assert.True(Phone.Until(() => !computer.Workspace.HostSettings.Agents.Single(a => a.Id == "codex").Enabled), "host/settings/update toggles Desktop agent");

        desktop.Providers.Single(p => p.Provider.Id == "openai").IsEnabled = true;
        Assert.True(Phone.Until(() => computer.Workspace.HostSettings.Providers.Single(p => p.Id == "openai").Enabled), "host/settings/update toggles Desktop provider");

        desktop.Plugins.Single(pl => pl.Plugin.Id == "github-pr").IsEnabled = false;
        Assert.True(Phone.Until(() => !computer.Workspace.HostSettings.Plugins.Single(pl => pl.Id == "github-pr").Enabled), "host/settings/update toggles Desktop plugin");

        desktop.RunCleanupNowCommand.Execute(null);
        Assert.True(Phone.Until(() => computer.Workspace.CleanupRunCount == 1 && desktop.CleanupCandidateCount == 0), "host/cleanup/run executes cleanup on Desktop host");

        desktop.BackCommand.Execute(null);
        Phone.Settle();
        phone.Top<HostsPage>();
    }
}
