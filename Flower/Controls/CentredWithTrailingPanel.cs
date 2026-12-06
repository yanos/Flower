using System;

using Avalonia;
using Avalonia.Controls;

namespace Flower.Controls;

// A centred line with something just after it: Now Playing's title and its
// star. Two children in order, the line and then what follows it. The line is
// centred on the panel while there is room for that; past that it moves left
// just enough to keep what follows on screen, and is cut short only when the
// two together are wider than the panel. A DockPanel with an empty slot on the
// left kept the title centred but cut it short a slot's width too early.
public class CentredWithTrailingPanel : Panel
{
    protected override Size MeasureOverride(Size availableSize)
    {
        if (Children.Count < 2)
            return base.MeasureOverride(availableSize);
        var trailing = Children[1];
        trailing.Measure(availableSize);
        var trailingWidth = trailing.IsVisible ? trailing.DesiredSize.Width : 0;
        var line = Children[0];
        line.Measure(new Size(Math.Max(0, availableSize.Width - trailingWidth), availableSize.Height));

        // As wide as the panel is allowed, when it is bounded, so the line has
        // the whole width to centre in.
        var width = double.IsInfinity(availableSize.Width)
            ? line.DesiredSize.Width + trailingWidth
            : availableSize.Width;
        return new Size(width, Math.Max(line.DesiredSize.Height, trailing.DesiredSize.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Children.Count < 2)
            return base.ArrangeOverride(finalSize);
        var line = Children[0];
        var trailing = Children[1];
        var trailingWidth = trailing.IsVisible ? trailing.DesiredSize.Width : 0;
        var lineWidth = Math.Min(line.DesiredSize.Width, Math.Max(0, finalSize.Width - trailingWidth));
        var x = Math.Max(0, Math.Min((finalSize.Width - lineWidth) / 2, finalSize.Width - trailingWidth - lineWidth));

        line.Arrange(new Rect(x, 0, lineWidth, finalSize.Height));
        trailing.Arrange(new Rect(x + lineWidth, 0, trailingWidth, finalSize.Height));
        return finalSize;
    }
}
