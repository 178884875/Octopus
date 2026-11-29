namespace Octopus.Core.Usage;

/// <summary>Actions taken when an estimated usage budget limit is exceeded.</summary>
public static class UsageBudgetActions
{
    /// <summary>Pause running agents and block new agent launches/turns until budget resets or user grants bypass.</summary>
    public const string PauseAllAgents = "pause_all";
    /// <summary>Only pause/block background and delegated agents; interactive turns continue with a warning.</summary>
    public const string PauseBackgroundOnly = "pause_background";
    /// <summary>Keep running, but downgrade new launches and turns to <see cref="UsageBudgetSettings.FallbackModelId"/>.</summary>
    public const string FallbackModel = "fallback_model";
    /// <summary>Warn visibly in the shell without blocking agent launches or turns.</summary>
    public const string WarnOnly = "warn_only";

    public static bool IsKnown(string? value) => value is PauseAllAgents or PauseBackgroundOnly or FallbackModel or WarnOnly;
}

/// <summary>Hard spending budget limits and circuit-breaker behavior (persisted in <c>settings.json</c>).</summary>
public sealed class UsageBudgetSettings
{
    /// <summary>Master switch for hard budget enforcement.</summary>
    public bool Enabled { get; set; }

    /// <summary>Estimated daily spend limit in USD (null or &lt;= 0 disables daily cap).</summary>
    public double? DailyLimitUsd { get; set; }

    /// <summary>Estimated rolling 7-day spend limit in USD (null or &lt;= 0 disables weekly cap).</summary>
    public double? WeeklyLimitUsd { get; set; }

    /// <summary>Estimated 30-day / monthly spend limit in USD (null or &lt;= 0 disables monthly cap).</summary>
    public double? MonthlyLimitUsd { get; set; }

    /// <summary>Action taken once any enabled limit is reached (<see cref="UsageBudgetActions"/>).</summary>
    public string Action { get; set; } = UsageBudgetActions.PauseAllAgents;

    /// <summary>Cheaper fallback model ID used when <see cref="Action"/> is <see cref="UsageBudgetActions.FallbackModel"/>.</summary>
    public string? FallbackModelId { get; set; }

