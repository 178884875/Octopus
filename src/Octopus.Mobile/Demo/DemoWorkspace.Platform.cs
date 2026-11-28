using Octopus.Mobile.Workspace;
using Octopus.Remote.Protocol;

namespace Octopus.Mobile.Demo;

// Rich realistic Demo data for Mobile 2.0 preview & automated tests: inline ACP approvals, multi-agent usage,
// SSH hosts & port-forwarding tunnels, and remote Desktop settings.
public sealed partial class DemoWorkspace
{
    private readonly List<RemotePendingApproval> _demoPendingApprovals = [];
    private readonly Dictionary<string, List<RemoteTunnel>> _demoTunnels = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<RemoteSshHost>> _demoSshHosts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RemoteHostSettings> _demoHostSettings = new(StringComparer.Ordinal);
    private bool _platformSeeded;

    private void EnsureDemoPlatformSeeded()
    {
        if (_platformSeeded) return;
        _platformSeeded = true;
        var mac = Hosts.FirstOrDefault(h => h.Id == "mac");
        if (mac is null) return;

        var firstProject = mac.Projects.FirstOrDefault();
        var waitingSession = firstProject?.Sessions.FirstOrDefault(s => s.Activity == SessionActivity.Waiting);
        if (firstProject is not null && waitingSession is not null)
        {
            _demoPendingApprovals.Add(new RemotePendingApproval(
                mac,
                waitingSession.Id,
                firstProject.Id,
                firstProject.Name,
                waitingSession.Title,
                waitingSession.AgentId,
                "demo-perm-1",
                "permission",
                "允许运行测试命令？",
                "dotnet test tests/Octopus.Remote.Tests/Octopus.Remote.Tests.csproj",
                null,
                [
                    new RemoteApprovalOption("allow_once", "允许一次", "allow_once"),
                    new RemoteApprovalOption("allow_always", "始终允许", "allow_always"),
                    new RemoteApprovalOption("reject_once", "拒绝", "reject_once"),
                ]));
        }

        _demoSshHosts[mac.Id] =
        [
            new RemoteSshHost("gpu-prod", "43.134.216.115", "ubuntu", 22, "ssh", Editable: true),
            new RemoteSshHost("staging-db", "10.0.8.24", "deploy", 2222, "mosh", Editable: true),
        ];

        _demoTunnels[mac.Id] =
        [
            new RemoteTunnel(
                "ssh-gpu",
                "gpu-prod",
                "gpu-prod",
                "tun-api",
                "Dev API Gateway",
                "local",
                "127.0.0.1",
                8080,
                "localhost",
                8080,
                AutoStart: true,
                AutoReconnect: true,
                State: "running",
                Failure: null,
                Detail: null,
                Warning: null,
                IsActive: true,
                RecentLog: ["debug1: Local forwarding listening on 127.0.0.1 port 8080.", "Authenticated to 43.134.216.115:22."]),
            new RemoteTunnel(
                "ssh-db",
                "staging-db",
                "staging-db",
                "tun-pg",
                "PostgreSQL Staging",
                "local",
                "127.0.0.1",
                15432,
                "127.0.0.1",
                5432,
                AutoStart: false,
                AutoReconnect: true,
                State: "stopped",
                Failure: null,
                Detail: null,
                Warning: null,
                IsActive: false,
                RecentLog: []),
        ];

        _demoHostSettings[mac.Id] = new RemoteHostSettings(
            Theme: "dark",
            Density: "compact",
            Language: "zh-CN",
            LaunchAtLogin: true,
            CloseToTray: true,
            UpdateMode: "auto",
            UpdateChannel: "stable",
            TerminalFontSize: 13,
            ScrollbackLines: 10_000,
            Shell: "zsh",
            AvailableShells: ["zsh", "bash", "fish"],
            RestoreItemsOnStartup: true,
            ResumeAgentsOnRestart: true,
            ConfirmMultilinePaste: true,
            DefaultAgentId: "claude",
            DefaultSurface: "gui",
            DefaultPermission: "default",
            UseSystemProxy: true,
            CollabEnabled: true,
            AllowRemoteHosts: true,
            Agents:
            [
                new RemoteHostAgentSetting("claude", "Claude Code", Installed: true, Version: "2.1.4", Enabled: true, DefaultModel: "Sonnet 5.5", DefaultEffort: "高", Surface: "gui", SupportsAcp: true),
                new RemoteHostAgentSetting("codex", "Codex CLI", Installed: true, Version: "0.42.0", Enabled: true, DefaultModel: "GPT-6", DefaultEffort: "中", Surface: "gui", SupportsAcp: true),
                new RemoteHostAgentSetting("gemini", "Gemini CLI", Installed: false, Version: null, Enabled: false, DefaultModel: null, DefaultEffort: null, Surface: "terminal", SupportsAcp: true),
            ],
            Providers:
            [
                new RemoteHostProviderSummary("prov-anthropic", "Anthropic Official", "Anthropic", "https://api.anthropic.com", Enabled: true, HasSecret: true, ModelCount: 4, AllowRemoteTunnel: true),
                new RemoteHostProviderSummary("prov-openrouter", "OpenRouter Relay", "OpenAIChat", "https://openrouter.ai/api/v1", Enabled: true, HasSecret: true, ModelCount: 18, AllowRemoteTunnel: false),
            ],
            CleanupDeleteMerged: true,
            CleanupDeleteUnchanged: true,
            CleanupDeleteInactive: false,
            CleanupInactiveDays: 30,
            CleanupCandidateCount: 2,
            CleanupLastSummary: "18:30 · -1 / 4",
            Plugins:
            [
                new RemoteHostPluginSummary("octopus.agent-usage", "Agent Usage & Quota", "1.4.0", "builtin", Enabled: true, State: "running", LastError: null),
                new RemoteHostPluginSummary("octopus.git-graph", "Git Graph Visualizer", "0.9.2", "file", Enabled: false, State: "inactive", LastError: null),
            ]);
    }

