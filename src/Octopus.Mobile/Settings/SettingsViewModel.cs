using System.Reflection;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Core.Common;
using Octopus.Mobile.Common;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Updates;
using Octopus.Mobile.Voice;
using Octopus.Mobile.Workspace;

namespace Octopus.Mobile.Settings;

/// <summary>
/// Focused mobile Preferences page pushed from the "Me" tab (Scheme 1 — zero duplication with Me tab):
/// appearance &amp; theme, terminal &amp; voice input, background anti-freeze recovery, and image cache management.
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject, IDisposable
{
    private static readonly int[] CacheLimitMbOptions = [64, 128, 256, 512];

    private readonly IRemoteWorkspace _workspace;
    private readonly INavigator _navigator;
    private bool _syncingPrefs;
    private Task? _refreshCacheTask;

    public SettingsViewModel(
        IRemoteWorkspace workspace,
        IAccountSession account,
        INavigator navigator,
        Action<Uri>? openBrowser = null,
        MobileUpdater? updater = null)
    {
        _ = account;
        _ = openBrowser;
        _ = updater;
        _workspace = workspace;
        _navigator = navigator;

        ThemeLabels =
        [
            MobileLangResources.Get(MobileLangResourceKind.SettingsThemeSystem),
            MobileLangResources.Get(MobileLangResourceKind.SettingsThemeDark),
            MobileLangResources.Get(MobileLangResourceKind.SettingsThemeLight),
        ];

        CacheLimitLabels = [.. CacheLimitMbOptions.Select(mb => $"{mb} MB")];
        CacheUsageSummary = MobileLangResources.Get(MobileLangResourceKind.SettingsCacheUsageLoading);

        SyncFromPreferences();
        MobilePreferences.Current.Changed += OnPreferencesChanged;
        MobileHost.Voice.Changed += OnVoiceChanged;
        _ = RefreshCacheUsageAsync();
    }

    public event Action<string>? ToastRequested;

    public IReadOnlyList<string> ThemeLabels { get; }
    public IReadOnlyList<string> CacheLimitLabels { get; }

    [ObservableProperty] public partial int SelectedThemeIndex { get; set; }
    [ObservableProperty] public partial bool CompactDensity { get; set; }
    [ObservableProperty] public partial bool SuspendStreamInBackground { get; set; }
    [ObservableProperty] public partial bool SnapshotResyncOnResume { get; set; }
    [ObservableProperty] public partial double TerminalFontSize { get; set; }
    [ObservableProperty] public partial bool TerminalPasteConfirm { get; set; }
    [ObservableProperty] public partial bool IsProbing { get; set; }
    [ObservableProperty] public partial int SelectedCacheLimitIndex { get; set; }
    [ObservableProperty] public partial string CacheUsageSummary { get; private set; } = "";
    [ObservableProperty] public partial long CacheDiskBytes { get; private set; }
    [ObservableProperty] public partial long CacheMemoryBytes { get; private set; }
    [ObservableProperty] public partial bool IsLoadingCacheUsage { get; private set; }
    [ObservableProperty] public partial bool IsClearingCache { get; private set; }

    public bool CanClearCache => !IsClearingCache && !IsLoadingCacheUsage && (CacheDiskBytes > 0 || CacheMemoryBytes > 0);

    /// <summary>Unified single toggle for background stream suspension + single-snapshot resume recovery.</summary>
    public bool BackgroundAntiFreezeProtection
    {
        get => SuspendStreamInBackground && SnapshotResyncOnResume;
        set
        {
            SuspendStreamInBackground = value;
            SnapshotResyncOnResume = value;
            OnPropertyChanged();
        }
    }

    public string TerminalFontSizeText => $"{TerminalFontSize:0.#} pt";
    public string TerminalFontPreviewText => MobileLangResources.Format(MobileLangResourceKind.SettingsTerminalFontPreview, TerminalFontSizeText);
    public bool CanSmallerFont => TerminalFontSize > 8.05;
    public bool CanLargerFont => TerminalFontSize < 19.95;
    public bool IsVoiceSupported => MobileHost.Voice.IsSupported;
    public string VoiceEngineName => VoiceService.NameOf(MobileHost.Voice.Settings.Engine);

    public string AppVersionText =>
        typeof(SettingsViewModel).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? "1.0.0";
    public string VersionFooterText => $"Octopus v{AppVersionText}";

    partial void OnSelectedThemeIndexChanged(int value)
    {
        var mode = value switch
        {
            1 => MobileThemeMode.Dark,
            2 => MobileThemeMode.Light,
            _ => MobileThemeMode.System,
        };
        MobilePreferences.Current.ThemeMode = mode;
    }

    partial void OnCompactDensityChanged(bool value) => MobilePreferences.Current.CompactDensity = value;

    partial void OnSuspendStreamInBackgroundChanged(bool value)
    {
        MobilePreferences.Current.SuspendStreamInBackground = value;
        OnPropertyChanged(nameof(BackgroundAntiFreezeProtection));
    }

    partial void OnSnapshotResyncOnResumeChanged(bool value)
    {
        MobilePreferences.Current.SnapshotResyncOnResume = value;
        OnPropertyChanged(nameof(BackgroundAntiFreezeProtection));
    }

    partial void OnTerminalPasteConfirmChanged(bool value) => MobilePreferences.Current.TerminalPasteConfirm = value;

    partial void OnTerminalFontSizeChanged(double value)
    {
        MobilePreferences.Current.TerminalFontSize = value;
        OnPropertyChanged(nameof(TerminalFontSizeText));
        OnPropertyChanged(nameof(TerminalFontPreviewText));
        OnPropertyChanged(nameof(CanSmallerFont));
        OnPropertyChanged(nameof(CanLargerFont));
    }

    [RelayCommand]
    private void Back() => _navigator.Back();

    [RelayCommand]
    private void SmallerFont() => TerminalFontSize = Math.Max(8, TerminalFontSize - 1);

    [RelayCommand]
    private void LargerFont() => TerminalFontSize = Math.Min(20, TerminalFontSize + 1);

    [RelayCommand]
    private void OpenVoiceSettings() => _navigator.ShowVoiceSettings();

    [RelayCommand]
    private async Task ProbeHostsNowAsync()
    {
        if (IsProbing) return;
        IsProbing = true;
        try
        {
            _workspace.OnAppForegrounded();
            await _workspace.RefreshAsync();
            ToastRequested?.Invoke(MobileLangResources.Get(MobileLangResourceKind.SettingsProbeDone));
        }
        finally
        {
            IsProbing = false;
        }
    }

    partial void OnCacheDiskBytesChanged(long value) => OnPropertyChanged(nameof(CanClearCache));
    partial void OnCacheMemoryBytesChanged(long value) => OnPropertyChanged(nameof(CanClearCache));
    partial void OnIsLoadingCacheUsageChanged(bool value) => OnPropertyChanged(nameof(CanClearCache));
    partial void OnIsClearingCacheChanged(bool value) => OnPropertyChanged(nameof(CanClearCache));

    partial void OnSelectedCacheLimitIndexChanged(int value)
    {
        if (_syncingPrefs || value < 0 || value >= CacheLimitMbOptions.Length) return;
        var maxMb = CacheLimitMbOptions[value];
        MobilePreferences.Current.MarkdownImageCacheMaxMb = maxMb;
        _ = ApplyCacheLimitAsync(maxMb);
    }

    [RelayCommand]
    public Task RefreshCacheUsageAsync()
    {
        if (_refreshCacheTask is { IsCompleted: false } inflight) return inflight;
        var task = RefreshCacheUsageCoreAsync();
        _refreshCacheTask = task;
        return task;
    }

    private async Task RefreshCacheUsageCoreAsync()
    {
        IsLoadingCacheUsage = true;
        try
        {
            var pipeline = MobileMarkdownImagePipeline.Resolve(_workspace);
            var usage = await pipeline.GetUsageAsync().ConfigureAwait(false);
            await OnUiAsync(() => ApplyUsageSnapshot(usage)).ConfigureAwait(false);
        }
        finally
        {
            await OnUiAsync(() => IsLoadingCacheUsage = false).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    public async Task ClearImageCacheAsync()
    {
        if (IsClearingCache) return;
        IsClearingCache = true;
        try
        {
            var pipeline = MobileMarkdownImagePipeline.Resolve(_workspace);
            await pipeline.ClearCacheAsync().ConfigureAwait(false);
            var usage = await pipeline.GetUsageAsync().ConfigureAwait(false);
            await OnUiAsync(() =>
            {
                ApplyUsageSnapshot(usage);
                ToastRequested?.Invoke(MobileLangResources.Get(MobileLangResourceKind.SettingsCacheCleared));
            }).ConfigureAwait(false);
        }
        finally
        {
            await OnUiAsync(() => IsClearingCache = false).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private void ResetDefaults()
    {
        MobilePreferences.Current.ThemeMode = MobileThemeMode.System;
        MobilePreferences.Current.CompactDensity = true;
        MobilePreferences.Current.SuspendStreamInBackground = true;
        MobilePreferences.Current.SnapshotResyncOnResume = true;
        MobilePreferences.Current.TerminalFontSize = 12;
        MobilePreferences.Current.TerminalPasteConfirm = true;
        MobilePreferences.Current.MarkdownImageCacheMaxMb = MobilePreferences.DefaultImageCacheMaxMb;
        _ = ApplyCacheLimitAsync(MobilePreferences.DefaultImageCacheMaxMb);
        ToastRequested?.Invoke(MobileLangResources.Get(MobileLangResourceKind.SettingsResetDone));
    }

    private async Task ApplyCacheLimitAsync(int maxMb)
    {
        var pipeline = MobileMarkdownImagePipeline.Resolve(_workspace);
        await pipeline.SetMaxDiskCacheMbAsync(maxMb).ConfigureAwait(false);
        var usage = await pipeline.GetUsageAsync().ConfigureAwait(false);
        await OnUiAsync(() => ApplyUsageSnapshot(usage)).ConfigureAwait(false);
    }

    private void ApplyUsageSnapshot(MobileCacheUsage usage)
    {
        CacheDiskBytes = usage.DiskBytes;
        CacheMemoryBytes = usage.MemoryBytes;
        CacheUsageSummary = MobileLangResources.Format(
            MobileLangResourceKind.SettingsCacheUsageSummary,
            RemoteMarkdownImageUri.FormatBytes(usage.DiskBytes),
            RemoteMarkdownImageUri.FormatBytes(usage.MaxDiskBytes),
            RemoteMarkdownImageUri.FormatBytes(usage.MemoryBytes));
    }

    private void SyncFromPreferences()
    {
        _syncingPrefs = true;
        try
        {
            var prefs = MobilePreferences.Current;
            SelectedThemeIndex = (int)prefs.ThemeMode;
            CompactDensity = prefs.CompactDensity;
            SuspendStreamInBackground = prefs.SuspendStreamInBackground;
            SnapshotResyncOnResume = prefs.SnapshotResyncOnResume;
            TerminalFontSize = prefs.TerminalFontSize;
            TerminalPasteConfirm = prefs.TerminalPasteConfirm;
            SelectedCacheLimitIndex = IndexOfCacheLimit(prefs.MarkdownImageCacheMaxMb);
            OnPropertyChanged(nameof(BackgroundAntiFreezeProtection));
        }
        finally
        {
            _syncingPrefs = false;
        }
    }

    private static int IndexOfCacheLimit(int maxMb)
    {
        var bestIdx = 1;
        var bestDiff = int.MaxValue;
        for (var i = 0; i < CacheLimitMbOptions.Length; i++)
        {
            var diff = Math.Abs(CacheLimitMbOptions[i] - maxMb);
            if (diff < bestDiff)
            {
                bestDiff = diff;
                bestIdx = i;
            }
        }
        return bestIdx;
    }

    private static Task OnUiAsync(Action action)
    {
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }
        return Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(action).GetTask();
    }

    private void OnPreferencesChanged() => Avalonia.Threading.Dispatcher.UIThread.Post(SyncFromPreferences);
    private void OnVoiceChanged() => Avalonia.Threading.Dispatcher.UIThread.Post(() => OnPropertyChanged(nameof(VoiceEngineName)));

    public void Dispose()
    {
        MobilePreferences.Current.Changed -= OnPreferencesChanged;
        MobileHost.Voice.Changed -= OnVoiceChanged;
    }
}
