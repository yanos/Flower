using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;

using Flower.ViewModels;

namespace Flower.Views.Settings;

// The songs removed on one side, a server's or this device's, with their files
// kept, and the old files of songs that were replaced.
public partial class RemovedSongsList : UserControl
{
    public static readonly StyledProperty<string?> HeadingProperty =
        AvaloniaProperty.Register<RemovedSongsList, string?>(nameof(Heading));

    public static readonly StyledProperty<string?> DescriptionProperty =
        AvaloniaProperty.Register<RemovedSongsList, string?>(nameof(Description));

    public string? Heading
    {
        get => GetValue(HeadingProperty);
        set => SetValue(HeadingProperty, value);
    }

    public string? Description
    {
        get => GetValue(DescriptionProperty);
        set => SetValue(DescriptionProperty, value);
    }

    public RemovedSongsList() => InitializeComponent();

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == HeadingProperty)
            HeadingText.Text = Heading;
        else if (change.Property == DescriptionProperty)
            DescriptionText.Text = Description;
    }

    private void Restore_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsViewModel settings && sender is Button { Tag: RemovedFileRow row })
            settings.RestoreRemovedFileCommand.Execute(row);
    }
}
