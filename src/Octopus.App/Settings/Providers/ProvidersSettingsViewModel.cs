using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.App.Common;
using Octopus.App.Remote;
using Octopus.Core.Agents;
using Octopus.Platform;
using TKCode.Arc;
using TKCode.Arc.Localization;

namespace Octopus.App.Settings.Providers;

internal static class ProviderBrandPalette
{
    public static (IBrush Background, IBrush Border, IBrush Foreground) CreateBrushes(string? accentHex)
    {
        var color = !string.IsNullOrWhiteSpace(accentHex) && Color.TryParse(accentHex, out var parsed)
            ? parsed
            : Color.Parse("#5b5bd6");
        return (
            new SolidColorBrush(Color.FromArgb(36, color.R, color.G, color.B)),
            new SolidColorBrush(Color.FromArgb(84, color.R, color.G, color.B)),
            new SolidColorBrush(color));
    }
}

/// <summary>One preset chip retained for compatibility and quick access.</summary>
public sealed partial class ProviderPresetChipViewModel(
    ProviderPreset preset,
    Action<ProviderPreset> create) : ObservableObject
{
    public ProviderPreset Preset { get; } = preset;

    public string Label => ArcLanguage.Culture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase)
        ? Preset.NameZh
        : Preset.Name;

    [RelayCommand]
    private void Pick() => create(Preset);
}

/// <summary>Filter chip for category or compatible-agent selection in the Step 1 template gallery.</summary>
public sealed partial class ProviderTemplateFilterChipViewModel(
    string id,
    string label,
    int count,
    bool isSelected,
    Action<string> select) : ObservableObject
{
    public string Id { get; } = id;
    public string Label { get; } = label;
    public int Count { get; } = count;
    public bool HasCount => Count > 0;
    public string CountText => Count.ToString();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ButtonVariant))]
    public partial bool IsSelected { get; set; } = isSelected;

    public ButtonVariant ButtonVariant => IsSelected ? ButtonVariant.Primary : ButtonVariant.Secondary;

    [RelayCommand]
    private void Select() => select(Id);
}

/// <summary>One visual template card in Step 1 of the Add Provider gallery wizard.</summary>
public sealed partial class ProviderTemplateCardViewModel : ObservableObject
{
    private readonly Action<ProviderPreset> _select;

    public ProviderTemplateCardViewModel(
        ProviderPreset preset,
        IReadOnlyList<string> compatibleAgents,
        bool isZh,
        Action<ProviderPreset> select)
    {
        Preset = preset;
        _select = select;
        Name = isZh ? preset.NameZh : preset.Name;
        Description = isZh
            ? (string.IsNullOrWhiteSpace(preset.DescriptionZh) ? preset.Description : preset.DescriptionZh)
            : preset.Description;
        ProtocolLabel = ProviderProtocolNames.DisplayLabel(preset.Protocol);
        Badge = string.IsNullOrWhiteSpace(preset.Badge) ? "AI" : preset.Badge;
        LogoId = ResolveLogoId(preset.Id);
        (BrandBackground, BrandBorder, BrandForeground) = ProviderBrandPalette.CreateBrushes(preset.AccentHex);

        ModelChips = preset.DefaultModels.Take(2).Select(m => m.Id).ToList();
        ExtraModelCountText = preset.DefaultModels.Count > 2 ? $"+{preset.DefaultModels.Count - 2}" : null;
        CompatibleAgents = compatibleAgents.Take(3).ToList();
        CompatibleAgentsSummary = compatibleAgents.Count > 0 ? string.Join(" · ", compatibleAgents.Take(3)) : "—";
    }

    public ProviderPreset Preset { get; }
    public string Id => Preset.Id;
    public string Name { get; }
    public string Description { get; }
    public string ProtocolLabel { get; }
    public string Badge { get; }
    public string LogoId { get; }
    public IBrush BrandBackground { get; }
    public IBrush BrandBorder { get; }
    public IBrush BrandForeground { get; }
    public bool IsFeatured => Preset.IsFeatured;
    public bool NoKeyRequired => !Preset.RequiresApiKey;
    public IReadOnlyList<string> ModelChips { get; }
    public string? ExtraModelCountText { get; }
    public bool HasExtraModels => !string.IsNullOrEmpty(ExtraModelCountText);
    public IReadOnlyList<string> CompatibleAgents { get; }
    public string CompatibleAgentsSummary { get; }

    [RelayCommand]
    private void Select() => _select(Preset);

    public static string ResolveLogoId(string? presetId) => presetId switch
    {
        "deepseek-anthropic" or "deepseek-openai" => "deepseek",
        "anthropic-official" or "custom-anthropic" => "claude",
        "openai-official" or "custom-openai-responses" => "codex",
        "zhipu-anthropic" => "zhipu",
        "openrouter" => "openrouter",
        "nextco-work" => "nextco-work",
        "routin-ai" => "routin-ai",
        "kimi-anthropic" => "kimi",
        "google-ai-studio" => "gemini",
        "ollama-local" => "ollama",
        "minimax-anthropic" => "minimax",
        "dashscope-qwen" => "qwen",
        "volcengine-ark" => "volcengine",
        "siliconflow" => "siliconflow",
        "lmstudio-local" => "lmstudio",
        _ => "ai",
    };
}

/// <summary>One clickable effort toggle chip inside a managed model row.</summary>
public sealed partial class ModelEffortChipViewModel(string id, bool isSelected, Action onChanged) : ObservableObject
{
    public string Id { get; } = id;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ButtonVariant))]
    public partial bool IsSelected { get; set; } = isSelected;

    public ButtonVariant ButtonVariant => IsSelected ? ButtonVariant.Primary : ButtonVariant.Ghost;

    [RelayCommand]
    private void Toggle()
    {
        IsSelected = !IsSelected;
        onChanged();
    }
}

/// <summary>One editable model row inside <see cref="ProviderEditorViewModel"/>.</summary>
public sealed partial class ManagedModelRowViewModel : ObservableObject
{
    private static readonly string[] AllEfforts = ["low", "medium", "high", "xhigh", "max"];
    private readonly Action<ManagedModelRowViewModel> _remove;
    private readonly Action _changed;

