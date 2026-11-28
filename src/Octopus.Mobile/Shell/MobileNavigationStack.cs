using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using TKCode.Arc.Gestures;
using TKCode.Arc.Mobile;
using TKCode.Arc.Motion;

namespace Octopus.Mobile.Shell;

/// <summary>Event data raised when <see cref="MobileNavigationStack"/> pushes, pops, or replaces the top page.</summary>
public sealed class MobileNavigationEventArgs(NavigationKind kind, Control? page) : EventArgs
{
    public NavigationKind Kind { get; } = kind;
    public Control? Page { get; } = page;
}

/// <summary>
/// Zero-detach mobile navigation stack: keeps covered pages in a single <see cref="Panel"/> with
/// <see cref="Visual.IsVisible"/> = <c>false</c> instead of detaching and re-attaching them across layers on every
/// <see cref="Push"/>, <see cref="Pop"/>, or left-edge swipe. Eliminates the Avalonia style/resource re-evaluation
/// storm that otherwise fires on the entire previous page during every navigation transition.
/// </summary>
public sealed class MobileNavigationStack : ContentControl
{
    private enum Transition
    {
        None,
        Push,
        Pop,
        Peek,
    }

    private sealed class BackCommandImpl(MobileNavigationStack owner) : ICommand
    {
        public event EventHandler? CanExecuteChanged;
        public bool CanExecute(object? parameter) => owner.CanGoBack;
        public void Execute(object? parameter) => owner.Pop();
        public void Raise() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
    }

    public const double ParallaxFraction = 0.3;
    public const double EdgeWidth = 24.0;
    private static readonly TimeSpan Projection = TimeSpan.FromSeconds(0.2);
    private const double FlickVelocity = 500.0;

    public static readonly StyledProperty<Control?> RootProperty =
        AvaloniaProperty.Register<MobileNavigationStack, Control?>(nameof(Root));

    public static readonly StyledProperty<bool> IsSwipeBackEnabledProperty =
        AvaloniaProperty.Register<MobileNavigationStack, bool>(nameof(IsSwipeBackEnabled), true);

    public static readonly DirectProperty<MobileNavigationStack, bool> CanGoBackProperty =
        AvaloniaProperty.RegisterDirect<MobileNavigationStack, bool>(nameof(CanGoBack), s => s.CanGoBack);

    private readonly List<Control> _stack = [];
    private readonly Dictionary<Control, TranslateTransform> _transforms = [];
    private readonly Panel _host = new() { ClipToBounds = true };
    private readonly Border _dim = new()
    {
        Background = new SolidColorBrush(Color.FromArgb(46, 0, 0, 0)),
        IsHitTestVisible = false,
        IsVisible = false,
        Opacity = 0,
    };
    private readonly BackCommandImpl _backCommand;

    private MotionValue<double>? _x;
    private DragTracker? _drag;
    private Transition _transition;
    private Control? _under;
    private Control? _sliding;
    private bool _canGoBack;

    public MobileNavigationStack()
    {
        _backCommand = new BackCommandImpl(this);
        _host.Children.Add(_dim);
        Content = _host;
    }

    protected override Type StyleKeyOverride => typeof(ContentControl);

    public Control? Root
    {
        get => GetValue(RootProperty);
        set => SetValue(RootProperty, value);
    }

    public bool IsSwipeBackEnabled
    {
        get => GetValue(IsSwipeBackEnabledProperty);
        set => SetValue(IsSwipeBackEnabledProperty, value);
    }

    public bool CanGoBack => _canGoBack;
    public int Depth => _stack.Count;
    public Control? Top => _stack.Count > 0 ? _stack[^1] : null;
    public ICommand BackCommand => _backCommand;

    public event EventHandler<MobileNavigationEventArgs>? Navigated;

    /// <summary>Raised when a Pop transition finishes settling and the revealed page underneath is fully at rest.</summary>
    public event Action<Control>? PageRevealed;

    private bool Reduced => ArcMotion.GetEffectiveLevel(this) != ArcMotionLevel.Full;

