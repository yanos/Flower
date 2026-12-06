using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging;

using Flower.Logging;
using Flower.Models;
using Flower.Persistence;

namespace Flower.Services;

// How a round of uploads went. StoppedBecause is set when it ended early for a
// reason that was not about one file - the server could not be written to, or
// could not be reached - and Remaining is what is still waiting for the next.
//
// Uploaded counts files sent, new songs and new versions of existing ones
// alike; Moved counts songs whose file the server was asked to move.
//
// TryAgainIn is when a file left out for having only just arrived, or still
// arriving, may be ready to go. Nothing on disk changes then, so nothing else
// would start the round that sends it.
public sealed record LibraryUploadSummary(
    int Uploaded, int Refused, int Remaining, string? StoppedBecause = null, int Moved = 0, TimeSpan? TryAgainIn = null)
{
    public static readonly LibraryUploadSummary Nothing = new(0, 0, 0);
}

// What a server could not write into its music folder, as of the last time
// this device sent it: songs whose edits (tags, artwork or both) it took and
// could not write, and files - new, changed or moved - it would not take
// because it had nowhere to put them. See LibraryMirrorService.Unwritten.
public sealed record UnwrittenChanges(string ServerFingerprint, string ServerAlias, int EditedSongs, int WaitingFiles);

// Keeps the paired server's files in step with this device's own - the half of
// sync that moves audio *towards* the server, where everything before it moved
// only metadata up and files down. See docs/SYNC-PLAN.md: the library lives on
// the server, devices hold subsets of it, and a song that exists on one device
// only is a song the other devices cannot play.
//
// Four things, and only for a device the server made an admin - changing what
// files a server has is an owner's act, and the server refuses all of it from
// anyone else (these are /api/admin routes):
//
//   - A file of this device's own that the server does not have is uploaded,
//     to the same place below the server's music folder that it has below this
//     device's. See LibraryIngest for the receiving end. One new in the
//     server's folder is filed by the server's song path format instead, and
//     this device's copy follows it there (PutWhereServerFiled).
//   - A file that has changed here since the server got it - its tags edited,
//     its artwork replaced - is sent again and replaces the server's copy.
//     Tags live in the file, so this is how an edit travels.
//   - A file that has been moved or renamed here is moved on the server.
//   - A file that has gone from this device's disk is removed from the
//     server's library. Removed, not deleted: the server keeps the file, out
//     of its library and out of its scans, until its owner cleans up
//     (Settings' Removed Songs). Every other device then drops the song too.
//
// The files themselves only travel on the server's own network, unless the
// user has said otherwise (AppSettings.UploadWhenAwayFromHome) - an album is a
// lot of somebody's data plan. The news that a song moved or went is a few
// hundred bytes and goes over anything.
//
// "Of this device's own" is doing real work in both. A file downloaded from
// the server is the server's, lent: it is never offered back, and deleting the
// download is not deleting the song. A song added to Flower's own folder
// becomes one of those as soon as the server has it (LendImports) - written to
// by another program, it is sent as a new version all the same - and a file
// gone from Music.app's folder is never news (DeviceLibraryFolders.
// AddOnlyRoots). And a file the server once listed and stopped listing
// (Track.WithdrawnByOrigin) is not offered again either, or no removal made on
// one device would survive another device holding a copy.
public class LibraryMirrorService
{
    // Half the server's ceiling for one piece (LibraryIngest.MaxChunkBytes).
    // A song is two or three of these; a dropped connection costs one.
    internal const int ChunkBytes = 4 * 1024 * 1024;

    // How many songs one removal request names. The route takes any number;
    // this only keeps a body small when a whole folder has gone.
    private const int RemovalBatch = 500;

    // One second past the server's own window, the way PeerSyncCoordinator
    // waits out a refused sync.
    private static readonly TimeSpan ThrottleWait = TimeSpan.FromSeconds(61);

    // A piece can be megabytes over a phone's uplink; the admin client's usual
    // minute is not enough for one.
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromMinutes(10);

    private readonly Library _library;
    private readonly AppSettings _appSettings;
    private readonly LibrarySyncService _librarySync;
    private readonly IPeerCredentials _credentials;
    private readonly ILogger _logger;

    // Files the server said no to for a reason that is about the file - a name
    // that is taken, a type it does not import. Asking again changes nothing,
    // so they are left alone until the app next starts.
    // Kept with the file as it was and where it was, so one that has since
    // been repaired, renamed or moved is offered again.
    private readonly ConcurrentDictionary<Guid, (string Path, string? Stamp)> _refused = new();

    private int _uploading;

    // How long a file must go unchanged before it is sent: a song still being
    // copied in is half a song, and reads like a whole one. Longer than a
    // sleeping disk or a network share takes to get going again.
    internal static readonly TimeSpan DefaultStillFor = TimeSpan.FromSeconds(30);
    internal TimeSpan StillFor { get; set; } = DefaultStillFor;

    // Each waiting file as it last looked, and since when. Watched rather than
    // told from its date, which a copy may take from the original and a file
    // server sets by a clock of its own.
    private readonly ConcurrentDictionary<Guid, (string? Stamp, long Since)> _watched = new();

    // Files Flower put in place itself, as they looked once it had: those are
    // whole, and are not waited for unless something changes them.
    private readonly ConcurrentDictionary<string, string> _whole = new(StringComparer.Ordinal);

    public virtual void NoteWhole(string path)
    {
        if (!string.IsNullOrEmpty(_appSettings.PairedServerFingerprint) && StampOf(path) is { } stamp)
            _whole[path] = stamp;
    }

    // Test seam.
    internal TimeProvider Clock { get; set; } = TimeProvider.System;

    // Test seam: how long to wait when the server says 429.
    internal Func<TimeSpan, CancellationToken, Task> Wait { get; set; } = Task.Delay;

    // settingsStore saves SongsAwaitingServerPath; unsaved without one.
    public LibraryMirrorService(
        Library library, AppSettings appSettings, LibrarySyncService librarySync, IPeerCredentials credentials,
        ILogger<LibraryMirrorService> logger, AppSettingsStore? settingsStore = null)
    {
        _library = library;
        _appSettings = appSettings;
        _librarySync = librarySync;
        _credentials = credentials;
        _logger = logger;
        _saveSettings = settingsStore is null ? () => Task.CompletedTask : () => settingsStore.SaveAsync(appSettings);
    }

    private readonly Func<Task> _saveSettings;

    // Raised as a round of uploads moves on: how many have gone, of how many.
    // (0, 0) when the round is over.
    public event Action<int, int>? UploadProgress;

