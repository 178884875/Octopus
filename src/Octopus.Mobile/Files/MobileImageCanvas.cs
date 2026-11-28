using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Octopus.Mobile.Files;

/// <summary>
/// Pure-geometry zoom and pan state for a mobile image preview.
/// <see cref="Scale"/> is relative to fit-to-screen: <c>1.0</c> fits the entire image inside the viewport with
/// <see cref="FitMargin"/> padding, and values up to <see cref="MaxScale"/> zoom smoothly about any focal point
/// (two-finger pinch midpoint, double-tap point, or wheel cursor) with edge-clamped panning.
/// </summary>
public sealed class MobileImageViewport
{
    public const double FitMargin = 12;
    public const double MinScale = 1.0;
    public const double MaxScale = 6.0;
    public const double DoubleTapScale = 2.5;
    public static readonly double[] Steps = [1.0, 1.5, 2.0, 3.0, 4.0, 6.0];

    public MobileImageViewport(double imageWidth, double imageHeight)
    {
        ImageWidth = Math.Max(1, imageWidth);
        ImageHeight = Math.Max(1, imageHeight);
    }

    public double ImageWidth { get; }
    public double ImageHeight { get; }
    public Size View { get; private set; }
    public double Scale { get; private set; } = MinScale;
    public Vector PanOffset { get; private set; }

    /// <summary>Raised whenever <see cref="Scale"/>, <see cref="PanOffset"/>, or <see cref="View"/> changes.</summary>
    public event Action? Changed;

    public bool IsFit => Scale <= MinScale + 0.001;
    public bool CanZoomIn => Scale < MaxScale - 0.01;
    public bool CanZoomOut => Scale > MinScale + 0.01;
    public bool CanPan => RenderedWidth > View.Width + 0.5 || RenderedHeight > View.Height + 0.5;

    /// <summary>Scale multiplier that fits the image uniformly inside <see cref="View"/>.</summary>
    public double FitScale
    {
        get
        {
            if (View.Width <= 0 || View.Height <= 0) return 1.0;
            var availableWidth = Math.Max(1, View.Width - 2 * FitMargin);
            var availableHeight = Math.Max(1, View.Height - 2 * FitMargin);
            return Math.Min(availableWidth / ImageWidth, availableHeight / ImageHeight);
        }
    }

    public double RenderedWidth => ImageWidth * FitScale * Scale;
    public double RenderedHeight => ImageHeight * FitScale * Scale;

    /// <summary>Where the image is drawn inside the canvas in device-independent pixels.</summary>
    public Rect ImageRect
    {
        get
        {
            var w = RenderedWidth;
            var h = RenderedHeight;
            return new Rect((View.Width - w) / 2 + PanOffset.X, (View.Height - h) / 2 + PanOffset.Y, w, h);
        }
    }

    public void SetView(Size view)
    {
        if (View == view) return;
        View = view;
        if (IsFit) PanOffset = default;
        else Clamp();
        Changed?.Invoke();
    }

    /// <summary>
    /// Sets the fit-relative zoom level, keeping the image point under <paramref name="anchor"/> (in viewport coordinates)
    /// anchored in place when supplied.
    /// </summary>
    public void SetScale(double scale, Point? anchor = null)
    {
        if (!double.IsFinite(scale)) return;
        var next = Math.Clamp(scale, MinScale, MaxScale);
        if (next <= MinScale + 0.001)
        {
            var changed = !IsFit || PanOffset != default;
            Scale = MinScale;
            PanOffset = default;
            if (changed) Changed?.Invoke();
            return;
        }

        if (anchor is { } point && View.Width > 0 && View.Height > 0 && Scale > 0)
        {
            var ratio = next / Scale;
            var dx = point.X - (View.Width / 2 + PanOffset.X);
            var dy = point.Y - (View.Height / 2 + PanOffset.Y);
            PanOffset = new Vector(PanOffset.X + dx * (1 - ratio), PanOffset.Y + dy * (1 - ratio));
        }

        Scale = next;
        Clamp();
        Changed?.Invoke();
    }

