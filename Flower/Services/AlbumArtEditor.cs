using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging;

using Flower.Models;
using Flower.Persistence;

namespace Flower.Services;

// Replacing or removing the cover of a set of tracks, for the desktop Track
// Info window's Artwork tab. Out of the window so that what it needs - the
// paired server and the credentials to reach it - is handed in by
// MainViewModel.ArtEditorFor rather than looked up in the container.
//
// A change writes the picture straight into the tag rather than waiting for a
// Save - see TrackInfoWindow's Artwork tab comment for why - and, when the
// tracks have no file on this device because they live on the paired server,
// asks that server to do the write instead (ServerArtIds).
//
// The credentials are whichever this head has, as the container picked them
// for MainViewModel: a native head's device key, or the browser's pairing.
//
// A change is for the songs picked and no others. Where the setting keeps
// covers in the album's folder (ArtworkPlacement.Folder), that is only where
// every song of the album was picked, since a cover file there is every
// song's in that folder; the rest get theirs in their own files.
public sealed class AlbumArtEditor(
    IReadOnlyList<Track> tracks,
    Library library,
    AppSettings settings,
    PeerTrackResolver? peerTrackResolver,
    IPeerCredentials? peerCredentials,
    ILogger logger)
{
    // The tracks a write can land on directly: a file on this disk to embed a
    // picture into. A placeholder that only exists on the paired server has
    // none, and is handled by ServerArtIds below instead.
    public List<Track> LocalTargets() =>
        [.. tracks.Where(AlbumArtLoader.IsLocalFile)];

    // Whether a cover may go into an album's folder for these songs: the
    // setting says so, and every song of the album is among them. A song with
    // no album name has no album to be the whole of.
    private bool ToFolder(HashSet<Track> picked, Track song)
    {
        if (settings.ArtworkPlacement != ArtworkPlacement.Folder || string.IsNullOrEmpty(song.Album))
            return false;

        return library.Snapshot.AlbumTracks(CatalogIdentity.AlbumIdFor(song)).All(picked.Contains);
    }

    // ── Artwork on the paired server ───────────────────────────────────────
    //
    // The other half of "replace this cover": the track being looked at has no
    // local file, because it lives on the server this device is paired with.
    // Rather than refuse, an admin device asks the server to do the write, over
    // the same signed admin surface the settings screen uses. See
    // AdminEndpoints' /cover-art routes for why that is an admin route rather
    // than one a listener could reach.
    //
    // Addressed by each song's id on the server (Track.OriginTrackId), which
    // the route writes into that song's file alone - the server then names
    // that song's cover by its own id (AlbumCover), so it is drawn with it
    // rather than with the album's. An album picked whole goes as its album
    // id instead, the only way to have the server keep it in the album's
    // folder. All of them go in one request, so the picture is sent once.
    public List<string> ServerArtIds()
    {
        if (tracks.Count == 0 || LocalTargets().Count > 0 || PairedServerSourceName(tracks, settings) == null)
            return [];

        // PeerTrackResolver owns "may this device still ask that peer for this
        // track" - the same rule the art fetch goes through. No resolver, no
        // credentials, or a peer that is not reachable right now all mean the
        // same thing here: nothing to send the picture to.
        if (peerTrackResolver?.Resolve(tracks[0]) == null || peerCredentials == null)
            return [];

        var ids = new List<string>();
        foreach (var album in tracks.GroupBy(CatalogIdentity.AlbumIdFor, StringComparer.Ordinal))
        {
            if (!string.IsNullOrEmpty(album.First().Album)
                && !album.Any(OwesAlbumIdentity)
                && library.Snapshot.AlbumTracks(album.Key).All(tracks.Contains))
            {
                ids.Add(album.Key);
                continue;
            }

            ids.AddRange(album
                .Select(t => t.OriginTrackId)
                .OfType<string>()
                .Where(id => id.Length > 0)
                .Distinct(StringComparer.Ordinal));
        }

        return ids;
    }

    // Renamed here and not on the server yet - a cover changed in the same Save
    // as the album's name, say. The server still knows the album by its old
    // id, so its songs go by their own.
    private static bool OwesAlbumIdentity(Track track) =>
        (track.TagFieldsToSend & AlbumIdentityFields) != TrackTagFieldSet.None;

    // What CatalogIdentity.AlbumIdFor is made of.
    private const TrackTagFieldSet AlbumIdentityFields =
        TrackTagFieldSet.Album | TrackTagFieldSet.AlbumArtists | TrackTagFieldSet.Artists | TrackTagFieldSet.IsCompilation;

    // How many files a change rewrites, for Track Info to say while it does:
    // one per song picked, here or on the server.
    public int FileCount =>
        LocalTargets().Count is > 0 and var local ? local : ServerArtIds().Count == 0 ? 0 : tracks.Count;

    // Somewhere to write - and, for a song of the paired server's, the right
    // to (SyncRolePolicy.MayEditSong): a cover is changed for everybody, so on
    // a guest's device the server's songs are not this to change, downloaded
    // copy or not.
    public bool CanWrite =>
        tracks.All(MayEdit) && (LocalTargets().Count > 0 || ServerArtIds().Count > 0);

    private bool MayEdit(Track track) =>
        SyncRolePolicy.MayEditSong(
            track, settings.PairedServerFingerprint,
            peerTrackResolver?.Resolve(track)?.WeAreAdmin ?? settings.PairedServerGrantsAdmin);

    // Embeds a picture in the tracks' own files, or - when they only exist on
    // the paired server - asks that server to do the same to its
    // (AlbumArtWriter is the shared implementation of the write itself, so the
    // two paths cannot disagree about how a picture goes into a tag). Null when
    // it all went through, or what to tell the user when it did not.
    // progress hears how many of FileCount's files are done so far.
    public Task<string?> WriteAsync(byte[] bytes, string mimeType, IProgress<int>? progress = null) =>
        ApplyAsync(
            new LocalAlbumArt(bytes, mimeType),
            (client, ids, placement, progress) => client.SetCoverArtAsync(ids, bytes, mimeType, placement, progress),
            ArtworkDimensions.Of(bytes),
            "The artwork couldn't be written to",
            progress);

    // The counterpart: takes the picture back out.
    public Task<string?> RemoveAsync(IProgress<int>? progress = null) =>
        ApplyAsync(
            art: null,
            (client, ids, placement, progress) => client.RemoveCoverArtAsync(ids, placement, progress),
            ArtworkDimensions.None,
            "The artwork couldn't be removed from",
            progress);

    // serverArtwork is what a song the server rewrote now measures, as far as
    // this device can tell without its file: the picture sent, which goes into
    // the tag and so is the one drawn, or none for a removal - where a cover
    // file beside the server's copy would still be found, and the next pull's
    // catalog says so (TrackDto.ArtWidth). Its size only: a song with no file
    // here has no ArtHash, and one left on a song the server failed to write
    // made AlbumCover.TrackOf pick it as its album's cover once the catalog
    // said it had none.
    private async Task<string?> ApplyAsync(
        LocalAlbumArt? art,
        Func<ServerAdminClient, IReadOnlyList<string>, ArtworkPlacement, IProgress<int>?, Task<CoverArtWriteDto>> writeServer,
        ArtworkDimensions serverArtwork,
        string failureVerb,
        IProgress<int>? progress)
    {
        var targets = LocalTargets();
        var artIds = ServerArtIds();
        if (targets.Count == 0 && artIds.Count == 0)
            return null;

        // Into the files, or the folder of an album picked whole (ToFolder) -
        // which AlbumArtWriter.Apply still declines for a folder holding
        // songs of other albums, putting those in their files instead.
        string? message;
        IReadOnlyList<Track> changed;
        if (targets.Count > 0)
        {
            var results = await Task.Run(() =>
            {
                var picked = targets.ToHashSet();
                var toFolder = targets.ToLookup(t => ToFolder(picked, t));
                // A folder's cover reaches its other songs too; only the picked count.
                var done = 0;
                void Done(Track song)
                {
                    if (picked.Contains(song))
                        progress?.Report(++done);
                }
                var applied = AlbumArtWriter.Apply(library, [.. toFolder[true]], art, ArtworkPlacement.Folder, logger, Done)
                    .Concat(AlbumArtWriter.Apply(library, [.. toFolder[false]], art, ArtworkPlacement.Files, logger, Done))
                    .ToList();
                foreach (var (track, _) in applied)
                    ArtworkDimensions.OfFile(track.Path!).ApplyTo(track);
                return applied.Select(r => (r.Track, r.Written, Damaged: !r.Written && TagFileSave.IsDamaged(r.Track.Path!))).ToList();
            });
            changed = [.. results.Where(r => r.Written).Select(r => r.Track).Distinct()];
            var failed = results.Where(r => !r.Written).Select(r => new FailedFile(r.Track.Title, r.Damaged)).ToList();
            message = FileWriteFailure.Describe(failureVerb, results.Count, failed.Count, failed);
        }
        else
        {
            var (answer, error) = await ApplyServerArtAsync(artIds, writeServer, progress);
            if (answer == null)
                return error;

            var notWritten = (answer.NotWritten ?? []).ToHashSet(StringComparer.Ordinal);
            var damaged = (answer.Damaged ?? []).ToHashSet(StringComparer.Ordinal);
            changed = answer.Written is > 0
                ? [.. tracks.Where(t => t.OriginTrackId is not { } id || !notWritten.Contains(id))]
                : [];
            foreach (var track in changed)
                (serverArtwork with { Hash = null }).ApplyTo(track);

            // By the server's ids: it can hold a song of the album this device
            // has not heard of, which then has no title to give.
            var titles = tracks.Where(t => t.OriginTrackId is not null).ToLookup(t => t.OriginTrackId!, t => t.Title);
            message = FileWriteFailure.Describe(
                failureVerb, answer.Total, answer.Total - (answer.Written ?? 0),
                [.. notWritten.Select(id => new FailedFile(titles[id].FirstOrDefault(), damaged.Contains(id)))],
                onServer: true);
        }

        // Only what was written is dated and announced: a song that kept its
        // old cover, dated as edited, would be sent as the newest one.
        //
        // The cached bitmap was decoded from bytes that are no longer what the
        // file (or the server) holds; without this every other view in the app
        // keeps painting the old cover until the process restarts.
        foreach (var track in changed)
            AlbumArtLoader.Invalidate(track);

        library.NotifyTracksChanged(changed, TrackChange.Artwork);
        return message;
    }

    // One admin call for everything the change covers, and the server's answer
    // to it. A ServerAdminException carries the
    // server's own words ("This device is paired, but is not an administrator
    // of that server.") which is exactly what to show.
    private async Task<(CoverArtWriteDto? Answer, string? Error)> ApplyServerArtAsync(
        List<string> artIds,
        Func<ServerAdminClient, IReadOnlyList<string>, ArtworkPlacement, IProgress<int>?, Task<CoverArtWriteDto>> apply,
        IProgress<int>? progress)
    {
        var device = peerTrackResolver?.Resolve(tracks[0]);
        var credentials = peerCredentials;
        if (device == null || credentials == null)
            return (null, "That server isn't reachable right now.");

        // PeerHttpClient rather than a bare one, for the same reason the art
        // fetch uses it: this is the same peer on the same origin, under the
        // same accepted-certificate rule. The timeout is for the answer to
        // start; the server streams a line per song after that.
        using var http = PeerHttpClient.Create(TimeSpan.FromMinutes(2));
        var client = new ServerAdminClient(http, device.BaseUri, ServerAdminClient.SignWith(credentials), logger: logger);

        try
        {
            // Capped: the server's album can hold a song this device has not
            // heard of yet, and the count under the spinner is FileCount's.
            var capped = progress == null ? null : new CappedProgress(progress, tracks.Count);
            var result = await apply(client, artIds, settings.ArtworkPlacement, capped);
            return (result, null);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not change the album art for {ArtIds} on {Server}", string.Join(',', artIds), device.BaseUri);
            return (null, ex is ServerAdminException ? ex.Message : "Could not reach that server.");
        }
    }

    private sealed class CappedProgress(IProgress<int> inner, int max) : IProgress<int>
    {
        public void Report(int value) => inner.Report(Math.Min(value, max));
    }

    // The paired server's name, when every one of these tracks is a placeholder
    // for one of its songs rather than a file on this device; null otherwise.
    public static string? PairedServerSourceName(IReadOnlyList<Track> tracks, AppSettings settings)
    {
        if (tracks.Count == 0)
            return null;

        if (settings.PairedServerFingerprint is not { Length: > 0 } fingerprint)
            return null;

        foreach (var track in tracks)
        {
            if (track.Path != null || track.OriginDeviceFingerprint != fingerprint)
                return null;
        }

        return string.IsNullOrWhiteSpace(settings.PairedServerAlias) ? "Server" : settings.PairedServerAlias;
    }
}
