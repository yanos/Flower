using System;
using System.Collections.Generic;
using System.IO;

using Flower.Models;

namespace Flower.Services;

// A Track as it leaves this device: the one Track -> TrackDto mapping in the
// codebase, and what fills GET /api/flower/v1/library.
//
// It lived in Flower.Server as LibraryDtoMapper.ToTrackDto, which put Flower's own
// catalog mapping inside the OpenSubsonic adapter and made the sync manifest
// look like a by-product of a protocol it does not speak. The direction is the
// other way round: this produces the catalog, and the adapter reshapes what
// this produced. In Flower.Core so the server and the browser head reach the
// same one - the app already shares Track, LibrarySnapshot and CatalogIdentity
// with it, and this is the last piece of that path that was stranded.
//
// A field missing here is a field missing from every synced placeholder on
// every client, which is what happened to the technical fields for a whole
// release; LibraryDtoMapperTests is what holds each of them down.
public static class LibraryDtoMapper
{
    // A song as a guest's device sees it - see GetLibrary.
    public static TrackDto ForGuest(TrackDto song, string guestFingerprint) => song with
    {
        PlayCounts = song.PlayCounts?.TryGetValue(guestFingerprint, out var own) == true
            ? new Dictionary<string, int> { [guestFingerprint] = own }
            : null,
        ImportedPlayCount = null,
        SkipCounts = song.SkipCounts?.TryGetValue(guestFingerprint, out var ownSkips) == true
            ? new Dictionary<string, int> { [guestFingerprint] = ownSkips }
            : null,
        ImportedSkipCount = null,
        LastPlayed = null,
        ResumePositionSeconds = null,
    };

    public static string SuffixOf(Track track) =>
        track.Path is null ? "" : Path.GetExtension(track.Path).TrimStart('.').ToLowerInvariant();

    public static string ContentTypeOf(Track track) =>
        AudioFormats.ContentType(SuffixOf(track));

    // selfFingerprint is this server's own DeviceIdentity.Fingerprint, and is
    // what makes the PlayCounts field below meaningful - it names whose tally
    // the count is. GET /api/flower/v1/library (see SyncEndpoints) is the one
    // caller, and passes it; it is optional so a test can map a track without
    // one, and then no counts are sent.
    // paths is the server library's own PathRules (Library.PathRules), which
    // knows the folders it scans - what RelativePath below is relative *to*.
    // Optional only so a test can map a track without a folder configuration;
    // every caller in the server passes it.
    // album is the track's album as the snapshot holds it, which decides
    // whether CoverArt names the album's cover or another of its songs'
    // (AlbumCover.CoverArtId); without it, the album's.
    // One song's listening as GET /listening serves it, in the same terms the
    // catalog serves it in (ToTrackDto) - the two must not disagree, or a
    // device would read every delta as a change against its last pull.
    public static TrackListeningDto ToListeningDto(Track track, string selfFingerprint) => new(
        Id: track.Id.ToKey(),
        PlayCounts: PlayCountsOf(track, selfFingerprint),
        ImportedPlayCount: track.ImportedPlayCount > 0 ? track.ImportedPlayCount : null,
        LastPlayed: track.LastPlayedAt,
        ResumePositionSeconds: ResumeSecondsOf(track),
        RememberPlaybackPosition: track.RememberPlaybackPosition,
        IgnoreWhenShuffling: track.IgnoreWhenShuffling,
        VolumeAdjustment: track.VolumeAdjustment,
        SkipCounts: SkipCountsOf(track, selfFingerprint),
        ImportedSkipCount: track.ImportedSkipCount > 0 ? track.ImportedSkipCount : null);

    // This server's own tally under its own name, plus every other device's
    // count it has learned - see ToTrackDto's PlayCounts.
    private static Dictionary<string, int>? PlayCountsOf(Track track, string? selfFingerprint) =>
        selfFingerprint == null
            ? null
            : new Dictionary<string, int>(track.RemotePlayCounts)
            {
                [selfFingerprint] = track.PlayCount,
            };

    // The same for skips. Null rather than a map of zeros for a song nobody
    // has skipped, which is nearly every song, so the catalog does not carry
    // one more entry per song for nothing.
    private static Dictionary<string, int>? SkipCountsOf(Track track, string? selfFingerprint) =>
        selfFingerprint == null || (track.SkipCount == 0 && track.RemoteSkipCounts.Count == 0)
            ? null
            : new Dictionary<string, int>(track.RemoteSkipCounts)
            {
                [selfFingerprint] = track.SkipCount,
            };

    private static int? ResumeSecondsOf(Track track) =>
        track.ResumePosition is { } resume ? (int)resume.TotalSeconds : null;

