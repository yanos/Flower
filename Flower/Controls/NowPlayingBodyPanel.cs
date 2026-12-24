using System;

using Avalonia;
using Avalonia.Controls;

namespace Flower.Controls;

// The now-playing sheet's body: album art and everything else, stacked when the
// phone is upright and side by side when it is turned. Two children in order -
// the art first, the controls second - and no properties of its own.
//
// It is a panel rather than a couple of Grid.Row/Grid.Column assignments flipped
// from a Bounds handler, because that flip runs inside the layout pass it is
// reacting to: setting a layout property there invalidates the ancestor being
// arranged, which schedules the pass that raises the same notification again.
// Deciding here instead makes the layout a pure function of the space the
// panel is given and the height the controls ask for, so measure and arrange
// agree by construction and there is nothing to re-enter.
//
// Upright, the controls are measured first and the art gets what they leave: on
// a small phone, or with large text, it is the cover that shrinks, never Play
// that ends up under the tab bar.
public class NowPlayingBodyPanel : Panel
{
    // Past this much wider than tall, the art moves to the side. Comfortably
    // above 1 so a nearly-square window - a resized desktop, a tablet in a
    // split view - stays in the layout it was already in rather than sitting on
    // the boundary.
    private const double LandscapeAspect = 1.2;

    // The width of a phone inside the sheet's 24px margins - the design gives
    // the art the screen - and no bigger, so a tablet or a tall desktop window
    // does not blow it up past that. Landscape is capped the same way.
    private const double MaxArtSide = 354;

    // Between the art and the controls beside it.
    private const double LandscapeGap = 24;

    // Upright: above the art, clear of the back button, and below it.
    private const double PortraitArtTop = 12;
    private const double PortraitGap = 12;

    // What the controls need at the width they were last measured at.
    private double _contentHeight;

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Children.Count < 2)
            return base.MeasureOverride(availableSize);

        // An unconstrained pass (a scroll viewer, a sheet measured before it is
        // placed) has no short edge to size the art off, so fall back to the
        // portrait shape at its natural size.
        var width = double.IsInfinity(availableSize.Width) ? MaxArtSide : availableSize.Width;
        var size = new Size(width, availableSize.Height);

        // Never at the height they are then given: held to that, controls that
        // grow (a longer title, larger text) would report no change, and the
        // art would not be told to make room.
        var landscape = IsLandscape(size);
        if (!landscape)
        {
            Children[1].Measure(new Size(width, double.PositiveInfinity));
            _contentHeight = Children[1].DesiredSize.Height;
        }

        var (art, content) = Slots(size);
        Children[0].Measure(art.Size);
        if (landscape)
            Children[1].Measure(content.Size);

        if (double.IsInfinity(availableSize.Width) || double.IsInfinity(availableSize.Height))
            return new Size(width, content.Y + _contentHeight);

        return availableSize;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Children.Count < 2)
            return base.ArrangeOverride(finalSize);

        var (art, content) = Slots(finalSize);
        Children[0].Arrange(art);
        Children[1].Arrange(content);
        return finalSize;
    }

    private static bool IsLandscape(Size size) =>
        !double.IsInfinity(size.Height) && size.Width > size.Height * LandscapeAspect;

    // The one place the layout is decided, so measure and arrange cannot disagree.
    private (Rect Art, Rect Content) Slots(Size size)
    {
        if (IsLandscape(size))
        {
            var side = Math.Max(0, Math.Min(Math.Min(size.Height, MaxArtSide), size.Width / 2));
            var contentWidth = Math.Max(0, size.Width - side - LandscapeGap);

            // Centred on the short edge: the square only fills the height while
            // the sheet is shorter than the cap.
            var top = Math.Max(0, (size.Height - side) / 2);
            return (new Rect(0, top, side, side),
                    new Rect(side + LandscapeGap, 0, contentWidth, size.Height));
        }

        var room = size.Height - PortraitArtTop - PortraitGap - _contentHeight;
        var portraitSide = Math.Max(0, Math.Min(Math.Min(size.Width, MaxArtSide), room));
        var contentTop = PortraitArtTop + portraitSide + PortraitGap;
        var contentHeight = double.IsInfinity(size.Height)
            ? double.PositiveInfinity
            : Math.Max(0, size.Height - contentTop);

        return (new Rect((size.Width - portraitSide) / 2, PortraitArtTop, portraitSide, portraitSide),
                new Rect(0, contentTop, size.Width, contentHeight));
    }
}
