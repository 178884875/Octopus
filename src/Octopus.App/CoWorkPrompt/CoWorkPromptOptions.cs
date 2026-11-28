using Octopus.Core.Settings;

namespace Octopus.App.CoWorkPrompt;

/// <summary>Timing and frequency-control thresholds for the bottom-right CoWork binding reminder pill.</summary>
public sealed class CoWorkPromptOptions
{
    /// <summary>False in automated tests so background timers and automatic scheduling stay opt-in.</summary>
    public bool AutoStart { get; init; } = true;

    public int FirstSnoozeDays { get; init; } = CoWorkPromptSettings.DefaultFirstSnoozeDays;
    public int SecondSnoozeDays { get; init; } = CoWorkPromptSettings.DefaultSecondSnoozeDays;
    public int ThirdSnoozeDays { get; init; } = CoWorkPromptSettings.DefaultThirdSnoozeDays;
    public int MaxPromptCount { get; init; } = CoWorkPromptSettings.DefaultMaxPromptCount;

    /// <summary>Breathing room after unbound CoWork status resolves so the pill never flashes mid-launch.</summary>
    public TimeSpan ShowDelay { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>How long the confirmation pill stays visible after clicking Link Now.</summary>
    public TimeSpan OpenedNoticeDuration { get; init; } = TimeSpan.FromMilliseconds(2600);

    /// <summary>Window after clicking Link Now during which re-activating the window refreshes CoWork status.</summary>
    public TimeSpan BindReturnRefreshWindow { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>Do not display over very narrow windows where the pill would crowd workspace content.</summary>
    public double MinWindowWidth { get; init; } = 720;

    public Func<DateTimeOffset> UtcNow { get; init; } = static () => DateTimeOffset.UtcNow;
}
