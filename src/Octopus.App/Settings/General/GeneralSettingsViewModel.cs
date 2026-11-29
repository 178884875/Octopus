using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.Core.Common;
using Octopus.Core.Settings;
using Octopus.Platform;
using Octopus.Storage;
using TKCode.Arc;
using TKCode.Arc.Localization;

namespace Octopus.App.Settings.General;

/// <summary>The general page: language, launch at login, startup agent restore, system tray, and storage cache management.</summary>
public sealed partial class GeneralSettingsViewModel : ObservableObject
{
    private static readonly int[] CacheLimitMbOptions = [128, 256, 512, 1024];

    private readonly ISettingsStore _settings;
    private readonly IAutoStartService _autoStart;
    private readonly MarkdownImageCacheService? _imageCache;
    private Task? _refreshTask;

    public GeneralSettingsViewModel(
        ISettingsStore settings,
        IAutoStartService autoStart,
        MarkdownImageCacheService? imageCache = null)
    {
        _settings = settings;
        _autoStart = autoStart;
        _imageCache = imageCache ?? MarkdownImageCacheService.TryCurrent;
        Languages = [.. AppLanguages.All.Select(l => new SelectOption(l.Tag.ToString(), l.Name))];
        CloseActions = BuildCloseActions();
        CacheLimits = BuildCacheLimits();
        CacheUsageSummary = AppLangResources.Get(AppLangResourceKind.SettingsCacheUsageLoading);
        _ = RefreshCacheUsageAsync();
    }

    public IReadOnlyList<SelectOption> Languages { get; }

    public IReadOnlyList<SelectOption> CacheLimits { get; }

    [ObservableProperty] public partial IReadOnlyList<SelectOption> CloseActions { get; private set; }
    [ObservableProperty] public partial string CacheUsageSummary { get; private set; } = "";
    [ObservableProperty] public partial string CacheUsageDetail { get; private set; } = "";
    [ObservableProperty] public partial long CacheDiskBytes { get; private set; }
    [ObservableProperty] public partial long CacheMemoryBytes { get; private set; }
    [ObservableProperty] public partial bool IsLoadingCacheUsage { get; private set; }
    [ObservableProperty] public partial bool IsClearingCache { get; private set; }
    [ObservableProperty] public partial string? CacheNotice { get; private set; }

    public bool HasCacheDetail => !string.IsNullOrEmpty(CacheUsageDetail);
    public bool HasCacheNotice => !string.IsNullOrEmpty(CacheNotice);
    public bool CanClearCache => !IsClearingCache && !IsLoadingCacheUsage && (CacheDiskBytes > 0 || CacheMemoryBytes > 0);
    public string ClearCacheButtonText => AppLangResources.Get(IsClearingCache
        ? AppLangResourceKind.SettingsCacheClearing
        : AppLangResourceKind.SettingsCacheClear);

