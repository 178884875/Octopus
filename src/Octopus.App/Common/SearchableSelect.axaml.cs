using System.Collections;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Plugins;
using TKCode.Arc;
using TKCode.Arc.Localization;

namespace Octopus.App.Common;

/// <summary>
/// Enriched option record accepted directly by <see cref="SearchableSelect"/> alongside <see cref="SelectOption"/>.
/// </summary>
public sealed record SearchableSelectOption(
    string Value,
    string Label,
    string? ProviderTag = null,
    string? Subtitle = null,
    string? Keywords = null,
    bool IsDisabled = false);

/// <summary>Clickable provider/group tag filter chip rendered above searchable dropdown lists.</summary>
public sealed partial class SearchableSelectTagChip(
    string? tag,
    string label,
    int count,
    bool isSelected,
    Action<string?> select) : ObservableObject
{
    /// <summary>Tag key to filter on, or <c>null</c> for the "All" chip.</summary>
    public string? Tag { get; } = tag;

    public string Label { get; } = label;

    public int Count { get; } = count;

    public bool HasCount => Count > 0;

    public string CountText => Count > 0 ? Count.ToString() : "";

    [ObservableProperty]
    public partial bool IsSelected { get; set; } = isSelected;

    [RelayCommand]
    private void Pick() => select(Tag);
}

/// <summary>One row inside <see cref="SearchableSelect"/>'s popup (either a group header or a selectable option).</summary>
public sealed partial class SearchableSelectRow(
    string value,
    string label,
    string? providerTag = null,
    string? subtitle = null,
    string? iconKey = null,
    bool showIcon = false,
    bool showTagBadge = false,
    bool isDisabled = false,
    bool isGroupHeader = false,
    bool showGroupSeparator = false,
    Action<SearchableSelectRow>? select = null) : ObservableObject
{
    public string Value { get; } = value;
    public string Label { get; } = label;
    public string? ProviderTag { get; } = providerTag;
    public string? Subtitle { get; } = subtitle;
    public string? IconKey { get; } = iconKey;
    public bool ShowIcon { get; } = showIcon;
    public bool ShowTagBadge { get; } = showTagBadge && !string.IsNullOrWhiteSpace(providerTag);
    public bool IsDisabled { get; } = isDisabled;
    public bool IsGroupHeader { get; } = isGroupHeader;
    public bool ShowGroupSeparator { get; } = showGroupSeparator;
    public bool IsSelectable => !IsGroupHeader && !IsDisabled;
    public bool HasSubtitle => !string.IsNullOrWhiteSpace(Subtitle);

    public string TooltipText
    {
        get
        {
            if (IsGroupHeader) return Label;
            var parts = new List<string>(3) { Label };
            if (!string.IsNullOrWhiteSpace(Subtitle) && !string.Equals(Subtitle, Label, StringComparison.OrdinalIgnoreCase))
            {
                parts.Add(Subtitle);
            }
            if (!string.IsNullOrWhiteSpace(Value)
                && !string.Equals(Value, Label, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(Value, Subtitle, StringComparison.OrdinalIgnoreCase)
                && !Value.StartsWith('\u0001'))
            {
                parts.Add(Value);
            }
            return string.Join(" — ", parts);
        }
    }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    [ObservableProperty]
    public partial bool IsHighlighted { get; set; }

    [RelayCommand]
    private void Pick()
    {
        if (IsSelectable)
        {
            select?.Invoke(this);
        }
    }
}

/// <summary>Compiled-binding state host for <see cref="SearchableSelect"/>'s internal visual tree.</summary>
public sealed partial class SearchableSelectState : ObservableObject
{
    public ObservableCollection<SearchableSelectTagChip> TagChips { get; } = [];
    public ObservableCollection<SearchableSelectRow> FilteredRows { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLabel))]
    public partial string? Label { get; set; }

    public bool HasLabel => !string.IsNullOrWhiteSpace(Label);

    [ObservableProperty] public partial string DisplayLabel { get; set; } = "";
    [ObservableProperty] public partial string? TriggerTooltip { get; set; }
    [ObservableProperty] public partial string TriggerAutomationName { get; set; } = "";
    [ObservableProperty] public partial bool IsPlaceholderShown { get; set; }
    [ObservableProperty] public partial string? SelectedIconKey { get; set; }
    [ObservableProperty] public partial bool ShowTriggerIcon { get; set; }
    [ObservableProperty] public partial bool IsOpen { get; set; }
    [ObservableProperty] public partial bool ShowSearch { get; set; } = true;
    [ObservableProperty] public partial bool ShowTagChips { get; set; }
    [ObservableProperty] public partial bool ShowNoMatches { get; set; }
    [ObservableProperty] public partial string SearchQuery { get; set; } = "";
    [ObservableProperty] public partial string SearchPlaceholder { get; set; } = "";
    [ObservableProperty] public partial string NoMatchesText { get; set; } = "";
    [ObservableProperty] public partial double PopupMinWidth { get; set; } = 240;
    [ObservableProperty] public partial double PopupMaxWidth { get; set; } = 520;
    [ObservableProperty] public partial double PopupMaxHeight { get; set; } = 320;
    [ObservableProperty] public partial PopoverPlacement Placement { get; set; } = PopoverPlacement.Bottom;
    [ObservableProperty] public partial PopoverAlignment Alignment { get; set; } = PopoverAlignment.Start;
}

