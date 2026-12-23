using System;

using Avalonia;
using Avalonia.Controls;

namespace Flower.Controls;

/// <summary>
/// Two children side by side, the second at a fixed width, or one above the
/// other where there is no room for that.
/// </summary>
public class TwoColumns : Panel
{
    public double SideWidth { get; set; } = 360;
    public double ColumnSpacing { get; set; }
    public double RowSpacing { get; set; }

    // Narrower than this the first is no use beside the second.
    private const double LeastMainWidth = 400;

    private bool FitsBeside(double width) => width >= SideWidth + ColumnSpacing + LeastMainWidth;

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Children is not [var main, var side])
            return base.MeasureOverride(availableSize);

        if (FitsBeside(availableSize.Width))
        {
            main.Measure(availableSize.WithWidth(availableSize.Width - SideWidth - ColumnSpacing));
            side.Measure(availableSize.WithWidth(SideWidth));
            return new Size(availableSize.Width, Math.Max(main.DesiredSize.Height, side.DesiredSize.Height));
        }

        main.Measure(availableSize);
        side.Measure(availableSize);
        return new Size(
            Math.Max(main.DesiredSize.Width, side.DesiredSize.Width),
            main.DesiredSize.Height + RowSpacing + side.DesiredSize.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Children is not [var main, var side])
            return base.ArrangeOverride(finalSize);

        if (FitsBeside(finalSize.Width))
        {
            main.Arrange(new Rect(0, 0, finalSize.Width - SideWidth - ColumnSpacing, main.DesiredSize.Height));
            side.Arrange(new Rect(finalSize.Width - SideWidth, 0, SideWidth, side.DesiredSize.Height));
            return finalSize;
        }

        main.Arrange(new Rect(0, 0, finalSize.Width, main.DesiredSize.Height));
        side.Arrange(new Rect(0, main.DesiredSize.Height + RowSpacing, finalSize.Width, side.DesiredSize.Height));
        return finalSize;
    }
}
