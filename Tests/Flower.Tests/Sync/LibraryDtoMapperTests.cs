using Flower.Models;
using Flower.Services;

using Xunit;

namespace Flower.Tests.Sync;

// What a served song carries, per field that a receiving device cannot
// reconstruct for itself.
//
// These used to be written against the app's own embedded host and its twin
// mapper, which is gone; LibraryDtoMapper.ToTrackDto is the only implementation
// left, and it fills GET /api/flower/v1/library as well as the /rest browse
// endpoints - so a field missing here is a field missing from every synced
// placeholder on every client.
public class LibraryDtoMapperTests
{
    private static Track RealTrack(string title, string artist, string album, int durationSeconds = 200) =>
        new()
        {
            Title = title, Artists = artist, Album = album, TrackNumber = 1,
            Duration = TimeSpan.FromSeconds(durationSeconds), Year = "1999", Genre = "Rock",
            Path = $"/music/{title}.mp3",
        };

    // Track.RoundedSeconds, not a second inline Math.Round. A mapper that
    // truncated would report a Duration one second below SyncKey's own rounding
    // for any track whose fractional part is >= .5s - and SyncKey is what the
    // receiving side matches a placeholder against its own library by, so the
    // one track would fragment into two.
    [Fact]
    public void Duration_rounds_to_match_SyncKey_rather_than_truncating()
    {
        var track = new Track
        {
            Title = "Mata Zyklek", Artists = "Angine de Poitrine", Album = "Vol.II",
            Duration = TimeSpan.FromSeconds(369.888), Path = "/music/Mata Zyklek.mp3",
        };
        Assert.EndsWith("|370", track.SyncKey); // Sanity check on the premise itself.

        Assert.Equal(370, LibraryDtoMapper.ToTrackDto(track).Duration);
    }

    // The serving half of what Flower.Tests' LibrarySyncMapperTests reads back.
    // Both sides of the wire have to agree or the fields simply never arrive -
    // which is what happened to the technical fields for a whole release.
    [Fact]
    public void The_sort_tags_the_playback_options_the_encoder_profile_and_the_artwork_size_are_sent()
    {
        var track = new Track
        {
            Title = "Come Together", Artists = "The Beatles", Album = "Abbey Road",
            Duration = TimeSpan.FromSeconds(259), Path = "/music/come together.mp3",
            TitleSort = "Come Together", ArtistsSort = "Beatles, The",
            AlbumSort = "Abbey Road", ComposersSort = "Lennon, John",
            RememberPlaybackPosition = true, ResumePosition = TimeSpan.FromSeconds(754),
            IgnoreWhenShuffling = true, VolumeAdjustment = -20,
            EncoderProfile = "LAME 3.100, VBR (V0)",
            ArtWidth = 1400, ArtHeight = 1200,
        };

        var song = LibraryDtoMapper.ToTrackDto(track);

        Assert.Equal("Come Together", song.SortTitle);
        Assert.Equal("Beatles, The", song.SortArtist);
        Assert.Equal("Abbey Road", song.SortAlbum);
        Assert.Equal("Lennon, John", song.SortComposer);
        Assert.True(song.RememberPlaybackPosition);
        Assert.Equal(754, song.ResumePositionSeconds);
        Assert.True(song.IgnoreWhenShuffling);
        Assert.Equal(-20, song.VolumeAdjustment);
        Assert.Equal("LAME 3.100, VBR (V0)", song.EncoderProfile);
        Assert.Equal((1400, 1200), (song.ArtWidth, song.ArtHeight));
        // And a song with no picture says nothing, rather than a size of zero.
        Assert.Null(LibraryDtoMapper.ToTrackDto(new Track { Title = "Bare", Path = "/music/bare.mp3" }).ArtWidth);
    }

