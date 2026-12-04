using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging;

using Flower.Logging;
using Flower.Models;
using Flower.Persistence;

namespace Flower.Services;

public enum TrackDownloadResult { AlreadyDownloaded, PeerUnavailable, Downloaded, Failed }

// Downloads one placeholder track's real audio from whichever peer currently
// holds it (Track.OriginDeviceFingerprint) - see SYNC-PLAN.md Phase 3's "mobile
// download button". Resolving *which* peer, and whether it's currently reachable
// at all, is the caller's job (MainViewModel, which already tracks currently
// discovered devices via the Devices sidebar) - this service only does the I/O
// once it's handed a specific peer to talk to.
public class LibraryDownloadService
{
    private readonly Library _library;
    private readonly DeviceIdentity _deviceIdentity;
    private readonly DeviceSigningKey _signingKey;
    private readonly AppSettings _appSettings;
    private readonly FlowerFolder _flowerFolder;
    private readonly ILogger<LibraryDownloadService> _logger;

    public LibraryDownloadService(
        Library library, DeviceIdentity deviceIdentity, DeviceSigningKey signingKey, AppSettings appSettings,
        FlowerFolder flowerFolder, ILogger<LibraryDownloadService> logger)
    {
        _library = library;
        _deviceIdentity = deviceIdentity;
        _signingKey = signingKey;
        _appSettings = appSettings;
        _flowerFolder = flowerFolder;
        _logger = logger;
    }