    // What the server could not write into its music folder - a read-only
    // mount, most likely. Nothing here decides what is sent: an unwritten edit
    // is still owed and every sync sends it again (PushTagEditsAsync), and a
    // file the server had nowhere to put is still waiting for the next round
    // (UploadPendingAsync). This is only so the device can say so, rather than
    // show a song as edited, or a new album as sent, while the server has
    // neither.
    //
    // Edits by song (OriginTrackId), tags and artwork apart because a song can
    // be owed one and not the other. Each push settles its own kind: a song
    // goes in when the server says it could not write it, and comes out when
    // the server takes it or the edit stops being owed.
    //
    // Files as a count, set by a round of uploads that the server stopped
    // with cannot-write - and only that: a rate limit, a lost admin role or a
    // proxy answering for a server that is down stop a round too, and are not
    // a music folder anyone needs to fix. See SettleWaitingFiles.
    //
    // In memory only - after a restart the first sync sends the same things
    // and learns the same answer.
    private readonly object _unwrittenLock = new();
    private readonly HashSet<string> _unwrittenTags = [];
    private readonly HashSet<string> _unwrittenArt = [];
    private int _waitingFiles;
    private (string Fingerprint, string Alias)? _unwrittenServer;

    // Null when there is nothing to say.
    public UnwrittenChanges? Unwritten
    {
        get
        {
            lock (_unwrittenLock)
                return UnwrittenLocked();
        }
    }

    // Raised, on whichever thread the push ran on, when Unwritten changes.
    public event Action? UnwrittenChanged;

    private bool MayMirrorTo(DiscoveredDevice device) =>
        device.WeAreAdmin && SyncRolePolicy.MayRequestFrom(_appSettings.PairedServerFingerprint, device.Fingerprint);

    private static bool IsOnServer(Track track, DiscoveredDevice device) =>
        track.OriginTrackId is { Length: > 0 } && track.OriginDeviceFingerprint == device.Fingerprint;

    // Reached on the server's own network - found on this link, or at a
    // private address - as against over a tailnet or a public one. The same
    // ranking the rest of the app decides routes by.
    internal static bool IsOnLocalNetwork(DiscoveredDevice device) => NetworkDiscoveryService.ReachRank(device) <= 1;

    // What a file looks like from the outside. Enough to notice it has been
    // written to; the server's own checksum settles whether it actually
    // changed (LibraryIngest answers "already have exactly this" for free).
    internal static string? StampOf(string path) => FileStamp.Of(path);

    // This device's own files that the server holds a copy of.
    private List<Track> OwnFilesOnServer(DiscoveredDevice device) =>
        _library.Tracks
            .Where(t => t.Path != null && !t.IsLocallyDownloaded && IsOnServer(t, device))
            .ToList();

    // What this device has that the server should: a file that is here, that a
    // scan of this device's own folders found, and that the server neither
    // has nor has had.
    //
    // Not a song in another server's folder that was not let go to this one
    // (DeviceLibraryFolders.HeldBackServerFolders): AskToSendHeldBackAsync.
    internal List<Track> PendingUploads(DiscoveredDevice device)
    {
        var heldBack = DeviceLibraryFolders.HeldBackServerFolders(_appSettings).Select(f => f.Path).ToList();
        return _library.Tracks
            .Where(t => t.Path != null
                        && !t.IsLocallyDownloaded
                        && !t.WithdrawnByOrigin
                        && !IsOnServer(t, device)
                        && !WasRefused(t)
                        && !DeviceLibraryFolders.IsUnderAny(heldBack, t.Path))
            .ToList();
    }

    // Asks whether the songs kept from one server may go up to another: the
    // folder's name, the server asked for, and the answer. Set by a head that
    // can ask (the desktop's main window); with nothing to ask, they are held
    // back. SaveSettings writes the answer down, so it is asked once.
    public Func<string, string, Task<bool>>? AskToSendFolder { get; set; }
    public Func<Task>? SaveSettings { get; set; }

    // Another server's folder with songs this server lacks, not asked about
    // yet: asked now, one folder at a time, and the answer kept either way.
    private async Task AskToSendHeldBackAsync(DiscoveredDevice device)
    {
        if (AskToSendFolder is not { } ask)
            return;

        foreach (var (record, path) in DeviceLibraryFolders.HeldBackServerFolders(_appSettings))
        {
            if (record.SendTo.ContainsKey(device.Fingerprint)
                || !_library.Tracks.Any(t => t.Path is { } p && !t.IsLocallyDownloaded && !IsOnServer(t, device)
                                            && LibraryFolderWatcher.IsUnder(path, p)))
            {
                continue;
            }

            var yes = await ask(record.Name, device.Alias);
            record.SendTo[device.Fingerprint] = yes;
            if (SaveSettings != null)
                await SaveSettings();
            _logger.LogInformation("The songs in {Folder} {Answer} go up to {Server}", path, yes ? "may" : "may not", device.Alias);
        }
    }

    private bool WasRefused(Track track) =>
        _refused.TryGetValue(track.Id, out var refused) && track.Path is { } path
        && refused.Path == path && refused.Stamp == StampOf(path);

    // Those, for the owner to hear about (UF-44): a file the server would not
    // take is otherwise on this device alone, and nothing says so. Title and
    // the server's reason, until the file goes up or is no longer here.
    private readonly ConcurrentDictionary<Guid, (string Title, string Reason)> _turnedAway = new();

    public IReadOnlyList<(string Title, string Reason)> RefusedFiles
    {
        get
        {
            var here = _library.Tracks.Where(t => t.Path != null).Select(t => t.Id).ToHashSet();
            return [.. _turnedAway.Where(r => here.Contains(r.Key)).Select(r => r.Value)
                .OrderBy(r => r.Title, StringComparer.CurrentCultureIgnoreCase)];
        }
    }

    private void SettleTurnedAway(Track track, string? reason)
    {
        var changed = reason != null
            ? _turnedAway.TryAdd(track.Id, (track.Title ?? Path.GetFileNameWithoutExtension(track.Path!), reason))
            : _turnedAway.TryRemove(track.Id, out _);
        if (changed)
            UnwrittenChanged?.Invoke();
    }

    // New versions the server would not take because they look cut short, for
    // the owner to hear about: the file here is probably damaged, and the
    // server's copy is the good one.
    private readonly ConcurrentDictionary<Guid, string> _cutShort = new();

    public IReadOnlyList<string> CutShortTitles => [.. _cutShort.Values.Order(StringComparer.CurrentCultureIgnoreCase)];

    private void SettleCutShort(Track track, bool isCutShort)
    {
        var changed = isCutShort
            ? _cutShort.TryAdd(track.Id, track.Title ?? Path.GetFileNameWithoutExtension(track.Path!))
            : _cutShort.TryRemove(track.Id, out _);
        if (changed)
            UnwrittenChanged?.Invoke();
    }

    // ── Files that have gone ──────────────────────────────────────────────

