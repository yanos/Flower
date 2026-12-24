using System.Windows.Input;

using Avalonia;
using Avalonia.Controls;

using Material.Icons;

namespace Flower.Controls;

/// <summary>
/// The card of a phone sheet that rises over a dimmed screen: the part
/// <see cref="SlidingSheet"/> moves. <c>.menu</c> lists things to pick,
/// <c>.question</c> holds a <see cref="SheetQuestion"/> (Styles/Phone.axaml).
/// </summary>
public class SheetCard : Border
{
    // Here rather than in the style: SlidingSheet looks for its card before a
    // hidden sheet has ever been styled.
    public SheetCard() => SlidingSheet.SetIsCard(this, true);
}

/// <summary>
/// The top of a menu sheet: what it acts on - its art or icon as the content,
/// its name and a line under it - and the X that closes the sheet.
/// </summary>
public class SheetHeader : ContentControl
{
    public static readonly StyledProperty<string?> TitleProperty =
        AvaloniaProperty.Register<SheetHeader, string?>(nameof(Title));

    public static readonly StyledProperty<string?> DetailProperty =
        AvaloniaProperty.Register<SheetHeader, string?>(nameof(Detail));

    public static readonly StyledProperty<ICommand?> CloseCommandProperty =
        AvaloniaProperty.Register<SheetHeader, ICommand?>(nameof(CloseCommand));

    public string? Title
    {
        get => GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string? Detail
    {
        get => GetValue(DetailProperty);
        set => SetValue(DetailProperty, value);
    }

    public ICommand? CloseCommand
    {
        get => GetValue(CloseCommandProperty);
        set => SetValue(CloseCommandProperty, value);
    }
}

/// <summary>
/// What a question sheet asks: an icon, the question and what it means, with
/// the answers (Button.sheetAnswer) and anything else it needs as the content,
/// in a StackPanel.
/// </summary>
public class SheetQuestion : ContentControl
{
    public static readonly StyledProperty<MaterialIconKind?> IconProperty =
        AvaloniaProperty.Register<SheetQuestion, MaterialIconKind?>(nameof(Icon));

    public static readonly StyledProperty<string?> TitleProperty =
        AvaloniaProperty.Register<SheetQuestion, string?>(nameof(Title));

    public static readonly StyledProperty<string?> MessageProperty =
        AvaloniaProperty.Register<SheetQuestion, string?>(nameof(Message));

    public MaterialIconKind? Icon
    {
        get => GetValue(IconProperty);
        set => SetValue(IconProperty, value);
    }

    public string? Title
    {
        get => GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string? Message
    {
        get => GetValue(MessageProperty);
        set => SetValue(MessageProperty, value);
    }
}