    public async Task<TrackDownloadResult> DownloadAsync(Track track, DiscoveredDevice? peer)
    {
        if (track.Path != null)
            return TrackDownloadResult.AlreadyDownloaded;
        if (peer == null)
            return TrackDownloadResult.PeerUnavailable;
        // See Track.OriginTrackId - the peer's own id for this track, which is
        // the only thing /api/flower/v1/download will match. A placeholder has
        // one (LibrarySyncMapper.ToPlaceholderTrack); a track that never came
        // from a peer isn't downloadable by definition.
        if (track.OriginTrackId is not { } originTrackId)
        {
            _logger.LogWarning("Cannot download {Title}: it carries no origin track id", track.Title);
            return TrackDownloadResult.Failed;
        }

        try
        {
            // The folder of the server the song comes from, inside Flower's own
            // (see FlowerFolder) - which, the first time, may mean asking
            // whether a folder of that name already there can be had.
            if (await _flowerFolder.ClaimServerFolderAsync(track.OriginDeviceFingerprint, peer.Alias) is not { } folder)
            {
                _logger.LogWarning("Cannot download {Title}: the server's folder is not Flower's to write to yet", track.Title);
                return TrackDownloadResult.Failed;
            }

            var client = PeerMediaClientFactory.Create(peer, _deviceIdentity, _appSettings, _signingKey);
            var destination = ResolveDestination(track, folder);
            Directory.CreateDirectory(Path.GetDirectoryName(destination) ?? folder);

            destination = await client.DownloadTrackAsync(originTrackId, destination, () => FallbackDestination(track, folder));

            // A page from a captive portal or a proxy answers 200 as well. Not
            // a song a scan could read is not the server's song (UF-49): it is
            // not kept, so downloading again tries again.
            if (new Importer.Importer(Microsoft.Extensions.Logging.Abstractions.NullLogger<Importer.Importer>.Instance)
                    .ReadAs(destination, destination) == null)
            {
                File.Delete(destination);
                _logger.LogWarning("Downloaded {Title} from {Alias}, but what arrived is not a song that can be read; it was not kept",
                    track.Title, peer.Alias);
                return TrackDownloadResult.Failed;
            }

            // A scan or a sync may have replaced the track meanwhile.
            track = _library.Tracks.FirstOrDefault(t => t.Id == track.Id) ?? track;
            WriteEditedTags(track, destination);
            track.FileStamp = FileStamp.Of(destination);
            // Whole as the server has it: what is written to it from here on is
            // a change (LibraryMirrorService).
            track.OriginFileStamp = track.FileStamp;

            // One upsert of the one row whose Path changed. This used to
            // rewrite all 16k rows to push a single field.
            track.Path = destination;
            // Set together with Path, because this - not the presence of an
            // origin fingerprint - is what tells the next rescan that no folder
            // scan is responsible for this file, wherever it ended up. See
            // Track.IsLocallyDownloaded and Library.UpdateTracks.
            track.IsLocallyDownloaded = true;
            ReadTechnicalProperties(track);
            _library.NotifyTrackChanged(track, TrackChange.File);

            _logger.LogInformation("Downloaded {Title} ({OriginTrackId}) from {Alias} to {Destination}",
                track.Title, originTrackId, peer.Alias, destination);

            return TrackDownloadResult.Downloaded;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Download failed for {Title} ({OriginTrackId}) from {Alias} ({Fingerprint}) at {EndPoint}",
                track.Title, originTrackId, peer.Alias, track.OriginDeviceFingerprint, peer.BaseUri);
            return TrackDownloadResult.Failed;
        }
    }

    // The server's file may not have an edit made here yet, or one that
    // reached it while the file was on its way: this device's dates would then
    // say it has the edit, and nothing would ever put it into the file.
    private void WriteEditedTags(Track track, string path)
    {
        if (track.TagEdits.Fields == TrackTagFieldSet.None
            || new Importer.Importer(Microsoft.Extensions.Logging.Abstractions.NullLogger<Importer.Importer>.Instance).ImportFile(path) is not { } file)
        {
            return;
        }

        var tags = TrackTags.Of(track);
        var fields = TrackTags.Differences(TrackTags.Of(file), tags) & track.TagEdits.Fields;
        if (fields == TrackTagFieldSet.None)
            return;

        try
        {
            TrackTags.WriteToFile(path, tags, fields);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not write the edited tags into the downloaded file {Path}", LogPath.Short(path));
        }
    }

    // Where the downloaded file goes, and what it is called.
    //
    // Mirrors the origin's own tree under the download folder - "Angine de
    // Poitrine/Vol.II/01 Fabienk.mp3" - so a downloaded library is browsable,
    // greppable and movable by hand like any other music folder. Before this
    // every download was named after this device's Track.Id and dropped flat
    // into one directory: "904740018a1d4b22bdb45d9a9b84c7fb.mp3", meaningless
    // to anything that is not Flower reading this device's database.
    //
    // Deterministic per track, which the id-based name got right and this has
    // to keep: an interrupted download leaves a "<destination>.part" beside it,
    // and PeerMediaClient.DownloadTrackAsync can only resume from that if
    // the next attempt picks the same name.
    //
    // Falls back to the old id-based name whenever the origin sent no relative
    // path (a third-party server - see Track.OriginRelativePath) or sent one
    // that sanitizes away to nothing.
    // Named for the song's id, so unique by construction.
    private static string FallbackDestination(Track track, string folder)
    {
        var extension = string.IsNullOrEmpty(track.OriginFileExtension) ? "mp3" : track.OriginFileExtension;
        return Path.Combine(folder, $"{track.Id:N}.{extension}");
    }

    private string ResolveDestination(Track track, string folder)
    {
        var fallback = FallbackDestination(track, folder);

        if (SafeRelativePath(track.OriginRelativePath) is not { } relative)
            return fallback;

        var destination = Path.Combine(folder, relative);

        // Two tracks whose relative paths collide cannot both live here. On the
        // origin they were distinct files, so this only happens across two
        // origins or after a sanitize - rare, but silently overwriting one
        // track's audio with another's is not an acceptable way to find out.
        // The id goes back in for the loser, which is unique by construction.
        //
        // Nor any file at all that is already there: the library not knowing
        // it does not make it nobody's. The same folder holds songs dropped on
        // the window (LibraryDrop), and whatever was put there by hand.
        if (File.Exists(destination)
            || _library.Tracks.Any(t => !ReferenceEquals(t, track)
                && t.Path != null
                && _library.PathRules.Equals(t.Path, destination)))
        {
            return fallback;
        }

        return destination;
    }

    // The relative path arrives from a peer, so it is untrusted input being
    // turned into a filesystem path - the classic traversal shape. Rebuilt
    // segment by segment rather than filtered: anything that is not a plain
    // name ("..", ".", an absolute root, a drive letter, a character the
    // platform forbids in a file name) cannot survive reconstruction, so there
    // is no escaping trick to miss. Returns null when nothing usable is left.
    internal static string? SafeRelativePath(string? relative)
    {
        if (string.IsNullOrWhiteSpace(relative))
            return null;

        var invalid = Path.GetInvalidFileNameChars();
        var segments = new List<string>();
        foreach (var raw in relative.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries))
        {
            var segment = new string(raw.Where(c => !invalid.Contains(c)).ToArray()).Trim();
            if (segment.Length == 0 || segment == "." || segment == "..")
                continue;

            // Comfortably under every platform's per-component limit (255 on
            // APFS/ext4/NTFS), and long enough that no real track name reaches
            // it.
            segments.Add(segment.Length > 200 ? segment[..200] : segment);
        }

        return segments.Count == 0 ? null : Path.Combine([.. segments]);
    }

    // The file is local now, so read what it actually is off the bytes rather
    // than keeping what the origin said about its own copy. Nothing else will:
    // Library.UpdateTracks carries a download forward rather than rediscovering
    // it, Flower's folder is scanned only on a paired device, and Android's
    // lands where no scan ever looks - so no scan can be counted on to visit
    // this path and fill these in.
    //
    // Before this, a downloaded track kept whatever the sync manifest carried,
    // and until TrackDto grew the technical fields that was nothing at all: an
    // all-"-" Technical tab on a track whose file was sitting right there.
    // Duration is deliberately not re-read - it is part of Track.SyncKey, and a
    // second reading that rounded differently would fragment the track in every
    // subsequent merge.
    private void ReadTechnicalProperties(Track track)
    {
        if (track.Path == null)
            return;

        try
        {
            Importer.AudioTechnicalProperties.Read(track.Path).ApplyTo(track);
        }
        catch (Exception ex)
        {
            // Not a failed download - the audio is on disk and playable. The
            // Technical tab keeps whatever the origin sent, which is what it
            // showed before this read existed.
            _logger.LogDebug(ex, "Could not read audio properties of downloaded file {Path}", LogPath.Short(track.Path));
        }
    }

    // Delete Local File, on every head. What happens depends on whether the
    // song can come back (LocalFileDeletion):
    //
    //   - The paired server has it: the song stays, as a stream that can be
    //     downloaded again. A download is deleted outright, being cache; a
    //     file of the user's own goes to the trash.
    //   - Nothing else has it: the file goes to the trash (deleted outright
    //     on a phone, which has none) and the song leaves the library, on
    //     record in Removed Songs. Left behind it would be a row with nothing
    //     to play and nowhere to get it from.
    //
    // The songs whose files went change as one library edit, however many,
    // so an album is one rebuild rather than one per song. Returns how many
    // files could not be removed; their songs are left exactly as they were.
    public int DeleteLocalFiles(IReadOnlyList<Track> tracks)
    {
        var paired = _appSettings.PairedServerFingerprint;
        var streams = new List<Track>();
        var leaving = new List<Track>();
        var failed = 0;
        foreach (var track in tracks)
        {
            if (track.Path is not { } path)
                continue;

            try
            {
                if (LocalFileDeletion.IsDisposable(track, paired))
                    File.Delete(path);
                else if (File.Exists(path))
                    LibraryRemoval.TrashOrDelete(path);
            }
            catch (DirectoryNotFoundException)
            {
                // Its folder is gone, and the file with it.
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to delete local file for {Title} ({Path})", track.Title, LogPath.Short(path));
                failed++;
                continue;
            }

            if (LocalFileDeletion.ServerHasCopy(track, paired))
            {
                track.Path = null;
                track.IsLocallyDownloaded = false;
                track.OriginFileStamp = null;
                track.FileStamp = null;
                streams.Add(track);
            }
            else
            {
                leaving.Add(track);
            }
        }

        if (streams.Count > 0)
            _library.NotifyTracksChanged(streams, TrackChange.File);
        if (leaving.Count > 0)
            _library.RemoveTracks(leaving, []);
        return failed;
    }
}
