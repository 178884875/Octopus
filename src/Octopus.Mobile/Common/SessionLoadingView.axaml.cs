using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Octopus.Mobile.Localization;

namespace Octopus.Mobile.Common;

/// <summary>Target session surface shown by <see cref="SessionLoadingView"/>.</summary>
public enum SessionLoadingMode
{
    Conversation,
    Terminal,
}

/// <summary>
/// Native Arc Skeleton-based session entry loading view shared by <c>ConversationPage</c> and <c>TerminalPage</c>.
/// Zero per-frame custom drawing allocations; stops animations automatically when hidden, detached, or backgrounded,
/// and surfaces a subtle Retry button if connecting stalls past <see cref="SlowThreshold"/>.
/// </summary>
public partial class SessionLoadingView : UserControl
{
    public static readonly StyledProperty<SessionLoadingMode> ModeProperty =
        AvaloniaProperty.Register<SessionLoadingView, SessionLoadingMode>(nameof(Mode), SessionLoadingMode.Conversation);

    public static readonly StyledProperty<string?> StatusTextProperty =
        AvaloniaProperty.Register<SessionLoadingView, string?>(nameof(StatusText));

    public static readonly StyledProperty<string?> LocationTextProperty =
        AvaloniaProperty.Register<SessionLoadingView, string?>(nameof(LocationText));

    public static readonly StyledProperty<ICommand?> RetryCommandProperty =
        AvaloniaProperty.Register<SessionLoadingView, ICommand?>(nameof(RetryCommand));

    private static readonly TimeSpan SlowThreshold = TimeSpan.FromSeconds(4);

    private DispatcherTimer? _slowTimer;
    private bool _attached;
    private bool _isSlow;

    public SessionLoadingView()
    {
        InitializeComponent();
        SyncVisuals();
    }

    public SessionLoadingMode Mode
    {
        get => GetValue(ModeProperty);
        set => SetValue(ModeProperty, value);
    }

    public string? StatusText
    {
        get => GetValue(StatusTextProperty);
        set => SetValue(StatusTextProperty, value);
    }

    public string? LocationText
    {
        get => GetValue(LocationTextProperty);
        set => SetValue(LocationTextProperty, value);
    }

    public ICommand? RetryCommand
    {
        get => GetValue(RetryCommandProperty);
        set => SetValue(RetryCommandProperty, value);
    }

    /// <summary>True while the skeleton shimmer is actively animating (exposed for tests).</summary>
    internal bool IsSkeletonAnimating => ConversationSkeletonPrimary.IsLoading || TerminalSkeletonLines.IsLoading;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        MobileHost.Backgrounded += OnBackgrounded;
        MobileHost.Foregrounded += OnForegrounded;
        SyncActivity();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        MobileHost.Backgrounded -= OnBackgrounded;
        MobileHost.Foregrounded -= OnForegrounded;
        StopSlowTimer();
        SetSkeletonActive(false);
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ModeProperty
            || change.Property == StatusTextProperty
            || change.Property == LocationTextProperty
            || change.Property == RetryCommandProperty)
        {
            SyncVisuals();
            SyncActivity();
        }
        else if (change.Property == IsVisibleProperty)
        {
            if (!IsVisible) _isSlow = false;
            SyncActivity();
        }
    }

    private void SyncVisuals()
    {
        var isConversation = Mode == SessionLoadingMode.Conversation;
        ConversationSkeleton.IsVisible = isConversation;
        TerminalSkeleton.IsVisible = !isConversation;

        var fallback = MobileLangResources.Get(isConversation
            ? MobileLangResourceKind.SessionLoadingConversationHint
            : MobileLangResourceKind.SessionLoadingTerminalHint);
        StatusLabel.Text = string.IsNullOrWhiteSpace(StatusText) ? fallback : StatusText;

        var hasLocation = !string.IsNullOrWhiteSpace(LocationText);
        LocationLabel.IsVisible = hasLocation;
        LocationLabel.Text = LocationText ?? "";

        SlowRetryButton.Command = RetryCommand;
        SlowRetryPanel.IsVisible = _isSlow && RetryCommand is not null;
    }

    private void SyncActivity()
    {
        var active = _attached && IsVisible && !MobileHost.IsBackgrounded;
        SetSkeletonActive(active);
        if (active && RetryCommand is not null && !_isSlow)
        {
            StartSlowTimer();
        }
        else if (!active)
        {
            StopSlowTimer();
        }
        SlowRetryPanel.IsVisible = active && _isSlow && RetryCommand is not null;
    }

    private void SetSkeletonActive(bool active)
    {
        var isConversation = Mode == SessionLoadingMode.Conversation;
        StatusSpinner.IsVisible = active;
        ConversationSkeletonPrimary.IsLoading = active && isConversation;
        ConversationSkeletonSecondary.IsLoading = active && isConversation;
        TerminalSkeletonLines.IsLoading = active && !isConversation;
    }

    private void StartSlowTimer()
    {
        if (_slowTimer is { IsEnabled: true }) return;
        _slowTimer ??= new DispatcherTimer { Interval = SlowThreshold };
        _slowTimer.Tick -= OnSlowTick;
        _slowTimer.Tick += OnSlowTick;
        _slowTimer.Start();
    }

    private void StopSlowTimer()
    {
        if (_slowTimer is null) return;
        _slowTimer.Stop();
        _slowTimer.Tick -= OnSlowTick;
    }

    private void OnSlowTick(object? sender, EventArgs e)
    {
        StopSlowTimer();
        if (!_attached || !IsVisible) return;
        _isSlow = true;
        SlowRetryPanel.IsVisible = RetryCommand is not null;
    }

    private void OnBackgrounded() => Dispatcher.UIThread.Post(SyncActivity);

    private void OnForegrounded() => Dispatcher.UIThread.Post(SyncActivity);
}
