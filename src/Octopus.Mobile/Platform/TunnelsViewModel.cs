using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;

namespace Octopus.Mobile.Platform;

public sealed partial class TunnelRowViewModel : ObservableObject
{
    private readonly Func<RemoteTunnel, Task> _toggle;
    private readonly Func<RemoteTunnel, Task> _delete;

    public TunnelRowViewModel(RemoteTunnel tunnel, Func<RemoteTunnel, Task> toggle, Func<RemoteTunnel, Task> delete)
    {
        Tunnel = tunnel;
        _toggle = toggle;
        _delete = delete;
    }

    public RemoteTunnel Tunnel { get; private set; }
    public string Name => Tunnel.Name;
    public string EndpointSummary => Tunnel.EndpointSummary;
    public string HostSubtitle => $"{Tunnel.SshHost} · {Tunnel.ProjectName}";
    public bool IsActive => Tunnel.IsActive;
    public bool IsRunning => string.Equals(Tunnel.State, "running", StringComparison.OrdinalIgnoreCase);
    public bool IsFailed => string.Equals(Tunnel.State, "failed", StringComparison.OrdinalIgnoreCase);
    public string StateLabel => MobileLangResources.Get(Tunnel.State.ToLowerInvariant() switch
    {
        "running" => MobileLangResourceKind.TunnelsStateRunning,
        "connecting" => MobileLangResourceKind.TunnelsStateConnecting,
        "reconnecting" => MobileLangResourceKind.TunnelsStateReconnecting,
        "waiting" => MobileLangResourceKind.TunnelsStateWaiting,
        "failed" => MobileLangResourceKind.TunnelsStateFailed,
        _ => MobileLangResourceKind.TunnelsStateStopped,
    });
    public string ToggleLabel => MobileLangResources.Get(IsActive ? MobileLangResourceKind.TunnelsStop : MobileLangResourceKind.TunnelsStart);
    public string? DetailText => Tunnel.Detail ?? Tunnel.Failure ?? Tunnel.Warning;
    public bool HasDetail => !string.IsNullOrWhiteSpace(DetailText);
    public bool HasLogs => Tunnel.RecentLog.Count > 0;
    public string LogText => string.Join('\n', Tunnel.RecentLog);

    [ObservableProperty] public partial bool IsLogsExpanded { get; set; }
    [ObservableProperty] public partial bool IsBusy { get; set; }
    public string LogToggleLabel => MobileLangResources.Get(IsLogsExpanded ? MobileLangResourceKind.TunnelsHideLog : MobileLangResourceKind.TunnelsShowLog);

    partial void OnIsLogsExpandedChanged(bool value) => OnPropertyChanged(nameof(LogToggleLabel));

    internal void Apply(RemoteTunnel updated)
    {
        Tunnel = updated;
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(EndpointSummary));
        OnPropertyChanged(nameof(IsActive));
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsFailed));
        OnPropertyChanged(nameof(StateLabel));
        OnPropertyChanged(nameof(ToggleLabel));
        OnPropertyChanged(nameof(DetailText));
        OnPropertyChanged(nameof(HasDetail));
        OnPropertyChanged(nameof(HasLogs));
        OnPropertyChanged(nameof(LogText));
    }

    [RelayCommand]
    private async Task ToggleAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try { await _toggle(Tunnel); }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task DeleteAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try { await _delete(Tunnel); }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private void ToggleLogs() => IsLogsExpanded = !IsLogsExpanded;
}

public sealed partial class SshHostRowViewModel : ObservableObject
{
    private readonly Func<RemoteSshHost, Task<RemoteSshTestResult>> _test;
    private readonly Action<string> _prefillTunnel;

    public SshHostRowViewModel(RemoteSshHost host, Func<RemoteSshHost, Task<RemoteSshTestResult>> test, Action<string> prefillTunnel)
    {
        Host = host;
        _test = test;
        _prefillTunnel = prefillTunnel;
    }

    public RemoteSshHost Host { get; }
    public string Alias => Host.Alias;
    public string Subtitle
    {
        get
        {
            var endpoint = string.IsNullOrWhiteSpace(Host.User) ? Host.HostName ?? Host.Alias : $"{Host.User}@{Host.HostName ?? Host.Alias}";
            if (Host.Port is > 0 and not 22) endpoint += $":{Host.Port}";
            return $"{Host.Protocol.ToUpperInvariant()} · {endpoint}";
        }
    }

    [ObservableProperty] public partial bool IsTesting { get; private set; }
    [ObservableProperty] public partial string? TestStatus { get; private set; }
    [ObservableProperty] public partial bool TestSucceeded { get; private set; }
    public bool HasTestStatus => !string.IsNullOrWhiteSpace(TestStatus);

