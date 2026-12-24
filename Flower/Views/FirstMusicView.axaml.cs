using System.Linq;
using System.Threading.Tasks;

using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

using Microsoft.Extensions.Logging;

using Flower.Logging;
using Flower.Services;
using Flower.ViewModels;

namespace Flower.Views;

public partial class FirstMusicView : UserControl
{
    // As on the Settings page.
    private const double NarrowWidth = 760;

    public FirstMusicView()
    {
        InitializeComponent();
        SizeChanged += (_, e) => Classes.Set("narrow", e.NewSize.Width < NarrowWidth);
    }

    private FirstMusicViewModel? FirstMusic => DataContext as FirstMusicViewModel;

    private static ILogger Logger => AppLogging.CreateLogger<FirstMusicView>();

    private void Invite_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        e.Handled = true;
        Pair();
    }

    private void Pair_Click(object? sender, RoutedEventArgs e) => Pair();

    private void Pair() =>
        FirstMusic?.PairAsync(invite => (TopLevel.GetTopLevel(this) as MainWindow)?.OpenPairingLinkAsync(invite) ?? Task.CompletedTask)
            .Forget(Logger, "Pairing from the empty library");

    private void PairWithNearby_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: NearbyServer server })
            FirstMusic?.PairWith(server);
    }

    private void ShowServer_Click(object? sender, RoutedEventArgs e) => FirstMusic?.ShowServer();

    private void ChooseFolder_Click(object? sender, RoutedEventArgs e) =>
        ChooseFolderAsync().Forget(Logger, "Adding a music folder");

    private async Task ChooseFolderAsync()
    {
        if (FirstMusic is { } firstMusic && await Settings.LibraryFolders.PickAsync(this) is { } path)
            await firstMusic.AddFolderAsync(path);
    }
}