/// <summary>
/// Reusable Arc-styled searchable dropdown control supporting instant search, provider/group tag sorting &amp; filter chips,
/// keyboard navigation, and adaptive popup width that never clips long model IDs or option labels.
/// Drop-in replacement for <see cref="Select"/> accepting either <see cref="SelectOption"/> or <see cref="SearchableSelectOption"/>.
/// </summary>
public partial class SearchableSelect : UserControl
{
    /// <summary>Sentinel tag key used internally for untagged items when mixed with tagged providers.</summary>
    internal const string OtherTagKey = "\u0002other";

    private const string CustomOptionSentinel = "\u0001custom";

    public static readonly StyledProperty<IEnumerable?> ItemsSourceProperty =
        AvaloniaProperty.Register<SearchableSelect, IEnumerable?>(nameof(ItemsSource));

    public static readonly StyledProperty<string?> SelectedValueProperty =
        AvaloniaProperty.Register<SearchableSelect, string?>(
            nameof(SelectedValue),
            defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<string?> LabelProperty =
        AvaloniaProperty.Register<SearchableSelect, string?>(nameof(Label));

    public static readonly StyledProperty<string?> PlaceholderProperty =
        AvaloniaProperty.Register<SearchableSelect, string?>(nameof(Placeholder));

    public static readonly StyledProperty<bool> EnableSearchProperty =
        AvaloniaProperty.Register<SearchableSelect, bool>(nameof(EnableSearch), true);

    public static readonly StyledProperty<bool> GroupByTagProperty =
        AvaloniaProperty.Register<SearchableSelect, bool>(nameof(GroupByTag), false);

    public static readonly StyledProperty<bool> ShowModelIconsProperty =
        AvaloniaProperty.Register<SearchableSelect, bool>(nameof(ShowModelIcons), false);

    public static readonly StyledProperty<string?> SearchPlaceholderProperty =
        AvaloniaProperty.Register<SearchableSelect, string?>(nameof(SearchPlaceholder));

    public static readonly StyledProperty<double> PopupMinWidthProperty =
        AvaloniaProperty.Register<SearchableSelect, double>(nameof(PopupMinWidth), 240);

    public static readonly StyledProperty<double> PopupMaxWidthProperty =
        AvaloniaProperty.Register<SearchableSelect, double>(nameof(PopupMaxWidth), 520);

    public static readonly StyledProperty<double> PopupMaxHeightProperty =
        AvaloniaProperty.Register<SearchableSelect, double>(nameof(PopupMaxHeight), 320);

    public static readonly StyledProperty<PopoverPlacement> PlacementProperty =
        AvaloniaProperty.Register<SearchableSelect, PopoverPlacement>(nameof(Placement), PopoverPlacement.Bottom);

    public static readonly StyledProperty<PopoverAlignment> AlignmentProperty =
        AvaloniaProperty.Register<SearchableSelect, PopoverAlignment>(nameof(Alignment), PopoverAlignment.Start);

    public static readonly StyledProperty<bool> IsOpenProperty =
        AvaloniaProperty.Register<SearchableSelect, bool>(
            nameof(IsOpen),
            defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<string> SearchQueryProperty =
        AvaloniaProperty.Register<SearchableSelect, string>(
            nameof(SearchQuery),
            "",
            defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<string?> ActiveTagFilterProperty =
        AvaloniaProperty.Register<SearchableSelect, string?>(
            nameof(ActiveTagFilter),
            defaultBindingMode: BindingMode.TwoWay);

    private readonly SearchableSelectState _state = new();
    private INotifyCollectionChanged? _subscribedCollection;
    private List<SearchableSelectOption> _options = [];
    private bool _hasExplicitTags;
    private bool _syncingState;
    private bool _attached;

    static SearchableSelect()
    {
        ItemsSourceProperty.Changed.AddClassHandler<SearchableSelect>((s, e) => s.OnItemsSourceChanged(e.OldValue as IEnumerable, e.NewValue as IEnumerable));
        SelectedValueProperty.Changed.AddClassHandler<SearchableSelect>((s, _) => s.OnSelectionUpdated());
        LabelProperty.Changed.AddClassHandler<SearchableSelect>((s, _) => s.SyncStaticState());
        PlaceholderProperty.Changed.AddClassHandler<SearchableSelect>((s, _) => s.SyncTriggerDisplay());
        EnableSearchProperty.Changed.AddClassHandler<SearchableSelect>((s, _) => s.SyncStaticState());
        GroupByTagProperty.Changed.AddClassHandler<SearchableSelect>((s, _) => s.ReloadOptions());
        ShowModelIconsProperty.Changed.AddClassHandler<SearchableSelect>((s, _) =>
        {
            s.SyncTriggerDisplay();
            s.RebuildFilteredRows();
        });
        SearchPlaceholderProperty.Changed.AddClassHandler<SearchableSelect>((s, _) => s.SyncLocalizedTexts());
        PopupMinWidthProperty.Changed.AddClassHandler<SearchableSelect>((s, _) => s.UpdateAdaptivePopupWidth());
        PopupMaxWidthProperty.Changed.AddClassHandler<SearchableSelect>((s, _) => s.UpdateAdaptivePopupWidth());
        PopupMaxHeightProperty.Changed.AddClassHandler<SearchableSelect>((s, _) => s._state.PopupMaxHeight = s.PopupMaxHeight);
        PlacementProperty.Changed.AddClassHandler<SearchableSelect>((s, _) => s._state.Placement = s.Placement);
        AlignmentProperty.Changed.AddClassHandler<SearchableSelect>((s, _) => s._state.Alignment = s.Alignment);
        IsOpenProperty.Changed.AddClassHandler<SearchableSelect>((s, e) => s.OnIsOpenPropertyChanged(e.GetNewValue<bool>()));
        SearchQueryProperty.Changed.AddClassHandler<SearchableSelect>((s, e) => s.OnSearchQueryPropertyChanged(e.GetNewValue<string>() ?? ""));
        ActiveTagFilterProperty.Changed.AddClassHandler<SearchableSelect>((s, _) => s.OnActiveTagFilterChanged());
        AutomationProperties.NameProperty.Changed.AddClassHandler<SearchableSelect>((s, _) => s.SyncTriggerDisplay());
    }

    public SearchableSelect()
    {
        InitializeComponent();
        ControlRoot.DataContext = _state;
        _state.PropertyChanged += OnStatePropertyChanged;

        TriggerButton.SizeChanged += (_, _) => UpdateAdaptivePopupWidth();
        SizeChanged += (_, _) => UpdateAdaptivePopupWidth();
        SearchBox.AddHandler(KeyDownEvent, OnSearchBoxKeyDown, RoutingStrategies.Tunnel);
        PopupRoot.AddHandler(KeyDownEvent, OnPopupKeyDown, RoutingStrategies.Tunnel);
        TriggerButton.AddHandler(KeyDownEvent, OnTriggerKeyDown, RoutingStrategies.Tunnel);

        SyncStaticState();
        SyncLocalizedTexts();
        UpdateAdaptivePopupWidth();
    }

    public IEnumerable? ItemsSource
    {
        get => GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    public string? SelectedValue
    {
        get => GetValue(SelectedValueProperty);
        set => SetValue(SelectedValueProperty, value);
    }

    public string? Label
    {
        get => GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    public string? Placeholder
    {
        get => GetValue(PlaceholderProperty);
        set => SetValue(PlaceholderProperty, value);
    }

    public bool EnableSearch
    {
        get => GetValue(EnableSearchProperty);
        set => SetValue(EnableSearchProperty, value);
    }

    public bool GroupByTag
    {
        get => GetValue(GroupByTagProperty);
        set => SetValue(GroupByTagProperty, value);
    }

    public bool ShowModelIcons
    {
        get => GetValue(ShowModelIconsProperty);
        set => SetValue(ShowModelIconsProperty, value);
    }

    public string? SearchPlaceholder
    {
        get => GetValue(SearchPlaceholderProperty);
        set => SetValue(SearchPlaceholderProperty, value);
    }

    public double PopupMinWidth
    {
        get => GetValue(PopupMinWidthProperty);
        set => SetValue(PopupMinWidthProperty, value);
    }

    public double PopupMaxWidth
    {
        get => GetValue(PopupMaxWidthProperty);
        set => SetValue(PopupMaxWidthProperty, value);
    }

    public double PopupMaxHeight
    {
        get => GetValue(PopupMaxHeightProperty);
        set => SetValue(PopupMaxHeightProperty, value);
    }

    public PopoverPlacement Placement
    {
        get => GetValue(PlacementProperty);
        set => SetValue(PlacementProperty, value);
    }

    public PopoverAlignment Alignment
    {
        get => GetValue(AlignmentProperty);
        set => SetValue(AlignmentProperty, value);
    }

    public bool IsOpen
    {
        get => GetValue(IsOpenProperty);
        set => SetValue(IsOpenProperty, value);
    }

    public string SearchQuery
    {
        get => GetValue(SearchQueryProperty);
        set => SetValue(SearchQueryProperty, value);
    }

    public string? ActiveTagFilter
    {
        get => GetValue(ActiveTagFilterProperty);
        set => SetValue(ActiveTagFilterProperty, value);
    }

    /// <summary>Currently visible rows (group headers and matching options) in the popup.</summary>
    public ObservableCollection<SearchableSelectRow> FilteredRows => _state.FilteredRows;

    /// <summary>Clickable provider tag filter chips shown above the list when multiple tags exist.</summary>
    public ObservableCollection<SearchableSelectTagChip> TagChips => _state.TagChips;

    /// <summary>Text displayed on the trigger button.</summary>
    public string SelectedLabel => _state.DisplayLabel;

    /// <summary>Effective minimum width of the popup surface after adapting to trigger width.</summary>
    public double ComputedPopupMinWidth => _state.PopupMinWidth;

    /// <summary>Whether the provider tag filter chip bar is visible.</summary>
    public bool ShowTagChips => _state.ShowTagChips;

    /// <summary>Selects the currently highlighted (or first selectable) matching row and closes the popup.</summary>
    public bool CommitFirstMatch()
    {
        var target = _state.FilteredRows.FirstOrDefault(r => r.IsSelectable && r.IsHighlighted)
            ?? _state.FilteredRows.FirstOrDefault(r => r.IsSelectable);
        if (target is null)
        {
            return false;
        }
        SelectRow(target);
        return true;
    }

    /// <summary>
    /// Computes the adaptive minimum popup width so the popup is never narrower than the trigger or <paramref name="minWidth"/>,
    /// while remaining bounded by <paramref name="maxWidth"/> so long model IDs stay legible (#49).
    /// </summary>
    public static double ComputeAdaptivePopupMinWidth(double triggerWidth, double minWidth = 240, double maxWidth = 520)
    {
        var floor = double.IsFinite(minWidth) && minWidth > 0 ? minWidth : 240;
        var ceil = double.IsFinite(maxWidth) && maxWidth >= floor ? maxWidth : Math.Max(floor, 520);
        var width = double.IsFinite(triggerWidth) && triggerWidth > 0 ? Math.Max(triggerWidth, floor) : floor;
        return Math.Min(width, ceil);
    }

    /// <summary>
    /// Extracts a normalized provider/group tag from an explicit tag, model ID prefix (<c>provider/model</c> or
    /// <c>provider:model</c>), dot-separated label suffix (<c>Model · Provider</c>), or brand family via <see cref="ModelIcons"/>.
    /// </summary>
    public static string? InferProviderTag(
        string? value,
        string? label = null,
        string? explicitTag = null,
        string? subtitle = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitTag))
        {
            return explicitTag.Trim();
        }

        var id = value?.Trim() ?? "";
        var text = label?.Trim() ?? "";
        if (id.Length == 0 || id == CustomOptionSentinel)
        {
            return null;
        }
        if (id.Equals("default", StringComparison.OrdinalIgnoreCase)
            || id.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // 1. Explicit slash prefix (e.g. "openai/gpt-5", "anthropic/claude-sonnet-4", "openrouter/deepseek/r1")
        var slashIdx = id.IndexOf('/');
        if (slashIdx > 0 && slashIdx < id.Length - 1)
        {
            var prefix = id[..slashIdx].Trim();
            if (prefix.Length is > 0 and <= 32 && !prefix.Any(char.IsWhiteSpace))
            {
                return NormalizeProviderName(prefix);
            }
        }

        // 2. Explicit colon prefix (e.g. "ollama:qwen2.5", "openai:gpt-5", excluding http/https URLs)
        var colonIdx = id.IndexOf(':');
        if (colonIdx > 0 && colonIdx < id.Length - 1 && !id.Contains("://", StringComparison.Ordinal))
        {
            var prefix = id[..colonIdx].Trim();
            if (prefix.Length is > 0 and <= 32
                && !prefix.Any(char.IsWhiteSpace)
                && !prefix.Equals("http", StringComparison.OrdinalIgnoreCase)
                && !prefix.Equals("https", StringComparison.OrdinalIgnoreCase))
            {
                return NormalizeProviderName(prefix);
            }
        }

        // 3. Label trailing provider suffix (e.g. "DeepSeek-V4-Pro · DeepSeek", "Gemini 4 Argon · 4sapi")
        if (text.Length > 0)
        {
            var dotIdx = text.LastIndexOf(" · ", StringComparison.Ordinal);
            if (dotIdx > 0 && dotIdx + 3 < text.Length)
            {
                var suffix = text[(dotIdx + 3)..].Trim();
                if (suffix.Length is > 0 and <= 32)
                {
                    return NormalizeProviderName(suffix);
                }
            }
        }

        // 4. Brand/provider family inferred from ModelIcons rules
        var iconKey = ModelIcons.KeyFor(id, text, subtitle);
        if (!string.IsNullOrEmpty(iconKey))
        {
            return ProviderDisplayNameForIconKey(iconKey);
        }

        return null;
    }

    /// <summary>
    /// Converts <see cref="SelectOption"/> and <see cref="SearchableSelectOption"/> sequences into normalized options,
    /// applying provider-tag default sorting when <paramref name="groupByTag"/> is true or explicit provider tags exist.
    /// Empty default choices stay pinned at index 0; custom sentinels stay pinned at the end.
    /// </summary>
    public static IReadOnlyList<SearchableSelectOption> NormalizeAndSortOptions(
        IEnumerable? itemsSource,
        bool groupByTag)
    {
        if (itemsSource is null)
        {
            return [];
        }

        var raw = new List<(int Index, SearchableSelectOption Option, bool HadExplicitTag)>();
        var idx = 0;
        var anyExplicitTag = false;
        foreach (var item in itemsSource)
        {
            if (item is SearchableSelectOption sso)
            {
                var explicitTag = string.IsNullOrWhiteSpace(sso.ProviderTag) ? null : sso.ProviderTag.Trim();
                if (explicitTag is not null) anyExplicitTag = true;
                raw.Add((idx++, sso with { ProviderTag = explicitTag }, explicitTag is not null));
            }
            else if (item is SelectOption so)
            {
                var value = so.Value?.ToString() ?? "";
                var label = so.Label ?? value;
                var explicitTag = string.IsNullOrWhiteSpace(so.Group) ? null : so.Group.Trim();
                if (explicitTag is not null) anyExplicitTag = true;
                raw.Add((idx++, new SearchableSelectOption(
                    value,
                    label,
                    explicitTag,
                    string.IsNullOrWhiteSpace(so.Meta) ? null : so.Meta.Trim(),
                    string.IsNullOrWhiteSpace(so.Keywords) ? null : so.Keywords.Trim(),
                    so.IsDisabled), explicitTag is not null));
            }
        }

        if (raw.Count == 0)
        {
            return [];
        }

        var useTagGrouping = groupByTag || anyExplicitTag;
        if (!useTagGrouping)
        {
            return raw.Select(r => r.Option).ToList();
        }

        var pinnedTop = new List<SearchableSelectOption>();
        var pinnedBottom = new List<SearchableSelectOption>();
        var middle = new List<(int Index, SearchableSelectOption Option)>();

        foreach (var entry in raw)
        {
            var opt = entry.Option;
            if (opt.Value.Length == 0)
            {
                pinnedTop.Add(opt with { ProviderTag = null });
                continue;
            }
            if (opt.Value == CustomOptionSentinel)
            {
                pinnedBottom.Add(opt with { ProviderTag = null });
                continue;
            }

            var tag = opt.ProviderTag ?? (groupByTag ? InferProviderTag(opt.Value, opt.Label, null, opt.Subtitle) : null);
            middle.Add((entry.Index, opt with { ProviderTag = tag }));
        }

        var hasAnyTag = middle.Any(m => !string.IsNullOrWhiteSpace(m.Option.ProviderTag));
        if (hasAnyTag)
        {
            middle.Sort((a, b) =>
            {
                var aHas = !string.IsNullOrWhiteSpace(a.Option.ProviderTag);
                var bHas = !string.IsNullOrWhiteSpace(b.Option.ProviderTag);
                if (aHas != bHas) return aHas ? -1 : 1;
                if (aHas && bHas)
                {
                    var cmp = StringComparer.OrdinalIgnoreCase.Compare(a.Option.ProviderTag, b.Option.ProviderTag);
                    if (cmp != 0) return cmp;
                }
                return a.Index.CompareTo(b.Index);
            });
        }

        var result = new List<SearchableSelectOption>(raw.Count);
        result.AddRange(pinnedTop);
        foreach (var entry in middle)
        {
            result.Add(entry.Option);
        }
        result.AddRange(pinnedBottom);
        return result;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        ArcLanguage.Changed += OnLanguageChanged;
        SubscribeCollection(ItemsSource);
        ReloadOptions();
        UpdateAdaptivePopupWidth();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        ArcLanguage.Changed -= OnLanguageChanged;
        UnsubscribeCollection();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e) => UiContext.Run(() =>
    {
        SyncLocalizedTexts();
        RebuildTagChips();
        RebuildFilteredRows();
    });

    private void OnItemsSourceChanged(IEnumerable? oldSource, IEnumerable? newSource)
    {
        UnsubscribeCollection();
        if (_attached || newSource is INotifyCollectionChanged)
        {
            SubscribeCollection(newSource);
        }
        ReloadOptions();
    }

    private void SubscribeCollection(IEnumerable? source)
    {
        UnsubscribeCollection();
        if (source is INotifyCollectionChanged notify)
        {
            _subscribedCollection = notify;
            notify.CollectionChanged += OnCollectionChanged;
        }
    }

    private void UnsubscribeCollection()
    {
        _subscribedCollection?.CollectionChanged -= OnCollectionChanged;
        _subscribedCollection = null;
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => ReloadOptions();

    private void OnSelectionUpdated()
    {
        SyncTriggerDisplay();
        var current = SelectedValue ?? "";
        foreach (var row in _state.FilteredRows)
        {
            if (!row.IsGroupHeader)
            {
                row.IsSelected = string.Equals(row.Value, current, StringComparison.Ordinal);
            }
        }
    }

    private void OnIsOpenPropertyChanged(bool isOpen)
    {
        if (!_syncingState)
        {
            _syncingState = true;
            _state.IsOpen = isOpen;
            _syncingState = false;
        }
        HandleOpenStateTransition(isOpen);
    }

    private void OnSearchQueryPropertyChanged(string query)
    {
        if (!_syncingState)
        {
            _syncingState = true;
            _state.SearchQuery = query;
            _syncingState = false;
        }
        RebuildFilteredRows();
    }

    private void OnActiveTagFilterChanged()
    {
        var active = ActiveTagFilter;
        foreach (var chip in _state.TagChips)
        {
            chip.IsSelected = string.Equals(chip.Tag, active, StringComparison.OrdinalIgnoreCase);
        }
        RebuildFilteredRows();
    }

    private void OnStatePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_syncingState)
        {
            return;
        }

        if (e.PropertyName == nameof(SearchableSelectState.IsOpen))
        {
            var isOpen = _state.IsOpen;
            _syncingState = true;
            SetCurrentValue(IsOpenProperty, isOpen);
            _syncingState = false;
            HandleOpenStateTransition(isOpen);
        }
        else if (e.PropertyName == nameof(SearchableSelectState.SearchQuery))
        {
            var query = _state.SearchQuery ?? "";
            _syncingState = true;
            SetCurrentValue(SearchQueryProperty, query);
            _syncingState = false;
            RebuildFilteredRows();
        }
    }

    private void HandleOpenStateTransition(bool isOpen)
    {
        if (isOpen)
        {
            UpdateAdaptivePopupWidth();
            RebuildFilteredRows();
            if (EnableSearch)
            {
                Dispatcher.UIThread.Post(() => SearchBox.Focus(), DispatcherPriority.Input);
            }
        }
        else
        {
            ResetFiltersOnClose();
        }
    }

    private void ResetFiltersOnClose()
    {
        var changed = false;
        if (!string.IsNullOrEmpty(SearchQuery))
        {
            _syncingState = true;
            SetCurrentValue(SearchQueryProperty, "");
            _state.SearchQuery = "";
            _syncingState = false;
            changed = true;
        }
        if (ActiveTagFilter is not null)
        {
            SetCurrentValue(ActiveTagFilterProperty, null);
            changed = true;
        }
        if (changed)
        {
            RebuildTagChips();
            RebuildFilteredRows();
        }
    }

    private void SyncStaticState()
    {
        _state.Label = Label;
        _state.ShowSearch = EnableSearch;
        _state.PopupMaxHeight = PopupMaxHeight;
        _state.Placement = Placement;
        _state.Alignment = Alignment;
        SyncTriggerDisplay();
    }

    private void SyncLocalizedTexts()
    {
        _state.SearchPlaceholder = !string.IsNullOrWhiteSpace(SearchPlaceholder)
            ? SearchPlaceholder!
            : PluginText.Get("搜索选项...", "Search options...");
        _state.NoMatchesText = PluginText.Get("无匹配项", "No matches");
    }

    private void UpdateAdaptivePopupWidth()
    {
        var triggerWidth = TriggerButton.Bounds.Width > 0 ? TriggerButton.Bounds.Width : Bounds.Width;
        var max = double.IsFinite(PopupMaxWidth) && PopupMaxWidth > 0 ? PopupMaxWidth : 520;
        _state.PopupMaxWidth = max;
        _state.PopupMinWidth = ComputeAdaptivePopupMinWidth(triggerWidth, PopupMinWidth, max);
    }

    private void ReloadOptions()
    {
        _hasExplicitTags = false;
        if (ItemsSource is not null)
        {
            foreach (var item in ItemsSource)
            {
                if ((item is SearchableSelectOption sso && !string.IsNullOrWhiteSpace(sso.ProviderTag))
                    || (item is SelectOption so && !string.IsNullOrWhiteSpace(so.Group)))
                {
                    _hasExplicitTags = true;
                    break;
                }
            }
        }

        _options = [.. NormalizeAndSortOptions(ItemsSource, GroupByTag)];
        SyncTriggerDisplay();
        RebuildTagChips();
        RebuildFilteredRows();
    }

    private void SyncTriggerDisplay()
    {
        var current = SelectedValue ?? "";
        var matched = _options.FirstOrDefault(o => string.Equals(o.Value, current, StringComparison.Ordinal))
            ?? (current.Length > 0
                ? _options.FirstOrDefault(o => string.Equals(o.Value, current, StringComparison.OrdinalIgnoreCase))
                : null);

        string display;
        var isPlaceholder = false;
        if (matched is not null)
        {
            display = matched.Label;
        }
        else if (current.Length > 0)
        {
            display = current;
        }
        else if (!string.IsNullOrWhiteSpace(Placeholder))
        {
            display = Placeholder!;
            isPlaceholder = true;
        }
        else
        {
            display = "";
            isPlaceholder = true;
        }

        _state.DisplayLabel = display;
        _state.IsPlaceholderShown = isPlaceholder;
        _state.TriggerTooltip = string.IsNullOrWhiteSpace(display)
            ? null
            : (matched is not null && !string.IsNullOrWhiteSpace(matched.ProviderTag)
                ? $"{matched.Label} ({matched.ProviderTag})"
                : display);

        var autoName = AutomationProperties.GetName(this);
        _state.TriggerAutomationName = !string.IsNullOrWhiteSpace(autoName)
            ? autoName
            : (!string.IsNullOrWhiteSpace(Label) ? Label! : display);

        if (ShowModelIcons && !isPlaceholder)
        {
            _state.SelectedIconKey = matched is not null
                ? ModelIcons.KeyFor(matched.Value, matched.Label, matched.Subtitle)
                : ModelIcons.KeyFor(current);
            _state.ShowTriggerIcon = true;
        }
        else
        {
            _state.SelectedIconKey = null;
            _state.ShowTriggerIcon = false;
        }
    }

    private void RebuildTagChips()
    {
        _state.TagChips.Clear();
        if (!GroupByTag && !_hasExplicitTags)
        {
            _state.ShowTagChips = false;
            return;
        }

        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var orderedTags = new List<string>();
        var untaggedCount = 0;

        foreach (var opt in _options)
        {
            if (opt.Value.Length == 0 || opt.Value == CustomOptionSentinel)
            {
                continue;
            }
            if (!string.IsNullOrWhiteSpace(opt.ProviderTag))
            {
                var tag = opt.ProviderTag!;
                if (counts.TryGetValue(tag, out var c))
                {
                    counts[tag] = c + 1;
                }
                else
                {
                    counts[tag] = 1;
                    orderedTags.Add(tag);
                }
            }
            else
            {
                untaggedCount++;
            }
        }

        var totalDistinct = orderedTags.Count + (untaggedCount > 0 && orderedTags.Count > 0 ? 1 : 0);
        if (totalDistinct < 2)
        {
            _state.ShowTagChips = false;
            if (ActiveTagFilter is not null)
            {
                SetCurrentValue(ActiveTagFilterProperty, null);
            }
            return;
        }

        var active = ActiveTagFilter;
        if (active is not null
            && !string.Equals(active, OtherTagKey, StringComparison.Ordinal)
            && !counts.ContainsKey(active))
        {
            active = null;
            SetCurrentValue(ActiveTagFilterProperty, null);
        }

        var totalCount = counts.Values.Sum() + untaggedCount;
        _state.TagChips.Add(new SearchableSelectTagChip(
            null,
            PluginText.Get("全部", "All"),
            totalCount,
            active is null,
            SelectTagFilter));

        foreach (var tag in orderedTags)
        {
            _state.TagChips.Add(new SearchableSelectTagChip(
                tag,
                tag,
                counts[tag],
                string.Equals(active, tag, StringComparison.OrdinalIgnoreCase),
                SelectTagFilter));
        }

        if (untaggedCount > 0)
        {
            _state.TagChips.Add(new SearchableSelectTagChip(
                OtherTagKey,
                PluginText.Get("其他", "Other"),
                untaggedCount,
                string.Equals(active, OtherTagKey, StringComparison.Ordinal),
                SelectTagFilter));
        }

        _state.ShowTagChips = true;
    }

    private void SelectTagFilter(string? tag)
    {
        var next = tag is not null && string.Equals(ActiveTagFilter, tag, StringComparison.OrdinalIgnoreCase)
            ? null
            : tag;
        SetCurrentValue(ActiveTagFilterProperty, next);
    }

    private void RebuildFilteredRows()
    {
        _state.FilteredRows.Clear();

        var query = (SearchQuery ?? "").Trim();
        var terms = query.Length > 0
            ? query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [];
        var activeTag = ActiveTagFilter;
        var current = SelectedValue ?? "";

        var matching = new List<SearchableSelectOption>(_options.Count);
        foreach (var opt in _options)
        {
            if (activeTag is not null)
            {
                if (opt.Value.Length == 0 || opt.Value == CustomOptionSentinel)
                {
                    continue;
                }
                if (string.Equals(activeTag, OtherTagKey, StringComparison.Ordinal))
                {
                    if (!string.IsNullOrWhiteSpace(opt.ProviderTag))
                    {
                        continue;
                    }
                }
                else if (!string.Equals(opt.ProviderTag, activeTag, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }

            if (terms.Length > 0 && !MatchesTerms(opt, terms))
            {
                continue;
            }

            matching.Add(opt);
        }

        var distinctGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var opt in matching)
        {
            if (!string.IsNullOrWhiteSpace(opt.ProviderTag))
            {
                distinctGroups.Add(opt.ProviderTag!);
            }
        }

        var showGroupHeaders = (GroupByTag || _hasExplicitTags)
            && activeTag is null
            && terms.Length == 0
            && distinctGroups.Count >= 2;
        var showTagBadge = (GroupByTag || _hasExplicitTags) && !showGroupHeaders && activeTag is null && distinctGroups.Count >= 1;

        var groupCounts = showGroupHeaders
            ? matching
                .Where(o => !string.IsNullOrWhiteSpace(o.ProviderTag))
                .GroupBy(o => o.ProviderTag!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase)
            : null;

        string? lastGroup = null;
        var emittedAnyRow = false;

        foreach (var opt in matching)
        {
            if (showGroupHeaders && !string.IsNullOrWhiteSpace(opt.ProviderTag))
            {
                if (!string.Equals(lastGroup, opt.ProviderTag, StringComparison.OrdinalIgnoreCase))
                {
                    var tag = opt.ProviderTag!;
                    var countText = groupCounts is not null && groupCounts.TryGetValue(tag, out var count)
                        ? count.ToString()
                        : null;
                    _state.FilteredRows.Add(new SearchableSelectRow(
                        value: "",
                        label: tag,
                        subtitle: countText,
                        isGroupHeader: true,
                        showGroupSeparator: emittedAnyRow));
                    lastGroup = tag;
                }
            }
            else if (showGroupHeaders && opt.Value == CustomOptionSentinel)
            {
                lastGroup = null;
            }

            var iconKey = ShowModelIcons && opt.Value.Length > 0 && opt.Value != CustomOptionSentinel
                ? ModelIcons.KeyFor(opt.Value, opt.Label, opt.Subtitle)
                : null;

            var row = new SearchableSelectRow(
                value: opt.Value,
                label: opt.Label,
                providerTag: opt.ProviderTag,
                subtitle: opt.Subtitle,
                iconKey: iconKey,
                showIcon: ShowModelIcons,
                showTagBadge: showTagBadge && opt.Value.Length > 0 && opt.Value != CustomOptionSentinel,
                isDisabled: opt.IsDisabled,
                select: SelectRow)
            {
                IsSelected = string.Equals(opt.Value, current, StringComparison.Ordinal),
            };
            _state.FilteredRows.Add(row);
            emittedAnyRow = true;
        }

        _state.ShowNoMatches = !_state.FilteredRows.Any(r => r.IsSelectable);

        // Highlight currently selected item (or first selectable item when searching) for Enter commit
        var highlight = terms.Length > 0
            ? _state.FilteredRows.FirstOrDefault(r => r.IsSelectable)
            : (_state.FilteredRows.FirstOrDefault(r => r.IsSelectable && r.IsSelected)
                ?? _state.FilteredRows.FirstOrDefault(r => r.IsSelectable));
        highlight?.IsHighlighted = true;
    }

    private static bool MatchesTerms(SearchableSelectOption option, string[] terms)
    {
        foreach (var term in terms)
        {
            var matched = option.Label.Contains(term, StringComparison.OrdinalIgnoreCase)
                || option.Value.Contains(term, StringComparison.OrdinalIgnoreCase)
                || (option.ProviderTag?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false)
                || (option.Subtitle?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false)
                || (option.Keywords?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false);
            if (!matched)
            {
                return false;
            }
        }
        return true;
    }

    private void SelectRow(SearchableSelectRow row)
    {
        if (!row.IsSelectable)
        {
            return;
        }
        SetCurrentValue(SelectedValueProperty, row.Value);
        ClosePopup(focusTrigger: true);
    }

    private void ClosePopup(bool focusTrigger)
    {
        SetCurrentValue(IsOpenProperty, false);
        if (focusTrigger)
        {
            Dispatcher.UIThread.Post(() => TriggerButton.Focus(), DispatcherPriority.Input);
        }
    }

    private void MoveHighlight(int delta)
    {
        var selectable = _state.FilteredRows.Where(r => r.IsSelectable).ToList();
        if (selectable.Count == 0)
        {
            return;
        }
        var currentIndex = selectable.FindIndex(r => r.IsHighlighted);
        var nextIndex = currentIndex < 0
            ? (delta > 0 ? 0 : selectable.Count - 1)
            : (currentIndex + delta + selectable.Count) % selectable.Count;
        foreach (var r in selectable)
        {
            r.IsHighlighted = false;
        }
        selectable[nextIndex].IsHighlighted = true;
    }

    private void OnSearchBoxKeyDown(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                ClosePopup(focusTrigger: true);
                e.Handled = true;
                break;
            case Key.Enter:
                if (CommitFirstMatch())
                {
                    e.Handled = true;
                }
                break;
            case Key.Down:
                MoveHighlight(1);
                e.Handled = true;
                break;
            case Key.Up:
                MoveHighlight(-1);
                e.Handled = true;
                break;
        }
    }

    private void OnPopupKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled) return;
        switch (e.Key)
        {
            case Key.Escape:
                ClosePopup(focusTrigger: true);
                e.Handled = true;
                break;
            case Key.Down:
                MoveHighlight(1);
                e.Handled = true;
                break;
            case Key.Up:
                MoveHighlight(-1);
                e.Handled = true;
                break;
            case Key.Enter when !EnableSearch:
                if (CommitFirstMatch())
                {
                    e.Handled = true;
                }
                break;
        }
    }

    private void OnTriggerKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && IsOpen)
        {
            ClosePopup(focusTrigger: true);
            e.Handled = true;
        }
        else if (e.Key == Key.Down && !IsOpen)
        {
            SetCurrentValue(IsOpenProperty, true);
            e.Handled = true;
        }
    }

    private static string NormalizeProviderName(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "openai" => "OpenAI",
        "anthropic" or "claude" => "Anthropic",
        "google" or "gemini" => "Google",
        "deepseek" => "DeepSeek",
        "xai" or "x-ai" => "xAI",
        "openrouter" => "OpenRouter",
        "zhipu" or "z-ai" or "zai" => "Zhipu",
        "qwen" or "alibaba" or "dashscope" => "Qwen",
        "moonshot" or "kimi" => "Moonshot",
        "minimax" => "MiniMax",
        "mistral" => "Mistral",
        "meta" or "meta-llama" => "Meta",
        "bytedance" or "doubao" or "volcengine" => "ByteDance",
        "tencent" or "hunyuan" => "Tencent",
        "baidu" or "qianfan" => "Baidu",
        "ollama" => "Ollama",
        "bedrock" or "aws" => "AWS",
        "vertex" or "vertexai" => "Vertex AI",
        "azure" => "Azure",
        "github-copilot" or "githubcopilot" or "copilot" => "GitHub Copilot",
        "nvidia" => "NVIDIA",
        "microsoft" => "Microsoft",
        "cohere" => "Cohere",
        "perplexity" => "Perplexity",
        "huggingface" or "hf" => "HuggingFace",
        "groq" => "Groq",
        "together" or "togetherai" => "Together",
        "fireworks" => "Fireworks",
        "siliconflow" => "SiliconFlow",
        "octopus" => "Octopus",
        _ => raw.Trim(),
    };

    private static string ProviderDisplayNameForIconKey(string iconKey) => iconKey switch
    {
        "claude" or "anthropic" => "Anthropic",
        "openai" or "sora" or "dalle" => "OpenAI",
        "gemini" or "gemma" or "google" or "deepmind" or "vertexai" or "palm" or "nanobanana" => "Google",
        "deepseek" => "DeepSeek",
        "qwen" or "alibaba" => "Qwen",
        "kimi" or "moonshot" => "Moonshot",
        "zai" or "zhipu" or "chatglm" or "glmv" or "codegeex" => "Zhipu",
        "minimax" => "MiniMax",
        "grok" or "xai" => "xAI",
        "mistral" => "Mistral",
        "meta" or "muse" => "Meta",
        "doubao" or "bytedance" => "ByteDance",
        "hunyuan" => "Tencent",
        "wenxin" or "baiducloud" => "Baidu",
        "cohere" or "aya" => "Cohere",
        "perplexity" => "Perplexity",
        "nvidia" => "NVIDIA",
        "microsoft" => "Microsoft",
        "aws" or "bedrock" or "nova" => "AWS",
        "ollama" => "Ollama",
        "openrouter" => "OpenRouter",
        "cursor" => "Cursor",
        "githubcopilot" => "GitHub Copilot",
        "xiaomimimo" => "Xiaomi",
        "stepfun" => "StepFun",
        "yi" => "01.AI",
        "baichuan" => "Baichuan",
        "internlm" => "InternLM",
        "huggingface" => "HuggingFace",
        _ => char.ToUpperInvariant(iconKey[0]) + iconKey[1..],
    };
}