    [RelayCommand]
    private async Task TestAsync()
    {
        if (IsTesting) return;
        IsTesting = true;
        try
        {
            var result = await _test(Host);
            TestSucceeded = result.IsConnected;
            TestStatus = result.Detail;
            OnPropertyChanged(nameof(HasTestStatus));
        }
        catch (IOException e)
        {
            TestSucceeded = false;
            TestStatus = e.Message;
            OnPropertyChanged(nameof(HasTestStatus));
        }
        finally
        {
            IsTesting = false;
        }
    }

    [RelayCommand]
    private void NewTunnelForHost() => _prefillTunnel(Host.Alias);
}

/// <summary>SSH Port-Forwarding Tunnels &amp; SSH Hosts manager synced with a paired Desktop host.</summary>
public sealed partial class TunnelsViewModel : ObservableObject, IDisposable
{
    private readonly IRemoteWorkspace _workspace;
    private readonly INavigator _navigator;
    private readonly List<RemoteHost> _hosts;
    private bool _disposed;

    public TunnelsViewModel(IRemoteWorkspace workspace, INavigator navigator, RemoteHost? initialHost = null)
    {
        _workspace = workspace;
        _navigator = navigator;
        _hosts = [.. workspace.Hosts.Where(h => h.IsOnline && h.IsPaired)];
        HostNames = [.. _hosts.Select(h => h.Name)];
        KindLabels =
        [
            MobileLangResources.Get(MobileLangResourceKind.TunnelsKindLocal),
            MobileLangResources.Get(MobileLangResourceKind.TunnelsKindRemote),
        ];
        var idx = initialHost is not null ? _hosts.FindIndex(h => h.Id == initialHost.Id) : 0;
        SelectedHostIndex = idx >= 0 ? idx : 0;
        if (HasHosts) _ = LoadAsync();
    }

    public IReadOnlyList<string> HostNames { get; }
    public IReadOnlyList<string> KindLabels { get; }
    public bool HasHosts => _hosts.Count > 0;
    public bool HasNoHost => _hosts.Count == 0;
    public bool ShowHostPicker => _hosts.Count > 1;
    public RemoteHost? SelectedHost => SelectedHostIndex >= 0 && SelectedHostIndex < _hosts.Count ? _hosts[SelectedHostIndex] : null;

    [ObservableProperty] public partial int SelectedHostIndex { get; set; }
    [ObservableProperty] public partial bool IsLoading { get; private set; }
    [ObservableProperty] public partial string? ErrorMessage { get; private set; }