    /// <summary>Slides <paramref name="page"/> in from the right without detaching the page underneath.</summary>
    public void Push(Control page)
    {
        ArgumentNullException.ThrowIfNull(page);
        Settle();
        var prev = Top;
        _stack.Add(page);
        AttachPage(page);
        UpdateCanGoBack();
        Navigated?.Invoke(this, new MobileNavigationEventArgs(NavigationKind.Push, page));

        if (_x is null)
        {
            prev?.IsVisible = false;
            page.IsVisible = true;
            return;
        }

        _under = prev;
        _sliding = page;
        _transition = Transition.Push;
        SetupTransitionLayers();
        _x.Jump(StackWidth());
        Run(0.0, null, Transition.Push);
    }

    /// <summary>
    /// Replaces the current top page directly without touching or exposing the page underneath (ideal for switching
    /// between sessions while keeping <c>HostPage</c> untouched). Returns the replaced page so the shell can close it.
    /// </summary>
    public Control? ReplaceTop(Control page)
    {
        ArgumentNullException.ThrowIfNull(page);
        Settle();
        if (_stack.Count < 2)
        {
            Push(page);
            return null;
        }

        var oldTop = _stack[^1];
        _stack[^1] = page;
        DetachPage(oldTop);
        AttachPage(page);
        page.IsVisible = true;
        page.ZIndex = 0;
        ResetTransform(page);
        UpdateCanGoBack();
        Navigated?.Invoke(this, new MobileNavigationEventArgs(NavigationKind.Push, page));
        return oldTop;
    }

    /// <summary>Slides the top page out to the right, revealing the already-attached page underneath with zero re-attach.</summary>
    public bool Pop()
    {
        Settle();
        if (_stack.Count < 2) return false;

        var top = _stack[^1];
        var under = _stack[^2];
        if (_x is null)
        {
            _stack.RemoveAt(_stack.Count - 1);
            DetachPage(top);
            under.IsVisible = true;
            ResetTransform(under);
            UpdateCanGoBack();
            Navigated?.Invoke(this, new MobileNavigationEventArgs(NavigationKind.Pop, Top));
            PageRevealed?.Invoke(under);
            return true;
        }

        _under = under;
        _sliding = top;
        _x.Jump(0.0);
        CommitPop(null);
        return true;
    }

