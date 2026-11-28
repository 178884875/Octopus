using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Activity;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.App.StarPrompt;
using Octopus.App.Updates;
using Octopus.Core.Settings;
using Octopus.Platform;
using Octopus.Storage;
using TKCode.Arc.Localization;

namespace Octopus.App.CoWorkPrompt;

/// <summary>
/// Manages eligibility, non-intrusive timing, conflict avoidance, and tiered cooldowns for the bottom-right
/// CoWork binding reminder pill. All frequency-control state is stored locally in <c>settings.json</c>
/// scoped per Octopus account.
/// </summary>
public sealed partial class CoWorkPromptViewModel : ObservableObject, IDisposable
{
    private readonly ISettingsStore _settings;
    private readonly ICoWorkIntegrationState _cowork;
    private readonly IProjectService _projects;
    private readonly IItemActivityService _activity;
    private readonly UpdateCardViewModel _updateCard;
    private readonly Account.AccountViewModel _account;
    private readonly StarPromptViewModel _starPrompt;
    private readonly IFileOpener _opener;
    private readonly CoWorkPromptOptions _options;

    private bool _started;
    private bool _shownInThisRun;
    private string? _lastSeenAccountId;
    private bool _isSettingsOpen;
    private bool _isWindowActive = true;
    private double _windowWidth = 1280;
    private DateTimeOffset? _bindOpenedAtUtc;
    private bool _disposed;

    private CancellationTokenSource? _showCts;
    private CancellationTokenSource? _openedNoticeCts;

    public CoWorkPromptViewModel(
        ISettingsStore settings,
        ICoWorkIntegrationState cowork,
        IProjectService projects,
        IItemActivityService activity,
        UpdateCardViewModel updateCard,
        Account.AccountViewModel account,
        StarPromptViewModel starPrompt,
        IFileOpener opener,
        CoWorkPromptOptions? options = null)
    {
        _settings = settings;
        _cowork = cowork;
        _projects = projects;
        _activity = activity;
        _updateCard = updateCard;
        _account = account;
        _starPrompt = starPrompt;
        _opener = opener;
        _options = options ?? new CoWorkPromptOptions();

        _lastSeenAccountId = _cowork.AccountId;

        _cowork.Changed += OnCoWorkChanged;
        _activity.Changed += OnActivityChanged;
        _updateCard.PropertyChanged += OnUpdateCardPropertyChanged;
        _account.PropertyChanged += OnAccountPropertyChanged;
        _starPrompt.PropertyChanged += OnStarPromptPropertyChanged;
        ArcLanguage.Changed += OnLanguageChanged;

        RefreshSnoozeMetadata();
    }

    [ObservableProperty] public partial bool IsOpen { get; private set; }
    [ObservableProperty] public partial bool IsPromptVisible { get; private set; }
    [ObservableProperty] public partial bool IsOpenedNoticeVisible { get; private set; }
    [ObservableProperty] public partial bool IsCloseMenuOpen { get; private set; }
    [ObservableProperty] public partial string SnoozeLabel { get; private set; } = "";
    [ObservableProperty] public partial bool CanSnooze { get; private set; } = true;

    partial void OnIsOpenChanged(bool value) => _starPrompt.SetExternalPromptOpen(value);

    /// <summary>Starts observing CoWork binding status once the main window is ready.</summary>
    public void Start()
    {
        if (_disposed || _started) return;
        _started = true;
        if (_options.AutoStart)
        {
            SchedulePromptIfEligible();
        }
    }

    /// <summary>Tracks whether the full-window settings overlay is covering the workspace.</summary>
    public void SetSettingsOpen(bool open)
    {
        if (_disposed || _isSettingsOpen == open) return;
        _isSettingsOpen = open;
        if (open)
        {
            YieldToConflict();
        }
        else if (_started && _options.AutoStart)
        {
            SchedulePromptIfEligible();
        }
    }

