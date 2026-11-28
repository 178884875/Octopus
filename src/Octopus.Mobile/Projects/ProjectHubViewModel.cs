using System.Collections.ObjectModel;
using System.Collections.Specialized;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Mobile.Common;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;

namespace Octopus.Mobile.Projects;

/// <summary>One file or folder row inside the Files tab of <see cref="ProjectHubPage"/>.</summary>
public sealed partial class ProjectHubFileRowViewModel(RemoteFileEntry entry, Action<RemoteFileEntry> open) : ObservableObject
{
    public RemoteFileEntry Entry { get; } = entry;
    public string Name => Entry.Name;
    public bool IsDirectory => Entry.IsDirectory;

    [RelayCommand]
    private void Open() => open(Entry);
}

/// <summary>One uncommitted Git change row inside the Git tab of <see cref="ProjectHubPage"/>.</summary>
public sealed partial class ProjectHubChangeRowViewModel(RemoteChange change, Action<RemoteChange> open) : ObservableObject
{
    public RemoteChange Change { get; } = change;
    public string Name => Change.Name;
    public string Subtitle => string.IsNullOrWhiteSpace(Change.Folder) ? Change.Kind.ToString() : $"{Change.Folder} · {Change.Kind}";
    public string StatText => Change.Added is > 0 || Change.Removed is > 0
        ? $"+{Change.Added ?? 0} -{Change.Removed ?? 0}"
        : Change.Kind.ToString();

    [RelayCommand]
    private void Open() => open(Change);
}

/// <summary>One branch worktree row inside the Branches tab of <see cref="ProjectHubPage"/>.</summary>
public sealed partial class ProjectHubWorkspaceRowViewModel(RemoteBranchWorkspace workspace, Action<RemoteBranchWorkspace> openFiles, Action<RemoteBranchWorkspace> openChanges) : ObservableObject
{
    public RemoteBranchWorkspace Workspace { get; } = workspace;
    public string Title => Workspace.DisplayName;
    public string Subtitle => Workspace.HasTask
        ? $"{Workspace.TaskKey} · {Workspace.TaskTitle ?? Workspace.Path}"
        : Workspace.Path;

    [RelayCommand]
    private void OpenFiles() => openFiles(Workspace);

    [RelayCommand]
    private void OpenChanges() => openChanges(Workspace);
}

/// <summary>
/// Unified mobile Project Hub (Mobile 2.0): brings a project's Sessions, Files, Git Changes, Branch Workspaces,
/// and SSH Tunnels into one cohesive tabbed workspace with lazy tab loading.
/// </summary>
public sealed partial class ProjectHubViewModel : ObservableObject, IDisposable
{
    public const int TabSessions = 0;
    public const int TabFiles = 1;
    public const int TabChanges = 2;
    public const int TabWorkspaces = 3;

    private readonly IRemoteWorkspace _workspace;
    private readonly INavigator _navigator;
    private bool _filesLoaded;
    private bool _changesLoaded;
    private bool _disposed;

    public ProjectHubViewModel(RemoteProject project, IRemoteWorkspace workspace, INavigator navigator, int initialTab = TabSessions)
    {
        Project = project;
        _workspace = workspace;
        _navigator = navigator;
        TabLabels =
        [
            MobileLangResources.Get(MobileLangResourceKind.ProjectHubTabSessions),
            MobileLangResources.Get(MobileLangResourceKind.ProjectHubTabFiles),
            MobileLangResources.Get(MobileLangResourceKind.ProjectHubTabChanges),
            MobileLangResources.Get(MobileLangResourceKind.ProjectHubTabWorkspaces),
        ];
        project.Sessions.CollectionChanged += OnSessionsChanged;
        project.Workspaces.CollectionChanged += OnWorkspacesChanged;
        RebuildSessions();
        RebuildWorkspaces();
        SelectedTab = Math.Clamp(initialTab, TabSessions, TabWorkspaces);
        LoadForActiveTab();
    }