    /// <summary>Pops every page above the root page.</summary>
    public bool PopToRoot()
    {
        Settle();
        if (_stack.Count < 2) return false;
        for (var i = _stack.Count - 2; i > 0; i--)
        {
            var middle = _stack[i];
            _stack.RemoveAt(i);
            DetachPage(middle);
        }
        return Pop();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _x?.Dispose();
        _x = new MotionValue<double>(_host, 0.0, MotionVectors.Double);
        _x.Changed += _ => Apply();

        var options = new DragOptions
        {
            Axis = DragAxis.Horizontal,
            Threshold = 8.0,
            HandledEventsToo = true,
        };
        _drag = new DragTracker(this, options)
        {
            CanBegin = args =>
                IsSwipeBackEnabled
                && _stack.Count > 1
                && _transition == Transition.None
                && args.GetPosition(this).X <= EdgeWidth,
        };
        _drag.Started += (_, _) => BeginPeek();
        _drag.Moved += (_, args) => MovePeek(args.Offset.X);
        _drag.Completed += (_, args) => EndPeek(args.Velocity.X);
        _drag.Cancelled += (_, _) => EndPeek(0.0);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _drag?.Dispose();
        _drag = null;
        _x?.Dispose();
        _x = null;
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == RootProperty)
        {
            ResetTo(change.GetNewValue<Control?>());
        }
    }

    private double StackWidth() => Bounds.Width;

    private void AttachPage(Control page)
    {
        var transform = new TranslateTransform();
        _transforms[page] = transform;
        page.RenderTransform = transform;
        _host.Children.Add(page);
    }

    private void DetachPage(Control page)
    {
        _transforms.Remove(page);
        _host.Children.Remove(page);
        page.RenderTransform = null;
    }

    private void ResetTransform(Control page)
    {
        if (_transforms.TryGetValue(page, out var t)) t.X = 0.0;
    }

    private void ResetTo(Control? root)
    {
        Settle();
        foreach (var existing in _stack)
        {
            DetachPage(existing);
        }
        _stack.Clear();
        _dim.IsVisible = false;
        _dim.Opacity = 0;

        if (root is not null)
        {
            _stack.Add(root);
            AttachPage(root);
            root.IsVisible = true;
            root.ZIndex = 0;
        }
        UpdateCanGoBack();
    }

    private void UpdateCanGoBack()
    {
        var value = _stack.Count > 1;
        SetAndRaise(CanGoBackProperty, ref _canGoBack, value);
        _backCommand.Raise();
    }

    private void SetupTransitionLayers()
    {
        if (_under is not null)
        {
            _under.IsVisible = true;
            _under.ZIndex = 100;
        }
        _dim.IsVisible = true;
        _dim.ZIndex = 101;
        if (_sliding is not null)
        {
            _sliding.IsVisible = true;
            _sliding.ZIndex = 102;
        }
    }

    private void Apply()
    {
        if (_x is null) return;
        var width = StackWidth();
        if (_transition == Transition.None || width <= 0.0)
        {
            if (_sliding is not null) ResetTransform(_sliding);
            if (_under is not null) ResetTransform(_under);
            _dim.Opacity = 0.0;
            _dim.IsVisible = false;
            return;
        }

        var x = Math.Clamp(_x.Value, 0.0, width);
        if (_sliding is not null && _transforms.TryGetValue(_sliding, out var topT))
        {
            topT.X = x;
        }
        if (_under is not null && _transforms.TryGetValue(_under, out var underT))
        {
            underT.X = -ParallaxFraction * (width - x);
        }
        _dim.Opacity = 1.0 - x / width;
    }

    private async void Run(double target, double? velocity, Transition kind)
    {
        if (_x is null) return;
        if (Reduced || StackWidth() <= 0.0)
        {
            _x.Jump(target);
            Complete();
            return;
        }
        if (await _x.AnimateTo(target, MotionSpec.Spring(ArcSpring.Smooth), velocity) && _transition == kind)
        {
            Complete();
        }
    }

    private void Settle()
    {
        if (_transition != Transition.None)
        {
            _x?.Stop();
            Complete();
        }
    }

    private void Complete()
    {
        var kind = _transition;
        var sliding = _sliding;
        var under = _under;
        _transition = Transition.None;
        _sliding = null;
        _under = null;

        if (kind == Transition.Pop && sliding is not null)
        {
            DetachPage(sliding);
        }
        else if (kind == Transition.Push && under is not null)
        {
            under.IsVisible = false;
            ResetTransform(under);
        }
        else if (kind == Transition.Peek && under is not null)
        {
            under.IsVisible = false;
            ResetTransform(under);
        }

        if (Top is { } top)
        {
            top.IsVisible = true;
            top.ZIndex = 0;
            ResetTransform(top);
        }

        _dim.Opacity = 0.0;
        _dim.IsVisible = false;

        if (kind == Transition.Pop && Top is { } revealed)
        {
            PageRevealed?.Invoke(revealed);
        }
    }

    private void CommitPop(double? velocity)
    {
        _stack.RemoveAt(_stack.Count - 1);
        _transition = Transition.Pop;
        SetupTransitionLayers();
        UpdateCanGoBack();
        Navigated?.Invoke(this, new MobileNavigationEventArgs(NavigationKind.Pop, Top));
        Run(StackWidth(), velocity, Transition.Pop);
    }

    private void BeginPeek()
    {
        if (_x is null || _stack.Count < 2) return;
        Settle();
        _under = _stack[^2];
        _sliding = _stack[^1];
        _transition = Transition.Peek;
        SetupTransitionLayers();
        _x.Jump(0.0);
    }

    private void MovePeek(double offset)
    {
        if (_transition == Transition.Peek && _x is not null)
        {
            _x.Jump(Math.Clamp(offset, 0.0, StackWidth()));
        }
    }

    private void EndPeek(double velocity)
    {
        if (_transition != Transition.Peek || _x is null) return;
        var width = StackWidth();
        ReadOnlySpan<double> points = [0.0, width];
        var projection = SnapProjection.Linear(Projection, 0, FlickVelocity);
        if (MomentumProjector.SelectSnapPoint(points, _x.Value, velocity, in projection) == 1)
        {
            CommitPop(velocity);
        }
        else
        {
            Run(0.0, velocity, Transition.Peek);
        }
    }
}
