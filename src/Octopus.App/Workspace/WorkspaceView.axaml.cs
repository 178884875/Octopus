using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Octopus.App.Appearance;
using TKCode.Arc;

namespace Octopus.App.Workspace;

public partial class WorkspaceView : UserControl
{
    public static readonly StyledProperty<double> LeftInsetProperty =
        AvaloniaProperty.Register<WorkspaceView, double>(nameof(LeftInset));

    public static readonly StyledProperty<double> RightInsetProperty =
        AvaloniaProperty.Register<WorkspaceView, double>(nameof(RightInset));

    public static readonly StyledProperty<bool> HasRightChromeOverlayProperty =
        AvaloniaProperty.Register<WorkspaceView, bool>(nameof(HasRightChromeOverlay));

    private const double StripSide = 4;
    /// <summary>Space between the last tab and the "+", and between the "+" and whatever follows it.</summary>
    private const double AddGap = 2;

    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Grid, StripAddButton> _addButtons = [];
    private WorkspaceViewModel? _model;

    /// <summary>
    /// The group views and their strip rows as the last walk of the tree found them, with where each group was then
    /// (<see cref="ApplyStrips"/>). Row and origin are null when the group had none yet.
    /// </summary>
    private readonly List<(Control Group, Grid? Row, Rect Bounds, Point? Origin)> _found = [];

    /// <summary>The view's own bounds at that walk.</summary>
    private Rect _foundIn;

    static WorkspaceView()
    {
        // Class handlers belong here: in the instance constructor every new view would add another pair.
        LeftInsetProperty.Changed.AddClassHandler<WorkspaceView>((view, _) =>
        {
            view.UpdateNonDockChrome();
            view.ApplyStrips();
        });
        RightInsetProperty.Changed.AddClassHandler<WorkspaceView>((view, _) => view.ApplyStrips());
        HasRightChromeOverlayProperty.Changed.AddClassHandler<WorkspaceView>((view, _) => view.UpdateNonDockChrome());
    }