    /// <summary>Multiplies current zoom by <paramref name="factor"/> about <paramref name="anchor"/>.</summary>
    public void ZoomByFactor(double factor, Point anchor)
    {
        if (factor <= 0 || !double.IsFinite(factor)) return;
        SetScale(Scale * factor, anchor);
    }

    /// <summary>Zooms smoothly from a mouse wheel delta about <paramref name="anchor"/>.</summary>
    public void ZoomByWheel(double delta, Point anchor) => ZoomByFactor(Math.Pow(1.15, delta), anchor);

    public void ZoomIn() => SetScale(NextStep(Scale, +1));

    public void ZoomOut() => SetScale(NextStep(Scale, -1));

    public void ResetToFit() => SetScale(MinScale);

    /// <summary>Button toggle: Fit -> 200%, any zoomed level -> Fit.</summary>
    public void ToggleFitZoom()
    {
        if (IsFit) SetScale(2.0);
        else ResetToFit();
    }

    /// <summary>Double-tap toggle: Fit -> 250% centered on the tap point, any zoomed level -> Fit.</summary>
    public void ToggleDoubleTap(Point anchor)
    {
        if (IsFit) SetScale(DoubleTapScale, anchor);
        else ResetToFit();
    }

    /// <summary>Pans the zoomed image by <paramref name="delta"/> viewport pixels, clamped to image bounds.</summary>
    public void Pan(Vector delta)
    {
        if (!CanPan) return;
        var next = ClampOffset(PanOffset + delta);
        if (next == PanOffset) return;
        PanOffset = next;
        Changed?.Invoke();
    }

    public static double NextStep(double scale, int direction)
    {
        const double tolerance = 0.01;
        if (direction > 0)
        {
            foreach (var step in Steps)
            {
                if (step > scale + tolerance) return step;
            }
            return Steps[^1];
        }
        for (var i = Steps.Length - 1; i >= 0; i--)
        {
            if (Steps[i] < scale - tolerance) return Steps[i];
        }
        return Steps[0];
    }

    private void Clamp() => PanOffset = ClampOffset(PanOffset);

    private Vector ClampOffset(Vector offset)
    {
        if (View.Width <= 0 || View.Height <= 0) return default;
        var maxX = Math.Max(0, (RenderedWidth - View.Width) / 2);
        var maxY = Math.Max(0, (RenderedHeight - View.Height) / 2);
        return new Vector(Math.Clamp(offset.X, -maxX, maxX), Math.Clamp(offset.Y, -maxY, maxY));
    }
}

/// <summary>
/// Touch-native zoomable and pannable image canvas for mobile:
/// - Two-finger pinch zooms smoothly about the finger midpoint while panning simultaneously
/// - Double-tap zooms in/out anchored at the tapped point
/// - Single-finger drag pans when zoomed in (without blocking left-edge back swipe when at Fit)
/// - Supports mouse wheel, trackpad magnify, and Avalonia <see cref="InputElement.PinchEvent"/>
/// - Draws a subtle checkerboard behind transparent images
/// </summary>
public sealed class MobileImageCanvas : Control
{
    public static readonly StyledProperty<Bitmap?> SourceProperty =
        AvaloniaProperty.Register<MobileImageCanvas, Bitmap?>(nameof(Source));

    public static readonly StyledProperty<MobileImageViewport?> ViewportProperty =
        AvaloniaProperty.Register<MobileImageCanvas, MobileImageViewport?>(nameof(Viewport));

    public static readonly StyledProperty<IBrush?> GroundProperty =
        AvaloniaProperty.Register<MobileImageCanvas, IBrush?>(nameof(Ground));

    public static readonly StyledProperty<IBrush?> CheckerLightProperty =
        AvaloniaProperty.Register<MobileImageCanvas, IBrush?>(nameof(CheckerLight));