    // Tells the server about songs whose files have left this device's disk -
    // the records Library.UpdateTracks leaves when a scan stops finding a file
    // the server knows (RemovedTrack.OwedToOrigin). Returns how many songs the
    // server was asked to remove.
    //
    // Removed from its library, and nothing more. The server's file stays on
    // its disk, set aside from its scans, until the owner deletes it from
    // Removed Songs or puts the song back - so a file deleted here by mistake
    // costs nothing there but a click on Restore.
    //
    // Run before a catalog pull, not after: told first, the server's answer no
    // longer lists the song, and it never flickers back into this library as
    // a placeholder on its way out.
    //
    // A scan not finding a file is weak evidence, and what it is weak evidence
    // *of* is usually not a deletion - a drive that is not plugged in, a share
    // that did not mount, a folder taken out of the settings. Acting on any of
    // those would empty the server's library, and every other device's with
    // it, because a cable came loose. So a missing file is reported only when
    // the folder it lived in is still there and still has something in it,
    // which is what a deletion looks like and an unmounted volume does not
    // (LibraryFolders.WasDeleted, which also covers a folder thrown away
    // whole). Anything short of that stays owed, and is asked about again
    // next time.
    public virtual async Task<int> ReportVanishedAsync(DiscoveredDevice device, CancellationToken ct = default)
    {
        var owed = _library.RemovedTracks
            .Where(r => r.OwedToOrigin && r.Track.OriginDeviceFingerprint == device.Fingerprint)
            .ToList();
        if (owed.Count == 0)
            return 0;

        // Not this device's to say. Settled rather than left owing, so a phone
        // made an admin next year does not open by deleting whatever it lost
        // track of while it was a listener.
        if (!MayMirrorTo(device))
        {
            if (!device.WeAreAdmin)
                _library.SettleRemovedTracks(owed.Select(r => r.Track.Id).ToList());
            return 0;
        }

        var roots = PathRules.For(Importer.Importer.ScanRoots(DeviceLibraryFolders.ScanPaths(_appSettings)));
        var addOnly = DeviceLibraryFolders.AddOnlyRoots(_appSettings);
        var stillHere = _library.Tracks
            .Where(t => t.Path != null && IsOnServer(t, device))
            .Select(t => t.OriginTrackId!)
            .ToHashSet();

        var gone = new List<RemovedTrack>();
        var notNews = new List<Guid>();
        foreach (var removed in owed)
        {
            var path = removed.Track.Path;

            // The song is still here as a file - found again somewhere else,
            // or back where it was - or was never under a folder this device
            // scans now, or under one whose files going is never news
            // (DeviceLibraryFolders.AddOnlyRoots). Either way there is no
            // deletion to report.
            if (path == null || File.Exists(path) || stillHere.Contains(removed.Track.OriginTrackId!)
                || DeviceLibraryFolders.IsUnderAny(addOnly, path)
                || roots.RootOf(path) is not { } root)
            {
                notNews.Add(removed.Track.Id);
                continue;
            }

            if (LibraryFolders.WasDeleted(path, root))
                gone.Add(removed);
        }

        _library.SettleRemovedTracks(notNews);
        if (gone.Count == 0)
            return 0;

        var reported = 0;
        try
        {
            using var http = PeerHttpClient.Create(TimeSpan.FromMinutes(1));
            var client = new ServerAdminClient(http, device.BaseUri, ServerAdminClient.SignWith(_credentials), logger: _logger);
            foreach (var batch in gone.Chunk(RemovalBatch))
            {
                // Without the files: out of the server's library, and so out
                // of every device's, with the server's copy left on its disk
                // for its owner to delete or restore.
                var response = await client.RemoveFromLibraryAsync(
                    new LibraryRemovalRequestDto(batch.Select(r => r.Track.OriginTrackId!).Distinct().ToList(), DeleteFiles: false), ct);
                _library.SettleRemovedTracks(batch.Select(r => r.Track.Id).ToList());
                reported += batch.Length;

                _logger.LogInformation(
                    "{Count} song(s) deleted from this device were removed from {Server}'s library too ({Removed} were still in it); its files are kept until they are cleaned up there",
                    batch.Length, device.Alias, response.Removed);
            }
        }
        catch (Exception ex) when (ex is ServerAdminException or HttpRequestException or TaskCanceledException)
        {
            // Still owed, and said again at the next sync.
            _logger.LogWarning(ex, "Could not tell {Server} about {Count} song(s) deleted from this device; will try again",
                device.Alias, gone.Count - reported);
        }

        return reported;
    }

    // ── Tags edited here ──────────────────────────────────────────────────

    // How many songs' tags one request carries. Editing an album is a dozen;
    // this only bounds a body when a whole library was retagged offline.
    private const int TagEditBatch = 100;

    // Sends the server the tags of every song edited on this device since the
    // server last had them (Track.TagFieldsToSend) - a song this device has a file
    // of, one it downloaded, or one it only streams; an edit made in Track Info
    // is an edit whichever it was. The server writes them into its own file,
    // and its catalog then carries them to every other device. Returns how
    // many edits the server took.
    //
    // Only the fields edited here (Track.TagFieldsToSend). The rest of what a
    // streamed song holds is not the file's: the catalog leaves most tags out
    // for a song nobody has edited, and sending those blanks erased them.
    //
    // The values, not the file, which is what makes this work from a phone on
    // a train: a few hundred bytes a song, over any connection, where sending
    // the file again would wait for home. A device that does have the file
    // sends that too, in its own time (UploadPendingAsync) - a tag edit is
    // also a changed file - and the server finds it already says the same.
    //
    // Each tag with the date it was edited, so a song edited twice is sent as
    // two edits: the server may have something newer than one of them.
    public virtual async Task<int> PushTagEditsAsync(DiscoveredDevice device, CancellationToken ct = default)
    {
        if (!MayMirrorTo(device) || !_librarySync.HasCurrentCatalogFrom(device.Fingerprint))
            return 0;

        var owed = _library.Tracks
            .Where(t => IsOnServer(t, device) && t.TagFieldsToSend != TrackTagFieldSet.None)
            .ToList();
        ForgetUnwrittenNoLongerOwed(device, _unwrittenTags, owed);
        if (owed.Count == 0)
            return 0;

        var taken = 0;
        try
        {
            using var http = PeerHttpClient.Create(TimeSpan.FromMinutes(2));
            var client = new ServerAdminClient(http, device.BaseUri, ServerAdminClient.SignWith(_credentials), logger: _logger);
            foreach (var batch in owed.Chunk(TagEditBatch))
            {
                var edits = batch.SelectMany(EditsOwed).ToList();
                var response = await Throttled(() => client.EditTagsAsync(
                    new LibraryTagEditsRequestDto(edits.Select(e => e.Edit).ToList()), ct), ct);

                // Settled, whether the server applied it or already had
                // something as new - except where it could not write its file,
                // which is an edit that did not happen there and is said again.
                var notWritten = response.NotWritten.ToHashSet();
                var redated = (response.Redated ?? []).ToDictionary(r => (r.TrackId, r.EditedAt), r => r.DatedAt);
                _library.SettleSentTags(edits
                    .Where(e => !notWritten.Contains(e.Edit.TrackId))
                    .Select(e => (e.Track, e.Edit.EditedAt, e.Edit.Fields,
                        redated.GetValueOrDefault((e.Edit.TrackId, e.Edit.EditedAt), e.Edit.EditedAt)))
                    .ToList());
                NoteUnwritten(device, _unwrittenTags, batch.Select(t => t.OriginTrackId!), notWritten);

                taken += response.Applied;
                if (notWritten.Count > 0)
                {
                    _logger.LogWarning("{Server} could not write the edited tags of {Count} song(s) into its files; will send them again",
                        device.Alias, notWritten.Count);
                }
            }

            _logger.LogInformation("Sent the edited tags of {Count} song(s) to {Server}; it applied {Taken}", owed.Count, device.Alias, taken);
        }
        catch (Exception ex) when (ex is ServerAdminException or HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            // Still owed: the edit is on the track, and is compared again next time.
            _logger.LogWarning(ex, "Could not send edited tags to {Server}; will try again", device.Alias);
        }

        return taken;
    }

