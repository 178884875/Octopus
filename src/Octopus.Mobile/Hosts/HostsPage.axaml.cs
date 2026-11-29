using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Octopus.Mobile.Shell;
using TKCode.Arc.Motion;
using Page = TKCode.Arc.Mobile.Page;

namespace Octopus.Mobile.Hosts;

/// <summary>Root dashboard page: Activity inbox, Bots, Computers, and Me tabs with lazy single-tab visual mounting and directional slide motion.</summary>
public partial class HostsPage : Page, IClosablePage
{
    /// <summary>How often the list is read again while the page is showing: a computer that came online shows up by itself.</summary>
    private static readonly TimeSpan Refresh = TimeSpan.FromSeconds(10);
    private static readonly SpringSpec TabSlideSpring = SpringSpec.FromVisual(0.28, 0.0);
    private static readonly TimeSpan TabFadeDuration = TimeSpan.FromMilliseconds(180);
    private const double TabSlideDistance = 28.0;

    private readonly HostsViewModel _viewModel;
    private readonly DispatcherTimer _refresh;
    private readonly Control[] _tabViews;
    private readonly double[] _tabScrollOffsets = new double[4];
    private readonly TranslateTransform _tabSlideTransform = new();
    private readonly MotionValue<double> _tabSlideX;
    private readonly MotionValue<double> _tabOpacity;
    private int _lastTabIndex = -1;
    private bool _attached;

    public HostsPage(HostsViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        ActiveTabSlot.RenderTransform = _tabSlideTransform;
        _tabSlideX = new MotionValue<double>(ActiveTabSlot, 0.0, MotionVectors.Double);
        _tabSlideX.Changed += x => _tabSlideTransform.X = x;
        _tabOpacity = new MotionValue<double>(ActiveTabSlot, 1.0, MotionVectors.Double);
        _tabOpacity.Changed += opacity => ActiveTabSlot.Opacity = opacity;

        // Detach the 4 tab trees from TabsStagingHost (preserving XAML NameScope registration) and mount ONLY
        // the active tab into ActiveTabSlot so inactive tabs incur zero layout/render cost on background resume.
        _tabViews = [ActivityTabContent, BotsTabHost, HostsTabContent, AccountTabContent];
        TabsStagingHost.Children.Clear();
        DataContext = viewModel;
        MountActiveTab(animate: false);
        viewModel.PropertyChanged += OnViewModelPropertyChanged;

        _refresh = new DispatcherTimer { Interval = Refresh };
        _refresh.Tick += (_, _) =>
        {
            if (!MobileHost.IsBackgrounded) _ = viewModel.RefreshAsync();
        };
    }

    /// <summary>Currently mounted root tab view inside <see cref="ActiveTabSlot"/>, exposed for lazy-mounting tests.</summary>
    internal Control? ActiveTabView => ActiveTabSlot.Content as Control;

    /// <summary>Current horizontal slide offset of <see cref="ActiveTabSlot"/>, exposed for tab transition tests.</summary>
    internal double ActiveTabSlideOffsetX => _tabSlideTransform.X;

    // Also when coming back to the dashboard from a host or terminal: what changed meanwhile is shown at once.
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        MobileHost.Backgrounded += OnBackgrounded;
        MobileHost.Foregrounded += OnForegrounded;
        if (!MobileHost.IsBackgrounded)
        {
            // Defer workspace refresh past back-navigation frame 1 so popping back to HostsPage stays smooth.
            Dispatcher.UIThread.Post(() =>
            {
                if (_attached && !MobileHost.IsBackgrounded) _ = _viewModel.RefreshAsync();
            }, DispatcherPriority.Background);
            _refresh.Start();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _attached = false;
        MobileHost.Backgrounded -= OnBackgrounded;
        MobileHost.Foregrounded -= OnForegrounded;
        _refresh.Stop();
    }

    /// <summary>Called when a Pop transition finishes revealing this root page: refreshes hosts without stalling the slide.</summary>
    internal void OnRevealed()
    {
        if (!_attached || !IsVisible || MobileHost.IsBackgrounded) return;
        _ = _viewModel.RefreshAsync();
        _refresh.Start();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != IsVisibleProperty || !_attached) return;
        if (IsVisible && !MobileHost.IsBackgrounded) _refresh.Start();
        else _refresh.Stop();
    }

    public void OnClosed()
    {
        _attached = false;
        MobileHost.Backgrounded -= OnBackgrounded;
        MobileHost.Foregrounded -= OnForegrounded;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _refresh.Stop();
        _tabSlideX.Stop();
        _tabOpacity.Stop();
        ActiveTabSlot.Content = null;
        _viewModel.Dispose();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(HostsViewModel.SelectedTab))
        {
            MountActiveTab(animate: true);
        }
    }

    private void MountActiveTab(bool animate)
    {
        var idx = Math.Clamp(_viewModel.SelectedTab, 0, _tabViews.Length - 1);
        var previousIndex = _lastTabIndex;
        var direction = previousIndex >= 0 && idx < previousIndex ? -1 : 1;
        if (previousIndex >= 0 && previousIndex < _tabScrollOffsets.Length && previousIndex != idx)
        {
            _tabScrollOffsets[previousIndex] = HomeFeedScroll.Offset.Y;
        }

        TabTitleSwap.Direction = direction;
        for (var i = 0; i < _tabViews.Length; i++)
        {
            _tabViews[i].IsVisible = i == idx;
        }
        var next = _tabViews[idx];
        var changed = !ReferenceEquals(ActiveTabSlot.Content, next);
        if (changed)
        {
            ActiveTabSlot.Content = next;
        }
        _lastTabIndex = idx;

        if (!animate || !changed || previousIndex < 0)
        {
            _tabSlideX.Jump(0.0);
            _tabOpacity.Jump(1.0);
            return;
        }

        HomeFeedScroll.Offset = new Vector(0, _tabScrollOffsets[idx]);

        var motionLevel = ArcMotion.GetEffectiveLevel(this);
        if (motionLevel == ArcMotionLevel.Off)
        {
            _tabSlideX.Jump(0.0);
            _tabOpacity.Jump(1.0);
        }
        else if (motionLevel == ArcMotionLevel.Reduced)
        {
            _tabSlideX.Jump(0.0);
            _tabOpacity.Jump(0.45);
            _ = _tabOpacity.AnimateTo(1.0, MotionSpec.Tween(TabFadeDuration, ArcEasings.Enter));
        }
        else
        {
            _tabSlideX.Jump(direction * TabSlideDistance);
            _ = _tabSlideX.AnimateTo(0.0, MotionSpec.Spring(TabSlideSpring));
            _tabOpacity.Jump(0.35);
            _ = _tabOpacity.AnimateTo(1.0, MotionSpec.Tween(TabFadeDuration, ArcEasings.Enter));
        }
    }

    private void OnBackgrounded() => Dispatcher.UIThread.Post(_refresh.Stop);

    private void OnForegrounded() => Dispatcher.UIThread.Post(() =>
    {
        if (!_attached || MobileHost.IsBackgrounded) return;
        _ = _viewModel.RefreshAsync();
        _refresh.Start();
    });
}