    public static readonly StyledProperty<IBrush?> CheckerDarkProperty =
        AvaloniaProperty.Register<MobileImageCanvas, IBrush?>(nameof(CheckerDark));

    private const double CheckerSize = 8;
    private const long DoubleTapMaxMs = 320;
    private const double DoubleTapMaxDistance = 36;
    private const double TapSlop = 10;

    private readonly Dictionary<int, Point> _touches = [];
    private MobileImageViewport? _hookedViewport;
    private DrawingBrush? _checker;

    // Multi-touch pinch state
    private double _pinchPrevDistance;
    private Point _pinchPrevMidpoint;
    private double _pinchEventStartScale;

    // Single-finger drag & double-tap detection
    private Point? _singleDragPrev;
    private int? _tapCandidateId;
    private Point _tapStartPos;
    private long _tapStartMs;
    private bool _singleDragMoved;
    private long _lastTapMs;
    private Point _lastTapPos;

    // Mouse drag state (desktop preview)
    private Point? _mouseDragPrev;

    public MobileImageCanvas()
    {
        ClipToBounds = true;
        AddHandler(PinchEvent, OnPinch);
        AddHandler(PinchEndedEvent, (_, _) => _pinchEventStartScale = 0);
        AddHandler(PointerTouchPadGestureMagnifyEvent, OnMagnify);
    }

