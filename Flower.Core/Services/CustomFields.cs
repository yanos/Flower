using System;
using System.Collections.Generic;
using System.Linq;

namespace Flower.Services;

// The named text fields of a file that TagLib has no property for - a mood, a
// catalogue number, another program's own - and the exact date, of which TagLib
// gives only the year. Each format keeps them its own way: ID3 in TXXX frames
// and a few of their own, Xiph and APE under their names, MP4 in "----" boxes.
internal static class CustomFields
{
    private const string AppleMean = "com.apple.iTunes";

    private static readonly TagLib.ByteVector AppleDay = new(0xA9, (byte)'d', (byte)'a', (byte)'y');

    // What ID3 has a frame for and the others spell out.
    private static readonly (string Frame, string Name)[] Id3Frames =
    [
        ("TMOO", "MOOD"), ("TLAN", "LANGUAGE"), ("TDOR", "ORIGINALDATE"), ("TOPE", "ORIGINALARTIST"),
        ("TEXT", "LYRICIST"), ("TMED", "MEDIA"), ("TSST", "DISCSUBTITLE"),
    ];

    // Copied as properties (TagCarry), under every name the formats give them.
    private static readonly HashSet<string> Known = new(new[]
    {
        "TITLE", "TITLESORT", "SUBTITLE", "VERSION", "DESCRIPTION", "ARTIST", "ARTISTSORT", "ARTISTROLE", "ALBUMARTIST",
        "ALBUMARTISTSORT", "ENSEMBLE", "COMPOSER", "COMPOSERSORT", "ALBUM", "ALBUMSORT", "COMMENT", "COMMENTS", "GENRE", "DATE", "YEAR",
        "TRACK", "TRACKNUMBER", "TRACKTOTAL", "TOTALTRACKS", "DISC", "DISCNUMBER", "DISCTOTAL", "TOTALDISCS",
        "LYRICS", "UNSYNCEDLYRICS", "GROUPING", "CONTENTGROUP", "TEMPO", "BPM", "INITIALKEY", "COPYRIGHT",
        "CONDUCTOR", "REMIXEDBY", "REMIXER", "PUBLISHER", "ORGANIZATION", "LABEL", "ISRC", "COMPILATION", "ITUNESCOMPILATION",
        "METADATABLOCKPICTURE", "COVERART", "COVERARTMIME", "COVERARTFRONT", "COVERARTBACK",
        "MUSICBRAINZARTISTID", "MUSICBRAINZRELEASEGROUPID", "MUSICBRAINZALBUMID", "MUSICBRAINZALBUMARTISTID",
        "MUSICBRAINZTRACKID", "MUSICBRAINZDISCID", "MUSICBRAINZALBUMSTATUS", "MUSICBRAINZALBUMTYPE",
        "MUSICBRAINZALBUMRELEASECOUNTRY", "RELEASECOUNTRY",
    });

    // About the old file or its audio rather than the song.
    private static readonly string[] AboutTheFile =
    [
        "REPLAYGAIN", "R128", "MP3GAIN", "ITUNNORM", "ITUNSMPB", "ITUNESCDDB", "ENCODE", "ENCODING", "TOOL", "LAME", "ACCURATERIP", "CUETOOLS", "CUESHEET",
        "ACOUSTIDFINGERPRINT", "MAJORBRAND", "MINORVERSION", "COMPATIBLEBRANDS", "MD5", "LENGTH", "FILETYPE", "TAGGINGTIME",
    ];

    public static void Copy(TagLib.File from, TagLib.File to)
    {
        var has = Read(to).Select(f => Key(f.Name)).ToHashSet();
        foreach (var (name, values) in Read(from))
        {
            var key = Key(name);
            if (key.Length == 0 || Known.Contains(key)
                || AboutTheFile.Any(prefix => key.StartsWith(prefix, StringComparison.Ordinal))
                || !has.Add(key))
            {
                continue;
            }

            Write(to, name, values);
        }
    }

    // Where it says more than the year, which must be the year of what was copied.
    public static void CopyDate(TagLib.File from, TagLib.File to, uint year)
    {
        if (DateOf(from)?.Trim() is not { Length: > 4 } date || !date.StartsWith(year.ToString("0000"), StringComparison.Ordinal))
            return;

        if (Tag<TagLib.Ogg.XiphComment>(to, TagLib.TagTypes.Xiph) is { } xiph)
            xiph.SetField("DATE", date);
        if (Tag<TagLib.Mpeg4.AppleTag>(to, TagLib.TagTypes.Apple) is { } apple)
            apple.SetText(AppleDay, date);
        if (Tag<TagLib.Ape.Tag>(to, TagLib.TagTypes.Ape) is { } ape)
            ape.SetValue("Year", date);
        if (Tag<TagLib.Id3v2.Tag>(to, TagLib.TagTypes.Id3v2) is { } id3)
            id3.SetTextFrame("TDRC", date.TrimEnd('Z'));
    }