    public RemoteProject Project { get; }
    public string Title => Project.Name;
    public string Subtitle => $"{Project.Host.Name} · {Project.Path}";
    public string? DefaultBranch => Project.DefaultBranch;
    public bool HasDefaultBranch => !string.IsNullOrWhiteSpace(Project.DefaultBranch);
    public bool CanBrowseFiles => _workspace.SupportsFiles(Project.Host);
    public bool CanViewChanges => Project.IsGitRepository && _workspace.SupportsGit(Project.Host);
    public bool CanManageTunnels => _workspace.SupportsSshTunnels(Project.Host);

    public IReadOnlyList<string> TabLabels { get; }
    [ObservableProperty] public partial int SelectedTab { get; set; }
    public bool IsSessionsTab => SelectedTab == TabSessions;
    public bool IsFilesTab => SelectedTab == TabFiles;
    public bool IsChangesTab => SelectedTab == TabChanges;
    public bool IsWorkspacesTab => SelectedTab == TabWorkspaces;

    public ObservableCollection<SessionRowViewModel> Sessions { get; } = [];
    public ObservableCollection<ProjectHubFileRowViewModel> Files { get; } = [];
    public ObservableCollection<ProjectHubChangeRowViewModel> Changes { get; } = [];
    public ObservableCollection<ProjectHubWorkspaceRowViewModel> Workspaces { get; } = [];

    [ObservableProperty] public partial bool IsLoadingFiles { get; private set; }
    [ObservableProperty] public partial bool IsLoadingChanges { get; private set; }
    [ObservableProperty] public partial string? FilesError { get; private set; }
    [ObservableProperty] public partial string? ChangesError { get; private set; }
    [ObservableProperty] public partial string? GitBranch { get; private set; }

    public bool HasSessions => Sessions.Count > 0;
    public bool IsSessionsEmpty => Sessions.Count == 0;
    public bool HasFiles => Files.Count > 0;
    public bool HasFilesError => !string.IsNullOrWhiteSpace(FilesError);
    public bool HasChanges => Changes.Count > 0;
    public bool IsChangesClean => !IsLoadingChanges && !HasChangesError && Changes.Count == 0;
    public bool HasChangesError => !string.IsNullOrWhiteSpace(ChangesError);
    public bool HasWorkspaces => Workspaces.Count > 0;
    public bool IsWorkspacesEmpty => Workspaces.Count == 0;

    partial void OnSelectedTabChanged(int value)
    {
        OnPropertyChanged(nameof(IsSessionsTab));
        OnPropertyChanged(nameof(IsFilesTab));
        OnPropertyChanged(nameof(IsChangesTab));
        OnPropertyChanged(nameof(IsWorkspacesTab));
        LoadForActiveTab();
    }

    [RelayCommand]
    private void Back() => _navigator.Back();

    [RelayCommand]
    private void OpenFullFiles() => _navigator.ShowFiles(Project, Project.Path);

    [RelayCommand]
    private void OpenFullChanges() => _navigator.ShowChanges(Project, null);

    [RelayCommand]
    private void OpenHost() => _navigator.ShowHost(Project.Host);

    [RelayCommand]
    private void OpenTunnels() => _navigator.ShowTunnels(Project.Host);

    [RelayCommand]
    private async Task QuickNewTerminalAsync()
    {
        try
        {
            var created = await _workspace.CreateSessionAsync(Project, new NewSessionRequest(null, null, null, null));
            _navigator.ShowSession(created);
        }
        catch (IOException)
        {
        }
    }

    [RelayCommand]
    private Task RefreshActiveTabAsync()
    {
        if (IsFilesTab)
        {
            _filesLoaded = false;
            return LoadFilesAsync();
        }
        if (IsChangesTab)
        {
            _changesLoaded = false;
            return LoadChangesAsync();
        }
        return Task.CompletedTask;
    }

    private void LoadForActiveTab()
    {
        if (IsFilesTab && !_filesLoaded) _ = LoadFilesAsync();
        else if (IsChangesTab && !_changesLoaded) _ = LoadChangesAsync();
    }