    private static IEnumerable<(Track Track, TrackTagEditDto Edit)> EditsOwed(Track track)
    {
        var tags = TrackTags.Of(track);
        var owed = track.TagFieldsToSend;
        var dated = track.TagEdits.Only(owed);

        // One with no date is older than anything the server has a date for.
        if ((owed & ~dated.Fields) is not TrackTagFieldSet.None and var undated)
            dated = dated.With(undated, DateTimeOffset.UnixEpoch);
        return dated.ByDate.Select(e => (track, new TrackTagEditDto(track.OriginTrackId!, e.At, tags, e.Fields)));
    }

    // How many songs one artwork request names. Their ids ride in the query,
    // which has a length; an album is well inside this.
    private const int ArtEditBatch = 40;

    // The artwork twin of PushTagEditsAsync: sends the server the picture of
    // every song whose artwork was changed on this device since the server
    // last had it (Track.ArtEditedAt), read out of this device's own file. One
    // request per distinct picture, naming every song that now carries it -
    // an album's cover is one image and a dozen files, and is sent once.
    //
    // Only for songs this device has a file of. Changing the cover of a song
    // it merely streams is done on the server directly (AlbumArtEditor), so
    // there is nothing left over to send.
    public virtual async Task<int> PushArtEditsAsync(DiscoveredDevice device, CancellationToken ct = default)
    {
        if (!MayMirrorTo(device) || !_librarySync.HasCurrentCatalogFrom(device.Fingerprint))
            return 0;

        var owed = _library.Tracks
            .Where(t => t.Path != null
                        && IsOnServer(t, device)
                        && t.ArtEditedAt is { } mine
                        && !(_librarySync.ServerArtEditedAt(device.Fingerprint, t.OriginTrackId!) is { } theirs && theirs >= mine))
            .ToList();
        ForgetUnwrittenNoLongerOwed(device, _unwrittenArt, owed);
        if (owed.Count == 0)
            return 0;

        var taken = 0;
        try
        {
            using var http = PeerHttpClient.Create(TimeSpan.FromMinutes(2));
            var client = new ServerAdminClient(http, device.BaseUri, ServerAdminClient.SignWith(_credentials), logger: _logger);

            // By picture, by date and by where it is kept: the songs of one
            // edit share all three. The picture is the one drawn, and it is
            // kept wherever it was found - the song's own file, or its
            // album's folder (ArtworkPlacement) - so the server keeps it
            // where this device put it.
            var groups = owed
                .Select(t => (Track: t, Found: LocalAlbumArtReader.FirstFor([t.Path])))
                .Select(x => (x.Track, Art: x.Found?.Art,
                    Placement: x.Found is { } found && found.Source != x.Track.Path ? ArtworkPlacement.Folder : ArtworkPlacement.Files))
                .GroupBy(x => (
                    Picture: x.Art == null ? "" : Convert.ToHexStringLower(SHA256.HashData(x.Art.Bytes)),
                    At: x.Track.ArtEditedAt!.Value,
                    x.Placement));

            foreach (var group in groups)
            {
                var art = group.First().Art;
                foreach (var batch in group.Select(x => x.Track).Chunk(ArtEditBatch))
                {
                    var ids = batch.Select(t => t.OriginTrackId!).ToList();
                    var response = await Throttled(() => art != null
                        ? client.SetArtworkAsync(ids, group.Key.At, art.Bytes, art.MimeType, group.Key.Placement, ct)
                        : client.RemoveArtworkAsync(ids, group.Key.At, group.Key.Placement, ct), ct);

                    var notWritten = response.NotWritten.ToHashSet();
                    var datedAt = response.DatedAt ?? group.Key.At;
                    foreach (var id in ids)
                    {
                        if (!notWritten.Contains(id))
                            _librarySync.NoteServerArtEditedAt(device.Fingerprint, id, datedAt);
                    }

                    if (datedAt != group.Key.At)
                        _library.RedateSentArt([.. batch.Where(t => !notWritten.Contains(t.OriginTrackId!))], group.Key.At, datedAt);

                    NoteUnwritten(device, _unwrittenArt, ids, notWritten);

                    taken += response.Applied;
                }
            }

            _logger.LogInformation("Sent the changed artwork of {Count} song(s) to {Server}; it applied {Taken}", owed.Count, device.Alias, taken);
        }
        catch (Exception ex) when (ex is ServerAdminException or HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not send changed artwork to {Server}; will try again", device.Alias);
        }

        return taken;
    }

    // An edit no longer owed is no longer unwritten, whatever the server last
    // said about it: another device's newer edit won, or the song is gone.
    private void ForgetUnwrittenNoLongerOwed(DiscoveredDevice device, HashSet<string> kind, List<Track> owed)
    {
        var stillOwed = owed.Select(t => t.OriginTrackId!).ToHashSet();
        ChangeUnwritten(device, () => kind.IntersectWith(stillOwed));
    }

    // What a round of uploads found out about files waiting on the server's
    // music folder: how many are, which is none when the round went through.
    private void SettleWaitingFiles(DiscoveredDevice device, int waiting) =>
        ChangeUnwritten(device, () => _waitingFiles = waiting);

    // One answer from the server about the songs it was sent.
    private void NoteUnwritten(DiscoveredDevice device, HashSet<string> kind, IEnumerable<string> sent, HashSet<string> notWritten) =>
        ChangeUnwritten(device, () =>
        {
            foreach (var id in sent)
            {
                if (notWritten.Contains(id))
                    kind.Add(id);
                else
                    kind.Remove(id);
            }
        });

    private void ChangeUnwritten(DiscoveredDevice device, Action change)
    {
        UnwrittenChanges? before, after;
        lock (_unwrittenLock)
        {
            before = UnwrittenLocked();

            // What one server could not write says nothing about another's.
            if (_unwrittenServer?.Fingerprint != device.Fingerprint)
            {
                _unwrittenTags.Clear();
                _unwrittenArt.Clear();
                _waitingFiles = 0;
            }

            _unwrittenServer = (device.Fingerprint, device.Alias);
            change();
            after = UnwrittenLocked();
        }

        if (before != after)
            UnwrittenChanged?.Invoke();
    }

    private UnwrittenChanges? UnwrittenLocked()
    {
        if (_unwrittenServer is not { } server)
            return null;

        var songs = _unwrittenTags.Count + _unwrittenArt.Count(id => !_unwrittenTags.Contains(id));
        return songs == 0 && _waitingFiles == 0 ? null : new UnwrittenChanges(server.Fingerprint, server.Alias, songs, _waitingFiles);
    }

