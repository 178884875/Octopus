using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Octopus.Mobile.Common;

/// <summary>
/// Tells when a single finger (or a mouse button, in the desktop preview) rests on something inside <paramref name="root"/>
/// without moving: a long press. Includes guards against accidental triggers on mobile:
/// <list type="bullet">
/// <item>Single-pointer tracking: a second finger immediately cancels the pending hold.</item>
/// <item>Anti-stop-fling: when bound to a <see cref="ScrollViewer"/>, holding right after a scroll or while the scroll offset shifts cancels the hold.</item>
/// <item>Optional interactive-control filtering so slow taps on buttons, text fields, or sliders do not trigger a background hold.</item>
/// <item>Optional edge guard so palm/edge-swipe touches near the left or right screen edges do not fire.</item>
/// </list>
/// </summary>
public sealed class LongPress : IDisposable
{
    /// <summary>Default hold duration for list rows.</summary>
    public static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(500);
    /// <summary>How far the finger may move and still count, in device-independent pixels; more is a scroll.</summary>
    private const double Slop = 10;
    /// <summary>Cooldown after scroll motion during which a press is treated as stopping a fling rather than a long press.</summary>
    private static readonly long ScrollCooldownTicks = (long)(Stopwatch.Frequency * 0.28);

    private readonly Control _root;
    private readonly Func<StyledElement, bool> _pressed;
    private readonly bool _ignoreInteractiveControls;
    private readonly double _edgeGuard;
    private readonly ScrollViewer? _scrollViewer;
    private readonly DispatcherTimer _timer;
    private StyledElement? _source;
    private int? _activePointerId;
    private Point _start;
    private Vector _startScrollOffset;
    private long _lastScrollTicks;
    private bool _disposed;

    public LongPress(
        Control root,
        Func<StyledElement, bool> pressed,
        TimeSpan? delay = null,
        bool ignoreInteractiveControls = false,
        double edgeGuard = 0,
        ScrollViewer? scrollViewer = null)
    {
        _root = root;
        _pressed = pressed;
        _ignoreInteractiveControls = ignoreInteractiveControls;
        _edgeGuard = Math.Max(0, edgeGuard);
        _scrollViewer = scrollViewer;
        _timer = new DispatcherTimer { Interval = delay ?? Delay };
        _timer.Tick += OnTick;
        root.AddHandler(InputElement.PointerPressedEvent, OnPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        root.AddHandler(InputElement.PointerMovedEvent, OnMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        root.AddHandler(InputElement.PointerReleasedEvent, OnReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        root.AddHandler(InputElement.PointerCaptureLostEvent, OnCaptureLost, RoutingStrategies.Tunnel, handledEventsToo: true);
        _scrollViewer?.ScrollChanged += OnScrollChanged;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Cancel();
        _timer.Tick -= OnTick;
        _root.RemoveHandler(InputElement.PointerPressedEvent, OnPressed);
        _root.RemoveHandler(InputElement.PointerMovedEvent, OnMoved);
        _root.RemoveHandler(InputElement.PointerReleasedEvent, OnReleased);
        _root.RemoveHandler(InputElement.PointerCaptureLostEvent, OnCaptureLost);
        _scrollViewer?.ScrollChanged -= OnScrollChanged;
    }

    private void OnScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (Math.Abs(e.OffsetDelta.X) < 0.5 && Math.Abs(e.OffsetDelta.Y) < 0.5) return;
        _lastScrollTicks = Stopwatch.GetTimestamp();
        if (_source is not null && _scrollViewer is not null)
        {
            var delta = _scrollViewer.Offset - _startScrollOffset;
            if (Math.Abs(delta.X) > 2 || Math.Abs(delta.Y) > 2) Cancel();
        }
    }

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_disposed) return;

        // Multi-touch: a second finger coming down cancels any pending single-finger long press.
        if (_activePointerId is int activeId && activeId != e.Pointer.Id)
        {
            Cancel();
            return;
        }

        if (!e.GetCurrentPoint(_root).Properties.IsLeftButtonPressed || e.Source is not StyledElement source)
        {
            Cancel();
            return;
        }

        // Anti-stop-fling: a press immediately after scrolling is almost always stopping momentum.
        if (_scrollViewer is not null && _lastScrollTicks != 0
            && Stopwatch.GetTimestamp() - _lastScrollTicks < ScrollCooldownTicks)
        {
            Cancel();
            return;
        }

        var pos = e.GetPosition(_root);
        // Edge guard: ignore palm / system edge-swipe presses near the left or right viewport borders.
        if (_edgeGuard > 0 && _root.Bounds.Width > _edgeGuard * 2
            && (pos.X < _edgeGuard || pos.X > _root.Bounds.Width - _edgeGuard))
        {
            Cancel();
            return;
        }

        if (_ignoreInteractiveControls && IsInsideInteractiveControl(source))
        {
            Cancel();
            return;
        }

        _source = source;
        _activePointerId = e.Pointer.Id;
        _start = pos;
        _startScrollOffset = _scrollViewer?.Offset ?? default;
        _timer.Stop();
        _timer.Start();
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        if (_source is null || (_activePointerId is int id && id != e.Pointer.Id)) return;
        var moved = e.GetPosition(_root) - _start;
        if (Math.Abs(moved.X) > Slop || Math.Abs(moved.Y) > Slop) Cancel();
    }

    private void OnReleased(object? sender, PointerReleasedEventArgs e) => Cancel();

    private void OnCaptureLost(object? sender, PointerCaptureLostEventArgs e) => Cancel();

    private void OnTick(object? sender, EventArgs e)
    {
        _timer.Stop();
        if (_source is { } source)
        {
            _source = null;
            _activePointerId = null;
            _pressed(source);
        }
    }

    private bool IsInsideInteractiveControl(StyledElement source)
    {
        for (var element = source; element is not null && !ReferenceEquals(element, _root); element = element.Parent)
        {
            if (element is Button or TextBox or RangeBase or ScrollBar) return true;
        }
        return false;
    }

    private void Cancel()
    {
        _timer.Stop();
        _source = null;
        _activePointerId = null;
    }
}
