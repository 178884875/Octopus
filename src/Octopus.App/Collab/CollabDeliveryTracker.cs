using System.Runtime.CompilerServices;

namespace Octopus.App.Collab;

/// <summary>
/// Tracks per-bridge delivery ownership and in-flight delivery IDs independently of <see cref="Ledger.CollabLedger"/>.
/// All operations use a leaf lock and never invoke external callbacks or acquire the ledger gate.
/// </summary>
internal sealed class CollabDeliveryTracker
{
    internal sealed class BridgeLifetime
    {
        private readonly object _gate = new();
        private readonly HashSet<string> _deliveryIds = new(StringComparer.Ordinal);
        private long _generation;
        private bool _unregistered;

        public bool IsActive(long capturedGeneration)
        {
            lock (_gate) return !_unregistered && _generation == capturedGeneration;
        }

        public void MarkRegistered()
        {
            lock (_gate) _unregistered = false;
        }

        public HashSet<string> MarkUnregisteredAndTakeDeliveries()
        {
            lock (_gate)
            {
                _generation++;
                _unregistered = true;
                var snapshot = new HashSet<string>(_deliveryIds, StringComparer.Ordinal);
                _deliveryIds.Clear();
                return snapshot;
            }
        }

        public bool TryBeginDelivery(string? deliveryId, out long capturedGeneration)
        {
            lock (_gate)
            {
                if (_unregistered)
                {
                    capturedGeneration = _generation;
                    return false;
                }
                capturedGeneration = _generation;
                if (!string.IsNullOrWhiteSpace(deliveryId))
                {
                    _deliveryIds.Add(deliveryId);
                }
                return true;
            }
        }

        public bool TryTrackDeliveryIfActive(string? deliveryId)
        {
            if (string.IsNullOrWhiteSpace(deliveryId)) return false;
            lock (_gate)
            {
                if (_unregistered) return false;
                _deliveryIds.Add(deliveryId);
                return true;
            }
        }

        public void UntrackDelivery(string? deliveryId)
        {
            if (string.IsNullOrWhiteSpace(deliveryId)) return;
            lock (_gate)
            {
                _deliveryIds.Remove(deliveryId);
            }
        }
    }

    internal sealed class InFlightDelivery : IDisposable
    {
        private readonly object _ctsGate = new();
        private readonly CancellationTokenSource _cts;
        private bool _cancelled;
        private bool _disposed;

        public InFlightDelivery(CancellationToken callerToken)
        {
            _cts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        }

        public CancellationToken Token => _cts.Token;

        public bool IsCancelled
        {
            get
            {
                lock (_ctsGate) return _cancelled;
            }
        }

        public bool TryCancel()
        {
            lock (_ctsGate)
            {
                if (_cancelled) return false;
                _cancelled = true;
                if (_disposed) return false;
                try { _cts.Cancel(); } catch (ObjectDisposedException) { }
                return true;
            }
        }

        public void Dispose()
        {
            lock (_ctsGate)
            {
                if (_disposed) return;
                _disposed = true;
                _cts.Dispose();
            }
        }
    }

    private readonly ConditionalWeakTable<ICollabSessionBridge, BridgeLifetime> _bridgeLifetimes = new();
    private readonly object _gate = new();
    private readonly Dictionary<string, BridgeLifetime> _deliveryLifetimeById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _inFlightByTarget = new(StringComparer.Ordinal);
    private readonly Dictionary<string, InFlightDelivery> _inFlightByDeliveryId = new(StringComparer.Ordinal);
    private readonly HashSet<string> _dispatchedDeliveryIds = new(StringComparer.Ordinal);

    public BridgeLifetime GetOrCreateLifetime(ICollabSessionBridge bridge) =>
        _bridgeLifetimes.GetOrCreateValue(bridge);

    public void MarkRegistered(ICollabSessionBridge bridge)
    {
        if (_bridgeLifetimes.TryGetValue(bridge, out var lifetime))
        {
            lifetime.MarkRegistered();
        }
    }