    /// <summary>Tracks main window foreground focus and width; also refreshes CoWork status after returning from bind flow.</summary>
    public void SetWindowState(bool isActive, double width)
    {
        if (_disposed) return;
        var wasActive = _isWindowActive;
        _isWindowActive = isActive;
        if (!double.IsNaN(width) && width > 0) _windowWidth = width;

        if (_windowWidth < _options.MinWindowWidth)
        {
            YieldToConflict();
            return;
        }

        if (isActive && !wasActive)
        {
            if (_bindOpenedAtUtc is { } openedAt)
            {
                if (_options.UtcNow() - openedAt <= _options.BindReturnRefreshWindow)
                {
                    _bindOpenedAtUtc = null;
                    _ = _cowork.RefreshStatusAsync(autoSyncProviders: true);
                }
                else
                {
                    _bindOpenedAtUtc = null;
                }
            }
            else if (_started && _options.AutoStart)
            {
                SchedulePromptIfEligible();
            }
        }
    }

    /// <summary>Evaluates all eligibility, cooldown, cap, and conflict-avoidance rules right now.</summary>
    public bool CanShowNow()
    {
        if (_disposed || _shownInThisRun || IsOpen || IsOpenedNoticeVisible) return false;
        if (!_cowork.IsSignedIn) return false;

        var status = _cowork.Status;
        if (status is not { Enabled: true, Bound: false }) return false;

        var effective = ReadEffectiveState();
        if (IsPermanentlySilenced(effective)) return false;

        var now = _options.UtcNow();
        if (effective.SnoozeUntilUtc is { } snoozeUntil && now < snoozeUntil) return false;

        if (!IsEnvironmentClear()) return false;

        return true;
    }

    /// <summary>Attempts to show the reminder pill immediately if all eligibility and guardrail rules pass.</summary>
    public bool TryTriggerNow()
    {
        if (!CanShowNow()) return false;
        ShowPrompt();
        return true;
    }

    [RelayCommand]
    private void LinkNow()
    {
        if (_disposed) return;
        CancelShowTimer();
        IsCloseMenuOpen = false;

        var url = _cowork.GetBindPageUrl();
        if (!string.IsNullOrWhiteSpace(url))
        {
            _opener.OpenUrl(url);
        }

        var now = _options.UtcNow();
        _bindOpenedAtUtc = now;
        var accountId = CurrentAccountId();
        _settings.Update(s =>
        {
            var p = EnsureAccountBucket(s, accountId);
            // Apply a polite cooldown in case the user cancels OAuth in the browser, without marking permanent dismissal.
            p.SnoozeUntilUtc = now.AddDays(_options.FirstSnoozeDays);
        });

        IsPromptVisible = false;
        IsOpenedNoticeVisible = true;
        IsOpen = true;
        ScheduleOpenedNoticeHide();
    }

    [RelayCommand]
    private void ToggleCloseMenu()
    {
        if (_disposed || !IsPromptVisible) return;
        if (!CanSnooze)
        {
            // Final allowed impression: dismiss cleanly and permanently without offering another snooze.
            Snooze();
            return;
        }
        if (IsCloseMenuOpen)
        {
            // Clicking × a second time acts as a quick snooze for impatient users.
            Snooze();
            return;
        }
        RefreshSnoozeMetadata();
        IsCloseMenuOpen = true;
    }

    [RelayCommand]
    private void Snooze()
    {
        if (_disposed) return;
        CancelShowTimer();
        IsCloseMenuOpen = false;
        IsPromptVisible = false;
        IsOpenedNoticeVisible = false;
        IsOpen = false;

        var now = _options.UtcNow();
        var accountId = CurrentAccountId();
        _settings.Update(s =>
        {
            var p = EnsureAccountBucket(s, accountId);
            p.PromptCount++;
            if (p.PromptCount >= _options.MaxPromptCount)
            {
                p.DismissedForever = true;
                p.SnoozeUntilUtc = null;
            }
            else
            {
                var days = ResolveSnoozeDaysForCount(p.PromptCount);
                p.SnoozeUntilUtc = now.AddDays(days);
            }
        });

        RefreshSnoozeMetadata();
    }

    [RelayCommand]
    private void DismissForever()
    {
        if (_disposed) return;
        CancelShowTimer();
        IsCloseMenuOpen = false;
        IsPromptVisible = false;
        IsOpenedNoticeVisible = false;
        IsOpen = false;

        var accountId = CurrentAccountId();
        _settings.Update(s =>
        {
            var p = EnsureAccountBucket(s, accountId);
            p.DismissedForever = true;
            p.SnoozeUntilUtc = null;
        });

        RefreshSnoozeMetadata();
    }

