using System.Reflection;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Mobile.Common;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Updates;
using Octopus.Mobile.Voice;
using Octopus.Mobile.Workspace;

namespace Octopus.Mobile.Settings;

/// <summary>
/// Focused mobile Preferences page pushed from the "Me" tab (Scheme 1 — zero duplication with Me tab):
/// appearance &amp; theme, terminal &amp; voice input, and background anti-freeze recovery.
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject, IDisposable
{
    private readonly IRemoteWorkspace _workspace;
    private readonly INavigator _navigator;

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

        SyncFromPreferences();
        MobilePreferences.Current.Changed += OnPreferencesChanged;
        MobileHost.Voice.Changed += OnVoiceChanged;
    }

    public event Action<string>? ToastRequested;

    public IReadOnlyList<string> ThemeLabels { get; }

    [ObservableProperty] public partial int SelectedThemeIndex { get; set; }
    [ObservableProperty] public partial bool CompactDensity { get; set; }
    [ObservableProperty] public partial bool SuspendStreamInBackground { get; set; }
    [ObservableProperty] public partial bool SnapshotResyncOnResume { get; set; }
    [ObservableProperty] public partial double TerminalFontSize { get; set; }
    [ObservableProperty] public partial bool TerminalPasteConfirm { get; set; }
    [ObservableProperty] public partial bool IsProbing { get; set; }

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

    [RelayCommand]
    private void ResetDefaults()
    {
        MobilePreferences.Current.ThemeMode = MobileThemeMode.System;
        MobilePreferences.Current.CompactDensity = true;
        MobilePreferences.Current.SuspendStreamInBackground = true;
        MobilePreferences.Current.SnapshotResyncOnResume = true;
        MobilePreferences.Current.TerminalFontSize = 12;
        MobilePreferences.Current.TerminalPasteConfirm = true;
        ToastRequested?.Invoke(MobileLangResources.Get(MobileLangResourceKind.SettingsResetDone));
    }

    private void SyncFromPreferences()
    {
        var prefs = MobilePreferences.Current;
        SelectedThemeIndex = (int)prefs.ThemeMode;
        CompactDensity = prefs.CompactDensity;
        SuspendStreamInBackground = prefs.SuspendStreamInBackground;
        SnapshotResyncOnResume = prefs.SnapshotResyncOnResume;
        TerminalFontSize = prefs.TerminalFontSize;
        TerminalPasteConfirm = prefs.TerminalPasteConfirm;
        OnPropertyChanged(nameof(BackgroundAntiFreezeProtection));
    }

    private void OnPreferencesChanged() => Avalonia.Threading.Dispatcher.UIThread.Post(SyncFromPreferences);
    private void OnVoiceChanged() => Avalonia.Threading.Dispatcher.UIThread.Post(() => OnPropertyChanged(nameof(VoiceEngineName)));

    public void Dispose()
    {
        MobilePreferences.Current.Changed -= OnPreferencesChanged;
        MobileHost.Voice.Changed -= OnVoiceChanged;
    }
}
