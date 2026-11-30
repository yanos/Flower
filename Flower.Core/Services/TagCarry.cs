using System;
using System.Collections.Generic;
using System.Linq;

using Flower.Importer;

namespace Flower.Services;

// A song's tags and pictures copied from its old file into its new one, file
// to file. Not by way of a Track, which is what Flower shows of them: one
// genre, names joined with commas, no MusicBrainz ids, one picture.
//
// Fields other programs add are copied where the new file has none by that
// name (CustomFields). ReplayGain stays the new file's own: it describes the
// audio, not the song.
public static class TagCarry
{
    // dropPictures: the old file has none and is drawn with its folder's
    // cover, which a picture in the new one would hide.
    public static void Copy(TagLib.File from, TagLib.File to, bool dropPictures)
    {
        // Older ID3 cannot hold several names in a field, or sort names.
        if (to.TagTypes.HasFlag(TagLib.TagTypes.Id3v2) && to.GetTag(TagLib.TagTypes.Id3v2) is TagLib.Id3v2.Tag id3)
            id3.Version = 4;

        var source = SongTag.Of(from);
        var target = SongTag.Of(to);
        string[] Names(string frame, string[] read) => SongTag.SlashSeparated(from, frame) is { } whole ? [whole] : read;

        target.Title = source.Title;
        target.TitleSort = source.TitleSort;
        target.Subtitle = source.Subtitle;
        target.Description = source.Description;
        target.Performers = Names("TPE1", source.Performers);
        target.PerformersSort = Names("TSOP", source.PerformersSort);
        target.AlbumArtists = Names("TPE2", source.AlbumArtists);
        target.AlbumArtistsSort = source.AlbumArtistsSort;
        target.Composers = Names("TCOM", source.Composers);
        target.ComposersSort = Names("TSOC", source.ComposersSort);
        target.Conductor = SongTag.SlashSeparated(from, "TPE3") ?? source.Conductor;
        target.RemixedBy = SongTag.SlashSeparated(from, "TPE4") ?? source.RemixedBy;
        target.Album = source.Album;
        target.AlbumSort = source.AlbumSort;
        target.Comment = source.Comment;
        target.Genres = source.Genres;
        target.Year = source.Year;
        target.Track = source.Track;
        target.TrackCount = source.TrackCount;
        target.Disc = source.Disc;
        target.DiscCount = source.DiscCount;
        target.Lyrics = source.Lyrics;
        target.Grouping = source.Grouping;
        target.BeatsPerMinute = source.BeatsPerMinute;
        target.InitialKey = source.InitialKey;
        target.Copyright = source.Copyright;
        target.Publisher = source.Publisher;
        target.ISRC = source.ISRC;
        // Xiph and MP4 tags throw on null here; empty clears.
        target.MusicBrainzArtistId = source.MusicBrainzArtistId ?? "";
        target.MusicBrainzReleaseGroupId = source.MusicBrainzReleaseGroupId ?? "";
        target.MusicBrainzReleaseId = source.MusicBrainzReleaseId ?? "";
        target.MusicBrainzReleaseArtistId = source.MusicBrainzReleaseArtistId ?? "";
        target.MusicBrainzTrackId = source.MusicBrainzTrackId ?? "";
        target.MusicBrainzDiscId = source.MusicBrainzDiscId ?? "";
        target.MusicBrainzReleaseStatus = source.MusicBrainzReleaseStatus ?? "";
        target.MusicBrainzReleaseType = source.MusicBrainzReleaseType ?? "";
        target.MusicBrainzReleaseCountry = source.MusicBrainzReleaseCountry ?? "";
        CompilationFlag.Write(to, CompilationFlag.Read(from));
        CustomFields.CopyDate(from, to, source.Year);
        CustomFields.Copy(from, to);

        if (from.Tag.Pictures.Length > 0)
        {
            CopyPictures(from, to);
        }
        else if (dropPictures)
        {
            to.Tag.Pictures = [];
        }
    }

    // What makes a file one of an album: the album's own tags, and its cover
    // for a file with none. The song's stay the file's.
    public static void CopyAlbum(TagLib.File from, TagLib.File to)
    {
        if (to.TagTypes.HasFlag(TagLib.TagTypes.Id3v2) && to.GetTag(TagLib.TagTypes.Id3v2) is TagLib.Id3v2.Tag id3)
            id3.Version = 4;

        var source = SongTag.Of(from);
        var target = SongTag.Of(to);
        target.Album = source.Album;
        target.AlbumSort = source.AlbumSort;
        target.AlbumArtists = SongTag.SlashSeparated(from, "TPE2") is { } whole ? [whole] : source.AlbumArtists;
        target.AlbumArtistsSort = source.AlbumArtistsSort;
        CompilationFlag.Write(to, CompilationFlag.Read(from));
        if (to.Tag.Pictures.Length == 0)
            CopyPictures(from, to);
    }

    private static void CopyPictures(TagLib.File from, TagLib.File to) =>
        to.Tag.Pictures = from.Tag.Pictures
            .Select(p => (TagLib.IPicture)new TagLib.Picture(p.Data)
            {
                Type = p.Type, MimeType = p.MimeType, Description = p.Description,
            })
            .ToArray();
}

// How a file's tags are reached where TagLib's general way loses some.
public static class SongTag
{
    // An Ogg file's general tag has no publisher or ISRC; the comment it
    // stands for has both.
    public static TagLib.Tag Of(TagLib.File file) =>
        file is TagLib.Ogg.File && file.GetTag(TagLib.TagTypes.Xiph, true) is { } comment ? comment : file.Tag;

    public static string? SlashSeparated(TagLib.File file, string frameId) =>
        Importer.Importer.SlashSeparated(Importer.Importer.Id3v23(file), frameId);
}
