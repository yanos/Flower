using System;
using System.Collections.Generic;
using System.Linq;

using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.VisualTree;

using Flower.Platform;
using Flower.Services;

namespace Flower.Controls;

// Opens and closes the albums under a page's rows of covers
// (AlbumExpansionCard), and scrolls the page so the one opening shows whole,
// with Gap to spare under it - but never so far that its cover leaves the top:
// an album with more songs than the page holds stops with its cover at the top
// and the rest a scroll away. Nothing scrolls when the songs already fit, and a
// cover partly above the top is brought down into view. The Albums grid's
// (AlbumGridView) and Home's (HomeView).
//
// One motion moves all of it: each frame sizes the cards, lays the page out,
// and only then places the scroll, from where the row really is. Cards that
// animated themselves beside a scroll on a clock of its own drifted from it,
// and the cover clicked wavered with a card closing above it.
public sealed class ExpansionReveal
{
    // Room left between an opened album's songs and the foot of the page -
    // the player bar, when the playback controls are at the bottom.
    private const double Gap = 24;

    private static readonly TimeSpan OpenDuration = TimeSpan.FromMilliseconds(380);
    private static readonly TimeSpan CloseDuration = TimeSpan.FromMilliseconds(260);

    // Eased in as well as out: the page can have most of its height to travel,
    // and a start at full speed reads as a jump.
    private static readonly SplineEasing Ease = new(0.3, 0, 0.15, 1);

    // The most one frame moves things on by. The frame that first draws an
    // album is a slow one, and is not to swallow the start of its opening.
    private static readonly TimeSpan LongestStep = TimeSpan.FromMilliseconds(34);

    private readonly ScrollViewer _scroller;
    private IDisposable? _ticking;
    private List<Moving> _cards = new();
    private TimeSpan _duration;
    private TimeSpan _lastTick;
    private TimeSpan _played;

    // The row the album is opening in, and the scroll: where it started, how
    // far it goes, and where it was last put.
    private Visual? _row;
    private double _rowTop;
    private double _from;
    private double _by;
    private double _placed;
    // The user has scrolled since: the row is still held against a card
    // closing above it, but the page is theirs.
    private bool _released;

    // A card, the row it is showing, and how much of it shows at either end.
    private sealed record Moving(AlbumExpansionCard Card, object? Shows, double From, double To)
    {
        // Handed another row since, which the card has shown as it should be.
        public bool IsCurrent => ReferenceEquals(Card.DataContext, Shows);
    }

    // For a test to step by hand.
    internal AnimationClock? ClockOverride { get; set; }

    public ExpansionReveal(ScrollViewer scroller)
    {
        _scroller = scroller;
        // Off the page there are no frames worth waiting for.
        _scroller.DetachedFromVisualTree += (_, _) => Finish();
    }

    public bool IsRunning => _ticking != null;

    // Takes every card from however much of it shows now to open or closed, as
    // its row says, picking up a motion already under way where it is. Called
    // before the page is laid out with the change, so that a card swapping one
    // album for another in the same row still has the height it is leaving.
    public void Run()
    {
        Stop();

        var from = _scroller.Offset.Y;
        var cards = _scroller.GetVisualDescendants().OfType<AlbumExpansionCard>()
            .Where(c => c.IsOpen || c.Reveal > 0)
            .Select(c => (Card: c, Height: c.CurrentHeight))
            .ToList();
        // The cards measure to the albums they have just been handed.
        _scroller.UpdateLayout();

        _cards = new List<Moving>();
        foreach (var (card, height) in cards)
        {
            var start = card.FullHeight > 0 ? height / card.FullHeight : 0;
            _cards.Add(new Moving(card, card.DataContext, start, card.IsOpen ? 1 : 0));
            card.Reveal = start;
        }
        _scroller.UpdateLayout();
        // The page may have been too short for its scroll in between.
        _scroller.Offset = _scroller.Offset.WithY(from);
        _scroller.UpdateLayout();

        _from = _placed = _scroller.Offset.Y;
        PlanScroll();

        if (_by == 0 && _cards.All(c => Math.Abs(c.From - c.To) < 0.001))
        {
            Show(1);
            return;
        }
        if (ReducedMotion.IsOn || !_scroller.IsEffectivelyVisible)
        {
            Finish();
            return;
        }

        _duration = _row != null ? OpenDuration : CloseDuration;
        _played = _lastTick = TimeSpan.Zero;
        _ticking = (ClockOverride ?? AnimationClock.Current).Subscribe(Tick);
    }

    // Goes straight to the end of whatever is under way.
    public void Finish()
    {
        Stop();
        Show(1);
        _cards.Clear();
        _row = null;
    }

    private void Stop()
    {
        _ticking?.Dispose();
        _ticking = null;
    }

    private void PlanScroll()
    {
        _released = false;
        _by = 0;
        _row = null;
        // The covers and their card share a panel (AlbumGridRowControl,
        // HomeView), whose top is the covers'.
        if (_cards.FirstOrDefault(c => c.To > 0)?.Card is not { } opening
            || opening.GetVisualParent() is not { } row
            || row.TranslatePoint(default, _scroller) is not { } at
            || TopOf(row) is not { } top)
            return;
        _row = row;
        _rowTop = top;

        // Where the row's top will be in the page once whatever closes above
        // it has; where the page would sit for the cover to stay where it was
        // clicked; and from there, the least scroll that shows the songs whole
        // but not past the cover, nor past the end of the page.
        var closing = _cards.Where(c => c.To == 0).ToList();
        var above = closing.Where(c => TopOf(c.Card) < top).Sum(c => c.Card.CurrentHeight);
        var final = _from + at.Y - above;
        var held = _from - above;
        var bottom = final + opening.Bounds.Top + opening.FullHeight + Gap;
        var end = _scroller.Extent.Height - closing.Sum(c => c.Card.CurrentHeight) + opening.FullHeight - opening.CurrentHeight;
        var target = Math.Min(Math.Max(held, bottom - _scroller.Viewport.Height), final);
        target = Math.Max(0, Math.Min(target, end - _scroller.Viewport.Height));
        _by = Math.Abs(target - held) < 0.5 ? 0 : target - held;
    }

    // How far down the page something is, whatever the page is scrolled to.
    private double? TopOf(Visual visual) =>
        _scroller.Content is Visual page ? visual.TranslatePoint(default, page)?.Y : null;

    private void Tick(TimeSpan elapsed)
    {
        var step = elapsed - _lastTick;
        _lastTick = elapsed;
        _played += step < LongestStep ? step : LongestStep;
        if (_played >= _duration)
            Finish();
        else
            Show(Ease.Ease(_played / _duration));
    }

    private void Show(double progress)
    {
        // Somebody else moved the page: the wheel, its scroll bar, a key.
        if (Math.Abs(_scroller.Offset.Y - _placed) > 0.5)
            _released = true;

        var before = _released && _row != null ? TopOf(_row) : null;
        foreach (var moving in _cards)
        {
            if (moving.IsCurrent)
                moving.Card.Reveal = moving.From + (moving.To - moving.From) * progress;
        }
        _scroller.UpdateLayout();

        if (_row != null && _cards.Any(c => c.To > 0 && c.IsCurrent) && TopOf(_row) is { } top)
        {
            var y = _released
                ? _scroller.Offset.Y + top - (before ?? top)
                : _from + top - _rowTop + _by * progress;
            _scroller.Offset = _scroller.Offset.WithY(y);
        }
        _placed = _scroller.Offset.Y;
    }
}
