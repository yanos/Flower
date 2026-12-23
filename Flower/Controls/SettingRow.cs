using Avalonia;
using Avalonia.Controls;

namespace Flower.Controls;

/// <summary>
/// One option on the Settings and server pages: its name, a sentence under it
/// where the name does not say enough, what holds it locked, and its control
/// at the right (Styles/Settings.axaml).
/// </summary>
public class SettingRow : ContentControl
{
    public static readonly StyledProperty<string?> TitleProperty =
        AvaloniaProperty.Register<SettingRow, string?>(nameof(Title));

    public static readonly StyledProperty<string?> DescriptionProperty =
        AvaloniaProperty.Register<SettingRow, string?>(nameof(Description));

    public static readonly StyledProperty<string?> LockProperty =
        AvaloniaProperty.Register<SettingRow, string?>(nameof(Lock));

    public string? Title
    {
        get => GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string? Description
    {
        get => GetValue(DescriptionProperty);
        set => SetValue(DescriptionProperty, value);
    }

    // What sets this option instead of the page, or nothing.
    public string? Lock
    {
        get => GetValue(LockProperty);
        set => SetValue(LockProperty, value);
    }
}

/// <summary>
/// The rows of a group, one under another. The hairline between two is this
/// panel's own background showing in the gap, so a hidden row takes its line
/// with it.
/// </summary>
public class SettingRows : StackPanel
{
    static SettingRows() => SpacingProperty.OverrideDefaultValue<SettingRows>(1);
}
