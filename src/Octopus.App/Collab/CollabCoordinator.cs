using System.Text;
using System.Text.Json.Nodes;
using Octopus.Agents;
using Octopus.Agents.Signals;
using Octopus.App.Activity;
using Octopus.App.Collab.Ledger;
using Octopus.App.Collab.Sessions;
using Octopus.App.Collab.Tools;
using Octopus.App.Services;
using Octopus.App.Services.Workspaces;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Remote.Protocol;
using Octopus.Storage;
using Octopus.Terminal.Avalonia;

namespace Octopus.App.Collab;

/// <summary>Category of collaboration change raised to item-scoped UI observers.</summary>
public enum CollabChangeKind
{
    Topology,
    Activity,
    Title,
}

/// <summary>
/// Central runtime orchestrating cross-agent task delegation, @-mention routing, cross-session negotiation threads,
/// ACP GUI + native Terminal PTY bridging, git worktree isolation, and child permission bubbling.
/// </summary>
public interface ICollabCoordinator
{
    event Action<string?>? Changed;

    CollabMcpServer Server { get; }
    bool IsEnabled { get; }

    /// <summary>Builds the built-in <c>octopus-collab</c> MCP server config for an ACP GUI session, or null when disabled/stopped.</summary>
    AcpMcpServerConfig? BuildAcpMcpServer(string itemId);

    /// <summary>Builds a process-scoped <c>octopus-collab</c> MCP server config and credential lease for one ACP session.</summary>
    internal (AcpMcpServerConfig Config, IDisposable? Lease)? TryBuildAcpMcpServerLease(string itemId, string? leaseId = null) =>
        BuildAcpMcpServer(itemId) is { } config ? (config, null) : null;

    void RegisterGuiSession(ICollabSessionBridge bridge);
    void UnregisterGuiSession(string itemId);

    /// <summary>
    /// Unregisters a specific GUI bridge instance without disturbing a replacement bridge for the same item,
    /// settling only the deliveries owned by that bridge when provided.
    /// </summary>
    void UnregisterGuiSession(ICollabSessionBridge bridge, IReadOnlySet<string>? ownedDeliveryIds = null) =>
        UnregisterGuiSession(bridge.ItemId);

    /// <summary>Called when an ACP GUI session finishes a turn; triggers implicit reply fallback and caller wakeup if applicable.</summary>
    void NotifyTurnCompleted(string itemId, string? finalAssistantText);

    /// <summary>
    /// Called when a session finishes a turn with explicit correlation. When <paramref name="turn"/> is non-null with
    /// no identity, the turn was a manual/unrelated turn and does not consume pending collaboration expectations.
    /// </summary>
    void NotifyTurnCompleted(string itemId, string? finalAssistantText, CollabTurnRef? turn) =>
        NotifyTurnCompleted(itemId, finalAssistantText);

    /// <summary>Marks a turn's pending expectation as deferred while child delegations spawned by that turn are still running.</summary>
    void NotifyTurnDeferred(string itemId, CollabTurnRef turn) { }

    /// <summary>
    /// Called when a session's turn ends without an answer: stopped by the user (<paramref name="failed"/> false) or broken
    /// by an error (true). Settles any task waiting on that session and tells its delegator. With
    /// <paramref name="cancelDelegationsSince"/>, also cancels the tasks this session delegated since that moment.
    /// </summary>
    void NotifyTurnAborted(string itemId, string reason, bool failed, DateTimeOffset? cancelDelegationsSince = null);

    /// <summary>Correlated variant of <see cref="NotifyTurnAborted(string, string, bool, DateTimeOffset?)"/>.</summary>
    void NotifyTurnAborted(string itemId, string reason, bool failed, CollabTurnRef? turn, DateTimeOffset? cancelDelegationsSince = null) =>
        NotifyTurnAborted(itemId, reason, failed, cancelDelegationsSince);

    /// <summary>
    /// Called when an entire session disconnects, fails to connect, or exits unexpectedly.
    /// Optional <paramref name="onlyDeliveryIds"/> / <paramref name="onlyOwnerLinkIds"/> restrict settlement to specific deliveries or terminal links.
    /// </summary>
    void NotifySessionAborted(
        string itemId,
        string reason,
        bool failed,
        IReadOnlySet<string>? onlyDeliveryIds = null,
        IReadOnlySet<string>? onlyOwnerLinkIds = null) =>
        NotifyTurnAborted(itemId, reason, failed);

    /// <summary>Atomically checks freshness and marks a pending collaboration delivery accepted by <paramref name="itemId"/>.</summary>
    bool TryAcceptCollabDelivery(string itemId, CollabDeliveryRequest request) =>
        request.ShouldCommit?.Invoke() ?? true;

    /// <summary>Claims a previously accepted collaboration delivery right before dispatching its turn on <paramref name="itemId"/>.</summary>
    bool TryClaimCollabDelivery(string itemId, CollabTurnRef turn, Func<bool>? shouldDispatch = null) =>
        shouldDispatch?.Invoke() ?? true;

    /// <summary>Releases tracking for a one-way or abandoned collaboration delivery on <paramref name="itemId"/>.</summary>
    void ReleaseCollabDelivery(string itemId, string? deliveryId) { }

    /// <summary>Returns true when the initial delegated prompt for <paramref name="itemId"/> has already been cancelled or settled.</summary>
    bool IsInitialLaunchDeliveryCancelled(string itemId, CollabTurnRef turn) => false;

    /// <summary>Returns true when <paramref name="turn"/> on <paramref name="itemId"/> still has unfinished child delegations.</summary>
    bool HasUnfinishedDelegationsForTurn(string itemId, CollabTurnRef turn) => false;

    /// <summary>Returns true when a change affecting <paramref name="changedItemId"/> is relevant to <paramref name="observerItemId"/>.</summary>
    bool IsRelevantChange(string observerItemId, string? changedItemId) =>
        string.IsNullOrEmpty(changedItemId) || string.Equals(observerItemId, changedItemId, StringComparison.Ordinal);

    /// <summary>Subscribes to collaboration changes relevant to <paramref name="observerItemId"/>.</summary>
    IDisposable SubscribeItemChanges(string observerItemId, Action<string?, CollabChangeKind> handler)
    {
        Action<string?> forward = changedId =>
        {
            if (IsRelevantChange(observerItemId, changedId))
            {
                handler(changedId, CollabChangeKind.Topology);
            }
        };
        Changed += forward;
        return new ActionDisposable(() => Changed -= forward);
    }

    /// <summary>Cancels a delegated task, stops its delegate, and cascades to the tasks that delegate spawned in turn.</summary>
    Task<bool> CancelTaskAsync(string taskId, string reason, CancellationToken ct = default);

    /// <summary>Reports a live permission approval request from a spawned child agent so its parent can approve in-place.</summary>
    void ReportChildApproval(CollabBubbledApproval approval);

    /// <summary>Clears any pending bubbled approval for <paramref name="childItemId"/> (resolved or cancelled).</summary>
    void ClearChildApproval(string childItemId, string? approvalId = null);

    IReadOnlyList<CollabBubbledApproval> GetBubbledApprovalsForParent(string parentItemId);

    /// <summary>Lists peer sessions visible from <paramref name="callerItemId"/> (current project or merged group).</summary>
    IReadOnlyList<CollabPeerInfo> ListPeers(string callerItemId, string scope = "group");

    /// <summary>Lists installed agents eligible for delegation (with search aliases such as <c>agy</c> / <c>反重力</c>).</summary>
    IReadOnlyList<CollabAvailableAgentInfo> ListAvailableAgents();

    /// <summary>Lists direct child <see cref="ProjectItem"/>s spawned by <paramref name="parentItemId"/>, in any project (a delegate on another computer too).</summary>
    IReadOnlyList<ProjectItem> GetSpawnedChildren(string parentItemId);

    /// <summary>
    /// The paired host's name when <paramref name="itemId"/> lives in a project of another computer; null for a session
    /// here. Reads the projects: call it on the UI thread.
    /// </summary>
    string? HostNameOf(string itemId);

    /// <summary>Lists active collaboration threads involving <paramref name="itemId"/>.</summary>
    IReadOnlyList<CollabThreadRecord> GetThreadsForItem(string itemId);

    /// <summary>Lists active tasks delegated by or targeting <paramref name="itemId"/>.</summary>
    IReadOnlyList<CollabTaskRecord> GetTasksForItem(string itemId);

    CollabThreadRecord? FindThread(string threadId);

    /// <summary>Delivers a user-initiated direct message to another session (bypassing the current model).</summary>
    Task<CollabThreadRecord?> SendUserDirectMessageAsync(string fromItemId, string targetItemId, string text, CancellationToken ct = default);

    /// <summary>
    /// Delivers one user message to several sessions at once (bypassing the current model): one shared thread, each
    /// target told who else was addressed. One target behaves like <see cref="SendUserDirectMessageAsync"/>.
    /// </summary>
    Task<CollabThreadRecord?> SendUserBroadcastAsync(string fromItemId, IReadOnlyList<string> targetItemIds, string text, CancellationToken ct = default);

    /// <summary>User interjection inside a negotiation thread: records the message and broadcasts to participants.</summary>
    Task<bool> InterjectInThreadAsync(string threadId, string text, bool extendBudget = false, CancellationToken ct = default);

    /// <summary>Formats structured mention metadata appended to a user prompt when sessions/agents are @-mentioned.</summary>
    string FormatMentionContextBlock(string callerItemId, IReadOnlyList<CollabMentionReference> mentions);

    /// <summary>Resolves well-known aliases (e.g. <c>反重力</c> -> <c>agy</c>, <c>cc</c> -> <c>claude</c>).</summary>
    string? ResolveAgentAlias(string input);

    private sealed class ActionDisposable(Action dispose) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) dispose();
        }
    }
}

