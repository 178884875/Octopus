using System.Collections;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Octopus.App.Localization;
using Octopus.App.Plugins;
using Octopus.App.Services;
using Octopus.Core.Common;
using StreamMark.Avalonia.Extensions;
using StreamMark.Avalonia.Rendering;
using TKCode.Arc;

namespace Octopus.App.AgentGui;

/// <summary>
/// Shared, lightweight pure-text Agent message timeline control (Scheme C: zero-card work area,
/// 5-line sliding live ticker, lazy-mounted tool details, frozen Markdown blocks, smart auto-scroll).
/// Uses tail-windowed realization (<see cref="DefaultVisibleItems"/> = 32) so long conversations keep
/// Avalonia visual-tree RAM and tab close/reopen latency strictly bounded while preserving jitter-free bottom streaming.
/// </summary>
public partial class AgentTimelineView : UserControl
{
    private const double BottomPinThreshold = 42.0;
    internal const int DefaultVisibleItems = 32;
    private const int ExpandWindowStep = 32;
    private const int AutoTrimHysteresis = 16;

    public static readonly StyledProperty<IEnumerable?> ItemsSourceProperty =
        AvaloniaProperty.Register<AgentTimelineView, IEnumerable?>(nameof(ItemsSource));

    public static readonly DirectProperty<AgentTimelineView, bool> HasHiddenEarlierProperty =
        AvaloniaProperty.RegisterDirect<AgentTimelineView, bool>(nameof(HasHiddenEarlier), o => o.HasHiddenEarlier);

    public static readonly DirectProperty<AgentTimelineView, string> HiddenEarlierLabelProperty =
        AvaloniaProperty.RegisterDirect<AgentTimelineView, string>(nameof(HiddenEarlierLabel), o => o.HiddenEarlierLabel);

    public static readonly StyledProperty<Thickness> StreamPaddingProperty =
        AvaloniaProperty.Register<AgentTimelineView, Thickness>(nameof(StreamPadding), new Thickness(14, 10, 14, 12));

    public static readonly StyledProperty<double> MaxContentWidthProperty =
        AvaloniaProperty.Register<AgentTimelineView, double>(nameof(MaxContentWidth), 860.0);

