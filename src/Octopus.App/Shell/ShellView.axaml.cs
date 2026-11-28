using Avalonia;
using Avalonia.Controls;
using Octopus.App.Explorer.Subagent;
using Octopus.App.Launcher;
using Octopus.App.Settings;
using Octopus.App.Sidebar;
using Octopus.App.Workspace;
using TKCode.Arc;

namespace Octopus.App.Shell;

public partial class ShellView : UserControl
{
    private ShellViewModel? _model;
    private SettingsView? _settings;
    private readonly PanelSlide _left;
    private readonly PanelSlide _right;
    /// <summary>What the columns are heading for (the model's state as the view last applied it).</summary>
    private bool _leftCollapsed;
    private bool _rightOpen;

    public ShellView()
    {
        InitializeComponent();
        _left = new PanelSlide(this, 0);
        _right = new PanelSlide(this, 0);
        _left.Frame += OnLeftFrame;
        _left.Arrived += OnLeftArrived;
        _right.Frame += OnRightFrame;
        _right.Arrived += OnRightArrived;
        AddHandler(LauncherRequest.RequestedEvent, OnLauncherRequested);
        AddHandler(DeviceSwitcherRequest.RequestedEvent, OnDeviceSwitcherRequested);
        // A "+" in a tab strip names its group for the next new tab; the choice ends with the menu.
        LauncherPopover.Closed += (_, _) => _model?.Workspace.SetNewTabGroup(null);
        CollapsedLead.SizeChanged += (_, _) => UpdateInsets();
        Toolbar.SizeChanged += (_, _) => UpdateInsets();
        TopRight.SizeChanged += (_, _) => UpdateInsets();
        RightPanel.FileOpenRequested += (_, path) => _model?.OpenFileFromPanel(path);
        RightPanel.DiffRequested += (_, request) => _model?.OpenDiffFromPanel(request);
        UpdateInsets();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_model is not null)
        {
            _model.SettingsRequested -= OnSettingsRequested;
            _model.PluginPanelOpenRequested -= OnPluginPanelOpenRequested;
            _model.SubagentOpenRequested -= OnSubagentOpenRequested;
            _model.Launcher.CloseRequested -= OnLauncherCloseRequested;
            _model.DeviceSwitcher.CloseRequested -= OnDeviceSwitcherCloseRequested;
            _model.Account.MenuRequested -= OnAccountMenuRequested;
            _model.Account.MenuCloseRequested -= OnAccountMenuCloseRequested;
            _model.PropertyChanged -= OnModelPropertyChanged;
            _model.Workspace.PropertyChanged -= OnWorkspacePropertyChanged;
        }
        _model = DataContext as ShellViewModel;
        if (_model is not null)
        {
            _model.SettingsRequested += OnSettingsRequested;
            _model.PluginPanelOpenRequested += OnPluginPanelOpenRequested;
            _model.SubagentOpenRequested += OnSubagentOpenRequested;
            _model.Launcher.CloseRequested += OnLauncherCloseRequested;
            _model.DeviceSwitcher.CloseRequested += OnDeviceSwitcherCloseRequested;
            _model.Account.MenuRequested += OnAccountMenuRequested;
            _model.Account.MenuCloseRequested += OnAccountMenuCloseRequested;
            _model.PropertyChanged += OnModelPropertyChanged;
            _model.Workspace.PropertyChanged += OnWorkspacePropertyChanged;
            // The saved state is shown as it is, without a slide.
            _leftCollapsed = _model.IsSidebarCollapsed;
            _rightOpen = _model.IsRightPanelOpen;
            _left.Jump(_model.LeftColumnWidth.Value);
            _right.Jump(_model.RightColumnWidth.Value);
            ApplyProject();
        }
        UpdateInsets();
    }

    private void OnPluginPanelOpenRequested(object? sender, string panelId) => RightPanel.Model.ShowPluginPanel(panelId);

    private void OnSubagentOpenRequested(object? sender, OpenSubagentPanelRequested request) => RightPanel.Model.ShowSubagent(request);

    private void OnWorkspacePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(WorkspaceViewModel.ShowDockLayout)
            or nameof(WorkspaceViewModel.IsGroupRoomActive)
            or nameof(WorkspaceViewModel.IsBotMode)
            or nameof(WorkspaceViewModel.HasProject))
        {
            UpdateInsets();
        }
    }

    private void OnModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ShellViewModel.IsSidebarCollapsed) or nameof(ShellViewModel.LeftColumnWidth))
        {
            SyncLeft();
        }
        if (e.PropertyName is nameof(ShellViewModel.IsRightPanelOpen) or nameof(ShellViewModel.RightColumnWidth))
        {
            SyncRight();
        }
        if (e.PropertyName is nameof(ShellViewModel.IsBotMode) or nameof(ShellViewModel.IsBotGroupActive))
        {
            SyncRightPanelActive();
            UpdateInsets();
        }
        if (e.PropertyName == nameof(ShellViewModel.LeftInset))
        {
            UpdateInsets();
        }
        if (e.PropertyName is nameof(ShellViewModel.CurrentProjectPath) or nameof(ShellViewModel.CurrentProjectRootPath) or nameof(ShellViewModel.CurrentWorkspaceBranch)
            or nameof(ShellViewModel.CurrentProjectName) or nameof(ShellViewModel.CurrentProjectSshHost) or nameof(ShellViewModel.CurrentProjectRemoteHost))
        {
            ApplyProject();
        }
    }

    // ---- Side panels: slide in and out -------------------------------------------------------------------------------
    //
    // The columns animate (PanelSlide). What must not animate with them is the content:
    //  - A side panel keeps the width it has when open and is clipped by its column (a drawer sliding in), so its tree or
    //    list is laid out once instead of on every frame.
    //  - The workspace keeps the width it has with the panel closed while the column beside it moves, and the clipping
    //    area cuts it off. The terminals inside get their final size once, when the slide has arrived: the terminal control
    //    resizes its PTY on every size change (there is no debounce upstream), and a shell would redraw 25 times a slide.

    /// <summary>The model's sidebar state changed (or its width): slide when the state flipped, set the width otherwise.</summary>
    private void SyncLeft()
    {
        var collapsed = _model!.IsSidebarCollapsed;
        var target = _model.LeftColumnWidth.Value;
        if (collapsed != _leftCollapsed)
        {
            _leftCollapsed = collapsed;
            BeginLeft();
            _left.Slide(target);
        }
        else if (_left.IsSliding)
        {
            _left.Slide(target);
        }
        else
        {
            // A dragged width, set directly: dragging the splitter replaced the column's width, which breaks a binding.
            _left.Jump(target);
        }
    }

    private void SyncRight()
    {
        var open = _model!.IsRightPanelOpen;
        var target = _model.RightColumnWidth.Value;
        if (open != _rightOpen)
        {
            _rightOpen = open;
            BeginRight();
            _right.Slide(target);
        }
        else if (_right.IsSliding)
        {
            _right.Slide(target);
        }
        else
        {
            _right.Jump(target);
        }
    }

    private void BeginLeft()
    {
        var wasSliding = _left.IsSliding;
        FreezeWorkspace(leftMoves: true, rightMoves: _right.IsSliding);
        if (wasSliding)
        {
            return;
        }
        // The area keeps its open width, pinned to the clip's right edge: the sidebar slides off to the left.
        LeftArea.Width = _model!.RailWidth + _model.PanelWidth;
        LeftArea.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right;
        LeftClip.IsVisible = true;
        LeftSplitter.IsVisible = false;
        // Keep CollapsedLead in layout while sliding so its measured width drives UpdateLeftInset(),
        // then OnLeftArrived hides it (IsVisible = false) when expanded or reveals it when collapsed.
        CollapsedLead.IsVisible = true;
        CollapsedLead.Opacity = 0;
        CollapsedLead.IsHitTestVisible = false;
    }

    private void OnLeftFrame(double width)
    {
        Main.ColumnDefinitions[0].Width = new GridLength(width);
        UpdateLeftInset();
    }

    private void OnLeftArrived()
    {
        LeftArea.Width = double.NaN;
        LeftArea.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
        var visible = !_leftCollapsed;
        LeftClip.IsVisible = visible;
        LeftSplitter.IsVisible = visible;
        CollapsedLead.IsVisible = !visible;
        CollapsedLead.Opacity = visible ? 0 : 1;
        CollapsedLead.IsHitTestVisible = !visible;
        ThawWorkspace();
        UpdateInsets();
    }

    private void BeginRight()
    {
        var wasSliding = _right.IsSliding;
        FreezeWorkspace(leftMoves: _left.IsSliding, rightMoves: true);
        if (wasSliding)
        {
            return;
        }
        // The panel keeps the open width, pinned to the clip's right edge: it slides in from the window's edge.
        RightPanelHost.Width = _model!.RightPanelWidth;
        RightPanelHost.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right;
        RightPanelHost.IsVisible = true;
        SyncRightPanelActive();
        RightSplitter.IsVisible = false;
        var column = Main.ColumnDefinitions[4];
        column.MinWidth = 0;
        column.MaxWidth = double.PositiveInfinity;
        // The split button follows the panel's edge only once the slide has arrived.
        Toolbar.Opacity = 0;
        Toolbar.IsHitTestVisible = false;
    }

    private void OnRightFrame(double width) => Main.ColumnDefinitions[4].Width = new GridLength(width);

    private void OnRightArrived()
    {
        RightPanelHost.Width = double.NaN;
        RightPanelHost.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
        var open = _rightOpen;
        var column = Main.ColumnDefinitions[4];
        RightPanelHost.IsVisible = open;
        SyncRightPanelActive();
        RightSplitter.IsVisible = open;
        // The limits apply only while it is open: a closed panel is zero wide.
        column.MinWidth = open ? ShellViewModel.MinRightPanelWidth : 0;
        column.MaxWidth = open ? ShellViewModel.MaxRightPanelWidth : double.PositiveInfinity;
        Toolbar.Opacity = 1;
        Toolbar.IsHitTestVisible = true;
        ThawWorkspace();
        UpdateInsets();
    }

    private void SyncRightPanelActive()
    {
        var open = _rightOpen || _right.IsSliding;
        RightPanel.IsVisible = open && !(_model?.IsBotMode ?? false);
    }

    /// <summary>
    /// Pins the workspace to the width it has while the moving panels are out of the way, so it keeps that layout all
    /// slide long. Read from the columns as they are now: nothing of this change has been laid out yet.
    /// </summary>
    private void FreezeWorkspace(bool leftMoves, bool rightMoves)
    {
        var columns = Main.ColumnDefinitions;
        var left = leftMoves ? 0 : columns[0].ActualWidth + columns[1].ActualWidth;
        var right = rightMoves ? 0 : columns[3].ActualWidth + columns[4].ActualWidth;
        var width = Main.Bounds.Width - left - right;
        if (width <= 0)
        {
            return;
        }
        WorkspaceHost.Width = width;
        WorkspaceHost.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
    }

    private void ThawWorkspace()
    {
        if (_left.IsSliding || _right.IsSliding)
        {
            return;
        }
        WorkspaceHost.Width = double.NaN;
        WorkspaceHost.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
    }

    /// <summary>The first tab strip leaves room for the collapsed lead; while the sidebar slides, for what is not yet covered.</summary>
    private void UpdateLeftInset()
    {
        var lead = CollapsedLead.Bounds.Width;
        if (lead <= 0 && CollapsedLead.IsVisible)
        {
            CollapsedLead.Measure(Size.Infinity);
            lead = CollapsedLead.DesiredSize.Width;
        }
        // The strip must not start inside the lead's room (the system's window buttons are there): when the workspace's
        // left edge is nearer to the window's edge than the lead is wide, the strip gives way by the difference, so the
        // tabs stand still while the last part of the slide runs.
        WorkspaceHost.LeftInset = _left.IsSliding
            ? Math.Max(0, lead - Main.ColumnDefinitions[0].Width.Value)
            : _leftCollapsed ? lead : 0;
    }

    /// <summary>The first tab strip leaves room for the collapsed lead, the last one for the toolbar.</summary>
    private void UpdateInsets()
    {
        UpdateLeftInset();
        WorkspaceHost.HasRightChromeOverlay = !_rightOpen;
        if (!_right.IsSliding)
        {
            // Panel closed: the toolbar sits left of the corner switch. Panel open: the switch is over the panel's own top row.
            var open = _rightOpen;
            Toolbar.Margin = new Thickness(0, 0, open ? 6 : TopRight.Bounds.Width + 6, 0);
            WorkspaceHost.RightInset = Toolbar.IsVisible ? Toolbar.Bounds.Width + Toolbar.Margin.Right : 0;
        }
        // The panel's top row stops where the corner switch (with the caption buttons, where there are any) begins.
        var trailing = TopRight.Bounds.Width + 6;
        RightPanel.TrailingInset = trailing;
        BotRightPanel.TrailingInset = trailing;
        BotGroupRightPanel.TrailingInset = trailing;
    }

    /// <summary>
    /// The right panel follows the current project. Set from here rather than bound: the panel is its own data context.
    /// The name goes first, so the panel never shows the new folder under the old name.
    /// </summary>
    private void ApplyProject() =>
        RightPanel.SetProject(
            _model?.CurrentProjectPath,
            _model?.CurrentProjectName,
            _model?.CurrentProjectSshHost,
            _model?.CurrentProjectRemoteHost,
            _model?.CurrentProjectRootPath,
            _model?.CurrentWorkspaceBranch);

    private void OnRightSplitterDragCompleted(object? sender, Avalonia.Input.VectorEventArgs e)
    {
        if (_model is { IsRightPanelOpen: true })
        {
            var width = Main.ColumnDefinitions[4].ActualWidth;
            if (width > 0)
            {
                _model.CommitRightPanelWidth(width);
            }
            UpdateInsets();
        }
    }

    private void OnLauncherRequested(object? sender, LauncherRequestedEventArgs e)
    {
        if (_model is null)
        {
            return;
        }
        if (_model.IsBotMode)
        {
            _model.CreateChatForCurrentBot();
            e.Handled = true;
            return;
        }
        _model.Launcher.SetTargetWorkspace(e.WorkspaceId, _model.Panel.IsGitProject);
        _model.Launcher.Refresh();
        // From the right half of the window the menu opens leftwards, so it stays inside the window.
        var onRight = e.Anchor.TranslatePoint(default, this) is { } point && point.X > Bounds.Width / 2;
        LauncherPopover.Alignment = onRight ? PopoverAlignment.End : PopoverAlignment.Start;
        LauncherMenuView.PanelOnLeft = onRight;
        PlaceLauncherVertically(e.Anchor);
        LauncherPopover.ShowAt(e.Anchor);
        e.Handled = true;
    }

    /// <summary>Padding of the popover surface (16 on each side), its gap to the anchor and a margin to the window edge.</summary>
    private const double LauncherChrome = 48;

    /// <summary>
    /// Picks the side for the menu at its expanded height, not its current one. Otherwise the popup fits below
    /// when it opens, stops fitting once an agent's panel appears, and Arc flips it above the anchor under the pointer.
    /// </summary>
    private void PlaceLauncherVertically(Control anchor)
    {
        var top = anchor.TranslatePoint(default, this)?.Y ?? 0;
        var above = top;
        var below = Bounds.Height - top - anchor.Bounds.Height;
        var upward = below < LauncherMenu.ExpandedPanelHeight + LauncherChrome && above > below;
        LauncherPopover.Placement = upward ? PopoverPlacement.Top : PopoverPlacement.Bottom;
        LauncherMenuView.OpensUpward = upward;
        LauncherMenuView.PanelMaxHeight = Math.Max(160, (upward ? above : below) - LauncherChrome);
    }

    private void OnLauncherCloseRequested(object? sender, EventArgs e) => LauncherPopover.Close();

    private void OnDeviceSwitcherRequested(object? sender, DeviceSwitcherRequestedEventArgs e)
    {
        if (_model is null)
        {
            return;
        }
        _model.DeviceSwitcher.Rebuild();
        DevicePopover.Placement = e.Anchor.Name == "DeviceEchoButton" ? PopoverPlacement.Bottom : PopoverPlacement.Right;
        DevicePopover.Alignment = PopoverAlignment.Start;
        DevicePopover.ShowAt(e.Anchor);
        e.Handled = true;
    }

    private void OnDeviceSwitcherCloseRequested(object? sender, EventArgs e) => DevicePopover.Close();

    private void OnAccountMenuRequested(object? sender, EventArgs e) => AccountPopover.ShowAt(AccountCapsuleButton);

    private void OnAccountMenuCloseRequested(object? sender, EventArgs e) => AccountPopover.Close();

    private void OnSplitterDragCompleted(object? sender, Avalonia.Input.VectorEventArgs e)
    {
        if (_model is not null && _model.IsSidebarVisible)
        {
            _model.CommitPanelWidth(LeftArea.Bounds.Width - _model.RailWidth);
        }
    }

    private void OnSettingsRequested(object? sender, string? section)
    {
        if (_settings is not null)
        {
            return;
        }
        var view = _settings = new SettingsView { InitialSection = section };
        _model?.StarPrompt.SetSettingsOpen(true);
        _model?.CoWorkPrompt.SetSettingsOpen(true);
        view.CloseRequested += (_, _) =>
        {
            Overlay.Children.Remove(view);
            _settings = null;
            _model?.StarPrompt.SetSettingsOpen(false);
            _model?.CoWorkPrompt.SetSettingsOpen(false);
            _model?.Workspace.FocusActive();
        };
        Overlay.Children.Add(view);
    }
}
