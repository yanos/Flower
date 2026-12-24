using System;

using Avalonia;
using Avalonia.Controls;

namespace Flower.Controls;

// An album's songs, down one column or two: the first half down the first,
// the rest down the second. How many is AlbumTrackList's to say.
public sealed class TrackColumnsPanel : Panel
{
    public const double Gap = 32;

    public static readonly StyledProperty<int> ColumnsProperty =
        AvaloniaProperty.Register<TrackColumnsPanel, int>(nameof(Columns), 1);

    static TrackColumnsPanel() => AffectsMeasure<TrackColumnsPanel>(ColumnsProperty);

    public int Columns
    {
        get => GetValue(ColumnsProperty);
        set => SetValue(ColumnsProperty, value);
    }

    // How many songs the first column holds.
    public static int PerColumn(int songs, int columns) => Math.Max(1, (songs + columns - 1) / columns);

    private double ColumnWidth(double width) => Math.Max(0, (width - (Columns - 1) * Gap) / Columns);

    protected override Size MeasureOverride(Size availableSize)
    {
        var each = new Size(ColumnWidth(availableSize.Width), double.PositiveInfinity);
        foreach (var song in Children)
            song.Measure(each);
        return Place((_, _, _, _) => { }, availableSize.Width);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Place((song, x, y, width) => song.Arrange(new Rect(x, y, width, song.DesiredSize.Height)), finalSize.Width);
        return finalSize;
    }

    private Size Place(Action<Control, double, double, double> place, double available)
    {
        var width = ColumnWidth(available);
        var perColumn = PerColumn(Children.Count, Columns);
        double y = 0, tallest = 0;
        for (var i = 0; i < Children.Count; i++)
        {
            if (i % perColumn == 0)
                y = 0;
            place(Children[i], i / perColumn * (width + Gap), y, width);
            y += Children[i].DesiredSize.Height;
            tallest = Math.Max(tallest, y);
        }
        return new Size(double.IsInfinity(available) ? 0 : available, tallest);
    }
}