    public Bitmap? Source
    {
        get => GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    public MobileImageViewport? Viewport
    {
        get => GetValue(ViewportProperty);
        set => SetValue(ViewportProperty, value);
    }

    public IBrush? Ground
    {
        get => GetValue(GroundProperty);
        set => SetValue(GroundProperty, value);
    }

    public IBrush? CheckerLight
    {
        get => GetValue(CheckerLightProperty);
        set => SetValue(CheckerLightProperty, value);
    }

    public IBrush? CheckerDark
    {
        get => GetValue(CheckerDarkProperty);
        set => SetValue(CheckerDarkProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ViewportProperty)
        {
            HookViewport(change.GetNewValue<MobileImageViewport?>());
            InvalidateVisual();
        }
        else if (change.Property == SourceProperty)
        {
            ResetGestureState();
            InvalidateVisual();
        }
        else if (change.Property == CheckerLightProperty || change.Property == CheckerDarkProperty)
        {
            _checker = null;
            InvalidateVisual();
        }
        else if (change.Property == GroundProperty)
        {
            InvalidateVisual();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        HookViewport(Viewport);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        HookViewport(null);
        ResetGestureState();
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Viewport?.SetView(finalSize);
        return base.ArrangeOverride(finalSize);
    }

    public override void Render(DrawingContext context)
    {
        context.DrawRectangle(Ground ?? Brushes.Transparent, null, new Rect(Bounds.Size));
        if (Source is not { } image || Viewport is not { } viewport) return;
        if (Bounds.Width <= 0 || Bounds.Height <= 0) return;
        if (viewport.View != Bounds.Size) viewport.SetView(Bounds.Size);

        var scaling = (VisualRoot as TopLevel)?.RenderScaling ?? 1.0;
        var target = Snap(viewport.ImageRect, scaling);
        context.DrawRectangle(GetCheckerBrush(), null, target);

        var effectiveRatio = target.Width / Math.Max(1, image.PixelSize.Width);
        var interpolation = effectiveRatio >= 2.5
            ? BitmapInterpolationMode.None
            : effectiveRatio >= 1.0
                ? BitmapInterpolationMode.MediumQuality
                : BitmapInterpolationMode.HighQuality;
        using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = interpolation }))
        {
            context.DrawImage(image, new Rect(0, 0, image.PixelSize.Width, image.PixelSize.Height), target);
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (Viewport is not { } viewport) return;
        var point = e.GetCurrentPoint(this);
        var pos = point.Position;

        if (e.Pointer.Type == PointerType.Touch)
        {
            var now = Environment.TickCount64;
            _touches[e.Pointer.Id] = pos;

            if (_touches.Count == 1)
            {
                if (_lastTapMs > 0 && now - _lastTapMs <= DoubleTapMaxMs && Distance(pos, _lastTapPos) <= DoubleTapMaxDistance)
                {
                    _lastTapMs = 0;
                    _tapCandidateId = null;
                    _singleDragPrev = null;
                    viewport.ToggleDoubleTap(pos);
                    e.Handled = true;
                    return;
                }

                _tapCandidateId = e.Pointer.Id;
                _tapStartPos = pos;
                _tapStartMs = now;
                _singleDragPrev = pos;
                _singleDragMoved = false;
                if (viewport.CanPan) e.Handled = true;
            }
            else if (_touches.Count >= 2)
            {
                _tapCandidateId = null;
                _singleDragPrev = null;
                _lastTapMs = 0;
                InitializePinchFromTouches();
                e.Handled = true;
            }
            return;
        }

        if (!point.Properties.IsLeftButtonPressed) return;
        if (e.ClickCount == 2)
        {
            _mouseDragPrev = null;
            viewport.ToggleDoubleTap(pos);
            e.Handled = true;
            return;
        }
        _mouseDragPrev = pos;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (Viewport is not { } viewport) return;
        var pos = e.GetPosition(this);

        if (e.Pointer.Type == PointerType.Touch)
        {
            if (!_touches.ContainsKey(e.Pointer.Id)) return;
            _touches[e.Pointer.Id] = pos;

            if (_touches.Count >= 2)
            {
                if (TryGetFirstTwoTouches(out var p1, out var p2))
                {
                    var dist = Distance(p1, p2);
                    var mid = Midpoint(p1, p2);
                    if (_pinchPrevDistance > 4 && dist > 4)
                    {
                        viewport.Pan(mid - _pinchPrevMidpoint);
                        viewport.ZoomByFactor(dist / _pinchPrevDistance, mid);
                    }
                    _pinchPrevDistance = dist;
                    _pinchPrevMidpoint = mid;
                }
                e.Handled = true;
                return;
            }

            if (_touches.Count == 1 && _singleDragPrev is { } prev)
            {
                if (!_singleDragMoved && Distance(pos, _tapStartPos) > TapSlop)
                {
                    _singleDragMoved = true;
                    _tapCandidateId = null;
                }
                if (viewport.CanPan)
                {
                    viewport.Pan(pos - prev);
                    e.Handled = true;
                }
                _singleDragPrev = pos;
            }
            return;
        }

        if (_mouseDragPrev is { } mousePrev)
        {
            if (viewport.CanPan) viewport.Pan(pos - mousePrev);
            _mouseDragPrev = pos;
            e.Handled = true;
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (e.Pointer.Type == PointerType.Touch)
        {
            var pos = e.GetPosition(this);
            var now = Environment.TickCount64;
            if (_tapCandidateId == e.Pointer.Id && !_singleDragMoved && now - _tapStartMs <= DoubleTapMaxMs)
            {
                _lastTapMs = now;
                _lastTapPos = pos;
            }
            RemoveTouch(e.Pointer.Id);
            return;
        }

        if (_mouseDragPrev is not null)
        {
            _mouseDragPrev = null;
            e.Pointer.Capture(null);
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (e.Pointer.Type == PointerType.Touch)
        {
            RemoveTouch(e.Pointer.Id);
        }
        else
        {
            _mouseDragPrev = null;
        }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (Viewport is not { } viewport) return;
        viewport.ZoomByWheel(e.Delta.Y, e.GetPosition(this));
        e.Handled = true;
    }

    private void OnPinch(object? sender, PinchEventArgs e)
    {
        if (Viewport is not { } viewport) return;
        if (_pinchEventStartScale <= 0) _pinchEventStartScale = viewport.Scale;
        viewport.SetScale(_pinchEventStartScale * e.Scale, e.ScaleOrigin);
        e.Handled = true;
    }

    private void OnMagnify(object? sender, PointerDeltaEventArgs e)
    {
        if (Viewport is not { } viewport) return;
        viewport.ZoomByFactor(1 + e.Delta.X, e.GetPosition(this));
        e.Handled = true;
    }

    private void RemoveTouch(int pointerId)
    {
        _touches.Remove(pointerId);
        if (_tapCandidateId == pointerId) _tapCandidateId = null;

        if (_touches.Count >= 2)
        {
            InitializePinchFromTouches();
        }
        else if (_touches.Count == 1)
        {
            _pinchPrevDistance = 0;
            foreach (var remaining in _touches.Values)
            {
                _singleDragPrev = remaining;
                break;
            }
        }
        else
        {
            _pinchPrevDistance = 0;
            _singleDragPrev = null;
        }
    }

    private void InitializePinchFromTouches()
    {
        if (TryGetFirstTwoTouches(out var p1, out var p2))
        {
            _pinchPrevDistance = Distance(p1, p2);
            _pinchPrevMidpoint = Midpoint(p1, p2);
        }
    }

    private bool TryGetFirstTwoTouches(out Point first, out Point second)
    {
        first = default;
        second = default;
        var index = 0;
        foreach (var pt in _touches.Values)
        {
            if (index == 0)
            {
                first = pt;
            }
            else if (index == 1)
            {
                second = pt;
                return true;
            }
            index++;
        }
        return false;
    }

    private void HookViewport(MobileImageViewport? next)
    {
        if (ReferenceEquals(_hookedViewport, next)) return;
        _hookedViewport?.Changed -= OnViewportChanged;
        _hookedViewport = next;
        if (_hookedViewport is not null)
        {
            _hookedViewport.Changed += OnViewportChanged;
            if (Bounds.Width > 0 && Bounds.Height > 0) _hookedViewport.SetView(Bounds.Size);
        }
    }

    private void OnViewportChanged() => InvalidateVisual();

    private void ResetGestureState()
    {
        _touches.Clear();
        _pinchPrevDistance = 0;
        _pinchEventStartScale = 0;
        _singleDragPrev = null;
        _tapCandidateId = null;
        _singleDragMoved = false;
        _lastTapMs = 0;
        _mouseDragPrev = null;
    }

    private IBrush GetCheckerBrush()
    {
        if (_checker is not null) return _checker;
        var light = CheckerLight ?? new SolidColorBrush(Color.FromArgb(24, 128, 128, 128));
        var dark = CheckerDark ?? new SolidColorBrush(Color.FromArgb(48, 128, 128, 128));
        var drawing = new DrawingGroup
        {
            Children =
            {
                new GeometryDrawing { Brush = light, Geometry = new RectangleGeometry(new Rect(0, 0, CheckerSize * 2, CheckerSize * 2)) },
                new GeometryDrawing { Brush = dark, Geometry = new RectangleGeometry(new Rect(0, 0, CheckerSize, CheckerSize)) },
                new GeometryDrawing { Brush = dark, Geometry = new RectangleGeometry(new Rect(CheckerSize, CheckerSize, CheckerSize, CheckerSize)) },
            },
        };
        return _checker = new DrawingBrush(drawing)
        {
            TileMode = TileMode.Tile,
            Stretch = Stretch.None,
            DestinationRect = new RelativeRect(0, 0, CheckerSize * 2, CheckerSize * 2, RelativeUnit.Absolute),
            SourceRect = new RelativeRect(0, 0, CheckerSize * 2, CheckerSize * 2, RelativeUnit.Absolute),
        };
    }

    private static Rect Snap(Rect rect, double scaling)
    {
        double S(double v) => Math.Round(v * scaling) / scaling;
        var left = S(rect.Left);
        var top = S(rect.Top);
        return new Rect(left, top, Math.Max(1 / scaling, S(rect.Right) - left), Math.Max(1 / scaling, S(rect.Bottom) - top));
    }

    private static double Distance(Point a, Point b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static Point Midpoint(Point a, Point b) => new((a.X + b.X) / 2, (a.Y + b.Y) / 2);
}
