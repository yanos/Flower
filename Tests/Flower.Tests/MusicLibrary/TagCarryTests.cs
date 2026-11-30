using System;
using System.IO;
using System.Linq;

using Flower.Importer;
using Flower.Services;
using Flower.Tests.Decoding.Scenarios;
using Flower.Tests.TestSupport;

namespace Flower.Tests.MusicLibrary;

// "Keep the song's tags and cover", for every kind of file a replacement can be.
public sealed class TagCarryTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("flower-tag-carry").FullName;

    public void Dispose() => TempDirectory.DeleteWhenReleased(_folder);

    private string Copy(string resource)
    {
        var path = Path.Combine(_folder, Guid.NewGuid().ToString("N") + Path.GetExtension(resource));
        File.WriteAllBytes(path, Fixture.All.Single(f => f.ResourceName == resource).Bytes());
        return path;
    }

    private static TagLib.Picture Picture(byte seed, TagLib.PictureType type = TagLib.PictureType.FrontCover) =>
        new(new TagLib.ByteVector([0xFF, 0xD8, 0xFF, seed, seed, seed])) { Type = type, MimeType = "image/jpeg", Description = "x" };

    private static void Carry(string old, string target, bool dropPictures = false)
    {
        using var from = TagLib.File.Create(old);
        TagFileSave.Edit(target, file => TagCarry.Copy(from, file, dropPictures));
    }

    private string TaggedMp3()
    {
        var path = Copy("sine.mp3");
        using var file = TagLib.File.Create(path);
        ((TagLib.Id3v2.Tag)file.GetTag(TagLib.TagTypes.Id3v2, true)).Version = 4;
        var tag = file.Tag;
        tag.Title = "Song";
        tag.TitleSort = "Song, The";
        tag.Performers = ["Earth, Wind & Fire", "Guest"];
        tag.PerformersSort = ["Fire, Earth Wind &"];
        tag.AlbumArtists = ["Earth, Wind & Fire"];
        tag.Album = "Album";
        tag.Track = 3;
        tag.TrackCount = 9;
        tag.Disc = 1;
        tag.DiscCount = 2;
        tag.Year = 1975;
        tag.Genres = ["Soul", "Funk"];
        tag.Composers = ["A. Writer", "B. Writer"];
        tag.Comment = "note";
        tag.Lyrics = "la la";
        tag.BeatsPerMinute = 120;
        tag.Publisher = "Label";
        tag.ISRC = "ISRC1";
        tag.MusicBrainzTrackId = "mbid";
        tag.ReplayGainTrackGain = -6.5;
        tag.Pictures = [Picture(1), Picture(2, TagLib.PictureType.BackCover)];
        file.Save();
        return path;
    }

    [Theory]
    [InlineData("sine.flac")]
    [InlineData("sine.mp3")]
    [InlineData("sine-alac.m4a")]
    [InlineData("sine.ogg")]
    [InlineData("sine.opus")]
    [InlineData("sine.aiff")]
    [InlineData("sine-44k.wav")]
    public void Every_tag_of_the_old_file_is_in_the_new_one(string resource)
    {
        var target = Copy(resource);
        using (var file = TagLib.File.Create(target))
        {
            file.Tag.Title = "track01";
            file.Tag.Genres = ["Misc"];
            file.Tag.Copyright = "ripper";
            file.Tag.Pictures = [Picture(9)];
            file.Save();
        }

        Carry(TaggedMp3(), target);

        using var now = TagLib.File.Create(target);
        var tag = SongTag.Of(now);
        Assert.Equal("Song", tag.Title);
        Assert.Equal("Song, The", tag.TitleSort);
        Assert.Equal(["Earth, Wind & Fire", "Guest"], tag.Performers);
        Assert.Equal(["Fire, Earth Wind &"], tag.PerformersSort);
        Assert.Equal(["Earth, Wind & Fire"], tag.AlbumArtists);
        Assert.Equal(["Soul", "Funk"], tag.Genres);
        Assert.Equal(["A. Writer", "B. Writer"], tag.Composers);
        Assert.Equal((3u, 9u, 1u, 2u, 1975u, 120u), (tag.Track, tag.TrackCount, tag.Disc, tag.DiscCount, tag.Year, tag.BeatsPerMinute));
        Assert.Equal(("note", "la la", "Label", "ISRC1", "mbid"), (tag.Comment, tag.Lyrics, tag.Publisher, tag.ISRC, tag.MusicBrainzTrackId));
        Assert.True(string.IsNullOrEmpty(tag.Copyright));
        Assert.Equal([1, 2], now.Tag.Pictures.Select(p => (int)p.Data.Data[3]));

        // It describes the audio, which is the new file's.
        Assert.NotEqual(-6.5, tag.ReplayGainTrackGain);
    }

    // ID3v2.3 splits a name on its slashes (Importer.SlashSeparated).
    [Fact]
    public void A_name_with_a_slash_in_an_old_tag_stays_one_name()
    {
        var old = Copy("sine.mp3");
        using (var file = TagLib.File.Create(old))
        {
            ((TagLib.Id3v2.Tag)file.GetTag(TagLib.TagTypes.Id3v2, true)).Version = 3;
            file.Tag.Performers = ["yes/and"];
            file.Save();
        }
        var target = Copy("sine.flac");

        Carry(old, target);

        using var now = TagLib.File.Create(target);
        Assert.Equal(["yes/and"], now.Tag.Performers);
    }

    [Fact]
    public void A_song_drawn_with_its_folders_cover_does_not_get_the_new_files()
    {
        var target = Copy("sine.flac");
        using (var file = TagLib.File.Create(target))
        {
            file.Tag.Pictures = [Picture(9)];
            file.Save();
        }

        Carry(Copy("sine.mp3"), target, dropPictures: true);

        using var now = TagLib.File.Create(target);
        Assert.Empty(now.Tag.Pictures);
    }

    // The importer reads names from an ID3v2 tag where there is one.
    [Fact]
    public void Marking_a_flac_as_a_compilation_puts_no_id3_tag_in_it()
    {
        var path = Copy("sine.flac");
        using (var file = TagLib.File.Create(path))
        {
            Assert.True(CompilationFlag.Write(file, true));
            file.Save();
        }

        using var now = TagLib.File.Create(path);
        Assert.True(CompilationFlag.Read(now));
        Assert.Null(now.GetTag(TagLib.TagTypes.Id3v2));
    }

    // ── The exact date, and other programs' fields ───────────────────────

    private string CopyWithFields(string resource)
    {
        var path = Copy(resource);
        using var file = TagLib.File.Create(path);
        file.Tag.Year = 1989;
        if (file.GetTag(TagLib.TagTypes.Xiph) is TagLib.Ogg.XiphComment xiph)
        {
            xiph.SetField("DATE", "1989-04-17");
            xiph.SetField("MOOD", "Wistful");
            xiph.SetField("CATALOGNUMBER", "CAD 905", "CAD 906");
            xiph.SetField("MUSICBRAINZ_WORKID", "work");
            xiph.SetField("REPLAYGAIN_TRACK_GAIN", "-6.50 dB");
            xiph.SetField("ENCODER", "old encoder");
        }
        else if (file.GetTag(TagLib.TagTypes.Apple) is TagLib.Mpeg4.AppleTag apple)
        {
            apple.SetText(new TagLib.ByteVector(0xA9, (byte)'d', (byte)'a', (byte)'y'), "1989-04-17");
            apple.SetDashBoxes("com.apple.iTunes", "MOOD", ["Wistful"]);
            apple.SetDashBoxes("com.apple.iTunes", "CATALOGNUMBER", ["CAD 905", "CAD 906"]);
            apple.SetDashBoxes("com.apple.iTunes", "MusicBrainz Work Id", ["work"]);
            apple.SetDashBoxes("com.apple.iTunes", "replaygain_track_gain", ["-6.50 dB"]);
            apple.SetDashBoxes("com.apple.iTunes", "ENCODER", ["old encoder"]);
        }
        else
        {
            var id3 = (TagLib.Id3v2.Tag)file.GetTag(TagLib.TagTypes.Id3v2, true);
            id3.Version = 4;
            id3.SetTextFrame("TDRC", "1989-04-17");
            id3.SetTextFrame("TMOO", "Wistful");
            TagLib.Id3v2.UserTextInformationFrame.Get(id3, "CATALOGNUMBER", true).Text = ["CAD 905", "CAD 906"];
            TagLib.Id3v2.UserTextInformationFrame.Get(id3, "MusicBrainz Work Id", true).Text = ["work"];
            TagLib.Id3v2.UserTextInformationFrame.Get(id3, "REPLAYGAIN_TRACK_GAIN", true).Text = ["-6.50 dB"];
            TagLib.Id3v2.UserTextInformationFrame.Get(id3, "ENCODER", true).Text = ["old encoder"];
        }

        file.Save();
        return path;
    }

    // A field by any of the names the formats give it.
    private static string[] Field(TagLib.File file, params string[] names)
    {
        foreach (var name in names)
        {
            var values = file.GetTag(TagLib.TagTypes.Xiph) is TagLib.Ogg.XiphComment xiph ? xiph.GetField(name)
                : file.GetTag(TagLib.TagTypes.Apple) is TagLib.Mpeg4.AppleTag apple ? apple.GetDashBoxes("com.apple.iTunes", name) ?? []
                : file.GetTag(TagLib.TagTypes.Id3v2) is not TagLib.Id3v2.Tag id3 ? []
                : name.Length == 4 && TagLib.Id3v2.TextInformationFrame.Get(id3, name, false) is { } frame ? frame.Text
                : TagLib.Id3v2.UserTextInformationFrame.Get(id3, name, false)?.Text ?? [];
            if (values.Length > 0)
                return values;
        }

        return [];
    }

    public static TheoryData<string, string> Pairs()
    {
        string[] formats = ["sine.mp3", "sine.flac", "sine-alac.m4a", "sine.ogg", "sine.opus", "sine.aiff", "sine-44k.wav"];
        var pairs = new TheoryData<string, string>();
        foreach (var from in formats)
        {
            foreach (var to in formats)
                pairs.Add(from, to);
        }

        return pairs;
    }

    [Theory]
    [MemberData(nameof(Pairs))]
    public void The_date_and_custom_fields_are_copied_from_any_format_to_any_other(string from, string to)
    {
        var target = Copy(to);
        using (var before = TagLib.File.Create(target))
        {
            if (before.GetTag(TagLib.TagTypes.Xiph) is TagLib.Ogg.XiphComment xiph)
                xiph.SetField("ENCODER", "new encoder");
            before.Save();
        }

        Carry(CopyWithFields(from), target);

        using var now = TagLib.File.Create(target);
        Assert.Equal(1989u, now.Tag.Year);
        var date = now.GetTag(TagLib.TagTypes.Xiph) is TagLib.Ogg.XiphComment x ? x.GetFirstField("DATE")
            : now.GetTag(TagLib.TagTypes.Apple) is TagLib.Mpeg4.AppleTag a ? a.GetText(new TagLib.ByteVector(0xA9, (byte)'d', (byte)'a', (byte)'y'))[0]
            : ((TagLib.Id3v2.Tag)now.GetTag(TagLib.TagTypes.Id3v2)).GetTextAsString("TDRC");
        Assert.Equal("1989-04-17", date);
        Assert.Equal(["Wistful"], Field(now, "MOOD", "TMOO"));
        Assert.Equal(["CAD 905", "CAD 906"], Field(now, "CATALOGNUMBER"));
        Assert.Equal(["work"], Field(now, "MUSICBRAINZ_WORKID", "MusicBrainz Work Id", "MUSICBRAINZ WORK ID"));
        Assert.Empty(Field(now, "REPLAYGAIN_TRACK_GAIN", "replaygain_track_gain"));
        Assert.DoesNotContain("old encoder", Field(now, "ENCODER"));
    }

    [Fact]
    public void A_field_the_new_file_already_has_stays_its_own()
    {
        var target = Copy("sine.flac");
        using (var file = TagLib.File.Create(target))
        {
            ((TagLib.Ogg.XiphComment)file.GetTag(TagLib.TagTypes.Xiph)).SetField("CATALOGNUMBER", "REISSUE 1");
            file.Save();
        }

        Carry(CopyWithFields("sine.mp3"), target);

        using var now = TagLib.File.Create(target);
        Assert.Equal(["REISSUE 1"], Field(now, "CATALOGNUMBER"));
        Assert.Equal(["Wistful"], Field(now, "MOOD"));
    }
}
