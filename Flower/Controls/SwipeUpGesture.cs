using System;

using Avalonia;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Flower.Controls;

/// <summary>
/// Runs an action when a finger moves up from anywhere on a control, the
/// buttons in it included: a swipe that starts on one does not press it.
/// </summary>
public sealed class SwipeUpGesture
{
    // The travel before a swipe counts, and how much more up than sideways.
    private const double Threshold = 24;
    private const double DirectionRatio = 1.5;

    private readonly InputElement _host;
    private readonly Action _swiped;
    private Point? _start;
    private IPointer? _pointer;

    public SwipeUpGesture(InputElement host, Action swiped)
    {
        _host = host;
        _swiped = swiped;

        // Tunnel, so the buttons inside do not keep the press to themselves.
        host.AddHandler(InputElement.PointerPressedEvent, OnPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        host.AddHandler(InputElement.PointerMovedEvent, OnMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        host.AddHandler(InputElement.PointerReleasedEvent, (_, e) => End(e.Pointer), RoutingStrategies.Tunnel, handledEventsToo: true);
        // A touch the system or a scroll took is never released here.
        host.PointerCaptureLost += (_, e) => End(e.Pointer);
    }

    // Measured against the window: the control itself moves once swiped.
    // A second finger down is no swipe, and must not be measured from the first.
    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        var isSecondFinger = _pointer is not null && !ReferenceEquals(_pointer, e.Pointer);
        _pointer = e.Pointer;
        _start = isSecondFinger ? null : e.GetPosition(null);
    }

    private void End(IPointer pointer)
    {
        if (!ReferenceEquals(pointer, _pointer))
            return;
        _pointer = null;
        _start = null;
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        if (_start is not { } start || !ReferenceEquals(e.Pointer, _pointer))
            return;

        var moved = e.GetPosition(null) - start;
        if (Math.Max(Math.Abs(moved.X), Math.Abs(moved.Y)) < Threshold)
            return;

        _start = null;
        if (-moved.Y <= Math.Abs(moved.X) * DirectionRatio)
            return;

        // Taken from the button under the finger, which would click on release.
        e.Pointer.Capture(_host);
        e.Handled = true;
        _swiped();
    }
}
