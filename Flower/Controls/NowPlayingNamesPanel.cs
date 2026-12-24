using System;

using Avalonia;
using Avalonia.Controls;

namespace Flower.Controls;

// Now Playing's names: the title first, the star last, and between them the
// lines under the title. The title is centred while there is room for the
// star just after it; past that it moves left, and wraps or is cut short only
// when the two together are wider than the panel.
//
// The star is the last child so that it is drawn over the lines: their touch
// areas reach up beside the title, and its own has to win there.
public class NowPlayingNamesPanel : Panel
{
    private const double Spacing = 2;

    // Onto the capitals' centre: a line leaves room below them for descenders.
    private const double StarLift = 4;

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Children.Count < 2)
            return base.MeasureOverride(availableSize);

        var star = Children[^1];
        star.Measure(Size.Infinity);
        var title = Children[0];
        title.Measure(new Size(Math.Max(0, availableSize.Width - star.DesiredSize.Width), double.PositiveInfinity));

        var width = title.DesiredSize.Width + star.DesiredSize.Width;
        var height = title.DesiredSize.Height;
        for (var i = 1; i < Children.Count - 1; i++)
        {
            var line = Children[i];
            line.Measure(new Size(availableSize.Width, double.PositiveInfinity));
            if (!line.IsVisible)
                continue;
            width = Math.Max(width, line.DesiredSize.Width);
            height += Spacing + line.DesiredSize.Height;
        }

        // As wide as the panel is allowed, when it is bounded, so everything
        // has the whole width to centre in.
        return new Size(double.IsInfinity(availableSize.Width) ? width : availableSize.Width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Children.Count < 2)
            return base.ArrangeOverride(finalSize);

        var title = Children[0];
        var star = Children[^1];
        var (starWidth, starHeight) = star.DesiredSize;
        var titleHeight = title.DesiredSize.Height;
        var titleWidth = Math.Min(title.DesiredSize.Width, Math.Max(0, finalSize.Width - starWidth));
        var x = Math.Max(0, Math.Min((finalSize.Width - titleWidth) / 2, finalSize.Width - starWidth - titleWidth));
        title.Arrange(new Rect(x, 0, titleWidth, titleHeight));
        star.Arrange(new Rect(x + titleWidth, (titleHeight - starHeight) / 2 - StarLift, starWidth, starHeight));

        var y = titleHeight;
        for (var i = 1; i < Children.Count - 1; i++)
        {
            var line = Children[i];
            if (!line.IsVisible)
                continue;
            y += Spacing;
            line.Arrange(new Rect(0, y, finalSize.Width, line.DesiredSize.Height));
            y += line.DesiredSize.Height;
        }
        return finalSize;
    }
}