    // A song's cover is named as its album's, so an album whose songs carry
    // the same picture is fetched once - unless the song carries a picture
    // that is not its album's, which is then named by the song.
    [Fact]
    public void A_song_whose_picture_is_not_its_albums_names_its_own_cover()
    {
        var albumId = CatalogIdentity.AlbumId("Artist", "Album");
        Track Song(uint number, string? hash) => new()
        {
            Title = $"{number}", Album = "Album", AlbumArtists = "Artist", TrackNumber = number,
            ArtHash = hash, ArtWidth = hash == null ? 0 : 600, ArtHeight = hash == null ? 0 : 600,
            Path = $"/music/{number}.mp3",
        };
        var first = Song(1, "aaaa");
        var own = Song(2, "bbbb");
        var bare = Song(3, null);
        var album = LibrarySnapshot.Build([first, own, bare]).Album(albumId);

        Assert.Equal(own.Id.ToKey(), LibraryDtoMapper.ToTrackDto(own, album: album).CoverArt);
        Assert.Equal(albumId, LibraryDtoMapper.ToTrackDto(first, album: album).CoverArt);
        Assert.Equal(albumId, LibraryDtoMapper.ToTrackDto(bare, album: album).CoverArt);
    }

    // Songs given a cover together that is not their album's - some of an
    // album's songs, rather than all of them - carry one picture, so it goes
    // by one name: the first of them. Each by its own would have Track Info
    // call them "Multiple album art", and fetch the one picture once a song.
    [Fact]
    public void Songs_sharing_a_picture_that_is_not_their_albums_share_one_name_for_it()
    {
        var albumId = CatalogIdentity.AlbumId("Artist", "Album");
        var songs = Enumerable.Range(1, 4)
            .Select(n => new Track
            {
                Title = $"{n}", Album = "Album", AlbumArtists = "Artist", TrackNumber = (uint)n,
                ArtHash = n == 1 ? "aaaa" : "bbbb", ArtWidth = 600, ArtHeight = 600, Path = $"/music/{n}.mp3",
            })
            .ToList();
        var album = LibrarySnapshot.Build(songs).Album(albumId);

        var names = songs.Skip(1).Select(s => LibraryDtoMapper.ToTrackDto(s, album: album).CoverArt).Distinct();

        Assert.Equal(songs[1].Id.ToKey(), Assert.Single(names));
    }

    // The downloading side names its saved file with this, so a leading dot or
    // a stray case difference lands the track at "song..MP3".
    [Fact]
    public void Suffix_is_the_local_file_extension_lowercased_and_without_a_leading_dot()
    {
        var track = RealTrack("Come Together", "Beatles", "Abbey Road");
        track.Path = "/music/Come Together.MP3";

        Assert.Equal("mp3", LibraryDtoMapper.ToTrackDto(track).Suffix);
    }

    // The size the file had when last read, not a stat of every song: the
    // file here is not on disk at all.
    [Fact]
    public void Size_is_the_length_the_file_had_when_its_tags_were_last_read()
    {
        var track = RealTrack("Come Together", "Beatles", "Abbey Road");
        track.FileStamp = "4321:638000000000000000";

        Assert.Equal(4321, LibraryDtoMapper.ToTrackDto(track).Size);
    }

