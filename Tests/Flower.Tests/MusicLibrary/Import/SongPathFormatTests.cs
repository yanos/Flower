using System.IO;
using System.Linq;

using Flower.Models;
using Flower.Services;

using Xunit;

namespace Flower.Tests.MusicLibrary.Import;

// Where a song copied into the library is filed, from the formats set in
// Settings > Library.
public class SongPathFormatTests
{
    private static Track Song(string? title = "Night Prowler", uint track = 10, uint disc = 1, uint discs = 1, string? year = "1979") => new()
    {
        Title = title,
        Artists = "AC/DC",
        AlbumArtists = "AC/DC",
        Album = "Highway to Hell",
        TrackNumber = track,
        DiscNumber = disc,
        DiscCount = discs,
        Year = year,
        Genre = "Rock",
    };

    [Fact]
    public void The_default_files_by_album_artist_and_album_and_keeps_the_name()
    {
        var (folders, name) = SongPathFormat.Default.For(Song(), "track10");

        Assert.Equal(["AC_DC", "Highway to Hell"], folders);
        Assert.Equal("track10", name);
    }

    [Fact]
    public void A_song_without_tags_goes_under_unknown_names()
    {
        var (folders, name) = new SongPathFormat(SongPathFormat.DefaultFolderFormat, SongPathFormat.DefaultFileNameFormat)
            .For(null, "track10");

        Assert.Equal(["Unknown Artist", "Unknown Album"], folders);
        Assert.Equal("track10", name);
    }

    [Fact]
    public void Bracketed_text_is_left_out_when_a_tag_in_it_is_empty()
    {
        var format = new SongPathFormat("{Album Artist}/[{Year} - ]{Album}", null);

        Assert.Equal(["AC_DC", "1979 - Highway to Hell"], format.For(Song(), "x").Folders);
        Assert.Equal(["AC_DC", "Highway to Hell"], format.For(Song(year: null), "x").Folders);
    }

    [Theory]
    [InlineData(10u, 1u, 1u, "10 Night Prowler")]
    [InlineData(3u, 2u, 2u, "2-03 Night Prowler")]
    [InlineData(0u, 1u, 1u, "Night Prowler")]
    public void The_default_name_numbers_the_disc_only_on_an_album_of_several(uint track, uint disc, uint discs, string expected)
    {
        var format = new SongPathFormat("", SongPathFormat.DefaultFileNameFormat);

        Assert.Equal(expected, format.For(Song(track: track, disc: disc, discs: discs), "x").Name);
    }

    [Fact]
    public void A_song_without_a_title_keeps_its_own_name()
    {
        var format = new SongPathFormat("", SongPathFormat.DefaultFileNameFormat);

        Assert.Equal("10 track10", format.For(Song(title: null), "track10").Name);
    }

    [Fact]
    public void A_format_cannot_climb_out_of_the_library_folder()
    {
        var format = new SongPathFormat("/../{Album}/..", "../{Title}");

        var (folders, name) = format.For(Song(), "x");

        Assert.Equal(["Highway to Hell"], folders);
        Assert.DoesNotContain("..", name);
        Assert.DoesNotContain(Path.DirectorySeparatorChar, name);
    }

    [Fact]
    public void Tag_names_ignore_case_and_spaces()
    {
        var (folders, name) = new SongPathFormat("{albumartist}/{ GENRE }", "{TRACK}").For(Song(), "x");

        Assert.Equal(["AC_DC", "Rock"], folders);
        Assert.Equal("10", name);
    }

    [Fact]
    public void A_full_date_files_as_its_year()
    {
        var format = new SongPathFormat("{Year}", null);

        Assert.Equal(["1979"], format.For(Song(year: "1979-07-27"), "x").Folders);
    }

    [Fact]
    public void An_empty_folder_format_files_at_the_top()
    {
        Assert.Empty(new SongPathFormat("", null).For(Song(), "x").Folders);
    }

    // The server files by this and a device predicts where it will, so a
    // kept name has to be one every device can hold, not only this one.
    [Fact]
    public void A_kept_name_is_made_one_every_system_can_hold()
    {
        Assert.Equal("What's Going On_", SongPathFormat.Default.For(Song(), "What's Going On?").Name);
    }

    [Theory]
    [InlineData("CON", "CON_")]
    [InlineData("nul", "nul_")]
    [InlineData("Com1.live", "Com1_.live")]
    [InlineData("CONCERT", "CONCERT")]
    public void A_name_Windows_keeps_for_a_device_is_changed(string original, string expected)
    {
        Assert.Equal(expected, SongPathFormat.Default.For(Song(), original).Name);
        var song = Song();
        song.Album = original;
        Assert.Equal([expected], new SongPathFormat("{Album}", null).For(song, "x").Folders);
    }

    // Linux and macOS count a name's length in bytes, and a character outside
    // ASCII takes up to four of them.
    [Theory]
    [InlineData("a")]
    [InlineData("夜")]
    [InlineData("😀")]
    public void A_long_name_is_shortened_to_whole_characters_a_disk_will_take(string character)
    {
        var name = SongPathFormat.Default.For(Song(), string.Concat(Enumerable.Repeat(character, 300))).Name;

        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(name + " 12.flac"), 1, 255);
        Assert.Equal(string.Concat(Enumerable.Repeat(character, name.Length / character.Length)), name);
    }
}