    /// <summary>Selected disk cache limit in MiB (string value for <c>arc:Select</c>, e.g. <c>"512"</c>).</summary>
    public string ImageCacheMaxMb
    {
        get
        {
            var current = _settings.Current.Cache.ImageCacheMaxMb;
            var best = CacheLimitMbOptions.OrderBy(v => Math.Abs(v - current)).First();
            return best.ToString(CultureInfo.InvariantCulture);
        }
        set
        {
            if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var mb)) return;
            var clamped = Math.Clamp(mb, CacheSettings.MinImageCacheMaxMb, CacheSettings.MaxImageCacheMaxMb);
            if (clamped == _settings.Current.Cache.ImageCacheMaxMb) return;
            if (_imageCache is not null)
            {
                _ = ApplyCacheLimitAsync(clamped);
            }
            else
            {
                _settings.Update(s => s.Cache.ImageCacheMaxMb = clamped);
            }
            OnPropertyChanged();
        }
    }

    /// <summary>The tag of the current language, for example <c>zh-CN</c>.</summary>
    public string Language
    {
        get
        {
            var saved = _settings.Current.Appearance.Language;
            return LanguageTag.TryParse(saved, out var tag) ? tag.ToString() : ArcLanguage.Current.ToString();
        }
        set
        {
            if (string.IsNullOrEmpty(value) || value == Language || !LanguageTag.TryParse(value, out var tag))
            {
                return;
            }
            ArcLanguage.Set(tag);
            _settings.Update(s => s.Appearance.Language = tag.ToString());
            CloseActions = BuildCloseActions();
            OnPropertyChanged();
            OnPropertyChanged(nameof(CloseAction));
            OnPropertyChanged(nameof(ClearCacheButtonText));
            _ = RefreshCacheUsageAsync();
        }
    }

    public bool LaunchAtLogin
    {
        get => _settings.Current.Startup.LaunchAtLogin;
        set
        {
            if (value == LaunchAtLogin)
            {
                return;
            }
            _settings.Update(s => s.Startup.LaunchAtLogin = value);
            if (_autoStart.IsSupported)
            {
                _autoStart.SetEnabled(value);
            }
            OnPropertyChanged();
        }
    }

    public bool RestoreItemsOnStartup
    {
        get => _settings.Current.Terminal.RestoreItemsOnStartup;
        set
        {
            if (value == RestoreItemsOnStartup)
            {
                return;
            }
            _settings.Update(s => s.Terminal.RestoreItemsOnStartup = value);
            OnPropertyChanged();
        }
    }

    public bool ResumeAgentsOnRestart
    {
        get => _settings.Current.Terminal.ResumeAgentsOnRestart;
        set
        {
            if (value == ResumeAgentsOnRestart)
            {
                return;
            }
            _settings.Update(s => s.Terminal.ResumeAgentsOnRestart = value);
            OnPropertyChanged();
        }
    }

    public bool TrayEnabled
    {
        get => _settings.Current.Tray.Enabled;
        set
        {
            if (value == TrayEnabled)
            {
                return;
            }
            _settings.Update(s => s.Tray.Enabled = value);
            OnPropertyChanged();
        }
    }

    public bool CloseToTray
    {
        get => _settings.Current.Tray.EffectiveCloseAction() == TrayCloseActions.MinimizeToTray;
        set
        {
            if (value == CloseToTray)
            {
                return;
            }
            _settings.Update(s =>
            {
                s.Tray.CloseToTray = value;
                s.Tray.CloseAction = value ? TrayCloseActions.MinimizeToTray : TrayCloseActions.Quit;
            });
            OnPropertyChanged();
            OnPropertyChanged(nameof(CloseAction));
        }
    }

    public string CloseAction
    {
        get => _settings.Current.Tray.EffectiveCloseAction();
        set
        {
            if (value is not (TrayCloseActions.Ask or TrayCloseActions.MinimizeToTray or TrayCloseActions.Quit)
                || value == CloseAction)
            {
                return;
            }
            _settings.Update(s =>
            {
                s.Tray.CloseAction = value;
                s.Tray.CloseToTray = value == TrayCloseActions.MinimizeToTray;
            });
            OnPropertyChanged();
            OnPropertyChanged(nameof(CloseToTray));
        }
    }

    private static IReadOnlyList<SelectOption> BuildCloseActions() =>
    [
        new SelectOption(TrayCloseActions.Ask, AppLangResources.Get(AppLangResourceKind.SettingsTrayCloseAsk)),
        new SelectOption(TrayCloseActions.MinimizeToTray, AppLangResources.Get(AppLangResourceKind.SettingsTrayCloseMinimize)),
        new SelectOption(TrayCloseActions.Quit, AppLangResources.Get(AppLangResourceKind.SettingsTrayCloseQuit)),
    ];

    private static IReadOnlyList<SelectOption> BuildCacheLimits() =>
    [
        .. CacheLimitMbOptions.Select(mb => new SelectOption(
            mb.ToString(CultureInfo.InvariantCulture),
            mb >= 1024 ? $"{mb / 1024} GB" : $"{mb} MB")),
    ];

    partial void OnCacheUsageDetailChanged(string value) => OnPropertyChanged(nameof(HasCacheDetail));
    partial void OnCacheNoticeChanged(string? value) => OnPropertyChanged(nameof(HasCacheNotice));
    partial void OnCacheDiskBytesChanged(long value) => OnPropertyChanged(nameof(CanClearCache));
    partial void OnCacheMemoryBytesChanged(long value) => OnPropertyChanged(nameof(CanClearCache));
    partial void OnIsLoadingCacheUsageChanged(bool value) => OnPropertyChanged(nameof(CanClearCache));

    partial void OnIsClearingCacheChanged(bool value)
    {
        OnPropertyChanged(nameof(CanClearCache));
        OnPropertyChanged(nameof(ClearCacheButtonText));
    }

    [RelayCommand]
    public Task RefreshCacheUsageAsync()
    {
        if (_refreshTask is { IsCompleted: false } inflight) return inflight;
        var task = RefreshCacheUsageCoreAsync();
        _refreshTask = task;
        return task;
    }

    private async Task RefreshCacheUsageCoreAsync()
    {
        IsLoadingCacheUsage = true;
        try
        {
            if (_imageCache is null)
            {
                var limitBytes = _settings.Current.Cache.ImageCacheMaxMb * 1024L * 1024;
                await OnUiAsync(() => ApplyUsageSnapshot(new DesktopCacheUsage(0, 0, 0, limitBytes))).ConfigureAwait(false);
                return;
            }
            var usage = await _imageCache.GetUsageAsync().ConfigureAwait(false);
            await OnUiAsync(() => ApplyUsageSnapshot(usage)).ConfigureAwait(false);
        }
        finally
        {
            await OnUiAsync(() => IsLoadingCacheUsage = false).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    public async Task ClearCacheAsync()
    {
        if (IsClearingCache || _imageCache is null) return;
        IsClearingCache = true;
        CacheNotice = null;
        try
        {
            await _imageCache.ClearCacheAsync().ConfigureAwait(false);
            var usage = await _imageCache.GetUsageAsync().ConfigureAwait(false);
            await OnUiAsync(() =>
            {
                ApplyUsageSnapshot(usage);
                CacheNotice = AppLangResources.Get(AppLangResourceKind.SettingsCacheCleared);
            }).ConfigureAwait(false);
        }
        finally
        {
            await OnUiAsync(() => IsClearingCache = false).ConfigureAwait(false);
        }
    }

    private async Task ApplyCacheLimitAsync(int maxMb)
    {
        if (_imageCache is null) return;
        await _imageCache.SetMaxDiskCacheMbAsync(maxMb).ConfigureAwait(false);
        var usage = await _imageCache.GetUsageAsync().ConfigureAwait(false);
        await OnUiAsync(() => ApplyUsageSnapshot(usage)).ConfigureAwait(false);
    }

    private void ApplyUsageSnapshot(DesktopCacheUsage usage)
    {
        CacheDiskBytes = usage.TotalDiskBytes;
        CacheMemoryBytes = usage.MemoryBytes;
        CacheUsageSummary = AppLangResources.Format(
            AppLangResourceKind.SettingsCacheUsageSummary,
            RemoteMarkdownImageUri.FormatBytes(usage.TotalDiskBytes),
            RemoteMarkdownImageUri.FormatBytes(usage.MaxDiskBytes));
        CacheUsageDetail = AppLangResources.Format(
            AppLangResourceKind.SettingsCacheUsageDetail,
            RemoteMarkdownImageUri.FormatBytes(usage.MarkdownImageDiskBytes),
            RemoteMarkdownImageUri.FormatBytes(usage.RemoteFileDiskBytes),
            RemoteMarkdownImageUri.FormatBytes(usage.MemoryBytes));
    }

    private static Task OnUiAsync(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }
        return Dispatcher.UIThread.InvokeAsync(action).GetTask();
    }
}