    public bool TryBeginDelivery(
        BridgeLifetime lifetime,
        string targetItemId,
        string? deliveryId,
        CancellationToken callerToken,
        out long capturedGeneration,
        out InFlightDelivery? inFlight)
    {
        lock (_gate)
        {
            if (!lifetime.TryBeginDelivery(deliveryId, out capturedGeneration))
            {
                inFlight = null;
                return false;
            }
            inFlight = new InFlightDelivery(callerToken);
            if (!string.IsNullOrWhiteSpace(deliveryId))
            {
                _deliveryLifetimeById[deliveryId] = lifetime;
                _inFlightByDeliveryId[deliveryId] = inFlight;
                if (!_inFlightByTarget.TryGetValue(targetItemId, out var set))
                {
                    set = new HashSet<string>(StringComparer.Ordinal);
                    _inFlightByTarget[targetItemId] = set;
                }
                set.Add(deliveryId);
            }
            return true;
        }
    }

    public void EndInFlight(string targetItemId, string? deliveryId, InFlightDelivery? inFlight)
    {
        lock (_gate)
        {
            if (!string.IsNullOrWhiteSpace(deliveryId))
            {
                if (_inFlightByTarget.TryGetValue(targetItemId, out var set))
                {
                    set.Remove(deliveryId);
                    if (set.Count == 0) _inFlightByTarget.Remove(targetItemId);
                }
                if (inFlight is not null
                    && _inFlightByDeliveryId.TryGetValue(deliveryId, out var mapped)
                    && ReferenceEquals(mapped, inFlight))
                {
                    _inFlightByDeliveryId.Remove(deliveryId);
                }
            }
        }
        inFlight?.Dispose();
    }

    public bool CancelInFlightDelivery(string? deliveryId)
    {
        if (string.IsNullOrWhiteSpace(deliveryId)) return false;
        InFlightDelivery? inFlight;
        lock (_gate)
        {
            _inFlightByDeliveryId.TryGetValue(deliveryId, out inFlight);
        }
        return inFlight is not null && inFlight.TryCancel();
    }

    public int CancelInFlightDeliveries(IEnumerable<string?> deliveryIds)
    {
        var cancelled = 0;
        foreach (var id in deliveryIds)
        {
            if (CancelInFlightDelivery(id)) cancelled++;
        }
        return cancelled;
    }

    public bool HasInFlight(string targetItemId, string? deliveryId)
    {
        if (string.IsNullOrWhiteSpace(deliveryId)) return false;
        lock (_gate)
        {
            return _inFlightByTarget.TryGetValue(targetItemId, out var set) && set.Contains(deliveryId);
        }
    }

    public void MarkDispatched(string? deliveryId)
    {
        if (string.IsNullOrWhiteSpace(deliveryId)) return;
        lock (_gate)
        {
            _dispatchedDeliveryIds.Add(deliveryId);
        }
    }

    public bool WasDispatched(string? deliveryId)
    {
        if (string.IsNullOrWhiteSpace(deliveryId)) return false;
        lock (_gate)
        {
            return _dispatchedDeliveryIds.Contains(deliveryId);
        }
    }

    public void TransferDeliveryIfActive(BridgeLifetime targetLifetime, string deliveryId)
    {
        if (string.IsNullOrWhiteSpace(deliveryId)) return;
        lock (_gate)
        {
            if (targetLifetime.TryTrackDeliveryIfActive(deliveryId))
            {
                _deliveryLifetimeById[deliveryId] = targetLifetime;
            }
        }
    }

    public HashSet<string> UnregisterBridge(ICollabSessionBridge bridge)
    {
        var lifetime = _bridgeLifetimes.GetOrCreateValue(bridge);
        return UnregisterLifetime(lifetime);
    }

    public HashSet<string> UnregisterExistingBridge(ICollabSessionBridge? bridge)
    {
        if (bridge is null || !_bridgeLifetimes.TryGetValue(bridge, out var lifetime))
        {
            return [];
        }
        return UnregisterLifetime(lifetime);
    }

