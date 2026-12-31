using System;
using System.Windows.Input;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

using Flower.Controls;
using Flower.Services;

using Xunit;

namespace Flower.Tests.Controls;

// Mobile's sheets arrive and leave by sliding, rather than blinking in and out
// of existence - see SlidingSheet, and MobileMainView.axaml where every sheet is
// wrapped in one. Two shapes, animated differently: a full-bleed sheet slides
// whole, while a card over a dimmed backdrop slides only the card (its own
// height, not the screen's) and fades the backdrop in behind it.
//
// Driven by a hand-stepped AnimationClock rather than by parking the dispatcher
// for the length of a real 280ms animation - the headless session has one
// dispatcher thread and every other test waits behind whoever holds it, so a
// suite of sheet animations run in real time is several wall-clock seconds
// charged to tests that have nothing to do with sheets.
public class SlidingSheetTests
{
    private const double Width = 400;
    private const double Height = 700;
    private const double CardHeight = 200;

    private sealed class Host
    {
        public required Window Window { get; init; }
        public required SlidingSheet Sheet { get; init; }
        public required Action Advance { get; init; }

        // One whole gesture across the middle of the sheet: press, drag by `dx`
        // in a few steps, release. Driven through the window's real input
        // pipeline rather than by calling the sheet's private handlers, so the
        // two-stage detection and the pointer capture are exercised as a
        // gesture - same shape as ScreenStackPanelSwipeTests.
        public void Swipe(double dx, double y = 400)
        {
            const double startX = 200;
            Window.MouseDown(new Point(startX, y), MouseButton.Left);
            for (var i = 1; i <= 4; i++)
                Window.MouseMove(new Point(startX + dx * i / 4, y), RawInputModifiers.LeftMouseButton);
            Window.MouseUp(new Point(startX + dx, y), MouseButton.Left);
            Settle();
        }

        // Time passing with no dispatcher job allowed to run in between.
        public required Action Tick { get; init; }

        // Lets the layout pass and the Loaded-priority job SlidingSheet.Open
        // posts for a card actually run - both are ordinary dispatcher jobs.
        public static void Settle() => Dispatcher.UIThread.RunJobs();

    }

    // A host the sheet fills, so its slide distance comes from a real arranged
    // width/height - the sheet's own Bounds are still zero at the moment it
    // opens, being hidden until then.
    private static Host Show(
        SheetEntrance entrance = SheetEntrance.FromRight,
        bool withCard = false,
        ICommand? dismiss = null,
        bool withSlider = false,
        bool reduceMotion = false)
    {
        // Said here rather than left to the machine, whose own setting the
        // sheet would otherwise follow: CI's Windows has animations off.
        var before = PlatformAccessibility.Current;
        PlatformAccessibility.Current = new Motion(reduceMotion);

        Control? card = null;
        Control content;
        if (withCard)
        {
            card = new Border
            {
                Height = CardHeight,
                VerticalAlignment = VerticalAlignment.Bottom,
                Background = Brushes.Black,
            };
            SlidingSheet.SetIsCard(card, true);
            content = new Grid
            {
                // The dimmed backdrop the real card sheets paint, which must
                // stay put while the card slides over it.
                Children = { new Border { Background = Brushes.Gray }, card },
            };
        }
        else if (withSlider)
        {
            // Now Playing's seek bar, in the one respect that matters here: a
            // control dragged horizontally, across the middle of a sheet that
            // is itself dismissed by a horizontal drag.
            content = new Grid
            {
                Background = Brushes.Black,
                Children =
                {
                    new Slider
                    {
                        Height = 40,
                        VerticalAlignment = VerticalAlignment.Top,
                        Minimum = 0,
                        Maximum = 1,
                        // A minimal template purely so the slider has a visual
                        // to be hit at all: this suite runs on a bare
                        // Application with no Fluent theme, and an untemplated
                        // control is not hit-testable, so without it the press
                        // below lands on the sheet's own content instead and
                        // the test proves nothing.
                        Template = new FuncControlTemplate<Slider>((_, _) =>
                            new Border { Background = Brushes.Gray }),
                    },
                },
            };
        }
        else
        {
            content = new Border { Background = Brushes.Black };
        }

        var now = TimeSpan.Zero;
        var clock = new AnimationClock(() => now);
        var sheet = new SlidingSheet
        {
            Entrance = entrance, Content = content, ClockOverride = clock, DismissCommand = dismiss,
        };
        var window = new Window { Width = Width, Height = Height, Content = new Panel { Children = { sheet } } };
        window.Closed += (_, _) => PlatformAccessibility.Current = before;
        window.Show();
        Host.Settle();

        return new Host
        {
            Window = window,
            Sheet = sheet,
            // Advance past the easing so visibility and dismissal settle.
            Advance = () =>
            {
                Host.Settle();
                now += TimeSpan.FromMilliseconds(400);
                clock.TickForTest();
                Host.Settle();
            },
            Tick = () =>
            {
                now += TimeSpan.FromMilliseconds(400);
                clock.TickForTest();
            },
        };
    }