    /// <summary>Optional per-agent daily USD caps (keyed by agent ID, e.g. <c>claude</c>, <c>codex</c>).</summary>
    public Dictionary<string, double> PerAgentDailyLimits { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Optional per-project daily USD caps (keyed by project root path).</summary>
    public Dictionary<string, double> PerProjectDailyLimits { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Multiplier over rolling average turn tokens that triggers a single-turn spike alert (0 disables).</summary>
    public double SingleTurnSpikeMultiplier { get; set; } = 10.0;

    public string EffectiveAction() => UsageBudgetActions.IsKnown(Action) ? Action : UsageBudgetActions.PauseAllAgents;
}

/// <summary>Latest estimated USD spend reported by the usage tracker plugin (or tests).</summary>
public sealed record UsageSpendSnapshot(
    double TodayUsd,
    double WeekUsd,
    double MonthUsd,
    IReadOnlyDictionary<string, double>? PerAgentTodayUsd = null,
    IReadOnlyDictionary<string, double>? PerProjectTodayUsd = null,
    DateTimeOffset? UpdatedAt = null);

/// <summary>Current evaluated state of the budget circuit breaker.</summary>
public sealed record UsageBudgetStatus(
    bool Enabled,
    bool IsTripped,
    string? Scope,
    string? ScopeKey,
    double LimitUsd,
    double CurrentUsd,
    string Action,
    double TodayUsd,
    double WeekUsd,
    double MonthUsd,
    double ForecastTodayUsd,
    bool IsBypassActive,
    int BypassRemainingRuns,
    DateTimeOffset? BypassUntilUtc,
    string? SpikeAlert,
    DateTimeOffset? UpdatedAt)
{
    public string SummaryReason => !IsTripped
        ? ""
        : Scope switch
        {
            "daily" => $"Estimated daily spend (${CurrentUsd:F2}) reached limit (${LimitUsd:F2}).",
            "weekly" => $"Estimated weekly spend (${CurrentUsd:F2}) reached limit (${LimitUsd:F2}).",
            "monthly" => $"Estimated monthly spend (${CurrentUsd:F2}) reached limit (${LimitUsd:F2}).",
            "agent" => $"Estimated daily spend for '{ScopeKey}' (${CurrentUsd:F2}) reached limit (${LimitUsd:F2}).",
            "project" => $"Estimated daily spend for project '{ScopeKey}' (${CurrentUsd:F2}) reached limit (${LimitUsd:F2}).",
            _ => $"Estimated spend (${CurrentUsd:F2}) reached limit (${LimitUsd:F2}).",
        };
}

/// <summary>Outcome of checking whether an agent launch or turn is permitted under the budget guard.</summary>
public sealed record UsageBudgetDecision(
    bool Allowed,
    string? BlockedReason = null,
    string? OverrideModelId = null,
    bool IsWarningOnly = false)
{
    public static UsageBudgetDecision Permit { get; } = new(true);
}

/// <summary>
/// Host-level hard budget circuit breaker. Receives estimated spend snapshots from the usage plugin
/// and gates agent launches, ACP turns, and multi-agent delegations.
/// </summary>
public interface IUsageBudgetGuard
{
    UsageBudgetStatus CurrentStatus { get; }
    UsageSpendSnapshot CurrentSpend { get; }

    event EventHandler<UsageBudgetStatus>? Changed;
    event EventHandler<UsageBudgetStatus>? Tripped;

    void UpdateSettings(UsageBudgetSettings settings);
    void ReportSpend(UsageSpendSnapshot snapshot);
    void ReportTurnTokens(long totalTokens);

    UsageBudgetDecision CheckLaunch(string? agentId = null, string? projectPath = null, bool isBackground = false, bool consumeOneTimeBypass = false);

    void GrantOneTimeBypass(int runs = 1);
    void GrantTemporaryBypass(TimeSpan duration);
    void ResetBypass();
    void ClearSpikeAlert();
}

/// <summary>Thread-safe default implementation of <see cref="IUsageBudgetGuard"/>.</summary>
public sealed class UsageBudgetGuard : IUsageBudgetGuard
{
    private readonly Lock _gate = new();
    private readonly Func<DateTimeOffset> _clock;
    private UsageBudgetSettings _settings;
    private UsageSpendSnapshot _spend = new(0, 0, 0);
    private UsageBudgetStatus _status;
    private int _bypassRemainingRuns;
    private DateTimeOffset? _bypassUntilUtc;
    private long _turnCount;
    private double _avgTurnTokens;
    private string? _spikeAlert;

    public UsageBudgetGuard(UsageBudgetSettings? initialSettings = null, Func<DateTimeOffset>? clock = null)
    {
        _settings = initialSettings ?? new UsageBudgetSettings();
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _status = EvaluateLocked(_clock());
    }

    public UsageBudgetStatus CurrentStatus { get { lock (_gate) return _status; } }
    public UsageSpendSnapshot CurrentSpend { get { lock (_gate) return _spend; } }

    public event EventHandler<UsageBudgetStatus>? Changed;
    public event EventHandler<UsageBudgetStatus>? Tripped;

    public void UpdateSettings(UsageBudgetSettings settings)
    {
        UsageBudgetStatus next;
        bool newlyTripped;
        lock (_gate)
        {
            var wasTripped = _status.IsTripped;
            _settings = settings ?? new UsageBudgetSettings();
            next = EvaluateLocked(_clock());
            _status = next;
            newlyTripped = !wasTripped && next.IsTripped && !next.IsBypassActive;
        }
        Changed?.Invoke(this, next);
        if (newlyTripped) Tripped?.Invoke(this, next);
    }

    public void ReportSpend(UsageSpendSnapshot snapshot)
    {
        UsageBudgetStatus next;
        bool newlyTripped;
        lock (_gate)
        {
            var wasTripped = _status.IsTripped;
            _spend = new UsageSpendSnapshot(
                Math.Max(0, snapshot.TodayUsd),
                Math.Max(0, snapshot.WeekUsd),
                Math.Max(0, snapshot.MonthUsd),
                snapshot.PerAgentTodayUsd is null
                    ? null
                    : new Dictionary<string, double>(snapshot.PerAgentTodayUsd, StringComparer.OrdinalIgnoreCase),
                snapshot.PerProjectTodayUsd is null
                    ? null
                    : new Dictionary<string, double>(snapshot.PerProjectTodayUsd, StringComparer.OrdinalIgnoreCase),
                snapshot.UpdatedAt ?? _clock());
            next = EvaluateLocked(_clock());
            _status = next;
            newlyTripped = !wasTripped && next.IsTripped && !next.IsBypassActive;
        }
        Changed?.Invoke(this, next);
        if (newlyTripped) Tripped?.Invoke(this, next);
    }

    public void ReportTurnTokens(long totalTokens)
    {
        if (totalTokens <= 0) return;
        UsageBudgetStatus? updated = null;
        lock (_gate)
        {
            var mult = _settings.SingleTurnSpikeMultiplier;
            if (_turnCount >= 3 && mult > 1.0 && _avgTurnTokens > 0 && totalTokens >= _avgTurnTokens * mult)
            {
                _spikeAlert = $"Single-turn token spike detected: {totalTokens:N0} tokens (~{totalTokens / _avgTurnTokens:F1}x average). Possible context explosion.";
                updated = _status = EvaluateLocked(_clock());
            }
            _turnCount++;
            _avgTurnTokens = _turnCount == 1
                ? totalTokens
                : (_avgTurnTokens * 0.8) + (totalTokens * 0.2);
        }
        if (updated is not null) Changed?.Invoke(this, updated);
    }

    public void ClearSpikeAlert()
    {
        UsageBudgetStatus next;
        lock (_gate)
        {
            if (_spikeAlert is null) return;
            _spikeAlert = null;
            next = _status = EvaluateLocked(_clock());
        }
        Changed?.Invoke(this, next);
    }

    public UsageBudgetDecision CheckLaunch(
        string? agentId = null,
        string? projectPath = null,
        bool isBackground = false,
        bool consumeOneTimeBypass = false)
    {
        UsageBudgetStatus? notifyStatus = null;
        UsageBudgetDecision decision;

        lock (_gate)
        {
            var now = _clock();
            var status = EvaluateLocked(now, agentId, projectPath);
            if (!status.IsTripped)
            {
                return UsageBudgetDecision.Permit;
            }

            if (IsBypassActiveLocked(now))
            {
                if (consumeOneTimeBypass && _bypassRemainingRuns > 0 && (_bypassUntilUtc is null || _bypassUntilUtc <= now))
                {
                    _bypassRemainingRuns--;
                    notifyStatus = _status = EvaluateLocked(now);
                }
                decision = new UsageBudgetDecision(true, IsWarningOnly: true);
            }
            else
            {
                var action = _settings.EffectiveAction();
                decision = action switch
                {
                    UsageBudgetActions.WarnOnly => new UsageBudgetDecision(true, status.SummaryReason, IsWarningOnly: true),
                    UsageBudgetActions.PauseBackgroundOnly when !isBackground => new UsageBudgetDecision(true, status.SummaryReason, IsWarningOnly: true),
                    UsageBudgetActions.FallbackModel when !string.IsNullOrWhiteSpace(_settings.FallbackModelId) =>
                        new UsageBudgetDecision(true, status.SummaryReason, OverrideModelId: _settings.FallbackModelId!.Trim(), IsWarningOnly: true),
                    _ => new UsageBudgetDecision(false, status.SummaryReason),
                };
            }
        }

        if (notifyStatus is not null) Changed?.Invoke(this, notifyStatus);
        return decision;
    }

    public void GrantOneTimeBypass(int runs = 1)
    {
        UsageBudgetStatus next;
        lock (_gate)
        {
            _bypassRemainingRuns = Math.Max(1, _bypassRemainingRuns + Math.Max(1, runs));
            next = _status = EvaluateLocked(_clock());
        }
        Changed?.Invoke(this, next);
    }

    public void GrantTemporaryBypass(TimeSpan duration)
    {
        UsageBudgetStatus next;
        lock (_gate)
        {
            var now = _clock();
            _bypassUntilUtc = now + (duration > TimeSpan.Zero ? duration : TimeSpan.FromMinutes(30));
            next = _status = EvaluateLocked(now);
        }
        Changed?.Invoke(this, next);
    }

    public void ResetBypass()
    {
        UsageBudgetStatus next;
        lock (_gate)
        {
            _bypassRemainingRuns = 0;
            _bypassUntilUtc = null;
            next = _status = EvaluateLocked(_clock());
        }
        Changed?.Invoke(this, next);
    }

    private bool IsBypassActiveLocked(DateTimeOffset now) =>
        _bypassRemainingRuns > 0 || (_bypassUntilUtc is { } until && until > now);

    private UsageBudgetStatus EvaluateLocked(DateTimeOffset now, string? targetAgentId = null, string? targetProjectPath = null)
    {
        var bypassActive = IsBypassActiveLocked(now);
        var forecastToday = ComputeTodayForecast(_spend.TodayUsd, now.ToLocalTime());
        var action = _settings.EffectiveAction();

        if (!_settings.Enabled)
        {
            return new UsageBudgetStatus(
                Enabled: false,
                IsTripped: false,
                Scope: null,
                ScopeKey: null,
                LimitUsd: 0,
                CurrentUsd: 0,
                Action: action,
                TodayUsd: _spend.TodayUsd,
                WeekUsd: _spend.WeekUsd,
                MonthUsd: _spend.MonthUsd,
                ForecastTodayUsd: forecastToday,
                IsBypassActive: bypassActive,
                BypassRemainingRuns: _bypassRemainingRuns,
                BypassUntilUtc: _bypassUntilUtc,
                SpikeAlert: _spikeAlert,
                UpdatedAt: _spend.UpdatedAt);
        }

        string? trippedScope = null;
        string? scopeKey = null;
        double limit = 0;
        double current = 0;

        if (_settings.DailyLimitUsd is > 0 and var dailyLimit && _spend.TodayUsd >= dailyLimit)
        {
            trippedScope = "daily";
            limit = dailyLimit;
            current = _spend.TodayUsd;
        }
        else if (_settings.WeeklyLimitUsd is > 0 and var weeklyLimit && _spend.WeekUsd >= weeklyLimit)
        {
            trippedScope = "weekly";
            limit = weeklyLimit;
            current = _spend.WeekUsd;
        }
        else if (_settings.MonthlyLimitUsd is > 0 and var monthlyLimit && _spend.MonthUsd >= monthlyLimit)
        {
            trippedScope = "monthly";
            limit = monthlyLimit;
            current = _spend.MonthUsd;
        }

        // Check per-agent daily limit (either for targetAgentId, or any agent for global status)
        if (trippedScope is null && _settings.PerAgentDailyLimits.Count > 0 && _spend.PerAgentTodayUsd is { Count: > 0 } agentSpend)
        {
            if (!string.IsNullOrWhiteSpace(targetAgentId))
            {
                if (_settings.PerAgentDailyLimits.TryGetValue(targetAgentId, out var aLimit) && aLimit > 0
                    && agentSpend.TryGetValue(targetAgentId, out var aSpend) && aSpend >= aLimit)
                {
                    trippedScope = "agent";
                    scopeKey = targetAgentId;
                    limit = aLimit;
                    current = aSpend;
                }
            }
            else
            {
                foreach (var (agent, aLimit) in _settings.PerAgentDailyLimits)
                {
                    if (aLimit > 0 && agentSpend.TryGetValue(agent, out var aSpend) && aSpend >= aLimit)
                    {
                        trippedScope = "agent";
                        scopeKey = agent;
                        limit = aLimit;
                        current = aSpend;
                        break;
                    }
                }
            }
        }

        // Check per-project daily limit
        if (trippedScope is null && _settings.PerProjectDailyLimits.Count > 0 && _spend.PerProjectTodayUsd is { Count: > 0 } projSpend)
        {
            if (!string.IsNullOrWhiteSpace(targetProjectPath))
            {
                if (_settings.PerProjectDailyLimits.TryGetValue(targetProjectPath, out var pLimit) && pLimit > 0
                    && projSpend.TryGetValue(targetProjectPath, out var pSpend) && pSpend >= pLimit)
                {
                    trippedScope = "project";
                    scopeKey = targetProjectPath;
                    limit = pLimit;
                    current = pSpend;
                }
            }
        }

        return new UsageBudgetStatus(
            Enabled: true,
            IsTripped: trippedScope is not null,
            Scope: trippedScope,
            ScopeKey: scopeKey,
            LimitUsd: limit,
            CurrentUsd: current,
            Action: action,
            TodayUsd: _spend.TodayUsd,
            WeekUsd: _spend.WeekUsd,
            MonthUsd: _spend.MonthUsd,
            ForecastTodayUsd: forecastToday,
            IsBypassActive: bypassActive,
            BypassRemainingRuns: _bypassRemainingRuns,
            BypassUntilUtc: _bypassUntilUtc,
            SpikeAlert: _spikeAlert,
            UpdatedAt: _spend.UpdatedAt);
    }

    private static double ComputeTodayForecast(double todayUsd, DateTimeOffset localNow)
    {
        if (todayUsd <= 0) return 0;
        var elapsedHours = localNow.TimeOfDay.TotalHours;
        if (elapsedHours < 0.25) return todayUsd;
        return Math.Round(todayUsd * (24.0 / elapsedHours), 2);
    }
}
