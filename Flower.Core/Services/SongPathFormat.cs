using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

using Flower.Models;
using Flower.Persistence;

namespace Flower.Services;

// Where a song copied into the library goes below its library folder: folders
// built from its tags and, when FileNameFormat is set, a file name too. Null
// keeps the file's own name. Set in Settings > Library
// (MusicLibrarySettings.ImportFolderFormat and friends). An unpaired device
// files its drops by its own; a paired one by its server's, which also files
// what an owner's device uploads from the server's folder (LibraryIngest).
// See docs/SYNC-PLAN.md, "Where added songs go".
//
// A format names tags in braces, {Album Artist} or {albumartist} alike, and "/"
// starts a folder. Text in square brackets is left out when a tag inside it is
// empty, so "[{Disc}-]{Track}" gives "03" on a one-disc album. A tag empty
// outside brackets stands in as "Unknown Artist" and the like; a folder that
// still comes out empty is skipped. A value's own slashes never make folders.
public sealed record SongPathFormat(string? FolderFormat, string? FileNameFormat)
{
    public const string DefaultFolderFormat = "{Album Artist}/{Album}";
    public const string DefaultFileNameFormat = "[{Disc}-][{Track} ]{Title}";

    public static SongPathFormat Default { get; } = new(DefaultFolderFormat, null);

    // The tags a format can name, as Settings lists them.
    public static IReadOnlyList<string> TagNames { get; } =
        ["Album Artist", "Artist", "Album", "Title", "Track", "Disc", "Year", "Genre", "Composer"];

    // The folders below the library folder, outermost first, and the file's
    // name without its extension. A kept name is made portable too: the
    // server files by this, and a device predicts where it will.
    public (IReadOnlyList<string> Folders, string Name) For(Track? tags, string originalName)
    {
        var ownName = Segment(originalName, "Untitled");
        var folders = Expand(FolderFormat ?? "", tags, ownName)
            .Split(['/', '\\'])
            .Select(f => Segment(f, ""))
            .Where(f => f.Length > 0)
            .ToList();
        var name = FileNameFormat is { } format
            ? Segment(Expand(format, tags, ownName), ownName)
            : ownName;
        return (folders, name);
    }

    // The same as one relative path with "/" between folders, as the server
    // and the wire spell it.
    public string RelativePathFor(Track? tags, string originalName, string extension)
    {
        var (folders, name) = For(tags, originalName);
        return string.Join('/', [.. folders, name + extension]);
    }

    public static SongPathFormat From(MusicLibrarySettings settings) => new(
        settings.ImportFolderFormat ?? "",
        settings.RenameImportsFromTags ? settings.ImportFileNameFormat ?? "" : null);

    public static SongPathFormat From(SongPathFormatDto dto) => new(dto.FolderFormat, dto.FileNameFormat);

    public SongPathFormatDto ToDto() => new(FolderFormat ?? "", FileNameFormat);

    // For the logs: both halves, quoted, so an empty folder format shows.
    public override string ToString() =>
        $"\"{FolderFormat}\"" + (FileNameFormat is { } name ? $" named \"{name}\"" : " keeping file names");

    // A tag made into one folder or file name that Windows, macOS and Linux
    // all accept, whichever this runs on - a server files songs for devices of
    // every kind. No leading dot either: it would hide the folder from every
    // scan (Importer.IsUnderHiddenFolder).
    public static string Segment(string? value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
            return fallback;
        var cleaned = new string(value.Select(c => ForbiddenInNames.Contains(c) || char.IsControl(c) ? '_' : c).ToArray())
            .Trim().Trim('.', ' ');
        cleaned = Shortened(cleaned).TrimEnd('.', ' ');
        if (cleaned.Length == 0)
            return fallback;

        // CON, NUL, COM1 and the rest are devices on Windows, with any
        // extension after them.
        var stemLength = cleaned.IndexOf('.') is var dot and >= 0 ? dot : cleaned.Length;
        return ReservedOnWindows.Contains(cleaned[..stemLength].TrimEnd(' '))
            ? cleaned.Insert(stemLength, "_")
            : cleaned;
    }

    private const string ForbiddenInNames = "<>:\"/\\|?*";

