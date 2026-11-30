using System;
using System.Collections.Generic;
using System.Linq;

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

        RightClick(window, window.GetVisualDescendants().OfType<AlbumTileControl>()
            .First(t => (t.DataContext as AlbumTileViewModel)?.Name == "Blue" && t.IsEffectivelyVisible));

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

    private (Window, AlbumExpansionCard) OpenAlbumWithASongSelected()
    {
        var library = new Library(new List<Track>
        {
            T("One", "Blue", 1), T("Two", "Blue", 2), T("Three", "Blue", 3), T("Other", "Red", 1),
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

    private static Track T(string title, string album, uint number) => new()
    {
        Title = title, Album = album, Artists = "Artist", TrackNumber = number,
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
