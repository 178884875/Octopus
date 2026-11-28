using Octopus.Mobile.Workspace;
using Octopus.Remote.Protocol;

namespace Octopus.Mobile.Remote;

// Remote Mobile 2.0 platform parity calls (global inbox approvals, usage summary, SSH tunnels, remote host settings).
internal sealed partial class RemoteWorkspace
{
    public bool SupportsAcpInbox(RemoteHost host) => _connections.ClientOf(host.Id)?.SupportsAcpInbox == true;
    public bool SupportsUsageSummary(RemoteHost host) => _connections.ClientOf(host.Id)?.SupportsUsageSummary == true;
    public bool SupportsSshTunnels(RemoteHost host) => _connections.ClientOf(host.Id)?.SupportsSshTunnels == true;
    public bool SupportsHostSettings(RemoteHost host) => _connections.ClientOf(host.Id)?.SupportsHostSettings == true;

    public async Task<IReadOnlyList<RemotePendingApproval>> ListPendingApprovalsAsync(RemoteHost host, CancellationToken cancellationToken = default)
    {
        var client = _connections.ClientOf(host.Id);
        if (client is null || !client.SupportsAcpInbox) return [];
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(CallTimeout);
            var list = await client.ListPendingApprovalsAsync(limit.Token).ConfigureAwait(false);
            return [.. list.Select(m => PlatformModelMapper.Map(host, m))];
        }
        catch (Exception e) when (e is RemoteException or IOException or OperationCanceledException or ObjectDisposedException)
        {
            return [];
        }
    }

    public async Task RespondPendingApprovalAsync(RemotePendingApproval approval, string optionId, CancellationToken cancellationToken = default)
    {
        try
        {
            var client = _connections.ClientOf(approval.Host.Id) ?? await _connections.ConnectAsync(approval.Host.Id).ConfigureAwait(false);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(CallTimeout);
            await client.RespondAsync(new AcpRespondMessage
            {
                ItemId = approval.ItemId,
                EntryId = approval.EntryId,
                OptionId = optionId,
            }, limit.Token).ConfigureAwait(false);
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    public async Task<RemoteUsageSummary> GetUsageSummaryAsync(RemoteHost host, bool forceRefresh = false, CancellationToken cancellationToken = default)
    {
        try
        {
            var client = _connections.ClientOf(host.Id) ?? await _connections.ConnectAsync(host.Id).ConfigureAwait(false);
            if (!client.SupportsUsageSummary) return RemoteUsageSummary.Empty;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(CallTimeout);
            var snapshot = await client.GetUsageSummaryAsync(forceRefresh, limit.Token).ConfigureAwait(false);
            return PlatformModelMapper.Map(snapshot);
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    public async Task<IReadOnlyList<RemoteSshHost>> ListSshHostsAsync(RemoteHost host, CancellationToken cancellationToken = default)
    {
        try
        {
            var client = _connections.ClientOf(host.Id) ?? await _connections.ConnectAsync(host.Id).ConfigureAwait(false);
            if (!client.SupportsSshTunnels) return [];
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(CallTimeout);
            var list = await client.ListSshHostsAsync(limit.Token).ConfigureAwait(false);
            return [.. list.Select(PlatformModelMapper.Map)];
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    public async Task<RemoteSshTestResult> TestSshHostAsync(RemoteHost host, string alias, CancellationToken cancellationToken = default)
    {
        try
        {
            var client = _connections.ClientOf(host.Id) ?? await _connections.ConnectAsync(host.Id).ConfigureAwait(false);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(20));
            var result = await client.TestSshHostAsync(alias, limit.Token).ConfigureAwait(false);
            return new RemoteSshTestResult(result.Outcome, result.Detail);
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    public async Task<IReadOnlyList<RemoteTunnel>> ListTunnelsAsync(RemoteHost host, CancellationToken cancellationToken = default)
    {
        try
        {
            var client = _connections.ClientOf(host.Id) ?? await _connections.ConnectAsync(host.Id).ConfigureAwait(false);
            if (!client.SupportsSshTunnels) return [];
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(CallTimeout);
            var list = await client.ListTunnelsAsync(limit.Token).ConfigureAwait(false);
            return [.. list.Select(PlatformModelMapper.Map)];
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    public async Task<RemoteTunnel> CreateTunnelAsync(RemoteHost host, CreateRemoteTunnelRequest request, CancellationToken cancellationToken = default)
    {
        try
        {
            var client = _connections.ClientOf(host.Id) ?? await _connections.ConnectAsync(host.Id).ConfigureAwait(false);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(CallTimeout);
            var created = await client.CreateTunnelAsync(new CreateTunnelMessage
            {
                SshHost = request.SshHost,
                ProjectId = request.ProjectId,
                Name = request.Name,
                Kind = request.IsRemote ? "remote" : "local",
                BindAddress = request.BindAddress,
                ListenPort = request.ListenPort,
                TargetHost = request.TargetHost,
                TargetPort = request.TargetPort,
                AutoStart = request.AutoStart,
                AutoReconnect = request.AutoReconnect,
                StartImmediately = request.StartImmediately,
            }, limit.Token).ConfigureAwait(false);
            return PlatformModelMapper.Map(created);
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    public async Task<RemoteTunnel> StartTunnelAsync(RemoteHost host, string projectId, string tunnelId, CancellationToken cancellationToken = default)
    {
        try
        {
            var client = _connections.ClientOf(host.Id) ?? await _connections.ConnectAsync(host.Id).ConfigureAwait(false);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(CallTimeout);
            return PlatformModelMapper.Map(await client.StartTunnelAsync(projectId, tunnelId, limit.Token).ConfigureAwait(false));
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    public async Task<RemoteTunnel> StopTunnelAsync(RemoteHost host, string projectId, string tunnelId, CancellationToken cancellationToken = default)
    {
        try
        {
            var client = _connections.ClientOf(host.Id) ?? await _connections.ConnectAsync(host.Id).ConfigureAwait(false);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(CallTimeout);
            return PlatformModelMapper.Map(await client.StopTunnelAsync(projectId, tunnelId, limit.Token).ConfigureAwait(false));
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    public async Task DeleteTunnelAsync(RemoteHost host, string projectId, string tunnelId, CancellationToken cancellationToken = default)
    {
        try
        {
            var client = _connections.ClientOf(host.Id) ?? await _connections.ConnectAsync(host.Id).ConfigureAwait(false);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(CallTimeout);
            await client.DeleteTunnelAsync(projectId, tunnelId, limit.Token).ConfigureAwait(false);
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    public async Task<RemoteHostSettings> GetHostSettingsAsync(RemoteHost host, CancellationToken cancellationToken = default)
    {
        try
        {
            var client = _connections.ClientOf(host.Id) ?? await _connections.ConnectAsync(host.Id).ConfigureAwait(false);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(CallTimeout);
            return PlatformModelMapper.Map(await client.GetHostSettingsAsync(limit.Token).ConfigureAwait(false));
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    public async Task<RemoteHostSettings> UpdateHostSettingsAsync(RemoteHost host, UpdateHostSettingsMessage update, CancellationToken cancellationToken = default)
    {
        try
        {
            var client = _connections.ClientOf(host.Id) ?? await _connections.ConnectAsync(host.Id).ConfigureAwait(false);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(CallTimeout);
            return PlatformModelMapper.Map(await client.UpdateHostSettingsAsync(update, limit.Token).ConfigureAwait(false));
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    public async Task<RemoteCleanupResult> RunWorkspaceCleanupAsync(RemoteHost host, CancellationToken cancellationToken = default)
    {
        try
        {
            var client = _connections.ClientOf(host.Id) ?? await _connections.ConnectAsync(host.Id).ConfigureAwait(false);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            var result = await client.RunWorkspaceCleanupAsync(limit.Token).ConfigureAwait(false);
            return new RemoteCleanupResult(result.RemovedCount, result.SkippedCount, result.Summary);
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
    }
}