    // ── Files the server does not have ────────────────────────────────────

    // One round of bringing the server's files into step with this device's:
    // moves first, then every file the server lacks, then every file that has
    // changed here since the server got it. Only one round runs at a time; a
    // second caller gets "nothing" straight back rather than a second set of
    // the same requests.
    //
    // The list of new files is re-read before every upload rather than taken
    // once, for two reasons a long round makes real. A rescan can land in the
    // middle of one and its new files belong in it. And the same rescan means
    // the matching this list rests on is stale
    // (LibrarySyncService.HasCurrentCatalogFrom): a new file may well be a
    // song the server already has, and until a pull has compared them,
    // uploading it would be guessing. The round stops there, and the sync that
    // rescan schedules starts the next one.
    public virtual async Task<LibraryUploadSummary> UploadPendingAsync(DiscoveredDevice device, CancellationToken ct = default)
    {
        if (!MayMirrorTo(device) || Interlocked.CompareExchange(ref _uploading, 1, 0) != 0)
            return LibraryUploadSummary.Nothing;

        var uploaded = 0;
        var refused = 0;
        var moved = 0;
        string? stopped = null;
        try
        {
            // Local work, owed from an earlier round: needs no server.
            PutWhereServerFiled();

            if (!_librarySync.HasCurrentCatalogFrom(device.Fingerprint))
                return LibraryUploadSummary.Nothing;

            await AskToSendHeldBackAsync(device);

            // Before anything that treats a file as this device's own.
            LendImports(device);

            var roots = PathRules.For(Importer.Importer.ScanRoots(DeviceLibraryFolders.ScanPaths(_appSettings)));
            using var http = PeerHttpClient.Create(RequestTimeout);
            var client = new ServerAdminClient(http, device.BaseUri, ServerAdminClient.SignWith(_credentials), logger: _logger);

            (moved, var movesCannotWrite) = await TellMovesAsync(client, device, roots, ct);
            var changed = ChangedSinceSent(device);

            var waiting = PendingUploads(device).Count + changed.Count;
            if (waiting == 0)
            {
                SettleWaitingFiles(device, movesCannotWrite);
                return new LibraryUploadSummary(0, 0, 0, Moved: moved);
            }

            // Files travel on the server's own network unless the user has
            // said otherwise. Said once, not on every sync - the songs are
            // still waiting the next time, and so is the reason.
            if (!IsOnLocalNetwork(device) && !_appSettings.UploadWhenAwayFromHome)
            {
                if (!_saidWaitingForHome)
                {
                    _saidWaitingForHome = true;
                    _logger.LogInformation(
                        "{Count} song(s) are waiting to be sent to {Server}; this device is not on its network, and uploading away from home is off",
                        waiting, device.Alias);
                }

                // No files sent, so nothing learned about them - only about
                // the moves, which go over any connection.
                if (movesCannotWrite > 0 || moved > 0)
                    SettleWaitingFiles(device, movesCannotWrite);
                return new LibraryUploadSummary(0, 0, waiting, "not on the server's network", moved);
            }

            _saidWaitingForHome = false;
            _logger.LogInformation("{Count} song(s) on this device are new or changed since {Server} last had them; uploading",
                waiting, device.Alias);

            // All of them now, so that those far down the list have been
            // watched for long enough by the time it gets to them.
            foreach (var track in PendingUploads(device).Concat(changed))
                StillIn(track);

            var attempted = new HashSet<Guid>();
            var arriving = new HashSet<Guid>();
            TimeSpan? tryAgainIn = null;
            var filesCannotWrite = 0;
            while (stopped == null)
            {
                ct.ThrowIfCancellationRequested();

                if (!MayMirrorTo(device))
                {
                    stopped = "this device is no longer paired with that server as an admin";
                    break;
                }
                if (!_librarySync.HasCurrentCatalogFrom(device.Fingerprint))
                {
                    stopped = "the library changed; the next sync carries on";
                    break;
                }

                // New songs first: a song the server does not have at all is
                // worth more than a tag correction to one it does.
                var pending = PendingUploads(device);
                var track = pending.FirstOrDefault(t => !attempted.Contains(t.Id));
                var replaces = false;
                if (track == null)
                {
                    track = changed.FirstOrDefault(t => !attempted.Contains(t.Id));
                    replaces = true;
                }
                if (track == null)
                    break;

                attempted.Add(track.Id);
                if (StillIn(track) is var still && still > TimeSpan.Zero)
                {
                    arriving.Add(track.Id);
                    if (tryAgainIn == null || still < tryAgainIn)
                        tryAgainIn = still;
                    continue;
                }

                var left = pending.Count(t => !arriving.Contains(t.Id)) + changed.Count(t => !attempted.Contains(t.Id)) + (replaces ? 1 : 0);
                UploadProgress?.Invoke(uploaded + refused, uploaded + refused + left);

                switch (await UploadOneAsync(client, device, track, roots, replaces, ct))
                {
                    case UploadResult.Uploaded:
                        uploaded++;
                        _watched.TryRemove(track.Id, out _);
                        if (track.Path is { } sent)
                            _whole.TryRemove(sent, out _);
                        LendImports(device);
                        break;
                    case UploadResult.Refused:
                        refused++;
                        _refused[track.Id] = (track.Path!, StampOf(track.Path!));
                        break;
                    case UploadResult.Skipped:
                        break;
                    case UploadResult.ServerCannotWrite:
                        stopped = "the server cannot write to its music folder";
                        filesCannotWrite = left;
                        break;
                    case UploadResult.ServerCannotTakeFiles:
                        stopped = "the server cannot take files right now";
                        break;
                    case UploadResult.Unreachable:
                        stopped = "the server stopped answering";
                        break;
                }
            }

            // A round stopped for any other reason - the server lost, a rate
            // limit, this device no longer an admin there - says nothing about
            // its music folder either way, and changes nothing that was said.
            if (filesCannotWrite + movesCannotWrite > 0 || stopped == null)
                SettleWaitingFiles(device, filesCannotWrite + movesCannotWrite);

            var remaining = PendingUploads(device).Count;
            _logger.LogInformation(
                "Upload to {Server} finished: {Uploaded} uploaded, {Refused} refused, {Remaining} still waiting{Stopped}",
                device.Alias, uploaded, refused, remaining, stopped == null ? "" : $" ({stopped})");
            if (arriving.Count > 0)
            {
                _logger.LogDebug("{Count} song(s) changed on this device moments ago, and go once they have been still for {StillFor}",
                    arriving.Count, StillFor);
            }
            // A round that was stopped is carried on by the next sync.
            return new LibraryUploadSummary(uploaded, refused, remaining, stopped, moved, stopped == null ? tryAgainIn : null);
        }
        finally
        {
            UploadProgress?.Invoke(0, 0);
            Interlocked.Exchange(ref _uploading, 0);
        }
    }

    private bool _saidWaitingForHome;