    private void ShowPrompt()
    {
        CancelShowTimer();
        _shownInThisRun = true;
        RefreshSnoozeMetadata();
        IsCloseMenuOpen = false;
        IsOpenedNoticeVisible = false;
        IsPromptVisible = true;
        IsOpen = true;
    }

    /// <summary>
    /// Hides the prompt without consuming a prompt count or snooze when a higher-priority surface
    /// (update card, star prompt, settings overlay, sign-in dialog, or narrow window) needs the space.
    /// </summary>
    private void YieldToConflict()
    {
        CancelShowTimer();
        if (!IsPromptVisible || IsOpenedNoticeVisible) return;
        IsCloseMenuOpen = false;
        IsPromptVisible = false;
        IsOpen = false;
        _shownInThisRun = false;
    }

    private void CloseSilently(bool resetShownInThisRun)
    {
        CancelShowTimer();
        CancelOpenedNoticeTimer();
        IsCloseMenuOpen = false;
        IsPromptVisible = false;
        IsOpenedNoticeVisible = false;
        IsOpen = false;
        if (resetShownInThisRun)
        {
            _shownInThisRun = false;
        }
    }

    private bool IsPermanentlySilenced(EffectivePromptState s) =>
        s.DismissedForever || s.PromptCount >= _options.MaxPromptCount;

    private bool IsEnvironmentClear()
    {
        if (_updateCard.IsOpen) return false;
        if (_starPrompt.IsOpen) return false;
        if (_account.IsSignInDialogOpen) return false;
        if (_isSettingsOpen) return false;
        if (!_isWindowActive) return false;
        if (_windowWidth < _options.MinWindowWidth) return false;

        foreach (var project in _projects.Projects)
        {
            foreach (var item in project.Items)
            {
                var state = _activity.Of(item.Id);
                if (state is ItemActivity.Waiting or ItemActivity.Error)
                {
                    return false;
                }
            }
        }
        return true;
    }

    private void OnCoWorkChanged(object? sender, EventArgs e)
    {
        UiContext.Run(() =>
        {
            if (_disposed) return;

            var currentAccountId = CurrentAccountId();
            var accountChanged = !string.Equals(_lastSeenAccountId, currentAccountId, StringComparison.Ordinal);
            if (accountChanged)
            {
                _lastSeenAccountId = currentAccountId;
                _bindOpenedAtUtc = null;
                CloseSilently(resetShownInThisRun: true);
            }

            RefreshSnoozeMetadata();

            if (!_cowork.IsSignedIn || _cowork.Status is not { Enabled: true, Bound: false })
            {
                if (_cowork.Status is { Bound: true })
                {
                    _bindOpenedAtUtc = null;
                }
                CloseSilently(resetShownInThisRun: accountChanged);
                return;
            }

            if (_started && (_options.AutoStart || _options.ShowDelay <= TimeSpan.Zero))
            {
                SchedulePromptIfEligible();
            }
        });
    }

    private void OnActivityChanged(object? sender, string itemId)
    {
        UiContext.Run(() =>
        {
            if (_disposed) return;
            var current = _activity.Of(itemId);
            if (current is ItemActivity.Error or ItemActivity.Waiting)
            {
                CancelShowTimer();
            }
            else if (_started && _options.AutoStart)
            {
                SchedulePromptIfEligible();
            }
        });
    }

