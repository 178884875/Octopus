using System.Text.Json.Nodes;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Core.Settings;
using Octopus.Plugins.Catalog;
using Octopus.Remote.Protocol;
using Octopus.Ssh;

namespace Octopus.App.Remote;

// Remote Mobile 2.0 platform parity handlers: global ACP inbox approvals, multi-agent usage & accounts,
// SSH hosts & port-forwarding tunnels, and remote Desktop settings & workspace cleanup.
public sealed partial class HostWorkspace
{
    public Task<IReadOnlyList<PendingApprovalMessage>> ListPendingApprovalsAsync() => OnUi<IReadOnlyList<PendingApprovalMessage>>(() =>
        _conversations.ListPendingApprovals(_projects.Projects.Where(ProjectLocation.IsOnThisComputer).ToList()));

    public async Task<HostUsageSummaryMessage> GetUsageSummaryAsync(UsageSummaryRequestMessage request, CancellationToken cancellationToken = default)
    {
        if (request.ForceRefresh && _pluginManager is not null)
        {
            try
            {
                await _pluginManager.ExecuteCommandAsync("octopus.agent-usage.refresh", null, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Best-effort refresh: still return the latest cached usage snapshots below.
            }
        }

        return await OnUi(() =>
        {
            var now = DateTimeOffset.Now;
            var summary = new HostUsageSummaryMessage { UpdatedAt = now };

            if (_usage is not null)
            {
                foreach (var state in _usage.All)
                {
                    var def = _catalog.Find(state.AgentId);
                    var card = new AgentUsageCardMessage
                    {
                        AgentId = state.AgentId,
                        AgentName = def?.Name ?? state.AgentId,
                        Account = state.Account ?? Str(state.Snapshot["account"]),
                        Plan = Str(state.Snapshot["plan"]),
                        UpdatedAt = state.UpdatedAt,
                        IsStale = state.IsStale(now),
                    };

                    if (state.Snapshot["unavailable"] is JsonObject unavailable)
                    {
                        card.UnavailableReason = Str(unavailable["reason"]);
                        card.UnavailableHint = Str(unavailable["hint"]);
                    }
                    if (state.Snapshot["session"] is JsonObject sessionObj)
                    {
                        card.SessionCostUsd = Num(sessionObj["costUsd"]);
                        card.ContextPercent = Num(sessionObj["contextPercent"]);
                        card.SessionModel = Str(sessionObj["model"]);
                    }
                    if (state.Snapshot["credits"] is JsonObject creditsObj)
                    {
                        card.CreditsBalance = creditsObj["balance"]?.ToString();
                        card.CreditsUnlimited = Bool(creditsObj["unlimited"]);
                    }
                    if (state.Snapshot["windows"] is JsonArray windows)
                    {
                        foreach (var item in windows)
                        {
                            if (item is not JsonObject win) continue;
                            card.Windows.Add(new UsageWindowMessage
                            {
                                Id = Str(win["id"]) ?? "",
                                Label = Str(win["label"]) ?? Str(win["id"]) ?? "",
                                UsedPercent = Num(win["usedPercent"]) ?? 0,
                                ResetsAt = DateOf(win["resetsAt"]),
                                Reset = Bool(win["reset"]),
                                Tag = Str(win["tag"]),
                            });
                        }
                    }

                    summary.Agents.Add(card);
                }
            }

            if (_accounts is not null)
            {
                foreach (var def in _catalog.Definitions)
                {
                    var activeId = _accounts.GetActiveGlobalAccountId(def.Id);
                    foreach (var account in _accounts.GetAccounts(def))
                    {
                        summary.Accounts.Add(new AgentAccountSummaryMessage
                        {
                            Id = account.Id,
                            AgentId = account.AgentId,
                            Label = account.Label,
                            Identity = account.Identity,
                            PlanTier = account.PlanTier,
                            Origin = account.Origin.ToString().ToLowerInvariant(),
                            IsActive = string.Equals(account.Id, activeId, StringComparison.Ordinal),
                        });
                    }
                }
            }

            return summary;
        }).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<SshHostMessage>> ListSshHostsAsync() => OnUi<IReadOnlyList<SshHostMessage>>(() =>
    {
        if (_sshHosts is null) return [];
        return
        [
            .. _sshHosts.Current.Hosts.Select(h => new SshHostMessage
            {
                Alias = h.Alias,
                HostName = h.HostName,
                User = h.User,
                Port = h.Port,
                Protocol = h.Protocol.ToString().ToLowerInvariant(),
                Editable = h.Editable,
            }),
        ];
    });

    public async Task<SshHostTestResultMessage> TestSshHostAsync(string alias, CancellationToken cancellationToken = default)
    {
        if (_sshHosts is null || _sshTester is null)
        {
            throw new RemoteException(RemoteProtocol.MethodNotFound, "SSH host testing is unavailable on this host.");
        }
        var host = await OnUi(() => _sshHosts.Current.Hosts.FirstOrDefault(h => string.Equals(h.Alias, alias, StringComparison.Ordinal))).ConfigureAwait(false)
            ?? throw new RemoteException(RemoteMethods.NotFound, $"SSH host '{alias}' was not found.");
        var result = await _sshTester.TestAsync(host.ToDraft(), cancellationToken).ConfigureAwait(false);
        return new SshHostTestResultMessage
        {
            Outcome = result.Outcome switch
            {
                SshTestOutcome.Connected => "connected",
                SshTestOutcome.AuthenticationNeeded => "authNeeded",
                SshTestOutcome.MoshServerMissing => "moshMissing",
                _ => "failed",
            },
            Detail = result.Detail,
        };
    }

    public Task<IReadOnlyList<TunnelItemMessage>> ListTunnelsAsync() => OnUi<IReadOnlyList<TunnelItemMessage>>(() =>
    {
        var items = new List<TunnelItemMessage>();
        foreach (var project in _projects.Projects)
        {
            if (string.IsNullOrWhiteSpace(project.SshHost)) continue;
            foreach (var spec in project.Tunnels)
            {
                items.Add(ToTunnelMessage(project, spec));
            }
        }
        return items;
    });

    public Task<TunnelItemMessage> CreateTunnelAsync(CreateTunnelMessage request) => OnUi(() =>
    {
        var sshHost = request.SshHost.Trim();
        if (sshHost.Length == 0 && !string.IsNullOrWhiteSpace(request.ProjectId))
        {
            sshHost = _projects.Projects.FirstOrDefault(p => p.Id == request.ProjectId)?.SshHost ?? "";
        }
        if (sshHost.Length == 0)
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, "An SSH host alias is required for a tunnel.");
        }
        var project = !string.IsNullOrWhiteSpace(request.ProjectId)
            ? _projects.Projects.FirstOrDefault(p => p.Id == request.ProjectId && !string.IsNullOrWhiteSpace(p.SshHost))
            : _projects.Projects.FirstOrDefault(p => string.Equals(p.SshHost, sshHost, StringComparison.OrdinalIgnoreCase));
        project ??= _projects.AddProject("~", sshHost, sshHost: sshHost, activate: false);

        var spec = new TunnelSpec
        {
            Name = string.IsNullOrWhiteSpace(request.Name) ? null : request.Name.Trim(),
            Kind = string.Equals(request.Kind, "remote", StringComparison.OrdinalIgnoreCase) ? TunnelKind.Remote : TunnelKind.Local,
            BindAddress = string.IsNullOrWhiteSpace(request.BindAddress) ? "127.0.0.1" : request.BindAddress.Trim(),
            ListenPort = request.ListenPort,
            TargetHost = string.IsNullOrWhiteSpace(request.TargetHost) ? "localhost" : request.TargetHost.Trim(),
            TargetPort = request.TargetPort,
            AutoStart = request.AutoStart,
            AutoReconnect = request.AutoReconnect,
        };
        if (SshTunnelCommand.Validate(spec) is { } issue)
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, issue.ToString() ?? "Invalid tunnel configuration.");
        }
        _projects.AddTunnel(project, spec);
        if (request.StartImmediately && _tunnels is not null)
        {
            _tunnels.Start(project, spec);
        }
        return ToTunnelMessage(project, spec);
    });

    public Task<TunnelItemMessage> StartTunnelAsync(TunnelRefMessage request) => OnUi(() =>
    {
        var (project, spec) = FindTunnel(request);
        _tunnels?.Start(project, spec);
        return ToTunnelMessage(project, spec);
    });

    public Task<TunnelItemMessage> StopTunnelAsync(TunnelRefMessage request) => OnUi(() =>
    {
        var (project, spec) = FindTunnel(request);
        _tunnels?.Stop(spec.Id);
        return ToTunnelMessage(project, spec);
    });

    public Task DeleteTunnelAsync(TunnelRefMessage request) => OnUi(() =>
    {
        var (project, spec) = FindTunnel(request);
        _tunnels?.Stop(spec.Id);
        _projects.RemoveTunnel(project, spec.Id);
        return true;
    });

    public async Task<HostSettingsSnapshotMessage> GetHostSettingsAsync(CancellationToken cancellationToken = default)
    {
        var candidateCount = 0;
        if (_cleanup is not null)
        {
            try
            {
                var candidates = await _cleanup.InspectAllAsync(fetchRemotes: false, cancellationToken).ConfigureAwait(false);
                candidateCount = candidates.Count(c => c.IsRecommendedForManualCleanup);
            }
            catch (Exception)
            {
            }
        }

        var providerSecrets = new Dictionary<string, bool>(StringComparer.Ordinal);
        if (_providers is not null)
        {
            foreach (var p in _providers.ListProviders())
            {
                try
                {
                    providerSecrets[p.Id] = await _providers.HasSecretAsync(p.Id).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    providerSecrets[p.Id] = false;
                }
            }
        }

        return await OnUi(() => BuildHostSettingsSnapshot(candidateCount, providerSecrets)).ConfigureAwait(false);
    }

    public async Task<HostSettingsSnapshotMessage> UpdateHostSettingsAsync(UpdateHostSettingsMessage request, CancellationToken cancellationToken = default)
    {
        await OnUi(() =>
        {
            _settings.Update(model =>
            {
                if (request.Theme is "system" or "light" or "dark") model.Appearance.Theme = request.Theme;
                if (UiDensityValues.IsKnown(request.Density)) model.Appearance.Density = request.Density!;
                if (request.LaunchAtLogin is { } launchAtLogin) model.Startup.LaunchAtLogin = launchAtLogin;
                if (request.CloseToTray is { } closeToTray)
                {
                    model.Tray.CloseToTray = closeToTray;
                    model.Tray.CloseAction = closeToTray ? TrayCloseActions.MinimizeToTray : TrayCloseActions.Quit;
                }
                if (request.TerminalFontSize is { } fontSize) model.Terminal.FontSize = Math.Clamp(fontSize, 8, 28);
                if (request.RestoreItemsOnStartup is { } restore) model.Terminal.RestoreItemsOnStartup = restore;
                if (request.ResumeAgentsOnRestart is { } resume) model.Terminal.ResumeAgentsOnRestart = resume;
                if (request.ConfirmMultilinePaste is { } confirmPaste) model.Terminal.ConfirmMultilinePaste = confirmPaste;
                if (request.DefaultAgentId is { } defaultAgent) model.Agents.DefaultAgentId = string.IsNullOrWhiteSpace(defaultAgent) ? null : defaultAgent;
                if (request.DefaultSurface is { } surface)
                {
                    model.Agents.DefaultSurface = string.Equals(surface, "gui", StringComparison.OrdinalIgnoreCase) ? AgentSurface.Gui : AgentSurface.Terminal;
                }
                if (request.DefaultPermission is { Length: > 0 } perm) model.Agents.DefaultPermission = perm;
                if (request.UseSystemProxy is { } proxy) model.Agents.UseSystemProxy = proxy;
                if (request.CollabEnabled is { } collab) model.Agents.Collab.Enabled = collab;
                if (request.AllowRemoteHosts is { } allowRemote) model.Agents.Collab.AllowRemoteHosts = allowRemote;
                if (request.CleanupDeleteMerged is { } delMerged) model.WorkspaceCleanup.DeleteMerged = delMerged;
                if (request.CleanupDeleteUnchanged is { } delUnchanged) model.WorkspaceCleanup.DeleteUnchanged = delUnchanged;
                if (request.CleanupDeleteInactive is { } delInactive) model.WorkspaceCleanup.DeleteInactive = delInactive;
                if (request.CleanupInactiveDays is { } days)
                {
                    model.WorkspaceCleanup.InactiveDays = Math.Clamp(days, WorkspaceCleanupSettings.MinInactiveDays, WorkspaceCleanupSettings.MaxInactiveDays);
                }
                if (!string.IsNullOrWhiteSpace(request.ToggleAgentId) && request.ToggleAgentEnabled is { } agentEnabled)
                {
                    if (!model.Agents.Profiles.TryGetValue(request.ToggleAgentId, out var profile))
                    {
                        model.Agents.Profiles[request.ToggleAgentId] = profile = new AgentProfile();
                    }
                    profile.Enabled = agentEnabled;
                }
            });

            if (request.LaunchAtLogin is { } autoStartValue && _autoStart is not null)
            {
                try { _autoStart.SetEnabled(autoStartValue); }
                catch (Exception) { }
            }
            if (!string.IsNullOrWhiteSpace(request.ToggleProviderId) && request.ToggleProviderEnabled is { } providerEnabled)
            {
                _providers?.SetEnabled(request.ToggleProviderId, providerEnabled);
            }
            return true;
        }).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(request.TogglePluginId) && request.TogglePluginEnabled is { } pluginEnabled && _pluginManager is not null)
        {
            await _pluginManager.SetEnabledAsync(request.TogglePluginId, pluginEnabled).ConfigureAwait(false);
        }

        return await GetHostSettingsAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<CleanupRunResultMessage> RunWorkspaceCleanupAsync(CancellationToken cancellationToken = default)
    {
        if (_cleanup is null)
        {
            throw new RemoteException(RemoteProtocol.MethodNotFound, "Workspace cleanup is unavailable on this host.");
        }
        var summary = await _cleanup.RunAutoCleanupAsync(isAutomatic: false, cancellationToken).ConfigureAwait(false);
        return new CleanupRunResultMessage
        {
            RemovedCount = summary.RemovedCount,
            SkippedCount = summary.SkippedCount,
            Summary = $"Removed {summary.RemovedCount}, skipped {summary.SkippedCount} (inspected {summary.InspectedCount}).",
        };
    }

    private (Project Project, TunnelSpec Spec) FindTunnel(TunnelRefMessage request)
    {
        var project = _projects.Projects.FirstOrDefault(p => p.Id == request.ProjectId)
            ?? throw new RemoteException(RemoteMethods.NotFound, "Project not found.");
        var spec = project.Tunnels.FirstOrDefault(t => t.Id == request.TunnelId)
            ?? throw new RemoteException(RemoteMethods.NotFound, "Tunnel not found.");
        return (project, spec);
    }

    private TunnelItemMessage ToTunnelMessage(Project project, TunnelSpec spec)
    {
        var run = _tunnels?.RunOf(spec.Id);
        var status = run?.Status ?? TunnelStatus.Stopped;
        var log = run?.Log() ?? [];
        var recentLog = log.Count > 12 ? log.Skip(log.Count - 12).ToList() : [.. log];
        return new TunnelItemMessage
        {
            ProjectId = project.Id,
            ProjectName = project.Name,
            SshHost = project.SshHost ?? "",
            TunnelId = spec.Id,
            Name = string.IsNullOrWhiteSpace(spec.Name) ? $"{spec.ListenPort} -> {spec.TargetHost}:{spec.TargetPort}" : spec.Name!,
            Kind = spec.Kind == TunnelKind.Remote ? "remote" : "local",
            BindAddress = spec.BindAddress,
            ListenPort = spec.ListenPort,
            TargetHost = spec.TargetHost,
            TargetPort = spec.TargetPort,
            AutoStart = spec.AutoStart,
            AutoReconnect = spec.AutoReconnect,
            State = status.State.ToString().ToLowerInvariant(),
            Failure = status.Failure == TunnelFailure.None ? null : status.Failure.ToString(),
            Detail = status.Detail,
            Warning = status.Warning == TunnelWarning.None ? null : status.Warning.ToString(),
            IsActive = status.IsActive,
            RecentLog = recentLog,
        };
    }

    private HostSettingsSnapshotMessage BuildHostSettingsSnapshot(int cleanupCandidates, Dictionary<string, bool> providerSecrets)
    {
        var cfg = _settings.Current;
        var snapshot = new HostSettingsSnapshotMessage
        {
            Theme = cfg.Appearance.Theme,
            Density = cfg.Appearance.Density,
            Language = cfg.Appearance.Language,
            LaunchAtLogin = cfg.Startup.LaunchAtLogin,
            CloseToTray = cfg.Tray.EffectiveCloseAction() == TrayCloseActions.MinimizeToTray,
            UpdateMode = cfg.Updates.Mode,
            UpdateChannel = cfg.Updates.Channel ?? "stable",
            TerminalFontSize = cfg.Terminal.FontSize,
            ScrollbackLines = cfg.Terminal.ScrollbackLines,
            Shell = cfg.Terminal.Shell ?? _shells.GetDefaultShell().Name,
            AvailableShells = [.. _shells.GetAvailableShells().Select(s => s.Name)],
            RestoreItemsOnStartup = cfg.Terminal.RestoreItemsOnStartup,
            ResumeAgentsOnRestart = cfg.Terminal.ResumeAgentsOnRestart,
            ConfirmMultilinePaste = cfg.Terminal.ConfirmMultilinePaste,
            DefaultAgentId = cfg.Agents.DefaultAgentId,
            DefaultSurface = cfg.Agents.DefaultSurface == AgentSurface.Gui ? "gui" : "terminal",
            DefaultPermission = cfg.Agents.DefaultPermission,
            UseSystemProxy = cfg.Agents.UseSystemProxy,
            CollabEnabled = cfg.Agents.Collab.Enabled,
            AllowRemoteHosts = cfg.Agents.Collab.AllowRemoteHosts,
            CleanupDeleteMerged = cfg.WorkspaceCleanup.DeleteMerged,
            CleanupDeleteUnchanged = cfg.WorkspaceCleanup.DeleteUnchanged,
            CleanupDeleteInactive = cfg.WorkspaceCleanup.DeleteInactive,
            CleanupInactiveDays = cfg.WorkspaceCleanup.InactiveDays,
            CleanupCandidateCount = cleanupCandidates,
            CleanupLastSummary = _cleanup?.LastRun is { } run
                ? $"{run.CompletedAt:HH:mm} · -{run.RemovedCount} / {run.InspectedCount}"
                : null,
        };

        foreach (var def in _catalog.Definitions)
        {
            var inst = _scanner.Find(def.Id);
            var profile = cfg.Agents.ProfileOf(def.Id);
            snapshot.Agents.Add(new HostAgentSettingMessage
            {
                Id = def.Id,
                Name = def.Name,
                Installed = inst is not null,
                Version = inst?.Version,
                Enabled = profile.Enabled,
                DefaultModel = profile.Model,
                DefaultEffort = profile.Effort,
                Surface = profile.Surface?.ToString().ToLowerInvariant(),
                SupportsAcp = def.SupportsAcp,
            });
        }

        if (_providers is not null)
        {
            foreach (var p in _providers.ListProviders())
            {
                snapshot.Providers.Add(new HostProviderSummaryMessage
                {
                    Id = p.Id,
                    Name = p.Name,
                    Protocol = p.Protocol.ToString(),
                    BaseUrl = p.BaseUrl,
                    Enabled = p.Enabled,
                    HasSecret = providerSecrets.GetValueOrDefault(p.Id),
                    ModelCount = p.Models.Count,
                    AllowRemoteTunnel = p.AllowRemoteTunnel,
                });
            }
        }

        if (_pluginCatalog is not null)
        {
            foreach (var pkg in _pluginCatalog.Packages)
            {
                var host = _pluginManager?.Find(pkg.Id);
                snapshot.Plugins.Add(new HostPluginSummaryMessage
                {
                    Id = pkg.Id,
                    Name = pkg.Manifest?.Name ?? pkg.Id,
                    Version = pkg.Manifest?.Version ?? "",
                    Source = pkg.Source.ToString().ToLowerInvariant(),
                    Enabled = pkg.Status == PluginStatus.Enabled,
                    State = host?.State.ToString().ToLowerInvariant() ?? pkg.Status.ToString().ToLowerInvariant(),
                    LastError = host?.LastError,
                });
            }
        }

        return snapshot;
    }

    private static string? Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;
    private static double? Num(JsonNode? node) => node is JsonValue v && v.TryGetValue<double>(out var d) ? d : null;
    private static bool Bool(JsonNode? node) => node is JsonValue v && v.TryGetValue<bool>(out var b) && b;
    private static DateTimeOffset? DateOf(JsonNode? node) =>
        Str(node) is { } s && DateTimeOffset.TryParse(s, out var parsed) ? parsed : null;
}