    public async Task LoadFilesAsync()
    {
        if (_disposed || !CanBrowseFiles || IsLoadingFiles) return;
        IsLoadingFiles = true;
        FilesError = null;
        OnPropertyChanged(nameof(HasFilesError));
        try
        {
            var entries = await _workspace.ListFilesAsync(Project, Project.Path);
            if (_disposed) return;
            Files.Clear();
            foreach (var entry in entries.Take(60))
            {
                Files.Add(new ProjectHubFileRowViewModel(entry, OpenFileEntry));
            }
            _filesLoaded = true;
            OnPropertyChanged(nameof(HasFiles));
        }
        catch (IOException e)
        {
            if (!_disposed)
            {
                FilesError = e.Message;
                OnPropertyChanged(nameof(HasFilesError));
            }
        }
        finally
        {
            IsLoadingFiles = false;
        }
    }

    public async Task LoadChangesAsync()
    {
        if (_disposed || !CanViewChanges || IsLoadingChanges) return;
        IsLoadingChanges = true;
        ChangesError = null;
        OnPropertyChanged(nameof(HasChangesError));
        OnPropertyChanged(nameof(IsChangesClean));
        try
        {
            var status = await _workspace.GetChangesAsync(Project, null);
            if (_disposed) return;
            GitBranch = status.Branch ?? Project.DefaultBranch;
            Changes.Clear();
            foreach (var change in status.Changes)
            {
                Changes.Add(new ProjectHubChangeRowViewModel(change, OpenChange));
            }
            _changesLoaded = true;
            OnPropertyChanged(nameof(HasChanges));
            OnPropertyChanged(nameof(IsChangesClean));
        }
        catch (IOException e)
        {
            if (!_disposed)
            {
                ChangesError = e.Message;
                OnPropertyChanged(nameof(HasChangesError));
                OnPropertyChanged(nameof(IsChangesClean));
            }
        }
        finally
        {
            IsLoadingChanges = false;
            OnPropertyChanged(nameof(IsChangesClean));
        }
    }

    private void OpenFileEntry(RemoteFileEntry entry)
    {
        if (entry.IsDirectory) _navigator.ShowFiles(Project, entry.Path);
        else _navigator.ShowFile(Project, entry.Path, Project.Name);
    }

    private void OpenChange(RemoteChange change)
    {
        if (change.IsDirectory) _navigator.ShowFiles(Project, change.FullPath);
        else _navigator.ShowDiff(Project, null, change);
    }

    private void OnSessionsChanged(object? sender, NotifyCollectionChangedEventArgs e) => RebuildSessions();
    private void OnWorkspacesChanged(object? sender, NotifyCollectionChangedEventArgs e) => RebuildWorkspaces();

    private void RebuildSessions()
    {
        foreach (var row in Sessions) row.Dispose();
        Sessions.Clear();
        foreach (var session in Project.Sessions)
        {
            Sessions.Add(new SessionRowViewModel(session, _navigator.ShowSession));
        }
        OnPropertyChanged(nameof(HasSessions));
        OnPropertyChanged(nameof(IsSessionsEmpty));
    }

    private void RebuildWorkspaces()
    {
        Workspaces.Clear();
        foreach (var ws in Project.Workspaces)
        {
            Workspaces.Add(new ProjectHubWorkspaceRowViewModel(
                ws,
                w => _navigator.ShowFiles(Project, w.Path),
                w => _navigator.ShowChanges(Project, w.Path)));
        }
        OnPropertyChanged(nameof(HasWorkspaces));
        OnPropertyChanged(nameof(IsWorkspacesEmpty));
    }

    public void Dispose()
    {
        _disposed = true;
        Project.Sessions.CollectionChanged -= OnSessionsChanged;
        Project.Workspaces.CollectionChanged -= OnWorkspacesChanged;
        foreach (var row in Sessions) row.Dispose();
        Sessions.Clear();
    }
}
