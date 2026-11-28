using Avalonia;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Octopus.Mobile.Shell;
using TKCode.Arc.Mobile;
using TKCode.Terminal.Core;

namespace Octopus.Mobile.Terminals;

/// <summary>
/// One session's terminal (design/ui/移动端布局方案.html, A ③ and "终端页"). The terminal is the same control the
/// desktop uses; what feeds it is the session on the host.
/// </summary>
/// <remarks>
/// While only looking the terminal keeps the host's size (it is a mirror, design/12-远程操作.md §4.4). Not done yet:
/// panning and zooming a terminal that is wider than the phone; what does not fit is cut off at the right.
/// </remarks>
public partial class TerminalPage : Page, ITerminalSurface, IClosablePage
{
    /// <summary>How often the screen is read for an agent's choices while the page is showing.</summary>
    private static readonly TimeSpan ReplyRefresh = TimeSpan.FromMilliseconds(700);
    private static readonly TimeSpan ReadyPollInterval = TimeSpan.FromMilliseconds(120);
    private static readonly TimeSpan ReadyMaxWait = TimeSpan.FromMilliseconds(1200);

    private readonly TerminalViewModel _viewModel;
    private readonly DispatcherTimer _replies;
    private DispatcherTimer? _readyPoll;
    private DateTime _startedAtUtc;
    private bool _attached;
    private bool _started;
    private bool _closed;

    public TerminalPage(TerminalViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
        _replies = new DispatcherTimer { Interval = ReplyRefresh };
        _replies.Tick += (_, _) =>
        {
            if (!MobileHost.IsBackgrounded) viewModel.RefreshQuickReplies();
        };
        // Before the terminal sees it: text typed while Ctrl is armed becomes a control character.
        AddHandler(TextInputEvent, OnTextTyped, RoutingStrategies.Tunnel);
        Terminal.IsMirror = viewModel.IsMirror;
        viewModel.Attach(this);
        // Defer PTY attach past frame 1 so NavigationStack.Push starts smoothly with the terminal skeleton visible.
        Dispatcher.UIThread.Post(StartTerminalIfOpen, DispatcherPriority.Loaded);
    }

    public void SendText(string text) => Terminal.SendText(text);

    public void SendKey(TerminalKey key, KeyMods mods) => Terminal.SendKey(key, mods);

    public string ReadScreenText() => Terminal.ReadScreenText();

    public string ReadTailText(int maxLines = 16) => Terminal.ReadVisibleTailText(maxLines);

    // What fits this phone, not what the terminal has: while only looking the two differ.
    public (int Columns, int Rows)? GridSize => Terminal.ViewGridSize ?? Terminal.GridSize;

    public void FocusTerminal() => Terminal.FocusTerminal();

    public Task<PickedImage?> PickImageAsync() => MobileHost.PickImage(Avalonia.Controls.TopLevel.GetTopLevel(this));

    /// <summary>The page left the stack: the connection to the session ends (the program on the host keeps running).</summary>
    public void OnClosed()
    {
        _closed = true;
        _attached = false;
        MobileHost.Backgrounded -= OnBackgrounded;
        MobileHost.Foregrounded -= OnForegrounded;
        _replies.Stop();
        StopReadyPoll();
        _viewModel.Dispose();
        if (_started) _ = Terminal.CloseAsync();
    }

    private void StartTerminalIfOpen()
    {
        if (_closed || _started) return;
        _started = true;
        _startedAtUtc = DateTime.UtcNow;
        Terminal.Start(_viewModel.Spec, _viewModel.Factory);
        if (Terminal.ReadVisibleTailText(4).Trim().Length > 0)
        {
            _viewModel.MarkTerminalReady();
            return;
        }
        _readyPoll = new DispatcherTimer { Interval = ReadyPollInterval };
        _readyPoll.Tick += OnReadyPollTick;
        _readyPoll.Start();
    }

    private void OnReadyPollTick(object? sender, EventArgs e)
    {
        if (_closed)
        {
            StopReadyPoll();
            return;
        }
        if (Terminal.ReadVisibleTailText(4).Trim().Length > 0 || DateTime.UtcNow - _startedAtUtc >= ReadyMaxWait)
        {
            StopReadyPoll();
            _viewModel.MarkTerminalReady();
        }
    }

    private void StopReadyPoll()
    {
        if (_readyPoll is null) return;
        _readyPoll.Stop();
        _readyPoll.Tick -= OnReadyPollTick;
        _readyPoll = null;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        MobileHost.Backgrounded += OnBackgrounded;
        MobileHost.Foregrounded += OnForegrounded;
        if (!MobileHost.IsBackgrounded) _replies.Start();
    }

    // A page that another one covers is taken out of the tree: nothing to read until it is back.
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _attached = false;
        MobileHost.Backgrounded -= OnBackgrounded;
        MobileHost.Foregrounded -= OnForegrounded;
        _replies.Stop();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != IsVisibleProperty || !_attached) return;
        if (IsVisible && !MobileHost.IsBackgrounded) _replies.Start();
        else _replies.Stop();
    }

    private void OnBackgrounded() => Dispatcher.UIThread.Post(_replies.Stop);

    private void OnForegrounded() => Dispatcher.UIThread.Post(() =>
    {
        if (!_attached || MobileHost.IsBackgrounded) return;
        _viewModel.RefreshQuickReplies();
        _replies.Start();
    });

    private void OnTextTyped(object? sender, TextInputEventArgs e)
    {
        if (!_viewModel.IsDirect || e.Text is not { Length: > 0 } text) return;
        if (_viewModel.TryTakeTyped(text)) e.Handled = true;
    }
}
