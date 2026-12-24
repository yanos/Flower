using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Flower.Models;
using Flower.Services;
using Flower.ViewModels;

using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace Flower.Tests.ViewModels;

// One of the collaborators split out of MainViewModel (docs/ARCHITECTURE-
// REVIEW.md Tier 4.2), constructed directly rather than through that class's
// constructor and the whole service graph behind it.
public class LibraryBrowserViewModelTests
{
    private sealed class Host : ILibraryBrowseHost
    {
        public SidebarItemKind? CurrentKind { get; set; } = SidebarItemKind.Songs;
        public Playlist? CurrentPlaylist { get; set; }
        public Track? CurrentlyPlayingTrack { get; set; }
        public Guid? CurrentlyPlayingEntryId { get; set; }
        public string? PairedServerFingerprint { get; set; }
        public bool IsPairedServerReachable { get; set; }
        public (string Column, bool Ascending)? PersistedSort;
        public bool? PersistedArtistAlbumsByYear;
        public void PersistSort(string column, bool ascending) => PersistedSort = (column, ascending);
        public void PersistSortArtistAlbumsByYear(bool value) => PersistedArtistAlbumsByYear = value;
        public Dictionary<BrowseSortScreen, (BrowseSortOrder Order, bool Ascending)> Sorts { get; } = new();
        public (BrowseSortOrder Order, bool Ascending) SortOf(BrowseSortScreen screen) =>
            Sorts.TryGetValue(screen, out var sort) ? sort : BrowseSort.DefaultFor(screen);
    }

    private static Track Song(string title, string album, string artist, DateTimeOffset? lastPlayed = null) =>
        new()
        {
            Title = title, Album = album, Artists = artist,
            Path = $"/music/{artist}/{album}/{title}.mp3",
            LastPlayedAt = lastPlayed,
        };

    private static Track Played(Track track, int plays)
    {
        track.PlayCount = plays;
        return track;
    }

    private static Track From(Track track, string year)
    {
        track.Year = year;
        return track;
    }

    private static (LibraryBrowserViewModel Vm, Host Host) Make(params Track[] tracks)
    {
        var host = new Host();
        return (new LibraryBrowserViewModel(new Library(tracks.ToList()), host, NullLogger<LibraryBrowserViewModel>.Instance), host);
    }

    [Fact]
    public async Task Songs_shows_every_track()
    {
        var (vm, _) = Make(Song("a", "One", "X"), Song("b", "One", "X"), Song("c", "Two", "Y"));

        vm.Repopulate();
        await vm.RebuildRowsImmediatelyAsync();

        Assert.Equal(3, vm.Rows.Count);
    }

    // "Add N to (X)" on two albums and "Add N To (X)" on one: one artist,
    // as the catalog already counts them, named the way most of the songs
    // spell it - and picking it shows every one of them.
    [Fact]
    public async Task An_artist_spelled_in_two_cases_is_one_artist()
    {
        var (vm, host) = Make(
            Song("a", "One", "Add N to (X)"), Song("b", "Two", "Add N to (X)"),
            Song("c", "Three", "Add N To (X)"), Song("d", "Four", "Other"));
        host.CurrentKind = SidebarItemKind.Artists;
        vm.Repopulate();

        Assert.Equal(new[] { "Add N to (X)", "Other" }, vm.SubListItems);

        vm.SetSelectedSubItems(new[] { "Add N to (X)" });
        await vm.RebuildRowsImmediatelyAsync();
        Assert.Equal(new[] { "a", "b", "c" }, vm.Rows.Select(r => r.Track.Title).Order());
        Assert.Equal(3, vm.GetTracksForSubListItems(new[] { "Add N to (X)" }).Count());
    }

    // Renaming the artist on screen takes the old name out of the column; the
    // pick goes with the songs to the new one, rather than to the top of the
    // column, which is where the desktop then scrolled to show it.
    [Fact]
    public async Task A_picked_artist_renamed_stays_picked_under_the_new_name()
    {
        var a = Song("a", "One", "Blur");
        var b = Song("b", "One", "Blur");
        var (vm, host) = Make(Song("c", "Two", "Abba"), a, b, Song("d", "Three", "Cure"));
        host.CurrentKind = SidebarItemKind.Artists;
        vm.Repopulate();
        vm.SetSelectedSubItems(new[] { "Blur" });

        a.Artists = b.Artists = "Blur (UK)";
        vm.Repopulate();
        await vm.RebuildRowsImmediatelyAsync();

        Assert.Equal(new[] { "Blur (UK)" }, vm.SelectedSubItems);
        Assert.Equal(new[] { "a", "b" }, vm.Rows.Select(r => r.Track.Title).Order());
    }

