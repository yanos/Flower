using System;
using System.Linq;

using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Flower.Controls;

namespace Flower.Tests.TestSupport;

// Waits out a mobile navigation on the screen stack's own word that it has
// stopped (ScreenStackPanel.Moving, then Settled), not on a fixed pump or on
// the process-wide AnimationClock going idle. A fixed pump is a clock a slow
// iOS simulator outruns: PlaylistScreenTests tapped a header still sliding in,
// and the press landed beside the button. The clock is shared with every
// spinner and every other test's easing, so idle there is not idle here.
//
// Subscribe before the first navigation: a slide already under way when this
// is made is not seen.
public sealed class ScreenStackWatch : IDisposable
{
    private readonly ScreenStackPanel _panel;
    private int _settled;
    private bool _moving;

    public ScreenStackWatch(ScreenStackPanel panel)
    {
        _panel = panel;
        _panel.Moving += OnMoving;
        _panel.Settled += OnSettled;
    }

    public ScreenStackWatch(Window window)
        : this(window.GetVisualDescendants().OfType<ScreenStackPanel>().Single())
    {
    }

    // Runs a navigation and waits until the screen it lands on is at rest.
    // `landed` is for a drill-in, which navigates only once its rows have been
    // rebuilt on the pool: until then the stack settles on what it showed before.
    // Somewhere it already was raises no navigation, so nothing settles.
    public void Navigate(Action navigate, string because, Func<bool>? landed = null)
    {
        var before = _settled;
        var alreadyThere = landed?.Invoke() == true;
        navigate();
        UiWait.Settle(() => (_settled > before || alreadyThere) && !_moving && (landed?.Invoke() ?? true), because);
        Laid();
    }

    // Until nothing is sliding: after a gesture, and before a window closes,
    // since an easing still in flight would outlive it.
    public void UntilAtRest()
    {
        UiWait.Settle(() => !_moving, "the screen stack never came to rest");
        Laid();
    }

    // A cut settles inside the navigation itself, before any layout pass, so
    // what a test reads next would otherwise be where the last screen was.
    private void Laid()
    {
        Dispatcher.UIThread.RunJobs();
        _panel.UpdateLayout();
    }

    public void Dispose()
    {
        _panel.Moving -= OnMoving;
        _panel.Settled -= OnSettled;
    }

    private void OnMoving(object? sender, EventArgs e) => _moving = true;

    private void OnSettled(object? sender, EventArgs e)
    {
        _moving = false;
        _settled++;
    }
}