    private void OnUpdateCardPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(UpdateCardViewModel.IsOpen)) return;
        UiContext.Run(() =>
        {
            if (_updateCard.IsOpen) YieldToConflict();
            else if (_started && _options.AutoStart) SchedulePromptIfEligible();
        });
    }

    private void OnAccountPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(Account.AccountViewModel.IsSignInDialogOpen)) return;
        UiContext.Run(() =>
        {
            if (_account.IsSignInDialogOpen) YieldToConflict();
            else if (_started && _options.AutoStart) SchedulePromptIfEligible();
        });
    }

    private void OnStarPromptPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(StarPromptViewModel.IsOpen)) return;
        UiContext.Run(() =>
        {
            if (_starPrompt.IsOpen) YieldToConflict();
            else if (_started && _options.AutoStart) SchedulePromptIfEligible();
        });
    }

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e)
    {
        UiContext.PostToUi(() =>
        {
            if (!_disposed) RefreshSnoozeMetadata();
        });
    }

    private void RefreshSnoozeMetadata()
    {
        var effective = ReadEffectiveState();
        var count = effective.PromptCount;
        CanSnooze = count + 1 < _options.MaxPromptCount;
        var days = ResolveSnoozeDaysForCount(count + 1);
        SnoozeLabel = AppLangResources.Format(AppLangResourceKind.CoWorkPromptSnoozeDays, days);
    }

    private int ResolveSnoozeDaysForCount(int dismissalIndex) => dismissalIndex switch
    {
        <= 1 => _options.FirstSnoozeDays,
        2 => _options.SecondSnoozeDays,
        _ => _options.ThirdSnoozeDays,
    };

    private string? CurrentAccountId() =>
        string.IsNullOrWhiteSpace(_cowork.AccountId) ? null : _cowork.AccountId.Trim();

    private EffectivePromptState ReadEffectiveState()
    {
        var s = _settings.Current.CoWorkPrompt;
        var currentAccountId = CurrentAccountId();
        if (currentAccountId is not null
            && !string.IsNullOrWhiteSpace(s.AccountId)
            && !string.Equals(s.AccountId, currentAccountId, StringComparison.Ordinal))
        {
            return default;
        }

        return new EffectivePromptState(s.PromptCount, s.SnoozeUntilUtc, s.DismissedForever);
    }

    private static CoWorkPromptSettings EnsureAccountBucket(AppSettingsModel settings, string? accountId)
    {
        settings.CoWorkPrompt ??= new();
        var p = settings.CoWorkPrompt;
        if (accountId is not null
            && !string.IsNullOrWhiteSpace(p.AccountId)
            && !string.Equals(p.AccountId, accountId, StringComparison.Ordinal))
        {
            p.PromptCount = 0;
            p.SnoozeUntilUtc = null;
            p.DismissedForever = false;
        }
        if (accountId is not null)
        {
            p.AccountId = accountId;
        }
        return p;
    }

    private void SchedulePromptIfEligible()
    {
        if (!CanShowNow()) return;
        if (_options.ShowDelay <= TimeSpan.Zero)
        {
            TryTriggerNow();
            return;
        }
        if (_showCts is not null) return;
        var cts = _showCts = new CancellationTokenSource();
        _ = WaitAndShowAsync(_options.ShowDelay, cts.Token);
    }

    private async Task WaitAndShowAsync(TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, ct).ConfigureAwait(false);
            UiContext.PostToUi(() =>
            {
                if (!ct.IsCancellationRequested && !_disposed)
                {
                    CancelShowTimer();
                    TryTriggerNow();
                }
            });
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void ScheduleOpenedNoticeHide()
    {
        CancelOpenedNoticeTimer();
        if (_options.OpenedNoticeDuration <= TimeSpan.Zero)
        {
            IsOpenedNoticeVisible = false;
            IsOpen = false;
            return;
        }
        var cts = _openedNoticeCts = new CancellationTokenSource();
        _ = HideOpenedNoticeAfterAsync(_options.OpenedNoticeDuration, cts.Token);
    }

    private async Task HideOpenedNoticeAfterAsync(TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, ct).ConfigureAwait(false);
            UiContext.PostToUi(() =>
            {
                if (!ct.IsCancellationRequested && !_disposed && IsOpenedNoticeVisible)
                {
                    IsOpenedNoticeVisible = false;
                    IsOpen = false;
                }
            });
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void CancelShowTimer()
    {
        _showCts?.Cancel();
        _showCts?.Dispose();
        _showCts = null;
    }

    private void CancelOpenedNoticeTimer()
    {
        _openedNoticeCts?.Cancel();
        _openedNoticeCts?.Dispose();
        _openedNoticeCts = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cowork.Changed -= OnCoWorkChanged;
        _activity.Changed -= OnActivityChanged;
        _updateCard.PropertyChanged -= OnUpdateCardPropertyChanged;
        _account.PropertyChanged -= OnAccountPropertyChanged;
        _starPrompt.PropertyChanged -= OnStarPromptPropertyChanged;
        ArcLanguage.Changed -= OnLanguageChanged;
        CancelShowTimer();
        CancelOpenedNoticeTimer();
    }

    private readonly record struct EffectivePromptState(
        int PromptCount,
        DateTimeOffset? SnoozeUntilUtc,
        bool DismissedForever);
}