    private HashSet<string> UnregisterLifetime(BridgeLifetime lifetime)
    {
        List<InFlightDelivery>? toCancel = null;
        HashSet<string> deliveries;
        lock (_gate)
        {
            deliveries = lifetime.MarkUnregisteredAndTakeDeliveries();
            foreach (var id in deliveries)
            {
                if (_deliveryLifetimeById.TryGetValue(id, out var mapped) && ReferenceEquals(mapped, lifetime))
                {
                    _deliveryLifetimeById.Remove(id);
                }
                if (_inFlightByDeliveryId.TryGetValue(id, out var inFlight))
                {
                    (toCancel ??= []).Add(inFlight);
                }
                _dispatchedDeliveryIds.Remove(id);
            }
        }
        if (toCancel is not null)
        {
            foreach (var inFlight in toCancel) inFlight.TryCancel();
        }
        return deliveries;
    }

    public void UntrackDeliveryForOwner(BridgeLifetime ownerLifetime, string? deliveryId)
    {
        if (string.IsNullOrWhiteSpace(deliveryId)) return;
        lock (_gate)
        {
            ownerLifetime.UntrackDelivery(deliveryId);
            if (_deliveryLifetimeById.TryGetValue(deliveryId, out var mapped) && ReferenceEquals(mapped, ownerLifetime))
            {
                _deliveryLifetimeById.Remove(deliveryId);
            }
            _dispatchedDeliveryIds.Remove(deliveryId);
        }
    }

    public void UntrackDelivery(ICollabSessionBridge? currentBridge, string? deliveryId)
    {
        if (string.IsNullOrWhiteSpace(deliveryId)) return;
        lock (_gate)
        {
            _dispatchedDeliveryIds.Remove(deliveryId);
            if (_deliveryLifetimeById.Remove(deliveryId, out var ownerLifetime))
            {
                ownerLifetime.UntrackDelivery(deliveryId);
                return;
            }
        }
        if (currentBridge is not null && _bridgeLifetimes.TryGetValue(currentBridge, out var lifetime))
        {
            lifetime.UntrackDelivery(deliveryId);
        }
    }

    public void UntrackDeliveries(ICollabSessionBridge? currentBridge, IEnumerable<string?> deliveryIds)
    {
        foreach (var id in deliveryIds)
        {
            UntrackDelivery(currentBridge, id);
        }
    }

    /// <summary>Tracked delivery count (internal diagnostic/test helper).</summary>
    internal int TrackedDeliveryCount
    {
        get
        {
            lock (_gate) return _deliveryLifetimeById.Count;
        }
    }

    /// <summary>Matches a candidate collaboration turn identity against a target turn selector.</summary>
    public static bool MatchesTurn(CollabTurnRef candidate, CollabTurnRef target) =>
        MatchesIdentity(candidate.ThreadId, candidate.TaskId, candidate.DeliveryId, target.ThreadId, target.TaskId, target.DeliveryId);

    public static bool MatchesIdentity(
        string? candidateThreadId,
        string? candidateTaskId,
        string? candidateDeliveryId,
        string? threadId,
        string? taskId,
        string? deliveryId)
    {
        if (!string.IsNullOrWhiteSpace(deliveryId))
        {
            return !string.IsNullOrWhiteSpace(candidateDeliveryId)
                && string.Equals(candidateDeliveryId, deliveryId, StringComparison.Ordinal);
        }
        var hasThread = !string.IsNullOrWhiteSpace(threadId);
        var hasTask = !string.IsNullOrWhiteSpace(taskId);
        if (hasThread && hasTask)
        {
            var hasCandidateThread = !string.IsNullOrWhiteSpace(candidateThreadId);
            var hasCandidateTask = !string.IsNullOrWhiteSpace(candidateTaskId);
            if (hasCandidateThread && hasCandidateTask)
            {
                return string.Equals(candidateThreadId, threadId, StringComparison.Ordinal)
                    && string.Equals(candidateTaskId, taskId, StringComparison.Ordinal);
            }
            return (hasCandidateTask && string.Equals(candidateTaskId, taskId, StringComparison.Ordinal))
                || (hasCandidateThread && string.Equals(candidateThreadId, threadId, StringComparison.Ordinal));
        }
        if (hasTask)
        {
            return string.Equals(candidateTaskId, taskId, StringComparison.Ordinal);
        }
        if (hasThread)
        {
            return string.Equals(candidateThreadId, threadId, StringComparison.Ordinal);
        }
        return false;
    }
}
