using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

using Flower.ViewModels;

namespace Flower.Views.Settings;

public partial class ServerLibrarySection : UserControl
{
    public ServerLibrarySection() => InitializeComponent();

    // Asked for by its path on the server, which this device's own folder
    // picker cannot show.
    private void AddFolder_Click(object? sender, RoutedEventArgs e)
    {
        NewFolderRow.IsVisible = true;
        NewFolderBox.Focus();
    }

    private void NewFolder_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Escape))
            return;

        e.Handled = true;
        if (e.Key == Key.Enter)
            ConfirmFolder_Click(sender, e);
        else
            CancelFolder_Click(sender, e);
    }

    private void ConfirmFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsViewModel settings && NewFolderBox.Text?.Trim() is { Length: > 0 } path)
            settings.AddLibraryPath(path);
        CancelFolder_Click(sender, e);
    }

    private void CancelFolder_Click(object? sender, RoutedEventArgs e)
    {
        NewFolderBox.Text = "";
        NewFolderRow.IsVisible = false;
    }

    private void RemoveFolder_Click(object? sender, RoutedEventArgs e) => LibraryFolders.Remove(this, sender);
}
