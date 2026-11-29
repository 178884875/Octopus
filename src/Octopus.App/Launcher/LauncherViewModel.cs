using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Agents;
using Octopus.Agents.Accounts;
using Octopus.Agents.Providers;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.App.Services.Workspaces;
using Octopus.App.Shell;
using Octopus.App.Shell.Keymap;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Storage;

namespace Octopus.App.Launcher;

/// <summary>The "+" menu: new terminal, open file, pinned quick launches, and the installed and enabled agents with their launch panels (Scheme C).</summary>
public sealed partial class LauncherViewModel : ObservableObject
{
    private readonly IAgentScanner _scanner;
    private readonly IAgentCatalog _catalog;
    private readonly ISettingsStore _settings;
    private readonly IProjectService _projects;
    private readonly IAgentCommandCompiler _compiler;
    private readonly IModelDiscovery _discovery;
    private readonly IItemOpener _opener;
    private readonly ISettingsNavigator _navigator;
    private readonly IAgentAccountService? _accounts;
    private readonly IWorkspaceManager? _workspaces;
    private readonly IModelProviderService? _providers;
    private readonly IAgentBackendResolver? _backends;
    private readonly Remote.CloudAutoStartService? _cloud;
    private readonly Dictionary<string, AgentLaunchViewModel> _panels = [];
    private readonly Plugins.PluginWorkbench? _plugins;
    private string? _targetWorkspaceId;

    public LauncherViewModel(
        IAgentScanner scanner,
        IAgentCatalog catalog,
        ISettingsStore settings,
        IAgentCommandCompiler compiler,
        IModelDiscovery discovery,
        IItemOpener opener,
        ISettingsNavigator navigator,
        IAppKeymap keymap,
        IProjectService projects,
        Plugins.PluginWorkbench? plugins = null,
        IAgentAccountService? accounts = null,
        IWorkspaceManager? workspaces = null,
        IModelProviderService? providers = null,
        IAgentBackendResolver? backends = null,
        Remote.CloudAutoStartService? cloud = null)
    {
        _plugins = plugins;
        _accounts = accounts;
        _workspaces = workspaces;
        _providers = providers;
        _backends = backends;
        _cloud = cloud;
        _scanner = scanner;
        _catalog = catalog;
        _settings = settings;
        _compiler = compiler;
        _discovery = discovery;
        _opener = opener;
        _navigator = navigator;
        _projects = projects;
        _projects.Changed += (_, e) =>
        {
            if (e.Kind is ProjectChangeKind.CurrentProject or ProjectChangeKind.ProjectAccounts) UiContext.PostToUi(Refresh);
        };
        NewTerminalHint = keymap.Hint(AppCommand.NewTerminal);
        _scanner.Changed += (_, _) => UiContext.PostToUi(Refresh);
        _catalog.Changed += (_, _) => UiContext.PostToUi(Refresh);
        _settings.Changed += (_, _) => UiContext.PostToUi(Refresh);
        _accounts?.Changed += (_, _) => UiContext.PostToUi(Refresh);
        _providers?.Changed += (_, _) => UiContext.PostToUi(Refresh);
        plugins?.Manager.HostChanged += (_, _) => UiContext.PostToUi(RefreshViews);
        Refresh();
    }

    /// <summary>Plugin views offered in the menu, under the agents.</summary>
    public ObservableCollection<LauncherViewEntry> Views { get; } = [];
    public bool HasViews => Views.Count > 0;

    /// <summary>Pinned quick-launch combos (Agent + Provider + Model + Effort) shown at the top of the agent section.</summary>
    public ObservableCollection<LauncherPinnedPresetViewModel> PinnedPresets { get; } = [];
    public bool HasPinnedPresets => PinnedPresets.Count > 0 && !IsRemoteProject;

    private void RefreshViews()
    {
        Views.Clear();
        if (_plugins is null) return;
        foreach (var (host, view) in _plugins.LauncherViews)
        {
            var icon = Plugins.Rendering.UiIcons.Parse(view.Icon) ?? TKCode.Arc.Icons.Lucide.LucideIconKind.LayoutGrid;
            Views.Add(new LauncherViewEntry(view.Id, Plugins.PluginWorkbench.LocalizedTitle(view), Plugins.PluginWorkbench.NameOf(host), icon, entry =>
            {
                Close();
                if (_plugins.FindView(entry.Id) is var (owner, contribution)) _plugins.OpenView(owner, contribution);
            }));
        }
        OnPropertyChanged(nameof(HasViews));
    }