    // How much longer this file has to go unchanged before it is sent; zero
    // when it has been still for long enough.
    private TimeSpan StillIn(Track track)
    {
        var stamp = StampOf(track.Path!);
        if (stamp != null && _whole.TryGetValue(track.Path!, out var whole) && whole == stamp)
            return TimeSpan.Zero;

        var now = Clock.GetTimestamp();
        var watched = _watched.AddOrUpdate(
            track.Id, _ => (stamp, now), (_, before) => before.Stamp == stamp ? before : (stamp, now));
        var left = StillFor - Clock.GetElapsedTime(watched.Since, now);
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }

    // Songs in the server's folder or Local that the server now holds -
    // uploaded from here, or matched by a pull with one it already had - are
    // its songs, lent to this device, exactly as if they had been downloaded
    // from it. Until then such a song is this device's own and is offered up
    // like any other file. See Library.LendFiles, DeviceLibraryFolders.
    // LendingRoots, and docs/SYNC-PLAN.md, "An import becomes a download once
    // the server has it".
    internal void LendImports(DiscoveredDevice device)
    {
        var folders = DeviceLibraryFolders.LendingRoots(_appSettings);
        if (folders.Count == 0)
            return;

        var imports = _library.Tracks
            .Where(t => t.Path != null && !t.IsLocallyDownloaded && IsOnServer(t, device)
                        && DeviceLibraryFolders.IsUnderAny(folders, t.Path)
                        // Changed or replaced since the server got it: still
                        // this device's until that has gone up too.
                        && (t.OriginFileStamp is not { } sent || sent == StampOf(t.Path)))
            .ToList();
        if (_library.LendFiles(imports) is var lent and > 0)
            _logger.LogInformation("{Count} song(s) added on this device are {Server}'s now, kept here as downloads", lent, device.Alias);

        FollowWhereServerKeeps(imports, device);
    }

    // A song in the server's folder that a pull matched with one the server
    // already had, filed elsewhere there: this copy moves to the server's
    // place, as one it filed elsewhere on upload does. Local keeps its paths.
    private void FollowWhereServerKeeps(IReadOnlyList<Track> imports, DiscoveredDevice device)
    {
        if (FlowerFolder.UsableServerFolder(_appSettings) is not { } serverFolder)
            return;

        var rules = PathRules.For([serverFolder]);
        var following = 0;
        foreach (var track in imports)
        {
            if (track is not { Path: { } path, OriginRelativePath: { } filed }
                || !LibraryFolderWatcher.IsUnder(serverFolder, path))
            {
                continue;
            }

            if (rules.Equals(path, WhereServerKeeps(serverFolder, filed, path)))
                continue;

            _logger.LogInformation("{Server} already had {Path} at {Filed}; this device's copy follows",
                device.Alias, LogPath.Short(path), filed);
            AwaitServerPath(path);
            following++;
        }

        if (following > 0)
            PutWhereServerFiled();
    }

    // Which of this device's files have been written to since the server
    // got them - and, in the same pass, the first look at any file the two
    // already had in common, which is taken as "the same" and stamped. That
    // second half is the baseline everything later is measured against: a song
    // both ends held before they ever met is not re-sent on the strength of a
    // modification time from years ago.
    //
    // Downloads too: one written to by another program is an owner's edit of
    // the server's song like any other.
    private List<Track> ChangedSinceSent(DiscoveredDevice device)
    {
        var changed = new List<Track>();
        var firstSeen = new List<(Track Track, string? FileStamp, bool ClearMove)>();
        foreach (var track in _library.Tracks.Where(t => t.Path != null && IsOnServer(t, device)))
        {
            if (StampOf(track.Path!) is not { } stamp)
                continue;

            if (track.OriginFileStamp == null)
                firstSeen.Add((track, stamp, false));
            else if (track.OriginFileStamp != stamp && !WasRefused(track))
                changed.Add(track);
        }

        _library.RecordOriginBookkeeping(firstSeen);
        return changed;
    }

    // ── This device's copy following where the server filed a song ────────

    private void AwaitServerPath(string path)
    {
        lock (_appSettings.SongsAwaitingServerPath)
        {
            if (!_appSettings.SongsAwaitingServerPath.Contains(path))
                _appSettings.SongsAwaitingServerPath.Add(path);
        }
        _ = _saveSettings();
    }

    // Each song the server filed elsewhere than this device had put it, moved
    // here to the same place below the server's folder - so the two copies
    // stay at one relative path, which moves and downloads go by. Not a move
    // anyone made, so the server is not told of one. A name taken here by
    // another file is numbered past; a file that cannot move yet (a playing
    // song, on Windows) stays listed and is tried again next round.
    internal void PutWhereServerFiled()
    {
        List<string> awaiting;
        lock (_appSettings.SongsAwaitingServerPath)
            awaiting = [.. _appSettings.SongsAwaitingServerPath];
        if (awaiting.Count == 0)
            return;

        // No server folder now (unpaired, or it went): nothing left to follow.
        var serverFolder = FlowerFolder.UsableServerFolder(_appSettings);
        var rules = PathRules.For(serverFolder != null ? [serverFolder] : []);
        var done = new List<string>();
        foreach (var path in awaiting)
        {
            var track = _library.Tracks.FirstOrDefault(t => t.Path is { } p && rules.Equals(p, path));
            if (serverFolder == null || track?.OriginRelativePath is not { } filed
                || !LibraryFolderWatcher.IsUnder(serverFolder, path) || !File.Exists(path))
            {
                done.Add(path);
                continue;
            }

            var target = WhereServerKeeps(serverFolder, filed, path);
            var directory = Path.GetDirectoryName(target)!;
            var name = Path.GetFileNameWithoutExtension(target);
            var extension = Path.GetExtension(target);
            for (var n = 2; File.Exists(target) && !rules.Equals(target, path); n++)
                target = Path.Combine(directory, $"{name} {n}{extension}");

            if (rules.Equals(target, path))
            {
                done.Add(path);
                continue;
            }

            try
            {
                Directory.CreateDirectory(directory);
                File.Move(path, target);
                _library.MoveTrack(track, target);
                LibraryFolders.RemoveEmptyFolders(Path.GetDirectoryName(path), serverFolder);
                done.Add(path);
                _logger.LogInformation("Moved {Path} to {Target}, where the server filed it{Numbered}",
                    LogPath.Short(path), LogPath.Short(target),
                    Path.GetFileNameWithoutExtension(target) == name ? "" : $", numbered because {name}{extension} is another file here");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not move {Path} to {Target}, where the server filed it; trying again next round",
                    LogPath.Short(path), LogPath.Short(target));
            }
        }