    // The same for an album: the phone's album screen is the picked album's
    // songs, and on the old name it had none.
    [Fact]
    public async Task A_picked_album_renamed_stays_picked_under_the_new_name()
    {
        var a = Song("a", "One", "Blur");
        var b = Song("b", "One", "Blur");
        var (vm, host) = Make(Song("c", "Two", "Abba"), a, b);
        host.CurrentKind = SidebarItemKind.Albums;
        vm.Repopulate();
        vm.SetSelectedSubItems(new[] { AlbumGroup.KeyOf(a)! });

        a.Album = b.Album = "One (Remastered)";
        vm.Repopulate();
        await vm.RebuildRowsImmediatelyAsync();

        Assert.Equal(new[] { AlbumGroup.KeyOf(a)! }, vm.SelectedSubItems);
        Assert.Equal(new[] { "a", "b" }, vm.Rows.Select(r => r.Track.Title).Order());
    }

    // The desktop's column of names is put in the order picked from the
    // Artists page's Sort button; SubListItems, which the phone sorts for
    // itself, stays alphabetical - sorted twice, a reversed order would come
    // back the right way round.
    [Fact]
    public void The_artist_column_takes_the_order_picked_and_the_names_behind_it_do_not()
    {
        var (vm, host) = Make(
            Played(Song("a", "One", "Abba"), 1),
            Played(Song("b", "Two", "Blur"), 9),
            Played(Song("c", "Three", "Cure"), 4));
        host.CurrentKind = SidebarItemKind.Artists;
        vm.Repopulate();

        host.Sorts[BrowseSortScreen.Artists] = (BrowseSortOrder.MostPlayed, false);
        vm.ResortArtists();
        Assert.Equal(new[] { "Blur", "Cure", "Abba" }, vm.VisibleSubListItems);

        host.Sorts[BrowseSortScreen.Artists] = (BrowseSortOrder.Name, false);
        vm.ResortArtists();
        Assert.Equal(new[] { "Cure", "Blur", "Abba" }, vm.VisibleSubListItems);
        Assert.Equal(new[] { "Abba", "Blur", "Cure" }, vm.SubListItems);
    }

    [Fact]
    public void The_album_grid_takes_the_order_picked()
    {
        var (vm, host) = Make(
            From(Song("a", "Alpha", "X"), "2001"),
            From(Song("b", "Beta", "X"), "1999"),
            Song("c", "Gamma", "X"));
        host.CurrentKind = SidebarItemKind.Albums;
        vm.Repopulate();
        Assert.Equal(new[] { "Alpha", "Beta", "Gamma" }, vm.AlbumGridTiles.Select(t => t.Name));

        // Oldest first, and an album with no year last either way round.
        host.Sorts[BrowseSortScreen.Albums] = (BrowseSortOrder.Year, true);
        vm.ResortAlbumGrid();
        Assert.Equal(new[] { "Beta", "Alpha", "Gamma" }, vm.AlbumGridTiles.Select(t => t.Name));

        host.Sorts[BrowseSortScreen.Albums] = (BrowseSortOrder.Year, false);
        vm.ResortAlbumGrid();
        Assert.Equal(new[] { "Alpha", "Beta", "Gamma" }, vm.AlbumGridTiles.Select(t => t.Name));
    }

    [Fact]
    public async Task Artists_shows_nothing_until_an_artist_is_picked_then_only_that_artists_tracks()
    {
        var (vm, host) = Make(Song("a", "One", "X"), Song("b", "Two", "Y"));
        host.CurrentKind = SidebarItemKind.Artists;
        vm.Repopulate();

        await vm.RebuildRowsImmediatelyAsync();
        // An unscoped Artists view is deliberately empty rather than the whole
        // library - see GetBaseTracksForFilter.
        Assert.Empty(vm.Rows);

        vm.SetSelectedSubItems(new[] { "X" });
        await vm.RebuildRowsImmediatelyAsync();

        Assert.Equal("a", Assert.Single(vm.Rows).Track.Title);
    }