    public string NewTerminalHint { get; }
    public ObservableCollection<LauncherAgentViewModel> Agents { get; } = [];

    [ObservableProperty] public partial bool IsScanning { get; private set; }
    [ObservableProperty] public partial LauncherAgentViewModel? ExpandedAgent { get; private set; }
    [ObservableProperty] public partial AgentLaunchViewModel? Panel { get; private set; }

    /// <summary>Shown at the top of the menu when the project has branch workspaces, naming which folder new items open in.</summary>
    [ObservableProperty] public partial bool ShowWorkspaceBanner { get; private set; }
    [ObservableProperty] public partial string TargetWorkspaceScopeText { get; private set; } = "";
    [ObservableProperty] public partial bool IsTargetWorktree { get; private set; }
    [ObservableProperty] public partial bool CanCreateBranchWorkspace { get; private set; }

    /// <summary>Sets which workspace the next menu action targets (<c>""</c> = default folder, id = worktree, null = active tab's workspace).</summary>
    public void SetTargetWorkspace(string? workspaceId, bool isGitProject = false)
    {
        _targetWorkspaceId = workspaceId;
        UpdateWorkspaceBanner(isGitProject);
    }

    private void UpdateWorkspaceBanner(bool isGitProject)
    {
        var project = _projects.Current;
        CanCreateBranchWorkspace = _workspaces is not null && project is not null && ProjectLocation.IsOnThisComputer(project) && isGitProject;
        if (project is null || !ProjectLocation.IsOnThisComputer(project) || project.Workspaces.Count == 0)
        {
            ShowWorkspaceBanner = false;
            TargetWorkspaceScopeText = "";
            IsTargetWorktree = false;
            return;
        }
        ProjectWorkspace? resolved = null;
        if (_targetWorkspaceId != IItemOpener.DefaultWorkspaceId)
        {
            var id = _targetWorkspaceId;
            if (id is null && project.ActiveItemId is { } activeId)
            {
                id = project.Items.FirstOrDefault(i => i.Id == activeId)?.WorkspaceId;
            }
            resolved = _projects.FindWorkspace(project, id);
        }
        IsTargetWorktree = resolved is not null;
        var label = resolved is not null
            ? resolved.DisplayName
            : AppLangResources.Get(AppLangResourceKind.WorkspaceDefaultName);
        TargetWorkspaceScopeText = AppLangResources.Format(AppLangResourceKind.WorkspaceLauncherScope, label);
        ShowWorkspaceBanner = true;
    }

    /// <summary>The current project is somewhere agents cannot run (an SSH host): the menu says so instead of listing them.</summary>
    public bool IsRemoteProject => _projects.Current is { } current && !ProjectLocation.CanRunAgents(current);
    public bool ShowRemoteNote => IsRemoteProject;
    public bool ShowScanning => IsScanning && Agents.Count == 0 && !IsRemoteProject;
    public bool ShowNoAgents => !IsScanning && Agents.Count == 0 && !IsRemoteProject;

    /// <summary>Raised when the menu should close (something was launched).</summary>
    public event EventHandler? CloseRequested;