    public static TrackDto ToTrackDto(
        Track track, string? selfFingerprint = null, PathRules? paths = null, AlbumEntry? album = null)
    {
        var albumArtist = track.EffectiveAlbumArtist;
        var suffix = SuffixOf(track);

        return new TrackDto(
            Id: track.Id.ToKey(),
            Title: track.Title ?? (track.Path is null ? "" : Path.GetFileNameWithoutExtension(track.Path)),
            Album: track.Album,
            Artist: track.Artists,
            AlbumId: CatalogIdentity.AlbumId(albumArtist, track.Album),
            ArtistId: CatalogIdentity.ArtistId(albumArtist),
            Track: track.TrackNumber > 0 ? (int)track.TrackNumber : null,
            Year: ParseYear(track.Year),
            Genre: track.Genre,
            // Size, Suffix and ContentType are derived from the file and its
            // path here rather than stored as columns. They used to be three
            // TrackEntity fields stamped at import time, which meant they
            // described the file as it was when last scanned; a stat at map
            // time describes it as it is now, and keeps three columns the
            // client would never fill out of the shared schema. Bounded work:
            // the endpoints that map a TrackDto return one album, one playlist or
            // one page of search hits, never the whole library.
            Size: SizeOf(track),
            ContentType: ContentTypeOf(track),
            Suffix: suffix.Length == 0 ? null : suffix,
            // Track.RoundedSeconds, not an inline Math.Round: an earlier
            // version here truncated instead of rounding and silently
            // disagreed with the client's own duration for any track whose
            // fractional part was >= .5s (see Track.RoundedSeconds' comment).
            Duration: Track.RoundedSeconds(track.Duration),
            BitRate: track.Bitrate > 0 ? track.Bitrate : null,
            CoverArt: AlbumCover.CoverArtId(track, album),
            Starred: track.Starred,
            DateAdded: track.DateAdded,
            // This server's own tally under its own name, plus every other
            // device's count it has learned. It sent none at all until a
            // browser tab
            // could report a play here (see IPlayReporter) and then never see
            // it again - the count was stored and never served, so the next tab
            // showed an empty Plays column for a track it had just played.
            //
            // Flower's plays only. Music.app's count travels on its own
            // (ImportedPlayCount below): folded in here it would come back to
            // the admin device that reported it as this server's plays, on top
            // of the same count that device holds itself.
            PlayCounts: PlayCountsOf(track, selfFingerprint),
            ImportedPlayCount: track.ImportedPlayCount > 0 ? track.ImportedPlayCount : null,
            SkipCounts: SkipCountsOf(track, selfFingerprint),
            ImportedSkipCount: track.ImportedSkipCount > 0 ? track.ImportedSkipCount : null,
            LastPlayed: track.LastPlayedAt,
            // The same albumArtist already used for AlbumId/ArtistId/CoverArt
            // above, now also sent as a value - see TrackDto.DisplayAlbumArtist for
            // what a receiving head could not reconstruct without it.
            DisplayAlbumArtist: albumArtist,
            IsCompilation: track.IsCompilation,
            // See TrackDto.SamplingRate - null rather than 0 for anything the
            // scan did not produce, so the receiver keeps its own "unset"
            // instead of storing a confident zero.
            SamplingRate: track.SampleRate > 0 ? track.SampleRate : null,
            ChannelCount: track.Channels > 0 ? track.Channels : null,
            BitDepth: track.BitsPerSample > 0 ? track.BitsPerSample : null,
            Codec: track.Codec,
            RelativePath: RelativePathOf(track, paths),
            // See TrackDto.SortTitle/RememberPlaybackPosition. These reach
            // another device only here: they are not in the file, so a client
            // that holds the catalog but not the bytes has no other way to
            // learn them.
            SortTitle: track.TitleSort,
            SortArtist: track.ArtistsSort,
            SortAlbum: track.AlbumSort,
            SortComposer: track.ComposersSort,
            RememberPlaybackPosition: track.RememberPlaybackPosition,
            ResumePositionSeconds: ResumeSecondsOf(track),
            IgnoreWhenShuffling: track.IgnoreWhenShuffling,
            VolumeAdjustment: track.VolumeAdjustment,
            EncoderProfile: track.EncoderProfile,
            DiscNumber: track.DiscNumber > 0 ? (int)track.DiscNumber : null,
            DiscCount: track.DiscCount > 0 ? (int)track.DiscCount : null,
            TagEdits: track.TagsEditedAt != null ? track.TagEdits : null,
            // Rule inputs and Track Info must not depend on whether Flower
            // edited the file. Lyrics travel only with an explicit edit.
            Tags: track.TagsEditedAt != null ? TrackTags.Of(track) : TrackTags.Of(track) with { Lyrics = null },
            ArtEditedAt: track.ArtEditedAt,
            FileReplacedAt: track.FileReplacedAt,
            ArtWidth: track.ArtWidth > 0 ? track.ArtWidth : null,
            ArtHeight: track.ArtHeight > 0 ? track.ArtHeight : null);
    }

    // The part of the file's path below whichever configured library folder it
    // was found under, with the separator normalized to '/' so a Windows server
    // and a Unix client agree on what the tree looks like. See
    // TrackDto.RelativePath for why only this part travels.
    //
    // Longest matching root wins, for the nested case (/music and
    // /music/lossless both configured): the shorter one would prepend
    // "lossless/" to a file the deeper root already accounts for. A path under
    // no configured root at all - a file scanned before a folder was removed,
    // or one adopted from Music.app - keeps its bare file name, which is still
    // better than the receiver's own track id and still says nothing about
    // where the file sits.
    public static string? RelativePathOf(Track track, PathRules? paths)
    {
        if (track.Path is not { } path)
            return null;

        var relative = paths?.RootOf(path) is { } root ? path[root.Length..].TrimStart('/', '\\') : Path.GetFileName(path);
        return relative.Replace('\\', '/');
    }

    private static long SizeOf(Track track)
    {
        if (track.Path is null)
            return 0;

        try
        {
            var info = new FileInfo(track.Path);
            return info.Exists ? info.Length : 0;
        }
        catch (Exception)
        {
            // An unreadable path is not worth failing a browse response over -
            // the same "no answer" a missing file gets.
            return 0;
        }
    }

    private static int? ParseYear(string? year) => int.TryParse(year, out var parsed) ? parsed : null;
}
