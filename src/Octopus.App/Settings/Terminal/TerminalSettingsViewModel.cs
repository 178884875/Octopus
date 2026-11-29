using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.App.Plugins;
using Octopus.Platform;
using Octopus.Storage;
using TKCode.Arc;
using TKCode.Arc.Localization;

namespace Octopus.App.Settings.Terminal;

/// <summary>The terminal page: shell, font, font size and scrollback. Text is saved once typing pauses.</summary>
public sealed partial class TerminalSettingsViewModel : ObservableObject, IDisposable
{
    public const string AutoShell = "auto";
    public const string CustomShell = "custom";

    private readonly ISettingsStore _settings;
    private readonly Debouncer _shellDebounce = new();
    private readonly Debouncer _fontDebounce = new();

    private string _shellMode;

    [ObservableProperty]
    private string _shellPath;

    [ObservableProperty]
    private string _fontFamily;

    [ObservableProperty]
    private string _detectedShellText;

    [ObservableProperty]
    private IReadOnlyList<SelectOption> _shellModes = [];

    private string? _detectedShellPath;
    private IReadOnlyList<ShellInfo> _availableShells = [];
    private bool _syncingShellMode;
    private bool _disposed;

    public TerminalSettingsViewModel(ISettingsStore settings, IShellResolver shells)
    {
        _settings = settings;
        var terminal = settings.Current.Terminal;
        // A saved path shows as "custom" until the scan below finds it among the installed shells.
        _shellMode = string.IsNullOrWhiteSpace(terminal.Shell) ? AutoShell : CustomShell;
        _shellPath = terminal.Shell ?? "";
        _fontFamily = terminal.FontFamily ?? "";
        _detectedShellText = AppLangResources.Get(AppLangResourceKind.SettingsShellDetecting);
        BuildShellModes();
        ArcLanguage.Changed += OnLanguageChanged;
        // The first call may block for a few dozen milliseconds (it can ask the login shell) and listing the installed
        // shells reads files, so both run off the UI thread.
        _ = Task.Run(() =>
        {
            string path;
            IReadOnlyList<ShellInfo> available;
            try
            {
                path = shells.GetDefaultShell().Path;
                available = shells.GetAvailableShells();
            }
            catch (Exception)
            {
                path = "";
                available = [];
            }
            Dispatcher.UIThread.Post(() =>
            {
                if (_disposed) return;
                _detectedShellPath = path;
                _availableShells = available;
                DetectedShellText = AppLangResources.Format(AppLangResourceKind.SettingsShellDetected, path);
                BuildShellModes();
                SelectSavedShell();
            });
        });
    }

    /// <summary>A saved path that is one of the installed shells is shown as that entry, not as a custom path.</summary>
    private void SelectSavedShell()
    {
        var saved = _settings.Current.Terminal.Shell;
        if (string.IsNullOrWhiteSpace(saved) || !IsCustomShell)
        {
            return;
        }
        var match = _availableShells.FirstOrDefault(s => string.Equals(s.Path, saved.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            return;
        }
        _syncingShellMode = true;
        try
        {
            ShellMode = match.Path;
        }
        finally
        {
            _syncingShellMode = false;
        }
    }

    private void BuildShellModes()
    {
        var options = new List<SelectOption> { new(AutoShell, AppLangResources.Get(AppLangResourceKind.SettingsShellAuto)) };
        foreach (var shell in _availableShells)
        {
            options.Add(new SelectOption(shell.Path, $"{DisplayName(shell)}  ·  {shell.Path}"));
        }
        options.Add(new SelectOption(CustomShell, AppLangResources.Get(AppLangResourceKind.SettingsShellCustom)));
        ShellModes = options;
    }

    private static string DisplayName(ShellInfo shell) => shell.Name switch
    {
        "pwsh" => "PowerShell",
        "powershell" => "Windows PowerShell",
        "cmd" => "Command Prompt",
        "bash" when shell.Path.Contains("Git", StringComparison.OrdinalIgnoreCase) => "Git Bash",
        "nu" => "Nushell",
        _ => shell.Name,
    };

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e) => UiContext.Run(() =>
    {
        BuildShellModes();
        OnPropertyChanged(nameof(ShellMode));
        DetectedShellText = AppLangResources.Format(
            _detectedShellPath is null ? AppLangResourceKind.SettingsShellDetecting : AppLangResourceKind.SettingsShellDetected,
            _detectedShellPath ?? "");
    });

    public void Dispose()
    {
        _disposed = true;
        ArcLanguage.Changed -= OnLanguageChanged;
        FlushPending();
    }

    public string ShellMode
    {
        get => _shellMode;
        set
        {
            // A Select reset while its options change is not a request to clear the saved shell.
            if (string.IsNullOrWhiteSpace(value)) return;
            if (SetProperty(ref _shellMode, value)) OnShellModeChanged(value);
        }
    }

    public bool IsCustomShell => ShellMode == CustomShell;

    public bool IsAutoShell => ShellMode == AutoShell;

    public decimal FontSize
    {
        get => (decimal)_settings.Current.Terminal.FontSize;
        set
        {
            var clamped = Math.Clamp(value, 10, 24);
            if ((double)clamped == _settings.Current.Terminal.FontSize)
            {
                return;
            }
            _settings.Update(s => s.Terminal.FontSize = (double)clamped);
            OnPropertyChanged();
        }
    }