    public ManagedModelRowViewModel(
        ManagedModelSpec spec,
        bool showTier,
        Action<ManagedModelRowViewModel> remove,
        Action changed)
    {
        _remove = remove;
        _changed = changed;
        Id = spec.Id;
        DisplayName = spec.DisplayName ?? "";
        IsEnabled = spec.Enabled;
        ShowTier = showTier;
        SelectedTier = spec.Tier.ToString();

        var existing = spec.SupportedEfforts is { Count: > 0 }
            ? new HashSet<string>(spec.SupportedEfforts, StringComparer.OrdinalIgnoreCase)
            : null;
        foreach (var ef in AllEfforts)
        {
            Efforts.Add(new ModelEffortChipViewModel(ef, existing?.Contains(ef) ?? false, changed));
        }

        TierOptions =
        [
            new SelectOption(nameof(ModelSlotTier.None), "—"),
            new SelectOption(nameof(ModelSlotTier.Flagship), "Flagship (Opus)"),
            new SelectOption(nameof(ModelSlotTier.Balanced), "Balanced (Sonnet)"),
            new SelectOption(nameof(ModelSlotTier.Fast), "Fast (Haiku)"),
        ];
    }

    public string Id { get; }
    public bool ShowTier { get; }
    public ObservableCollection<ModelEffortChipViewModel> Efforts { get; } = [];
    public IReadOnlyList<SelectOption> TierOptions { get; }

    [ObservableProperty] public partial string DisplayName { get; set; }
    [ObservableProperty] public partial bool IsEnabled { get; set; }
    [ObservableProperty] public partial string SelectedTier { get; set; }

    partial void OnIsEnabledChanged(bool value) => _changed();
    partial void OnDisplayNameChanged(string value) => _changed();
    partial void OnSelectedTierChanged(string value) => _changed();

    [RelayCommand]
    private void Remove() => _remove(this);

    public ManagedModelSpec ToSpec()
    {
        var chosenEfforts = Efforts.Where(e => e.IsSelected).Select(e => e.Id).ToList();
        return new ManagedModelSpec
        {
            Id = Id,
            DisplayName = string.IsNullOrWhiteSpace(DisplayName) ? null : DisplayName.Trim(),
            Enabled = IsEnabled,
            Tier = Enum.TryParse<ModelSlotTier>(SelectedTier, out var tier) ? tier : ModelSlotTier.None,
            SupportedEfforts = chosenEfforts.Count > 0 ? chosenEfforts : null,
        };
    }
}

/// <summary>One protocol group of provider cards in Settings → Model Providers.</summary>
public sealed class ProviderCardGroupViewModel(
    ProviderProtocol protocol,
    string title,
    IReadOnlyList<ProviderCardViewModel> cards)
{
    public ProviderProtocol Protocol { get; } = protocol;
    public string Title { get; } = title;
    public int Count => Cards.Count;
    public string CountText => Count.ToString();
    public IReadOnlyList<ProviderCardViewModel> Cards { get; } = cards;
}

/// <summary>One visual card in the 2-column provider grid.</summary>
public sealed partial class ProviderCardViewModel : ObservableObject
{
    private readonly Func<ProviderCardViewModel, Task> _configure;
    private readonly Func<ProviderCardViewModel, Task> _test;
    private readonly Action<ProviderCardViewModel, bool> _setEnabled;

    public ProviderCardViewModel(
        ModelProviderRecord record,
        IReadOnlyList<string> compatibleAgentNames,
        bool hasSecret,
        Func<ProviderCardViewModel, Task> configure,
        Func<ProviderCardViewModel, Task> test,
        Action<ProviderCardViewModel, bool> setEnabled)
    {
        Record = record;
        _configure = configure;
        _test = test;
        _setEnabled = setEnabled;
        HasSecret = hasSecret;
        CompatibleAgentsSummary = compatibleAgentNames.Count > 0
            ? string.Join(" · ", compatibleAgentNames)
            : "—";

        var enabledModels = record.Models.Where(m => m.Enabled).ToList();
        EnabledModelChips = enabledModels.Take(4).Select(m => m.Id).ToList();
        ExtraModelCountText = enabledModels.Count > 4 ? $"+{enabledModels.Count - 4}" : null;
        _isEnabled = record.Enabled;
    }

    public ModelProviderRecord Record { get; }
    public string Id => Record.Id;
    public string Name => Record.Name;
    public string ProtocolLabel => ProviderProtocolNames.DisplayLabel(Record.Protocol);
    public string BaseUrlDisplay => string.IsNullOrWhiteSpace(Record.BaseUrl) ? "Official Endpoint" : Record.BaseUrl;
    public IReadOnlyList<string> EnabledModelChips { get; }
    public string? ExtraModelCountText { get; }
    public bool HasExtraModels => !string.IsNullOrEmpty(ExtraModelCountText);
    public string CompatibleAgentsSummary { get; }
    public bool HasSecret { get; }
    public bool AllowRemoteTunnel => Record.AllowRemoteTunnel;

    [ObservableProperty] private bool _isEnabled;
    [ObservableProperty] public partial string? TestBadgeText { get; set; }
    [ObservableProperty] public partial bool HasTestBadge { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TestBadgeTone))]
    public partial bool TestSucceeded { get; set; }

    [ObservableProperty] public partial bool IsTesting { get; set; }

    public BadgeTone TestBadgeTone => TestSucceeded ? BadgeTone.Success : BadgeTone.Danger;

    partial void OnIsEnabledChanged(bool value) => _setEnabled(this, value);

    [RelayCommand]
    private Task ConfigureAsync() => _configure(this);

    [RelayCommand]
    private Task TestAsync() => _test(this);
}

/// <summary>Step 2 wizard / inline editor for one managed model provider.</summary>
public sealed partial class ProviderEditorViewModel : ObservableObject
{
    private readonly IModelProviderService _providers;
    private readonly IAgentCatalog _catalog;
    private readonly Action _onClosed;
    private readonly Action? _onChangeTemplate;
    private readonly IFileOpener? _opener;
    private readonly Dictionary<string, string> _headers;
    private readonly DateTimeOffset? _modelsSyncedAt;
    private readonly bool _initialized;
    private string? _firstCompatibleAgentId;

