using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Octopus.Plugins.Usage;

/// <summary>One agent account's usage as a provider last reported it (design/plugins/11-补充能力.md §2.2, 12 §5).</summary>
/// <param name="Snapshot">The provider's snapshot: <c>windows</c>, <c>credits</c>, <c>session</c>, <c>source</c>, <c>unavailable</c>…</param>
public sealed record UsageState(string AgentId, string? Account, string ProviderPlugin, JsonObject Snapshot, DateTimeOffset UpdatedAt)
{
    /// <summary>No update for 10 minutes: the app shows "updated N minutes ago".</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(10);

    public bool IsStale(DateTimeOffset now) => now - UpdatedAt > StaleAfter;
}

/// <summary>
/// The usage the app shows in the indicator, the launcher and agent settings. Providers (plugins) only report data;
/// the registry keeps the last snapshot per agent and account, survives restarts in <c>usage-cache.json</c>, and
/// blanks windows whose reset time has passed so an old percentage is never shown as current.
/// </summary>
public sealed class UsageRegistry : IDisposable
{
    public const int MaxSnapshotBytes = 16 * 1024;

    private readonly string _cacheFile;
    private readonly ConcurrentDictionary<(string Agent, string Account), UsageState> _states = new();
    private readonly ConcurrentDictionary<string, string> _providers = new(StringComparer.Ordinal);
    private readonly Func<DateTimeOffset> _clock;
    private readonly object _writeGate = new();
    private Timer? _saveTimer;
    private int _savePending;

    public UsageRegistry(PluginPaths paths, Func<DateTimeOffset>? clock = null)
    {
        _cacheFile = Path.Combine(Path.GetDirectoryName(paths.PluginsDirectory)!, "usage-cache.json");
        _clock = clock ?? (() => DateTimeOffset.Now);
        Load();
    }

    /// <summary>(agent, account) whose usage changed.</summary>
    public event EventHandler<(string AgentId, string? Account)>? Changed;

    /// <summary>The plugin providing usage for an agent; the first registration wins until it unregisters.</summary>
    public bool TryClaim(string agentId, string pluginId) => _providers.GetOrAdd(agentId, pluginId) == pluginId;

    public void Release(string pluginId)
    {
        foreach (var (agent, owner) in _providers)
        {
            if (owner == pluginId) _providers.TryRemove(agent, out _);
        }
    }

    public string? ProviderOf(string agentId) => _providers.GetValueOrDefault(agentId);

    public void Update(string agentId, string pluginId, JsonObject snapshot, int? knownUtf8Bytes = null)
    {
        var bytes = knownUtf8Bytes ?? System.Text.Encoding.UTF8.GetByteCount(snapshot.ToJsonString());
        if (bytes > MaxSnapshotBytes)
        {
            throw new ArgumentException($"A usage snapshot is limited to {MaxSnapshotBytes / 1024} KB.");
        }
        var account = snapshot["account"]?.GetValue<string>();
        _states[(agentId, account ?? "")] = new UsageState(agentId, account, pluginId, snapshot, _clock());
        ScheduleSave();
        Changed?.Invoke(this, (agentId, account));
    }

    public void Clear(string agentId, string? account)
    {
        var removed = account is null
            ? _states.Keys.Where(k => k.Agent == agentId).ToList().Count(k => _states.TryRemove(k, out _))
            : _states.TryRemove((agentId, account), out _) ? 1 : 0;
        if (removed == 0) return;
        ScheduleSave();
        Changed?.Invoke(this, (agentId, account));
    }

    /// <summary>Writes any pending usage updates to <c>usage-cache.json</c> immediately.</summary>
    public void Flush()
    {
        if (Interlocked.Exchange(ref _savePending, 0) != 0) Save();
    }

    public void Dispose()
    {
        Timer? timer;
        lock (_writeGate)
        {
            timer = _saveTimer;
            _saveTimer = null;
        }
        timer?.Dispose();
        Flush();
    }

    private void ScheduleSave()
    {
        Interlocked.Exchange(ref _savePending, 1);
        lock (_writeGate)
        {
            _saveTimer ??= new Timer(_ => Flush(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _saveTimer.Change(TimeSpan.FromMilliseconds(1500), Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>The usage of an agent: the given account, or the most recently updated one.</summary>
    public UsageState? Get(string agentId, string? account = null)
    {
        var state = account is not null
            ? _states.GetValueOrDefault((agentId, account))
            : _states.Values.Where(s => s.AgentId == agentId).MaxBy(s => s.UpdatedAt);
        return state is null ? null : WithResetWindows(state);
    }

    public IReadOnlyList<UsageState> All => _states.Values.Select(WithResetWindows).ToList();

    /// <summary>A window whose reset time has passed shows "reset" instead of its old percentage.</summary>
    private UsageState WithResetWindows(UsageState state)
    {
        if (state.Snapshot["windows"] is not JsonArray windows || windows.Count == 0) return state;
        var nowMs = _clock().ToUnixTimeMilliseconds();
        var needsReset = false;
        for (var i = 0; i < windows.Count; i++)
        {
            if (windows[i] is JsonObject window
                && window["resetsAt"] is JsonValue reset
                && reset.TryGetValue<double>(out var at)
                && at <= nowMs
                && window["usedPercent"] is not null)
            {
                needsReset = true;
                break;
            }
        }
        if (!needsReset) return state;

        var copy = (JsonObject)state.Snapshot.DeepClone();
        foreach (var window in ((JsonArray)copy["windows"]!).OfType<JsonObject>())
        {
            if (window["resetsAt"] is JsonValue reset && reset.TryGetValue<double>(out var at) && at <= nowMs && window["usedPercent"] is not null)
            {
                window.Remove("usedPercent");
                window["reset"] = true;
            }
        }
        return state with { Snapshot = copy };
    }

    private void Save()
    {
        var all = new JsonArray();
        foreach (var state in _states.Values)
        {
            all.Add((JsonNode)new JsonObject
            {
                ["agent"] = state.AgentId,
                ["account"] = state.Account,
                ["provider"] = state.ProviderPlugin,
                ["updatedAt"] = state.UpdatedAt.ToUnixTimeMilliseconds(),
                ["snapshot"] = state.Snapshot.DeepClone(),
            });
        }
        lock (_writeGate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_cacheFile)!);
                var temp = $"{_cacheFile}.{Guid.NewGuid():N}.tmp";
                File.WriteAllText(temp, all.ToJsonString());
                File.Move(temp, _cacheFile, overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_cacheFile) || JsonNode.Parse(File.ReadAllText(_cacheFile)) is not JsonArray all) return;
            foreach (var item in all.OfType<JsonObject>())
            {
                if (item["agent"]?.GetValue<string>() is not { } agent || item["snapshot"] is not JsonObject snapshot) continue;
                var account = item["account"]?.GetValue<string>();
                var updated = DateTimeOffset.FromUnixTimeMilliseconds((long)(item["updatedAt"]?.GetValue<double>() ?? 0));
                _states[(agent, account ?? "")] = new UsageState(agent, account, item["provider"]?.GetValue<string>() ?? "", (JsonObject)snapshot.DeepClone(), updated);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
        }
    }
}
