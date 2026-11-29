using Octopus.Core.Usage;
using Xunit;

namespace Octopus.App.Tests.Settings;

/// <summary>Regression tests for Issue #78 (hard usage budget circuit breaker, actions, bypasses, and spike alerts).</summary>
public sealed class UsageBudgetGuardTests
{
    [Fact]
    public void Issue78_HardBudgetGuard_TripsOnDailyWeeklyMonthlyAndPerAgentLimits()
    {
        var now = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
        var guard = new UsageBudgetGuard(
            new UsageBudgetSettings
            {
                Enabled = true,
                DailyLimitUsd = 10.0,
                WeeklyLimitUsd = 50.0,
                MonthlyLimitUsd = 150.0,
                Action = UsageBudgetActions.PauseAllAgents,
                PerAgentDailyLimits = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["codex"] = 3.0 },
            },
            clock: () => now);

        UsageBudgetStatus? trippedEvent = null;
        guard.Tripped += (_, s) => trippedEvent = s;

        // Under global daily limit, but codex crosses per-agent limit.
        guard.ReportSpend(new UsageSpendSnapshot(
            TodayUsd: 4.0,
            WeekUsd: 12.0,
            MonthUsd: 20.0,
            PerAgentTodayUsd: new Dictionary<string, double> { ["claude"] = 1.0, ["codex"] = 3.5 }));

        Assert.True(guard.CheckLaunch("claude").Allowed);
        Assert.False(guard.CheckLaunch("codex").Allowed);

        // Cross global daily limit -> trips and fires Tripped event.
        guard.ReportSpend(new UsageSpendSnapshot(TodayUsd: 10.5, WeekUsd: 18.0, MonthUsd: 25.0));
        Assert.NotNull(trippedEvent);
        Assert.True(guard.CurrentStatus.IsTripped);
        Assert.Equal("daily", guard.CurrentStatus.Scope);
        Assert.False(guard.CheckLaunch("claude").Allowed);
    }

    [Fact]
    public void Issue78_OneTimeAndTemporaryBypass_AndActions_WorkAsConfigured()
    {
        var now = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
        var guard = new UsageBudgetGuard(
            new UsageBudgetSettings
            {
                Enabled = true,
                DailyLimitUsd = 5.0,
                Action = UsageBudgetActions.PauseAllAgents,
            },
            clock: () => now);

        guard.ReportSpend(new UsageSpendSnapshot(TodayUsd: 6.0, WeekUsd: 6.0, MonthUsd: 6.0));
        Assert.False(guard.CheckLaunch("claude", consumeOneTimeBypass: true).Allowed);

        // One-time bypass allows exactly 1 launch, then blocks again.
        guard.GrantOneTimeBypass(1);
        Assert.True(guard.CheckLaunch("claude", consumeOneTimeBypass: true).Allowed);
        Assert.False(guard.CheckLaunch("claude", consumeOneTimeBypass: true).Allowed);

        // Temporary bypass lasts until expiry.
        guard.GrantTemporaryBypass(TimeSpan.FromMinutes(30));
        Assert.True(guard.CheckLaunch("claude").Allowed);
        now = now.AddMinutes(31);
        Assert.False(guard.CheckLaunch("claude").Allowed);

        // FallbackModel action allows launch with downgraded model override.
        guard.UpdateSettings(new UsageBudgetSettings
        {
            Enabled = true,
            DailyLimitUsd = 5.0,
            Action = UsageBudgetActions.FallbackModel,
            FallbackModelId = "claude-haiku-4-5",
        });
        var fallback = guard.CheckLaunch("claude");
        Assert.True(fallback.Allowed);
        Assert.Equal("claude-haiku-4-5", fallback.OverrideModelId);

        // PauseBackgroundOnly allows interactive turns while blocking background/delegated agents.
        guard.UpdateSettings(new UsageBudgetSettings
        {
            Enabled = true,
            DailyLimitUsd = 5.0,
            Action = UsageBudgetActions.PauseBackgroundOnly,
        });
        Assert.True(guard.CheckLaunch("claude", isBackground: false).Allowed);
        Assert.False(guard.CheckLaunch("claude", isBackground: true).Allowed);
    }

    [Fact]
    public void Issue78_SingleTurnTokenSpike_RaisesAndClearsAlert()
    {
        var guard = new UsageBudgetGuard(new UsageBudgetSettings { Enabled = true, SingleTurnSpikeMultiplier = 5.0 });
        guard.ReportTurnTokens(1000);
        guard.ReportTurnTokens(1100);
        guard.ReportTurnTokens(900);
        Assert.Null(guard.CurrentStatus.SpikeAlert);

        guard.ReportTurnTokens(15_000);
        Assert.NotNull(guard.CurrentStatus.SpikeAlert);

        guard.ClearSpikeAlert();
        Assert.Null(guard.CurrentStatus.SpikeAlert);
    }
}