    /// <summary>Reads the installed agents again and collapses the second panel.</summary>
    public void Refresh()
    {
        var agents = _settings.Current.Agents;
        var currentProject = _projects.Current;
        var isRemoteHost = currentProject?.RemoteHost is not null;
        var rows = new List<LauncherAgentViewModel>();
        var installed = IsRemoteProject ? Enumerable.Empty<AgentInstallation>() : _scanner.Current.Installations;
        if (currentProject is { RemoteHost: { } remoteHost })
        {
            // A project on another computer: the agents that computer has, with its own default first.
            installed = [];
            var remoteRuntime = TryGetRemoteRuntime();
            foreach (var agent in remoteRuntime?.AgentsOf(remoteHost) ?? [])
            {
                var (badge, isTunnel) = ResolveSourceBadge(agent.Id, currentProject, isRemoteHost: true);
                var canUseGui = CanUseRemoteGui(remoteRuntime, remoteHost, agent, _catalog.Find(agent.Id));
                rows.Add(new LauncherAgentViewModel(
                    agent.Id,
                    agent.Name,
                    agent.IsDefault,
                    LaunchAgent,
                    Expand,
                    supportsAcp: canUseGui,
                    sourceBadge: badge,
                    isTunnelSource: isTunnel));
            }
        }
        foreach (var installation in installed)
        {
            var definition = _catalog.Find(installation.AgentId);
            if (definition is null || !agents.ProfileOf(definition.Id).Enabled || rows.Any(r => r.Id == definition.Id))
            {
                continue;
            }
            var (badge, isTunnel) = ResolveSourceBadge(definition.Id, currentProject, isRemoteHost: false);
            rows.Add(new LauncherAgentViewModel(
                definition.Id,
                definition.Name,
                definition.Id == agents.DefaultAgentId,
                LaunchAgent,
                Expand,
                definition.SupportsAcp,
                sourceBadge: badge,
                isTunnelSource: isTunnel));
        }
        // The default agent first; the rest keep the catalog's order.
        var ordered = rows.OrderByDescending(r => r.IsDefault).ToList();
        var expandedId = ExpandedAgent?.Id;
        Agents.Clear();
        foreach (var row in ordered)
        {
            Agents.Add(row);
        }

        RefreshPinnedPresets(ordered, isRemoteHost);

        IsScanning = _scanner.IsScanning;
        RefreshViews();
        ClearPanels();
        Expand(Agents.FirstOrDefault(a => a.Id == expandedId));
        OnPropertyChanged(nameof(HasPinnedPresets));
        OnPropertyChanged(nameof(ShowScanning));
        OnPropertyChanged(nameof(ShowNoAgents));
        OnPropertyChanged(nameof(IsRemoteProject));
        OnPropertyChanged(nameof(ShowRemoteNote));
    }

    private (string? Badge, bool IsTunnel) ResolveSourceBadge(string agentId, Project? project, bool isRemoteHost)
    {
        if (isRemoteHost)
        {
            var isCloudHost = _cloud?.IsCloudHost(project?.RemoteHost) ?? false;
            if (project?.AgentBackends is not null
                && project.AgentBackends.TryGetValue(agentId, out var remoteRef)
                && AgentBackendRefs.TryParseTunnel(remoteRef, out var tunnelPid)
                && _providers?.Find(tunnelPid) is { Enabled: true, AllowRemoteTunnel: true } tunnelProv
                && (!isCloudHost || CoWorkProviderIds.IsCoWorkProvider(tunnelProv.Id)))
            {
                return ($"⚡ {tunnelProv.Name}", true);
            }
            if (isCloudHost && _providers is not null && _catalog.Find(agentId) is { SupportsManagedProviders: true } cloudDef)
            {
                var coworkProv = _providers.ListCompatibleProviders(cloudDef, requireRemoteTunnel: true)
                    .FirstOrDefault(p => CoWorkProviderIds.IsCoWorkProvider(p.Id));
                if (coworkProv is not null)
                {
                    return ($"⚡ {coworkProv.Name}", true);
                }
            }
            return (null, false);
        }

        if (_backends is null) return (null, false);
        var definition = _catalog.Find(agentId);
        if (definition is null) return (null, false);
        var profile = _settings.Current.Agents.ProfileOf(agentId);
        var preferredRef = _backends.ResolvePreferredBackendRef(definition, profile, project);
        if (AgentBackendRefs.TryParseProvider(preferredRef, out var pid)
            && _providers?.Find(pid) is { Enabled: true } prov)
        {
            return (prov.Name, false);
        }
        return (null, false);
    }

