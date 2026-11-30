using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.App.AgentGui;
using Octopus.App.Services;
using StreamMark.Avalonia.Extensions;

namespace Octopus.App.Bots.Groups;

public partial class BotGroupRoomView : UserControl
{
    private BotGroupRoomViewModel? _model;

    public BotGroupRoomView()
    {
        InitializeComponent();
        MarkdownServices.SetServices(this, MarkdownImageCacheService.TryCurrent?.DefaultServices ?? AgentMarkdownLinks.DefaultServices);
        ComposerInput.AddHandler(KeyDownEvent, OnComposerKeyDown, RoutingStrategies.Tunnel);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_model is not null)
        {
            _model.ScrollToBottomRequested -= OnScrollToBottomRequested;
            _model.FocusComposerRequested -= OnFocusComposerRequested;
        }
        _model = DataContext as BotGroupRoomViewModel;
        if (_model is not null)
        {
            _model.ScrollToBottomRequested += OnScrollToBottomRequested;
            _model.FocusComposerRequested += OnFocusComposerRequested;
        }
    }

    private ScrollViewer? FindTranscriptScrollViewer() =>
        TranscriptList.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();

    private void OnScrollToBottomRequested(object? sender, bool force)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (FindTranscriptScrollViewer() is not { } scroller)
            {
                return;
            }
            var remaining = scroller.Extent.Height - scroller.Viewport.Height - scroller.Offset.Y;
            if (force || remaining < 120)
            {
                scroller.ScrollToEnd();
            }
        }, DispatcherPriority.Background);
    }

    private void OnFocusComposerRequested(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            ComposerInput.Focus();
            ComposerInput.CaretIndex = ComposerInput.Text?.Length ?? 0;
        }, DispatcherPriority.Input);
    }

    private void OnComposerKeyDown(object? sender, KeyEventArgs e)
    {
        if (_model is null)
        {
            return;
        }
        if (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            if (e.KeyModifiers == KeyModifiers.None && _model.CanSend)
            {
                e.Handled = true;
                _ = _model.SendAsync();
            }
        }
        else if (e.Key == Key.Escape)
        {
            if (_model.IsReplyPickerOpen || _model.IsMentionPickerOpen || _model.IsPermissionPickerOpen || _model.IsImpactedFilesOpen)
            {
                _model.IsReplyPickerOpen = false;
                _model.IsMentionPickerOpen = false;
                _model.IsPermissionPickerOpen = false;
                _model.IsImpactedFilesOpen = false;
                e.Handled = true;
            }
        }
    }
}