    public ProviderEditorViewModel(
        ModelProviderRecord record,
        bool isNew,
        bool hasSavedSecret,
        IModelProviderService providers,
        IAgentCatalog catalog,
        Action onClosed,
        ProviderPreset? preset = null,
        Action? onChangeTemplate = null,
        IFileOpener? opener = null)
    {
        _providers = providers;
        _catalog = catalog;
        _onClosed = onClosed;
        _onChangeTemplate = onChangeTemplate;
        _opener = opener;
        _headers = new Dictionary<string, string>(record.Headers, StringComparer.Ordinal);
        _modelsSyncedAt = record.ModelsSyncedAt;
        Id = record.Id;
        IsNew = isNew;
        HasSavedSecret = hasSavedSecret;
        Preset = preset;

        var isZh = ArcLanguage.Culture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);
        TemplateBadge = string.IsNullOrWhiteSpace(preset?.Badge) ? "AI" : preset.Badge;
        TemplateLogoId = ProviderTemplateCardViewModel.ResolveLogoId(preset?.Id);
        (TemplateBrandBackground, TemplateBrandBorder, TemplateBrandForeground) = ProviderBrandPalette.CreateBrushes(preset?.AccentHex);
        TemplateTitle = preset is not null
            ? (isZh ? preset.NameZh : preset.Name)
            : (isZh ? "自定义提供商" : "Custom Provider");
        TemplateDescription = preset is not null
            ? (isZh ? (string.IsNullOrWhiteSpace(preset.DescriptionZh) ? preset.Description : preset.DescriptionZh) : preset.Description)
            : (isZh ? "自由配置协议格式、Base URL、密钥与托管模型目录。" : "Configure wire protocol, base URL, API key, and managed model catalog.");
        RequiresApiKey = preset?.RequiresApiKey ?? true;
        KeyPlaceholder = preset?.KeyPlaceholder ?? "sk-...";
        DocsUrl = preset?.DocsUrl;

        Name = record.Name ?? "";
        SelectedProtocol = record.Protocol.ToString();
        BaseUrl = record.BaseUrl ?? "";
        AuthEnvPreference = string.IsNullOrWhiteSpace(record.AuthEnvPreference) ? "ANTHROPIC_AUTH_TOKEN" : record.AuthEnvPreference;
        IsEnabled = record.Enabled;
        IsolateConfigDir = record.IsolateConfigDir;
        AllowRemoteTunnel = record.AllowRemoteTunnel;
        EnableAutoModeServer = record.EnableAutoModeServer;
        PinToLauncher = isNew;

        ProtocolOptions =
        [
            new SelectOption(nameof(ProviderProtocol.Anthropic), "Anthropic (/v1/messages)"),
            new SelectOption(nameof(ProviderProtocol.OpenAIResponses), "OpenAI Responses (/v1/responses)"),
            new SelectOption(nameof(ProviderProtocol.OpenAIChat), "OpenAI Chat (/v1/chat/completions)"),
            new SelectOption(nameof(ProviderProtocol.Gemini), "Gemini (Custom Base URL)"),
            new SelectOption(nameof(ProviderProtocol.GeminiOfficialKey), "Gemini Official Key (GEMINI_API_KEY)"),
        ];

        AuthEnvOptions =
        [
            new SelectOption("ANTHROPIC_AUTH_TOKEN", "ANTHROPIC_AUTH_TOKEN (Default)"),
            new SelectOption("ANTHROPIC_API_KEY", "ANTHROPIC_API_KEY"),
        ];

        var isAnthropic = record.Protocol == ProviderProtocol.Anthropic;
        foreach (var model in record.Models)
        {
            Models.Add(new ManagedModelRowViewModel(model, isAnthropic, RemoveModelRow, RefreshDerived));
        }