    public bool SupportsAcpInbox(RemoteHost host) => host.IsOnline && host.IsPaired;
    public bool SupportsUsageSummary(RemoteHost host) => host.IsOnline && host.IsPaired;
    public bool SupportsSshTunnels(RemoteHost host) => host.IsOnline && host.IsPaired;
    public bool SupportsHostSettings(RemoteHost host) => host.IsOnline && host.IsPaired;

    public Task<IReadOnlyList<RemotePendingApproval>> ListPendingApprovalsAsync(RemoteHost host, CancellationToken cancellationToken = default)
    {
        EnsureDemoPlatformSeeded();
        return Task.FromResult<IReadOnlyList<RemotePendingApproval>>(_demoPendingApprovals.Where(a => a.Host.Id == host.Id).ToList());
    }

    public Task RespondPendingApprovalAsync(RemotePendingApproval approval, string optionId, CancellationToken cancellationToken = default)
    {
        EnsureDemoPlatformSeeded();
        _demoPendingApprovals.RemoveAll(a => a.Host.Id == approval.Host.Id && a.ItemId == approval.ItemId && a.EntryId == approval.EntryId);
        var session = approval.Host.Projects.SelectMany(p => p.Sessions).FirstOrDefault(s => s.Id == approval.ItemId);
        if (session is not null)
        {
            session.Activity = string.Equals(optionId, "reject_once", StringComparison.OrdinalIgnoreCase)
                ? SessionActivity.Idle
                : SessionActivity.Working;
            session.Preview = string.Equals(optionId, "reject_once", StringComparison.OrdinalIgnoreCase)
                ? "已拒绝命令执行"
                : "正在运行 dotnet test…";
        }
        return Task.CompletedTask;
    }

    public Task<RemoteUsageSummary> GetUsageSummaryAsync(RemoteHost host, bool forceRefresh = false, CancellationToken cancellationToken = default)
    {
        EnsureDemoPlatformSeeded();
        var now = DateTimeOffset.Now;
        var summary = new RemoteUsageSummary(
            now,
            [
                new RemoteAgentUsageCard(
                    "claude",
                    "Claude Code",
                    "demo@octoterm.si",
                    "Max 20×",
                    now.AddMinutes(-2),
                    IsStale: false,
                    UnavailableReason: null,
                    UnavailableHint: null,
                    SessionCostUsd: 1.42,
                    ContextPercent: 38,
                    SessionModel: "Sonnet 5.5",
                    CreditsBalance: null,
                    CreditsUnlimited: false,
                    Windows:
                    [
                        new RemoteUsageWindow("5h", "5 小时窗口", 46, now.AddHours(2).AddMinutes(18), Reset: false, Tag: "Sonnet"),
                        new RemoteUsageWindow("7d", "7 天总量", 74, now.AddDays(3), Reset: false, Tag: "All"),
                    ]),
                new RemoteAgentUsageCard(
                    "codex",
                    "Codex CLI",
                    "demo@octoterm.si",
                    "Pro",
                    now.AddMinutes(-4),
                    IsStale: false,
                    UnavailableReason: null,
                    UnavailableHint: null,
                    SessionCostUsd: 0.65,
                    ContextPercent: 21,
                    SessionModel: "GPT-6",
                    CreditsBalance: "$42.50",
                    CreditsUnlimited: false,
                    Windows:
                    [
                        new RemoteUsageWindow("5h", "5 小时窗口", 28, now.AddHours(3), Reset: false, Tag: "Primary"),
                        new RemoteUsageWindow("7d", "周限额", 91, now.AddDays(1), Reset: false, Tag: "High"),
                    ]),
            ],
            [
                new RemoteAgentAccountSummary("acc-claude-1", "claude", "主账号 (Max)", "demo@octoterm.si", "Max 20×", "default", IsActive: true),
                new RemoteAgentAccountSummary("acc-claude-2", "claude", "备用团队账号", "team@octoterm.si", "Team", "managed", IsActive: false),
                new RemoteAgentAccountSummary("acc-codex-1", "codex", "Codex Pro", "demo@octoterm.si", "Pro", "default", IsActive: true),
            ]);
        return Task.FromResult(summary);
    }

