namespace Octopus.Remote.Protocol;

// ---- Global ACP Inbox Pending Approvals (acp/pendingApprovals) ----

/// <summary>All unresolved permission / plan-approval cards across live GUI conversations on this host.</summary>
public sealed class PendingApprovalListMessage
{
    public List<PendingApprovalMessage> Approvals { get; set; } = [];
}

/// <summary>One unresolved permission or plan approval card that a remote device can answer inline without opening the conversation.</summary>
public sealed class PendingApprovalMessage
{
    public string ItemId { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public string ProjectName { get; set; } = "";
    public string SessionTitle { get; set; } = "";
    public string? AgentId { get; set; }
    /// <summary>Stable timeline entry id accepted directly by <see cref="RemoteMethods.AcpRespond"/>.</summary>
    public string EntryId { get; set; } = "";
    /// <summary><c>"permission"</c> or <c>"plan"</c>.</summary>
    public string Kind { get; set; } = "permission";
    public string Title { get; set; } = "";
    public string? Detail { get; set; }
    public string? Warning { get; set; }
    public List<AcpOptionMessage> Options { get; set; } = [];
}

// ---- Multi-Agent Usage & Quota Summary (usage/summary) ----

public sealed class UsageSummaryRequestMessage
{
    /// <summary>When true, requests a best-effort live refresh before returning cached snapshots.</summary>
    public bool ForceRefresh { get; set; }
}

public sealed class HostUsageSummaryMessage
{
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public List<AgentUsageCardMessage> Agents { get; set; } = [];
    public List<AgentAccountSummaryMessage> Accounts { get; set; } = [];
}

public sealed class AgentUsageCardMessage
{
    public string AgentId { get; set; } = "";
    public string AgentName { get; set; } = "";
    public string? Account { get; set; }
    public string? Plan { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public bool IsStale { get; set; }
    public string? UnavailableReason { get; set; }
    public string? UnavailableHint { get; set; }
    public double? SessionCostUsd { get; set; }
    public double? ContextPercent { get; set; }
    public string? SessionModel { get; set; }
    public string? CreditsBalance { get; set; }
    public bool CreditsUnlimited { get; set; }
    public List<UsageWindowMessage> Windows { get; set; } = [];
}

public sealed class UsageWindowMessage
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public double UsedPercent { get; set; }
    public DateTimeOffset? ResetsAt { get; set; }
    public bool Reset { get; set; }
    public string? Tag { get; set; }
}

public sealed class AgentAccountSummaryMessage
{
    public string Id { get; set; } = "";
    public string AgentId { get; set; } = "";
    public string Label { get; set; } = "";
    public string? Identity { get; set; }
    public string? PlanTier { get; set; }
    public string Origin { get; set; } = "";
    public bool IsActive { get; set; }
}

// ---- SSH Hosts & Port-Forwarding Tunnels (ssh/*, tunnel/*) ----

public sealed class SshHostListMessage
{
    public List<SshHostMessage> Hosts { get; set; } = [];
}

public sealed class SshHostMessage
{
    public string Alias { get; set; } = "";
    public string? HostName { get; set; }
    public string? User { get; set; }
    public int? Port { get; set; }
    public string Protocol { get; set; } = "ssh";
    public bool Editable { get; set; }
}

public sealed class SshHostTestRequestMessage
{
    public string Alias { get; set; } = "";
}

public sealed class SshHostTestResultMessage
{
    /// <summary><c>"connected"</c>, <c>"authNeeded"</c>, <c>"moshMissing"</c>, or <c>"failed"</c>.</summary>
    public string Outcome { get; set; } = "failed";
    public string Detail { get; set; } = "";
}

public sealed class TunnelListMessage
{
    public List<TunnelItemMessage> Tunnels { get; set; } = [];
}

public sealed class TunnelItemMessage
{
    public string ProjectId { get; set; } = "";
    public string ProjectName { get; set; } = "";
    public string SshHost { get; set; } = "";
    public string TunnelId { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary><c>"local"</c> (-L) or <c>"remote"</c> (-R).</summary>
    public string Kind { get; set; } = "local";
    public string BindAddress { get; set; } = "127.0.0.1";
    public int ListenPort { get; set; }
    public string TargetHost { get; set; } = "localhost";
    public int TargetPort { get; set; }
    public bool AutoStart { get; set; }
    public bool AutoReconnect { get; set; } = true;
    /// <summary><c>"stopped"</c>, <c>"connecting"</c>, <c>"running"</c>, <c>"reconnecting"</c>, <c>"waiting"</c>, or <c>"failed"</c>.</summary>
    public string State { get; set; } = "stopped";
    public string? Failure { get; set; }
    public string? Detail { get; set; }
    public string? Warning { get; set; }
    public bool IsActive { get; set; }
    public List<string> RecentLog { get; set; } = [];
}

public sealed class CreateTunnelMessage
{
    public string SshHost { get; set; } = "";
    public string? ProjectId { get; set; }
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "local";
    public string BindAddress { get; set; } = "127.0.0.1";
    public int ListenPort { get; set; }
    public string TargetHost { get; set; } = "localhost";
    public int TargetPort { get; set; }
    public bool AutoStart { get; set; }
    public bool AutoReconnect { get; set; } = true;
    public bool StartImmediately { get; set; } = true;
}

public sealed class TunnelRefMessage
{
    public string ProjectId { get; set; } = "";
    public string TunnelId { get; set; } = "";
}

// ---- Remote Desktop Settings & Workspace Cleanup (host/settings/*, host/cleanup/*) ----

public sealed class HostSettingsSnapshotMessage
{
    // General & Appearance
    public string Theme { get; set; } = "system";
    public string Density { get; set; } = "compact";
    public string? Language { get; set; }
    public bool LaunchAtLogin { get; set; }
    public bool CloseToTray { get; set; }
    public string UpdateMode { get; set; } = "notify";
    public string UpdateChannel { get; set; } = "stable";