        if (done.Count == 0)
            return;
        lock (_appSettings.SongsAwaitingServerPath)
            _appSettings.SongsAwaitingServerPath.RemoveAll(p => done.Contains(p));
        _ = _saveSettings();
    }

    // The server's place for this copy, below the server's folder whatever
    // library folder holds that, under the copy's own extension: a FLAC
    // matched with the server's MP3 stays a FLAC.
    private static string WhereServerKeeps(string serverFolder, string filed, string copy) =>
        Path.ChangeExtension(Path.Combine([serverFolder, .. filed.Split('/')]), Path.GetExtension(copy));

    // Songs whose file a scan found somewhere new (Track.MovedFromPath): the
    // server is asked to move its copy to the same place. One small request a
    // song, sent over any connection. Returns how many the server moved, and
    // how many it could not because it cannot write to its music folder -
    // still marked, and asked again next round.
    private async Task<(int Moved, int CannotWrite)> TellMovesAsync(
        ServerAdminClient client, DiscoveredDevice device, PathRules roots, CancellationToken ct)
    {
        var moved = 0;
        var cannotWrite = 0;
        var notMoves = new List<(Track Track, string? FileStamp, bool ClearMove)>();
        var moves = new List<(Track Track, string RelativePath)>();
        foreach (var track in OwnFilesOnServer(device).Where(t => t.MovedFromPath != null))
        {
            if (LibraryDtoMapper.RelativePathOf(track, roots) is not { } relativePath)
                continue;

            // Where the server already has it, or the same place below a
            // library folder that has itself moved - a renamed music folder,
            // or iOS handing the app a new container. The file did not move
            // within the library, which is the only kind of move there is to
            // tell anyone about.
            // By the rule of the folder it was in - see PathRules.
            var from = track.MovedFromPath!.Replace('\\', '/');
            if (relativePath == track.OriginRelativePath
                || from.EndsWith("/" + relativePath, roots.ComparisonFor(track.MovedFromPath!)))
                notMoves.Add((track, null, true));
            else
                moves.Add((track, relativePath));
        }

        for (var i = 0; i < moves.Count; i++)
        {
            var (track, relativePath) = moves[i];
            try
            {
                var response = await Throttled(() => client.MoveInLibraryAsync(
                    new LibraryMoveRequestDto(track.OriginTrackId!, relativePath), ct), ct);
                _library.RecordOrigin(track, device.Fingerprint, track.OriginTrackId!, response.RelativePath, null);
                moved++;
                _logger.LogDebug("{Server} moved its copy of {Path} to {RelativePath}", device.Alias, LogPath.Short(track.Path!), relativePath);
            }
            catch (ServerAdminException ex) when (ex.Status is HttpStatusCode.Conflict or HttpStatusCode.BadRequest or HttpStatusCode.NotFound)
            {
                // About this file, and final: the name is taken there, or the
                // server will not write it. Its copy stays where it was, and
                // this is not asked again.
                _logger.LogWarning("{Server} would not move its copy of {Path}: {Reason}", device.Alias, LogPath.Short(track.Path!), ex.Message);
                notMoves.Add((track, null, true));
            }
            catch (ServerAdminException ex) when (ex.Code == ProblemCodes.CannotPlace)
            {
                // About this file, and not final: asked again next round.
                _logger.LogWarning("{Server} could not move its copy of {Path}: {Reason}", device.Alias, LogPath.Short(track.Path!), ex.Message);
            }
            catch (ServerAdminException ex) when (ex.Code == ProblemCodes.CannotWrite)
            {
                // About the server's music folder, and every move left would
                // be told the same.
                _logger.LogWarning("{Server} cannot write to its music folder; {Count} moved song(s) wait for it", device.Alias, moves.Count - i);
                cannotWrite = moves.Count - i;
                break;
            }
            catch (Exception ex) when (ex is ServerAdminException or HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                // About the server. The rest wait, still marked, for next time.
                _logger.LogWarning(ex, "Could not tell {Server} about moved files; will try again", device.Alias);
                break;
            }
        }

        _library.RecordOriginBookkeeping(notMoves);
        if (moved > 0)
            _logger.LogInformation("{Count} song(s) moved on this device were moved on {Server} too", moved, device.Alias);
        return (moved, cannotWrite);
    }

    private enum UploadResult
    {
        Uploaded,

        // The server will not have this file, whatever is tried.
        Refused,

        // The server cannot write to its music folder (ProblemCodes.CannotWrite).
        // Not about this file, and worth telling the owner about: it waits
        // for someone to fix the server, not for the next sync.
        ServerCannotWrite,

        // Not uploaded and not refused: unreadable here, or failed in a way
        // worth another go next round.
        Skipped,

        ServerCannotTakeFiles,
        Unreachable,
    }

    // replaces is true for a new version of a song the server already has:
    // the same exchange, naming the song it replaces, after which the song is
    // the same song with these bytes.
    private async Task<UploadResult> UploadOneAsync(
        ServerAdminClient client, DiscoveredDevice device, Track track, PathRules roots, bool replaces,
        CancellationToken ct)
    {
        var path = track.Path!;
        var relativePath = LibraryDtoMapper.RelativePathOf(track, roots);
        if (relativePath == null)
            return UploadResult.Skipped;

        // A new song in the server's folder is the server's to file, by its
        // own format: this device's path was only a prediction of where.
        var serverFolder = replaces ? null : FlowerFolder.UsableServerFolder(_appSettings);
        var fileByFormat = serverFolder != null && LibraryFolderWatcher.IsUnder(serverFolder, path);
        if (fileByFormat)
            _logger.LogInformation("Asking {Server} to file {RelativePath} by its format", device.Alias, relativePath);

        // Twice at most. The second go is for the two refusals that are about
        // the attempt rather than the file: a server that restarted and forgot
        // the upload (404), and bytes that did not arrive intact (422).
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            try
            {
                // Taken before the file is read, so a write that lands while
                // it is being sent leaves it looking changed, and it goes again.
                var stamp = StampOf(path);
                long length;
                string sha256;
                await using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true))
                {
                    length = file.Length;
                    sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct));
                }

                var status = await Throttled(() => client.BeginUploadAsync(
                    new LibraryUploadRequestDto(relativePath, length, sha256, track.DateAdded,
                        replaces ? track.OriginTrackId : null,
                        replaces ? AudioQuality.Of(track) : null,
                        FileByFormat: fileByFormat), ct), ct);

                status = await SendPiecesAsync(client, path, length, status, null, ct);
                if (status?.TrackId is not { Length: > 0 } trackId)
                    return UploadResult.Skipped;

                // A replacement leaves the song where the server keeps it, and
                // the server files a song asked to be filed; only any other new
                // song is known to be at this device's own path.
                var serverPath = replaces ? status.RelativePath ?? track.OriginRelativePath
                    : fileByFormat ? status.RelativePath ?? relativePath
                    : relativePath;
                _library.RecordOrigin(
                    track, device.Fingerprint, trackId, serverPath,
                    status.DateAdded, stamp, status.TagEdits, status.ArtEditedAt, status.FileReplacedAt);
                if (fileByFormat)
                {
                    if (PathRules.For([serverFolder!]).Equals(path, WhereServerKeeps(serverFolder!, serverPath!, path)))
                    {
                        _logger.LogInformation("{Server} filed {RelativePath} where this device had put it", device.Alias, relativePath);
                    }
                    else
                    {
                        _logger.LogInformation("{Server} filed {RelativePath} at {ServerPath}; this device's copy follows",
                            device.Alias, relativePath, serverPath);
                        AwaitServerPath(path);
                        PutWhereServerFiled();
                    }
                }
                if (status.ArtEditedAt is { } repaintedAt)
                    _librarySync.NoteServerArtEditedAt(device.Fingerprint, trackId, repaintedAt);
                SettleCutShort(track, false);
                SettleTurnedAway(track, null);
                _logger.LogDebug("Uploaded {Path} to {Server} as {TrackId}", LogPath.Short(path), device.Alias, trackId);
                return UploadResult.Uploaded;
            }
            catch (ServerAdminException ex) when (ex.Code == ProblemCodes.CannotPlace)
            {
                _logger.LogWarning("{Server} could not place {Path}: {Reason}", device.Alias, LogPath.Short(path), ex.Message);
                return UploadResult.Skipped;
            }
            catch (ServerAdminException ex) when (ex.Status is HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity)
            {
                if (attempt == 2)
                {
                    _logger.LogWarning("Uploading {Path} to {Server} failed twice: {Reason}", LogPath.Short(path), device.Alias, ex.Message);
                    return UploadResult.Skipped;
                }
            }
            catch (ServerAdminException ex) when (ex.Code == ProblemCodes.LesserVersion)
            {
                // A deliberate lesser copy: kept here, and never offered again
                // unless it changes. The server keeps the better one.
                _library.RecordOriginBookkeeping([(track, StampOf(path), false)]);
                SettleCutShort(track, false);
                _logger.LogInformation("{Server} keeps its own file of {Path}: {Reason}", device.Alias, LogPath.Short(path), ex.Message);
                return UploadResult.Skipped;
            }
            catch (ServerAdminException ex) when (ex.Status is HttpStatusCode.Conflict or HttpStatusCode.BadRequest)
            {
                SettleCutShort(track, ex.Code == ProblemCodes.CutShort);
                SettleTurnedAway(track, ex.Code == ProblemCodes.CutShort ? null : ex.Message);
                _logger.LogWarning("{Server} would not take {Path}: {Reason}", device.Alias, LogPath.Short(path), ex.Message);
                return UploadResult.Refused;
            }
            catch (ServerAdminException ex) when (ex.Code == ProblemCodes.CannotWrite)
            {
                _logger.LogWarning("{Server} cannot write to its music folder: {Reason}", device.Alias, ex.Message);
                return UploadResult.ServerCannotWrite;
            }
            catch (ServerAdminException ex)
            {
                // 503 (a scan, or a proxy whose server is down), 401/403 (no
                // longer an admin there), or a 429 that outlasted its wait:
                // none of them is about this file, and the next one would be
                // told the same.
                _logger.LogWarning("{Server} is not taking uploads: {Reason}", device.Alias, ex.Message);
                return UploadResult.ServerCannotTakeFiles;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Lost {Server} while uploading {Path}; the rest waits for the next sync", device.Alias, LogPath.Short(path));
                return UploadResult.Unreachable;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The file went, or cannot be read, between being listed and
                // being opened. The next scan says which.
                _logger.LogDebug(ex, "Could not read {Path} to upload it", LogPath.Short(path));
                return UploadResult.Skipped;
            }
        }

        return UploadResult.Skipped;
    }

    // The pieces of a file the server has asked for, from wherever it says it
    // has got to, until it has the song. Null when it and this device disagree
    // about the file. sent hears how many bytes the server has.
    private async Task<LibraryUploadStatusDto?> SendPiecesAsync(
        ServerAdminClient client, string path, long length, LibraryUploadStatusDto status, Action<long>? sent, CancellationToken ct)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);

        // A server that already holds half the file from an earlier attempt is
        // sent the other half. An answer that does not move is not argued with.
        var stalls = 0;
        while (status.UploadId is { } uploadId)
        {
            var offset = status.Offset;
            if (offset < 0 || offset >= length)
                return null;

            sent?.Invoke(offset);
            var chunk = new byte[(int)Math.Min(ChunkBytes, length - offset)];
            file.Position = offset;
            await file.ReadExactlyAsync(chunk, ct);

            status = await Throttled(() => client.UploadChunkAsync(uploadId, offset, chunk, ct), ct);
            if (status.UploadId != null && status.Offset <= offset && ++stalls >= 3)
                return null;
        }

        return status;
    }

    // Replace File…: the file somebody chose for a song of the server's, sent
    // now and over any connection, since it was asked for. This device's own
    // copy of the song, if it has one, follows with the next pull, like every
    // other device's. Throws what the server answered.
    public virtual async Task ReplaceOnServerAsync(
        DiscoveredDevice device, Track track, string file, bool keepTags, Action<double>? progress = null, CancellationToken ct = default)
    {
        await SendChosenAsync(device, file, (length, sha256) => new LibraryUploadRequestDto(
            Path.GetFileName(file), length, sha256, track.DateAdded, track.OriginTrackId, Confirmed: true, KeepTags: keepTags), progress, ct);
        _logger.LogInformation("Replaced {TrackId} on {Server} with a chosen file", track.OriginTrackId, device.Alias);
    }

    // A chosen file as a new song of the server's, likewise.
    public virtual async Task AddToServerAsync(
        DiscoveredDevice device, string relativePath, string file, Action<double>? progress = null, CancellationToken ct = default)
    {
        await SendChosenAsync(device, file, (length, sha256) => new LibraryUploadRequestDto(
            relativePath, length, sha256, DateTimeOffset.UtcNow), progress, ct);
        _logger.LogInformation("Added a chosen file to {Server}", device.Alias);
    }

    private async Task SendChosenAsync(
        DiscoveredDevice device, string file, Func<long, string, LibraryUploadRequestDto> request, Action<double>? progress, CancellationToken ct)
    {
        using var http = PeerHttpClient.Create(RequestTimeout);
        var client = new ServerAdminClient(http, device.BaseUri, ServerAdminClient.SignWith(_credentials), logger: _logger);

        long length;
        string sha256;
        await using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true))
        {
            length = stream.Length;
            sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
        }

        var status = await Throttled(() => client.BeginUploadAsync(request(length, sha256), ct), ct);
        status = await SendPiecesAsync(client, file, length, status, sent => progress?.Invoke((double)sent / length), ct);
        if (status?.TrackId is not { Length: > 0 })
            throw new IOException("The server did not take the whole file.");

        // Not treated as a verified echo: the pull it
        // would save is the one that brings this device the change.
    }

    // A 429 is the server asking for a pause, and the answer is to pause - once
    // or twice. A third is handed to the caller, which stops the round.
    private async Task<T> Throttled<T>(Func<Task<T>> send, CancellationToken ct)
    {
        for (var waits = 0; ; waits++)
        {
            try
            {
                return await send();
            }
            catch (ServerAdminException ex) when (ex.Status == HttpStatusCode.TooManyRequests && waits < 2)
            {
                _logger.LogDebug("The server asked for fewer upload requests; waiting {Wait}", ThrottleWait);
                await Wait(ThrottleWait, ct);
            }
        }
    }
}