        _initialized = true;
        RefreshDerived();
    }

    public string Id { get; }
    public bool IsNew { get; }
    public ProviderPreset? Preset { get; }
    public bool IsWizardMode => IsNew && _onChangeTemplate is not null;
    public bool CanChangeTemplate => IsNew && _onChangeTemplate is not null;
    public bool CanDelete => !IsNew && !string.IsNullOrWhiteSpace(Id);
    public string TemplateBadge { get; }
    public string TemplateLogoId { get; }
    public IBrush TemplateBrandBackground { get; }
    public IBrush TemplateBrandBorder { get; }
    public IBrush TemplateBrandForeground { get; }
    public string TemplateTitle { get; }
    public string TemplateDescription { get; }
    public bool RequiresApiKey { get; }
    public bool NoKeyRequired => !RequiresApiKey;
    public string KeyPlaceholder { get; }
    public string? DocsUrl { get; }
    public bool HasDocsUrl => !string.IsNullOrWhiteSpace(DocsUrl);

    public IReadOnlyList<SelectOption> ProtocolOptions { get; }
    public IReadOnlyList<SelectOption> AuthEnvOptions { get; }
    public ObservableCollection<ManagedModelRowViewModel> Models { get; } = [];
    public ObservableCollection<string> CompatibleAgents { get; } = [];

    [ObservableProperty] public partial string Name { get; set; }
    [ObservableProperty] public partial string SelectedProtocol { get; set; }
    [ObservableProperty] public partial string BaseUrl { get; set; }
    [ObservableProperty] public partial string AuthEnvPreference { get; set; }
    [ObservableProperty] public partial string ApiKeyInput { get; set; } = "";
    [ObservableProperty] public partial bool HasSavedSecret { get; set; }
    [ObservableProperty] public partial bool IsEnabled { get; set; }
    [ObservableProperty] public partial bool IsolateConfigDir { get; set; }
    [ObservableProperty] public partial bool AllowRemoteTunnel { get; set; }
    [ObservableProperty] public partial bool EnableAutoModeServer { get; set; }
    [ObservableProperty] public partial bool PinToLauncher { get; set; }
    [ObservableProperty] public partial bool IsAdvancedExpanded { get; set; }
    [ObservableProperty] public partial string NewModelId { get; set; } = "";
    [ObservableProperty] public partial bool ShowPreview { get; set; } = true;
    [ObservableProperty] public partial string PreviewText { get; set; } = "";
    [ObservableProperty] public partial string CompatibleSummary { get; set; } = "";
    [ObservableProperty] public partial string AdvancedSummaryText { get; set; } = "";
    [ObservableProperty] public partial string EnabledModelsCountText { get; set; } = "";
    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial string? StatusMessage { get; set; }
    [ObservableProperty] public partial bool StatusIsError { get; set; }
    [ObservableProperty] public partial bool StatusIsSuccess { get; set; }

    public bool HasStatus => !string.IsNullOrWhiteSpace(StatusMessage);
    public AlertTone StatusTone => StatusIsError ? AlertTone.Danger : StatusIsSuccess ? AlertTone.Success : AlertTone.Info;
    public bool IsAnthropicProtocol => SelectedProtocol == nameof(ProviderProtocol.Anthropic);
    public bool IsBaseUrlEditable => SelectedProtocol != nameof(ProviderProtocol.GeminiOfficialKey);

    partial void OnNameChanged(string value) => RefreshDerived();
    partial void OnBaseUrlChanged(string value) => RefreshDerived();
    partial void OnAuthEnvPreferenceChanged(string value) => RefreshDerived();
    partial void OnIsolateConfigDirChanged(bool value) => RefreshDerived();
    partial void OnAllowRemoteTunnelChanged(bool value) => RefreshDerived();
    partial void OnEnableAutoModeServerChanged(bool value) => RefreshDerived();
    partial void OnStatusMessageChanged(string? value) => OnPropertyChanged(nameof(HasStatus));
    partial void OnStatusIsErrorChanged(bool value) => OnPropertyChanged(nameof(StatusTone));
    partial void OnStatusIsSuccessChanged(bool value) => OnPropertyChanged(nameof(StatusTone));

    partial void OnSelectedProtocolChanged(string value)
    {
        if (!_initialized) return;
        OnPropertyChanged(nameof(IsAnthropicProtocol));
        OnPropertyChanged(nameof(IsBaseUrlEditable));
        var specs = Models.Select(m => m.ToSpec()).ToList();
        Models.Clear();
        foreach (var spec in specs)
        {
            Models.Add(new ManagedModelRowViewModel(spec, IsAnthropicProtocol, RemoveModelRow, RefreshDerived));
        }
        RefreshDerived();
    }

    private void RemoveModelRow(ManagedModelRowViewModel row)
    {
        Models.Remove(row);
        RefreshDerived();
    }

    [RelayCommand]
    private void ToggleAdvanced() => IsAdvancedExpanded = !IsAdvancedExpanded;

    [RelayCommand]
    private void TogglePreview()
    {
        ShowPreview = !ShowPreview;
        if (ShowPreview) RefreshDerived();
    }

    [RelayCommand]
    private void OpenDocs()
    {
        if (!string.IsNullOrWhiteSpace(DocsUrl))
        {
            _opener?.OpenUrl(DocsUrl);
        }
    }

    [RelayCommand]
    private void ChangeTemplate() => _onChangeTemplate?.Invoke();

    [RelayCommand]
    private void AddModel()
    {
        var id = NewModelId.Trim();
        if (id.Length == 0) return;
        if (Models.Any(m => string.Equals(m.Id, id, StringComparison.Ordinal)))
        {
            StatusIsSuccess = false;
            StatusIsError = true;
            StatusMessage = $"Model '{id}' is already in the list.";
            return;
        }
        Models.Add(new ManagedModelRowViewModel(
            new ManagedModelSpec { Id = id, Enabled = true, SupportedEfforts = ["low", "medium", "high"] },
            IsAnthropicProtocol,
            RemoveModelRow,
            RefreshDerived));
        NewModelId = "";
        StatusIsError = false;
        StatusIsSuccess = false;
        StatusMessage = null;
        RefreshDerived();
    }

    [RelayCommand]
    private async Task TestConnectionAsync()
    {
        IsBusy = true;
        StatusIsError = false;
        StatusIsSuccess = false;
        StatusMessage = "Testing connection...";
        try
        {
            var draft = BuildRecord();
            var overrideKey = string.IsNullOrWhiteSpace(ApiKeyInput) ? null : ApiKeyInput.Trim();
            var result = await _providers.TestConnectionAsync(draft, overrideKey);
            StatusIsError = !result.Succeeded;
            StatusIsSuccess = result.Succeeded;
            StatusMessage = result.Succeeded
                ? $"Connected ({result.LatencyMs} ms{(result.DiscoveredModelCount is > 0 ? $" · {result.DiscoveredModelCount} models" : "")})"
                : $"Failed: {result.ErrorMessage}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task FetchModelsAsync()
    {
        IsBusy = true;
        StatusIsError = false;
        StatusIsSuccess = false;
        StatusMessage = "Fetching remote models...";
        try
        {
            var draft = BuildRecord();
            var overrideKey = string.IsNullOrWhiteSpace(ApiKeyInput) ? null : ApiKeyInput.Trim();
            var remote = await _providers.FetchRemoteModelsAsync(draft, overrideKey);
            var added = 0;
            foreach (var spec in remote)
            {
                if (Models.Any(m => string.Equals(m.Id, spec.Id, StringComparison.Ordinal))) continue;
                Models.Add(new ManagedModelRowViewModel(spec, IsAnthropicProtocol, RemoveModelRow, RefreshDerived));
                added++;
            }
            StatusIsError = remote.Count == 0;
            StatusIsSuccess = remote.Count > 0;
            StatusMessage = remote.Count == 0
                ? "No models returned by endpoint."
                : $"Fetched {remote.Count} models ({added} added).";
            RefreshDerived();
        }
        catch (Exception ex)
        {
            StatusIsSuccess = false;
            StatusIsError = true;
            StatusMessage = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (string.IsNullOrWhiteSpace(Name))
        {
            StatusIsSuccess = false;
            StatusIsError = true;
            StatusMessage = "Provider name is required.";
            return;
        }
        IsBusy = true;
        try
        {
            var record = BuildRecord();
            var keyToWrite = string.IsNullOrWhiteSpace(ApiKeyInput) ? null : ApiKeyInput.Trim();
            var saved = await _providers.SaveAsync(record, keyToWrite);
            if (IsNew && PinToLauncher && !string.IsNullOrWhiteSpace(_firstCompatibleAgentId))
            {
                var defaultModel = saved.Models.FirstOrDefault(m => m.Enabled)?.Id;
                _providers.PinPreset(new PinnedLaunchPreset
                {
                    AgentId = _firstCompatibleAgentId,
                    BackendRef = AgentBackendRefs.Provider(saved.Id),
                    ModelId = defaultModel,
                });
            }
            _onClosed();
        }
        catch (Exception ex)
        {
            StatusIsSuccess = false;
            StatusIsError = true;
            StatusMessage = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task DeleteAsync()
    {
        if (!CanDelete) return;
        IsBusy = true;
        try
        {
            await _providers.RemoveAsync(Id);
            _onClosed();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void Cancel() => _onClosed();

    private ModelProviderRecord BuildRecord()
    {
        var protocol = Enum.TryParse<ProviderProtocol>(SelectedProtocol, out var p) ? p : ProviderProtocol.Anthropic;
        return new ModelProviderRecord
        {
            Id = Id,
            Name = (Name ?? "").Trim(),
            Protocol = protocol,
            BaseUrl = (BaseUrl ?? "").Trim().TrimEnd('/'),
            AuthEnvPreference = protocol == ProviderProtocol.Anthropic ? AuthEnvPreference : null,
            Headers = new Dictionary<string, string>(_headers, StringComparer.Ordinal),
            Enabled = IsEnabled,
            IsolateConfigDir = IsolateConfigDir,
            AllowRemoteTunnel = AllowRemoteTunnel,
            EnableAutoModeServer = protocol == ProviderProtocol.Anthropic && EnableAutoModeServer,
            Models = Models.Select(m => m.ToSpec()).ToList(),
            ModelsSyncedAt = _modelsSyncedAt,
        };
    }

    private void RefreshDerived()
    {
        if (!_initialized) return;
        var draft = BuildRecord();
        var compatDefs = _catalog.Definitions
            .Where(d => d.ProviderSupport?.SupportsProtocol(draft.Protocol) == true)
            .ToList();
        _firstCompatibleAgentId = compatDefs.FirstOrDefault()?.Id;

        CompatibleAgents.Clear();
        foreach (var def in compatDefs)
        {
            CompatibleAgents.Add(def.Name);
        }

        CompatibleSummary = compatDefs.Count > 0
            ? string.Join(" · ", compatDefs.Select(d => d.Name))
            : "—";

        var enabledCount = Models.Count(m => m.IsEnabled);
        EnabledModelsCountText = $"{enabledCount} / {Models.Count}";

        var isZh = ArcLanguage.Culture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);
        var isoPart = IsolateConfigDir ? (isZh ? "目录隔离" : "Isolated dir") : (isZh ? "共享目录" : "Shared dir");
        var tunnelPart = AllowRemoteTunnel ? (isZh ? "⚡ 隧道已开" : "⚡ Tunnel on") : (isZh ? "仅本机" : "Local only");
        AdvancedSummaryText = $"{isoPart} · {tunnelPart}";

        PreviewText = ProviderMaterializer.BuildPreviewText(draft);
    }
}

/// <summary>Settings → AI Capabilities → Model Providers page (Scheme B: clean card grid + 2-step template gallery wizard).</summary>
public sealed partial class ProvidersSettingsViewModel : ObservableObject, IDisposable
{
    private const string CategoryAll = "all";
    private const string CategoryFeatured = "featured";
    private const string AgentAll = "all";

    private static readonly string[] FeaturedAgentFilterIds = ["claude", "codex", "opencode", "gemini"];

    private readonly IModelProviderService _providers;
    private readonly IAgentCatalog _catalog;
    private readonly IAgentScanner _scanner;
    private readonly CoWorkIntegrationService? _cowork;
    private readonly IFileOpener? _opener;
    private bool _suppressTeamSelect;
    private string _selectedCategory = CategoryAll;
    private string _selectedAgentFilter = AgentAll;

    public ProvidersSettingsViewModel(
        IModelProviderService providers,
        IAgentCatalog catalog,
        IAgentScanner scanner,
        CoWorkIntegrationService? cowork = null,
        IFileOpener? opener = null)
    {
        _providers = providers;
        _catalog = catalog;
        _scanner = scanner;
        _cowork = cowork;
        _opener = opener;

        RebuildPresetCollections();

        _providers.Changed += OnProvidersChanged;
        _scanner.Changed += OnScannerChanged;
        _cowork?.Changed += OnCoWorkChanged;

        ArcLanguage.Changed += OnLanguageChanged;
        UpdateCoWorkUi();
        _ = ReloadCardsAsync();
        if (_cowork is not null)
        {
            _ = RefreshCoWorkAsync();
        }
    }

    public ObservableCollection<ProviderPresetChipViewModel> Presets { get; } = [];
    public ObservableCollection<ProviderTemplateFilterChipViewModel> CategoryChips { get; } = [];
    public ObservableCollection<ProviderTemplateFilterChipViewModel> AgentFilterChips { get; } = [];
    public ObservableCollection<ProviderTemplateCardViewModel> FilteredTemplates { get; } = [];
    public ObservableCollection<ProviderCardViewModel> Cards { get; } = [];
    public ObservableCollection<ProviderCardGroupViewModel> CardGroups { get; } = [];
    public ObservableCollection<SelectOption> CoWorkTeamOptions { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditing))]
    [NotifyPropertyChangedFor(nameof(ShowMainList))]
    [NotifyPropertyChangedFor(nameof(ShowTemplateGallery))]
    [NotifyPropertyChangedFor(nameof(ShowEditor))]
    public partial ProviderEditorViewModel? Editor { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowMainList))]
    [NotifyPropertyChangedFor(nameof(ShowTemplateGallery))]
    [NotifyPropertyChangedFor(nameof(ShowEditor))]
    public partial bool IsPickingTemplate { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveTemplateFilters))]
    public partial string TemplateSearchQuery { get; set; } = "";

    [ObservableProperty] public partial bool ShowCoWorkCard { get; private set; }
    [ObservableProperty] public partial bool IsCoWorkBound { get; private set; }
    [ObservableProperty] public partial bool IsCoWorkBusy { get; private set; }
    [ObservableProperty] public partial bool HasCoWorkTeams { get; private set; }
    [ObservableProperty] public partial string CoWorkBadgeText { get; private set; } = "";
    [ObservableProperty] public partial string CoWorkTitleText { get; private set; } = "";
    [ObservableProperty] public partial string CoWorkSummaryText { get; private set; } = "";
    [ObservableProperty] public partial string? CoWorkMessage { get; private set; }
    [ObservableProperty] public partial bool HasCoWorkMessage { get; private set; }
    [ObservableProperty] public partial string? SelectedCoWorkTeamId { get; set; }

    public bool IsEditing => Editor is not null;
    public bool ShowMainList => !IsPickingTemplate && !IsEditing;
    public bool ShowTemplateGallery => IsPickingTemplate && !IsEditing;
    public bool ShowEditor => IsEditing;
    public bool IsEmpty => Cards.Count == 0;
    public bool HasFilteredTemplates => FilteredTemplates.Count > 0;
    public bool HasActiveTemplateFilters =>
        !string.IsNullOrWhiteSpace(TemplateSearchQuery)
        || _selectedCategory != CategoryAll
        || _selectedAgentFilter != AgentAll;

    partial void OnTemplateSearchQueryChanged(string value) => RefreshFilteredTemplates();

    partial void OnSelectedCoWorkTeamIdChanged(string? value)
    {
        if (_suppressTeamSelect || string.IsNullOrWhiteSpace(value) || _cowork is null) return;
        _ = SwitchCoWorkTeamAsync(value);
    }

    [RelayCommand]
    private void StartAddWizard()
    {
        Editor = null;
        IsPickingTemplate = true;
        RefreshFilteredTemplates();
    }

    [RelayCommand]
    private void CancelWizard()
    {
        IsPickingTemplate = false;
        Editor = null;
    }

    [RelayCommand]
    private void ResetTemplateFilters()
    {
        _selectedCategory = CategoryAll;
        _selectedAgentFilter = AgentAll;
        TemplateSearchQuery = "";
        UpdateFilterChipSelection();
        RefreshFilteredTemplates();
    }

    [RelayCommand]
    private void OpenCoWorkBindPage()
    {
        if (_cowork?.GetBindPageUrl() is { } url)
        {
            _opener?.OpenUrl(url);
        }
    }

    [RelayCommand]
    private async Task RefreshCoWorkAsync()
    {
        if (_cowork is null || IsCoWorkBusy) return;
        IsCoWorkBusy = true;
        try
        {
            await _cowork.RefreshStatusAsync(autoSyncProviders: true);
        }
        finally
        {
            UiContext.PostToUi(() =>
            {
                IsCoWorkBusy = false;
                UpdateCoWorkUi();
            });
        }
    }

    [RelayCommand]
    private async Task SyncCoWorkModelsAsync()
    {
        if (_cowork is null || IsCoWorkBusy) return;
        IsCoWorkBusy = true;
        CoWorkMessage = null;
        HasCoWorkMessage = false;
        try
        {
            var isZh = IsZh();
            var (ok, count, err) = await _cowork.SyncProvidersAsync();
            UiContext.PostToUi(() =>
            {
                CoWorkMessage = ok
                    ? (isZh ? $"已同步 CoWork 模型提供商（共发现 {count} 个模型）" : $"Synced CoWork model providers ({count} models discovered).")
                    : (isZh ? $"同步失败：{err ?? "请检查 CoWork 绑定状态"}" : $"Sync failed: {err ?? "check CoWork binding"}");
                HasCoWorkMessage = true;
            });
        }
        finally
        {
            UiContext.PostToUi(() =>
            {
                IsCoWorkBusy = false;
                UpdateCoWorkUi();
            });
        }
    }

    private async Task SwitchCoWorkTeamAsync(string teamId)
    {
        if (_cowork is null) return;
        IsCoWorkBusy = true;
        try
        {
            var isZh = IsZh();
            var (ok, err) = await _cowork.SelectTeamAsync(teamId);
            UiContext.PostToUi(() =>
            {
                if (!ok)
                {
                    CoWorkMessage = isZh ? $"切换 Team 失败：{err}" : $"Failed to switch Team: {err}";
                    HasCoWorkMessage = true;
                }
            });
        }
        finally
        {
            UiContext.PostToUi(() =>
            {
                IsCoWorkBusy = false;
                UpdateCoWorkUi();
            });
        }
    }

    private void OnCoWorkChanged(object? sender, EventArgs e) => UiContext.PostToUi(UpdateCoWorkUi);

    private void UpdateCoWorkUi()
    {
        if (_cowork is null)
        {
            ShowCoWorkCard = false;
            return;
        }

        var isZh = IsZh();
        var status = _cowork.Status;
        if (!_cowork.IsSignedIn)
        {
            ShowCoWorkCard = true;
            IsCoWorkBound = false;
            HasCoWorkTeams = false;
            CoWorkTitleText = isZh ? "CoWork 模型额度" : "CoWork Model Quota";
            CoWorkBadgeText = isZh ? "未登录 Octopus" : "Sign in required";
            CoWorkSummaryText = isZh
                ? "请先点击右上角登录 Octopus 账号，再在账号设置中一对一绑定 CoWork 使用模型余额。"
                : "Sign in to your Octopus account first, then link CoWork 1:1 to spend your CoWork model balance.";
            return;
        }

        if (status is { Enabled: false })
        {
            ShowCoWorkCard = false;
            return;
        }

        ShowCoWorkCard = true;
        CoWorkTitleText = isZh ? "CoWork 模型额度" : "CoWork Model Quota";
        if (status is not { Bound: true })
        {
            IsCoWorkBound = false;
            HasCoWorkTeams = false;
            CoWorkBadgeText = isZh ? "未绑定" : "Not linked";
            CoWorkSummaryText = isZh
                ? "绑定 CoWork 后，桌面端自动启用本机代理与短命委托令牌，所有编码智能体可直接消耗所选 Team 的 CoWork 余额。"
                : "Link your CoWork account to use its balance across all coding agents via a local auto-refreshing proxy.";
            return;
        }

        IsCoWorkBound = true;
        var reauth = status.Status == "revoked" || status.Error == "cowork_reauth_required";
        CoWorkBadgeText = reauth
            ? (isZh ? "需重新授权" : "Re-link required")
            : status.Wallet is { } w
                ? $"${w.AvailableBalance:F2}"
                : (isZh ? "已绑定" : "Linked");

        var identity = status.CoWorkDisplayName ?? status.CoWorkEmail ?? status.CoWorkUserId ?? "CoWork";
        var teamPart = string.IsNullOrWhiteSpace(status.SelectedTeamName)
            ? ""
            : $" · Team: {status.SelectedTeamName}";
        var walletPart = status.Wallet is { } wallet
            ? (isZh
                ? $" · 可用 ${wallet.AvailableBalance:F2}（现金 ${wallet.CashBalance:F2} / 赠送 ${wallet.GiftBalance:F2}）"
                : $" · Balance ${wallet.AvailableBalance:F2} (Cash ${wallet.CashBalance:F2} / Gift ${wallet.GiftBalance:F2})")
            : "";
        CoWorkSummaryText = reauth
            ? (isZh ? $"{identity} 的 CoWork 授权已失效，请前往网页重新绑定。" : $"CoWork authorization for {identity} expired. Please re-link.")
            : $"{identity}{teamPart}{walletPart}";

        _suppressTeamSelect = true;
        try
        {
            CoWorkTeamOptions.Clear();
            foreach (var t in _cowork.Teams)
            {
                CoWorkTeamOptions.Add(new SelectOption(t.Id, $"{t.Name} ({t.Role})"));
            }

            HasCoWorkTeams = CoWorkTeamOptions.Count > 0;
            SelectedCoWorkTeamId = status.SelectedTeamId;
        }
        finally
        {
            _suppressTeamSelect = false;
        }
    }

    private static bool IsZh() => ArcLanguage.Culture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);

    [RelayCommand]
    private void AddCustom()
    {
        var blank = new ModelProviderRecord
        {
            Name = "Custom Provider",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "https://api.anthropic.com",
            AuthEnvPreference = "ANTHROPIC_AUTH_TOKEN",
            Enabled = true,
            IsolateConfigDir = true,
            AllowRemoteTunnel = true,
        };
        IsPickingTemplate = false;
        Editor = new ProviderEditorViewModel(
            blank,
            isNew: true,
            hasSavedSecret: false,
            _providers,
            _catalog,
            CloseEditor,
            preset: null,
            onChangeTemplate: ReturnToTemplateGallery,
            opener: _opener);
    }

    private void CreateFromPreset(ProviderPreset preset)
    {
        var record = ProviderPresets.CreateRecord(preset, preferChinese: IsZh());
        IsPickingTemplate = false;
        Editor = new ProviderEditorViewModel(
            record,
            isNew: true,
            hasSavedSecret: false,
            _providers,
            _catalog,
            CloseEditor,
            preset: preset,
            onChangeTemplate: ReturnToTemplateGallery,
            opener: _opener);
    }

    private void ReturnToTemplateGallery()
    {
        Editor = null;
        IsPickingTemplate = true;
    }

    private async Task OpenEditorAsync(ProviderCardViewModel card)
    {
        var fresh = _providers.Find(card.Id) ?? card.Record;
        var hasSecret = await _providers.HasSecretAsync(fresh.Id);
        UiContext.Run(() =>
        {
            IsPickingTemplate = false;
            Editor = new ProviderEditorViewModel(
                fresh,
                isNew: false,
                hasSavedSecret: hasSecret,
                _providers,
                _catalog,
                CloseEditor,
                preset: null,
                onChangeTemplate: null,
                opener: _opener);
        });
    }

    private void CloseEditor()
    {
        IsPickingTemplate = false;
        Editor = null;
    }

    private void SelectCategory(string categoryId)
    {
        _selectedCategory = categoryId;
        UpdateFilterChipSelection();
        RefreshFilteredTemplates();
    }

    private void SelectAgentFilter(string agentId)
    {
        _selectedAgentFilter = agentId;
        UpdateFilterChipSelection();
        RefreshFilteredTemplates();
    }

    private void UpdateFilterChipSelection()
    {
        foreach (var chip in CategoryChips)
        {
            chip.IsSelected = chip.Id == _selectedCategory;
        }
        foreach (var chip in AgentFilterChips)
        {
            chip.IsSelected = chip.Id == _selectedAgentFilter;
        }
        OnPropertyChanged(nameof(HasActiveTemplateFilters));
    }

    private void RebuildPresetCollections()
    {
        var isZh = IsZh();

        Presets.Clear();
        foreach (var preset in ProviderPresets.All)
        {
            Presets.Add(new ProviderPresetChipViewModel(preset, CreateFromPreset));
        }

        CategoryChips.Clear();
        CategoryChips.Add(new ProviderTemplateFilterChipViewModel(CategoryAll, isZh ? "全部模版" : "All", ProviderPresets.All.Count, _selectedCategory == CategoryAll, SelectCategory));
        CategoryChips.Add(new ProviderTemplateFilterChipViewModel(CategoryFeatured, isZh ? "常用推荐" : "Popular", ProviderPresets.All.Count(p => p.IsFeatured), _selectedCategory == CategoryFeatured, SelectCategory));
        CategoryChips.Add(new ProviderTemplateFilterChipViewModel(nameof(ProviderPresetCategory.Domestic), isZh ? "国产主力" : "China", ProviderPresets.All.Count(p => p.Category == ProviderPresetCategory.Domestic), _selectedCategory == nameof(ProviderPresetCategory.Domestic), SelectCategory));
        CategoryChips.Add(new ProviderTemplateFilterChipViewModel(nameof(ProviderPresetCategory.Official), isZh ? "国际官方" : "Official", ProviderPresets.All.Count(p => p.Category == ProviderPresetCategory.Official), _selectedCategory == nameof(ProviderPresetCategory.Official), SelectCategory));
        CategoryChips.Add(new ProviderTemplateFilterChipViewModel(nameof(ProviderPresetCategory.Gateway), isZh ? "聚合 / 中转" : "Gateways", ProviderPresets.All.Count(p => p.Category == ProviderPresetCategory.Gateway), _selectedCategory == nameof(ProviderPresetCategory.Gateway), SelectCategory));
        CategoryChips.Add(new ProviderTemplateFilterChipViewModel(nameof(ProviderPresetCategory.Local), isZh ? "本地运行" : "Local", ProviderPresets.All.Count(p => p.Category == ProviderPresetCategory.Local), _selectedCategory == nameof(ProviderPresetCategory.Local), SelectCategory));
        CategoryChips.Add(new ProviderTemplateFilterChipViewModel(nameof(ProviderPresetCategory.Custom), isZh ? "自定义协议" : "Custom", ProviderPresets.All.Count(p => p.Category == ProviderPresetCategory.Custom), _selectedCategory == nameof(ProviderPresetCategory.Custom), SelectCategory));

        AgentFilterChips.Clear();
        AgentFilterChips.Add(new ProviderTemplateFilterChipViewModel(AgentAll, isZh ? "全部" : "All", 0, _selectedAgentFilter == AgentAll, SelectAgentFilter));
        foreach (var agentId in FeaturedAgentFilterIds)
        {
            var def = _catalog.Definitions.FirstOrDefault(d => string.Equals(d.Id, agentId, StringComparison.OrdinalIgnoreCase));
            if (def?.ProviderSupport is null) continue;
            AgentFilterChips.Add(new ProviderTemplateFilterChipViewModel(
                def.Id,
                def.Name,
                0,
                string.Equals(_selectedAgentFilter, def.Id, StringComparison.OrdinalIgnoreCase),
                SelectAgentFilter));
        }

        RefreshFilteredTemplates();
    }

    private void RefreshFilteredTemplates()
    {
        var isZh = IsZh();
        var query = (TemplateSearchQuery ?? "").Trim();
        var selectedAgentDef = _selectedAgentFilter == AgentAll
            ? null
            : _catalog.Definitions.FirstOrDefault(d => string.Equals(d.Id, _selectedAgentFilter, StringComparison.OrdinalIgnoreCase));

        FilteredTemplates.Clear();
        foreach (var preset in ProviderPresets.All)
        {
            if (_selectedCategory == CategoryFeatured && !preset.IsFeatured) continue;
            if (_selectedCategory != CategoryAll && _selectedCategory != CategoryFeatured
                && !string.Equals(preset.Category.ToString(), _selectedCategory, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (selectedAgentDef?.ProviderSupport is { } cap && !cap.SupportsProtocol(preset.Protocol))
            {
                continue;
            }

            if (query.Length > 0 && !MatchesTemplateQuery(preset, query))
            {
                continue;
            }

            var compatNames = _catalog.Definitions
                .Where(d => d.ProviderSupport?.SupportsProtocol(preset.Protocol) == true)
                .Select(d => d.Name)
                .ToList();

            FilteredTemplates.Add(new ProviderTemplateCardViewModel(preset, compatNames, isZh, CreateFromPreset));
        }

        OnPropertyChanged(nameof(HasFilteredTemplates));
        OnPropertyChanged(nameof(HasActiveTemplateFilters));
    }

    private static bool MatchesTemplateQuery(ProviderPreset preset, string query)
    {
        return preset.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
            || preset.NameZh.Contains(query, StringComparison.OrdinalIgnoreCase)
            || preset.Description.Contains(query, StringComparison.OrdinalIgnoreCase)
            || preset.DescriptionZh.Contains(query, StringComparison.OrdinalIgnoreCase)
            || preset.BaseUrl.Contains(query, StringComparison.OrdinalIgnoreCase)
            || ProviderProtocolNames.DisplayLabel(preset.Protocol).Contains(query, StringComparison.OrdinalIgnoreCase)
            || preset.DefaultModels.Any(m => m.Id.Contains(query, StringComparison.OrdinalIgnoreCase)
                || (m.DisplayName?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false));
    }

    private async Task TestCardAsync(ProviderCardViewModel card)
    {
        card.IsTesting = true;
        card.HasTestBadge = false;
        try
        {
            var result = await _providers.TestConnectionAsync(card.Record);
            UiContext.PostToUi(() =>
            {
                card.TestSucceeded = result.Succeeded;
                card.TestBadgeText = result.Succeeded ? $"{result.LatencyMs} ms" : (result.ErrorMessage ?? "Failed");
                card.HasTestBadge = true;
            });
        }
        finally
        {
            UiContext.PostToUi(() => card.IsTesting = false);
        }
    }

    private void SetCardEnabled(ProviderCardViewModel card, bool enabled)
    {
        if (card.Record.Enabled != enabled)
        {
            _providers.SetEnabled(card.Id, enabled);
        }
    }

    private async Task ReloadCardsAsync()
    {
        var list = _providers.ListProviders();
        var secretFlags = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var p in list)
        {
            secretFlags[p.Id] = await _providers.HasSecretAsync(p.Id);
        }

        var installedIds = _scanner.Current.Installations.Select(i => i.AgentId).ToHashSet(StringComparer.Ordinal);
        UiContext.PostToUi(() =>
        {
            Cards.Clear();
            CardGroups.Clear();
            var grouped = new Dictionary<ProviderProtocol, List<ProviderCardViewModel>>();
            foreach (var p in list)
            {
                var compat = _catalog.Definitions
                    .Where(d => d.ProviderSupport?.SupportsProtocol(p.Protocol) == true
                        && (installedIds.Count == 0 || installedIds.Contains(d.Id)))
                    .Select(d => d.Name)
                    .ToList();
                var card = new ProviderCardViewModel(
                    p,
                    compat,
                    secretFlags.GetValueOrDefault(p.Id),
                    OpenEditorAsync,
                    TestCardAsync,
                    SetCardEnabled);
                Cards.Add(card);
                if (!grouped.TryGetValue(p.Protocol, out var bucket))
                {
                    bucket = [];
                    grouped[p.Protocol] = bucket;
                }
                bucket.Add(card);
            }

            ProviderProtocol[] order =
            [
                ProviderProtocol.Anthropic,
                ProviderProtocol.OpenAIResponses,
                ProviderProtocol.OpenAIChat,
                ProviderProtocol.Gemini,
                ProviderProtocol.GeminiOfficialKey,
            ];
            foreach (var proto in order)
            {
                if (grouped.TryGetValue(proto, out var bucket) && bucket.Count > 0)
                {
                    CardGroups.Add(new ProviderCardGroupViewModel(
                        proto,
                        ProviderProtocolNames.DisplayLabel(proto),
                        bucket));
                }
            }
            OnPropertyChanged(nameof(IsEmpty));
        });
    }

    private void OnProvidersChanged(object? sender, EventArgs e) => _ = ReloadCardsAsync();
    private void OnScannerChanged(object? sender, EventArgs e) => _ = ReloadCardsAsync();

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e) => UiContext.PostToUi(() =>
    {
        RebuildPresetCollections();
        UpdateCoWorkUi();
    });

    public void Dispose()
    {
        _providers.Changed -= OnProvidersChanged;
        _scanner.Changed -= OnScannerChanged;
        _cowork?.Changed -= OnCoWorkChanged;
        ArcLanguage.Changed -= OnLanguageChanged;
    }
}
