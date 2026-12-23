using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Flower.Controls;

/// <summary>
/// Clips a Border's child to the inside of its rounded outline. ClipToBounds
/// clips at the outline's outer edge, so a filled child covers its corners.
/// </summary>
public static class RoundedClip
{
    public static readonly AttachedProperty<bool> IsEnabledProperty =
        AvaloniaProperty.RegisterAttached<Border, bool>("IsEnabled", typeof(RoundedClip));

    static RoundedClip() => IsEnabledProperty.Changed.AddClassHandler<Border>((border, _) =>
    {
        border.SizeChanged -= OnSizeChanged;
        if (GetIsEnabled(border))
            border.SizeChanged += OnSizeChanged;
    });

    public static bool GetIsEnabled(Border border) => border.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(Border border, bool value) => border.SetValue(IsEnabledProperty, value);

    private static void OnSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (sender is not Border { Child: { } child } border)
            return;

        var radius = border.CornerRadius.TopLeft - border.BorderThickness.Left;
        child.Clip = new RectangleGeometry(new Rect(e.NewSize.Deflate(border.BorderThickness)), radius, radius);
    }
}