    public Task<IReadOnlyList<RemoteSshHost>> ListSshHostsAsync(RemoteHost host, CancellationToken cancellationToken = default)
    {
        EnsureDemoPlatformSeeded();
        return Task.FromResult<IReadOnlyList<RemoteSshHost>>(_demoSshHosts.GetValueOrDefault(host.Id, []));
    }

    public Task<RemoteSshTestResult> TestSshHostAsync(RemoteHost host, string alias, CancellationToken cancellationToken = default) =>
        Task.FromResult(new RemoteSshTestResult("connected", $"SSH handshake ok ({alias}, 28 ms)"));

    public Task<IReadOnlyList<RemoteTunnel>> ListTunnelsAsync(RemoteHost host, CancellationToken cancellationToken = default)
    {
        EnsureDemoPlatformSeeded();
        return Task.FromResult<IReadOnlyList<RemoteTunnel>>(_demoTunnels.GetValueOrDefault(host.Id, []).ToList());
    }

    public Task<RemoteTunnel> CreateTunnelAsync(RemoteHost host, CreateRemoteTunnelRequest request, CancellationToken cancellationToken = default)
    {
        EnsureDemoPlatformSeeded();
        if (!_demoTunnels.TryGetValue(host.Id, out var list)) _demoTunnels[host.Id] = list = [];
        var created = new RemoteTunnel(
            request.ProjectId ?? $"ssh-{request.SshHost}",
            request.SshHost,
            request.SshHost,
            $"tun-{++_nextId}",
            string.IsNullOrWhiteSpace(request.Name) ? $"{request.ListenPort} -> {request.TargetHost}:{request.TargetPort}" : request.Name.Trim(),
            request.IsRemote ? "remote" : "local",
            string.IsNullOrWhiteSpace(request.BindAddress) ? "127.0.0.1" : request.BindAddress.Trim(),
            request.ListenPort,
            string.IsNullOrWhiteSpace(request.TargetHost) ? "localhost" : request.TargetHost.Trim(),
            request.TargetPort,
            request.AutoStart,
            request.AutoReconnect,
            request.StartImmediately ? "running" : "stopped",
            null,
            null,
            null,
            request.StartImmediately,
            request.StartImmediately ? [$"Forwarding {request.BindAddress}:{request.ListenPort} -> {request.TargetHost}:{request.TargetPort}"] : []);
        list.Add(created);
        return Task.FromResult(created);
    }

    public Task<RemoteTunnel> StartTunnelAsync(RemoteHost host, string projectId, string tunnelId, CancellationToken cancellationToken = default)
    {
        EnsureDemoPlatformSeeded();
        var list = _demoTunnels.GetValueOrDefault(host.Id) ?? throw new IOException("Tunnel not found.");
        var idx = list.FindIndex(t => t.ProjectId == projectId && t.TunnelId == tunnelId);
        if (idx < 0) throw new IOException("Tunnel not found.");
        var updated = list[idx] with
        {
            State = "running",
            IsActive = true,
            RecentLog = [.. list[idx].RecentLog, $"[{DateTime.Now:HH:mm:ss}] Forwarding established."],
        };
        list[idx] = updated;
        return Task.FromResult(updated);
    }

    public Task<RemoteTunnel> StopTunnelAsync(RemoteHost host, string projectId, string tunnelId, CancellationToken cancellationToken = default)
    {
        EnsureDemoPlatformSeeded();
        var list = _demoTunnels.GetValueOrDefault(host.Id) ?? throw new IOException("Tunnel not found.");
        var idx = list.FindIndex(t => t.ProjectId == projectId && t.TunnelId == tunnelId);
        if (idx < 0) throw new IOException("Tunnel not found.");
        var updated = list[idx] with
        {
            State = "stopped",
            IsActive = false,
            RecentLog = [.. list[idx].RecentLog, $"[{DateTime.Now:HH:mm:ss}] Tunnel stopped."],
        };
        list[idx] = updated;
        return Task.FromResult(updated);
    }

