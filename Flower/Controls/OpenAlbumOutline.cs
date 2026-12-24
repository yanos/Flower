using System;

using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

using Flower.Platform;
using Flower.Services;
using Flower.ViewModels;

namespace Flower.Controls;

// What is behind an open album (AlbumGridRowViewModel): its tile and its card
// as one shape, the tile being the card's tab, so which cover the songs belong
// to needs no working out. In the cover's own colour (ArtBackdrop.CardTint)
// unless Settings says not (TintsFromCover), or grey for a cover with none.
//
// Sits behind the row of tiles and the card, as large as both, and follows the
// card as it opens and closes.
public sealed class OpenAlbumOutline : Control
{
    private const double TabRadius = 14;
    private const double CardRadius = 18;
    // Where the tab's sides turn into the card's top edge.
    private const double InnerRadius = 10;
    // How far the card is open once the shape is in its full colour; short of
    // that it fades, rather than appearing round the cover all at once.
    private const double FadeHeight = 90;

    // Settings' "Tint open albums". Inherited, so MainView sets it once for
    // the Albums grid and Home alike.
    public static readonly AttachedProperty<bool> TintsFromCoverProperty =
        AvaloniaProperty.RegisterAttached<OpenAlbumOutline, Control, bool>("TintsFromCover", true, inherits: true);

    public static bool GetTintsFromCover(Control control) => control.GetValue(TintsFromCoverProperty);
    public static void SetTintsFromCover(Control control, bool value) => control.SetValue(TintsFromCoverProperty, value);

    // How far down the card starts: the height of the row of tiles.
    public static readonly StyledProperty<double> TabHeightProperty =
        AvaloniaProperty.Register<OpenAlbumOutline, double>(nameof(TabHeight));

    public static readonly StyledProperty<Color> GreyFillProperty =
        AvaloniaProperty.Register<OpenAlbumOutline, Color>(nameof(GreyFill));

    public static readonly StyledProperty<Color> GreyLineProperty =
        AvaloniaProperty.Register<OpenAlbumOutline, Color>(nameof(GreyLine));

    // What is drawn, mid-fade included.
    private static readonly StyledProperty<Color> FillProperty =
        AvaloniaProperty.Register<OpenAlbumOutline, Color>("Fill");

    private static readonly StyledProperty<Color> LineProperty =
        AvaloniaProperty.Register<OpenAlbumOutline, Color>("Line");

    static OpenAlbumOutline()
    {
        AffectsRender<OpenAlbumOutline>(TabHeightProperty, FillProperty, LineProperty);
        IsHitTestVisibleProperty.OverrideDefaultValue<OpenAlbumOutline>(false);
    }

    public double TabHeight
    {
        get => GetValue(TabHeightProperty);
        set => SetValue(TabHeightProperty, value);
    }

    public Color GreyFill
    {
        get => GetValue(GreyFillProperty);
        set => SetValue(GreyFillProperty, value);
    }

    public Color GreyLine
    {
        get => GetValue(GreyLineProperty);
        set => SetValue(GreyLineProperty, value);
    }

    private readonly ModelWatch _row;
    private readonly ModelWatch _tile;
    private AlbumTileViewModel? _shown;
    private bool _shownWithArt;
    private (Color Fill, Color Line) _colors;

    public OpenAlbumOutline()
    {
        _tile = new ModelWatch(this, ShowColors, ignoring: nameof(DownloadIndicatorViewModel.SpinAngle));
        _row = new ModelWatch(this, ShowRow);
        ActualThemeVariantChanged += (_, _) => ShowColors();
    }

