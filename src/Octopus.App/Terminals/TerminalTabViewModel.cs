using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Settings.Sandboxes;
using Octopus.Core.Projects;
using Octopus.Core.Sandboxes;
using Octopus.Core.Terminals;
using Octopus.Platform;
using Octopus.Sandbox;
using Octopus.Ssh;
using Octopus.Storage;
using Octopus.Terminal;

namespace Octopus.App.Terminals;

/// <summary>A terminal or agent tab: what to run, and the terminal settings that apply to it.</summary>
public sealed partial class TerminalTabViewModel : ObservableObject, IDisposable
{
    private readonly Project _project;
    private readonly IItemLaunchService _launcher;
    private readonly ISettingsStore _settings;
    private readonly IFileOpener? _fileOpener;
    private readonly ISandboxManager? _sandboxes;

    public TerminalTabViewModel(
        Project project,
        ProjectItem item,
        IItemLaunchService launcher,
        ITerminalConnectionFactory factory,
        ISettingsStore settings,
        Octopus.Terminal.Avalonia.TerminalSessionRegistry? sessions = null,
        IFileOpener? fileOpener = null,
        string? homeDirectory = null,
        ISandboxManager? sandboxes = null)
    {
        Sessions = sessions;
        _project = project;
        Item = item;
        _launcher = launcher;
        Factory = factory;
        _settings = settings;
        _fileOpener = fileOpener;
        _sandboxes = sandboxes;
        // A terminal on an SSH host shows how its connection is made, from the log ssh writes (see RemoteFiles). Only ssh
        // writes it: a host that connects with mosh or telnet shows its terminal at once.
        Connect = project.SshHost is { } host && ProtocolOf(host) == SshHostProtocol.Ssh
            ? new SshConnectProgress(host, AppHost.Get<RemoteFiles>().ConnectLogPath(item.Id))
            : null;
        Workspace = !string.IsNullOrEmpty(item.WorkspaceId)
            ? project.Workspaces.FirstOrDefault(w => w.Id == item.WorkspaceId)
            : null;
        WorkspaceShortPath = Workspace is not null ? WorkspacePaths.FormatHomePath(Workspace.Path, homeDirectory) : "";
        RefreshSandboxContext();
        _sandboxes?.BindingChanged += OnSandboxBindingChanged;
        ReadSettings();
        _settings.Changed += OnSettingsChanged;
    }

