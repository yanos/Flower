using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Flower.Controls;
using Flower.Models;
using Flower.Services;
using Flower.Tests.TestSupport;
using Flower.ViewModels;
using Flower.Views;

using Xunit;

namespace Flower.Tests.Views;

// The album menu in the Albums grid acts on the album right-clicked, not on a
// song that happens to be selected in the open one.
[Collection("PlatformDataDirectory")]
public class AlbumGridMenuTests : PinnedDataDirectory
{
    private readonly IPlatformContextMenu? _previous = PlatformContextMenu.Current;
    private readonly Recorder _menus = new();

    public AlbumGridMenuTests()
    {
        TestIoc.EnsureConfigured();
        PlatformContextMenu.Current = _menus;
    }

    public override void Dispose()
    {
        PlatformContextMenu.Current = _previous;
        base.Dispose();
    }

    [AvaloniaFact]
    public void Get_Info_on_a_tile_opens_the_whole_album_with_a_song_selected()
    {
        var (window, _) = OpenAlbumWithASongSelected();

        RightClick(window, Tile(window, "Blue"));

        Assert.Equal(3, InfoTrackCount(window));
        window.Close();
    }

    [AvaloniaFact]
    public void The_open_album_s_cover_opens_that_album_s_menu()
    {
        var (window, card) = OpenAlbumWithASongSelected();

        RightClick(window, card.GetVisualDescendants().OfType<AlbumArtView>().First(a => a.IsEffectivelyVisible));

        Assert.Equal(3, InfoTrackCount(window));
        window.Close();
    }

    [AvaloniaFact]
    public async Task Go_to_Artist_on_a_tile_opens_the_artist_s_page()
    {
        var (window, _) = OpenAlbumWithASongSelected();
        var main = (MainViewModel)((MainView)window.Content!).DataContext!;

        RightClick(window, Tile(window, "Blue"));
        Assert.Single(_menus.Shown).First(e => e.Title == "Go to Artist").Activate!();

        await UiWait.Until(() => main.IsShowingArtistPage && main.SelectedSubItem == "Artist",
            "the Artists page opens on the album's artist");
        window.Close();
    }

    // A compilation's songs have no one artist's page to go to.
    [AvaloniaFact]
    public void Go_to_Artist_is_not_offered_over_several_artists()
    {
        var (window, _) = OpenAlbumWithASongSelected();

        RightClick(window, Tile(window, "Mixed"));

        Assert.DoesNotContain(Assert.Single(_menus.Shown), e => e.Title == "Go to Artist");
        window.Close();
    }

    private static AlbumTileControl Tile(Window window, string album) =>
        window.GetVisualDescendants().OfType<AlbumTileControl>()
            .First(t => (t.DataContext as AlbumTileViewModel)?.Name == album && t.IsEffectivelyVisible);

    private (Window, AlbumExpansionCard) OpenAlbumWithASongSelected()
    {
        var library = new Library(new List<Track>
        {
            T("One", "Blue", 1), T("Two", "Blue", 2), T("Three", "Blue", 3), T("Other", "Red", 1),
            T("First", "Mixed", 1, "Someone", "Various Artists"), T("Second", "Mixed", 2, "Someone Else", "Various Artists"),
        });
        var main = Own(MainViewModelHarness.Build(library, new MainPlaylist(library.Tracks))).Main;
        main.Browser.Repopulate();
        // Theme first: content added before it never gets its templates.
        var window = new Window { Width = 1300, Height = 900 };
        window.Styles.Add(new Avalonia.Themes.Fluent.FluentTheme());
        window.Content = new MainView { DataContext = main };
        window.Show();
        main.SelectedSidebarItem = main.SidebarItems.Single(i => i.Kind == SidebarItemKind.Albums);
        Dispatcher.UIThread.RunJobs();

        var tile = main.AlbumGridTiles.Single(t => t.Name == "Blue");
        main.SetSelectedSubItems([tile.AlbumGroupKey!]);
        main.ToggleAlbumExpandedCommand!.Execute(tile);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();

        var card = window.GetVisualDescendants().OfType<AlbumExpansionCard>().First(c => c.IsOpen);
        var row = (AlbumGridRowViewModel)card.DataContext!;
        row.SelectTrack(row.TrackRows[1], toggle: false, rangeSelect: false);
        // Opened outright: what is under test is where the click lands.
        var reveal = card.GetVisualDescendants().OfType<RevealDecorator>().First();
        reveal.Transitions = null;
        reveal.Reveal = 1;
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        return (window, card);
    }

    private static void RightClick(Window window, Control control)
    {
        var at = control.TranslatePoint(new Point(60, 60), window)!.Value;
        window.MouseDown(at, MouseButton.Right);
        window.MouseUp(at, MouseButton.Right);
        Dispatcher.UIThread.RunJobs();
    }

    private int InfoTrackCount(Window window)
    {
        Assert.Single(_menus.Shown)
            .First(e => e.Title == "Info").Activate!();
        Dispatcher.UIThread.RunJobs();
        var info = Assert.IsType<TrackInfoWindow>(Assert.Single(window.OwnedWindows));
        return ((TrackInfoViewModel)info.DataContext!).Tracks.Count;
    }

    private static Track T(string title, string album, uint number, string artist = "Artist", string? albumArtist = null) => new()
    {
        Title = title, Album = album, Artists = artist, AlbumArtists = albumArtist, TrackNumber = number,
        Path = $"/music/{album}/{title}.mp3", Duration = TimeSpan.FromMinutes(3),
    };

    private sealed class Recorder : IPlatformContextMenu
    {
        public List<IReadOnlyList<ContextMenuEntry>> Shown { get; } = new();

        public bool TryShow(IReadOnlyList<ContextMenuEntry> entries, Control target)
        {
            Shown.Add(entries);
            return true;
        }
    }
}