    private AlbumGridRowViewModel? Row => DataContext as AlbumGridRowViewModel;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _row.Watch(Row);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TintsFromCoverProperty || change.Property == GreyFillProperty || change.Property == GreyLineProperty)
            ShowColors();
    }

    private void ShowRow()
    {
        _tile.Watch(Row?.ExpandedTile);
        InvalidateVisual();
    }

    private void ShowColors()
    {
        var tile = Row?.ExpandedTile;
        // Only for an open album: reading a tile's art is what loads it.
        var art = tile is not null && GetTintsFromCover(this) ? tile.AlbumArt : null;
        var colors = ArtBackdrop.CardTint(art, ActualThemeVariant == ThemeVariant.Dark) ?? (GreyFill, GreyLine);

        // A cover that arrives with its album already open fades in; anything
        // else - another album, the switch, the theme - is shown at once.
        var arrived = ReferenceEquals(tile, _shown) && !_shownWithArt && art != null && GetTintsFromCover(this);
        _shown = tile;
        _shownWithArt = art != null || !GetTintsFromCover(this);
        if (colors == _colors)
            return;
        _colors = colors;

        Transitions = arrived && !ReducedMotion.IsOn
            ?
            [
                new ColorTransition { Property = FillProperty, Duration = TimeSpan.FromMilliseconds(180) },
                new ColorTransition { Property = LineProperty, Duration = TimeSpan.FromMilliseconds(180) },
            ]
            : null;
        SetValue(FillProperty, colors.Fill);
        SetValue(LineProperty, colors.Line);
    }

    public override void Render(DrawingContext context)
    {
        if (Row is not { ExpandedTile: { } open } row || Bounds.Height - TabHeight < 1)
            return;

        var column = 0;
        while (column < row.Tiles.Count && row.Tiles[column].Key != open.Key)
            column++;
        if (column == row.Tiles.Count)
            return;

        using var fade = context.PushOpacity(Math.Min(1, (Bounds.Height - TabHeight) / FadeHeight));
        context.DrawGeometry(new SolidColorBrush(GetValue(FillProperty)), new Pen(new SolidColorBrush(GetValue(LineProperty))),
            Outline(column, row.Columns));
    }

    // On half pixels, so the outline is one crisp pixel wide.
    private StreamGeometry Outline(int column, int columns)
    {
        const double left = 0.5, top = 0.5;
        var right = Math.Floor(Bounds.Width) - 0.5;
        var bottom = Math.Floor(Bounds.Height) - 0.5;
        var cardTop = Math.Floor(TabHeight) + 0.5;
        var cell = Bounds.Width / columns;

        // At either end of the row the tab's side is the card's, all the way
        // down.
        var first = column == 0;
        var last = column == columns - 1;
        var tabLeft = first ? left : Math.Round(column * cell) + 0.5;
        var tabRight = last ? right : Math.Round((column + 1) * cell) - 0.5;
        // Rounder than the card is tall, as it starts to open.
        var card = Math.Min(CardRadius, (bottom - cardTop) / 2);

        var geometry = new StreamGeometry();
        using var draw = geometry.Open();
        void Corner(double x, double y, double radius, SweepDirection turn = SweepDirection.Clockwise) =>
            draw.ArcTo(new Point(x, y), new Size(radius, radius), 0, false, turn);

        draw.BeginFigure(new Point(tabLeft + TabRadius, top), isFilled: true);
        draw.LineTo(new Point(tabRight - TabRadius, top));
        Corner(tabRight, top + TabRadius, TabRadius);
        if (!last)
        {
            draw.LineTo(new Point(tabRight, cardTop - InnerRadius));
            Corner(tabRight + InnerRadius, cardTop, InnerRadius, SweepDirection.CounterClockwise);
            draw.LineTo(new Point(right - card, cardTop));
            Corner(right, cardTop + card, card);
        }
        draw.LineTo(new Point(right, bottom - card));
        Corner(right - card, bottom, card);
        draw.LineTo(new Point(left + card, bottom));
        Corner(left, bottom - card, card);
        if (!first)
        {
            draw.LineTo(new Point(left, cardTop + card));
            Corner(left + card, cardTop, card);
            draw.LineTo(new Point(tabLeft - InnerRadius, cardTop));
            Corner(tabLeft, cardTop - InnerRadius, InnerRadius, SweepDirection.CounterClockwise);
        }
        draw.LineTo(new Point(tabLeft, top + TabRadius));
        Corner(tabLeft + TabRadius, top, TabRadius);
        draw.EndFigure(isClosed: true);
        return geometry;
    }
}
