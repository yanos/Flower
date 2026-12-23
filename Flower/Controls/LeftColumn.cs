using System;

using Avalonia;
using Avalonia.Controls;

namespace Flower.Controls;

/// <summary>
/// Gives its child the width there is up to a limit, at the left. MaxWidth on
/// something stretched centres it instead.
/// </summary>
public class LeftColumn : Decorator
{
    public double MaxColumnWidth { get; set; } = double.PositiveInfinity;

    protected override Size MeasureOverride(Size availableSize)
    {
        Child?.Measure(availableSize.WithWidth(Math.Min(availableSize.Width, MaxColumnWidth)));
        return Child?.DesiredSize ?? default;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Child?.Arrange(new Rect(finalSize.WithWidth(Math.Min(finalSize.Width, MaxColumnWidth))));
        return finalSize;
    }
}