    public ObservableCollection<TunnelRowViewModel> Tunnels { get; } = [];
    public ObservableCollection<SshHostRowViewModel> SshHosts { get; } = [];

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);
    public bool HasTunnels => Tunnels.Count > 0;
    public bool HasSshHosts => SshHosts.Count > 0;
    public bool IsTunnelsEmpty => HasHosts && !IsLoading && Tunnels.Count == 0;

    // New Tunnel Sheet state
    [ObservableProperty] public partial bool IsNewOpen { get; set; }
    [ObservableProperty] public partial int SelectedKindIndex { get; set; }
    [ObservableProperty] public partial string NewSshHost { get; set; } = "";
    [ObservableProperty] public partial string NewName { get; set; } = "";
    [ObservableProperty] public partial string NewBindAddress { get; set; } = "127.0.0.1";
    [ObservableProperty] public partial string NewListenPort { get; set; } = "3000";
    [ObservableProperty] public partial string NewTargetHost { get; set; } = "localhost";
    [ObservableProperty] public partial string NewTargetPort { get; set; } = "3000";
    [ObservableProperty] public partial bool NewAutoStart { get; set; }
    [ObservableProperty] public partial bool NewAutoReconnect { get; set; } = true;
    [ObservableProperty] public partial string? CreateError { get; private set; }
    public bool HasCreateError => !string.IsNullOrWhiteSpace(CreateError);

    partial void OnSelectedHostIndexChanged(int value) => _ = LoadAsync();

    [RelayCommand]
    private void Back() => _navigator.Back();

    [RelayCommand]
    private Task RefreshAsync() => LoadAsync();

    [RelayCommand]
    private void OpenNewTunnel() => OpenNewTunnelForAlias(SshHosts.FirstOrDefault()?.Alias ?? "");

    public void OpenNewTunnelForAlias(string alias)
    {
        NewSshHost = alias;
        NewName = "";
        SelectedKindIndex = 0;
        NewBindAddress = "127.0.0.1";
        NewListenPort = "3000";
        NewTargetHost = "localhost";
        NewTargetPort = "3000";
        NewAutoStart = false;
        NewAutoReconnect = true;
        CreateError = null;
        OnPropertyChanged(nameof(HasCreateError));
        IsNewOpen = true;
    }

    public async Task LoadAsync()
    {
        if (_disposed || SelectedHost is not { } host || IsLoading) return;
        IsLoading = true;
        ErrorMessage = null;
        NotifyState();
        try
        {
            var tunnelsTask = _workspace.ListTunnelsAsync(host);
            var hostsTask = _workspace.ListSshHostsAsync(host);
            await Task.WhenAll(tunnelsTask, hostsTask);
            if (_disposed) return;

            Tunnels.Clear();
            foreach (var t in await tunnelsTask)
            {
                Tunnels.Add(new TunnelRowViewModel(t, ToggleTunnelAsync, DeleteTunnelAsync));
            }
            SshHosts.Clear();
            foreach (var sh in await hostsTask)
            {
                SshHosts.Add(new SshHostRowViewModel(sh, TestSshHostAsync, OpenNewTunnelForAlias));
            }
        }
        catch (IOException e)
        {
            if (!_disposed) ErrorMessage = e.Message;
        }
        finally
        {
            IsLoading = false;
            NotifyState();
        }
    }

    [RelayCommand]
    private async Task CreateTunnelAsync()
    {
        if (SelectedHost is not { } host) return;
        CreateError = null;
        if (string.IsNullOrWhiteSpace(NewSshHost)
            || !int.TryParse(NewListenPort.Trim(), out var listenPort) || listenPort is <= 0 or > 65535
            || !int.TryParse(NewTargetPort.Trim(), out var targetPort) || targetPort is <= 0 or > 65535)
        {
            CreateError = "Please enter a valid SSH host alias and port numbers (1–65535).";
            OnPropertyChanged(nameof(HasCreateError));
            return;
        }

        try
        {
            var created = await _workspace.CreateTunnelAsync(host, new CreateRemoteTunnelRequest(
                NewSshHost.Trim(),
                NewName.Trim(),
                IsRemote: SelectedKindIndex == 1,
                string.IsNullOrWhiteSpace(NewBindAddress) ? "127.0.0.1" : NewBindAddress.Trim(),
                listenPort,
                string.IsNullOrWhiteSpace(NewTargetHost) ? "localhost" : NewTargetHost.Trim(),
                targetPort,
                NewAutoStart,
                NewAutoReconnect,
                StartImmediately: true));
            Tunnels.Add(new TunnelRowViewModel(created, ToggleTunnelAsync, DeleteTunnelAsync));
            IsNewOpen = false;
            NotifyState();
        }
        catch (IOException e)
        {
            CreateError = e.Message;
            OnPropertyChanged(nameof(HasCreateError));
        }
    }

    private async Task ToggleTunnelAsync(RemoteTunnel tunnel)
    {
        if (SelectedHost is not { } host) return;
        try
        {
            var updated = tunnel.IsActive
                ? await _workspace.StopTunnelAsync(host, tunnel.ProjectId, tunnel.TunnelId)
                : await _workspace.StartTunnelAsync(host, tunnel.ProjectId, tunnel.TunnelId);
            if (Tunnels.FirstOrDefault(r => r.Tunnel.TunnelId == tunnel.TunnelId) is { } row) row.Apply(updated);
        }
        catch (IOException e)
        {
            ErrorMessage = e.Message;
            OnPropertyChanged(nameof(HasError));
        }
    }

    private async Task DeleteTunnelAsync(RemoteTunnel tunnel)
    {
        if (SelectedHost is not { } host) return;
        try
        {
            await _workspace.DeleteTunnelAsync(host, tunnel.ProjectId, tunnel.TunnelId);
            for (var i = Tunnels.Count - 1; i >= 0; i--)
            {
                if (Tunnels[i].Tunnel.TunnelId == tunnel.TunnelId) Tunnels.RemoveAt(i);
            }
            NotifyState();
        }
        catch (IOException e)
        {
            ErrorMessage = e.Message;
            OnPropertyChanged(nameof(HasError));
        }
    }

    private Task<RemoteSshTestResult> TestSshHostAsync(RemoteSshHost sshHost) =>
        SelectedHost is { } host
            ? _workspace.TestSshHostAsync(host, sshHost.Alias)
            : Task.FromResult(new RemoteSshTestResult("failed", "No host selected."));

    private void NotifyState()
    {
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(HasTunnels));
        OnPropertyChanged(nameof(HasSshHosts));
        OnPropertyChanged(nameof(IsTunnelsEmpty));
    }

    public void Dispose() => _disposed = true;
}
