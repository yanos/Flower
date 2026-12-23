using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Flower.Views.Settings;

public partial class ServerSemanticAudioSection : UserControl
{
    public ServerSemanticAudioSection() => InitializeComponent();

    private void OpenServerPage_Click(object? sender, RoutedEventArgs e) =>
        (this.FindAncestorOfType<SettingsPage>()?.DataContext as ViewModels.SettingsPageViewModel)?.Main.ShowPairedServer();
}