    // Terminal
    public double TerminalFontSize { get; set; } = 13;
    public int ScrollbackLines { get; set; } = 10000;
    public string? Shell { get; set; }
    public List<string> AvailableShells { get; set; } = [];
    public bool RestoreItemsOnStartup { get; set; }
    public bool ResumeAgentsOnRestart { get; set; }
    public bool ConfirmMultilinePaste { get; set; } = true;

    // Agents & Collaboration
    public string? DefaultAgentId { get; set; }
    public string DefaultSurface { get; set; } = "gui";
    public string DefaultPermission { get; set; } = "default";
    public bool UseSystemProxy { get; set; }
    public bool CollabEnabled { get; set; }
    public bool AllowRemoteHosts { get; set; }
    public List<HostAgentSettingMessage> Agents { get; set; } = [];

    // Model Providers
    public List<HostProviderSummaryMessage> Providers { get; set; } = [];

    // Workspace Cleanup
    public bool CleanupDeleteMerged { get; set; }
    public bool CleanupDeleteUnchanged { get; set; }
    public bool CleanupDeleteInactive { get; set; }
    public int CleanupInactiveDays { get; set; } = 14;
    public int CleanupCandidateCount { get; set; }
    public string? CleanupLastSummary { get; set; }

    // Plugins
    public List<HostPluginSummaryMessage> Plugins { get; set; } = [];
}

public sealed class HostAgentSettingMessage
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Installed { get; set; }
    public string? Version { get; set; }
    public bool Enabled { get; set; } = true;
    public string? DefaultModel { get; set; }
    public string? DefaultEffort { get; set; }
    public string? Surface { get; set; }
    public bool SupportsAcp { get; set; }
}

public sealed class HostProviderSummaryMessage
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Protocol { get; set; } = "";
    public string? BaseUrl { get; set; }
    public bool Enabled { get; set; } = true;
    public bool HasSecret { get; set; }
    public int ModelCount { get; set; }
    public bool AllowRemoteTunnel { get; set; }
}

public sealed class HostPluginSummaryMessage
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public string Source { get; set; } = "";
    public bool Enabled { get; set; }
    public string State { get; set; } = "";
    public string? LastError { get; set; }
}

public sealed class UpdateHostSettingsMessage
{
    public string? Theme { get; set; }
    public string? Density { get; set; }
    public bool? LaunchAtLogin { get; set; }
    public bool? CloseToTray { get; set; }
    public double? TerminalFontSize { get; set; }
    public bool? RestoreItemsOnStartup { get; set; }
    public bool? ResumeAgentsOnRestart { get; set; }
    public bool? ConfirmMultilinePaste { get; set; }
    public string? DefaultAgentId { get; set; }
    public string? DefaultSurface { get; set; }
    public string? DefaultPermission { get; set; }
    public bool? UseSystemProxy { get; set; }
    public bool? CollabEnabled { get; set; }
    public bool? AllowRemoteHosts { get; set; }
    public bool? CleanupDeleteMerged { get; set; }
    public bool? CleanupDeleteUnchanged { get; set; }
    public bool? CleanupDeleteInactive { get; set; }
    public int? CleanupInactiveDays { get; set; }

    // Optional targeted toggles
    public string? ToggleAgentId { get; set; }
    public bool? ToggleAgentEnabled { get; set; }
    public string? ToggleProviderId { get; set; }
    public bool? ToggleProviderEnabled { get; set; }
    public string? TogglePluginId { get; set; }
    public bool? TogglePluginEnabled { get; set; }
}

public sealed class CleanupRunResultMessage
{
    public int RemovedCount { get; set; }
    public int SkippedCount { get; set; }
    public string Summary { get; set; } = "";
}