    public decimal ScrollbackLines
    {
        get => _settings.Current.Terminal.ScrollbackLines;
        set
        {
            var clamped = (int)Math.Clamp(value, 100, 100_000);
            if (clamped == _settings.Current.Terminal.ScrollbackLines)
            {
                return;
            }
            _settings.Update(s => s.Terminal.ScrollbackLines = clamped);
            OnPropertyChanged();
        }
    }

    public bool ConfirmMultilinePaste
    {
        get => _settings.Current.Terminal.ConfirmMultilinePaste;
        set
        {
            if (value == _settings.Current.Terminal.ConfirmMultilinePaste)
            {
                return;
            }
            _settings.Update(s => s.Terminal.ConfirmMultilinePaste = value);
            OnPropertyChanged();
        }
    }

    public string InlineImagesHeader => PluginText.Get("终端内联图片", "Terminal inline images");
    public string InlineImagesHint => PluginText.Get(
        "支持 Kitty graphics 与 iTerm2 (OSC 1337) 协议，在终端内直接显示图片；关闭时零开销。",
        "Render images directly in the terminal via Kitty graphics and iTerm2 (OSC 1337). Zero overhead when off.");
    public string InlineImageMemoryHeader => PluginText.Get("内联图片缓存上限 (MB)", "Inline image cache limit (MB)");
    public string InlineImageMemoryHint => PluginText.Get(
        "单个终端可占用的最大图片内存（超出后按 LRU 自动淘汰，防止大图撑爆内存）。",
        "Maximum memory per terminal for inline images (oldest images are evicted via LRU).");

    public bool EnableInlineImages
    {
        get => _settings.Current.Terminal.EnableInlineImages;
        set
        {
            if (value == _settings.Current.Terminal.EnableInlineImages)
            {
                return;
            }
            _settings.Update(s => s.Terminal.EnableInlineImages = value);
            OnPropertyChanged();
        }
    }

    public decimal InlineImageMaxMemoryMb
    {
        get => _settings.Current.Terminal.InlineImageMaxMemoryMb;
        set
        {
            var clamped = (int)Math.Clamp(value, 4, 256);
            if (clamped == _settings.Current.Terminal.InlineImageMaxMemoryMb)
            {
                return;
            }
            _settings.Update(s => s.Terminal.InlineImageMaxMemoryMb = clamped);
            OnPropertyChanged();
        }
    }

    public string ShellIntegrationHeader => PluginText.Get("Shell 集成（命令块）", "Shell integration (command blocks)");
    public string ShellIntegrationHint => PluginText.Get(
        "自动注入 zsh / bash / fish / PowerShell 的 OSC 133/633 钩子，将终端输出组织为可折叠、可重跑、可按退出码跳转的命令块。",
        "Injects OSC 133/633 hooks for zsh, bash, fish, and PowerShell to organize output into foldable, runnable command blocks.");
    public string ShellIntegrationSnippetHeader => PluginText.Get("远程 / SSH 手动集成脚本", "Remote / SSH manual snippet");
    public string ShellIntegrationSnippet => Octopus.Terminal.ShellIntegration.ShellIntegrationScripts.GetManualSetupSnippet(
        !string.IsNullOrWhiteSpace(_detectedShellPath)
            ? Path.GetFileNameWithoutExtension(_detectedShellPath)
            : (OperatingSystem.IsWindows() ? "pwsh" : "zsh"));

    public bool EnableShellIntegration
    {
        get => _settings.Current.Terminal.EnableShellIntegration;
        set
        {
            if (value == _settings.Current.Terminal.EnableShellIntegration) return;
            _settings.Update(s => s.Terminal.EnableShellIntegration = value);
            OnPropertyChanged();
        }
    }

    private void OnShellModeChanged(string value)
    {
        OnPropertyChanged(nameof(IsCustomShell));
        OnPropertyChanged(nameof(IsAutoShell));
        if (_syncingShellMode)
        {
            return;
        }
        if (value == AutoShell)
        {
            _shellDebounce.Cancel();
            _settings.Update(s => s.Terminal.Shell = null);
        }
        else if (value == CustomShell)
        {
            SaveShell();
        }
        else
        {
            // One of the installed shells: its path is the setting.
            _shellDebounce.Cancel();
            ShellPath = value;
            _settings.Update(s => s.Terminal.Shell = value);
        }
    }

    partial void OnShellPathChanged(string value)
    {
        if (IsCustomShell)
        {
            _shellDebounce.Schedule(SaveShell);
        }
    }

    partial void OnFontFamilyChanged(string value) => _fontDebounce.Schedule(() =>
    {
        var font = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        _settings.Update(s => s.Terminal.FontFamily = font);
    });

    /// <summary>Writes the text edits that are still waiting for typing to pause.</summary>
    public void FlushPending()
    {
        _shellDebounce.Flush();
        _fontDebounce.Flush();
    }

    private void SaveShell()
    {
        var path = string.IsNullOrWhiteSpace(ShellPath) ? null : ShellPath.Trim();
        _settings.Update(s => s.Terminal.Shell = path);
    }
}