    public ProjectWorkspace? Workspace { get; }
    public bool HasWorkspaceContext => Workspace is not null;
    public bool HasContextBar => HasWorkspaceContext || IsSandboxed;
    public string WorkspaceBranch => Workspace?.DisplayName ?? "";
    public string WorkspaceShortPath { get; }
    public bool HasTask => Workspace?.Task is not null && (!string.IsNullOrEmpty(Workspace.Task.Key) || !string.IsNullOrEmpty(Workspace.Task.Title));
    public string TaskKey => Workspace?.Task?.Key ?? "";
    public string TaskTitle => Workspace?.Task?.Title ?? "";
    public string? TaskUrl => Workspace?.Task?.Url;
    public bool HasTaskUrl => !string.IsNullOrWhiteSpace(TaskUrl);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasContextBar))]
    public partial bool IsSandboxed { get; private set; }

    [ObservableProperty] public partial string SandboxBadgeText { get; private set; } = "";
    [ObservableProperty] public partial string SandboxBadgeTip { get; private set; } = "";
    public ObservableCollection<SandboxPortPill> SandboxPorts { get; } = [];

    [RelayCommand]
    private void OpenSandboxPort(string? url)
    {
        if (!string.IsNullOrWhiteSpace(url))
        {
            _fileOpener?.OpenUrl(url);
        }
    }

    [RelayCommand]
    private void OpenTaskUrl()
    {
        if (!string.IsNullOrWhiteSpace(TaskUrl))
        {
            _fileOpener?.OpenUrl(TaskUrl);
        }
    }

    [RelayCommand]
    private void RevealWorkspace()
    {
        if (Workspace is not null)
        {
            _fileOpener?.Reveal(Workspace.Path);
        }
    }

    private static SshHostProtocol ProtocolOf(string alias) =>
        AppHost.Get<ISshHostCatalog>().Current.Hosts.FirstOrDefault(h => h.Alias == alias)?.Protocol ?? SshHostProtocol.Ssh;

    public ProjectItem Item { get; }

    /// <summary>The connection of a terminal on an SSH host; null for a terminal on this computer.</summary>
    public SshConnectProgress? Connect { get; }
    public ITerminalConnectionFactory Factory { get; }

    /// <summary>The tab shows a terminal that another computer runs (a project on a remote Octopus host).</summary>
    public bool IsMirror { get; init; }

    /// <summary>
    /// Where the tab's session is kept, under the item's id: the session then belongs to the item, not to the tab's
    /// control, and one that already runs is shown instead of being started again. Null: the control keeps its own.
    /// </summary>
    public Octopus.Terminal.Avalonia.TerminalSessionRegistry? Sessions { get; }

    /// <summary>The process starts when the tab is shown for the first time, not when it is restored.</summary>
    public bool Started { get; set; }

    [ObservableProperty] public partial string? TerminalFontFamily { get; set; }
    [ObservableProperty] public partial double TerminalFontSize { get; set; }
    [ObservableProperty] public partial int ScrollbackLines { get; set; }
    [ObservableProperty] public partial bool ConfirmMultilinePaste { get; set; }
    [ObservableProperty] public partial bool EnableInlineImages { get; set; } = true;
    [ObservableProperty] public partial int InlineImageMaxMemoryMb { get; set; } = 32;
    [ObservableProperty] public partial int InlineImageMaxSingleMb { get; set; } = 8;
    [ObservableProperty] public partial bool EnableShellIntegration { get; set; } = true;
    /// <summary>Set when the command could not be built (for example the agent is unknown).</summary>
    [ObservableProperty] public partial string? Error { get; set; }

    /// <summary>True when the last spec from <see cref="TryCreateSpec"/> continues the agent's previous session.</summary>
    public bool Resumed { get; private set; }

    public LaunchSpec? TryCreateSpec(bool allowResume = true)
    {
        try
        {
            Error = null;
            Resumed = allowResume && _launcher.Resumes(Item);
            return _launcher.Plan(_project, Item, allowResume);
        }
        catch (Exception e)
        {
            Error = e.Message;
            return null;
        }
    }

    internal TerminalLaunch? TryCreateLaunch(bool allowResume = true, string? leaseId = null)
    {
        try
        {
            Error = null;
            Resumed = allowResume && _launcher.Resumes(Item);
            return _launcher.PlanLaunch(_project, Item, allowResume, leaseId);
        }
        catch (Exception e)
        {
            Error = e.Message;
            return null;
        }
    }

    public void Dispose()
    {
        _settings.Changed -= OnSettingsChanged;
        _sandboxes?.BindingChanged -= OnSandboxBindingChanged;
        Connect?.Dispose();
    }

    private void OnSandboxBindingChanged(object? sender, SandboxBindingChangedEventArgs e)
    {
        if (!string.Equals(e.ProjectId, _project.Id, StringComparison.Ordinal))
        {
            return;
        }
        Dispatcher.UIThread.Post(RefreshSandboxContext);
    }

    private void RefreshSandboxContext()
    {
        var active = _sandboxes?.IsSandboxed(_project, Workspace) == true;
        IsSandboxed = active;
        SandboxPorts.Clear();
        if (!active || _sandboxes is null)
        {
            SandboxBadgeText = "";
            SandboxBadgeTip = "";
            return;
        }

        var profile = _sandboxes.ResolveProfile(_project, Workspace);
        var providerName = profile is not null ? SandboxText.ProviderName(profile.ProviderKind) : "Sandbox";
        var isPerWorktree = Workspace is not null && _project.Sandbox?.WorktreeMode == SandboxWorktreeMode.PerWorktree;
        var state = isPerWorktree
            ? (Workspace?.Sandbox?.State ?? SandboxInstanceState.NotCreated)
            : (_project.Sandbox?.SharedState ?? SandboxInstanceState.NotCreated);
        var stateLabel = state switch
        {
            SandboxInstanceState.Starting => SandboxText.Get("启动中", "Starting"),
            SandboxInstanceState.Stopped => SandboxText.Get("已停止", "Stopped"),
            SandboxInstanceState.Error => SandboxText.Get("异常", "Error"),
            _ => SandboxText.Get("沙盒隔离", "Sandboxed"),
        };
        SandboxBadgeText = $"{providerName} · {stateLabel}";
        SandboxBadgeTip = profile is not null ? $"{profile.Name} ({profile.Image})" : SandboxBadgeText;

        var ports = isPerWorktree ? Workspace?.Sandbox?.PortMappings : _project.Sandbox?.SharedPortMappings;
        if (ports is { Count: > 0 })
        {
            foreach (var p in ports)
            {
                if (!string.IsNullOrWhiteSpace(p.PreviewUrl))
                {
                    var label = p.HostPort is > 0 ? $":{p.ContainerPort} → :{p.HostPort}" : $":{p.ContainerPort}";
                    SandboxPorts.Add(new SandboxPortPill(label, p.PreviewUrl!));
                }
            }
        }
    }

    private void OnSettingsChanged(object? sender, EventArgs e) => Dispatcher.UIThread.Post(ReadSettings);

    private void ReadSettings()
    {
        var terminal = _settings.Current.Terminal;
        TerminalFontFamily = string.IsNullOrWhiteSpace(terminal.FontFamily) ? null : terminal.FontFamily;
        TerminalFontSize = terminal.FontSize;
        ScrollbackLines = terminal.ScrollbackLines;
        ConfirmMultilinePaste = terminal.ConfirmMultilinePaste;
        EnableInlineImages = terminal.EnableInlineImages;
        InlineImageMaxMemoryMb = terminal.InlineImageMaxMemoryMb;
        InlineImageMaxSingleMb = terminal.InlineImageMaxSingleMb;
        EnableShellIntegration = terminal.EnableShellIntegration;
    }
}

public sealed record SandboxPortPill(string Label, string Url);
