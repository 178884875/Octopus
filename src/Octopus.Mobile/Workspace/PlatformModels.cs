using Octopus.Remote.Protocol;

namespace Octopus.Mobile.Workspace;

/// <summary>An unresolved ACP permission or plan approval card surfaced directly in the mobile Activity inbox.</summary>
public sealed record RemotePendingApproval(
    RemoteHost Host,
    string ItemId,
    string ProjectId,
    string ProjectName,
    string SessionTitle,
    string? AgentId,
    string EntryId,
    string Kind,
    string Title,
    string? Detail,
    string? Warning,
    IReadOnlyList<RemoteApprovalOption> Options);

public sealed record RemoteApprovalOption(string Id, string Label, string? Kind)
{
    public bool IsAllow => string.Equals(Kind, "allow_once", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Kind, "allow_always", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Kind, "allow", StringComparison.OrdinalIgnoreCase);

    public bool IsReject => string.Equals(Kind, "reject_once", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Kind, "reject_always", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Kind, "reject", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Multi-agent usage &amp; quota snapshot fetched from a Desktop host.</summary>
public sealed record RemoteUsageSummary(
    DateTimeOffset UpdatedAt,
    IReadOnlyList<RemoteAgentUsageCard> Agents,
    IReadOnlyList<RemoteAgentAccountSummary> Accounts)
{
    public static RemoteUsageSummary Empty { get; } = new(DateTimeOffset.Now, [], []);
}

public sealed record RemoteAgentUsageCard(
    string AgentId,
    string AgentName,
    string? Account,
    string? Plan,
    DateTimeOffset UpdatedAt,
    bool IsStale,
    string? UnavailableReason,
    string? UnavailableHint,
    double? SessionCostUsd,
    double? ContextPercent,
    string? SessionModel,
    string? CreditsBalance,
    bool CreditsUnlimited,
    IReadOnlyList<RemoteUsageWindow> Windows);

public sealed record RemoteUsageWindow(
    string Id,
    string Label,
    double UsedPercent,
    DateTimeOffset? ResetsAt,
    bool Reset,
    string? Tag);

public sealed record RemoteAgentAccountSummary(
    string Id,
    string AgentId,
    string Label,
    string? Identity,
    string? PlanTier,
    string Origin,
    bool IsActive);

/// <summary>One configured SSH host alias from a Desktop host's <c>~/.ssh/config</c>.</summary>
public sealed record RemoteSshHost(
    string Alias,
    string? HostName,
    string? User,
    int? Port,
    string Protocol,
    bool Editable);

public sealed record RemoteSshTestResult(string Outcome, string Detail)
{
    public bool IsConnected => string.Equals(Outcome, "connected", StringComparison.OrdinalIgnoreCase);
}

/// <summary>One SSH port-forwarding tunnel on a Desktop host.</summary>
public sealed record RemoteTunnel(
    string ProjectId,
    string ProjectName,
    string SshHost,
    string TunnelId,
    string Name,
    string Kind,
    string BindAddress,
    int ListenPort,
    string TargetHost,
    int TargetPort,
    bool AutoStart,
    bool AutoReconnect,
    string State,
    string? Failure,
    string? Detail,
    string? Warning,
    bool IsActive,
    IReadOnlyList<string> RecentLog)
{
    public bool IsRemote => string.Equals(Kind, "remote", StringComparison.OrdinalIgnoreCase);
    public string EndpointSummary => IsRemote
        ? $"-R {BindAddress}:{ListenPort} → {TargetHost}:{TargetPort}"
        : $"-L {BindAddress}:{ListenPort} → {TargetHost}:{TargetPort}";
}

public sealed record CreateRemoteTunnelRequest(
    string SshHost,
    string Name,
    bool IsRemote,
    string BindAddress,
    int ListenPort,
    string TargetHost,
    int TargetPort,
    bool AutoStart = false,
    bool AutoReconnect = true,
    bool StartImmediately = true,
    string? ProjectId = null);

/// <summary>Remote Desktop settings snapshot managed from mobile.</summary>
public sealed record RemoteHostSettings(
    string Theme,
    string Density,
    string? Language,
    bool LaunchAtLogin,
    bool CloseToTray,
    string UpdateMode,
    string UpdateChannel,
    double TerminalFontSize,
    int ScrollbackLines,
    string? Shell,
    IReadOnlyList<string> AvailableShells,
    bool RestoreItemsOnStartup,
    bool ResumeAgentsOnRestart,
    bool ConfirmMultilinePaste,
    string? DefaultAgentId,
    string DefaultSurface,
    string DefaultPermission,
    bool UseSystemProxy,
    bool CollabEnabled,
    bool AllowRemoteHosts,
    IReadOnlyList<RemoteHostAgentSetting> Agents,
    IReadOnlyList<RemoteHostProviderSummary> Providers,
    bool CleanupDeleteMerged,
    bool CleanupDeleteUnchanged,
    bool CleanupDeleteInactive,
    int CleanupInactiveDays,
    int CleanupCandidateCount,
    string? CleanupLastSummary,
    IReadOnlyList<RemoteHostPluginSummary> Plugins);

public sealed record RemoteHostAgentSetting(
    string Id,
    string Name,
    bool Installed,
    string? Version,
    bool Enabled,
    string? DefaultModel,
    string? DefaultEffort,
    string? Surface,
    bool SupportsAcp);

public sealed record RemoteHostProviderSummary(
    string Id,
    string Name,
    string Protocol,
    string? BaseUrl,
    bool Enabled,
    bool HasSecret,
    int ModelCount,
    bool AllowRemoteTunnel);

public sealed record RemoteHostPluginSummary(
    string Id,
    string Name,
    string Version,
    string Source,
    bool Enabled,
    string State,
    string? LastError);

public sealed record RemoteCleanupResult(int RemovedCount, int SkippedCount, string Summary);

/// <summary>Mapping helpers between wire DTOs and mobile workspace models.</summary>
internal static class PlatformModelMapper
{
    public static RemotePendingApproval Map(RemoteHost host, PendingApprovalMessage m) => new(
        host,
        m.ItemId,
        m.ProjectId,
        m.ProjectName,
        m.SessionTitle,
        m.AgentId,
        m.EntryId,
        m.Kind,
        m.Title,
        m.Detail,
        m.Warning,
        [.. m.Options.Select(o => new RemoteApprovalOption(o.Id, o.Label, o.Detail))]);

    public static RemoteUsageSummary Map(HostUsageSummaryMessage m) => new(
        m.UpdatedAt,
        [.. m.Agents.Select(a => new RemoteAgentUsageCard(
            a.AgentId,
            a.AgentName,
            a.Account,
            a.Plan,
            a.UpdatedAt,
            a.IsStale,
            a.UnavailableReason,
            a.UnavailableHint,
            a.SessionCostUsd,
            a.ContextPercent,
            a.SessionModel,
            a.CreditsBalance,
            a.CreditsUnlimited,
            [.. a.Windows.Select(w => new RemoteUsageWindow(w.Id, w.Label, w.UsedPercent, w.ResetsAt, w.Reset, w.Tag))]))],
        [.. m.Accounts.Select(ac => new RemoteAgentAccountSummary(ac.Id, ac.AgentId, ac.Label, ac.Identity, ac.PlanTier, ac.Origin, ac.IsActive))]);

    public static RemoteSshHost Map(SshHostMessage m) => new(m.Alias, m.HostName, m.User, m.Port, m.Protocol, m.Editable);

    public static RemoteTunnel Map(TunnelItemMessage m) => new(
        m.ProjectId,
        m.ProjectName,
        m.SshHost,
        m.TunnelId,
        m.Name,
        m.Kind,
        m.BindAddress,
        m.ListenPort,
        m.TargetHost,
        m.TargetPort,
        m.AutoStart,
        m.AutoReconnect,
        m.State,
        m.Failure,
        m.Detail,
        m.Warning,
        m.IsActive,
        [.. m.RecentLog]);

    public static RemoteHostSettings Map(HostSettingsSnapshotMessage m) => new(
        m.Theme,
        m.Density,
        m.Language,
        m.LaunchAtLogin,
        m.CloseToTray,
        m.UpdateMode,
        m.UpdateChannel,
        m.TerminalFontSize,
        m.ScrollbackLines,
        m.Shell,
        [.. m.AvailableShells],
        m.RestoreItemsOnStartup,
        m.ResumeAgentsOnRestart,
        m.ConfirmMultilinePaste,
        m.DefaultAgentId,
        m.DefaultSurface,
        m.DefaultPermission,
        m.UseSystemProxy,
        m.CollabEnabled,
        m.AllowRemoteHosts,
        [.. m.Agents.Select(a => new RemoteHostAgentSetting(a.Id, a.Name, a.Installed, a.Version, a.Enabled, a.DefaultModel, a.DefaultEffort, a.Surface, a.SupportsAcp))],
        [.. m.Providers.Select(p => new RemoteHostProviderSummary(p.Id, p.Name, p.Protocol, p.BaseUrl, p.Enabled, p.HasSecret, p.ModelCount, p.AllowRemoteTunnel))],
        m.CleanupDeleteMerged,
        m.CleanupDeleteUnchanged,
        m.CleanupDeleteInactive,
        m.CleanupInactiveDays,
        m.CleanupCandidateCount,
        m.CleanupLastSummary,
        [.. m.Plugins.Select(pl => new RemoteHostPluginSummary(pl.Id, pl.Name, pl.Version, pl.Source, pl.Enabled, pl.State, pl.LastError))]);
}
