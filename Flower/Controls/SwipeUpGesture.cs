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

    public SwipeUpGesture(InputElement host, Action swiped)
    {
        _host = host;
        _swiped = swiped;

        // Tunnel, so the buttons inside do not keep the press to themselves.
        host.AddHandler(InputElement.PointerPressedEvent, OnPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        host.AddHandler(InputElement.PointerMovedEvent, OnMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        host.AddHandler(InputElement.PointerReleasedEvent, (_, _) => _start = null, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    // Measured against the window: the control itself moves once swiped.
    private void OnPressed(object? sender, PointerPressedEventArgs e) => _start = e.GetPosition(null);

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        if (_start is not { } start)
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