    private static string? DateOf(TagLib.File file) =>
        Tag<TagLib.Ogg.XiphComment>(file, TagLib.TagTypes.Xiph)?.GetFirstField("DATE")
        ?? Tag<TagLib.Mpeg4.AppleTag>(file, TagLib.TagTypes.Apple)?.GetText(AppleDay).FirstOrDefault()
        ?? Tag<TagLib.Ape.Tag>(file, TagLib.TagTypes.Ape)?.GetItem("Year")?.ToString()
        ?? Tag<TagLib.Id3v2.Tag>(file, TagLib.TagTypes.Id3v2)?.GetTextAsString("TDRC");

    private static List<(string Name, string[] Values)> Read(TagLib.File file)
    {
        var fields = new List<(string Name, string[] Values)>();
        if (Tag<TagLib.Id3v2.Tag>(file, TagLib.TagTypes.Id3v2) is { } id3)
        {
            fields.AddRange(id3.GetFrames<TagLib.Id3v2.UserTextInformationFrame>().Select(f => (f.Description ?? "", f.Text)));
            foreach (var (frame, name) in Id3Frames)
            {
                if (TagLib.Id3v2.TextInformationFrame.Get(id3, frame, false)?.Text is { Length: > 0 } text)
                    fields.Add((name, text));
            }
        }

        if (Tag<TagLib.Ogg.XiphComment>(file, TagLib.TagTypes.Xiph) is { } xiph)
            fields.AddRange(xiph.Select(name => (name, xiph.GetField(name))));

        if (Tag<TagLib.Ape.Tag>(file, TagLib.TagTypes.Ape) is { } ape)
        {
            fields.AddRange(ape
                .Where(name => ape.GetItem(name)?.Type == TagLib.Ape.ItemType.Text)
                .Select(name => (name, ape.GetItem(name).ToStringArray())));
        }

        if (Tag<TagLib.Mpeg4.AppleTag>(file, TagLib.TagTypes.Apple) is { } apple)
        {
            foreach (var box in apple.Where(b => b.BoxType == "----" && b.Children != null))
            {
                var parts = box.Children.OfType<TagLib.Mpeg4.AppleAdditionalInfoBox>().ToList();
                if (parts.Find(p => p.BoxType == "name")?.Text is { } name)
                    fields.Add((name, box.Children.OfType<TagLib.Mpeg4.AppleDataBox>().Select(d => d.Text).ToArray()));
            }
        }

        return fields
            .Select(f => (f.Name, Values: f.Values.Where(v => !string.IsNullOrWhiteSpace(v)).ToArray()))
            .Where(f => f.Values.Length > 0)
            .ToList();
    }

    private static void Write(TagLib.File file, string name, string[] values)
    {
        if (Tag<TagLib.Ogg.XiphComment>(file, TagLib.TagTypes.Xiph) is { } xiph)
            xiph.SetField(name.ToUpperInvariant(), values);
        if (Tag<TagLib.Mpeg4.AppleTag>(file, TagLib.TagTypes.Apple) is { } apple)
            apple.SetDashBoxes(AppleMean, name, values);
        if (Tag<TagLib.Ape.Tag>(file, TagLib.TagTypes.Ape) is { } ape)
            ape.SetValue(name, values);
        if (Tag<TagLib.Id3v2.Tag>(file, TagLib.TagTypes.Id3v2) is not { } id3)
            return;

        var frame = Id3Frames.FirstOrDefault(f => f.Name == Key(name)).Frame;
        if (frame != null)
            id3.SetTextFrame(frame, values);
        else
            TagLib.Id3v2.UserTextInformationFrame.Get(id3, name, true).Text = values;
    }

    private static T? Tag<T>(TagLib.File file, TagLib.TagTypes type) where T : TagLib.Tag => file.GetTag(type) as T;

    // "MusicBrainz Album Id" and "MUSICBRAINZ_ALBUMID" are one field.
    private static string Key(string name) => new(name.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());
}
