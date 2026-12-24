using System;

using Avalonia;
using Avalonia.Controls;

namespace Flower.Controls;

// A heading and its row of buttons: side by side, the buttons at the right
// edge, while the whole heading fits beside them; otherwise the heading on a
// line of its own, trimmed to the width if it must be, and the buttons under
// it across the width, for a toolbar that keeps some of itself at the right.
// The desktop artist's name, whose length is anybody's, over Play, Shuffle and
// Download, with Sort and the filter at the right. Two children, heading first.
public class TitleToolbarPanel : Panel
{
    public static readonly StyledProperty<double> SpacingProperty =
        AvaloniaProperty.Register<TitleToolbarPanel, double>(nameof(Spacing), 16);

    public double Spacing
    {
        get => GetValue(SpacingProperty);
        set => SetValue(SpacingProperty, value);
    }

    // Between the two when one is above the other; Spacing unless set.
    public static readonly StyledProperty<double> StackedSpacingProperty =
        AvaloniaProperty.Register<TitleToolbarPanel, double>(nameof(StackedSpacing), double.NaN);

    public double StackedSpacing
    {
        get => GetValue(StackedSpacingProperty);
        set => SetValue(StackedSpacingProperty, value);
    }

    // The width beside the buttons a heading that can wrap or trim makes do
    // with before they go under it. By default it has to fit whole.
    public static readonly StyledProperty<double> MinTitleWidthProperty =
        AvaloniaProperty.Register<TitleToolbarPanel, double>(nameof(MinTitleWidth), double.PositiveInfinity);

    public double MinTitleWidth
    {
        get => GetValue(MinTitleWidthProperty);
        set => SetValue(MinTitleWidthProperty, value);
    }

    private bool _stacked;

    static TitleToolbarPanel()
    {
        AffectsMeasure<TitleToolbarPanel>(SpacingProperty, StackedSpacingProperty, MinTitleWidthProperty);
    }

    private double GapBelowTitle => double.IsNaN(StackedSpacing) ? Spacing : StackedSpacing;

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Children.Count < 2)
            return base.MeasureOverride(availableSize);

        var title = Children[0];
        var toolbar = Children[1];
        toolbar.Measure(Size.Infinity);
        title.Measure(Size.Infinity);

        var width = availableSize.Width;
        var besideToolbar = Math.Max(0, width - Spacing - toolbar.DesiredSize.Width);
        _stacked = Math.Min(title.DesiredSize.Width, MinTitleWidth) > besideToolbar;
        if (!_stacked)
        {
            if (title.DesiredSize.Width > besideToolbar)
                title.Measure(new Size(besideToolbar, double.PositiveInfinity));
            return new Size(Math.Min(width, title.DesiredSize.Width + Spacing + toolbar.DesiredSize.Width),
                Math.Max(title.DesiredSize.Height, toolbar.DesiredSize.Height));
        }

        title.Measure(new Size(width, double.PositiveInfinity));
        toolbar.Measure(new Size(width, double.PositiveInfinity));
        return new Size(Math.Min(width, Math.Max(title.DesiredSize.Width, toolbar.DesiredSize.Width)),
            title.DesiredSize.Height + GapBelowTitle + toolbar.DesiredSize.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Children.Count < 2)
            return base.ArrangeOverride(finalSize);

        var title = Children[0];
        var toolbar = Children[1];
        if (_stacked)
        {
            title.Arrange(new Rect(0, 0, finalSize.Width, title.DesiredSize.Height));
            toolbar.Arrange(new Rect(0, title.DesiredSize.Height + GapBelowTitle,
                finalSize.Width, toolbar.DesiredSize.Height));
            return finalSize;
        }

        // The whole height for both, so each child's VerticalAlignment holds.
        title.Arrange(new Rect(0, 0,
            Math.Max(0, finalSize.Width - toolbar.DesiredSize.Width - Spacing), finalSize.Height));
        toolbar.Arrange(new Rect(finalSize.Width - toolbar.DesiredSize.Width, 0,
            toolbar.DesiredSize.Width, finalSize.Height));
        return finalSize;
    }
}
