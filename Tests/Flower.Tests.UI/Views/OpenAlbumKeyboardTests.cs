using System;
using System.Collections.Generic;
using System.Linq;

using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Flower.Controls;
using Flower.Models;
using Flower.Tests.TestSupport;
using Flower.ViewModels;
using Flower.Views;

using Xunit;

namespace Flower.Tests.Views;

// The keys inside an album opened in the Albums grid are its own, bar Escape,
// which closes it.
[Collection("PlatformDataDirectory")]
public class OpenAlbumKeyboardTests : PinnedDataDirectory
{
    [AvaloniaFact]
    public void Escape_among_the_songs_closes_the_album_and_goes_back_to_the_grid()
    {
        var (window, main) = OpenAlbum();
        window.GetVisualDescendants().OfType<AlbumTrackList>().First(l => l.IsEffectivelyVisible).Focus();

        Press(window, Key.Escape, PhysicalKey.Escape);

        Assert.Null(main.Browser.ExpandedAlbumKey);
        Assert.IsType<AlbumGridView>(window.FocusManager!.GetFocusedElement());
        window.Close();
    }

    // The grid used to take Enter from the album's buttons, and closed it.
    [AvaloniaFact]
    public void Enter_on_Shuffle_leaves_the_album_open()
    {
        var (window, main) = OpenAlbum();
        var details = window.GetVisualDescendants().OfType<AlbumDetails>().First(d => d.IsEffectivelyVisible);
        details.GetVisualDescendants().OfType<Button>().First(b => AutomationProperties.GetName(b) == "Shuffle").Focus();

        Press(window, Key.Enter, PhysicalKey.Enter);

        Assert.NotNull(main.Browser.ExpandedAlbumKey);
        window.Close();
    }

    private (Window, MainViewModel) OpenAlbum()
    {
        TestIoc.EnsureConfigured();
        var library = new Library(new List<Track> { Song(1), Song(2) });
        var main = Own(MainViewModelHarness.Build(library, new MainPlaylist(library.Tracks))).Main;
        main.Browser.Repopulate();
        var window = new Window { Width = 1300, Height = 900 };
        window.Styles.Add(new Avalonia.Themes.Fluent.FluentTheme());
        window.Content = new MainView { DataContext = main };
        window.Show();
        main.SelectedSidebarItem = main.SidebarItems.Single(i => i.Kind == SidebarItemKind.Albums);
        Dispatcher.UIThread.RunJobs();
        main.ToggleAlbumExpandedCommand!.Execute(main.AlbumGridTiles.Single());
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        return (window, main);
    }

    private static void Press(Window window, Key key, PhysicalKey physical)
    {
        window.KeyPress(key, RawInputModifiers.None, physical, null);
        window.KeyRelease(key, RawInputModifiers.None, physical, null);
        Dispatcher.UIThread.RunJobs();
    }

    private static Track Song(uint number) => new()
    {
        Title = $"Song {number}", Album = "Blue", Artists = "Artist", TrackNumber = number,
        Path = $"/music/Blue/{number}.mp3", Duration = TimeSpan.FromMinutes(3),
    };
}
