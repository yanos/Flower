using System.Collections.Generic;
using System.Linq;

using Avalonia.Headless.XUnit;
using Avalonia.Threading;

using Flower.Models;
using Flower.Tests.TestSupport;
using Flower.ViewModels;
using Flower.ViewModels.Mobile;

using Xunit;

namespace Flower.Tests.ViewModels.Mobile;

// The phone's Track Info sheet, on its view models: which songs a menu opens
// it over, and how it steps along a list. Each edit goes through the
// TrackInfoViewModel the sheet builds for what it shows (TrackInfoView.Populate).
[Collection("PlatformDataDirectory")]
public class MobileTrackInfoTests : PinnedDataDirectory
{
    // Track Info from the album menu edits every song of the album: the
    // common tags in the boxes, "Multiple values" where they differ, and only
    // what is typed applied to them all - the titles stay their own.
    [AvaloniaFact]
    public void Track_info_from_the_album_menu_edits_every_song_of_the_album()
    {
        var tracks = new List<Track>
        {
            Song("Skills", 3, "Avant Hard", "Add N To (X)"),
            Song("Fyuz", 5, "Avant Hard", "Add N To (X)"),
            Song("Robot New York", 2, "Avant Hard", "Add N To (X)"),
        };
        using var parts = Build(tracks);
        var vm = parts.Mobile;

        OpenFromAlbumMenu(vm, tracks);
        var info = Sheet(vm);
        Assert.Equal(tracks.ToHashSet(), info.Tracks.ToHashSet());
        Assert.Equal("", info.Title.Text);
        Assert.Equal("Add N To (X)", info.Artists.Text);

        info.Artists.Text = "Add N to (X)";
        info.Save();

        Assert.Null(info.SaveError);
        Assert.All(tracks, t => Assert.Equal("Add N to (X)", t.Artists));
        Assert.Equal(["Skills", "Fyuz", "Robot New York"], tracks.Select(t => t.Title));
    }

    // One song's Track Info steps along the list it was opened from, a song
    // at a time - and the sheet over a whole album has nowhere to step.
    [AvaloniaFact]
    public void Track_info_for_one_song_steps_through_its_list()
    {
        var tracks = new List<Track> { Song("One", 1, "A", "X"), Song("Two", 2, "A", "X"), Song("Three", 3, "A", "X") };
        using var parts = Build(tracks);
        var vm = parts.Mobile;
        vm.SelectTabCommand.Execute(nameof(MobileTab.Songs));
        UiWait.Settle(() => vm.Main.Rows.Count == 3, "never reached the Songs tab");

        var order = vm.Main.Rows.Select(r => r.Track).ToList();
        vm.OpenTrackActionsCommand.Execute(vm.Main.Rows[0]);
        vm.ViewTrackInfoCommand.Execute(null);
        Assert.True(vm.CanStepTrackInfo);
        Assert.False(vm.HasPreviousTrackInfo);
        Assert.True(vm.HasNextTrackInfo);

        // What the sheet does on its arrow: save, then step.
        var info = Sheet(vm);
        info.Title.Text = "Renamed";
        info.Save();
        vm.StepTrackInfo(+1, saved: true);

        Assert.Equal("Saved · 2 of 3", vm.TrackInfoPosition);
        Assert.Equal("Renamed", order[0].Title);
        Assert.Equal(order[1].Title, Sheet(vm).Title.Text);
        Assert.True(vm.HasPreviousTrackInfo);

        vm.StepTrackInfo(+1);
        Assert.Equal("3 of 3", vm.TrackInfoPosition);
        Assert.Equal(order[2].Title, Sheet(vm).Title.Text);
        Assert.False(vm.HasNextTrackInfo);
        vm.StepTrackInfo(+1);
        Assert.Equal(order[2].Title, Sheet(vm).Title.Text);

        vm.StepTrackInfo(-2);
        Assert.Equal("Renamed", Sheet(vm).Title.Text);

        vm.CloseSheetCommand.Execute(null);
        OpenFromAlbumMenu(vm, tracks);
        Assert.False(vm.CanStepTrackInfo);
    }

    // Songs of the paired server, which an admin's phone may edit.
    // Closing the sheet used to drop what had been typed without a word.
    [AvaloniaFact]
    public void Closing_track_info_with_unsaved_edits_asks_first()
    {
        var tracks = new List<Track> { Song("One", 1, "A", "X"), Song("Two", 2, "A", "X") };
        using var parts = Build(tracks);
        OpenFromAlbumMenu(parts.Mobile, tracks);
        var info = Sheet(parts.Mobile);
        Assert.True(info.TryClose());

        info.Album.Text = "B";
        Assert.False(info.TryClose());
        Assert.True(info.IsAskingToSave);

        info.KeepEditing();
        Assert.False(info.IsAskingToSave);
        Assert.Equal("B", info.Album.Text);

        info.Save();
        Assert.True(info.TryClose());
    }

    private static Track Song(string title, uint n, string album, string artist) => new()
    {
        Title = title, Album = album, Artists = artist, TrackNumber = n,
        OriginDeviceFingerprint = "server-fp", OriginTrackId = $"t{n}",
    };

    private static MainViewModelHarness.MobileParts Build(List<Track> tracks)
    {
        var parts = MainViewModelHarness.BuildMobile(new Library(tracks), new MainPlaylist(tracks));
        parts.Parts.AppSettings.PairedServerFingerprint = "server-fp";
        parts.Parts.AppSettings.PairedServerGrantsAdmin = true;
        return parts;
    }

    private static void OpenFromAlbumMenu(MobileMainViewModel vm, List<Track> tracks)
    {
        vm.OpenAlbumActionsCommand.Execute(new AlbumTileViewModel
        {
            Name = tracks[0].Album!, Artist = tracks[0].Artists!, Tracks = tracks, RepresentativeTrack = tracks[0],
        });
        vm.ViewAlbumActionTargetTrackInfoCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
    }

    // What the sheet fills itself from when it opens or steps.
    private static TrackInfoViewModel Sheet(MobileMainViewModel vm)
    {
        Assert.True(vm.IsShowingTrackInfo);
        var info = vm.Main.TrackInfo();
        info.Load(vm.TrackInfoTracks);
        return info;
    }
}
