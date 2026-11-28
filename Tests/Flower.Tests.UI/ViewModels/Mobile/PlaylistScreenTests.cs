using System;
using System.Collections.Generic;
using System.Linq;

using Avalonia.Headless.XUnit;

using Flower.Models;
using Flower.Tests.TestSupport;
using Flower.ViewModels;
using Flower.ViewModels.Mobile;

using Xunit;

using Track = Flower.Models.Track;

namespace Flower.Tests.ViewModels.Mobile;

// A song's menu on a playlist's own screen, on the view model.
[Collection("PlatformDataDirectory")]
public class PlaylistScreenTests : PinnedDataDirectory
{
    public PlaylistScreenTests() => TestIoc.EnsureConfigured();

    private const string PlaylistName = "Songs to hum badly";

    private static Track SomeTrack(string title) => new()
    {
        Title = title,
        Album = "Bee Thousand",
        Artists = "Guided by Voices",
        Path = "/music/" + title + ".flac",
        DateAdded = DateTimeOffset.UtcNow,
    };

    private static Library LibraryWithPlaylist(int songs)
    {
        var tracks = Enumerable.Range(0, songs).Select(i => SomeTrack("Song " + i)).ToList();
        var library = new Library(tracks);
        library.AddPlaylist(new Playlist(PlaylistName, tracks));
        return library;
    }

    // Drilled into the playlist.
    private static MainViewModelHarness.MobileParts DrilledIn(int songs)
    {
        var parts = MainViewModelHarness.BuildMobile(LibraryWithPlaylist(songs), new MainPlaylist(new List<Track>()));
        var vm = parts.Mobile;
        vm.SelectTabCommand.Execute(nameof(MobileTab.Playlists));
        UiWait.Settle(() => vm.PlaylistPickerItems.Any(i => i.Name == PlaylistName), "the playlist never reached the picker");
        vm.SelectPlaylistCommand.Execute(vm.PlaylistPickerItems.First(i => i.Name == PlaylistName));
        UiWait.Settle(() => vm.IsShowingPlaylistTracks && vm.CurrentPlaylistHeader != null, "never drilled into the playlist");
        return parts;
    }

    // A playlist's song, long-pressed on its screen, can be taken out of it -
    // and the song stays in the library.
    [AvaloniaFact]
    public void A_songs_menu_on_its_playlist_takes_it_out_of_the_playlist()
    {
        using var scope = DrilledIn(3);
        var vm = scope.Mobile;
        var playlist = vm.CurrentPlaylist!;
        var row = vm.Main.Rows.Single(r => r.Track.Title == "Song 1");

        vm.OpenTrackActionsCommand.Execute(row);
        vm.RunSongActionCommand.Execute(vm.SongActions.Single(e => e.Action == MenuAction.RemoveFromPlaylist));

        Assert.Equal(MobileSheet.None, vm.ActiveSheet);
        Assert.Equal(["Song 0", "Song 2"], playlist.Tracks.Select(t => t.Title));
        UiWait.Settle(() => vm.Main.Rows.Count == 2, "the playlist's screen still lists the song");
        Assert.Contains(vm.Main.Library.Tracks, t => t.Title == "Song 1");
    }

    // The same song anywhere but its playlist's screen is not the playlist's.
    [AvaloniaFact]
    public void A_songs_menu_off_a_playlist_offers_no_removal_from_one()
    {
        using var scope = DrilledIn(3);
        var vm = scope.Mobile;
        vm.SelectTabCommand.Execute(nameof(MobileTab.Songs));
        UiWait.Settle(() => vm.CurrentPlaylist == null && vm.Main.Rows.Count == 3, "never reached Songs");

        vm.OpenTrackActionsCommand.Execute(vm.Main.Rows[0]);

        Assert.DoesNotContain(vm.SongActions, e => e.Action == MenuAction.RemoveFromPlaylist);
    }
}
