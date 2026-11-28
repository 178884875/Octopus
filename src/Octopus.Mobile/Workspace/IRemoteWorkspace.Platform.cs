using Octopus.Remote.Protocol;

namespace Octopus.Mobile.Workspace;

public partial interface IRemoteWorkspace
{
    // ---- Global ACP Inbox Quick-Approvals ----
    bool SupportsAcpInbox(RemoteHost host) => false;
    Task<IReadOnlyList<RemotePendingApproval>> ListPendingApprovalsAsync(RemoteHost host, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<RemotePendingApproval>>([]);
    Task RespondPendingApprovalAsync(RemotePendingApproval approval, string optionId, CancellationToken cancellationToken = default) =>
        throw new IOException("Inline approvals are not supported by this host.");

    // ---- Multi-Agent Usage & Accounts ----
    bool SupportsUsageSummary(RemoteHost host) => false;
    Task<RemoteUsageSummary> GetUsageSummaryAsync(RemoteHost host, bool forceRefresh = false, CancellationToken cancellationToken = default) =>
        Task.FromResult(RemoteUsageSummary.Empty);

    // ---- SSH Hosts & Port-Forwarding Tunnels ----
    bool SupportsSshTunnels(RemoteHost host) => false;
    Task<IReadOnlyList<RemoteSshHost>> ListSshHostsAsync(RemoteHost host, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<RemoteSshHost>>([]);
    Task<RemoteSshTestResult> TestSshHostAsync(RemoteHost host, string alias, CancellationToken cancellationToken = default) =>
        throw new IOException("SSH host testing is not supported by this host.");
    Task<IReadOnlyList<RemoteTunnel>> ListTunnelsAsync(RemoteHost host, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<RemoteTunnel>>([]);
    Task<RemoteTunnel> CreateTunnelAsync(RemoteHost host, CreateRemoteTunnelRequest request, CancellationToken cancellationToken = default) =>
        throw new IOException("SSH tunnels are not supported by this host.");
    Task<RemoteTunnel> StartTunnelAsync(RemoteHost host, string projectId, string tunnelId, CancellationToken cancellationToken = default) =>
        throw new IOException("SSH tunnels are not supported by this host.");
    Task<RemoteTunnel> StopTunnelAsync(RemoteHost host, string projectId, string tunnelId, CancellationToken cancellationToken = default) =>
        throw new IOException("SSH tunnels are not supported by this host.");
    Task DeleteTunnelAsync(RemoteHost host, string projectId, string tunnelId, CancellationToken cancellationToken = default) =>
        throw new IOException("SSH tunnels are not supported by this host.");

    // ---- Remote Desktop Settings & Workspace Cleanup ----
    bool SupportsHostSettings(RemoteHost host) => false;
    Task<RemoteHostSettings> GetHostSettingsAsync(RemoteHost host, CancellationToken cancellationToken = default) =>
        throw new IOException("Remote host settings are not supported by this host.");
    Task<RemoteHostSettings> UpdateHostSettingsAsync(RemoteHost host, UpdateHostSettingsMessage update, CancellationToken cancellationToken = default) =>
        throw new IOException("Remote host settings are not supported by this host.");
    Task<RemoteCleanupResult> RunWorkspaceCleanupAsync(RemoteHost host, CancellationToken cancellationToken = default) =>
        throw new IOException("Workspace cleanup is not supported by this host.");
}
