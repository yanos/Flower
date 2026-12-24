using System;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Flower.Controls;

/// <summary>
/// How far through something is, as an arc running clockwise from the top of a
/// circle: the song playing, round the phone's mini player's cover.
/// </summary>
public sealed class ProgressRing : Control
{
    public static readonly StyledProperty<double> ValueProperty =
        AvaloniaProperty.Register<ProgressRing, double>(nameof(Value));

    /// <summary>From 0 to 1.</summary>
    public double Value
    {
        get => GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public static readonly StyledProperty<double> ThicknessProperty =
        AvaloniaProperty.Register<ProgressRing, double>(nameof(Thickness), 2.5);

    public double Thickness
    {
        get => GetValue(ThicknessProperty);
        set => SetValue(ThicknessProperty, value);
    }

    public static readonly StyledProperty<IBrush?> FillProperty =
        AvaloniaProperty.Register<ProgressRing, IBrush?>(nameof(Fill));

    /// <summary>The part done.</summary>
    public IBrush? Fill
    {
        get => GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    public static readonly StyledProperty<IBrush?> TrackProperty =
        AvaloniaProperty.Register<ProgressRing, IBrush?>(nameof(Track));

    /// <summary>The whole circle, under it.</summary>
    public IBrush? Track
    {
        get => GetValue(TrackProperty);
        set => SetValue(TrackProperty, value);
    }

    // Less than this along the circle is not worth a frame: the position moves
    // four times a second, and each frame blurs what is behind the pill again.
    private const double LeastVisibleMove = 0.3;

    private double _drawn;

    static ProgressRing()
    {
        AffectsRender<ProgressRing>(ThicknessProperty, FillProperty, TrackProperty);
        IsHitTestVisibleProperty.OverrideDefaultValue<ProgressRing>(false);
    }

    private double Radius => (Math.Min(Bounds.Width, Bounds.Height) - Thickness) / 2;

    private double Done => double.IsFinite(Value) ? Math.Clamp(Value, 0, 1) : 0;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ValueProperty && Math.Abs(Done - _drawn) * 2 * Math.PI * Radius >= LeastVisibleMove)
        {
            InvalidateVisual();
            FrostedBorder.RedrawUnder(this);
        }
    }

    public override void Render(DrawingContext context)
    {
        _drawn = Done;
        var radius = Radius;
        if (radius <= 0)
            return;

        var centre = new Point(Bounds.Width / 2, Bounds.Height / 2);
        if (Track is { } track)
            context.DrawEllipse(null, new Pen(track, Thickness), centre, radius, radius);
        if (Fill is not { } fill || _drawn <= 0)
            return;

        var pen = new Pen(fill, Thickness, lineCap: PenLineCap.Round);
        // An arc that ends where it starts draws nothing.
        if (_drawn >= 0.999)
        {
            context.DrawEllipse(null, pen, centre, radius, radius);
            return;
        }

        var angle = _drawn * 2 * Math.PI;
        var arc = new StreamGeometry();
        using (var ctx = arc.Open())
        {
            ctx.BeginFigure(new Point(centre.X, centre.Y - radius), isFilled: false);
            ctx.ArcTo(new Point(centre.X + radius * Math.Sin(angle), centre.Y - radius * Math.Cos(angle)),
                new Size(radius, radius), 0, isLargeArc: _drawn > 0.5, SweepDirection.Clockwise);
            ctx.EndFigure(isClosed: false);
        }
        context.DrawGeometry(null, pen, arc);
    }
}