public sealed class CollabCoordinator : ICollabCoordinator, ICollabToolHandler, ICollabOperations, IDisposable
{
    private static readonly Dictionary<string, string[]> ExtraAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["claude"] = ["claude", "cc", "claude-code", "claudecode", "克劳德"],
        ["codex"] = ["codex", "codex-cli", "openai"],
        ["agy"] = ["agy", "antigravity", "antigravity-cli", "反重力", "反重力cli"],
        ["gemini"] = ["gemini", "gemini-cli"],
        ["cursor"] = ["cursor", "cursor-agent"],
        ["opencode"] = ["opencode"],
        ["copilot"] = ["copilot", "github-copilot"],
        ["qwen"] = ["qwen", "qwen-code", "通义"],
        ["kimi"] = ["kimi", "kimi-code"],
    };

    private enum ReplyDeliveryOutcome
    {
        Delivered,
        DeliveredViaAwait,
        Failed,
        Skipped,
    }

    private readonly IProjectService _projects;
    // Thread-safe reads of the projects; _projects itself is only used to change them (on the UI thread) and for events.
    private readonly CollabProjectIndex _index;
    private readonly IAgentCatalog _catalog;
    private readonly IAgentScanner _scanner;
    private readonly ISettingsStore _settings;
    private readonly CollabMcpServer _server;
    private readonly CollabCliMcpInjector? _cliInjector;
    private readonly IItemActivityService? _activity;
    private readonly TerminalSessionRegistry? _terminalSessions;
    private readonly Func<ITabContentRegistry?>? _tabRegistryFactory;
    private readonly Func<IWorkspaceManager?>? _workspaceManagerFactory;

    // Every session the bus talks to (GUI tabs, terminals, conversations on other computers), reached through providers.
    private readonly CollabSessions _sessions = new();
    private readonly RemoteSessionProvider _remoteProvider;
    private readonly TerminalSessionProvider _terminalProvider;
    // Tasks, threads, open cards, owed answers, blocked await_events and read marks; persisted (collab/state.json).
    private readonly CollabLedger _ledger;
    // Per-bridge delivery ownership & lifetime tracker (leaf lock; never holds _ledger.Gate).
    private readonly CollabDeliveryTracker _deliveryTracker = new();
    // The MCP tools agents see; each maps its JSON arguments to one of the ICollabOperations below.
    private readonly CollabToolRegistry _tools;
    // Rules product decisions may change (wake-ups, cascades, budgets, limits); defaults follow the user's settings.
    private readonly ICollabPolicy _policy;
    private readonly Func<ICollabRemoteHosts?>? _remoteHostsFactory;
    private readonly Octopus.Core.Usage.IUsageBudgetGuard? _budgetGuard;
    // Item-scoped observers for targeted UI ribbon invalidation (PERF-01).
    private readonly object _observerGate = new();
    private readonly Dictionary<string, List<Action<string?, CollabChangeKind>>> _itemObservers = new(StringComparer.Ordinal);
    private bool _disposed;

    public CollabCoordinator(
        IProjectService projects,
        IAgentCatalog catalog,
        IAgentScanner scanner,
        ISettingsStore settings,
        CollabMcpServer server,
        CollabCliMcpInjector? cliInjector = null,
        IItemActivityService? activity = null,
        ISignalHub? signals = null,
        TerminalSessionRegistry? terminalSessions = null,
        Func<ITabContentRegistry?>? tabRegistryFactory = null,
        Func<IWorkspaceManager?>? workspaceManagerFactory = null,
        CollabStateStore? store = null,
        Func<ICollabRemoteHosts?>? remoteHostsFactory = null,
        IEnumerable<ICollabTool>? tools = null,
        ICollabPolicy? policy = null,
        Octopus.Core.Usage.IUsageBudgetGuard? budgetGuard = null)
    {
        _projects = projects;
        // Subscribed before this coordinator's own handler, so that handler already sees the new snapshot.
        _index = new CollabProjectIndex(projects);
        _catalog = catalog;
        _scanner = scanner;
        _settings = settings;
        _server = server;
        _cliInjector = cliInjector;
        _activity = activity;
        _terminalSessions = terminalSessions;
        _tabRegistryFactory = tabRegistryFactory;
        _workspaceManagerFactory = workspaceManagerFactory;
        _remoteHostsFactory = remoteHostsFactory;
        _budgetGuard = budgetGuard;
        _tools = new CollabToolRegistry(tools ?? CollabToolRegistry.BuiltIn);
        _policy = policy ?? new DefaultCollabPolicy(settings);
        _ledger = new CollabLedger(store);
        _ledger.Restore();

        // First match wins: another computer's project, then a GUI tab here, then a terminal here.
        _remoteProvider = new RemoteSessionProvider(_sessions, () => RemoteHosts, this, id => RaiseChanged(id));
        _sessions.AddProvider(_remoteProvider);
        _sessions.AddProvider(new LocalGuiSessionProvider(_sessions, tabRegistryFactory));
        _terminalProvider = new TerminalSessionProvider(
            _sessions,
            _index,
            terminalSessions,
            tabRegistryFactory,
            settings,
            catalog,
            signals,
            activity,
            NotifyTurnCompleted,
            NotifySessionAborted,
            NotifyTerminalSessionClosed,
            NotifyTerminalSessionRetired,
            NotifyTerminalLinkStopped,
            NotifyTerminalDeliveryAccepted,
            ReleaseCollabDelivery);
        _sessions.AddProvider(_terminalProvider);

        _server.AttachHandler(this);
        _projects.Changed += OnProjectsChanged;
        _activity?.Changed += OnActivityChanged;
        _budgetGuard?.Tripped += OnBudgetTripped;
    }

    private void OnBudgetTripped(object? sender, Octopus.Core.Usage.UsageBudgetStatus status)
    {
        if (status.Action is not (Octopus.Core.Usage.UsageBudgetActions.PauseAllAgents or Octopus.Core.Usage.UsageBudgetActions.PauseBackgroundOnly))
            return;

        List<string> activeTaskIds;
        lock (_ledger.Gate)
        {
            activeTaskIds = _ledger.Tasks.Values
                .Where(t => !t.IsFinished)
                .Select(t => t.TaskId)
                .ToList();
        }
        foreach (var taskId in activeTaskIds)
        {
            _ = CancelTaskAsync(taskId, $"Usage budget limit reached: {status.SummaryReason}", CancellationToken.None);
        }
    }

    public event Action<string?>? Changed;

    public CollabMcpServer Server => _server;

    /// <summary>Number of await_events calls currently blocked (diagnostics and tests).</summary>
    internal int PendingAwaitCount
    {
        get
        {
            lock (_ledger.Gate) return _ledger.Waiters.Count;
        }
    }

    /// <summary>Number of tracked active deliveries in <see cref="CollabDeliveryTracker"/> (diagnostics and tests).</summary>
    internal int TrackedDeliveryCount => _deliveryTracker.TrackedDeliveryCount;

    /// <summary>Number of queued wakeups still waiting for their recipient to finish a turn (diagnostics and tests).</summary>
    internal int ActiveWakeupCount
    {
        get
        {
            lock (_ledger.Gate)
            {
                var count = 0;
                foreach (var list in _ledger.ActiveWakeups.Values) count += list.Count;
                return count;
            }
        }
    }

    public bool IsEnabled => _settings.Current.Agents.Collab.Enabled && _server.IsRunning;

    public AcpMcpServerConfig? BuildAcpMcpServer(string itemId)
    {
        if (!IsEnabled) return null;
        return _server.BuildAcpServerConfig(itemId, ItemLaunchService.ResolveForwarderPath());
    }

    (AcpMcpServerConfig Config, IDisposable? Lease)? ICollabCoordinator.TryBuildAcpMcpServerLease(string itemId, string? leaseId) =>
        TryBuildAcpMcpServerLease(itemId, leaseId);

    internal (AcpMcpServerConfig Config, IDisposable Lease)? TryBuildAcpMcpServerLease(string itemId, string? leaseId = null)
    {
        if (!IsEnabled) return null;
        return _server.TryBuildAcpServerConfigLease(itemId, ItemLaunchService.ResolveForwarderPath(), leaseId);
    }

    public void RegisterGuiSession(ICollabSessionBridge bridge)
    {
        _deliveryTracker.MarkRegistered(bridge);
        _sessions.Register(bridge);
        RaiseChanged(bridge.ItemId);
    }

    public void UnregisterGuiSession(string itemId)
    {
        var current = _sessions.Find(itemId);
        if (!_sessions.Unregister(itemId)) return;
        var trackedDeliveries = _deliveryTracker.UnregisterExistingBridge(current);
        ClearChildApproval(itemId);
        // The session is gone, so whatever it was asked to answer will never be answered. No wake-up: this also runs
        // while the app shuts down, and the delegator learns the outcome from await_events or the persisted ledger.
        AbortTasksForTarget(
            itemId,
            "The delegate session was closed before it answered.",
            failed: false,
            allOpenTasks: false,
            wakeCaller: false,
            onlyDeliveryIds: trackedDeliveries.Count > 0 ? trackedDeliveries : null);
        RaiseChanged(itemId);
    }

    public void UnregisterGuiSession(ICollabSessionBridge bridge, IReadOnlySet<string>? ownedDeliveryIds = null)
    {
        var itemId = bridge.ItemId;
        var removedCurrent = _sessions.Unregister(bridge);
        var trackedDeliveries = _deliveryTracker.UnregisterBridge(bridge);

        HashSet<string>? scopedDeliveries = null;
        if (ownedDeliveryIds is { Count: > 0 } || trackedDeliveries.Count > 0)
        {
            scopedDeliveries = new HashSet<string>(StringComparer.Ordinal);
            if (ownedDeliveryIds is not null) scopedDeliveries.UnionWith(ownedDeliveryIds);
            scopedDeliveries.UnionWith(trackedDeliveries);
        }

        if (!removedCurrent)
        {
            // Another bridge already replaced this one for itemId; only settle deliveries owned by this retiring instance.
            if (scopedDeliveries is { Count: > 0 })
            {
                AbortTasksForTarget(
                    itemId,
                    "The delegate session was closed before it answered.",
                    failed: false,
                    allOpenTasks: false,
                    wakeCaller: false,
                    onlyDeliveryIds: scopedDeliveries);
            }
            return;
        }

        ClearChildApproval(itemId);
        AbortTasksForTarget(
            itemId,
            "The delegate session was closed before it answered.",
            failed: false,
            allOpenTasks: false,
            wakeCaller: false,
            onlyDeliveryIds: scopedDeliveries);
        RaiseChanged(itemId);
    }

    public void ReportChildApproval(CollabBubbledApproval approval)
    {
        lock (_ledger.Gate)
        {
            _ledger.SetApproval(approval);
            foreach (var task in _ledger.Tasks.Values)
            {
                if (task.TargetItemId == approval.ChildItemId && task.Status == CollabTaskStatus.Running)
                {
                    _ledger.SetTaskStatus(task, CollabTaskStatus.WaitingApproval, $"Waiting approval: {approval.ToolTitle}");
                }
            }
        }
        _ledger.SignalWaiters();
        RaiseChangedForItems(CollabChangeKind.Topology, approval.ParentItemId, approval.ChildItemId);
    }

    public void ClearChildApproval(string childItemId, string? approvalId = null)
    {
        HashSet<string>? affectedParents = null;
        lock (_ledger.Gate)
        {
            var (cleared, hasRemaining) = _ledger.ClearApprovals(childItemId, approvalId);
            if (cleared.Count > 0)
            {
                affectedParents = new HashSet<string>(StringComparer.Ordinal);
                foreach (var existing in cleared)
                {
                    affectedParents.Add(existing.ParentItemId);
                }
            }
            // The task waits as long as any card of that child is still open.
            if (cleared.Count > 0 && !hasRemaining)
            {
                foreach (var task in _ledger.Tasks.Values)
                {
                    if (task.TargetItemId == childItemId && task.Status == CollabTaskStatus.WaitingApproval)
                    {
                        _ledger.SetTaskStatus(task, CollabTaskStatus.Running);
                    }
                }
            }
        }
        if (affectedParents is not null)
        {
            affectedParents.Add(childItemId);
            RaiseChangedForItems(CollabChangeKind.Topology, affectedParents);
        }
    }

    public IReadOnlyList<CollabBubbledApproval> GetBubbledApprovalsForParent(string parentItemId)
    {
        lock (_ledger.Gate)
        {
            return _ledger.Approvals.Values
                .Where(a => a.ParentItemId == parentItemId && !a.IsResolved)
                .ToList();
        }
    }

    public IReadOnlyList<ProjectItem> GetSpawnedChildren(string parentItemId)
    {
        if (_index.FindProjectOf(parentItemId) is not { } home) return [];
        // Children in the parent's own project first (sidebar order), then delegates on other computers.
        return _index.ItemsOf(home)
            .Concat(_index.Projects.Where(p => !ReferenceEquals(p, home)).SelectMany(_index.ItemsOf))
            .Where(i => string.Equals(i.ParentItemId, parentItemId, StringComparison.Ordinal))
            .ToList();
    }

    public string? HostNameOf(string itemId) =>
        _index.FindProjectOf(itemId) is { RemoteHost: { Length: > 0 } hostId } project && ProjectLocation.IsOnRemoteHost(project)
            ? _remoteHostsFactory?.Invoke()?.HostName(hostId) ?? hostId
            : null;

    /// <summary>This computer's name as paired devices see it (Settings → Remote), for "delegated from" labels.</summary>
    private string LocalDeviceName =>
        _settings.Current.Remote.DeviceName is { } named && !string.IsNullOrWhiteSpace(named) ? named.Trim() : Environment.MachineName;

    public IReadOnlyList<CollabThreadRecord> GetThreadsForItem(string itemId)
    {
        lock (_ledger.Gate)
        {
            return _ledger.GetThreadsForParticipant(itemId);
        }
    }

    public IReadOnlyList<CollabTaskRecord> GetTasksForItem(string itemId)
    {
        lock (_ledger.Gate)
        {
            return _ledger.Tasks.Values
                .Where(t => t.CallerItemId == itemId || t.TargetItemId == itemId)
                .OrderByDescending(t => t.CreatedAt)
                .ToList();
        }
    }

    public CollabThreadRecord? FindThread(string threadId)
    {
        lock (_ledger.Gate)
        {
            return _ledger.Threads.GetValueOrDefault(threadId);
        }
    }

    public bool IsRelevantChange(string observerItemId, string? changedItemId)
    {
        if (string.IsNullOrEmpty(changedItemId) || string.Equals(observerItemId, changedItemId, StringComparison.Ordinal))
        {
            return true;
        }
        var observer = _index.FindItem(observerItemId);
        if (observer is not null && string.Equals(observer.ParentItemId, changedItemId, StringComparison.Ordinal))
        {
            return true;
        }
        var changed = _index.FindItem(changedItemId);
        if (changed is not null && string.Equals(changed.ParentItemId, observerItemId, StringComparison.Ordinal))
        {
            return true;
        }
        lock (_ledger.Gate)
        {
            return _ledger.HasSharedThread(observerItemId, changedItemId)
                || _ledger.HasApproval(observerItemId, changedItemId);
        }
    }

    public IDisposable SubscribeItemChanges(string observerItemId, Action<string?, CollabChangeKind> handler)
    {
        if (string.IsNullOrEmpty(observerItemId))
        {
            return new ObserverSubscription(() => { });
        }
        lock (_observerGate)
        {
            if (!_itemObservers.TryGetValue(observerItemId, out var list))
            {
                list = [];
                _itemObservers[observerItemId] = list;
            }
            list.Add(handler);
        }
        return new ObserverSubscription(() =>
        {
            lock (_observerGate)
            {
                if (_itemObservers.TryGetValue(observerItemId, out var list))
                {
                    list.Remove(handler);
                    if (list.Count == 0) _itemObservers.Remove(observerItemId);
                }
            }
        });
    }

    private sealed class ObserverSubscription(Action dispose) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) dispose();
        }
    }

    /* ==================== Delivery Acceptance & Claiming ==================== */

    public bool TryAcceptCollabDelivery(string itemId, CollabDeliveryRequest request)
    {
        // Evaluate external freshness predicate OUTSIDE _ledger.Gate (No callbacks under lock).
        if (request.ShouldCommit is not null && !request.ShouldCommit())
        {
            return false;
        }

        var currentBridge = _sessions.Find(itemId);
        string? callerItemId = null;
        lock (_ledger.Gate)
        {
            var peek = _ledger.FindPendingForDelivery(itemId, request.ThreadId, request.TaskId, request.DeliveryId);
            callerItemId = peek?.CallerItemId;
        }

        // Snapshot caller terminal state OUTSIDE _ledger.Gate so stale check never calls external registries under lock.
        var callerTerminalSnapshot = !string.IsNullOrWhiteSpace(callerItemId)
            ? _terminalSessions?.Find(callerItemId)
            : null;

        bool accepted;
        lock (_ledger.Gate)
        {
            if (_ledger.FindPendingForDelivery(itemId, request.ThreadId, request.TaskId, request.DeliveryId) is { } pending)
            {
                accepted = AcceptPendingDeliveryLocked(itemId, pending, currentBridge, callerTerminalSnapshot, markDispatched: false);
            }
            else if (!string.IsNullOrWhiteSpace(request.DeliveryId) && _ledger.HasActiveWakeupByDeliveryId(itemId, request.DeliveryId))
            {
                accepted = true;
            }
            else if (!request.ExpectReply)
            {
                accepted = true;
            }
            else
            {
                accepted = false;
            }
        }

        if (!accepted && !string.IsNullOrWhiteSpace(request.DeliveryId))
        {
            _deliveryTracker.UntrackDelivery(currentBridge, request.DeliveryId);
        }
        return accepted;
    }

    public bool TryClaimCollabDelivery(string itemId, CollabTurnRef turn, Func<bool>? shouldDispatch = null)
    {
        // Evaluate external dispatch predicate OUTSIDE _ledger.Gate.
        if (shouldDispatch is not null && !shouldDispatch())
        {
            return false;
        }

        var currentBridge = _sessions.Find(itemId);
        string? callerItemId = null;
        lock (_ledger.Gate)
        {
            var peek = _ledger.FindPendingForDelivery(itemId, turn.ThreadId, turn.TaskId, turn.DeliveryId);
            callerItemId = peek?.CallerItemId;
        }
        var callerTerminalSnapshot = !string.IsNullOrWhiteSpace(callerItemId)
            ? _terminalSessions?.Find(callerItemId)
            : null;

        bool claimed;
        lock (_ledger.Gate)
        {
            if (!string.IsNullOrWhiteSpace(turn.DeliveryId))
            {
                var pending = _ledger.FindPendingForDelivery(itemId, turn.ThreadId, turn.TaskId, turn.DeliveryId);
                if (pending is not null)
                {
                    if (!pending.Accepted
                        && !AcceptPendingDeliveryLocked(itemId, pending, currentBridge, callerTerminalSnapshot, markDispatched: true))
                    {
                        claimed = false;
                    }
                    else if (IsPendingDeliverySupersededLocked(itemId, pending))
                    {
                        _ledger.RemovePending(itemId, pending);
                        claimed = false;
                    }
                    else
                    {
                        pending.Dispatched = true;
                        pending.Deferred = false;
                        _ledger.MarkDeliveryDispatched(itemId, turn.DeliveryId);
                        claimed = true;
                    }
                }
                else if (_ledger.HasActiveWakeupByDeliveryId(itemId, turn.DeliveryId))
                {
                    _ledger.MarkDeliveryDispatched(itemId, turn.DeliveryId);
                    claimed = true;
                }
                else if (_deliveryTracker.WasDispatched(turn.DeliveryId))
                {
                    // Already dispatched / claimed previously (e.g. Send Now steering or one-way delivery).
                    claimed = false;
                }
                else
                {
                    // If the task associated with this delivery was cancelled/finished, refuse to dispatch a stale prompt.
                    if (!string.IsNullOrWhiteSpace(turn.TaskId)
                        && _ledger.Tasks.TryGetValue(turn.TaskId, out var task)
                        && task.Status == CollabTaskStatus.Cancelled)
                    {
                        claimed = false;
                    }
                    else
                    {
                        claimed = true;
                    }
                }
            }
            else if (turn.HasIdentity)
            {
                var pending = _ledger.FindPendingForDelivery(itemId, turn.ThreadId, turn.TaskId, deliveryId: null);
                if (pending is not null)
                {
                    if (!pending.Accepted
                        && !AcceptPendingDeliveryLocked(itemId, pending, currentBridge, callerTerminalSnapshot, markDispatched: true))
                    {
                        claimed = false;
                    }
                    else
                    {
                        pending.Dispatched = true;
                        pending.Deferred = false;
                        claimed = true;
                    }
                }
                else if (!string.IsNullOrWhiteSpace(turn.TaskId)
                    && _ledger.Tasks.TryGetValue(turn.TaskId, out var task)
                    && task.Status == CollabTaskStatus.Cancelled)
                {
                    claimed = false;
                }
                else
                {
                    claimed = true;
                }
            }
            else
            {
                claimed = true;
            }
        }

        if (claimed)
        {
            _deliveryTracker.MarkDispatched(turn.DeliveryId);
        }
        else if (!string.IsNullOrWhiteSpace(turn.DeliveryId))
        {
            _deliveryTracker.UntrackDelivery(currentBridge, turn.DeliveryId);
        }
        return claimed;
    }

    public void ReleaseCollabDelivery(string itemId, string? deliveryId)
    {
        if (string.IsNullOrWhiteSpace(deliveryId)) return;
        lock (_ledger.Gate)
        {
            _ledger.RemoveActiveWakeupByDeliveryId(itemId, deliveryId);
        }
        _deliveryTracker.UntrackDelivery(_sessions.Find(itemId), deliveryId);
    }

    public bool IsInitialLaunchDeliveryCancelled(string itemId, CollabTurnRef turn)
    {
        if (!turn.HasIdentity) return false;
        lock (_ledger.Gate)
        {
            if (!string.IsNullOrWhiteSpace(turn.TaskId)
                && _ledger.Tasks.TryGetValue(turn.TaskId, out var task))
            {
                if (task.IsFinished) return true;
                if (!string.IsNullOrWhiteSpace(turn.DeliveryId)
                    && !_ledger.HasActivePendingDelivery(itemId, turn.DeliveryId, turn.ThreadId, turn.TaskId))
                {
                    return true;
                }
                return false;
            }
            if (!string.IsNullOrWhiteSpace(turn.DeliveryId))
            {
                return !_ledger.HasActivePendingDelivery(itemId, turn.DeliveryId, turn.ThreadId, turn.TaskId)
                    && !_ledger.HasActiveWakeupByDeliveryId(itemId, turn.DeliveryId);
            }
            return false;
        }
    }

    public bool HasUnfinishedDelegationsForTurn(string itemId, CollabTurnRef turn)
    {
        lock (_ledger.Gate)
        {
            if (!string.IsNullOrWhiteSpace(turn.ExternalTurnKey)
                && _ledger.HasUnfinishedExternalTurnChild(turn.ExternalTurnKey))
            {
                return true;
            }
            if (!string.IsNullOrWhiteSpace(turn.TaskId)
                && _ledger.HasUnfinishedChildTask(turn.TaskId))
            {
                return true;
            }
            if (_ledger.HasUnfinishedDeferredTurnChild(turn))
            {
                return true;
            }
            if (!string.IsNullOrWhiteSpace(turn.ThreadId))
            {
                var pending = _ledger.FindPendingForDelivery(itemId, turn.ThreadId, turn.TaskId, turn.DeliveryId);
                if (pending?.TaskId is { Length: > 0 } pendingTaskId && _ledger.HasUnfinishedChildTask(pendingTaskId))
                {
                    return true;
                }
            }
            return false;
        }
    }

    public void NotifyTurnDeferred(string itemId, CollabTurnRef turn)
    {
        if (!turn.HasIdentity) return;
        lock (_ledger.Gate)
        {
            _ledger.MarkPendingDeferred(itemId, turn.ThreadId, turn.TaskId, turn.DeliveryId);
        }
    }

    /// <summary>Asks the host turn's own session to publish its final answer once its last child task finished.</summary>
    private void FlushReadyDeferredTurns()
    {
        List<DeferredTurnOwner> ready;
        lock (_ledger.Gate)
        {
            ready = _ledger.TakeReadyDeferredTurns();
        }
        foreach (var owner in ready)
        {
            if (_sessions.Find(owner.CallerItemId) is { } bridge)
            {
                bridge.NotifyDeferredTurnReady(owner.Turn);
            }
        }
    }

    /// <summary>
    /// Marks <paramref name="pending"/> accepted ONLY after validating that it is not stale.
    /// Must be called under <c>_ledger.Gate</c> with <paramref name="callerTerminalSnapshot"/> read beforehand.
    /// </summary>
    private bool AcceptPendingDeliveryLocked(
        string targetItemId,
        PendingExpectation pending,
        object? bridgeOwner,
        TerminalSession? callerTerminalSnapshot,
        bool markDispatched)
    {
        if (pending.Accepted)
        {
            if (markDispatched)
            {
                pending.Dispatched = true;
                _ledger.RecordDispatchedDelivery(targetItemId, pending.ThreadId, pending.AcceptedSeq);
            }
            return true;
        }
        if (pending.SettledExplicitly)
        {
            return false;
        }

        // Check staleness BEFORE mutating pending.Accepted so rejected deliveries never remain corrupted.
        if (IsStaleUnacceptedDeliveryLocked(targetItemId, pending, callerTerminalSnapshot))
        {
            _ledger.RemovePending(targetItemId, pending);
            _ledger.RemoveActiveWakeupByDeliveryId(targetItemId, pending.DeliveryId);
            return false;
        }

        pending.Accepted = true;
        pending.AcceptedSeq = _ledger.RecordAcceptedDelivery(targetItemId, pending.ThreadId, markDispatched);
        if (markDispatched)
        {
            pending.Dispatched = true;
        }
        if (!string.IsNullOrWhiteSpace(pending.ThreadId))
        {
            pending.AcceptedThreadRevision = _ledger.GetThreadTurnRevision(pending.ThreadId);
        }
        if (bridgeOwner is not null)
        {
            pending.BridgeOwner = bridgeOwner;
        }

        List<string>? reopenedTaskIds = null;
        if (pending.ReopenCompletedTask && pending.TaskId is { Length: > 0 } reopenTaskId
            && _ledger.Tasks.TryGetValue(reopenTaskId, out var taskToReopen)
            && CanReopenSettledTask(taskToReopen, pending))
        {
            _ledger.SetTaskStatus(taskToReopen, CollabTaskStatus.Running, "Follow-up accepted");
            (reopenedTaskIds ??= []).Add(taskToReopen.TaskId);
        }
        else if (pending.ReopenCompletedTask && pending.ThreadId is { Length: > 0 } reopenThreadId)
        {
            foreach (var t in _ledger.Tasks.Values)
            {
                if (t.ThreadId == reopenThreadId && t.TargetItemId == targetItemId && CanReopenSettledTask(t, pending))
                {
                    _ledger.SetTaskStatus(t, CollabTaskStatus.Running, "Follow-up accepted");
                    (reopenedTaskIds ??= []).Add(t.TaskId);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(pending.CallerTerminalLinkId))
        {
            if (pending.TransferCallerTerminalOwnership && pending.TaskId is { Length: > 0 } ownedTaskId)
            {
                _ledger.SetCallerTerminalLink(ownedTaskId, pending.CallerTerminalLinkId);
            }
            if (reopenedTaskIds is not null)
            {
                // The accepted successor now owns the task it reopened, so closing that link cancels it too.
                foreach (var reopenedTaskId in reopenedTaskIds)
                {
                    _ledger.SetCallerTerminalLink(reopenedTaskId, pending.CallerTerminalLinkId);
                }
            }
        }

        return true;
    }

    /// <summary>A follow-up reopens a completed task, or one its caller's terminal retirement cancelled for a successor link.</summary>
    private bool CanReopenSettledTask(CollabTaskRecord task, PendingExpectation pending) =>
        task.Status == CollabTaskStatus.Completed
        || (task.Status == CollabTaskStatus.Cancelled
            && _ledger.CanReopenFromCallerTerminalRetirement(task.TaskId, pending.CallerTerminalLinkId));

    private bool IsStaleUnacceptedDeliveryLocked(
        string targetItemId,
        PendingExpectation pending,
        TerminalSession? callerTerminalSnapshot)
    {
        if (pending.ExpectedInitialTaskOwnershipEpoch is { } expectedEpoch
            && pending.TaskId is { Length: > 0 } taskId)
        {
            if (!_ledger.Tasks.TryGetValue(taskId, out var task)) return true;
            if (task.IsFinished)
            {
                if (string.IsNullOrWhiteSpace(pending.CallerTerminalLinkId)
                    || !_ledger.CanReopenFromCallerTerminalRetirement(taskId, pending.CallerTerminalLinkId))
                {
                    return true;
                }
            }
            if (_ledger.GetTaskOwnershipEpoch(taskId) != expectedEpoch)
            {
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(pending.CallerTerminalLinkId))
        {
            if (IsCallerTerminalLinkRetired(pending.CallerTerminalSession, pending.CallerTerminalLinkId, callerTerminalSnapshot))
            {
                return true;
            }
        }

        if (pending.DispatchedAcceptedSeq > 0
            && _ledger.HasNewerAcceptedDelivery(targetItemId, pending.ThreadId, pending.DispatchedAcceptedSeq))
        {
            return true;
        }

        if (pending.WakeupSeq is not null
            && !string.IsNullOrWhiteSpace(pending.DeliveryId)
            && !_ledger.HasActiveWakeupByDeliveryId(targetItemId, pending.DeliveryId))
        {
            return true;
        }

        return false;
    }

    private static bool IsCallerTerminalLinkRetired(
        object? expectedSession,
        string callerTerminalLinkId,
        TerminalSession? currentSession)
    {
        if (currentSession is null) return expectedSession is not null;
        if (expectedSession is not null && !ReferenceEquals(expectedSession, currentSession)) return true;
        return !string.Equals(currentSession.CurrentLinkId, callerTerminalLinkId, StringComparison.Ordinal);
    }

    private bool IsPendingDeliverySupersededLocked(string targetItemId, PendingExpectation pending)
    {
        if (pending.SettledExplicitly) return true;
        if (!string.IsNullOrWhiteSpace(pending.ThreadId)
            && pending.AcceptedThreadRevision is { } rev
            && _ledger.GetThreadTurnRevision(pending.ThreadId) > rev)
        {
            return true;
        }
        return _ledger.HasNewerAcceptedPendingOnDifferentBridge(targetItemId, pending.ThreadId, pending);
    }

    /* ==================== Peer & Agent Discovery ==================== */

    public IReadOnlyList<CollabPeerInfo> ListPeers(string callerItemId, string scope = "group")
    {
        var visibleProjects = ResolveVisibleProjects(callerItemId, scope);
        var result = new List<CollabPeerInfo>();
        foreach (var project in visibleProjects)
        {
            foreach (var item in _index.ItemsOf(project))
            {
                if (item.Kind is not (ProjectItemKind.Agent or ProjectItemKind.Terminal)) continue;
                var agentId = item.AgentId ?? "terminal";
                var agentName = item.AgentId is not null ? (_catalog.Find(item.AgentId)?.Name ?? item.AgentId) : "Terminal";
                var surface = item.Kind == ProjectItemKind.Agent && item.Surface == AgentSurface.Gui ? "gui" : "terminal";
                var status = DescribeStatus(item.Id);
                var cwd = string.IsNullOrWhiteSpace(item.WorkingDirectory) ? project.Path : item.WorkingDirectory!;
                var branch = item.WorkspaceId is { } wid ? _index.FindWorkspace(project, wid)?.Branch : null;
                var summary = BuildOneLineSummary(item.Id);
                result.Add(new CollabPeerInfo(
                    item.Id,
                    agentId,
                    agentName,
                    item.DisplayTitle,
                    surface,
                    status,
                    cwd,
                    branch,
                    item.ParentItemId,
                    item.CollabIsolation,
                    summary));
            }
        }
        var remotes = RemoteHosts;
        foreach (var project in VisibleRemoteProjects())
        {
            var hostName = remotes!.HostName(project.RemoteHost!);
            foreach (var item in _index.ItemsOf(project))
            {
                if (item.Kind is not (ProjectItemKind.Agent or ProjectItemKind.Terminal)) continue;
                result.Add(new CollabPeerInfo(
                    item.Id,
                    item.AgentId ?? "terminal",
                    item.AgentId is not null ? (_catalog.Find(item.AgentId)?.Name ?? item.AgentId) : "Terminal",
                    item.DisplayTitle,
                    "remote",
                    DescribeStatus(item.Id),
                    project.Path,
                    null,
                    item.ParentItemId,
                    item.CollabIsolation,
                    BuildOneLineSummary(item.Id),
                    hostName));
            }
        }
        return result;
    }

    private ICollabRemoteHosts? RemoteHosts =>
        _settings.Current.Agents.Collab.AllowRemoteHosts ? _remoteHostsFactory?.Invoke() : null;

    /// <summary>Projects on paired hosts that the user added to this computer's sidebar; their sessions are reachable peers.</summary>
    private IReadOnlyList<Project> VisibleRemoteProjects() =>
        RemoteHosts is null
            ? []
            : _index.Projects.Where(p => ProjectLocation.IsOnRemoteHost(p) && p.RemoteHost is { Length: > 0 } && p.RemoteId is { Length: > 0 }).ToList();

    public IReadOnlyList<CollabAvailableAgentInfo> ListAvailableAgents()
    {
        var installedIds = new HashSet<string>(_scanner.Current.Installations.Select(i => i.AgentId), StringComparer.OrdinalIgnoreCase);
        var settings = _settings.Current.Agents;
        var list = new List<CollabAvailableAgentInfo>();

        foreach (var def in _catalog.Definitions)
        {
            if (!settings.ProfileOf(def.Id).Enabled) continue;
            // Show installed agents first (and always allow known scanned ones; when no scan ran yet in tests, include verified catalog items).
            if (installedIds.Count > 0 && !installedIds.Contains(def.Id)) continue;
            var surface = AgentSurfaceResolver.Resolve(def, settings, acpAvailable: true);
            var aliases = ExtraAliases.TryGetValue(def.Id, out var a) ? a : [def.Id];
            list.Add(new CollabAvailableAgentInfo(
                def.Id,
                def.Name,
                def.SupportsAcp,
                surface == AgentSurface.Gui ? "gui" : "terminal",
                aliases));
        }
        return list;
    }

    public string? ResolveAgentAlias(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        var needle = input.Trim().TrimStart('@');
        if (_catalog.Find(needle) is { } exact) return exact.Id;

        foreach (var (agentId, aliases) in ExtraAliases)
        {
            if (aliases.Any(a => string.Equals(a, needle, StringComparison.OrdinalIgnoreCase))
                && _catalog.Find(agentId) is not null)
            {
                return agentId;
            }
        }
        var byName = _catalog.Definitions.FirstOrDefault(d =>
            string.Equals(d.Name, needle, StringComparison.OrdinalIgnoreCase)
            || d.Name.Contains(needle, StringComparison.OrdinalIgnoreCase));
        return byName?.Id;
    }

    public string FormatMentionContextBlock(string callerItemId, IReadOnlyList<CollabMentionReference> mentions)
    {
        if (mentions.Count == 0) return "";
        var sb = new StringBuilder();
        sb.AppendLine();
        sb.AppendLine("<octopus-mentions>");
        var order = 0;
        foreach (var m in mentions)
        {
            if (m.Kind == "session")
            {
                var status = DescribeStatus(m.TargetId);
                var item = _index.FindItem(m.TargetId);
                var surface = item?.Surface == AgentSurface.Gui ? "gui" : "terminal";
                sb.Append("  <session order=\"").Append(++order)
                  .Append("\" id=\"").Append(EscapeXml(m.TargetId))
                  .Append("\" label=\"").Append(EscapeXml(m.DisplayLabel))
                  .Append("\" agent=\"").Append(EscapeXml(m.AgentId ?? item?.AgentId ?? "terminal"))
                  .Append("\" surface=\"").Append(surface)
                  .Append("\" status=\"").Append(status).Append('"');
                if (!string.IsNullOrWhiteSpace(m.Branch))
                {
                    sb.Append(" branch=\"").Append(EscapeXml(m.Branch)).Append('"');
                }
                sb.AppendLine(" />");
            }
            else if (m.Kind == "agent")
            {
                sb.Append("  <agent order=\"").Append(++order)
                  .Append("\" id=\"").Append(EscapeXml(m.TargetId))
                  .Append("\" label=\"").Append(EscapeXml(m.DisplayLabel))
                  .AppendLine("\" action=\"delegate_or_spawn\" />");
            }
        }
        if (order > 1)
        {
            sb.AppendLine("  <!-- The user addressed these participants inline (each label appears verbatim in the message). Give each the part the sentence assigns to it, dispatch them in parallel, then await_events for their results. -->");
        }
        sb.AppendLine("  <!-- Use octopus-collab MCP tools: send_message(target_session_id, ...) or read_session(target_session_id) for <session>, and delegate_task(target, goal) for <agent>. -->");
        sb.Append("</octopus-mentions>");
        return sb.ToString();
    }

    public async Task<CollabThreadRecord?> SendUserDirectMessageAsync(string fromItemId, string targetItemId, string text, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var res = await SendMessageInternalAsync(
            callerItemId: fromItemId,
            targetItemId: targetItemId,
            message: text.Trim(),
            threadId: null,
            title: TruncateTitle(text.Trim()),
            expectReply: false,
            maxTurnsOverride: null,
            isDirectUserRelay: true,
            ct: ct).ConfigureAwait(false);
        return res.Thread;
    }

    public async Task<CollabThreadRecord?> SendUserBroadcastAsync(string fromItemId, IReadOnlyList<string> targetItemIds, string text, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var targets = targetItemIds
            .Where(id => !string.IsNullOrWhiteSpace(id) && !string.Equals(id, fromItemId, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (targets.Count == 0) return null;
        if (targets.Count == 1) return await SendUserDirectMessageAsync(fromItemId, targets[0], text, ct).ConfigureAwait(false);

        var body = text.Trim();
        var labels = targets.Select(id => _index.FindItem(id) is { } item ? "@" + FormatCallerLabel(item) : id).ToList();
        // Every delivery counts as a hop; widen the new thread's budget so the fan-out itself does not eat the replies'.
        var defaultMaxHops = _policy.DefaultMaxHops;
        CollabThreadRecord? thread = null;
        for (var i = 0; i < targets.Count; i++)
        {
            var others = labels.Where((_, j) => j != i);
            var message = $"{body}\n\n(Also addressed in this message: {string.Join(", ", others)}.)";
            var res = await SendMessageInternalAsync(
                callerItemId: fromItemId,
                targetItemId: targets[i],
                message: message,
                threadId: thread?.ThreadId,
                title: TruncateTitle(body),
                expectReply: false,
                maxTurnsOverride: thread is null ? defaultMaxHops + targets.Count - 1 : null,
                isDirectUserRelay: true,
                ct: ct).ConfigureAwait(false);
            thread ??= res.Thread;
        }
        return thread;
    }

    public async Task<bool> InterjectInThreadAsync(string threadId, string text, bool extendBudget = false, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        List<string> participants;
        int round;
        lock (_ledger.Gate)
        {
            if (!_ledger.Threads.TryGetValue(threadId, out var thread)) return false;
            if (extendBudget)
            {
                thread.MaxHops = Math.Min(CollabSettings.MaxAllowedNegotiationHops, thread.MaxHops + 4);
                if (thread.Status == CollabThreadStatus.PausedBudget) _ledger.SetThreadStatus(thread, CollabThreadStatus.Active);
            }
            round = thread.Hops;
            _ledger.AppendMessage(thread, new CollabMessageRecord
            {
                MessageId = _ledger.NextId("msg"),
                ThreadId = threadId,
                FromItemId = "user",
                FromLabel = "User",
                Round = round,
                Text = text.Trim(),
                IsUserInterjection = true,
            });
            participants = [.. thread.ParticipantItemIds];
        }

        var envelope = CollabEnvelope.Interjection(threadId, text);
        foreach (var pid in participants)
        {
            await DeliverEnvelopeAsync(pid, envelope, threadId, taskId: null, expectReply: false, callerItemId: "user", ct).ConfigureAwait(false);
        }
        _ledger.SignalWaiters();
        RaiseChangedForItems(CollabChangeKind.Topology, participants);
        return true;
    }

    /* ==================== MCP Tool Dispatch ==================== */

    public async Task<JsonObject> CallToolAsync(string callerItemId, string toolName, JsonObject? arguments, CancellationToken cancellationToken)
    {
        if (!_settings.Current.Agents.Collab.Enabled)
        {
            return ToolError("Multi-agent collaboration is currently disabled in Octopus Settings → Agents.");
        }

        if (_tools.Find(toolName) is not { } tool)
        {
            return CollabToolResult.Error($"Unknown collaboration tool: {toolName}");
        }
        return await tool.CallAsync(this, callerItemId, new CollabToolArgs(arguments), cancellationToken).ConfigureAwait(false);
    }

    public JsonArray ListTools() => _tools.Schemas();

    /// <summary>
    /// Whether this host can substantiate a strict isolation boundary for a delegate. It offers worktree, read_only and
    /// shared workspaces, none of which it can prove confines the child process, so the capability stays false.
    /// </summary>
    private const bool HostCanSubstantiateStrictIsolation = false;

    /// <summary>
    /// Strict isolation is opt-in and refused when the host cannot substantiate it. Ordinary worktree and read_only
    /// isolation remain best-effort and are never reported or accepted as strict confinement.
    /// </summary>
    public JsonObject DescribeCapabilities() => new()
    {
        ["strict_isolation"] = HostCanSubstantiateStrictIsolation,
    };

    public CollabIsolationMode DefaultIsolation => _settings.Current.Agents.Collab.DefaultIsolation;

    public IReadOnlyList<CollabRemoteProjectInfo> ListRemoteProjects()
    {
        if (RemoteHosts is not { } remotes) return [];
        return [.. VisibleRemoteProjects().Select(p => new CollabRemoteProjectInfo(p.Id, p.Name, remotes.HostName(p.RemoteHost!), p.Path))];
    }

    public async Task<JsonObject> ReadSessionAsync(string callerItemId, string targetSessionId, int maxTurns, CancellationToken ct)
    {
        var targetId = targetSessionId;
        if (string.IsNullOrWhiteSpace(targetId))
        {
            return ToolError("target_session_id is required.");
        }
        if (!IsPeerVisible(callerItemId, targetId))
        {
            return ToolError($"Session '{targetId}' is not found in your current project or merged workspace group.");
        }

        var item = _index.FindItem(targetId)!;
        if (_index.FindProjectOf(targetId) is { } targetProject && ProjectLocation.IsOnRemoteHost(targetProject))
        {
            await _sessions.EnsureAsync(targetProject, item, ct).ConfigureAwait(false);
        }
        var summary = ReadSessionContent(item, maxTurns);

        CancelStaleWakeupsForPeer(callerItemId, targetId);

        return ToolOk(new JsonObject
        {
            ["session_id"] = item.Id,
            ["agent_id"] = item.AgentId ?? "terminal",
            ["title"] = item.DisplayTitle,
            ["surface"] = item.Surface == AgentSurface.Gui ? "gui" : "terminal",
            ["status"] = DescribeStatus(item.Id),
            ["summary"] = summary,
        });
    }

    public async Task<JsonObject> DelegateTaskAsync(string callerItemId, CollabDelegateRequest request, CancellationToken ct)
    {
        var target = request.Target;
        var goal = request.Goal;
        if (string.IsNullOrWhiteSpace(target) || string.IsNullOrWhiteSpace(goal))
        {
            return ToolError("Both 'target' and 'goal' are required.");
        }
        // The guard runs before target resolution, reuse, remote connection, worktree creation or any process/UI side
        // effect, and never degrades a strict request into worktree, read_only or shared.
        if (request.StrictIsolation && !HostCanSubstantiateStrictIsolation)
        {
            return ToolError("""{"error":"isolation_unavailable","message":"Strict isolation was requested, but this host cannot guarantee that a delegate stays inside its workspace. Worktree, read_only and shared isolation are best-effort. Retry with strict_isolation omitted or false if best-effort isolation is acceptable."}""");
        }

        if (_budgetGuard is not null)
        {
            var callerProjectPath = _index.FindProjectOf(callerItemId)?.Path;
            var budgetDecision = _budgetGuard.CheckLaunch(ResolveAgentAlias(target) ?? target, callerProjectPath, isBackground: true, consumeOneTimeBypass: false);
            if (!budgetDecision.Allowed)
            {
                return ToolError($"Usage budget limit reached: {budgetDecision.BlockedReason}");
            }
        }

        var collabCfg = _settings.Current.Agents.Collab;
        var depth = ComputeDelegationDepth(callerItemId);
        if (depth >= _policy.MaxDelegationDepth)
        {
            return ToolError($"Delegation depth limit ({_policy.MaxDelegationDepth}) reached; complete the task directly or ask the user.");
        }

        // Snapshot caller ownership context before acquiring _ledger.Gate.
        var callerActiveTurn = ReadCallerActiveTurn(callerItemId);
        var callerTerminal = _terminalSessions?.Find(callerItemId);
        var callerTerminalLinkId = callerTerminal?.CurrentLinkId;

        // Case 1: Target matches an existing visible session id -> route directly into that session.
        if (_index.FindItem(target) is { } existingItem && IsPeerVisible(callerItemId, existingItem.Id))
        {
            if (existingItem.Id == callerItemId)
            {
                return ToolError("Cannot delegate a task to yourself.");
            }
            var title = request.Title ?? TruncateTitle(goal);
            var taskId = _ledger.NextId("task");
            var threadId = _ledger.NextId("t");
            var taskRecord = new CollabTaskRecord
            {
                TaskId = taskId,
                CallerItemId = callerItemId,
                TargetItemId = existingItem.Id,
                TargetAgentId = existingItem.AgentId ?? "terminal",
                Title = title,
                Goal = goal,
                Isolation = CollabIsolationMode.Shared,
                ThreadId = threadId,
                Status = CollabTaskStatus.Running,
                LatestActivity = "Dispatched to existing session",
            };
            lock (_ledger.Gate)
            {
                _ledger.Add(taskRecord);
                RecordDelegatedChildOwnershipLocked(callerItemId, taskId, callerActiveTurn, callerTerminalLinkId);
            }
            (bool Succeeded, CollabThreadRecord? Thread, string? Error) sent;
            try
            {
                sent = await SendMessageInternalAsync(
                    callerItemId,
                    existingItem.Id,
                    CollabEnvelope.TaskBody(taskId, goal, request.ContextFiles),
                    threadId: threadId,
                    title: title,
                    expectReply: true,
                    maxTurnsOverride: null,
                    isDirectUserRelay: false,
                    taskId: taskId,
                    ct: ct).ConfigureAwait(false);
            }
            catch
            {
                lock (_ledger.Gate)
                {
                    if (_ledger.Tasks.TryGetValue(taskId, out var existing) && !existing.IsFinished)
                    {
                        _ledger.RemoveTask(taskId);
                        _ledger.RemoveThread(threadId);
                    }
                }
                RaiseChanged(callerItemId);
                throw;
            }
            if (!sent.Succeeded)
            {
                var wasCancelled = false;
                lock (_ledger.Gate)
                {
                    if (_ledger.Tasks.TryGetValue(taskId, out var existing) && existing.IsFinished)
                    {
                        wasCancelled = existing.Status == CollabTaskStatus.Cancelled;
                    }
                    else
                    {
                        _ledger.RemoveTask(taskId);
                        _ledger.RemoveThread(threadId);
                    }
                }
                RaiseChanged(callerItemId);
                return ToolError(wasCancelled
                    ? "Task was cancelled before delivery completed."
                    : (sent.Error ?? "Failed to deliver task to existing session."));
            }
            CollabTaskStatus currentStatus;
            lock (_ledger.Gate)
            {
                currentStatus = _ledger.Tasks.TryGetValue(taskId, out var current) ? current.Status : taskRecord.Status;
            }
            RaiseChangedForItems(CollabChangeKind.Topology, callerItemId, existingItem.Id);
            return ToolOk(new JsonObject
            {
                ["task_id"] = taskId,
                ["session_id"] = existingItem.Id,
                ["thread_id"] = sent.Thread?.ThreadId ?? threadId,
                ["reused_existing_session"] = true,
                ["status"] = currentStatus.ToString().ToLowerInvariant(),
            });
        }

        // Case 2: Spawn a new child agent session nested under callerItemId.
        var agentId = ResolveAgentAlias(target);
        if (agentId is null || _catalog.Find(agentId) is not { } definition)
        {
            return ToolError($"Unknown target session or agent '{target}'. Call list_peers to see valid session_ids and available agents.");
        }

        if (request.ProjectId is { Length: > 0 } projectId)
        {
            var remoteProject = VisibleRemoteProjects().FirstOrDefault(p => p.Id == projectId);
            if (remoteProject is not null)
            {
                return await DelegateToRemoteAsync(callerItemId, remoteProject, definition, request, callerActiveTurn, callerTerminalLinkId, ct).ConfigureAwait(false);
            }
            if (_index.FindProjectOf(callerItemId)?.Id != projectId)
            {
                return ToolError($"project_id '{projectId}' is neither a remote project from list_peers nor your own project.");
            }
        }

        var callerProject = _index.FindProjectOf(callerItemId);
        var callerItem = _index.FindItem(callerItemId);
        if (callerProject is null || callerItem is null)
        {
            return ToolError("Caller session project could not be resolved.");
        }
        if (!ProjectLocation.CanRunAgents(callerProject))
        {
            return ToolError("Agents cannot be spawned inside this remote/SSH project.");
        }

        var isolation = ParseIsolation(request.Isolation) ?? collabCfg.DefaultIsolation;
        var isolationKey = IsolationToKey(isolation);
        var requestedSurface = ParseSurface(request.Surface);
        var resolvedSurface = AgentSurfaceResolver.Resolve(
            definition,
            _settings.Current.Agents,
            requestedSurface,
            acpAvailable: ProjectLocation.IsOnThisComputer(callerProject));

        if (resolvedSurface == AgentSurface.Terminal && !collabCfg.EnableTerminalBridge)
        {
            return ToolError($"Agent '{definition.Name}' resolves to Terminal mode, but Terminal CLI collaboration bridge is disabled in settings.");
        }

        var trimmedGoal = goal.Trim();
        CollabTaskRecord? dup;
        lock (_ledger.Gate)
        {
            dup = _ledger.Tasks.Values.FirstOrDefault(t =>
                !t.IsFinished
                && t.CallerItemId == callerItemId
                && string.Equals(t.TargetAgentId, definition.Id, StringComparison.OrdinalIgnoreCase)
                && t.Isolation == isolation
                && string.Equals(t.Goal.Trim(), trimmedGoal, StringComparison.Ordinal));
        }
        if (dup is not null
            && _index.FindItem(dup.TargetItemId) is { } dupItem
            && _index.FindProjectOf(dup.TargetItemId) is { } dupProject)
        {
            await InvokeOnUiAsync(() =>
            {
                var control = _tabRegistryFactory?.Invoke()?.GetOrCreate(dupProject, dupItem);
                if (control is AgentGui.AgentGuiTabView guiView)
                {
                    guiView.EnsureStarted();
                }
                else if (control is Terminals.TerminalTabView termView)
                {
                    termView.EnsureStarted(startWhenHidden: true);
                }
            }).ConfigureAwait(false);
            return ToolOk(new JsonObject
            {
                ["task_id"] = dup.TaskId,
                ["session_id"] = dup.TargetItemId,
                ["thread_id"] = dup.ThreadId,
                ["agent_id"] = dup.TargetAgentId,
                ["title"] = dup.Title,
                ["status"] = dup.Status.ToString().ToLowerInvariant(),
                ["deduplicated"] = true,
                ["note"] = "An identical task is already running on this agent; wait for it with await_events or cancel it with cancel_task before re-delegating.",
            });
        }

        var taskIdNew = _ledger.NextId("task");
        var threadIdNew = _ledger.NextId("t");
        var initialDeliveryId = _ledger.NextId("dlv");
        var taskTitle = request.Title?.Trim();
        if (string.IsNullOrWhiteSpace(taskTitle))
        {
            taskTitle = $"{definition.Name} · {TruncateTitle(goal, 28)}";
        }

        // Resolve working directory & optional Git Worktree isolation.
        var targetWorkspaceId = callerItem.WorkspaceId;
        var targetCwd = string.IsNullOrWhiteSpace(callerItem.WorkingDirectory) ? callerProject.Path : callerItem.WorkingDirectory!;
        string? worktreeBranch = null;
        string? worktreeNote = null;

        if (isolation == CollabIsolationMode.Worktree)
        {
            var wm = _workspaceManagerFactory?.Invoke();
            if (wm is not null)
            {
                var branchSuffix = $"{definition.Id}-{taskIdNew[^4..]}";
                var branchName = $"collab/{branchSuffix}";
                try
                {
                    var wtResult = await wm.CreateAsync(
                        callerProject,
                        new CreateWorkspaceRequest(
                            CreateBranch: true,
                            BranchName: branchName,
                            BaseRef: null,
                            IsRemoteBranch: false,
                            Task: null,
                            InjectTaskPrompt: false,
                            AfterCreate: WorkspaceAfterCreate.None),
                        ct).ConfigureAwait(false);
                    if (wtResult.Succeeded && wtResult.Workspace is { } ws)
                    {
                        targetWorkspaceId = ws.Id;
                        targetCwd = ws.Path;
                        worktreeBranch = ws.Branch;
                    }
                    else
                    {
                        worktreeNote = $"Worktree unavailable ({wtResult.Error ?? "not a git repo"}); fell back to shared workspace.";
                        isolation = CollabIsolationMode.Shared;
                        isolationKey = IsolationToKey(isolation);
                    }
                }
                catch (Exception ex)
                {
                    worktreeNote = $"Worktree creation failed ({ex.Message}); fell back to shared workspace.";
                    isolation = CollabIsolationMode.Shared;
                    isolationKey = IsolationToKey(isolation);
                }
            }
            else
            {
                worktreeNote = "WorkspaceManager unavailable; fell back to shared workspace.";
                isolation = CollabIsolationMode.Shared;
                isolationKey = IsolationToKey(isolation);
            }
        }

        var callerLabel = FormatCallerLabel(callerItem);
        var contextFiles = request.ContextFiles;
        var initialPrompt = CollabEnvelope.Delegation(
            taskIdNew, threadIdNew, callerLabel, goal, contextFiles,
            worktreeBranch: worktreeBranch, readOnly: isolation == CollabIsolationMode.ReadOnly);

        var childItem = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = definition.Id,
            Title = taskTitle,
            Surface = resolvedSurface,
            WorkspaceId = targetWorkspaceId,
            WorkingDirectory = targetCwd,
            ParentItemId = callerItemId,
            CollabIsolation = isolationKey,
            Launch = new AgentLaunchOptions
            {
                Model = request.Model,
                Effort = request.Effort,
                Permission = isolation == CollabIsolationMode.ReadOnly ? PermissionModes.Plan : null,
                Surface = resolvedSurface,
                Prompt = initialPrompt,
                CollabThreadId = threadIdNew,
                CollabTaskId = taskIdNew,
                CollabDeliveryId = initialDeliveryId,
            },
        };

        var thread = new CollabThreadRecord
        {
            ThreadId = threadIdNew,
            Title = taskTitle,
            InitiatorItemId = callerItemId,
            ParticipantItemIds = [callerItemId, childItem.Id],
            Hops = 1,
            MaxHops = _policy.DefaultMaxHops,
            Messages =
            [
                new CollabMessageRecord
                {
                    MessageId = _ledger.NextId("msg"),
                    ThreadId = threadIdNew,
                    FromItemId = callerItemId,
                    FromLabel = callerLabel,
                    FromAgentId = callerItem.AgentId,
                    ToItemId = childItem.Id,
                    ToLabel = taskTitle,
                    Round = 1,
                    Text = goal,
                },
            ],
        };

        var record = new CollabTaskRecord
        {
            TaskId = taskIdNew,
            CallerItemId = callerItemId,
            TargetItemId = childItem.Id,
            TargetAgentId = definition.Id,
            Title = taskTitle,
            Goal = goal,
            Isolation = isolation,
            WorktreeBranch = worktreeBranch,
            WorktreePath = worktreeBranch is not null ? targetCwd : null,
            ThreadId = threadIdNew,
            Status = CollabTaskStatus.Running,
            LatestActivity = $"Starting {definition.Name} ({resolvedSurface})",
        };

        lock (_ledger.Gate)
        {
            _ledger.Add(thread);
            _ledger.Add(record);
            RecordDelegatedChildOwnershipLocked(callerItemId, taskIdNew, callerActiveTurn, callerTerminalLinkId);
            var initialPending = new PendingExpectation(
                callerItemId,
                taskIdNew,
                threadIdNew,
                DateTimeOffset.UtcNow,
                deliveryId: initialDeliveryId)
            {
                Accepted = true,
                AcceptedSeq = _ledger.RecordAcceptedDelivery(childItem.Id, threadIdNew),
                AcceptedThreadRevision = _ledger.GetThreadTurnRevision(threadIdNew),
            };
            _ledger.EnqueuePending(childItem.Id, initialPending);
            _ledger.SetTaskOwnerDelivery(taskIdNew, initialDeliveryId);
        }

        // Mount the spawned agent underneath its parent in the sidebar and start its session behind the scenes.
        await InvokeOnUiAsync(() =>
        {
            _projects.AddItem(callerProject, childItem, activate: false);
            var control = _tabRegistryFactory?.Invoke()?.GetOrCreate(callerProject, childItem);
            if (control is AgentGui.AgentGuiTabView guiView)
            {
                guiView.EnsureStarted();
            }
            else if (control is Terminals.TerminalTabView termView)
            {
                termView.EnsureStarted(startWhenHidden: true);
            }
        }).ConfigureAwait(false);

        RaiseChangedForItems(CollabChangeKind.Topology, callerItemId, childItem.Id);

        var response = new JsonObject
        {
            ["task_id"] = taskIdNew,
            ["session_id"] = childItem.Id,
            ["thread_id"] = threadIdNew,
            ["agent_id"] = definition.Id,
            ["title"] = taskTitle,
            ["surface"] = resolvedSurface == AgentSurface.Gui ? "gui" : "terminal",
            ["isolation"] = isolationKey,
            ["working_directory"] = targetCwd,
            ["status"] = "running",
        };
        if (worktreeBranch is not null) response["worktree_branch"] = worktreeBranch;
        if (worktreeNote is not null) response["note"] = worktreeNote;
        return ToolOk(response);
    }

    public async Task<JsonObject> SendMessageAsync(string callerItemId, CollabSendRequest request, CancellationToken ct)
    {
        var targetId = request.TargetSessionId;
        var message = request.Message;
        if (string.IsNullOrWhiteSpace(targetId) || string.IsNullOrWhiteSpace(message))
        {
            return ToolError("Both 'target_session_id' and 'message' are required.");
        }
        var threadId = request.ThreadId;
        var title = request.Title;
        var expectReply = request.ExpectReply;
        var maxTurns = request.MaxTurns;

        var sent = await SendMessageInternalAsync(
            callerItemId, targetId, message, threadId, title, expectReply, maxTurns, isDirectUserRelay: false, ct: ct).ConfigureAwait(false);

        if (!sent.Succeeded)
        {
            return ToolError(sent.Error ?? "Message delivery failed.");
        }

        return ToolOk(new JsonObject
        {
            ["thread_id"] = sent.Thread!.ThreadId,
            ["target_session_id"] = targetId,
            ["round"] = sent.Thread.Hops,
            ["max_hops"] = sent.Thread.MaxHops,
            ["status"] = "delivered",
            ["expect_reply"] = expectReply,
        });
    }

    public async Task<JsonObject> ReplyThreadAsync(string callerItemId, string threadId, string message, string status, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(threadId) || string.IsNullOrWhiteSpace(message))
        {
            return ToolError("Both 'thread_id' and 'message' are required.");
        }
        if (status is not ("continue" or "agreed" or "blocked")) status = "continue";

        var result = await RecordReplyAndWakeAsync(callerItemId, threadId, message.Trim(), status, isImplicitFallback: false, ct: ct).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            return ToolError(result.Error ?? "Failed to reply to thread.");
        }

        var deliveryState = result.DeliveryOutcome switch
        {
            ReplyDeliveryOutcome.Delivered => "delivered",
            ReplyDeliveryOutcome.DeliveredViaAwait => "delivered_via_await",
            ReplyDeliveryOutcome.Failed => "failed",
            _ => "skipped",
        };
        var delivered = result.DeliveryOutcome is ReplyDeliveryOutcome.Delivered or ReplyDeliveryOutcome.DeliveredViaAwait;
        var payload = new JsonObject
        {
            ["thread_id"] = threadId,
            ["round"] = result.Round,
            ["status"] = status,
            ["recorded"] = true,
            ["delivery"] = deliveryState,
            ["delivered_to"] = delivered ? result.RecipientItemId : null,
            ["recipient_session_id"] = result.RecipientItemId,
            ["wakeup_delivered"] = delivered,
        };
        if (result.DeliveryOutcome == ReplyDeliveryOutcome.Failed)
        {
            payload["recipient_id"] = result.RecipientItemId;
            payload["delivery_error"] = result.DeliveryError ?? "Wakeup prompt could not be delivered to the recipient session.";
            payload["note"] = "Reply recorded in thread, but wakeup prompt could not be delivered to the recipient session.";
        }
        else if (result.DeliveryOutcome == ReplyDeliveryOutcome.Skipped && result.RecipientItemId is not null)
        {
            payload["note"] = "Reply recorded in thread; recipient wake-up was skipped by policy.";
        }
        return ToolOk(payload);
    }

    public async Task<JsonObject> AwaitEventsAsync(string callerItemId, IReadOnlyCollection<string> ids, int timeoutSeconds, CancellationToken ct)
    {
        var watched = new HashSet<string>(ids, StringComparer.Ordinal);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(timeoutSeconds);

        while (true)
        {
            EventWaiter? waiter = null;
            AwaitSnapshot snap;
            lock (_ledger.Gate)
            {
                snap = BuildAwaitSnapshotLocked(callerItemId, watched);
                var done = snap.HasUpdate || !snap.HasPending || DateTimeOffset.UtcNow >= deadline;
                if (done)
                {
                    _ledger.MarkSeen(callerItemId, snap.Reported);
                }
                else
                {
                    // Registered under the same lock as the snapshot, so no change can slip in between.
                    waiter = new EventWaiter(
                        callerItemId,
                        watched,
                        new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously),
                        ct);
                    _ledger.Waiters.Add(waiter);
                }
            }

            if (waiter is null)
            {
                return FinishAwait(callerItemId, snap);
            }

            try
            {
                var remaining = deadline - DateTimeOffset.UtcNow;
                if (remaining > TimeSpan.Zero)
                {
                    await waiter.Tcs.Task.WaitAsync(remaining, ct).ConfigureAwait(false);
                }
            }
            catch (TimeoutException)
            {
                // Fall through: the next loop iteration takes a final snapshot past the deadline and returns it.
            }
            finally
            {
                lock (_ledger.Gate) { _ledger.Waiters.Remove(waiter); }
            }
        }
    }

    private JsonObject FinishAwait(string callerItemId, AwaitSnapshot snap)
    {
        if (snap.HasUpdate)
        {
            CancelConsumedWakeups(callerItemId, snap.ObservedThreadSeqs, snap.ObservedTaskSeqs);
        }
        if (!snap.HasUpdate && !snap.HasPending)
        {
            snap.Payload["note"] = "Nothing is pending for this session: no delegated task is still running and no thread awaits a reply.";
        }
        return ToolOk(snap.Payload);
    }

    private sealed record AwaitSnapshot(
        JsonObject Payload,
        bool HasUpdate,
        bool HasPending,
        List<(string Id, long Seq)> Reported,
        Dictionary<string, long> ObservedThreadSeqs,
        Dictionary<string, long> ObservedTaskSeqs);

    /// <summary>
    /// Builds the await_events view for <paramref name="callerItemId"/>. A task or thread counts as an update only when it
    /// changed since this caller last saw it, so finished work is reported once instead of on every later call. Finished,
    /// already-seen items are omitted unless named in <paramref name="filterIds"/>.
    /// </summary>
    private AwaitSnapshot BuildAwaitSnapshotLocked(string callerItemId, HashSet<string> filterIds)
    {
        var seen = _ledger.Seen.GetValueOrDefault(callerItemId);
        var hasUpdate = false;
        var hasPending = false;
        List<(string, long)> reported = [];
        var observedThreads = new Dictionary<string, long>(StringComparer.Ordinal);
        var observedTasks = new Dictionary<string, long>(StringComparer.Ordinal);
        var matchedIds = new HashSet<string>(StringComparer.Ordinal);
        var tasksArr = new JsonArray();
        var threadsArr = new JsonArray();

        foreach (var t in _ledger.Tasks.Values.OrderBy(t => t.CreatedAt))
        {
            if (t.CallerItemId != callerItemId) continue;
            var explicitlyNamed = filterIds.Contains(t.TaskId) || (t.ThreadId is not null && filterIds.Contains(t.ThreadId));
            if (filterIds.Count > 0 && !explicitlyNamed) continue;
            if (filterIds.Contains(t.TaskId)) matchedIds.Add(t.TaskId);

            var isNew = t.UpdatedSeq > (seen?.GetValueOrDefault(t.TaskId) ?? 0);
            if (!t.IsFinished)
            {
                hasPending = true;
            }
            else if (isNew)
            {
                hasUpdate = true;
                observedTasks[t.TaskId] = t.UpdatedSeq;
                if (t.ThreadId is { Length: > 0 } tid && _ledger.Threads.TryGetValue(tid, out var thForTask))
                {
                    observedThreads[tid] = Math.Max(observedThreads.GetValueOrDefault(tid), thForTask.UpdatedSeq);
                }
            }
            if (!explicitlyNamed && t.IsFinished && !isNew) continue;

            reported.Add((t.TaskId, t.UpdatedSeq));
            tasksArr.Add((JsonNode)new JsonObject
            {
                ["task_id"] = t.TaskId,
                ["session_id"] = t.TargetItemId,
                ["agent_id"] = t.TargetAgentId,
                ["title"] = t.Title,
                ["status"] = t.Status.ToString().ToLowerInvariant(),
                ["new"] = isNew,
                ["latest_activity"] = t.LatestActivity,
                ["result"] = t.ResultSummary,
            });
        }

        foreach (var th in _ledger.Threads.Values.OrderBy(th => th.UpdatedAt))
        {
            if (!th.ParticipantItemIds.Contains(callerItemId, StringComparer.Ordinal)) continue;
            var explicitlyNamed = filterIds.Contains(th.ThreadId);
            if (filterIds.Count > 0 && !explicitlyNamed) continue;
            if (explicitlyNamed) matchedIds.Add(th.ThreadId);

            var latest = th.Messages.LastOrDefault();
            var isNew = th.UpdatedSeq > (seen?.GetValueOrDefault(th.ThreadId) ?? 0);
            if (isNew && latest is not null && latest.FromItemId != callerItemId)
            {
                hasUpdate = true;
                observedThreads[th.ThreadId] = Math.Max(observedThreads.GetValueOrDefault(th.ThreadId), th.UpdatedSeq);
            }
            // Still waiting on the other side: the caller spoke last and the thread is open.
            if (!th.IsClosed && latest?.FromItemId == callerItemId) hasPending = true;
            if (!explicitlyNamed && !isNew && (th.IsClosed || latest?.FromItemId != callerItemId)) continue;

            reported.Add((th.ThreadId, th.UpdatedSeq));
            threadsArr.Add((JsonNode)new JsonObject
            {
                ["thread_id"] = th.ThreadId,
                ["title"] = th.Title,
                ["status"] = th.StatusKey,
                ["new"] = isNew,
                ["hops"] = th.Hops,
                ["max_hops"] = th.MaxHops,
                ["latest_from"] = latest?.FromLabel,
                ["latest_message"] = latest?.Text,
            });
        }

        var payload = new JsonObject
        {
            ["tasks"] = tasksArr,
            ["threads"] = threadsArr,
        };
        // A task id from before a restart that was pruned, or a typo: say so rather than waiting on it forever.
        var unknown = filterIds.Where(id => !matchedIds.Contains(id) && !_ledger.Tasks.Values.Any(t => t.ThreadId == id)).ToList();
        if (unknown.Count > 0)
        {
            var arr = new JsonArray();
            foreach (var id in unknown) arr.Add((JsonNode)JsonValue.Create(id));
            payload["unknown_ids"] = arr;
        }
        return new AwaitSnapshot(payload, hasUpdate, hasPending, reported, observedThreads, observedTasks);
    }

    public async Task<JsonObject> CancelDelegatedTaskAsync(string callerItemId, string taskId, string? reason, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return ToolError("task_id is required.");
        }
        CollabTaskStatus status;
        lock (_ledger.Gate)
        {
            if (!_ledger.Tasks.TryGetValue(taskId, out var task))
            {
                return ToolError($"Unknown task '{taskId}'.");
            }
            if (task.CallerItemId != callerItemId)
            {
                return ToolError($"Task '{taskId}' was delegated by another session; only its delegator can cancel it.");
            }
            status = task.Status;
        }
        if (status is CollabTaskStatus.Completed or CollabTaskStatus.Failed or CollabTaskStatus.Cancelled)
        {
            return ToolOk(new JsonObject
            {
                ["task_id"] = taskId,
                ["status"] = status.ToString().ToLowerInvariant(),
                ["note"] = "Task had already finished; nothing to cancel.",
            });
        }

        var cancelResult = await CancelTaskTreeCoreAsync(
            taskId,
            string.IsNullOrWhiteSpace(reason) ? "Cancelled by the delegating agent." : reason,
            ct).ConfigureAwait(false);
        var payload = new JsonObject
        {
            ["task_id"] = taskId,
            ["status"] = "cancelled",
            ["cancelled_count"] = cancelResult.CancelledCount,
        };
        if (cancelResult.UnstoppedLegacyHosts.Count > 0)
        {
            payload["warning"] = $"Remote host(s) ({string.Join(", ", cancelResult.UnstoppedLegacyHosts)}) do not support scoped collab cancel; local tracking was cancelled without interrupting unrelated remote turns.";
        }
        return ToolOk(payload);
    }

    private void CancelConsumedWakeups(
        string callerItemId,
        IReadOnlyDictionary<string, long> observedThreadSeqs,
        IReadOnlyDictionary<string, long> observedTaskSeqs)
    {
        var bridge = _sessions.Find(callerItemId);
        var activeDeliveryId = bridge is { TracksActiveTurn: true, HasActiveTurn: true }
            ? bridge.ActiveCollabTurn?.DeliveryId
            : null;
        List<(string ThreadId, string DeliveryId)> consumed;
        lock (_ledger.Gate)
        {
            consumed = _ledger.ConsumeWakeupsAtOrBelow(callerItemId, observedThreadSeqs, observedTaskSeqs, activeDeliveryId);
        }
        if (consumed.Count == 0) return;

        foreach (var (threadId, deliveryId) in consumed)
        {
            _deliveryTracker.CancelInFlightDelivery(deliveryId);
            _deliveryTracker.UntrackDelivery(bridge, deliveryId);
            bridge?.CancelQueuedCollabPrompts(new CollabTurnRef(threadId, TaskId: null, DeliveryId: deliveryId));
        }
    }

    private void CancelStaleWakeupsForPeer(string callerItemId, string peerItemId)
    {
        var observedThreads = new Dictionary<string, long>(StringComparer.Ordinal);
        var observedTasks = new Dictionary<string, long>(StringComparer.Ordinal);
        lock (_ledger.Gate)
        {
            foreach (var t in _ledger.Tasks.Values)
            {
                if (t.CallerItemId == callerItemId
                    && t.TargetItemId == peerItemId
                    && t.Status is CollabTaskStatus.Completed or CollabTaskStatus.Failed or CollabTaskStatus.Cancelled)
                {
                    observedTasks[t.TaskId] = t.UpdatedSeq;
                    if (t.ThreadId is { Length: > 0 } tid && _ledger.Threads.TryGetValue(tid, out var thForTask))
                    {
                        observedThreads[tid] = Math.Max(observedThreads.GetValueOrDefault(tid), thForTask.UpdatedSeq);
                    }
                }
            }
            foreach (var th in _ledger.GetThreadsForParticipant(callerItemId))
            {
                if (th.ParticipantItemIds.Contains(peerItemId, StringComparer.Ordinal)
                    && th.Messages.LastOrDefault()?.FromItemId == peerItemId)
                {
                    observedThreads[th.ThreadId] = Math.Max(observedThreads.GetValueOrDefault(th.ThreadId), th.UpdatedSeq);
                }
            }
        }
        if (observedThreads.Count > 0 || observedTasks.Count > 0)
        {
            CancelConsumedWakeups(callerItemId, observedThreads, observedTasks);
        }
    }

    /* ==================== Routing, Wakeup & Delivery ==================== */

    private async Task<(bool Succeeded, CollabThreadRecord? Thread, string? Error)> SendMessageInternalAsync(
        string callerItemId,
        string targetItemId,
        string message,
        string? threadId,
        string? title,
        bool expectReply,
        int? maxTurnsOverride,
        bool isDirectUserRelay,
        string? taskId = null,
        CancellationToken ct = default)
    {
        if (callerItemId == targetItemId)
        {
            return (false, null, "Cannot send a collaboration message to yourself.");
        }
        if (!IsPeerVisible(callerItemId, targetItemId))
        {
            return (false, null, $"Target session '{targetItemId}' is not visible in this project/group.");
        }

        var callerItem = _index.FindItem(callerItemId);
        var targetItem = _index.FindItem(targetItemId);
        if (callerItem is null || targetItem is null)
        {
            return (false, null, "Source or target session no longer exists.");
        }

        var callerLabel = isDirectUserRelay ? $"User (via {FormatCallerLabel(callerItem)})" : FormatCallerLabel(callerItem);
        var targetLabel = FormatCallerLabel(targetItem);
        var defaultMaxHops = _policy.DefaultMaxHops;
        var callerTerminalLinkId = _terminalSessions?.Find(callerItemId)?.CurrentLinkId;

        CollabThreadRecord thread;
        int round;
        var reopenCompletedTask = false;
        lock (_ledger.Gate)
        {
            if (!string.IsNullOrWhiteSpace(threadId) && _ledger.Threads.TryGetValue(threadId, out var existing))
            {
                thread = existing;
                _ledger.AddThreadParticipant(thread, callerItemId);
                _ledger.AddThreadParticipant(thread, targetItemId);
            }
            else
            {
                var newId = string.IsNullOrWhiteSpace(threadId) ? _ledger.NextId("t") : threadId;
                thread = new CollabThreadRecord
                {
                    ThreadId = newId,
                    Title = string.IsNullOrWhiteSpace(title) ? TruncateTitle(message, 36) : title.Trim(),
                    InitiatorItemId = callerItemId,
                    ParticipantItemIds = [callerItemId, targetItemId],
                    MaxHops = maxTurnsOverride is { } m
                        ? Math.Clamp(m, CollabSettings.MinNegotiationHops, CollabSettings.MaxAllowedNegotiationHops)
                        : defaultMaxHops,
                };
                _ledger.Add(thread);
            }

            if (thread.Hops >= thread.MaxHops)
            {
                _ledger.SetThreadStatus(thread, CollabThreadStatus.PausedBudget);
                RaiseChanged(callerItemId);
                return (false, thread, $"Negotiation thread '{thread.ThreadId}' reached its hop budget ({thread.Hops}/{thread.MaxHops}). Ask the user to review or extend the thread.");
            }

            thread.Hops++;
            round = thread.Hops;
            thread.Status = CollabThreadStatus.Active;
            _ledger.AppendMessage(thread, new CollabMessageRecord
            {
                MessageId = _ledger.NextId("msg"),
                ThreadId = thread.ThreadId,
                FromItemId = isDirectUserRelay ? "user" : callerItemId,
                FromLabel = callerLabel,
                FromAgentId = callerItem.AgentId,
                ToItemId = targetItemId,
                ToLabel = targetLabel,
                Round = round,
                Text = message,
                IsUserInterjection = isDirectUserRelay,
            });

            foreach (var task in _ledger.Tasks.Values)
            {
                if (task.ThreadId != thread.ThreadId || task.TargetItemId != targetItemId) continue;
                // A successor terminal link may take over work its predecessor's retirement cancelled; a user
                // cancellation has no retirement marker and stays final.
                if (task.Status == CollabTaskStatus.Completed
                    || (task.Status == CollabTaskStatus.Cancelled
                        && _ledger.CanReopenFromCallerTerminalRetirement(task.TaskId, callerTerminalLinkId)))
                {
                    reopenCompletedTask = true;
                    break;
                }
            }
        }

        var targetIsRemote = _index.FindProjectOf(targetItemId) is { } tp && ProjectLocation.IsOnRemoteHost(tp);
        var envelope = CollabEnvelope.Message(thread.ThreadId, callerLabel, round, thread.MaxHops, message, expectReply, targetIsRemote);
        var delivered = await DeliverEnvelopeCoreAsync(
            targetItemId,
            envelope,
            thread.ThreadId,
            taskId: taskId,
            expectReply: expectReply,
            callerItemId: callerItemId,
            wakeup: null,
            reopenCompletedTask: reopenCompletedTask,
            ct: ct).ConfigureAwait(false);
        if (!delivered)
        {
            return (false, thread, $"Could not deliver message to '{targetLabel}' (session not running).");
        }

        _ledger.SignalWaiters();
        RaiseChangedForItems(CollabChangeKind.Topology, callerItemId, targetItemId);
        return (true, thread, null);
    }

    private async Task<(bool Succeeded, int Round, string? RecipientItemId, ReplyDeliveryOutcome DeliveryOutcome, string? DeliveryError, string? Error)> RecordReplyAndWakeAsync(
        string responderItemId,
        string threadId,
        string message,
        string status,
        bool isImplicitFallback,
        string? explicitDeliveryId = null,
        CancellationToken ct = default)
    {
        var responderItem = _index.FindItem(responderItemId);
        var responderLabel = responderItem is not null ? FormatCallerLabel(responderItem) : responderItemId;
        string? recipientId = null;
        int round;
        int maxHops;
        string threadTitle;
        long replySeq;
        List<(string TaskId, long Seq)> matchingTasks = [];
        string? settledDeliveryId = null;
        var callerActivelyAwaiting = false;

        lock (_ledger.Gate)
        {
            if (!_ledger.Threads.TryGetValue(threadId, out var thread))
            {
                return (false, 0, null, ReplyDeliveryOutcome.Failed, null, $"Unknown collaboration thread '{threadId}'.");
            }
            if (!thread.ParticipantItemIds.Contains(responderItemId, StringComparer.Ordinal))
            {
                return (false, 0, null, ReplyDeliveryOutcome.Failed, null, $"You are not a participant of thread '{threadId}'.");
            }
            // Mark matching pending expectation settled so an explicit reply_thread won't fire again at end_turn
            // while preserving queued follow-ups for other threads/tasks on the same worker.
            if (!isImplicitFallback)
            {
                var settled = _ledger.FindPendingForExplicitSettlement(responderItemId, threadId, explicitDeliveryId);
                if (settled is not null)
                {
                    settled.SettledExplicitly = true;
                    settledDeliveryId = settled.DeliveryId;
                    _ledger.RemoveActiveWakeupByDeliveryId(responderItemId, settled.DeliveryId);
                }
            }

            thread.Status = status switch
            {
                "continue" when thread.Hops >= thread.MaxHops => CollabThreadStatus.PausedBudget,
                "agreed" => CollabThreadStatus.Agreed,
                "blocked" => CollabThreadStatus.Blocked,
                _ => CollabThreadStatus.Active,
            };

            thread.Hops++;
            round = thread.Hops;
            maxHops = thread.MaxHops;
            threadTitle = thread.Title;
            recipientId = ResolveReplyRecipientLocked(thread, responderItemId);

            _ledger.AppendMessage(thread, new CollabMessageRecord
            {
                MessageId = _ledger.NextId("msg"),
                ThreadId = threadId,
                FromItemId = responderItemId,
                FromLabel = responderLabel,
                FromAgentId = responderItem?.AgentId,
                ToItemId = recipientId,
                ToLabel = recipientId is not null && _index.FindItem(recipientId) is { } rec ? FormatCallerLabel(rec) : null,
                Round = round,
                Text = TruncateBody(message, _policy.MaxReplyChars),
                Status = status,
            });
            replySeq = thread.UpdatedSeq;

            foreach (var task in _ledger.Tasks.Values)
            {
                if (task.ThreadId == threadId && task.TargetItemId == responderItemId && !task.IsFinished)
                {
                    _ledger.SetTaskStatus(
                        task,
                        status == "blocked" ? CollabTaskStatus.Failed : CollabTaskStatus.Completed,
                        isImplicitFallback ? "Turn ended (reported automatically)" : status == "agreed" ? "Agreed & completed" : "Replied to parent",
                        TruncateBody(message, _policy.MaxReplyChars));
                    matchingTasks.Add((task.TaskId, task.UpdatedSeq));
                }
            }

            // If the recipient is already blocked in await_events watching this thread/task,
            // _ledger.SignalWaiters() will deliver the reply inline — skip queueing a duplicate wakeup turn.
            if (recipientId is not null)
            {
                var taskIds = matchingTasks.Select(m => m.TaskId).ToList();
                callerActivelyAwaiting = _ledger.Waiters.Any(w =>
                    !w.IsCancelled && w.CallerItemId == recipientId && w.Matches(threadId, taskIds));
            }
        }
        FlushReadyDeferredTurns();

        if (!string.IsNullOrWhiteSpace(settledDeliveryId))
        {
            _deliveryTracker.UntrackDelivery(_sessions.Find(responderItemId), settledDeliveryId);
        }

        var settledTaskIds = matchingTasks.Count > 0 ? matchingTasks.Select(m => m.TaskId).ToList() : null;
        _ledger.SignalWaiters(threadId, settledTaskIds);
        RaiseChangedForItems(CollabChangeKind.Topology, responderItemId, recipientId);

        var outcome = ReplyDeliveryOutcome.Skipped;
        string? deliveryError = null;
        if (recipientId is not null)
        {
            if (callerActivelyAwaiting)
            {
                outcome = ReplyDeliveryOutcome.DeliveredViaAwait;
            }
            else if (_policy.WakeCallerOnReply)
            {
                var wakeup = CollabEnvelope.Reply(
                    threadId, threadTitle, responderLabel, round, maxHops, status, TruncateBody(message, _policy.MaxReplyChars),
                    autoReportedFromSessionId: isImplicitFallback ? responderItemId : null);
                var shouldExpectFollowUp = status == "continue" && round < maxHops;
                var wakeupDeliveryId = _ledger.NextId("wkp");
                var queuedWakeup = new QueuedWakeup(
                    wakeupDeliveryId,
                    threadId,
                    replySeq,
                    matchingTasks,
                    sessionEpoch: 0);
                var delivered = await DeliverEnvelopeCoreAsync(
                    recipientId,
                    wakeup,
                    threadId,
                    taskId: null,
                    expectReply: shouldExpectFollowUp,
                    callerItemId: responderItemId,
                    wakeup: queuedWakeup,
                    reopenCompletedTask: false,
                    ct: ct).ConfigureAwait(false);
                if (delivered)
                {
                    outcome = ReplyDeliveryOutcome.Delivered;
                }
                else
                {
                    outcome = ReplyDeliveryOutcome.Failed;
                    deliveryError = "wakeup_not_accepted";
                }
            }
        }

        return (true, round, recipientId, outcome, deliveryError, null);
    }

    public void NotifyTurnCompleted(string itemId, string? finalAssistantText) =>
        NotifyTurnCompletedCore(itemId, finalAssistantText, turn: null);

    public void NotifyTurnCompleted(string itemId, string? finalAssistantText, CollabTurnRef? turn) =>
        NotifyTurnCompletedCore(itemId, finalAssistantText, turn);

    private void NotifyTurnCompletedCore(string itemId, string? finalAssistantText, CollabTurnRef? turn)
    {
        var hasTurnIdentity = turn is not null;
        // When a bridge explicitly reports a manual/unrelated turn (non-null CollabTurnRef with no identity),
        // never consume any pending collaboration expectation.
        if (hasTurnIdentity && !turn!.HasIdentity)
        {
            return;
        }

        PendingExpectation? pending = null;
        var deferred = false;
        lock (_ledger.Gate)
        {
            var candidate = hasTurnIdentity
                ? _ledger.FindPendingForDelivery(itemId, turn!.ThreadId, turn.TaskId, turn.DeliveryId)
                : (_ledger.Pending.TryGetValue(itemId, out var list)
                    ? list.FirstOrDefault(p => !p.SettledExplicitly && !p.Deferred)
                    : null);
            if (candidate is { TaskId: { Length: > 0 } candidateTaskId } && _ledger.HasUnfinishedChildTask(candidateTaskId))
            {
                candidate.Deferred = true;
                deferred = true;
            }
            else
            {
                pending = _ledger.TakePendingForTurn(
                    itemId,
                    turn?.ThreadId,
                    turn?.TaskId,
                    hasTurnIdentity: hasTurnIdentity,
                    deliveryId: turn?.DeliveryId);
            }
        }
        if (deferred) return;

        var currentBridge = _sessions.Find(itemId);
        _deliveryTracker.UntrackDelivery(currentBridge, pending?.DeliveryId);
        if (!string.IsNullOrWhiteSpace(turn?.DeliveryId)
            && !string.Equals(turn.DeliveryId, pending?.DeliveryId, StringComparison.Ordinal))
        {
            _deliveryTracker.UntrackDelivery(currentBridge, turn.DeliveryId);
        }

        if (pending is null) return;

        var summary = string.IsNullOrWhiteSpace(finalAssistantText)
            ? "(Target session finished its turn with no final text output.)"
            : TruncateBody(finalAssistantText.Trim(), _policy.MaxReplyChars);

        if (pending.ThreadId is { } tid)
        {
            _ = Task.Run(() => RecordReplyAndWakeAsync(
                itemId,
                tid,
                summary,
                status: _policy.ImplicitReplyStatus,
                isImplicitFallback: true,
                explicitDeliveryId: pending.DeliveryId,
                ct: CancellationToken.None));
            return;
        }

        if (pending.TaskId is { } taskId)
        {
            lock (_ledger.Gate)
            {
                if (_ledger.Tasks.TryGetValue(taskId, out var task) && !task.IsFinished)
                {
                    _ledger.SetTaskStatus(task, CollabTaskStatus.Completed, "Completed", summary);
                }
            }
            FlushReadyDeferredTurns();
            _ledger.SignalWaiters();
            RaiseChangedForItems(CollabChangeKind.Topology, pending.CallerItemId, itemId);
        }
    }

    private Task<bool> DeliverEnvelopeAsync(
        string targetItemId,
        string envelope,
        string? threadId,
        string? taskId,
        bool expectReply,
        string callerItemId,
        CancellationToken ct) =>
        DeliverEnvelopeCoreAsync(
            targetItemId,
            envelope,
            threadId,
            taskId,
            expectReply,
            callerItemId,
            wakeup: null,
            reopenCompletedTask: false,
            ct: ct);

    private async Task<bool> DeliverEnvelopeCoreAsync(
        string targetItemId,
        string envelope,
        string? threadId,
        string? taskId,
        bool expectReply,
        string callerItemId,
        QueuedWakeup? wakeup,
        bool reopenCompletedTask,
        CancellationToken ct)
    {
        if (_index.FindItem(targetItemId) is not { } targetItem || _index.FindProjectOf(targetItemId) is not { } targetProject) return false;
        if (await _sessions.EnsureAsync(targetProject, targetItem, ct).ConfigureAwait(false) is not { } bridge) return false;

        var deliveryId = wakeup?.DeliveryId ?? _ledger.NextId("dlv");
        var lifetime = _deliveryTracker.GetOrCreateLifetime(bridge);
        if (!_deliveryTracker.TryBeginDelivery(lifetime, targetItemId, deliveryId, ct, out var capturedGen, out var inFlight)
            || inFlight is null)
        {
            return false;
        }

        var callerTerminal = !string.IsNullOrWhiteSpace(callerItemId) && callerItemId != "user"
            ? _terminalSessions?.Find(callerItemId)
            : null;
        var callerTerminalLinkId = callerTerminal?.CurrentLinkId;

        PendingExpectation? expectation = null;
        var shouldProceed = true;
        var abortedBeforeDelivery = false;
        lock (_ledger.Gate)
        {
            if (!string.IsNullOrWhiteSpace(taskId)
                && _ledger.Tasks.TryGetValue(taskId, out var existingTask)
                && existingTask.IsFinished)
            {
                shouldProceed = false;
                abortedBeforeDelivery = true;
            }
            else if (wakeup is not null)
            {
                if (_ledger.IsWakeupReadConsumed(targetItemId, wakeup))
                {
                    shouldProceed = false;
                }
                else
                {
                    _ledger.AddActiveWakeup(targetItemId, wakeup);
                }
            }

            if (shouldProceed && expectReply)
            {
                var dispatchedAcceptedSeq = _ledger.GetLatestAcceptedDeliverySeq(targetItemId, threadId);
                expectation = new PendingExpectation(
                    callerItemId,
                    taskId,
                    threadId,
                    DateTimeOffset.UtcNow,
                    deliveryId: deliveryId,
                    wakeupSeq: wakeup?.ReplySeq,
                    reopenCompletedTask: reopenCompletedTask,
                    callerTerminalLinkId: callerTerminalLinkId,
                    transferCallerTerminalOwnership: !string.IsNullOrWhiteSpace(taskId) && !string.IsNullOrWhiteSpace(callerTerminalLinkId),
                    expectedInitialTaskOwnershipEpoch: !string.IsNullOrWhiteSpace(taskId) ? _ledger.GetTaskOwnershipEpoch(taskId) : null,
                    callerTerminalSession: callerTerminal,
                    dispatchedAcceptedSeq: dispatchedAcceptedSeq);
                _ledger.EnqueuePending(targetItemId, expectation);
            }
        }

        if (!shouldProceed)
        {
            _deliveryTracker.EndInFlight(targetItemId, deliveryId, inFlight);
            _deliveryTracker.UntrackDeliveryForOwner(lifetime, deliveryId);
            return !abortedBeforeDelivery; // Already read via await_events/read_session -> true; task cancelled before delivery -> false.
        }

        bool ShouldCommit()
        {
            if (inFlight.IsCancelled || !lifetime.IsActive(capturedGen)) return false;
            if (wakeup is not null && wakeup.Revoked) return false;
            return true;
        }

        var request = new CollabDeliveryRequest(
            PromptText: envelope,
            ThreadId: threadId,
            TaskId: taskId,
            DeliveryId: deliveryId,
            ExpectReply: expectReply,
            ShouldCommit: ShouldCommit);

        var delivered = false;
        var cancelledByDeliverySignal = false;
        try
        {
            delivered = await bridge.DeliverCollabPromptAsync(request, inFlight.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (inFlight.IsCancelled && !ct.IsCancellationRequested)
        {
            cancelledByDeliverySignal = true;
            delivered = false;
        }
        catch
        {
            lock (_ledger.Gate)
            {
                if (expectation is not null) _ledger.RemovePending(targetItemId, expectation);
                if (wakeup is not null) _ledger.RemoveActiveWakeup(targetItemId, wakeup);
            }
            _deliveryTracker.UntrackDeliveryForOwner(lifetime, deliveryId);
            throw;
        }
        finally
        {
            _deliveryTracker.EndInFlight(targetItemId, deliveryId, inFlight);
        }

        if (cancelledByDeliverySignal)
        {
            lock (_ledger.Gate)
            {
                if (expectation is not null) _ledger.RemovePending(targetItemId, expectation);
                if (wakeup is not null) _ledger.RemoveActiveWakeup(targetItemId, wakeup);
            }
            _deliveryTracker.UntrackDeliveryForOwner(lifetime, deliveryId);
            return false;
        }

        var callerTerminalAfter = !string.IsNullOrWhiteSpace(callerItemId) && callerItemId != "user"
            ? _terminalSessions?.Find(callerItemId)
            : null;

        if (delivered)
        {
            var stillValid = true;
            lock (_ledger.Gate)
            {
                if (expectation is not null)
                {
                    if (_ledger.HasPendingReference(targetItemId, expectation) && !expectation.Accepted)
                    {
                        stillValid = AcceptPendingDeliveryLocked(
                            targetItemId,
                            expectation,
                            bridge,
                            callerTerminalAfter,
                            markDispatched: false);
                    }
                    else if (!_ledger.HasPendingReference(targetItemId, expectation))
                    {
                        // Pending was already explicitly settled or removed while DeliverCollabPromptAsync ran (e.g., #40).
                        stillValid = true;
                    }
                }
                if (wakeup is not null && stillValid)
                {
                    _ledger.MarkWakeupManagedLifetime(targetItemId, deliveryId);
                }
            }

            if (!stillValid)
            {
                bridge.CancelQueuedCollabPrompts(new CollabTurnRef(threadId, taskId, deliveryId));
                _deliveryTracker.UntrackDeliveryForOwner(lifetime, deliveryId);
                return false;
            }

            // One-way deliveries without pending expectations or active wakeups don't need lifetime retention once dispatched.
            if (!expectReply && wakeup is null)
            {
                _deliveryTracker.UntrackDeliveryForOwner(lifetime, deliveryId);
            }
            return true;
        }

        // Delivery rejected by bridge -> roll back expectation & wakeup and release lifetime tracking.
        lock (_ledger.Gate)
        {
            if (expectation is not null)
            {
                _ledger.RemovePending(targetItemId, expectation);
            }
            if (wakeup is not null)
            {
                _ledger.RemoveActiveWakeup(targetItemId, wakeup);
            }
        }
        _deliveryTracker.UntrackDeliveryForOwner(lifetime, deliveryId);
        return false;
    }

    /* ==================== Nested Delegation Ownership ==================== */

    private CollabTurnRef? ReadCallerActiveTurn(string callerItemId)
    {
        var bridge = _sessions.Find(callerItemId);
        if (bridge is { TracksActiveTurn: true })
        {
            if (!bridge.HasActiveTurn) return null;
            return bridge.ActiveCollabTurn ?? new CollabTurnRef(ExternalTurnKey: $"manual:{callerItemId}");
        }
        if (bridge is { CanInferPendingOwnership: false })
        {
            return null;
        }
        lock (_ledger.Gate)
        {
            if (_ledger.Pending.TryGetValue(callerItemId, out var list))
            {
                var head = list.FirstOrDefault(p => !p.SettledExplicitly && !p.Deferred);
                if (head is not null)
                {
                    return new CollabTurnRef(head.ThreadId, head.TaskId, head.DeliveryId);
                }
            }
        }
        return null;
    }

    private void RecordDelegatedChildOwnershipLocked(
        string callerItemId,
        string childTaskId,
        CollabTurnRef? callerActiveTurn,
        string? callerTerminalLinkId)
    {
        if (!string.IsNullOrWhiteSpace(callerTerminalLinkId))
        {
            _ledger.SetCallerTerminalLink(childTaskId, callerTerminalLinkId);
        }
        if (callerActiveTurn is null) return;

        if (!string.IsNullOrWhiteSpace(callerActiveTurn.ExternalTurnKey))
        {
            _ledger.SetExternalTurnOwner(childTaskId, callerActiveTurn.ExternalTurnKey);
        }

        // The parent task may exist only on the origin computer; the child still belongs to this host turn.
        _ledger.SetDeferredTurnOwner(childTaskId, callerItemId, callerActiveTurn);

        if (!string.IsNullOrWhiteSpace(callerActiveTurn.TaskId)
            && _ledger.Tasks.TryGetValue(callerActiveTurn.TaskId, out var explicitParent)
            && !explicitParent.IsFinished)
        {
            _ledger.SetParentTask(childTaskId, explicitParent.TaskId);
            return;
        }

        if (!string.IsNullOrWhiteSpace(callerActiveTurn.ThreadId))
        {
            var matchingParent = _ledger.Tasks.Values.FirstOrDefault(t =>
                !t.IsFinished
                && string.Equals(t.TargetItemId, callerItemId, StringComparison.Ordinal)
                && string.Equals(t.ThreadId, callerActiveTurn.ThreadId, StringComparison.Ordinal));
            if (matchingParent is not null)
            {
                _ledger.SetParentTask(childTaskId, matchingParent.TaskId);
            }
        }
    }

    /* ==================== Remote Hosts ==================== */

    /// <summary>
    /// Starts <paramref name="definition"/> in a project of a paired host and follows it like a spawned child: same task,
    /// thread and wake-up, its permission cards raised here, its answer taken from the host's timeline.
    /// </summary>
    private async Task<JsonObject> DelegateToRemoteAsync(
        string callerItemId,
        Project project,
        AgentDefinition definition,
        CollabDelegateRequest request,
        CollabTurnRef? callerActiveTurn,
        string? callerTerminalLinkId,
        CancellationToken ct)
    {
        var goal = request.Goal;
        var remotes = RemoteHosts;
        if (remotes is null)
        {
            return ToolError("Delegating to other computers is turned off in Octopus settings (Agents → collaboration).");
        }
        var hostId = project.RemoteHost!;
        var hostName = remotes.HostName(hostId);
        // The host has no plan mode or collab worktrees over the wire yet; refuse rather than silently widen access.
        var requestedIsolation = ParseIsolation(request.Isolation);
        if (requestedIsolation is { } wanted && !_policy.AllowsRemoteIsolation(wanted))
        {
            return ToolError($"Isolation '{IsolationToKey(wanted)}' cannot be enforced on {hostName}; omit isolation there, or delegate locally to use it.");
        }
        var callerItem = _index.FindItem(callerItemId);
        if (callerItem is null)
        {
            return ToolError("Caller session could not be resolved.");
        }

        ICollabRemoteHost host;
        try
        {
            host = await remotes.ConnectAsync(hostId, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return ToolError($"{hostName} cannot be reached right now ({e.Message}).");
        }
        if (!host.SupportsAcpGui)
        {
            return ToolError($"{hostName} runs an Octopus version without GUI conversations, so a delegate there cannot be followed. Update Octopus on that computer.");
        }

        var taskId = _ledger.NextId("task");
        var threadId = _ledger.NextId("t");
        var initialDeliveryId = _ledger.NextId("dlv");
        var title = request.Title?.Trim();
        if (string.IsNullOrWhiteSpace(title)) title = $"{definition.Name} · {TruncateTitle(goal, 28)}";
        var callerLabel = FormatCallerLabel(callerItem);
        var prompt = CollabEnvelope.Delegation(taskId, threadId, callerLabel, goal, request.ContextFiles, fromDevice: LocalDeviceName);

        ItemMessage created;
        try
        {
            created = await host.CreateItemAsync(new CreateItemMessage
            {
                ProjectId = project.RemoteId!,
                Kind = ItemKinds.Agent,
                AgentId = definition.Id,
                Model = request.Model,
                Effort = request.Effort,
                Prompt = prompt,
                CollabDeliveryId = initialDeliveryId,
                Surface = ItemSurfaces.Gui,
                Title = title,
                OriginDevice = LocalDeviceName,
                OriginSession = callerLabel,
            }, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return ToolError($"{hostName} could not start {definition.Name}: {e.Message}");
        }

        // Mirror the item here now (the sidebar sync would add it too, without its parent), nested under the caller.
        await InvokeOnUiAsync(() =>
        {
            if (_index.FindItem(created.Id) is { } mirrored)
            {
                mirrored.ParentItemId = callerItemId;
                mirrored.CollabIsolation = "shared";
            }
            else
            {
                _projects.AddItem(project, new ProjectItem
                {
                    Id = created.Id,
                    Kind = ProjectItemKind.Agent,
                    AgentId = definition.Id,
                    Title = title,
                    ParentItemId = callerItemId,
                    CollabIsolation = "shared",
                    Launch = new AgentLaunchOptions
                    {
                        Model = created.Model,
                        Effort = created.Effort,
                        CollabThreadId = threadId,
                        CollabTaskId = taskId,
                        CollabDeliveryId = initialDeliveryId,
                    },
                }, activate: false);
            }
        }).ConfigureAwait(false);

        var maxHops = _policy.DefaultMaxHops;
        lock (_ledger.Gate)
        {
            var thread = new CollabThreadRecord
            {
                ThreadId = threadId,
                Title = title,
                InitiatorItemId = callerItemId,
                ParticipantItemIds = [callerItemId, created.Id],
                Hops = 1,
                MaxHops = maxHops,
                Messages =
                [
                    new CollabMessageRecord
                    {
                        MessageId = _ledger.NextId("msg"),
                        ThreadId = threadId,
                        FromItemId = callerItemId,
                        FromLabel = callerLabel,
                        FromAgentId = callerItem.AgentId,
                        ToItemId = created.Id,
                        ToLabel = $"{title} @ {hostName}",
                        Round = 1,
                        Text = goal,
                    },
                ],
            };
            var record = new CollabTaskRecord
            {
                TaskId = taskId,
                CallerItemId = callerItemId,
                TargetItemId = created.Id,
                TargetAgentId = definition.Id,
                Title = title,
                Goal = goal,
                Isolation = CollabIsolationMode.Shared,
                ThreadId = threadId,
                Status = CollabTaskStatus.Running,
                LatestActivity = $"Starting {definition.Name} on {hostName}",
            };
            _ledger.Add(thread);
            _ledger.Add(record);
            RecordDelegatedChildOwnershipLocked(callerItemId, taskId, callerActiveTurn, callerTerminalLinkId);
            // Set before following the session, so an answer already in its first snapshot is taken as this task's.
            var initialPending = new PendingExpectation(
                callerItemId,
                taskId,
                threadId,
                DateTimeOffset.UtcNow,
                deliveryId: initialDeliveryId)
            {
                Accepted = true,
                AcceptedSeq = _ledger.RecordAcceptedDelivery(created.Id, threadId),
                AcceptedThreadRevision = _ledger.GetThreadTurnRevision(threadId),
            };
            _ledger.EnqueuePending(created.Id, initialPending);
            _ledger.SetTaskOwnerDelivery(taskId, initialDeliveryId);
        }

        var followed = await _remoteProvider.FollowAsync(
            host,
            hostName,
            project,
            created.Id,
            definition.Id,
            title,
            callerItemId,
            fresh: true,
            ct,
            initialThreadId: threadId,
            initialTaskId: taskId,
            initialDeliveryId: initialDeliveryId).ConfigureAwait(false);
        if (!followed)
        {
            AbortTasksForTarget(
                created.Id,
                $"Started {definition.Name} on {hostName}, but could not follow its conversation; check it on that computer.",
                failed: true,
                allOpenTasks: false,
                wakeCaller: false);
        }
        remotes.RequestSync(hostId);
        RaiseChangedForItems(CollabChangeKind.Topology, callerItemId, created.Id);

        var response = new JsonObject
        {
            ["task_id"] = taskId,
            ["session_id"] = created.Id,
            ["thread_id"] = threadId,
            ["agent_id"] = definition.Id,
            ["title"] = title,
            ["surface"] = "gui",
            ["isolation"] = "shared",
            ["host"] = hostName,
            ["working_directory"] = project.Path,
            ["status"] = followed ? "running" : "failed",
        };
        if (requestedIsolation is null && _settings.Current.Agents.Collab.DefaultIsolation != CollabIsolationMode.Shared)
        {
            response["note"] = $"Your default isolation does not apply on {hostName}; the delegate works directly in {project.Path} there.";
        }
        return ToolOk(response);
    }

    /* ==================== Cancellation, Terminal Lifecycle & Aborted Turns ==================== */

    public void NotifyTurnAborted(string itemId, string reason, bool failed, DateTimeOffset? cancelDelegationsSince = null) =>
        NotifyTurnAbortedCore(itemId, reason, failed, turn: null, cancelDelegationsSince);

    public void NotifyTurnAborted(string itemId, string reason, bool failed, CollabTurnRef? turn, DateTimeOffset? cancelDelegationsSince = null) =>
        NotifyTurnAbortedCore(itemId, reason, failed, turn, cancelDelegationsSince);

    private void NotifyTurnAbortedCore(string itemId, string reason, bool failed, CollabTurnRef? turn, DateTimeOffset? cancelDelegationsSince)
    {
        var hasTurnIdentity = turn is not null;
        if (!hasTurnIdentity || turn!.HasIdentity)
        {
            AbortTasksForTarget(
                itemId,
                reason,
                failed,
                allOpenTasks: false,
                wakeCaller: true,
                turn: turn);
        }

        if (!_policy.CancelDelegationsWhenStopped) return;

        List<string> delegated;
        lock (_ledger.Gate)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            if (turn is { TaskId: { Length: > 0 } parentTaskId })
            {
                foreach (var childId in _ledger.GetUnfinishedChildTaskIds(parentTaskId))
                {
                    ids.Add(childId);
                }
            }
            if (cancelDelegationsSince is { } since)
            {
                foreach (var t in _ledger.Tasks.Values)
                {
                    if (t.CallerItemId == itemId && !t.IsFinished && t.CreatedAt >= since)
                    {
                        // If this abort is for a specific turn, avoid cancelling unrelated tasks owned by another parent turn.
                        if (hasTurnIdentity && !string.IsNullOrWhiteSpace(turn!.TaskId)
                            && _ledger.GetParentTaskId(t.TaskId) is { Length: > 0 } ownerParent
                            && !string.Equals(ownerParent, turn.TaskId, StringComparison.Ordinal))
                        {
                            continue;
                        }
                        ids.Add(t.TaskId);
                    }
                }
            }
            delegated = [.. ids];
        }
        if (delegated.Count == 0) return;
        _ = Task.Run(async () =>
        {
            foreach (var taskId in delegated)
            {
                await CancelTaskTreeCoreAsync(taskId, "The delegating session's turn was stopped by the user.", CancellationToken.None).ConfigureAwait(false);
            }
        });
    }

    public void NotifySessionAborted(
        string itemId,
        string reason,
        bool failed,
        IReadOnlySet<string>? onlyDeliveryIds = null,
        IReadOnlySet<string>? onlyOwnerLinkIds = null)
    {
        AbortTasksForTarget(
            itemId,
            reason,
            failed,
            allOpenTasks: onlyDeliveryIds is null && onlyOwnerLinkIds is null,
            wakeCaller: true,
            onlyDeliveryIds: onlyDeliveryIds,
            onlyOwnerLinkIds: onlyOwnerLinkIds);

        if (onlyOwnerLinkIds is { Count: > 0 } && _policy.CancelDelegationsWhenStopped)
        {
            CancelOutboundTerminalDelegations(itemId, onlyOwnerLinkIds, reason);
        }
    }

    private void NotifyTerminalSessionClosed(string itemId, TerminalSession? closedSession)
    {
        HashSet<string>? closedLinks = null;
        if (closedSession is not null)
        {
            var links = closedSession.SnapshotLinkIds();
            if (links.Count > 0)
            {
                closedLinks = new HashSet<string>(links, StringComparer.Ordinal);
            }
            else if (!string.IsNullOrWhiteSpace(closedSession.LastLinkId))
            {
                closedLinks = new HashSet<string>(StringComparer.Ordinal) { closedSession.LastLinkId };
            }
        }

        AbortTasksForTarget(
            itemId,
            "The terminal session was closed before it answered.",
            failed: false,
            allOpenTasks: false,
            wakeCaller: true,
            onlyOwnerLinkIds: closedLinks);

        if (closedLinks is { Count: > 0 } && _policy.CancelDelegationsWhenStopped)
        {
            CancelOutboundTerminalDelegations(itemId, closedLinks, "The delegating terminal session was closed.");
        }
    }

    private void NotifyTerminalSessionRetired(
        string itemId,
        IReadOnlySet<string>? retiredDeliveryIds,
        IReadOnlySet<string>? retiredLinkIds)
    {
        AbortTasksForTarget(
            itemId,
            "The terminal session restarted before it answered.",
            failed: true,
            allOpenTasks: false,
            wakeCaller: true,
            onlyDeliveryIds: retiredDeliveryIds,
            onlyOwnerLinkIds: retiredLinkIds);

        if (retiredLinkIds is { Count: > 0 } && _policy.CancelDelegationsWhenStopped)
        {
            CancelOutboundTerminalDelegations(itemId, retiredLinkIds, "The delegating terminal session restarted.");
        }
    }

    private void NotifyTerminalLinkStopped(string itemId, string stoppedLinkId)
    {
        var links = new HashSet<string>(StringComparer.Ordinal) { stoppedLinkId };
        AbortTasksForTarget(
            itemId,
            "The terminal link stopped before it answered.",
            failed: false,
            allOpenTasks: false,
            wakeCaller: true,
            onlyOwnerLinkIds: links);

        if (_policy.CancelDelegationsWhenStopped)
        {
            CancelOutboundTerminalDelegations(itemId, links, "The delegating terminal link stopped.");
        }
    }

    private void NotifyTerminalDeliveryAccepted(string itemId, string deliveryId, string ownerLinkId)
    {
        lock (_ledger.Gate)
        {
            _ledger.SetPendingOwnerLink(itemId, deliveryId, ownerLinkId);
        }
    }

    private void CancelOutboundTerminalDelegations(string callerItemId, IReadOnlySet<string> retiredCallerLinks, string reason)
    {
        List<string> outbound;
        lock (_ledger.Gate)
        {
            outbound = _ledger.GetUnfinishedOutboundTasksForCallerLinks(callerItemId, retiredCallerLinks);
            var retiredLink = retiredCallerLinks.FirstOrDefault();
            foreach (var taskId in outbound)
            {
                _ledger.MarkCancelledByCallerTerminalRetirement(taskId, retiredLink);
            }
        }
        if (outbound.Count == 0) return;
        _ = Task.Run(async () =>
        {
            foreach (var taskId in outbound)
            {
                await CancelTaskTreeCoreAsync(taskId, reason, CancellationToken.None).ConfigureAwait(false);
            }
        });
    }

    public async Task<bool> CancelTaskAsync(string taskId, string reason, CancellationToken ct = default) =>
        (await CancelTaskTreeCoreAsync(taskId, reason, ct).ConfigureAwait(false)).CancelledCount > 0;

    /// <summary>
    /// Settles the tasks that <paramref name="targetItemId"/> owed an answer: a specific <paramref name="turn"/>,
    /// specific <paramref name="onlyDeliveryIds"/> / <paramref name="onlyOwnerLinkIds"/>, the head pending task
    /// (<paramref name="allOpenTasks"/> false), or every open one (true, used when the session is removed or fails).
    /// </summary>
    private void AbortTasksForTarget(
        string targetItemId,
        string reason,
        bool failed,
        bool allOpenTasks,
        bool wakeCaller,
        CollabTurnRef? turn = null,
        IReadOnlySet<string>? onlyDeliveryIds = null,
        IReadOnlySet<string>? onlyOwnerLinkIds = null)
    {
        var newStatus = failed ? CollabTaskStatus.Failed : CollabTaskStatus.Cancelled;
        var threadStatus = failed ? CollabThreadStatus.Blocked : CollabThreadStatus.Cancelled;
        List<(string CallerId, string? ThreadId, string Title, int Round, int MaxHops, bool Awaiting, long ReplySeq, List<(string TaskId, long Seq)> MatchingTasks)> notify = [];
        var responderLabel = _index.FindItem(targetItemId) is { } responder ? FormatCallerLabel(responder) : targetItemId;
        List<string> removedDeliveryIds = [];
        var scopedFilter = onlyDeliveryIds is not null || onlyOwnerLinkIds is not null;

        lock (_ledger.Gate)
        {
            List<PendingExpectation> drained;
            if (turn is not null && turn.HasIdentity)
            {
                var taken = _ledger.TakePendingForTurn(targetItemId, turn.ThreadId, turn.TaskId, hasTurnIdentity: true, deliveryId: turn.DeliveryId);
                drained = taken is not null ? [taken] : [];
                if (taken?.DeliveryId is { Length: > 0 } takenDelivery) removedDeliveryIds.Add(takenDelivery);
                if (!string.IsNullOrWhiteSpace(turn.DeliveryId)) removedDeliveryIds.Add(turn.DeliveryId);
            }
            else if (allOpenTasks || scopedFilter)
            {
                drained = _ledger.TakeAllPending(targetItemId, onlyDeliveryIds, onlyOwnerLinkIds, removedDeliveryIds);
            }
            else
            {
                var taken = _ledger.TakePendingForTurn(targetItemId, threadId: null, taskId: null, hasTurnIdentity: false);
                drained = taken is not null ? [taken] : [];
                if (taken?.DeliveryId is { Length: > 0 } takenDelivery) removedDeliveryIds.Add(takenDelivery);
            }

            if (drained.Count == 0 && !allOpenTasks)
            {
                // Still untrack any delivery IDs we drained from wakeups outside the lock.
                if (removedDeliveryIds.Count == 0) return;
            }

            List<(string TaskId, long Seq, string? ThreadId)> settledTasks = [];
            foreach (var task in _ledger.Tasks.Values)
            {
                if (task.TargetItemId != targetItemId || task.IsFinished) continue;
                var owed = (allOpenTasks && !scopedFilter)
                    || drained.Any(p =>
                        (p.TaskId is not null && task.TaskId == p.TaskId)
                        || (p.ThreadId is not null && task.ThreadId == p.ThreadId))
                    || (turn is { HasIdentity: true }
                        && ((turn.TaskId is not null && task.TaskId == turn.TaskId)
                            || (turn.ThreadId is not null && task.ThreadId == turn.ThreadId)));
                if (!owed) continue;
                if (scopedFilter && _ledger.HasUnsettledPendingFor(targetItemId, task.ThreadId, task.TaskId)) continue;
                _ledger.SetTaskStatus(task, newStatus, failed ? "Failed" : "Stopped", reason);
                settledTasks.Add((task.TaskId, task.UpdatedSeq, task.ThreadId));
            }

            // Close the thread(s) the target owed a reply on, recording why, so the other side sees the outcome.
            var threadIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in drained)
            {
                if (p.ThreadId is { } pendingThread) threadIds.Add(pendingThread);
            }
            if (turn?.ThreadId is { Length: > 0 } turnThread)
            {
                threadIds.Add(turnThread);
            }
            if (allOpenTasks && !scopedFilter)
            {
                foreach (var th in _ledger.GetThreadsForParticipant(targetItemId))
                {
                    if (!th.IsClosed) threadIds.Add(th.ThreadId);
                }
            }
            foreach (var threadId in threadIds)
            {
                if (!_ledger.Threads.TryGetValue(threadId, out var thread) || thread.IsClosed) continue;
                if (scopedFilter && _ledger.HasUnsettledPendingFor(targetItemId, threadId, taskId: null)) continue;
                var callerId = drained.FirstOrDefault(p => p.ThreadId == threadId)?.CallerItemId
                    ?? ResolveReplyRecipientLocked(thread, targetItemId);
                thread.Status = threadStatus;
                _ledger.AppendMessage(thread, new CollabMessageRecord
                {
                    MessageId = _ledger.NextId("msg"),
                    ThreadId = threadId,
                    FromItemId = targetItemId,
                    FromLabel = responderLabel,
                    ToItemId = callerId,
                    Round = thread.Hops,
                    Text = reason,
                    Status = threadStatus.ToKey(),
                });
                if (callerId is not null && callerId != "user")
                {
                    var matchingForThread = settledTasks
                        .Where(t => string.Equals(t.ThreadId, threadId, StringComparison.Ordinal))
                        .Select(t => (t.TaskId, t.Seq))
                        .ToList();
                    var taskIds = matchingForThread.Select(t => t.TaskId).ToList();
                    var awaiting = _ledger.Waiters.Any(w => !w.IsCancelled && w.CallerItemId == callerId && w.Matches(threadId, taskIds));
                    notify.Add((callerId, threadId, thread.Title, thread.Hops, thread.MaxHops, awaiting, thread.UpdatedSeq, matchingForThread));
                }
            }
        }

        if (removedDeliveryIds.Count > 0)
        {
            _deliveryTracker.CancelInFlightDeliveries(removedDeliveryIds);
            _deliveryTracker.UntrackDeliveries(_sessions.Find(targetItemId), removedDeliveryIds);
        }

        FlushReadyDeferredTurns();
        _ledger.SignalWaiters();
        var affectedItems = new HashSet<string>(StringComparer.Ordinal) { targetItemId };
        foreach (var n in notify) affectedItems.Add(n.CallerId);
        RaiseChangedForItems(CollabChangeKind.Topology, affectedItems);

        foreach (var n in notify)
        {
            if (!wakeCaller || n.Awaiting || !_policy.WakeCallerOnReply) continue;
            var envelope = CollabEnvelope.Reply(n.ThreadId!, n.Title, responderLabel, n.Round, n.MaxHops, threadStatus.ToKey(), reason);
            var queuedWakeup = new QueuedWakeup(_ledger.NextId("wkp"), n.ThreadId!, n.ReplySeq, n.MatchingTasks);
            _ = Task.Run(() => DeliverEnvelopeCoreAsync(
                n.CallerId,
                envelope,
                n.ThreadId,
                taskId: null,
                expectReply: false,
                callerItemId: targetItemId,
                wakeup: queuedWakeup,
                reopenCompletedTask: false,
                ct: CancellationToken.None));
        }
    }

    private sealed record CancelTreeResult(int CancelledCount, List<string> UnstoppedLegacyHosts);

    /// <summary>Cancels <paramref name="rootTaskId"/> and everything its delegate delegated further. Returns count and legacy host warnings.</summary>
    private Task<CancelTreeResult> CancelTaskTreeCoreAsync(string rootTaskId, string reason, CancellationToken ct) =>
        Task.FromResult(CancelTaskTree(rootTaskId, reason, ct));

    private CancelTreeResult CancelTaskTree(string rootTaskId, string reason, CancellationToken ct)
    {
        // Check cancellation ONLY before mutating the ledger so we never leave half-cancelled state without StopDelegate/SignalWaiters.
        ct.ThrowIfCancellationRequested();

        var count = 0;
        List<string> unstoppedLegacyHosts = [];
        var queue = new Queue<(string TaskId, string Reason)>();
        queue.Enqueue((rootTaskId, reason));
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var affectedItems = new HashSet<string>(StringComparer.Ordinal);

        try
        {
            while (queue.TryDequeue(out var next))
            {
                if (!visited.Add(next.TaskId)) continue;
                CollabTaskRecord task;
                bool interruptByLedgerOrder;
                bool wasDeferred;
                List<string> removedDeliveryIds;
                List<string> nested;
                lock (_ledger.Gate)
                {
                    if (!_ledger.Tasks.TryGetValue(next.TaskId, out var found) || found.IsFinished) continue;
                    task = found;
                    _ledger.SetTaskStatus(task, CollabTaskStatus.Cancelled, "Cancelled", next.Reason);

                    var pendingRemoval = _ledger.RemovePendingForTask(task.TargetItemId, task.ThreadId, task.TaskId);
                    wasDeferred = pendingRemoval.WasDeferred;
                    removedDeliveryIds = pendingRemoval.RemovedDeliveryIds;

                    if (task.ThreadId is { } tid && _ledger.Threads.TryGetValue(tid, out var thread) && !thread.IsClosed)
                    {
                        _ledger.SetThreadStatus(thread, CollabThreadStatus.Cancelled);
                    }

                    // A spawned child exists only for this task: stop it and everything it delegated.
                    // A pre-existing session that was merely asked something is only interrupted when this task was at the head
                    // (not queued behind an earlier task and not deferred waiting on its own children).
                    var isDedicatedChild = _index.FindItem(task.TargetItemId)?.ParentItemId == task.CallerItemId;
                    interruptByLedgerOrder = !wasDeferred && (pendingRemoval.WasHead || (isDedicatedChild && !pendingRemoval.HasEarlierPending));

                    var childIds = new HashSet<string>(_ledger.GetUnfinishedChildTaskIds(task.TaskId), StringComparer.Ordinal);
                    if (isDedicatedChild)
                    {
                        foreach (var t in _ledger.Tasks.Values)
                        {
                            if (t.CallerItemId == task.TargetItemId && !t.IsFinished)
                            {
                                childIds.Add(t.TaskId);
                            }
                        }
                    }
                    nested = [.. childIds];
                }

                count++;
                affectedItems.Add(task.CallerItemId);
                affectedItems.Add(task.TargetItemId);

                // Signal each specific in-flight delivery token BEFORE stopping/untracking so an unsubmitted PTY paste
                // cancels cleanly without sending submit (\r) or spurious Esc (\x1b).
                HashSet<string>? cancelledInFlightIds = null;
                foreach (var id in removedDeliveryIds)
                {
                    if (_deliveryTracker.CancelInFlightDelivery(id))
                    {
                        (cancelledInFlightIds ??= new HashSet<string>(StringComparer.Ordinal)).Add(id);
                    }
                }
                if (removedDeliveryIds.Count > 0)
                {
                    _deliveryTracker.UntrackDeliveries(_sessions.Find(task.TargetItemId), removedDeliveryIds);
                }

                foreach (var id in nested) queue.Enqueue((id, "Its delegating task was cancelled."));
                if (StopDelegate(task, interruptByLedgerOrder, wasDeferred, cancelledInFlightIds, removedDeliveryIds, out var legacyHostName)
                    && !string.IsNullOrWhiteSpace(legacyHostName)
                    && !unstoppedLegacyHosts.Contains(legacyHostName, StringComparer.Ordinal))
                {
                    unstoppedLegacyHosts.Add(legacyHostName);
                }
            }
        }
        finally
        {
            if (count > 0)
            {
                _ledger.SignalWaiters();
                RaiseChangedForItems(CollabChangeKind.Topology, affectedItems);
            }
        }

        FlushReadyDeferredTurns();
        return new CancelTreeResult(count, unstoppedLegacyHosts);
    }

    /// <summary>
    /// Withdraws queued prompts and (only when appropriate) cancels the active turn on the target delegate.
    /// Returns true if a legacy remote host lacked scoped cancellation and could not safely be interrupted.
    /// </summary>
    private bool StopDelegate(
        CollabTaskRecord task,
        bool interruptByLedgerOrder,
        bool wasDeferred,
        IReadOnlySet<string>? cancelledInFlightIds,
        IReadOnlyList<string> removedDeliveryIds,
        out string? legacyHostName)
    {
        legacyHostName = null;
        if (_index.FindItem(task.TargetItemId) is not { } item || _index.FindProjectOf(task.TargetItemId) is not { } project)
        {
            return false;
        }
        if (item.ParentItemId == task.CallerItemId && item.Launch is not null)
        {
            item.Launch.Prompt = null;
        }
        if (_sessions.TryAttach(project, item) is not { } bridge)
        {
            return false;
        }

        // Build exact CollabTurnRef target(s) for each removed delivery ID so cancelling multiple expectations
        // never widens to a thread-level wildcard that could withdraw unrelated one-way siblings.
        List<CollabTurnRef> targets = [];
        if (removedDeliveryIds.Count > 0)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var deliveryId in removedDeliveryIds)
            {
                if (!string.IsNullOrWhiteSpace(deliveryId) && seen.Add(deliveryId))
                {
                    targets.Add(new CollabTurnRef(task.ThreadId, task.TaskId, deliveryId));
                }
            }
        }
        if (targets.Count == 0)
        {
            targets.Add(new CollabTurnRef(task.ThreadId, task.TaskId));
        }

        // Withdraw queued prompts using exact CollabTurnRef(s); never fall back to broad 2-arg deletion
        // on bridges supporting exact delivery withdrawal.
        var removedQueued = 0;
        foreach (var target in targets)
        {
            removedQueued += bridge.CancelQueuedCollabPrompts(target);
        }
        if (removedQueued == 0
            && !bridge.SupportsExactDeliveryWithdrawal
            && removedDeliveryIds.Count > 0
            && !string.IsNullOrWhiteSpace(task.TaskId))
        {
            removedQueued = bridge.CancelQueuedCollabPrompts(task.ThreadId, task.TaskId);
        }

        // Skip active-turn cancellation for deliveries that were still in flight inside DeliverCollabPromptAsync
        // and were just signalled via their per-delivery CancellationToken (not yet submitted).
        var activeTargets = cancelledInFlightIds is { Count: > 0 }
            ? targets.Where(t => string.IsNullOrWhiteSpace(t.DeliveryId) || !cancelledInFlightIds.Contains(t.DeliveryId)).ToList()
            : targets;
        if (activeTargets.Count == 0)
        {
            return false;
        }

        List<CollabTurnRef> interruptTargets = [];
        if (wasDeferred)
        {
            // Deferred turns have no active foreground work to stop.
        }
        else if (bridge.TracksActiveTurn)
        {
            // Only interrupt a tracking bridge when its active turn actually matches a removed delivery.
            // Idle, manual, one-way sibling, or successor turns are NEVER interrupted even if removedQueued == 0.
            if (bridge.HasActiveTurn && bridge.ActiveCollabTurn is { } active)
            {
                foreach (var target in activeTargets)
                {
                    if (CollabDeliveryTracker.MatchesTurn(active, target))
                    {
                        interruptTargets.Add(target);
                        break;
                    }
                }
            }
        }
        else if (bridge is RemoteCollabSession remote)
        {
            if (remote.SupportsScopedCancel)
            {
                // Scoped remote host withdraws queued prompts and cancels active turn only when target matches on the host.
                if (interruptByLedgerOrder || removedDeliveryIds.Count > 0)
                {
                    interruptTargets.AddRange(activeTargets);
                }
            }
            else
            {
                // Clear local mirror tracking without interrupting unrelated turns on a legacy remote host.
                foreach (var target in activeTargets)
                {
                    _ = remote.CancelActiveTurnAsync(target);
                }
                if (interruptByLedgerOrder)
                {
                    legacyHostName = remote.HostName;
                    return true;
                }
            }
        }
        else if (interruptByLedgerOrder)
        {
            if (bridge is Sessions.TerminalCollabSession)
            {
                interruptTargets.AddRange(activeTargets);
            }
            else
            {
                interruptTargets.Add(activeTargets[0]);
            }
        }

        if (interruptTargets.Count == 0) return false;

        // Don't wait out the agent's cancel grace period inside an MCP call.
        _ = Task.Run(async () =>
        {
            foreach (var target in interruptTargets)
            {
                try { await bridge.CancelActiveTurnAsync(target).ConfigureAwait(false); }
                catch { /* best effort */ }
            }
        }, CancellationToken.None);
        return false;
    }

    /* ==================== Helpers & Observers ==================== */

    /// <summary>
    /// Who a reply on <paramref name="thread"/> from <paramref name="responderItemId"/> goes to: the session that last wrote
    /// to the responder (so in a three-way thread the answer reaches whoever asked), else the thread's initiator.
    /// A user relay (from "user") is answered to the session the user typed in, which is the initiator.
    /// </summary>
    private static string? ResolveReplyRecipientLocked(CollabThreadRecord thread, string responderItemId)
    {
        for (var i = thread.Messages.Count - 1; i >= 0; i--)
        {
            var m = thread.Messages[i];
            if (m.ToItemId == responderItemId && m.FromItemId != responderItemId && m.FromItemId != "user")
            {
                return m.FromItemId;
            }
        }
        if (thread.InitiatorItemId != responderItemId && thread.InitiatorItemId.Length > 0)
        {
            return thread.InitiatorItemId;
        }
        return thread.ParticipantItemIds.FirstOrDefault(id => id != responderItemId);
    }

    private IReadOnlyList<Project> ResolveVisibleProjects(string callerItemId, string scope)
    {
        var current = _index.FindProjectOf(callerItemId) ?? _index.Current;
        if (current is null) return [];
        if (string.Equals(scope, "project", StringComparison.OrdinalIgnoreCase) || current.GroupId is null)
        {
            return [current];
        }
        var group = _index.Groups.FirstOrDefault(g => g.Id == current.GroupId);
        if (group is null || !group.MergeWorkspaces)
        {
            return [current];
        }
        return _index.Projects
            .Where(p => p.GroupId == group.Id && ProjectLocation.IsOnThisComputer(p))
            .ToList();
    }

    private bool IsPeerVisible(string callerItemId, string targetItemId)
    {
        var visibleProjects = ResolveVisibleProjects(callerItemId, "group");
        // One lookup instead of scanning every visible project's items.
        return _index.FindProjectOf(targetItemId) is { } owner
            && (visibleProjects.Contains(owner) || VisibleRemoteProjects().Contains(owner));
    }

    private int ComputeDelegationDepth(string itemId)
    {
        var depth = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var cur = _index.FindItem(itemId);
        while (cur?.ParentItemId is { Length: > 0 } parentId && seen.Add(parentId) && depth < 16)
        {
            depth++;
            cur = _index.FindItem(parentId);
        }
        return depth;
    }

    private string DescribeStatus(string itemId)
    {
        if (_sessions.Find(itemId) is { } gui)
        {
            lock (_ledger.Gate)
            {
                if (_ledger.Approvals.Any(kv => kv.Key.Child == itemId && !kv.Value.IsResolved)) return "waiting_approval";
            }
            return gui.IsBusy ? "working" : (gui.IsConnected ? "idle" : "disconnected");
        }
        return (_activity?.Of(itemId) ?? ItemActivity.Idle) switch
        {
            ItemActivity.Working => "working",
            ItemActivity.Waiting => "waiting_approval",
            ItemActivity.Done => "done",
            ItemActivity.Error => "error",
            _ => "idle",
        };
    }

    private string? BuildOneLineSummary(string itemId)
    {
        lock (_ledger.Gate)
        {
            var task = _ledger.Tasks.Values.LastOrDefault(t => t.TargetItemId == itemId);
            if (!string.IsNullOrWhiteSpace(task?.LatestActivity)) return task.LatestActivity;
        }
        if (_sessions.Find(itemId) is { } gui && !string.IsNullOrWhiteSpace(gui.CurrentStatusDetail))
        {
            return gui.CurrentStatusDetail;
        }
        return null;
    }

    private string ReadSessionContent(ProjectItem item, int maxTurns) =>
        _index.FindProjectOf(item.Id) is { } project && _sessions.TryAttach(project, item) is { } bridge
            ? bridge.ReadRecentSummary(maxTurns)
            : "(Session is not active in memory yet.)";

    private void OnActivityChanged(object? sender, string itemId)
    {
        if (_disposed || string.IsNullOrEmpty(itemId)) return;
        NotifyRelatedItemObservers(itemId, CollabChangeKind.Activity);
    }

    private void OnProjectsChanged(object? sender, ProjectChangedEventArgs e)
    {
        if (_disposed) return;
        if (e.Kind == ProjectChangeKind.ItemTitle && e.Item is { } renamed)
        {
            NotifyRelatedItemObservers(renamed.Id, CollabChangeKind.Title);
            return;
        }
        if (e.Kind == ProjectChangeKind.Items && e.Item is { } removed && _index.FindItem(removed.Id) is null)
        {
            CleanupRemovedItem(removed, notifyParent: true);
        }
        else if (e.Kind == ProjectChangeKind.Projects && e.Project is { } goneProject
            && _projects.Projects.All(p => p.Id != goneProject.Id))
        {
            var removedIds = new HashSet<string>(goneProject.Items.Select(i => i.Id), StringComparer.Ordinal);
            HashSet<string>? survivingParents = null;
            foreach (var item in goneProject.Items)
            {
                if (_index.FindItem(item.Id) is null)
                {
                    CleanupRemovedItem(item, notifyParent: false);
                }
                if (!string.IsNullOrEmpty(item.ParentItemId) && !removedIds.Contains(item.ParentItemId))
                {
                    (survivingParents ??= new HashSet<string>(StringComparer.Ordinal)).Add(item.ParentItemId);
                }
            }
            if (survivingParents is not null)
            {
                foreach (var parentId in survivingParents)
                {
                    RaiseChanged(parentId);
                }
            }
        }
    }

    private void CleanupRemovedItem(ProjectItem removed, bool notifyParent)
    {
        _server.RevokeToken(removed.Id);
        _cliInjector?.CleanupItem(removed.Id);
        var existingBridge = _sessions.Find(removed.Id);
        _sessions.Remove(removed.Id);
        _deliveryTracker.UnregisterExistingBridge(existingBridge);
        ClearChildApproval(removed.Id);
        // A removed session can never answer: settle every open task it owed, so its delegator stops waiting on it.
        AbortTasksForTarget(removed.Id, "The delegate session was removed before it answered.", failed: false, allOpenTasks: true, wakeCaller: false);
        if (notifyParent)
        {
            RaiseChangedForItems(CollabChangeKind.Topology, removed.Id, removed.ParentItemId);
        }
        else
        {
            RaiseChanged(removed.Id);
        }
    }

    private string FormatCallerLabel(ProjectItem item)
    {
        var agent = item.AgentId is not null ? (_catalog.Find(item.AgentId)?.Name ?? item.AgentId) : "Terminal";
        var label = string.Equals(item.DisplayTitle, agent, StringComparison.OrdinalIgnoreCase)
            ? agent
            : $"{agent} · {item.DisplayTitle}";
        // A session on another computer says where it runs, in every envelope and thread that names it. Read from the
        // sessions followed here (thread-safe) rather than by walking the projects, which belong to the UI thread.
        return _sessions.Find(item.Id) is RemoteCollabSession remote ? $"{label} @ {remote.HostName}" : label;
    }

    private static Task InvokeOnUiAsync(Action action) => CollabUi.InvokeAsync(action);

    private void RaiseChanged(string? itemId, CollabChangeKind kind = CollabChangeKind.Topology)
    {
        _ledger.SchedulePersist();
        if (string.IsNullOrEmpty(itemId))
        {
            NotifyAllItemObservers(null, kind);
        }
        else
        {
            NotifyRelatedItemObservers(itemId, kind);
        }
        Changed?.Invoke(itemId);
    }

    private void RaiseChangedForItems(CollabChangeKind kind, params string?[] itemIds)
    {
        var unique = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in itemIds)
        {
            if (!string.IsNullOrWhiteSpace(id)) unique.Add(id);
        }
        RaiseChangedForItems(kind, unique);
    }

    private void RaiseChangedForItems(CollabChangeKind kind, IReadOnlyCollection<string> itemIds)
    {
        _ledger.SchedulePersist();
        if (itemIds.Count == 0)
        {
            NotifyAllItemObservers(null, kind);
            Changed?.Invoke(null);
            return;
        }

        var targets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in itemIds)
        {
            CollectRelatedObservers(id, targets);
        }

        List<Action<string?, CollabChangeKind>> callbacks = [];
        lock (_observerGate)
        {
            foreach (var observerId in targets)
            {
                if (_itemObservers.TryGetValue(observerId, out var list))
                {
                    callbacks.AddRange(list);
                }
            }
        }
        var representative = itemIds.FirstOrDefault();
        foreach (var cb in callbacks)
        {
            cb(representative, kind);
        }
        foreach (var id in itemIds)
        {
            Changed?.Invoke(id);
        }
    }

    private void NotifyAllItemObservers(string? changedItemId, CollabChangeKind kind)
    {
        List<Action<string?, CollabChangeKind>> callbacks = [];
        lock (_observerGate)
        {
            foreach (var list in _itemObservers.Values)
            {
                callbacks.AddRange(list);
            }
        }
        foreach (var cb in callbacks)
        {
            cb(changedItemId, kind);
        }
    }

    private void NotifyRelatedItemObservers(string changedItemId, CollabChangeKind kind)
    {
        var targets = new HashSet<string>(StringComparer.Ordinal);
        CollectRelatedObservers(changedItemId, targets);
        List<Action<string?, CollabChangeKind>> callbacks = [];
        lock (_observerGate)
        {
            foreach (var observerId in targets)
            {
                if (_itemObservers.TryGetValue(observerId, out var list))
                {
                    callbacks.AddRange(list);
                }
            }
        }
        foreach (var cb in callbacks)
        {
            cb(changedItemId, kind);
        }
    }

    private void CollectRelatedObservers(string changedItemId, HashSet<string> targets)
    {
        targets.Add(changedItemId);
        if (_index.FindItem(changedItemId) is { ParentItemId: { Length: > 0 } parentId })
        {
            targets.Add(parentId);
        }
        foreach (var child in GetSpawnedChildren(changedItemId))
        {
            targets.Add(child.Id);
        }
        lock (_ledger.Gate)
        {
            _ledger.CollectRelatedItemsLocked(changedItemId, targets);
        }
    }

    private static JsonObject ToolOk(JsonObject payload) => CollabToolResult.Ok(payload);

    private static JsonObject ToolError(string message) => CollabToolResult.Error(message);

    internal static CollabIsolationMode? ParseIsolation(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "shared" => CollabIsolationMode.Shared,
        "worktree" => CollabIsolationMode.Worktree,
        "read_only" or "readonly" or "plan" => CollabIsolationMode.ReadOnly,
        _ => null,
    };

    public static string IsolationToKey(CollabIsolationMode mode) => mode switch
    {
        CollabIsolationMode.Worktree => "worktree",
        CollabIsolationMode.ReadOnly => "read_only",
        _ => "shared",
    };

    private static AgentSurface? ParseSurface(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "gui" or "acp" => AgentSurface.Gui,
        "terminal" or "cli" => AgentSurface.Terminal,
        _ => null,
    };

    private static string TruncateTitle(string text, int max = 32)
    {
        var firstLine = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
        return firstLine.Length <= max ? firstLine : firstLine[..max] + "…";
    }

    private static string TruncateBody(string text, int max) =>
        text.Length <= max ? text : text[..max] + "\n…(truncated)";

    private static string EscapeXml(string value) =>
        value.Replace("&", "&amp;", StringComparison.Ordinal)
             .Replace("\"", "&quot;", StringComparison.Ordinal)
             .Replace("<", "&lt;", StringComparison.Ordinal)
             .Replace(">", "&gt;", StringComparison.Ordinal);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _projects.Changed -= OnProjectsChanged;
        _activity?.Changed -= OnActivityChanged;
        _budgetGuard?.Tripped -= OnBudgetTripped;
        lock (_observerGate)
        {
            _itemObservers.Clear();
        }
        _index.Dispose();
        _ledger.SignalWaiters();
        _ledger.Dispose();
        _sessions.Dispose();
    }
}