    // Linux and macOS take 255 bytes of UTF-8 a name; this leaves room for an
    // extension and a number (" 12"), and never splits a character.
    private const int MaxSegmentBytes = 200;

    private static string Shortened(string value)
    {
        if (Encoding.UTF8.GetByteCount(value) <= MaxSegmentBytes)
            return value;

        var kept = new StringBuilder();
        var bytes = 0;
        var elements = StringInfo.GetTextElementEnumerator(value);
        while (elements.MoveNext())
        {
            var element = elements.GetTextElement();
            bytes += Encoding.UTF8.GetByteCount(element);
            if (bytes > MaxSegmentBytes)
                break;
            kept.Append(element);
        }
        return kept.ToString();
    }

    private static readonly HashSet<string> ReservedOnWindows = new(
        ["CON", "PRN", "AUX", "NUL",
         "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
         "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"],
        StringComparer.OrdinalIgnoreCase);

    // The path a made-up song would get, for Settings to show under the fields.
    public string Example()
    {
        var sample = new Track
        {
            Title = "Sinnerman",
            Artists = "Nina Simone",
            AlbumArtists = "Nina Simone",
            Album = "Pastel Blues",
            Year = "1965",
            Genre = "Jazz",
            TrackNumber = 9,
            DiscNumber = 1,
            DiscCount = 1,
        };
        var (folders, name) = For(sample, "sinnerman");
        return Path.Combine([.. folders, name + ".flac"]);
    }

    private static string Expand(string format, Track? tags, string originalName)
    {
        var output = new StringBuilder();
        StringBuilder? group = null;
        var groupHasEmptyTag = false;
        for (var i = 0; i < format.Length; i++)
        {
            var c = format[i];
            if (c == '[' && group == null)
            {
                group = new StringBuilder();
                groupHasEmptyTag = false;
                continue;
            }
            if (c == ']' && group != null)
            {
                if (!groupHasEmptyTag)
                    output.Append(group);
                group = null;
                continue;
            }

            var target = group ?? output;
            var close = c == '{' ? format.IndexOf('}', i + 1) : -1;
            if (close > i && Key(format[(i + 1)..close]) is { } key && IsKnown(key))
            {
                var value = ValueOf(key, tags);
                if (!string.IsNullOrWhiteSpace(value))
                    target.Append(value.Replace('/', '_').Replace('\\', '_'));
                else if (group != null)
                    groupHasEmptyTag = true;
                else
                    target.Append(FallbackFor(key, originalName));
                i = close;
                continue;
            }

            target.Append(c);
        }

        // A group never closed ends with the format.
        if (group != null && !groupHasEmptyTag)
            output.Append(group);
        return output.ToString();
    }

    private static string Key(string name) => new string(name.Where(c => !char.IsWhiteSpace(c)).ToArray()).ToLowerInvariant();

    private static bool IsKnown(string key) => TagNames.Any(t => Key(t) == key);

    private static string? ValueOf(string key, Track? tags) => tags == null ? null : key switch
    {
        "albumartist" => tags.EffectiveAlbumArtist,
        "artist" => tags.Artists,
        "album" => tags.Album,
        "title" => tags.Title,
        "track" => tags.TrackNumber > 0 ? tags.TrackNumber.ToString("00") : null,
        // Only on an album of more than one disc: "1-01" on a single disc says
        // nothing.
        "disc" => tags.DiscNumber > 0 && (tags.DiscCount > 1 || tags.DiscNumber > 1) ? tags.DiscNumber.ToString() : null,
        "year" => YearOf(tags.Year),
        "genre" => tags.Genre,
        "composer" => tags.Composers,
        _ => null,
    };

    // A full date ("1965-06-01") as its year.
    private static string? YearOf(string? year) =>
        year is { Length: > 4 } && year[..4].All(char.IsAsciiDigit) ? year[..4] : year;

    private static string FallbackFor(string key, string originalName) => key switch
    {
        "albumartist" or "artist" => "Unknown Artist",
        "album" => "Unknown Album",
        "title" => originalName,
        "year" => "Unknown Year",
        "genre" => "Unknown Genre",
        "composer" => "Unknown Composer",
        _ => "",
    };
}