    // Reopening mid-close must cancel the close outright - the pending
    // "hide it now" is the one thing that could take a sheet the user just
    // asked for straight back off screen.
    [AvaloniaFact]
    public void Reopening_mid_close_cancels_the_hide()
    {
        var host = Show();
        try
        {
            Assert.False(host.Sheet.IsVisible);
            host.Sheet.IsOpen = true;
            host.Advance();
            host.Sheet.IsOpen = false;

            // Deliberately no Advance between these two: the close is still in
            // flight, which is the case under test.
            host.Sheet.IsOpen = true;
            host.Advance();

            Assert.True(host.Sheet.IsVisible);
        }
        finally
        {
            host.Window.Close();
        }
    }

    private sealed class Motion(bool reduced) : IAccessibilitySettings
    {
        public double TextScale => 1;
        public bool ReduceMotion => reduced;
        public event EventHandler? Changed { add { } remove { } }
    }

    // No time passes here: the clock is never stepped.
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void With_reduced_motion_a_sheet_opens_and_closes_at_once(bool withCard)
    {
        var host = Show(withCard: withCard, reduceMotion: true);
        try
        {
            host.Sheet.IsOpen = true;
            Host.Settle();
            Assert.True(host.Sheet.IsVisible);
            Assert.Equal(1, host.Sheet.Opacity);
            Assert.Equal(!withCard, host.Sheet.IsCovering);

            host.Sheet.IsOpen = false;
            Assert.False(host.Sheet.IsVisible);
        }
        finally
        {
            host.Window.Close();
        }
    }

    // ── Swipe to dismiss ──────────────────────────────────────────────────
    //
    // A full-bleed sheet that arrived from the right is a pushed screen with a
    // back arrow (Settings, Now Playing), and every pushed screen in this app
    // goes back to a finger as well as to the arrow - see ScreenStackPanel,
    // which owns the identical gesture for the screens underneath these sheets.
    // The gesture commits by running the sheet's own DismissCommand, which is
    // the very command its back arrow is bound to.

    // Comfortably past both EarlyCommitThreshold (18) and SwipeThreshold (60).
    private const double PastThreshold = 140;

    // Past EarlyCommitThreshold, so the gesture is recognised and the sheet
    // follows the finger, but under SwipeThreshold, so release must spring it
    // back rather than dismiss.
    private const double UnderThreshold = 30;

    private sealed class RecordingCommand(Action? onExecute = null) : ICommand
    {
        public int Executions { get; private set; }

        // Never raised: this command's availability never changes, and ICommand
        // requires the event either way.
#pragma warning disable CS0067
        public event EventHandler? CanExecuteChanged;
#pragma warning restore CS0067

        public bool CanExecute(object? parameter) => true;

        public void Execute(object? parameter)
        {
            Executions++;
            onExecute?.Invoke();
        }
    }

    // IsCovering is what MobileMainView stops drawing everything under a
    // sheet by, so it has to be true only while nothing under it can show:
    // open and still. Not while it slides in, not from the moment it starts
    // to leave, and not while a finger has it dragged aside.
    [AvaloniaFact]
    public void A_full_bleed_sheet_covers_only_while_it_is_open_and_still()
    {
        var host = Show(dismiss: new RecordingCommand());
        try
        {
            host.Sheet.IsOpen = true;
            Host.Settle();
            Assert.False(host.Sheet.IsCovering);

            host.Advance();
            Assert.True(host.Sheet.IsCovering);

            host.Window.MouseDown(new Point(100, 400), MouseButton.Left);
            host.Window.MouseMove(new Point(140, 400), RawInputModifiers.LeftMouseButton);
            Assert.False(host.Sheet.IsCovering);
            host.Window.MouseUp(new Point(140, 400), MouseButton.Left);
            Host.Settle();
            Assert.False(host.Sheet.IsCovering);

            host.Advance();
            Assert.True(host.Sheet.IsCovering);

            host.Sheet.IsOpen = false;
            Assert.False(host.Sheet.IsCovering);
        }
        finally
        {
            host.Window.Close();
        }
    }

    // ── A card, swiped down ─────────────────────────────────────────────────

    private static void SwipeDown(Host host, double fromY, double dy)
    {
        host.Window.MouseDown(new Point(200, fromY), MouseButton.Left);
        for (var i = 1; i <= 4; i++)
            host.Window.MouseMove(new Point(200, fromY + dy * i / 4), RawInputModifiers.LeftMouseButton);
        host.Window.MouseUp(new Point(200, fromY + dy), MouseButton.Left);
        Host.Settle();
    }

    // From the card itself; the dimming behind it is a button of its own.
    [AvaloniaTheory]
    [InlineData(520, 120, 1)]
    [InlineData(520, 30, 0)]
    [InlineData(100, 120, 0)]
    public void A_card_swiped_down_far_enough_runs_its_dismiss(double fromY, double dy, int dismissals)
    {
        var dismiss = new RecordingCommand();
        var host = Show(SheetEntrance.FromBottom, withCard: true, dismiss: dismiss);
        try
        {
            host.Sheet.IsOpen = true;
            Host.Settle();
            host.Advance();

            SwipeDown(host, fromY, dy);

            Assert.Equal(dismissals, dismiss.Executions);
        }
        finally
        {
            host.Window.Close();
        }
    }
}