    public static readonly StyledProperty<bool> IsPinnedToBottomProperty =
        AvaloniaProperty.Register<AgentTimelineView, bool>(nameof(IsPinnedToBottom), true, defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<bool> ShowJumpToBottomProperty =
        AvaloniaProperty.Register<AgentTimelineView, bool>(nameof(ShowJumpToBottom));

    public static readonly StyledProperty<ICommand?> JumpToBottomCommandProperty =
        AvaloniaProperty.Register<AgentTimelineView, ICommand?>(nameof(JumpToBottomCommand));

    public static readonly StyledProperty<string?> WorkingDirectoryProperty =
        AvaloniaProperty.Register<AgentTimelineView, string?>(nameof(WorkingDirectory));

    public static readonly StyledProperty<string?> RemoteHostIdProperty =
        AvaloniaProperty.Register<AgentTimelineView, string?>(nameof(RemoteHostId));

    public static readonly StyledProperty<ICommand?> OpenPlanPreviewCommandProperty =
        AvaloniaProperty.Register<AgentTimelineView, ICommand?>(nameof(OpenPlanPreviewCommand));

    static AgentTimelineView()
    {
        ItemsSourceProperty.Changed.AddClassHandler<AgentTimelineView>((v, e) => v.OnItemsSourceChanged(e.NewValue as IEnumerable));
        WorkingDirectoryProperty.Changed.AddClassHandler<AgentTimelineView>((v, _) => v.SyncMarkdownImageBase());
        RemoteHostIdProperty.Changed.AddClassHandler<AgentTimelineView>((v, _) => v.SyncMarkdownImageBase());
    }

    private readonly ObservableCollection<object> _visibleItems = [];
    private INotifyCollectionChanged? _subscribedSource;
    private int _visibleLimit = DefaultVisibleItems;
    private int _windowStartIndex;
    private int _hiddenEarlierCount;
    private bool _hasHiddenEarlier;
    private string _hiddenEarlierLabel = "";
    private bool _isAttached;

    private ScrollArea? _timelineScroller;
    private TopLevel? _topLevel;
    private bool _scrollQueued;
    private bool _forceScrollQueued;
    private bool _pointerPressedInTimeline;
    private bool _adjustingScroll;

    public AgentTimelineView()
    {
        InitializeComponent();
        TimelineList.TemplateApplied += OnTimelineTemplateApplied;
        MarkdownServices.SetServices(this, MarkdownImageCacheService.TryCurrent?.AgentServices ?? AgentMarkdownLinks.Services);
        AddHandler(TKCode.Arc.Markdown.LinkClickedEvent, OnMarkdownLinkClicked);
    }

    /// <summary>Bounded tail slice of <see cref="ItemsSource"/> currently realized in the visual tree.</summary>
    public ObservableCollection<object> VisibleItems => _visibleItems;

    public bool HasHiddenEarlier
    {
        get => _hasHiddenEarlier;
        private set => SetAndRaise(HasHiddenEarlierProperty, ref _hasHiddenEarlier, value);
    }

    public string HiddenEarlierLabel
    {
        get => _hiddenEarlierLabel;
        private set => SetAndRaise(HiddenEarlierLabelProperty, ref _hiddenEarlierLabel, value);
    }

    private void OnItemsSourceChanged(IEnumerable? next)
    {
        UnsubscribeSource();
        _visibleLimit = DefaultVisibleItems;
        RebuildVisibleWindow(next);
        if (_isAttached && next is INotifyCollectionChanged incc)
        {
            _subscribedSource = incc;
            _subscribedSource.CollectionChanged += OnSourceCollectionChanged;
        }
    }

    private void UnsubscribeSource()
    {
        _subscribedSource?.CollectionChanged -= OnSourceCollectionChanged;
        _subscribedSource = null;
    }

    private void RebuildVisibleWindow(IEnumerable? source)
    {
        if (source is null)
        {
            _visibleItems.Clear();
            _windowStartIndex = 0;
            UpdateHiddenEarlier(0);
            return;
        }

        if (source is IList list)
        {
            var total = list.Count;
            var start = Math.Max(0, total - _visibleLimit);
            var desiredCount = total - start;
            _windowStartIndex = start;
            ReconcileVisibleSlice(list, start, desiredCount);
            UpdateHiddenEarlier(start);
            return;
        }

        var snapshot = new List<object>();
        foreach (var item in source)
        {
            if (item is not null) snapshot.Add(item);
        }
        var snapStart = Math.Max(0, snapshot.Count - _visibleLimit);
        _windowStartIndex = snapStart;
        ReconcileVisibleSlice(snapshot, snapStart, snapshot.Count - snapStart);
        UpdateHiddenEarlier(snapStart);
    }

    private void ReconcileVisibleSlice(IList source, int start, int count)
    {
        var shared = Math.Min(_visibleItems.Count, count);
        for (var i = 0; i < shared; i++)
        {
            var next = source[start + i]!;
            if (!ReferenceEquals(_visibleItems[i], next))
            {
                _visibleItems[i] = next;
            }
        }
        while (_visibleItems.Count > count)
        {
            _visibleItems.RemoveAt(_visibleItems.Count - 1);
        }
        for (var i = shared; i < count; i++)
        {
            _visibleItems.Add(source[start + i]!);
        }
    }

    private void OnSourceCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (ItemsSource is not IList list)
        {
            RebuildVisibleWindow(ItemsSource);
            return;
        }

        // Fast path: appending new live turns at the tail of the timeline (99% of streaming updates).
        if (e.Action == NotifyCollectionChangedAction.Add
            && e.NewItems is { Count: > 0 } added
            && e.NewStartingIndex == _windowStartIndex + _visibleItems.Count)
        {
            for (var i = 0; i < added.Count; i++)
            {
                if (added[i] is { } item) _visibleItems.Add(item);
            }

            // While pinned at the bottom, trim old off-screen head items in batches once past hysteresis
            // so a 200-turn live session stays bounded without churning on every single turn.
            if (IsPinnedToBottom && _visibleItems.Count > _visibleLimit + AutoTrimHysteresis)
            {
                var drop = _visibleItems.Count - _visibleLimit;
                for (var i = 0; i < drop; i++)
                {
                    _visibleItems.RemoveAt(0);
                }
                _windowStartIndex += drop;
                UpdateHiddenEarlier(_windowStartIndex);
            }
            return;
        }

        RebuildVisibleWindow(list);
    }