    [Fact]
    public async Task History_excludes_tracks_that_have_never_been_played()
    {
        var (vm, host) = Make(
            Song("played", "One", "X", DateTimeOffset.UtcNow),
            Song("never", "One", "X"));
        host.CurrentKind = SidebarItemKind.History;
        vm.Repopulate();

        await vm.RebuildRowsImmediatelyAsync();

        Assert.Equal("played", Assert.Single(vm.Rows).Track.Title);
    }

    [Fact]
    public async Task The_search_filter_narrows_the_rows()
    {
        var (vm, _) = Make(Song("hello", "One", "X"), Song("goodbye", "One", "X"));
        vm.Repopulate();

        vm.FilterText = "hello";
        await vm.RebuildRowsImmediatelyAsync();

        Assert.Equal("hello", Assert.Single(vm.Rows).Track.Title);
    }

    // Songs finds a song by anything its row shows, not its title alone.
    [Fact]
    public async Task Songs_are_found_by_their_artist_and_album_too()
    {
        var (vm, _) = Make(Song("Heroes", "Heroes", "Bowie"), Song("Sons of the Silent Age", "Heroes", "Bowie"), Song("Karma Police", "OK Computer", "Radiohead"));
        vm.Repopulate();

        vm.FilterText = "heroes";
        await vm.RebuildRowsImmediatelyAsync();
        Assert.Equal(2, vm.Rows.Count);

        vm.FilterText = "radiohead";
        await vm.RebuildRowsImmediatelyAsync();
        Assert.Equal("Karma Police", Assert.Single(vm.Rows).Track.Title);
    }

    // Any other list of songs - here a playlist - still finds one by anything.
    [Fact]
    public async Task A_playlist_still_finds_a_song_by_its_artist()
    {
        var song = Song("Heroes", "Heroes", "Bowie");
        var (vm, host) = Make(song);
        host.CurrentKind = SidebarItemKind.Playlist;
        host.CurrentPlaylist = new Playlist("Mix", [song]);
        vm.Repopulate();

        vm.FilterText = "bowie";
        await vm.RebuildRowsImmediatelyAsync();

        Assert.Single(vm.Rows);
    }

    [Fact]
    public async Task The_album_grid_finds_an_album_by_its_name_its_artist_or_its_songs()
    {
        var (vm, host) = Make(Song("Karma Police", "OK Computer", "Radiohead"), Song("Heroes", "Heroes", "Bowie"));
        host.CurrentKind = SidebarItemKind.Albums;
        vm.Repopulate();

        vm.FilterText = "computer";
        await vm.RebuildRowsImmediatelyAsync();
        Assert.Equal("OK Computer", Assert.Single(vm.AlbumGridTiles).Name);

        vm.FilterText = "radiohead";
        await vm.RebuildRowsImmediatelyAsync();
        Assert.Equal("OK Computer", Assert.Single(vm.AlbumGridTiles).Name);

        vm.FilterText = "karma";
        await vm.RebuildRowsImmediatelyAsync();
        Assert.Equal("OK Computer", Assert.Single(vm.AlbumGridTiles).Name);
    }

    // A library change rebuilds the grid twice: at once, and again once the
    // debounced row rebuild lands. Both have to agree, or a filtered grid is
    // the whole library for that second - every album shuffling into place
    // over the ones being looked at, then back - which is what a cover change
    // made of a grid filtered down to its album.
    [Fact]
    public async Task A_library_change_keeps_the_album_grid_filtered_while_it_rebuilds()
    {
        var (vm, host) = Make(Song("Karma Police", "OK Computer", "Radiohead"), Song("Heroes", "Heroes", "Bowie"));
        host.CurrentKind = SidebarItemKind.Albums;
        vm.Repopulate();
        vm.FilterText = "computer";
        await vm.RebuildRowsImmediatelyAsync();

        var rebuilt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gridChanges = 0;
        vm.PropertyChanged += (_, e) =>
        {
            // Repopulate publishes the immediate grid first, then the scheduled
            // rebuild publishes its own. Wait for that second grid itself.
            if (e.PropertyName == nameof(LibraryBrowserViewModel.AlbumGridTiles)
                && Interlocked.Increment(ref gridChanges) == 2)
                rebuilt.TrySetResult();
        };

        vm.Repopulate();

        Assert.Equal("OK Computer", Assert.Single(vm.AlbumGridTiles).Name);

        await rebuilt.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal("OK Computer", Assert.Single(vm.AlbumGridTiles).Name);
    }

