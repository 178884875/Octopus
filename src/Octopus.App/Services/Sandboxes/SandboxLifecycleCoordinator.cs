using Octopus.App.Common;
using Octopus.Core.Projects;
using Octopus.Core.Sandboxes;
using Octopus.Sandbox;
using Octopus.Terminal.Avalonia;

namespace Octopus.App.Services.Sandboxes;

/// <summary>
/// Coordinates sandbox persistence sync, startup orphan container reconciliation, project deletion cleanup,
/// and periodic idle sandbox stopping/reaping.
/// </summary>
public sealed class SandboxLifecycleCoordinator : IDisposable
{
    private readonly IProjectService _projects;
    private readonly ISandboxManager _sandboxes;
    private readonly TerminalSessionRegistry? _sessions;
    private readonly TimeProvider _time;
    private readonly TimeSpan _sweepInterval;
    private CancellationTokenSource? _cts;
    private int _started;

    public SandboxLifecycleCoordinator(
        IProjectService projects,
        ISandboxManager sandboxes,
        TerminalSessionRegistry? sessions = null,
        TimeProvider? time = null,
        TimeSpan? sweepInterval = null)
    {
        _projects = projects;
        _sandboxes = sandboxes;
        _sessions = sessions;
        _time = time ?? TimeProvider.System;
        _sweepInterval = sweepInterval ?? TimeSpan.FromMinutes(5);
    }

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            return;
        }

        _sandboxes.BindingChanged += OnBindingChanged;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), _time, ct).ConfigureAwait(false);
                await _sandboxes.ReconcileOrphansAsync([.. _projects.Projects], ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
            }
        }, ct);

        _ = Task.Run(() => RunIdleSweepLoopAsync(ct), ct);
    }

    public async Task OnProjectRemovedAsync(Project project, CancellationToken cancellationToken = default)
    {
        if (!ProjectLocation.IsOnThisComputer(project))
        {
            return;
        }
        if (project.Sandbox is null && !project.Workspaces.Any(w => w.Sandbox is not null))
        {
            return;
        }
        try
        {
            await _sandboxes.DestroyProjectSandboxesAsync(project, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Never block project removal when container daemon is stopped/unreachable.
        }
    }

    internal async Task SweepIdleOnceAsync(CancellationToken cancellationToken = default)
    {
        var now = _time.GetUtcNow();
        foreach (var project in _projects.Projects.ToList())
        {
            if (!ProjectLocation.IsOnThisComputer(project) || project.Sandbox?.Enabled != true)
            {
                continue;
            }

            foreach (var workspace in project.Workspaces.ToList())
            {
                var binding = workspace.Sandbox;
                if (binding is null || binding.State != SandboxInstanceState.Running || string.IsNullOrWhiteSpace(binding.InstanceId))
                {
                    continue;
                }

                var profile = _sandboxes.ResolveProfile(project, workspace);
                if (profile is null || profile.Resources.IdleStopMinutes <= 0)
                {
                    continue;
                }

                if (HasActiveSession(project, workspace.Id))
                {
                    binding.LastActiveAt = now;
                    continue;
                }

                var lastActive = binding.LastActiveAt ?? workspace.LastActivityAt ?? workspace.CreatedAt;
                if (now - lastActive < TimeSpan.FromMinutes(profile.Resources.IdleStopMinutes))
                {
                    continue;
                }

                try
                {
                    if (profile.LifecyclePolicy == SandboxLifecyclePolicy.Ephemeral)
                    {
                        await _sandboxes.DestroyWorkspaceSandboxAsync(project, workspace, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await _sandboxes.StopAsync(project, workspace, cancellationToken).ConfigureAwait(false);
                    }
                }
                catch
                {
                }
            }
        }
    }

    private bool HasActiveSession(Project project, string workspaceId)
    {
        if (_sessions is null)
        {
            return false;
        }
        foreach (var item in project.Items)
        {
            if (string.Equals(item.WorkspaceId, workspaceId, StringComparison.Ordinal)
                && _sessions.Find(item.Id) is { IsRunning: true })
            {
                return true;
            }
        }
        return false;
    }

    private void OnBindingChanged(object? sender, SandboxBindingChangedEventArgs e)
    {
        UiContext.PostToUi(() =>
        {
            var project = _projects.Projects.FirstOrDefault(p => string.Equals(p.Id, e.ProjectId, StringComparison.Ordinal));
            if (project is null)
            {
                return;
            }
            if (!string.IsNullOrWhiteSpace(e.WorkspaceId))
            {
                var ws = project.Workspaces.FirstOrDefault(w => string.Equals(w.Id, e.WorkspaceId, StringComparison.Ordinal));
                if (ws is not null)
                {
                    _projects.UpdateWorkspace(project, ws);
                }
            }
            else if (project.Sandbox is not null)
            {
                _projects.SetProjectSandbox(project.Id, project.Sandbox);
            }
        });
    }

    private async Task RunIdleSweepLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(_sweepInterval, _time);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                await SweepIdleOnceAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public void Dispose()
    {
        _sandboxes.BindingChanged -= OnBindingChanged;
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
    }
}