    private void OnLoadEarlierClick(object? sender, RoutedEventArgs e)
    {
        if (ItemsSource is not IList list || _windowStartIndex <= 0) return;

        var prevExtentY = _timelineScroller?.Extent.Height ?? 0;
        var prevOffsetY = _timelineScroller?.Offset.Y ?? 0;

        var nextStart = Math.Max(0, _windowStartIndex - ExpandWindowStep);
        var addedCount = _windowStartIndex - nextStart;
        _visibleLimit += addedCount;
        for (var i = 0; i < addedCount; i++)
        {
            _visibleItems.Insert(i, list[nextStart + i]!);
        }
        _windowStartIndex = nextStart;
        UpdateHiddenEarlier(nextStart);

        // Preserve reading position after prepending earlier turns above the current viewport.
        if (_timelineScroller is { } scroller)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_timelineScroller is null) return;
                var delta = _timelineScroller.Extent.Height - prevExtentY;
                if (delta > 0.5)
                {
                    _adjustingScroll = true;
                    try
                    {
                        _timelineScroller.Offset = new Vector(_timelineScroller.Offset.X, prevOffsetY + delta);
                    }
                    finally
                    {
                        _adjustingScroll = false;
                    }
                }
            }, DispatcherPriority.Loaded);
        }
    }

    private void UpdateHiddenEarlier(int count)
    {
        if (_hiddenEarlierCount == count && HasHiddenEarlier == (count > 0)) return;
        _hiddenEarlierCount = count;
        HasHiddenEarlier = count > 0;
        HiddenEarlierLabel = count > 0
            ? PluginText.Get($"显示更早的 {count} 条消息", $"Show {count} earlier messages")
            : "";
    }

    public IEnumerable? ItemsSource
    {
        get => GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    public Thickness StreamPadding
    {
        get => GetValue(StreamPaddingProperty);
        set => SetValue(StreamPaddingProperty, value);
    }

    public double MaxContentWidth
    {
        get => GetValue(MaxContentWidthProperty);
        set => SetValue(MaxContentWidthProperty, value);
    }

    public bool IsPinnedToBottom
    {
        get => GetValue(IsPinnedToBottomProperty);
        set => SetValue(IsPinnedToBottomProperty, value);
    }

    public bool ShowJumpToBottom
    {
        get => GetValue(ShowJumpToBottomProperty);
        set => SetValue(ShowJumpToBottomProperty, value);
    }

    public ICommand? JumpToBottomCommand
    {
        get => GetValue(JumpToBottomCommandProperty);
        set => SetValue(JumpToBottomCommandProperty, value);
    }

    public string? WorkingDirectory
    {
        get => GetValue(WorkingDirectoryProperty);
        set => SetValue(WorkingDirectoryProperty, value);
    }

    public string? RemoteHostId
    {
        get => GetValue(RemoteHostIdProperty);
        set => SetValue(RemoteHostIdProperty, value);
    }

    private void SyncMarkdownImageBase()
    {
        var cache = MarkdownImageCacheService.TryCurrent;
        if (cache is not null) MarkdownServices.SetServices(this, cache.AgentServices);

        if (!string.IsNullOrWhiteSpace(RemoteHostId))
        {
            cache?.RegisterRemoteHost(RemoteHostId);
            MarkdownServices.SetImageBaseUri(this, RemoteMarkdownImageUri.BuildBaseUri(RemoteHostId, WorkingDirectory));
            return;
        }
        if (!string.IsNullOrWhiteSpace(WorkingDirectory))
        {
            cache?.AllowLocalRoot(WorkingDirectory);
            MarkdownServices.SetImageBaseUri(this, WorkingDirectory);
        }
        else
        {
            MarkdownServices.SetImageBaseUri(this, null);
        }
    }

    public ICommand? OpenPlanPreviewCommand
    {
        get => GetValue(OpenPlanPreviewCommandProperty);
        set => SetValue(OpenPlanPreviewCommandProperty, value);
    }

    /// <summary>Raised when a local file link inside rendered Markdown is clicked.</summary>
    public event EventHandler<string>? LinkOpenRequested;

    /// <summary>Raised when the user clicks Expand on a Plan Approval card or Plan step (#38).</summary>
    public event EventHandler<PlanPreviewRequest>? PlanPreviewRequested;

    private void OnExpandPlanCardClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: PlanApprovalCardItem { HasPlanMarkdown: true } card })
        {
            e.Handled = true;
            RaisePlanPreview(card.Title, card.PlanMarkdown!);
        }
    }

    private void OnExpandPlanStepClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: WorkStepViewModel { HasPlanContent: true } step })
        {
            e.Handled = true;
            if (!step.TryOpenPlanPreview())
            {
                RaisePlanPreview(AppLangResources.Get(AppLangResourceKind.AgentGuiPlanTitle), step.CopyablePlanMarkdown);
            }
        }
    }

    private void RaisePlanPreview(string title, string markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return;
        var request = new PlanPreviewRequest(title, markdown);
        if (OpenPlanPreviewCommand is { } cmd && cmd.CanExecute(request))
        {
            cmd.Execute(request);
            return;
        }
        PlanPreviewRequested?.Invoke(this, request);
    }

    private void OnMarkdownLinkClicked(object? sender, LinkClickedEventArgs e)
    {
        if (AgentMarkdownLinks.ResolvePath(e.Url, WorkingDirectory) is not { } path) return;
        e.Handled = true;
        LinkOpenRequested?.Invoke(this, path);
    }

    private void OnTimelineTemplateApplied(object? sender, TemplateAppliedEventArgs e)
    {
        if (_timelineScroller is not null)
        {
            _timelineScroller.ScrollChanged -= OnTimelineScrollChanged;
            _timelineScroller.RemoveHandler(PointerPressedEvent, OnTimelinePointerPressed);
            _timelineScroller.RemoveHandler(PointerReleasedEvent, OnTimelinePointerReleased);
        }

        _timelineScroller = e.NameScope.Find<ScrollArea>("PART_ScrollViewer");
        if (_timelineScroller is not null)
        {
            _timelineScroller.ScrollChanged += OnTimelineScrollChanged;
            _timelineScroller.AddHandler(PointerPressedEvent, OnTimelinePointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
            _timelineScroller.AddHandler(PointerReleasedEvent, OnTimelinePointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
            if (IsPinnedToBottom)
            {
                QueueScrollToBottom(force: true);
            }
        }
    }

    private void OnTimelinePointerPressed(object? sender, PointerPressedEventArgs e) => _pointerPressedInTimeline = true;

    private void OnTimelinePointerReleased(object? sender, PointerReleasedEventArgs e) => _pointerPressedInTimeline = false;

    private void OnTopLevelPointerReleased(object? sender, PointerReleasedEventArgs e) => _pointerPressedInTimeline = false;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isAttached = true;
        _pointerPressedInTimeline = false;
        _topLevel = TopLevel.GetTopLevel(this);
        _topLevel?.AddHandler(PointerReleasedEvent, OnTopLevelPointerReleased, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        if (_subscribedSource is null && ItemsSource is INotifyCollectionChanged incc)
        {
            RebuildVisibleWindow(ItemsSource);
            _subscribedSource = incc;
            _subscribedSource.CollectionChanged += OnSourceCollectionChanged;
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _isAttached = false;
        _pointerPressedInTimeline = false;
        UnsubscribeSource();
        _topLevel?.RemoveHandler(PointerReleasedEvent, OnTopLevelPointerReleased);
        _topLevel = null;
    }

    private void OnTimelineScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_timelineScroller is null || _adjustingScroll) return;
        var extentY = _timelineScroller.Extent.Height;
        var viewportY = _timelineScroller.Viewport.Height;
        if (extentY <= viewportY + 1)
        {
            if (!IsPinnedToBottom) IsPinnedToBottom = true;
            return;
        }

        var distanceFromBottom = extentY - viewportY - _timelineScroller.Offset.Y;
        var maxLayoutClampDrop = Math.Max(0.0, e.ViewportDelta.Y) + Math.Max(0.0, -e.ExtentDelta.Y);

        if (e.OffsetDelta.Y < -(maxLayoutClampDrop + 1.0) && distanceFromBottom > 1.0)
        {
            if (IsPinnedToBottom) IsPinnedToBottom = false;
            return;
        }

        if (!IsPinnedToBottom && e.OffsetDelta.Y > 0.5 && distanceFromBottom <= BottomPinThreshold)
        {
            IsPinnedToBottom = true;
            return;
        }

        if (Math.Abs(e.ExtentDelta.Y) > 0.5 || Math.Abs(e.ViewportDelta.Y) > 0.5)
        {
            if (IsPinnedToBottom && !_pointerPressedInTimeline && distanceFromBottom > 0.5)
            {
                _adjustingScroll = true;
                try { _timelineScroller.ScrollToEnd(); }
                finally { _adjustingScroll = false; }
            }
            return;
        }

        if (Math.Abs(e.OffsetDelta.Y) > 0.5)
        {
            var nextPinned = distanceFromBottom <= BottomPinThreshold;
            if (IsPinnedToBottom != nextPinned) IsPinnedToBottom = nextPinned;
        }
    }

    public void QueueScrollToBottom(bool force)
    {
        if (!force && _pointerPressedInTimeline) return;
        if (force) _forceScrollQueued = true;
        if (_scrollQueued) return;
        _scrollQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            var forced = _forceScrollQueued;
            _scrollQueued = false;
            _forceScrollQueued = false;
            if (_timelineScroller is null) return;
            if (!forced && (!IsPinnedToBottom || _pointerPressedInTimeline)) return;
            if (forced && !IsPinnedToBottom) IsPinnedToBottom = true;
            var extentY = _timelineScroller.Extent.Height;
            var viewportY = _timelineScroller.Viewport.Height;
            var distanceFromBottom = extentY - viewportY - _timelineScroller.Offset.Y;
            if (extentY > viewportY + 0.5 && distanceFromBottom > 0.5)
            {
                _adjustingScroll = true;
                try { _timelineScroller.ScrollToEnd(); }
                finally { _adjustingScroll = false; }
            }
        }, DispatcherPriority.Background);
    }
}