    public WorkspaceView()
    {
        InitializeComponent();
        // Arc's internal DockTab already trims its title when the tab has a finite width.
        if (Type.GetType("TKCode.Arc.DockTab, TKCode.Arc.Dock") is { } tabType)
        {
            Styles.Add(new Style(selector => selector.OfType(tabType))
            {
                Setters = { new Setter(MaxWidthProperty, new DynamicResourceExtension("OctopusTabMaxWidth")) },
            });
        }
        LayoutUpdated += (_, _) => ApplyStrips();
        AddHandler(PointerPressedEvent, OnStripPressedTunnel, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    /// <summary>
    /// The dock library drags the whole group when a press lands on the empty part of a tab strip, which is
    /// surprising next to a window title bar. Its drag gesture refuses to start while the layout is locked, and
    /// the press is dispatched in one go, so the layout is locked just for this press (tunnel runs before the
    /// gesture's bubble handler) and unlocked right after. Pressing a tab, its close button or the "+" is untouched.
    /// </summary>
    private void OnStripPressedTunnel(object? sender, Avalonia.Input.PointerPressedEventArgs e)
    {
        if (CurrentLayoutOrNull() is not { IsLocked: false } layout || e.Source is not Visual source)
        {
            return;
        }
        var onStrip = false;
        for (var v = source; v is not null && !ReferenceEquals(v, this); v = v.GetVisualParent())
        {
            var name = v.GetType().Name;
            if (v is Avalonia.Controls.Button || name == "DockTab" || v is StripAddButton)
            {
                return;
            }
            onStrip |= name == "DockTabStrip";
        }
        if (!onStrip)
        {
            return;
        }
        layout.IsLocked = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(() => layout.IsLocked = false, Avalonia.Threading.DispatcherPriority.Input);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _model?.PropertyChanged -= OnModelPropertyChanged;
        _model = DataContext as WorkspaceViewModel;
        _model?.PropertyChanged += OnModelPropertyChanged;
        UpdateNonDockChrome();
        ApplyStrips();
    }

    private void OnModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(WorkspaceViewModel.ShowDockLayout)
            or nameof(WorkspaceViewModel.IsGroupRoomActive)
            or nameof(WorkspaceViewModel.IsBotMode)
            or nameof(WorkspaceViewModel.HasProject))
        {
            UpdateNonDockChrome();
            ApplyStrips();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        // Not kept alive by this view; found again on the next layout pass.
        _found.Clear();
    }

    private DockLayout? CurrentLayoutOrNull() => (DataContext as WorkspaceViewModel)?.CurrentLayout as DockLayout;

    /// <summary>Room the tab strip of the group at the top left keeps free (the collapsed sidebar's lead).</summary>
    public double LeftInset { get => GetValue(LeftInsetProperty); set => SetValue(LeftInsetProperty, value); }

    /// <summary>Room the tab strip of the group at the top right keeps free (the split button).</summary>
    public double RightInset { get => GetValue(RightInsetProperty); set => SetValue(RightInsetProperty, value); }

    /// <summary>True while the shell's TopRight controls float over the workspace's top-right corner (right panel closed).</summary>
    public bool HasRightChromeOverlay { get => GetValue(HasRightChromeOverlayProperty); set => SetValue(HasRightChromeOverlayProperty, value); }

    /// <summary>
    /// Reserves top chrome clearance above non-dock workspace views (such as <c>BotGroupRoomView</c> and empty states)
    /// so the shell's floating <c>CollapsedLead</c> and <c>TopRight</c> controls never overlap their headers.
    /// </summary>
    private void UpdateNonDockChrome()
    {
        if (NonDockTopChrome is null)
        {
            return;
        }
        var isGroupRoom = _model?.IsGroupRoomActive == true;
        NonDockTopChrome.IsVisible = isGroupRoom || LeftInset > 0.5 || HasRightChromeOverlay;
        NonDockTopChrome.Classes.Set("tinted", isGroupRoom);
    }

    /// <summary>
    /// The dock layout has no slot for content in its tab strips (TKCode.Arc.Dock 1.1.0-preview.4: no trailing-content
    /// property, no replaceable tab strip template, the group view is internal), so this view reaches into the template
    /// of every group's strip row by its part names:
    /// <list type="bullet">
    /// <item>The strips that touch the top-left and top-right corners of the workspace get a margin for the overlays of the shell.</item>
    /// <item>Every strip gets a "+" in its row, right after the last tab (or at the end of the visible tab area when the tabs
    /// overflow), and the tab strip's own right margin keeps that room free so the "+" never covers a tab, the overflow
    /// chevron or the "..." button.</item>
    /// </list>
    /// Every value is only written when it changed, so the layout pass this triggers settles after one round.
    /// This runs after every layout pass of the window (a working agent's tab icon alone causes about ten a second), so
    /// the tree is only walked again when the groups found last time may no longer be all of them.
    /// </summary>
    private void ApplyStrips()
    {
        if (DataContext is WorkspaceViewModel { ShowDockLayout: false })
        {
            if (_found.Count > 0) _found.Clear();
            return;
        }
        if (!FoundGroupsHold())
        {
            FindGroups();
        }
        foreach (var (group, foundRow, _, foundOrigin) in _found)
        {
            if (foundRow is not { } row || foundOrigin is not { } origin)
            {
                continue;
            }
            var atTop = origin.Y < 1.5;
            var left = atTop && origin.X < 1.5 ? LeftInset : 0;
            var right = atTop && origin.X + group.Bounds.Width > Bounds.Width - 1.5 ? RightInset : 0;
            var margin = new Thickness(StripSide + left, 0, StripSide + right, 0);
            if (row.Margin != margin)
            {
                row.Margin = margin;
            }
            PlaceAddButton(group, row);
        }
    }

    /// <summary>
    /// True while the walk's result still stands: every group found then is still in the tree with its strip row, in the
    /// same place and size, and the view kept its own bounds. The groups tile the dock, so a group that is added takes room
    /// from one of these (or the view resized), a closed group leaves the tree and a new layout replaces them all; any of
    /// that makes this false. With no group found yet it is false, so an empty workspace keeps looking.
    /// </summary>
    private bool FoundGroupsHold()
    {
        if (_found.Count == 0 || Bounds != _foundIn)
        {
            return false;
        }
        foreach (var (group, row, bounds, origin) in _found)
        {
            if (row is null || !row.IsAttachedToVisualTree() || !group.IsAttachedToVisualTree() || group.Bounds != bounds
                || group.TranslatePoint(default, this) != origin)
            {
                return false;
            }
        }
        return true;
    }

    private void FindGroups()
    {
        _found.Clear();
        foreach (var group in GroupViews(this))
        {
            _found.Add((group, FindStripRow(group), group.Bounds, group.TranslatePoint(default, this)));
        }
        _foundIn = Bounds;
    }

    private void PlaceAddButton(Control group, Grid row)
    {
        var strip = row.Children.FirstOrDefault(c => c.Name == "PART_Strip");
        if (strip is null)
        {
            return;
        }
        if (!_addButtons.TryGetValue(row, out var button))
        {
            button = new StripAddButton
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                ActivateGroup = () => (DataContext as WorkspaceViewModel)?.SetNewTabGroup(GroupOf(group)),
            };
            Grid.SetColumn(button, 0);
            row.Children.Add(button);
            _addButtons.Add(row, button);
        }
        // The button's own width for the active layout style, read once while it still has no margin (or refreshed when the
        // layout style changes its button size).
        var expectedButtonSize = ThemeService.CurrentMetrics.IconButtonSize;
        if (button.Tag is not (double width, double cachedSize) || cachedSize != expectedButtonSize)
        {
            if (button.DesiredSize.Width <= 0)
            {
                // Not measured yet: the next layout pass comes right after this child was added.
                return;
            }
            width = expectedButtonSize;
            button.Tag = (width, expectedButtonSize);
        }
        var reserve = width + AddGap;
        if (strip.Margin.Right != reserve)
        {
            strip.Margin = new Thickness(0, 0, reserve, 0);
        }
        var lastRight = 0.0;
        foreach (var child in strip.GetVisualChildren())
        {
            if (child is Control tab && tab.GetType().Name == "DockTab")
            {
                lastRight = Math.Max(lastRight, tab.Bounds.Right);
            }
        }
        // Follows the last tab; at the end of the visible tab area when the tabs do not fit (the strip clips them there).
        var x = strip.Bounds.X + Math.Min(lastRight, strip.Bounds.Width) + AddGap;
        var placed = new Thickness(Math.Round(x), 0, 0, 0);
        if (button.Margin != placed)
        {
            button.Margin = placed;
        }
    }

    /// <summary>The group a group view shows: the group of the pane in its content.</summary>
    private static DockGroup? GroupOf(Control groupView)
    {
        var content = groupView.GetVisualDescendants().OfType<Decorator>().FirstOrDefault(d => d.Name == "PART_Content");
        var pane = content?.Child as DockPane ?? content?.GetVisualDescendants().OfType<DockPane>().FirstOrDefault();
        return pane?.Group;
    }

    /// <summary>The group views in the tree; their content (the terminals) is not searched.</summary>
    private static IEnumerable<Control> GroupViews(Visual root)
    {
        foreach (var child in root.GetVisualChildren())
        {
            if (child is Control { } control && control.GetType().Name == "DockGroupView")
            {
                yield return control;
            }
            else
            {
                foreach (var found in GroupViews(child))
                {
                    yield return found;
                }
            }
        }
    }

    private static Grid? FindStripRow(Visual groupView)
    {
        foreach (var child in groupView.GetVisualChildren())
        {
            if (child is Grid { Name: "PART_StripRow" } row)
            {
                return row;
            }
            if (child is Decorator { Name: "PART_Content" })
            {
                continue;
            }
            if (FindStripRow(child) is { } found)
            {
                return found;
            }
        }
        return null;
    }
}