    [Fact]
    public void History_keeps_sort_state_independent_of_songs()
    {
        var (vm, host) = Make(Song("a", "One", "X"));

        Assert.Equal("TrackNumber", vm.SortColumn);

        host.CurrentKind = SidebarItemKind.History;
        Assert.Equal("LastPlayed", vm.SortColumn);
        Assert.False(vm.SortAscending);

        vm.SortByColumn("Title");
        Assert.Equal("Title", vm.SortColumn);
        // Only Songs' sort is persisted - History's is per-session.
        Assert.Null(host.PersistedSort);

        host.CurrentKind = SidebarItemKind.Songs;
        Assert.Equal("TrackNumber", vm.SortColumn);

        vm.SortByColumn("Album");
        Assert.Equal(("Album", true), host.PersistedSort);

        host.CurrentKind = SidebarItemKind.History;
        Assert.Equal("Title", vm.SortColumn);
    }

    [Fact]
    public void Clicking_the_same_column_twice_reverses_it()
    {
        var (vm, _) = Make(Song("a", "One", "X"));

        vm.SortByColumn("Title");
        Assert.True(vm.SortAscending);

        vm.SortByColumn("Title");
        Assert.False(vm.SortAscending);

        // A different column always starts ascending again.
        vm.SortByColumn("Album");
        Assert.True(vm.SortAscending);
    }

    [Fact]
    public void Expanding_an_album_is_an_accordion_and_orders_by_disc_then_track()
    {
        var (vm, _) = Make(
            new Track { Title = "second", Album = "One", DiscNumber = 1, TrackNumber = 2, Path = "/2.mp3" },
            new Track { Title = "first",  Album = "One", DiscNumber = 1, TrackNumber = 1, Path = "/1.mp3" },
            new Track { Title = "disc2",  Album = "One", DiscNumber = 2, TrackNumber = 1, Path = "/3.mp3" },
            new Track { Title = "other",  Album = "Two", DiscNumber = 1, TrackNumber = 1, Path = "/4.mp3" });
        vm.Repopulate();

        var one = vm.AlbumGridTiles.Single(t => t.Name == "One");
        var two = vm.AlbumGridTiles.Single(t => t.Name == "Two");

        vm.ToggleAlbumExpanded(one);
        Assert.Equal("One", vm.ExpandedAlbumName);
        Assert.Equal(new[] { "first", "second", "disc2" }, vm.ExpandedAlbumTracks.Select(t => t.Title));

        // Clicking the already-expanded album collapses it.
        vm.ToggleAlbumExpanded(one);
        Assert.Null(vm.ExpandedAlbumName);
        Assert.Empty(vm.ExpandedAlbumTracks);

        // A different one switches straight to it.
        vm.ToggleAlbumExpanded(one);
        vm.ToggleAlbumExpanded(two);
        Assert.Equal("Two", vm.ExpandedAlbumName);
    }

    // The arrow keys in the grid: the open album, if there is one, goes where
    // the selection goes, so the open album is still the selected one.
    [Fact]
    public void Moving_to_an_album_selects_it_alone_and_takes_an_open_album_along()
    {
        var (vm, _) = Make(Song("a", "One", "X"), Song("b", "Two", "Y"), Song("c", "Three", "Z"));
        vm.Repopulate();
        var one = vm.AlbumGridTiles.Single(t => t.Name == "One");
        var two = vm.AlbumGridTiles.Single(t => t.Name == "Two");
        var three = vm.AlbumGridTiles.Single(t => t.Name == "Three");
        vm.SetSelectedSubItems([one.AlbumGroupKey!, three.AlbumGroupKey!]);
        vm.ToggleAlbumExpanded(one);

        vm.MoveToAlbum(two);

        Assert.Equal([two.AlbumGroupKey!], vm.SelectedSubItems);
        Assert.Equal("Two", vm.ExpandedAlbumName);
        Assert.Equal(["b"], vm.ExpandedAlbumTracks.Select(t => t.Title));
    }

