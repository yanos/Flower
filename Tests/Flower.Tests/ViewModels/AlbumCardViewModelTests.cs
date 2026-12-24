using System;
using System.Collections.Generic;
using System.Linq;

using Flower.Models;
using Flower.ViewModels;

using Xunit;

namespace Flower.Tests.ViewModels;

// What an open album says about itself, and how its songs are laid out and
// moved about in.
public class AlbumCardViewModelTests
{
    private static Track Song(int number, string artist = "Ada", uint disc = 1, string? year = "2013", double minutes = 4) => new()
    {
        Title = $"Song {number}", Artists = artist, TrackNumber = (uint)number, DiscNumber = disc, Year = year,
        Duration = TimeSpan.FromMinutes(minutes),
    };

    private static ArtistAlbumSectionViewModel Album(IReadOnlyList<Track> songs, string? artist = "Ada") =>
        new(new AlbumTileViewModel { Name = "Album", Artist = artist, RepresentativeTrack = songs[0], Tracks = songs })
        {
            ExpandedTracks = songs,
        };

    private static ArtistAlbumSectionViewModel Album(int songs) =>
        Album(Enumerable.Range(1, songs).Select(i => Song(i)).ToList());

    [Fact]
    public void Details_give_the_earliest_year_the_songs_and_the_length()
    {
        Assert.Equal(" · 2013 · 2 songs · 1h 10m", Album([Song(1, minutes: 30), Song(2, year: "2020", minutes: 40)]).Details);
        Assert.Equal(" · 1 song · 4m", Album([Song(1, year: null)]).Details);
        Assert.Equal("2013 · 1 song · 4m", Album([Song(1)], artist: null).Details);
    }

    [Theory]
    [InlineData("Various Artists", "Ada", "Marcel", true)]
    [InlineData("Ada", "Ada", "Marcel", true)]
    // The album's line says who it is by already.
    [InlineData("Ada", "Ada", "Ada feat. Marcel", false)]
    [InlineData("The Adas", "Ada", "Ada", false)]
    public void Each_song_s_artist_is_named_when_the_album_s_does_not_cover_it(string album, string first, string second, bool named)
    {
        Assert.Equal(named, Album([Song(1, first), Song(2, second)], album).NamesArtists);
    }

    [Fact]
    public void Only_a_long_album_of_one_disc_and_one_artist_splits_into_columns()
    {
        Assert.True(Album(11).CanSplit);
        Assert.False(Album(5).CanSplit);
        Assert.False(Album(Enumerable.Range(1, 11).Select(i => Song(i, $"Artist {i}")).ToList(), "Various Artists").CanSplit);
        Assert.False(Album(Enumerable.Range(1, 12).Select(i => Song(i, disc: i > 6 ? 2u : 1u)).ToList()).CanSplit);
    }

    [Fact]
    public void Left_and_right_move_along_the_line_between_two_columns()
    {
        var album = Album(11);
        album.ColumnBreak = 6;
        album.SelectTrack(album.TrackRows[1], toggle: false, rangeSelect: false);

        Assert.False(album.MoveAcross(right: false));
        Assert.True(album.MoveAcross(right: true));
        Assert.Equal("Song 8", album.CurrentTrack!.Title);
        Assert.False(album.MoveAcross(right: true));
        Assert.True(album.MoveAcross(right: false));
        Assert.Equal("Song 2", album.CurrentTrack!.Title);

        // The second column is one short: its last song is the nearest.
        album.SelectTrack(album.TrackRows[5], toggle: false, rangeSelect: false);
        album.MoveAcross(right: true);
        Assert.Equal("Song 11", album.CurrentTrack!.Title);
    }

    [Fact]
    public void Left_and_right_do_nothing_in_one_column()
    {
        var album = Album(11);
        album.SelectTrack(album.TrackRows[1], toggle: false, rangeSelect: false);

        Assert.False(album.MoveAcross(right: true));
        Assert.Equal("Song 2", album.CurrentTrack!.Title);
    }
}