    private void RefreshPinnedPresets(IReadOnlyList<LauncherAgentViewModel> availableAgents, bool isRemoteHost)
    {
        PinnedPresets.Clear();
        if (_providers is null || IsRemoteProject)
        {
            return;
        }
        var agentMap = availableAgents.ToDictionary(a => a.Id, a => a.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var preset in _providers.ListPinnedPresets())
        {
            if (!agentMap.TryGetValue(preset.AgentId, out var agentName))
            {
                continue;
            }
            var isTunnel = false;
            string? sourceName = null;
            if (!string.IsNullOrWhiteSpace(preset.BackendRef))
            {
                if (AgentBackendRefs.TryParseProvider(preset.BackendRef, out var pid)
                    || AgentBackendRefs.TryParseTunnel(preset.BackendRef, out pid))
                {
                    var prov = _providers.Find(pid);
                    if (prov is null || !prov.Enabled) continue;
                    if (isRemoteHost && !prov.AllowRemoteTunnel) continue;
                    isTunnel = isRemoteHost || AgentBackendRefs.TryParseTunnel(preset.BackendRef, out _);
                    sourceName = isTunnel ? $"⚡ {prov.Name}" : prov.Name;
                }
            }
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(sourceName)) parts.Add(sourceName);
            if (!string.IsNullOrWhiteSpace(preset.ModelId)) parts.Add(preset.ModelId);
            if (!string.IsNullOrWhiteSpace(preset.Effort)) parts.Add(preset.Effort);
            var title = string.IsNullOrWhiteSpace(preset.CustomLabel) ? agentName : preset.CustomLabel;
            var subtitle = string.Join(" · ", parts);
            PinnedPresets.Add(new LauncherPinnedPresetViewModel(
                preset.Id,
                preset.AgentId,
                agentName,
                title,
                subtitle,
                isTunnel,
                LaunchPinnedPreset,
                UnpinPreset));
        }
    }

    private void LaunchPinnedPreset(LauncherPinnedPresetViewModel item)
    {
        if (_providers is null) return;
        var preset = _providers.ListPinnedPresets().FirstOrDefault(p => p.Id == item.Id);
        if (preset is null) return;

        var isRemoteHost = _projects.Current?.RemoteHost is not null;
        var backendRef = string.IsNullOrWhiteSpace(preset.BackendRef) ? null : preset.BackendRef;
        if (isRemoteHost && backendRef is not null && AgentBackendRefs.TryParseProvider(backendRef, out var pid))
        {
            backendRef = AgentBackendRefs.Tunnel(pid);
        }
        string? accountId = null;
        if (!isRemoteHost && backendRef is not null && AgentBackendRefs.TryParseAccount(backendRef, out var accId))
        {
            accountId = accId;
        }
        AgentSurface? resolvedSurface = null;
        if (isRemoteHost && _projects.Current?.RemoteHost is { } presetHostId)
        {
            var remoteRuntime = TryGetRemoteRuntime();
            var remoteAgent = remoteRuntime?.AgentsOf(presetHostId)
                .FirstOrDefault(a => string.Equals(a.Id, preset.AgentId, StringComparison.OrdinalIgnoreCase));
            resolvedSurface = ResolveRemoteDefaultSurface(remoteRuntime, presetHostId, remoteAgent, _catalog.Find(preset.AgentId));
        }
        var options = new AgentLaunchOptions
        {
            Model = preset.ModelId,
            Effort = preset.Effort,
            AccountId = accountId,
            BackendRef = backendRef,
            Surface = resolvedSurface,
        };
        _opener.OpenAgent(preset.AgentId, options, _targetWorkspaceId);
        Close();
    }

    private void UnpinPreset(LauncherPinnedPresetViewModel item) => _providers?.UnpinPreset(item.Id);

    partial void OnIsScanningChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowScanning));
        OnPropertyChanged(nameof(ShowNoAgents));
    }

    /// <summary>Shows the second panel of an agent; null collapses it.</summary>
    public void Expand(LauncherAgentViewModel? agent)
    {
        if (ReferenceEquals(agent, ExpandedAgent) && (agent is null || Panel is not null))
        {
            return;
        }
        ExpandedAgent?.IsExpanded = false;
        ExpandedAgent = agent;
        Panel = agent is null ? null : PanelOf(agent);
        agent?.IsExpanded = true;
    }

    [RelayCommand]
    private void NewTerminal()
    {
        _opener.OpenTerminal(_targetWorkspaceId);
        Close();
    }

    [RelayCommand]
    private async Task OpenFileAsync()
    {
        var target = _targetWorkspaceId;
        Close();
        await _opener.PickAndOpenFileAsync(target);
    }

    [RelayCommand]
    private async Task NewBranchWorkspaceAsync()
    {
        Close();
        if (_workspaces is not null)
        {
            await _workspaces.PromptAndCreateAsync();
        }
    }

    /// <summary>Clicking the agent row itself: start it with its default configuration.</summary>
    private void LaunchAgent(LauncherAgentViewModel? agent)
    {
        if (agent is null)
        {
            return;
        }
        if (_projects.Current is { RemoteHost: { } remoteHostId } remoteProject)
        {
            var remoteRuntime = TryGetRemoteRuntime();
            var remoteAgent = remoteRuntime?.AgentsOf(remoteHostId)
                .FirstOrDefault(a => string.Equals(a.Id, agent.Id, StringComparison.OrdinalIgnoreCase));
            var remoteSurface = ResolveRemoteDefaultSurface(remoteRuntime, remoteHostId, remoteAgent, _catalog.Find(agent.Id));
            string? tunnelRef = null;
            if (remoteProject.AgentBackends is not null
                && remoteProject.AgentBackends.TryGetValue(agent.Id, out var savedRef)
                && AgentBackendRefs.TryParseTunnel(savedRef, out _))
            {
                tunnelRef = savedRef;
            }
            var remoteOptions = new AgentLaunchOptions
            {
                BackendRef = tunnelRef,
                Surface = remoteSurface,
            };
            _opener.OpenAgent(agent.Id, remoteOptions);
            Close();
            return;
        }
        var profile = _settings.Current.Agents.ProfileOf(agent.Id);
        _opener.OpenAgent(agent.Id, new AgentLaunchOptions { Model = profile.Model, Effort = profile.Effort, Fast = profile.Fast }, _targetWorkspaceId);
        Close();
    }

    [RelayCommand]
    private void OpenAgentSettings()
    {
        Close();
        _navigator.OpenSettings("agents");
    }

    [RelayCommand]
    private void OpenProviderSettings()
    {
        Close();
        _navigator.OpenSettings("providers");
    }

    private AgentLaunchViewModel? PanelOf(LauncherAgentViewModel agent)
    {
        if (_panels.TryGetValue(agent.Id, out var existing))
        {
            return existing;
        }
        var definition = _catalog.Find(agent.Id);
        if (definition is null)
        {
            return null;
        }
        var current = _settings.Current.Agents;
        var profile = current.ProfileOf(agent.Id);
        var currentProject = _projects.Current;
        var isRemoteHost = currentProject?.RemoteHost is not null;
        var isCloudHost = isRemoteHost && (_cloud?.IsCloudHost(currentProject?.RemoteHost) ?? false);

        IReadOnlyList<AgentAccountRecord>? accounts = null;
        string? preferredAccountId = null;
        if (_accounts is not null && currentProject is { RemoteHost: null } localProject)
        {
            accounts = _accounts.GetAccounts(definition);
            preferredAccountId = _accounts.ResolvePreferredAccountId(definition, profile, localProject);
        }

        IReadOnlyList<ModelProviderRecord>? compatibleProviders = null;
        string? preferredBackendRef = null;
        if (_providers is not null && definition.SupportsManagedProviders)
        {
            compatibleProviders = _providers.ListCompatibleProviders(definition, requireRemoteTunnel: isRemoteHost);
            if (isCloudHost)
            {
                // Cloud hosts temporarily require CoWork providers exclusively.
                compatibleProviders = compatibleProviders.Where(p => CoWorkProviderIds.IsCoWorkProvider(p.Id)).ToList();
            }

            if (isRemoteHost)
            {
                currentProject?.AgentBackends?.TryGetValue(definition.Id, out preferredBackendRef);
                if (isCloudHost
                    && (!AgentBackendRefs.TryParseTunnel(preferredBackendRef, out var savedPid)
                        || !CoWorkProviderIds.IsCoWorkProvider(savedPid)))
                {
                    preferredBackendRef = compatibleProviders.Count > 0
                        ? AgentBackendRefs.Tunnel(compatibleProviders[0].Id)
                        : null;
                }
            }
            else if (_backends is not null)
            {
                preferredBackendRef = _backends.ResolvePreferredBackendRef(definition, profile, currentProject);
            }
        }

        var isLocal = currentProject is null || ProjectLocation.IsOnThisComputer(currentProject);
        bool allowGui;
        AgentSurface defaultSurface;
        if (isLocal)
        {
            allowGui = definition.SupportsAcp;
            defaultSurface = AgentSurfaceResolver.Resolve(definition, current);
        }
        else if (currentProject?.RemoteHost is { } panelHostId)
        {
            var remoteRuntime = TryGetRemoteRuntime();
            var remoteAgent = remoteRuntime?.AgentsOf(panelHostId)
                .FirstOrDefault(a => string.Equals(a.Id, agent.Id, StringComparison.OrdinalIgnoreCase));
            allowGui = CanUseRemoteGui(remoteRuntime, panelHostId, remoteAgent, definition);
            defaultSurface = ResolveRemoteDefaultSurface(remoteRuntime, panelHostId, remoteAgent, definition);
        }
        else
        {
            allowGui = false;
            defaultSurface = AgentSurface.Terminal;
        }
        string? sandboxNotice = null;
        if (currentProject is not null && ProjectLocation.IsOnThisComputer(currentProject))
        {
            if (Composition.AppHost.Services.GetService(typeof(Octopus.Sandbox.ISandboxManager))
                is Octopus.Sandbox.ISandboxManager sandboxMgr)
            {
                var targetWs = !string.IsNullOrEmpty(_targetWorkspaceId)
                    ? currentProject.Workspaces.FirstOrDefault(w => w.Id == _targetWorkspaceId)
                    : null;
                if (sandboxMgr.IsSandboxed(currentProject, targetWs))
                {
                    var sbxProfile = sandboxMgr.ResolveProfile(currentProject, targetWs);
                    var providerLabel = sbxProfile is not null
                        ? Settings.Sandboxes.SandboxText.ProviderName(sbxProfile.ProviderKind)
                        : "Sandbox";
                    var scopeLabel = targetWs is not null
                        ? Settings.Sandboxes.SandboxText.Get($"Worktree 独立沙盒 ({targetWs.DisplayName})", $"Per-Worktree Sandbox ({targetWs.DisplayName})")
                        : Settings.Sandboxes.SandboxText.Get("项目沙盒", "Project Sandbox");
                    var canUseSandboxGui = definition.SupportsAcp && sandboxMgr.SupportsAcpStdio(currentProject, targetWs);
                    var modeHint = canUseSandboxGui
                        ? Settings.Sandboxes.SandboxText.Get("支持 GUI/终端", "GUI & Terminal")
                        : Settings.Sandboxes.SandboxText.Get("仅终端", "Terminal Only");
                    sandboxNotice = $"{providerLabel} · {scopeLabel} ({modeHint})";
                    if (!canUseSandboxGui)
                    {
                        allowGui = false;
                        defaultSurface = AgentSurface.Terminal;
                    }
                }
            }
        }
        var panel = new AgentLaunchViewModel(
            definition,
            profile,
            current.DefaultPermission,
            _compiler,
            _discovery,
            _scanner.Find(agent.Id)?.Path,
            options =>
            {
                _opener.OpenAgent(agent.Id, options, _targetWorkspaceId);
                Close();
            },
            accounts,
            preferredAccountId,
            defaultSurface,
            allowGui: allowGui,
            compatibleProviders: compatibleProviders,
            preferredBackendRef: preferredBackendRef,
            isRemoteHostProject: isRemoteHost,
            onPin: _providers is null ? null : preset => _providers.PinPreset(preset),
            onOpenProviders: OpenProviderSettings,
            requireTunnelProvider: isCloudHost,
            sandboxNotice: sandboxNotice);
        _panels[agent.Id] = panel;
        return panel;
    }

    private static Remote.RemoteClientRuntime? TryGetRemoteRuntime()
    {
        try { return Composition.AppHost.Get<Remote.RemoteClientRuntime>(); }
        catch { return null; }
    }

    private static bool CanUseRemoteGui(
        Remote.RemoteClientRuntime? runtime,
        string hostId,
        Octopus.Remote.Protocol.AgentMessage? remoteAgent,
        AgentDefinition? definition)
    {
        var client = runtime?.ClientOf(hostId);
        if (client is not null && !client.SupportsAcpGui)
        {
            return false;
        }
        return remoteAgent?.SupportsAcp ?? definition?.SupportsAcp ?? false;
    }

    private AgentSurface ResolveRemoteDefaultSurface(
        Remote.RemoteClientRuntime? runtime,
        string hostId,
        Octopus.Remote.Protocol.AgentMessage? remoteAgent,
        AgentDefinition? definition)
    {
        if (!CanUseRemoteGui(runtime, hostId, remoteAgent, definition))
        {
            return AgentSurface.Terminal;
        }
        if (definition is not null)
        {
            return AgentSurfaceResolver.Resolve(definition, _settings.Current.Agents);
        }
        return string.Equals(remoteAgent?.DefaultSurface, Octopus.Remote.Protocol.ItemSurfaces.Gui, StringComparison.Ordinal)
            ? AgentSurface.Gui
            : AgentSurface.Terminal;
    }

    private void ClearPanels()
    {
        foreach (var panel in _panels.Values)
        {
            panel.Dispose();
        }
        _panels.Clear();
    }

    private void Close() => CloseRequested?.Invoke(this, EventArgs.Empty);
}