    [Fact]
    public void Moving_to_an_album_with_none_open_opens_nothing()
    {
        var (vm, _) = Make(Song("a", "One", "X"), Song("b", "Two", "Y"));
        vm.Repopulate();

        var two = vm.AlbumGridTiles.Single(t => t.Name == "Two");
        vm.MoveToAlbum(two);

        Assert.Equal([two.AlbumGroupKey!], vm.SelectedSubItems);
        Assert.Null(vm.ExpandedAlbumName);
    }

    [Fact]
    public void Dragging_off_the_album_grid_resolves_tracks_by_album()
    {
        var a = Song("a", "One", "X");
        var (vm, host) = Make(a, Song("b", "Two", "Y"));
        vm.Repopulate();
        var one = AlbumGroup.KeyOf(a)!;

        host.CurrentKind = SidebarItemKind.Albums;
        Assert.Equal(new[] { "a" }, vm.GetTracksForSubListItems(new[] { one }).Select(t => t.Title));

        host.CurrentKind = SidebarItemKind.Artists;
        Assert.Equal(new[] { "b" }, vm.GetTracksForSubListItems(new[] { "Y" }).Select(t => t.Title));

        host.CurrentKind = SidebarItemKind.Songs;
        Assert.Empty(vm.GetTracksForSubListItems(new[] { one }));
    }

    [Fact]
    public async Task Tile_grids_are_built_only_for_the_views_that_paint_them()
    {
        var (vm, host) = Make(Song("a", "One", "X"));
        host.CurrentKind = SidebarItemKind.Songs;
        vm.Repopulate();

        vm.FilterText = "nothing matches";
        await vm.RebuildRowsImmediatelyAsync();
        // Repopulate seeded the grids from the unfiltered library; a Songs-view
        // rebuild must not spend a full pass re-deriving them. See Tier 1.5.
        Assert.Single(vm.AlbumGridTiles);

        host.CurrentKind = SidebarItemKind.Albums;
        await vm.RebuildRowsImmediatelyAsync();
        // On Albums the filter does reach the grid.
        Assert.Empty(vm.AlbumGridTiles);
    }

    [Fact]
    public async Task A_playlist_view_shows_the_playlists_own_order()
    {
        var b = Song("b", "One", "X");
        var a = Song("a", "One", "X");
        var (vm, host) = Make(a, b);
        host.CurrentKind = SidebarItemKind.Playlist;
        host.CurrentPlaylist = new Playlist("mine", new List<Track> { b, a });
        vm.Repopulate();

        await vm.RebuildRowsImmediatelyAsync();

        // Playlists have a user-defined, drag-reorderable order, so the column
        // sort is ignored while viewing one.
        Assert.Equal(new[] { "b", "a" }, vm.Rows.Select(r => r.Track.Title));
    }

    // A song added to a playlist twice: playing one copy lights that row
    // alone, not both - and the first, when the song was started from a
    // queue that is not this playlist's.
    [Fact]
    public async Task Only_the_copy_playing_of_a_song_in_a_playlist_twice_is_lit()
    {
        var dup = Song("Tassels", "Syro", "Aphex Twin");
        var other = Song("Xtal", "SAW", "Aphex Twin");
        var (vm, host) = Make(dup, other);
        var playlist = new Playlist("mine", new List<Track> { dup, other, dup });
        host.CurrentKind = SidebarItemKind.Playlist;
        host.CurrentPlaylist = playlist;
        host.CurrentlyPlayingTrack = dup;
        host.CurrentlyPlayingEntryId = playlist.Entries[2].EntryId;
        vm.Repopulate();

        await vm.RebuildRowsImmediatelyAsync();
        Assert.Equal(new[] { false, false, true }, vm.Rows.Select(r => r.IsCurrentlyPlaying));
        Assert.Equal(new[] { false, true, false }, vm.Rows.Select(r => r.IsBeforePlaying));

        host.CurrentlyPlayingEntryId = playlist.Entries[0].EntryId;
        vm.UpdatePlayingIndicators();
        Assert.Equal(new[] { true, false, false }, vm.Rows.Select(r => r.IsCurrentlyPlaying));
        Assert.DoesNotContain(vm.Rows, r => r.IsBeforePlaying);

        host.CurrentlyPlayingEntryId = Guid.NewGuid();
        vm.UpdatePlayingIndicators();
        Assert.Equal(new[] { true, false, false }, vm.Rows.Select(r => r.IsCurrentlyPlaying));
    }
}
