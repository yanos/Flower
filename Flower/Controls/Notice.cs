using System.Windows.Input;

using Avalonia;
using Avalonia.Controls;

using Material.Icons;

namespace Flower.Controls;

/// <summary>
/// Something the app has to say without interrupting: a message, what can be
/// done about it as the content (a button, or several in a StackPanel), and an
/// X. A strip across a desktop's page; <c>.card</c> atop the phone's Home,
/// which draws no icon (Styles/Notices.axaml).
/// </summary>
public class Notice : ContentControl
{
    public static readonly StyledProperty<MaterialIconKind?> IconProperty =
        AvaloniaProperty.Register<Notice, MaterialIconKind?>(nameof(Icon));

    public static readonly StyledProperty<string?> MessageProperty =
        AvaloniaProperty.Register<Notice, string?>(nameof(Message));

    public static readonly StyledProperty<ICommand?> DismissCommandProperty =
        AvaloniaProperty.Register<Notice, ICommand?>(nameof(DismissCommand));

    public static readonly StyledProperty<bool> CanDismissProperty =
        AvaloniaProperty.Register<Notice, bool>(nameof(CanDismiss), defaultValue: true);

    public MaterialIconKind? Icon
    {
        get => GetValue(IconProperty);
        set => SetValue(IconProperty, value);
    }

    public string? Message
    {
        get => GetValue(MessageProperty);
        set => SetValue(MessageProperty, value);
    }

    public ICommand? DismissCommand
    {
        get => GetValue(DismissCommandProperty);
        set => SetValue(DismissCommandProperty, value);
    }

    // False while what it offered is under way.
    public bool CanDismiss
    {
        get => GetValue(CanDismissProperty);
        set => SetValue(CanDismissProperty, value);
    }
}