    [Fact]
    public void A_song_never_stamped_is_measured_on_disk()
    {
        var path = Path.Combine(Path.GetTempPath(), $"flower-size-{Guid.NewGuid():N}.mp3");
        File.WriteAllBytes(path, new byte[1234]);
        try
        {
            var track = RealTrack("Something", "Beatles", "Abbey Road");
            track.Path = path;

            Assert.Equal(1234, LibraryDtoMapper.ToTrackDto(track).Size);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // A tag edit grows or shrinks the file; the size served has to follow it.
    [Fact]
    public void A_write_of_Flowers_own_moves_the_size_served()
    {
        var path = Path.Combine(Path.GetTempPath(), $"flower-size-{Guid.NewGuid():N}.mp3");
        File.WriteAllBytes(path, new byte[1000]);
        try
        {
            var track = RealTrack("Octopus's Garden", "Beatles", "Abbey Road");
            track.Path = path;
            track.FileStamp = FileStamp.Of(path);
            var library = new Library([track]);

            library.WritingTo(path, () => File.WriteAllBytes(path, new byte[1500]));

            Assert.Equal(1500, LibraryDtoMapper.ToTrackDto(track).Size);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void The_song_id_is_the_tracks_own_stable_Id_not_its_tag_derived_SyncKey()
    {
        var track = RealTrack("Come Together", "Beatles", "Abbey Road", durationSeconds: 259);

        var song = LibraryDtoMapper.ToTrackDto(track);

        Assert.Equal(track.Id.ToKey(), song.Id);
        Assert.NotEqual(track.SyncKey, song.Id);
    }

    // SyncKey is derived from Title/Artist/Album and a rounded duration, so
    // serving it as the song id meant a tag edit here invalidated every id a
    // client was still holding - its next stream or download request 404'd,
    // indistinguishable from the server being unreachable.
    [Fact]
    public void The_song_id_survives_a_tag_edit_on_the_serving_device()
    {
        var track = RealTrack("Come Together", "Beatles", "Abbey Road", durationSeconds: 259);
        var before = LibraryDtoMapper.ToTrackDto(track).Id;

        track.Title = "Come Together (Remastered)";
        var after = LibraryDtoMapper.ToTrackDto(track).Id;

        Assert.Equal(before, after);
        Assert.NotEqual(track.SyncKey, after); // Sanity check on the premise: SyncKey did move.
    }

    // Flower's plays under our own name, and Music.app's count apart from
    // them: folded together, it would come back to the admin device that
    // reported it as this server's plays, on top of its own copy.
    [Fact]
    public void PlayCounts_carries_our_own_flower_plays_and_music_apps_count_apart()
    {
        var track = RealTrack("Come Together", "Beatles", "Abbey Road");
        track.PlayCount = 3;
        track.ImportedPlayCount = 4;

        var dto = LibraryDtoMapper.ToTrackDto(track, "self-1");
        Assert.Equal(3, dto.PlayCounts!["self-1"]);
        Assert.Equal(4, dto.ImportedPlayCount);
    }

    [Fact]
    public void PlayCounts_carries_forward_every_other_device_this_track_already_knows_about()
    {
        var track = RealTrack("Come Together", "Beatles", "Abbey Road");
        track.RemotePlayCounts = new Dictionary<string, int> { ["peer-2"] = 12 };

        Assert.Equal(12, LibraryDtoMapper.ToTrackDto(track, "self-1").PlayCounts!["peer-2"]);
    }

    // Without a fingerprint to name the tally, no counts are sent at all - what
    // the /rest browse endpoints do, and what a third-party client expects.
    [Fact]
    public void No_play_counts_are_sent_when_there_is_nobody_to_attribute_them_to()
    {
        var track = RealTrack("Come Together", "Beatles", "Abbey Road");
        track.PlayCount = 3;

        Assert.Null(LibraryDtoMapper.ToTrackDto(track).PlayCounts);
    }

    // A song's artist id has to point at an artist the album listing mentions,
    // which for a compilation is the album artist and never the track's own.
    [Fact]
    public void A_compilation_tracks_album_and_artist_ids_come_from_the_album_artist()
    {
        var track = new Track
        {
            Title = "One", Artists = "Artist A", AlbumArtists = "Various Artists",
            Album = "Compilation", Path = "/music/one.mp3",
        };

        var song = LibraryDtoMapper.ToTrackDto(track);

        Assert.Equal(CatalogIdentity.AlbumId("Various Artists", "Compilation"), song.AlbumId);
        Assert.Equal(CatalogIdentity.ArtistId("Various Artists"), song.ArtistId);
        Assert.Equal("Various Artists", song.DisplayAlbumArtist);
    }

    // The receiving end of LibrarySyncMapperTests' disc case: a field the
    // mapper does not send is one no placeholder can have.
    [Fact]
    public void Serves_the_disc_number()
    {
        var track = RealTrack("Helter Skelter", "Beatles", "The Beatles");
        track.DiscNumber = 2;
        track.DiscCount = 2;

        var dto = LibraryDtoMapper.ToTrackDto(track);

        Assert.Equal(2, dto.DiscNumber);
        Assert.Equal(2, dto.DiscCount);
    }
}