    public Task DeleteTunnelAsync(RemoteHost host, string projectId, string tunnelId, CancellationToken cancellationToken = default)
    {
        EnsureDemoPlatformSeeded();
        if (_demoTunnels.TryGetValue(host.Id, out var list))
        {
            list.RemoveAll(t => t.ProjectId == projectId && t.TunnelId == tunnelId);
        }
        return Task.CompletedTask;
    }

    public Task<RemoteHostSettings> GetHostSettingsAsync(RemoteHost host, CancellationToken cancellationToken = default)
    {
        EnsureDemoPlatformSeeded();
        return Task.FromResult(_demoHostSettings.GetValueOrDefault(host.Id) ?? _demoHostSettings.Values.First());
    }

    public Task<RemoteHostSettings> UpdateHostSettingsAsync(RemoteHost host, UpdateHostSettingsMessage update, CancellationToken cancellationToken = default)
    {
        EnsureDemoPlatformSeeded();
        var current = _demoHostSettings.GetValueOrDefault(host.Id) ?? _demoHostSettings.Values.First();
        var agents = current.Agents.Select(a =>
            a.Id == update.ToggleAgentId && update.ToggleAgentEnabled is { } enabled ? a with { Enabled = enabled } : a).ToList();
        var providers = current.Providers.Select(p =>
            p.Id == update.ToggleProviderId && update.ToggleProviderEnabled is { } enabled ? p with { Enabled = enabled } : p).ToList();
        var plugins = current.Plugins.Select(pl =>
            pl.Id == update.TogglePluginId && update.TogglePluginEnabled is { } enabled
                ? pl with { Enabled = enabled, State = enabled ? "running" : "inactive" }
                : pl).ToList();

        var next = current with
        {
            Theme = update.Theme ?? current.Theme,
            Density = update.Density ?? current.Density,
            LaunchAtLogin = update.LaunchAtLogin ?? current.LaunchAtLogin,
            CloseToTray = update.CloseToTray ?? current.CloseToTray,
            TerminalFontSize = update.TerminalFontSize ?? current.TerminalFontSize,
            RestoreItemsOnStartup = update.RestoreItemsOnStartup ?? current.RestoreItemsOnStartup,
            ResumeAgentsOnRestart = update.ResumeAgentsOnRestart ?? current.ResumeAgentsOnRestart,
            ConfirmMultilinePaste = update.ConfirmMultilinePaste ?? current.ConfirmMultilinePaste,
            DefaultAgentId = update.DefaultAgentId ?? current.DefaultAgentId,
            DefaultSurface = update.DefaultSurface ?? current.DefaultSurface,
            DefaultPermission = update.DefaultPermission ?? current.DefaultPermission,
            UseSystemProxy = update.UseSystemProxy ?? current.UseSystemProxy,
            CollabEnabled = update.CollabEnabled ?? current.CollabEnabled,
            AllowRemoteHosts = update.AllowRemoteHosts ?? current.AllowRemoteHosts,
            CleanupDeleteMerged = update.CleanupDeleteMerged ?? current.CleanupDeleteMerged,
            CleanupDeleteUnchanged = update.CleanupDeleteUnchanged ?? current.CleanupDeleteUnchanged,
            CleanupDeleteInactive = update.CleanupDeleteInactive ?? current.CleanupDeleteInactive,
            CleanupInactiveDays = update.CleanupInactiveDays ?? current.CleanupInactiveDays,
            Agents = agents,
            Providers = providers,
            Plugins = plugins,
        };
        _demoHostSettings[host.Id] = next;
        return Task.FromResult(next);
    }

    public Task<RemoteCleanupResult> RunWorkspaceCleanupAsync(RemoteHost host, CancellationToken cancellationToken = default)
    {
        EnsureDemoPlatformSeeded();
        if (_demoHostSettings.TryGetValue(host.Id, out var current))
        {
            _demoHostSettings[host.Id] = current with
            {
                CleanupCandidateCount = 0,
                CleanupLastSummary = $"{DateTime.Now:HH:mm} · -{current.CleanupCandidateCount} / {current.CleanupCandidateCount}",
            };
        }
        return Task.FromResult(new RemoteCleanupResult(2, 0, "Removed 2 merged worktrees, skipped 0."));
    }
}
