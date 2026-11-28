using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using ArcPage = TKCode.Arc.Mobile.Page;

namespace Octopus.Mobile.Common;

/// <summary>
/// Scheme C anchored top-right popover menu plus the Branches and Sessions sheets, shared by
/// <c>ConversationPage</c> and <c>TerminalPage</c>. Heavy hidden sheets and the popover menu are detached at
/// construction and lazily mounted on first open so entering or switching sessions pays zero overlay visual cost.
/// </summary>
public partial class SessionWorkspaceOverlay : UserControl
{
    private const double TopBarOffset = 54;
    private ArcPage? _page;
    private SessionWorkspaceViewModel? _vm;
    private bool _popoverMounted;
    private bool _branchesMounted;
    private bool _sessionsMounted;

    public SessionWorkspaceOverlay()
    {
        InitializeComponent();
        // Detach hidden overlay subtrees (preserving XAML NameScope for FindControl/tests) until first opened.
        OverlayStagingHost.Children.Clear();
    }

    public bool IsPopoverOpen => _popoverMounted && PopoverOverlay.IsVisible;
    public bool IsBranchesOpen => _branchesMounted && BranchesSheet.IsOpen;
    public bool IsSessionsOpen => _sessionsMounted && SessionsSheet.IsOpen;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        BindViewModel(DataContext as SessionWorkspaceViewModel);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _page = this.FindAncestorOfType<ArcPage>();
        if (_page is not null)
        {
            _page.PropertyChanged += OnPagePropertyChanged;
            UpdatePopoverOffset();
        }
        BindViewModel(DataContext as SessionWorkspaceViewModel);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _page?.PropertyChanged -= OnPagePropertyChanged;
        _page = null;
        BindViewModel(null);
    }

    private void BindViewModel(SessionWorkspaceViewModel? next)
    {
        if (ReferenceEquals(_vm, next)) return;
        _vm?.PropertyChanged -= OnViewModelPropertyChanged;
        _vm = next;
        if (_vm is not null)
        {
            _vm.PropertyChanged += OnViewModelPropertyChanged;
            SyncLazyMounts();
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(SessionWorkspaceViewModel.IsPopoverOpen):
            case nameof(SessionWorkspaceViewModel.IsBranchesSheetOpen):
            case nameof(SessionWorkspaceViewModel.IsSessionsSheetOpen):
                SyncLazyMounts();
                break;
        }
    }

    private void SyncLazyMounts()
    {
        if (_vm is null) return;
        if (!_popoverMounted && _vm.IsPopoverOpen)
        {
            _popoverMounted = true;
            ActiveOverlayHost.Children.Add(PopoverOverlay);
            UpdatePopoverOffset();
        }
        if (!_branchesMounted && _vm.IsBranchesSheetOpen)
        {
            _branchesMounted = true;
            ActiveOverlayHost.Children.Add(BranchesSheet);
        }
        if (!_sessionsMounted && _vm.IsSessionsSheetOpen)
        {
            _sessionsMounted = true;
            ActiveOverlayHost.Children.Add(SessionsSheet);
        }
    }

    private void OnPagePropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == ArcPage.SafeAreaProperty) UpdatePopoverOffset();
    }

    private void UpdatePopoverOffset()
    {
        var topInset = _page?.SafeArea.Top ?? 0;
        PopoverHost.Padding = new Thickness(0, topInset + TopBarOffset, 10, 0);
    }
}
