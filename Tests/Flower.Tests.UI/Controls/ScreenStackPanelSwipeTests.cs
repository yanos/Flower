using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;

using Flower.Controls;
using Flower.Models;
using Flower.Services;
using Flower.Tests.TestSupport;
using Flower.ViewModels.Mobile;
using Flower.Views.Mobile.Screens;

using Xunit;

namespace Flower.Tests.Controls;

// docs/ARCHITECTURE-REVIEW.md §5.8 / §5.9: ScreenStackPanel's swipe state
// machine, driven through a shown headless window's real input pipeline
// rather than by calling its private handlers, so the two-stage detection
// (direction decided early at EarlyCommitThreshold, go/no-go decided on
// release at SwipeThreshold), the explicit pointer capture, and the live
// interactive drag are all exercised as gestures.
//
// The panel hosts real screen controls built from a real MobileMainViewModel
// (see MainViewModelHarness), because the interactive path only engages when
// there is genuinely something to reveal - PeekOneBack/PeekOneForward have to
// be real frames with real controls behind them.
[Collection("PlatformDataDirectory")]
public class ScreenStackPanelSwipeTests : PinnedDataDirectory
{
    private const double PanelWidth = 400;

    // Comfortably past EarlyCommitThreshold (18) and SwipeThreshold (60).
    private const double PastThreshold = 140;

    // Past EarlyCommitThreshold, so the gesture is recognised and captured,
    // but under SwipeThreshold, so release must cancel rather than commit.
    private const double UnderThreshold = 30;

    private sealed class Harness : IDisposable
    {
        public Window Window { get; }
        public ScreenStackPanel Panel { get; }
        public MobileMainViewModel Vm => _vm.Mobile;

        // Held so it can be disposed with the window: the MainViewModel this
        // mobile shell wraps starts a periodic log-push DispatcherTimer that
        // would otherwise keep ticking for the rest of the run - see
        // MainViewModelHarness.Parts.
        private readonly MainViewModelHarness.MobileParts _vm;
        private readonly ScreenStackWatch _stack;

        public Harness()
        {
            var tracks = Enumerable.Range(0, 8).Select(i => new Track
            {
                Title = $"Track {i}", Path = $"/music/{i}.mp3", Album = $"Album {i / 4}", Artists = "An Artist",
            }).ToList();

            _vm   = MainViewModelHarness.BuildMobile(new Library(tracks), new MainPlaylist(tracks));
            // Transparent (not null) background purely so the panel is
            // hit-testable here. In the app each screen paints its own opaque
            // AppBackgroundBrush, but that is an App.axaml resource and this
            // suite runs on a bare Application, so it resolves to nothing and
            // no pointer event would ever reach the panel. Nothing about the
            // gesture itself is changed by this - the panel's own handlers are
            // Tunnel with handledEventsToo, so they see the event either way.
            Panel = new ScreenStackPanel { DataContext = Vm, Background = Brushes.Transparent };
            Window = new Window { Width = PanelWidth, Height = 700, Content = Panel };
            Window.Show();
            Pump();
            _stack = new ScreenStackWatch(Panel);
        }

        public static void Pump(int milliseconds = 60)
        {
            using var cts = new CancellationTokenSource(milliseconds);
            Dispatcher.UIThread.MainLoop(cts.Token);
        }

        // SelectedTab's setter is private - navigation goes through the same
        // commands the View binds to, which is also what pushes history.
        public void SelectTab(MobileTab tab) =>
            _stack.Navigate(() => Vm.SelectTabCommand.Execute(tab.ToString()), $"never reached the {tab} tab",
                () => Vm.SelectedTab == tab);

        // Drives a navigation the same way tapping into an album does, so
        // there is a history entry to swipe back to. Waited out, so a gesture
        // never starts over an entrance still sliding in.
        public void DrillIn()
        {
            SelectTab(MobileTab.Albums);
            _stack.Navigate(() => Vm.SelectAlbumOrArtistCommand.Execute(MainViewModelHarness.AlbumKey(Vm, "Album 0")),
                "never drilled into the album", () => MainViewModelHarness.HasDrilledInto(Vm, "Album 0"));
        }

        // Waits out ScreenStackPanel's 280ms commit easing and the navigation
        // it ends in, or a cancelled swipe's spring back: the panel settles
        // after either. Not the AnimationClock going idle, which every other
        // animation in the process holds too.
        public void LetEasingFinish()
        {
            _stack.UntilAtRest();

            // Whatever that final callback posted.
            Pump();
        }

        // The track list actually hosted by the topmost (current) slot, or
        // null if that slot is hosting nothing - which is what an emptied
        // screen looks like, its header being the slot's own.
        public TrackListScreenView? CurrentTrackList() =>
            Panel.Children.LastOrDefault()?.GetLogicalDescendants().OfType<TrackListScreenView>().FirstOrDefault();

        // Several tests here assert what they came for partway through the
        // 280ms commit easing and return without waiting it out. That easing
        // holds a subscription on the process-wide AnimationClock, and nothing
        // pumps the dispatcher between tests, so it would go on ticking for the
        // rest of the assembly - and whichever test ran last would leave it
        // for HeadlessSessionWarmup's end-of-run backstop, failing the suite
        // with no failed test named.
        public void Dispose()
        {
            _stack.UntilAtRest();
            _stack.Dispose();
            Window.Close();
            _vm.Dispose();
        }
    }

    // ── Slot roles ────────────────────────────────────────────────────────────

    // A history entry naming the screen just landed on resolves, through
    // ScreenControlFactory's per-ScopeKey cache, to the very control that
    // screen is already using - and a Control has one visual parent, so
    // wrapping it as "one back" pulls it out of the current slot, which is
    // then left hosting nothing at all. The header survives (it belongs to the
    // slot), so what the user sees is a title and a back arrow over an empty
    // screen. Reached in ordinary use by tapping the Now Playing sheet's album
    // art while already on that album - and again on the way back out, the
    // duplicate having moved to the forward stack.
    [AvaloniaFact]
    public void A_history_entry_for_the_current_screen_does_not_empty_it()
    {
        using var h = new Harness();
        h.DrillIn();
        Assert.NotNull(h.CurrentTrackList());

        // Drilling into the album already being shown - the shape of the
        // duplicate, without depending on which caller produced it. Waited
        // out rather than pumped for a fixed 60ms, which a CI iOS simulator
        // under the interpreter can spend still mid-transition, with the
        // destination not yet in the top slot.
        h.Vm.SelectAlbumOrArtistCommand.Execute(MainViewModelHarness.AlbumKey(h.Vm, "Album 0"));
        h.LetEasingFinish();

        var trackList = h.CurrentTrackList();
        Assert.NotNull(trackList);
        Assert.NotEmpty(trackList!.DisplayRows);
    }

    // The same duplicate on the forward stack, which is where going back puts
    // it.
    [AvaloniaFact]
    public void Going_back_past_a_duplicate_leaves_the_destination_intact()
    {
        using var h = new Harness();
        h.DrillIn();
        h.Vm.SelectAlbumOrArtistCommand.Execute(MainViewModelHarness.AlbumKey(h.Vm, "Album 0"));
        h.LetEasingFinish();

        h.Vm.BackCommand.Execute(null);
        h.LetEasingFinish();

        var trackList = h.CurrentTrackList();
        Assert.NotNull(trackList);
        Assert.NotEmpty(trackList!.DisplayRows);
    }

    // ── Direction detection ───────────────────────────────────────────────────

    // ── Interactive (reveal) swipes ───────────────────────────────────────────

    // ── Discrete (tab-paging) swipes ──────────────────────────────────────────
}
