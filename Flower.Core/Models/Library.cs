using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

// The wire shape a paired device reports its own copy's state in - see
// MergeReportedTrackState, the receiving half of it.
using Flower.Logging;
using Flower.Services;

namespace Flower.Models
{
    // What moved on the tracks a TrackChanged names. Flags, because one event
    // covers one action and an action can move several things: a paired
    // device's report states a count, a star and the options together, and a
    // scrobble is both halves of a play.
    //
    // The two halves of a play are one event on this device - counted and
    // stamped together once enough of the track has been heard (see
    // Library.IncrementPlayCount) - but stay two flags, because what arrives
    // from elsewhere moves one without the other: another device's count, or
    // a later LastPlayedAt reported by the owner's own phone.
    [Flags]
    public enum TrackChange
    {
        LastPlayed  = 1,
        PlayFinished = 2,
        Starred      = 4,

        // Title, artists, album, year - anything Track Info's tag fields edit.
        Tags         = 8,
        Artwork      = 16,

        // Where the audio is: a placeholder's download landing, or a downloaded
        // file deleted back to a placeholder.
        File         = 32,

        // RememberPlaybackPosition, IgnoreWhenShuffling, VolumeAdjustment.
        Options      = 64,

        // Where a track that asks to be resumed was left: a pause, a track
        // change, the app going away. Only the Resume At column shows it.
        ResumePosition = 128,

        // When the track first entered the library - moved back by an owner's
        // device that has known the song for longer (see
        // Library.ApplyReportedOwnerState).
        DateAdded = 256,

        // Which server holds a copy, and under what id: an upload landing
        // (see Library.RecordOrigin). Nothing a row draws.
        Origin = 512,

        // A skip counted against the track, here or on another device - see
        // Track.SkipCount. Not a play: LastPlayed does not move.
        Skipped = 1024,

        Plays = LastPlayed | PlayFinished,

        // What Library.ListeningToken follows rather than ChangeToken: who
        // played a song, how often, when last, where a listen was left, and
        // who skipped it.
        Listening = Plays | ResumePosition | Skipped,

        // What a paired device tells its server about a track - see
        // LibrarySyncService.PushTrackStateAsync.
        TrackState = Plays | Skipped | Starred | Options | ResumePosition | DateAdded,

        // What can move a track to another album, artist or sort position, or
        // change what its row draws beyond a cell or two. A subscriber showing
        // a list rebuilds it for these, and only refreshes rows for the rest.
        Reshaping = Tags | Artwork | File,
    }

    // Whether this device made a change or was told about it. A change a paired
    // device or a browser tab reported in is already known where it came from,
    // so anything that forwards changes elsewhere ignores it - otherwise a
    // reported play would be reported straight back.
    public enum ChangeSource
    {
        Local,
        Remote,
    }

    // See Library.TrackChanged. Tracks are the objects actually mutated, which
    // are not necessarily the ones a caller passed in - a rescan can have
    // replaced them since (see Library.ResolveCurrent).
    public sealed class TrackChangedEventArgs(IReadOnlyList<Track> tracks, TrackChange change, ChangeSource source) : EventArgs
    {
        public IReadOnlyList<Track> Tracks { get; } = tracks;

        public TrackChange Change { get; } = change;

        public ChangeSource Source { get; } = source;

        public bool Reshapes => (Change & TrackChange.Reshaping) != 0;

        public bool IsPlay => (Change & TrackChange.Plays) != 0;

        public bool IsSkip => (Change & TrackChange.Skipped) != 0;
    }

    // What a pull finds that only somebody who handles files can finish - see
    // Library.MergeSyncedTracks, which fills one of these, and
    // LibrarySyncService, which acts on it. All three are the same situation:
    // this device has a *file* of a song, and the source has since changed
    // something about its own copy that this copy should follow.
    public sealed class SyncedFileWork
    {
        // The source has newer tag edits (Track.TagEdits).
        public List<(Track Local, Track Remote)> NewerTags { get; } = [];

        // The source has newer artwork (Track.ArtEditedAt).
        public List<(Track Local, Track Remote)> NewerArt { get; } = [];

        // The source's file was replaced by a new version (Track.FileReplacedAt).
        // A song listed here is in neither list above: the new file brings its
        // tags and its picture with it.
        public List<(Track Local, Track Remote)> NewerFile { get; } = [];

        // The source moved its file: where it was below the source's library
        // folder, and where it is now.
        public List<(Track Local, string From, string To)> Moved { get; } = [];

        // Songs with no file here whose artwork changed at the source - nothing
        // to write, but whatever picture was cached for them is stale.
        public List<Track> StaleArt { get; } = [];
    }

    public class Library
    {
        private readonly ILogger<Library> _logger;

        // Where a mutation made here is persisted - see ITrackStore. Both
        // hosts hand in the same TrackRepository; it is optional only for the
        // tests and the handful of call sites that build a throwaway Library
        // with no database behind it at all.
        private readonly ITrackStore? _store;

        // The playlist counterpart of _store - see IPlaylistStore. Same
        // arrangement, same reason: every path that changes a playlist already
        // funnels through PlaylistsChanged, so persisting there covers renames
        // and drag-reorders too, which no call site can be relied on to
        // remember.
        private readonly IPlaylistStore? _playlistStore;
        private readonly object _playlistSaveGate = new();

        // Files removed from the library on purpose and kept on disk, which no
        // rescan may bring back - see RemoveTracks. Keyed by PathRules, like
        // every other path here, and so rebuilt when the rules change; guarded
        // by _excludedGate rather than by itself for that reason. The value
        // carries the path as it was stored, because the store compares
        // exactly: a path that matches only by ignoring case has to be
        // forgotten under the spelling the store holds.
        private readonly IExcludedPathStore? _excludedPathStore;
        private readonly IReplacedFileStore? _replacedFileStore;
        private readonly List<ReplacedFile> _replacedFiles = [];
        private Dictionary<string, ExcludedPath> _excludedPaths = new(PathRules.Default);
        private readonly object _excludedGate = new();

        // Whether two paths name the same file, by the rule of the library
        // folder each is under - see PathRules. The platform's rule until a
        // host that knows its folders says otherwise (UsePathRules), which is
        // what a test or a library with no folders gets.
        public PathRules PathRules { get; private set; } = PathRules.Default;

        // Called by each host before it scans, with the folders it is about to
        // scan, so this library compares paths the way their filesystems do.
        public void UsePathRules(PathRules rules)
        {
            lock (_lock)
            {
                lock (_excludedGate)
                    _excludedPaths = new Dictionary<string, ExcludedPath>(_excludedPaths, rules);

                PathRules = rules;

                // The path index is keyed by the rules; nothing about the
                // catalog changed, so the change token stays where it is.
                Interlocked.Increment(ref _indexGeneration);
            }
        }

        // Songs that have left the library, kept so that one coming back is
        // the song it was - see RemovedTracks. Keyed by the id the track had,
        // and guarded by _lock like Tracks.
        private readonly IRemovedTrackStore? _removedTrackStore;
        private readonly Dictionary<Guid, RemovedTrack> _removed = new();

        // Playlist rows of songs just revived, waiting for the lock to be let
        // go to be put back (PutBackPlaylistEntries): a playlist edit runs
        // subscriber code.
        private readonly List<(Guid TrackId, PlaylistPlace Place)> _placesToPutBack = [];

        // Guards every read-modify-write of Tracks. EndReached fires on a LibVLC
        // callback thread (see CLAUDE.md's Binding Notes) while the startup/rescan
        // Task.Run (App.axaml.cs) runs on a threadpool thread - both touch this
        // field, and without a lock a play-count increment applied between a
        // concurrent UpdateTracks' previousByPath snapshot and its Tracks swap
        // is silently discarded: the snapshot predates the increment, and the
        // swapped-in list is built from that stale snapshot. See IncrementPlayCount.
        private readonly object _lock = new();

        public List<Track> Tracks { get; private set; }
        // Same copy-on-write discipline as Tracks, and for the same reason:
        // ReplacePlaylists runs on the sync path (PlaylistSyncService's poll
        // loop on the client, a Kestrel request thread on the server)
        // concurrently with UI-thread create/delete, and every mutation below is a
        // read-modify-write. Guarded by the same _lock, and - critically -
        // exposed as IReadOnlyList over a list that is never mutated in place,
        // so a reader enumerating Playlists (MainViewModel rebuilding the
        // sidebar, PlaylistRevisions.ManifestFor) can never have the collection
        // change underneath it. Locking the mutators alone would not have been
        // enough for that; it would only have moved the tear from lost updates
        // to InvalidOperationException in the reader.
        public IReadOnlyList<Playlist> Playlists { get; private set; } = [];

        // Path -> Track lookup for IncrementPlayCount/RecordPlayed, which run
        // twice per song change and used to do an O(n) FirstOrDefault over the
        // whole library (16k tracks at the scale SYNC-PLAN.md targets) while
        // holding _lock.
        //
        // Built lazily and thrown away rather than maintained incrementally,
        // because a Track's Path is not immutable: LibraryDownloadService sets
        // it on a placeholder when a download lands, in place, without going
        // through this class at all - so an index kept up to date only at the
        // points where Tracks is *replaced* would silently miss that. Every
        // path that can change either the list or a Path calls Invalidate,
        // including NotifyTracksChanged, which is exactly the "a Track you
        // already hold was mutated in place" signal.
        private Built<Dictionary<string, Track>>? _byPath;

        // Grouped-album / by-id / by-artist indexes for the server's routes -
        // see LibrarySnapshot. Built lazily and thrown away rather
        // than maintained incrementally, exactly like _byPath above and
        // invalidated at the same points, because the same "a Track was
        // mutated in place without going through this class" case applies:
        // a tag edit changes which album a track groups into.
        private Built<LibrarySnapshot>? _snapshot;

        // Bumped by InvalidateIndexes, always after the change it announces.
        // Each index above is kept with the generation it was built for, and
        // one built for an older generation is never handed out.
        //
        // That is what makes building outside the lock safe. The indexes used
        // to be nulled to invalidate them, and a reader that found null, read
        // Tracks, and was still building when a rescan replaced Tracks and
        // nulled the field (already null, so a no-op) then published an index
        // of the old library - kept until the next change, however long that
        // was. Tagged, the same reader's index carries the old generation, and
        // the next reader builds again. Reading the generation before Tracks is
        // the ordering that matters: a reader that sees the new generation sees
        // the new list.
        private int _indexGeneration;

        private sealed record Built<T>(int Generation, T Index);

        // Lock-free for readers: the field is only ever assigned a fully-built
        // snapshot, so a caller either sees the previous one or the next one,
        // never a half-populated dictionary. Two threads racing to rebuild
        // will each build one and the loser's is discarded - cheaper than
        // holding _lock across the grouping while requests are being served.
        public LibrarySnapshot Snapshot
        {
            get
            {
                var generation = Volatile.Read(ref _indexGeneration);
                if (Volatile.Read(ref _snapshot) is { } cached && cached.Generation == generation)
                    return cached.Index;

                var built = LibrarySnapshot.Build(Tracks);
                Volatile.Write(ref _snapshot, new Built<LibrarySnapshot>(generation, built));
                return built;
            }
        }

        // Opaque "has the track catalog changed" token, handed to peers as the
        // ETag on GET /api/flower/v1/library and advertised on /info so a
        // client can tell a changed server-side catalog from an unchanged one
        // without pulling 6-8 MB of manifest to find out (see
        // ARCHITECTURE-REVIEW Tier 1.4, SyncEndpoints' GET /library,
        // LibrarySyncService).
        //
        // Session id + counter rather than a bare counter, and deliberately
        // not a content hash. A bare counter would collide across a restart -
        // a peer holding "7" from before could see a *different* catalog that
        // has also reached "7" and wrongly conclude nothing changed, which is
        // the one failure mode that actually loses data. The session id makes
        // that impossible: a restarted device's tokens never match anything a
        // peer saw before it, so the worst case is one redundant pull. A
        // content hash would avoid even that, but computing it means building
        // the whole manifest (~1,400 TagLib opens for the album-art hashes),
        // which is exactly the work this exists to skip - and /info is polled
        // every ~5s per peer.
        private readonly string _sessionId = Guid.NewGuid().ToString("N")[..8];
        private long _changeCount;

        public string ChangeToken => $"{_sessionId}-{Interlocked.Read(ref _changeCount)}";

        // Every mutation that can change what BuildAllSongs would produce -
        // the list itself, a Path, a star, an option - except listening, which
        // has a token of its own (ListeningToken).
        private void BumpChangeToken() => Interlocked.Increment(ref _changeCount);

        // The listening half of the catalog on a token of its own: who played
        // each song and how often (PlayCount, RemotePlayCounts,
        // ImportedPlayCount), when it was last played, and where a listen was
        // left (TrackChange.Listening). Apart from ChangeToken because plays
        // are by far the most frequent change, and the one a device can take
        // without re-reading the catalog. Every play used to move ChangeToken,
        // so every other device's next GET /library was a full 6-8 MB fetch
        // to learn one count (October C1.1). A device now follows this token
        // through GET /listening, which answers with the songs that moved.
        //
        // Each song remembers what this counter stood at when its listening
        // last moved, so "what moved since N" is a filter, not a log. In
        // memory only, like the counter: a restart is a new session, and a
        // device holding an older session's token is told to pull the whole
        // catalog instead (ListeningSince).
        private long _listeningChangeCount;
        private readonly object _listeningLock = new();
        private readonly Dictionary<Guid, long> _listeningRevisions = new();

        public string ListeningToken => $"{_sessionId}-{Interlocked.Read(ref _listeningChangeCount)}";

        // After the tracks' fields are written, never before: a reader that
        // sees the new count must also see what it counts.
        private void BumpListening(IEnumerable<Track> tracks)
        {
            lock (_listeningLock)
            {
                var revision = Interlocked.Increment(ref _listeningChangeCount);
                foreach (var track in tracks)
                    _listeningRevisions[track.Id] = revision;
            }
        }

        private void BumpListening(Track track) => BumpListening([track]);

        // The listening token as it stands, and the songs whose listening moved
        // after `since`, read in one step so a move landing between the two is
        // never reported as covered. Null when `since` is not a token of this
        // session or is ahead of it - a restart, or a value made up - and the
        // caller has to read the whole catalog to know where it stands.
        public (string Token, IReadOnlyList<Track> Moved)? ListeningSince(string? since)
        {
            var prefix = _sessionId + "-";
            if (since is null || !since.StartsWith(prefix, StringComparison.Ordinal)
                || !long.TryParse(since.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var from))
                return null;

            long now;
            List<Guid> ids;
            lock (_listeningLock)
            {
                now = Interlocked.Read(ref _listeningChangeCount);
                if (from > now)
                    return null;
                ids = _listeningRevisions.Where(kv => kv.Value > from).Select(kv => kv.Key).ToList();
            }

            var byId = Snapshot.ById;
            return (prefix + now.ToString(CultureInfo.InvariantCulture),
                ids.Select(id => byId.GetValueOrDefault(id)).OfType<Track>().ToList());
        }

        // The playlists' own token, on the same session-id-plus-counter terms.
        // Separate from ChangeToken on purpose: a client pulls the whole track
        // manifest when that one moves, and a renamed playlist is not a reason
        // to fetch 16k tracks. Without any token for playlists at all, a
        // client that stayed open never learned of a playlist created or
        // deleted on another device - it only ever pulled playlists on first
        // contact or after an edit of its own, so a desktop and a phone showed
        // different playlist counts until the phone was relaunched.
        private long _playlistChangeCount;

        public string PlaylistsToken => $"{_sessionId}-{Interlocked.Read(ref _playlistChangeCount)}";

        // Anything about the library may have changed, and nothing says what:
        // tracks added or removed by a rescan or a sync merge, a reload, an
        // import rewriting every track at once. A subscriber re-reads whatever
        // it shows. A change to tracks already known is TrackChanged instead.
        public event EventHandler? LibraryChanged;

        // These songs (by Id) were taken out on purpose: Remove from Library,
        // a removal at the paired server, or the pairing that served them
        // ending. Raised before LibraryChanged, on whichever thread did it.
        // Not for a song a scan merely stopped finding, or one a server's
        // catalog stopped listing: a drive or a mount can come back.
        public event EventHandler<IReadOnlySet<Guid>>? TracksRemovedOnPurpose;

        private void RaiseTracksRemovedOnPurpose(IReadOnlySet<Guid> ids)
        {
            if (ids.Count > 0)
                TracksRemovedOnPurpose?.Invoke(this, ids);
        }

        // These tracks changed in place, in this way - a play, a star, a tag
        // edit, new artwork, a download landing, a playback option. One event
        // per action, however many tracks it touched: starring an album or
        // editing the tags of twenty songs is one of these, not twenty.
        //
        // Every in-place change comes through here, so every subscriber hears
        // all of them and decides from Change what each one is worth. That is
        // the point of there being one. Stars used to have an event of their
        // own that only smart playlists listened to, so a star never reached a
        // track list on screen, and playback options had none at all. A list
        // rebuilds for TrackChange.Reshaping and refreshes rows for the rest,
        // and a play reporter forwards Plays and nothing else.
        //
        // Plays were once announced the way LibraryChanged is, so playing a
        // song rebuilt the whole UI (16k row allocations and a full album
        // regroup) and triggered a full library sync with the paired peer,
        // twice per track change. See docs/ARCHITECTURE-REVIEW.md Tier 1.1.
        public event EventHandler<TrackChangedEventArgs>? TrackChanged;

        // Fired when a sync replaces the playlist set wholesale - PlaylistSyncService
        // on the client, PlaylistRevisions.ApplyChanges on the server. See
        // ReplacePlaylists. Local UI
        // actions (create/rename/add-track) manage sidebar state inline instead of
        // relying on this event, so this only needs to cover the sync path.
        public event EventHandler? PlaylistsUpdated;

        // Fired after *any* change to the playlist set or to a playlist in it -
        // create, delete, sync replace, rename, track add/remove/reorder. This
        // exists to make persistence structural: saving used to be each call
        // site's own responsibility (six separate
        // "_playlistStore.SaveAsync(Library.Playlists)" calls scattered across
        // MainViewModel and MainView's code-behind), so nothing stopped a new
        // mutation path from simply forgetting and losing the user's edit at
        // exit. App.axaml.cs now subscribes once, here, and every path is
        // covered by construction. Deliberately separate from PlaylistsUpdated:
        // that one means "the sidebar must be rebuilt" and must NOT fire for
        // local edits (it would tear down the row the user is mid-rename in -
        // see ReplacePlaylists), whereas this one means "the on-disk copy is
        // stale" and must fire for exactly those.
        public event EventHandler? PlaylistsChanged;

        // Convenience overload for the many call sites (mostly tests) that don't
        // care about log output - production code always goes through the other
        // constructor instead (see App.axaml.cs), which gets a real, properly
        // DI-configured ILogger<Library>.
        public Library(List<Track> tracks) : this(tracks, NullLogger<Library>.Instance) { }

        // "Could a placeholder stamped with this fingerprint still be played?"
        // Answered by the head that actually has a pairing to answer with - the
        // app hands in SyncRolePolicy.MayRequestFrom against the currently
        // paired Server (see App.axaml.cs). Left null on Flower.Server and in
        // tests, where the question does not arise: a server holds no
        // placeholders of its own, and every one it does hold came from an
        // import it is itself the origin of.
        //
        // A delegate rather than an AppSettings dependency because Library is
        // Flower.Core and the pairing model is the app's - and because the
        // answer changes at runtime (an Unpair, a switch to a different Server)
        // rather than being fixed when the library is built.
        public Func<string, bool>? IsOriginPaired { get; set; }

        // True on a server: a file that changed on its disk is dated as an edit
        // or a new version, which is how devices with copies of it hear. A
        // device's own changed file is sent instead (Track.OriginFileStamp).
        public bool DatesChangedFiles { get; set; }

        public Library(
            List<Track> tracks,
            ILogger<Library> logger,
            ITrackStore? store = null,
            IPlaylistStore? playlistStore = null,
            IExcludedPathStore? excludedPathStore = null,
            IRemovedTrackStore? removedTrackStore = null,
            IReplacedFileStore? replacedFileStore = null)
        {
            Tracks = new List<Track>(tracks);
            _logger = logger;
            _store = store;
            _playlistStore = playlistStore;
            _excludedPathStore = excludedPathStore;
            _removedTrackStore = removedTrackStore;
            _replacedFileStore = replacedFileStore;

            // Caught rather than allowed to fail construction: the worst an
            // unreadable exclusion list costs is a removed file showing up
            // again after a rescan, and a library that would not load at all
            // over that is a far worse trade.
            try
            {
                foreach (var excluded in excludedPathStore?.LoadExcludedPaths() ?? [])
                    _excludedPaths[excluded.Path] = excluded;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not read the list of files removed from the library; a rescan may bring them back");
            }

            try
            {
                _replacedFiles.AddRange(replacedFileStore?.LoadReplacedFiles() ?? []);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not read the list of replaced files; they stay on disk unlisted");
            }

            // Likewise: without them a returning song is merely new.
            try
            {
                foreach (var removed in removedTrackStore?.LoadRemovedTracks() ?? [])
                    _removed[removed.Track.Id] = removed;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not read the songs removed from the library; one that comes back will be treated as new");
            }
        }

        // A rescan (see Importer) produces brand-new Track instances read straight
        // from file tags, each defaulting DateAdded to "now" and PlayCount/
        // ImportedPlayCount to 0 - so without this, every track would look
        // freshly added, and all play counts would silently reset, on every
        // launch/rescan. Carry these forward for any track already known by Path.
        // Replaces the contents wholesale, treating the incoming list as
        // authoritative - the post-construction form of the constructor, for a
        // load straight out of the database.
        //
        // Deliberately not UpdateTracks: that reconciles a fresh *filesystem*
        // scan against what is resident and carries in-memory mutable state
        // forward over it, which is right for a rescan and exactly wrong for a
        // reload, where the stored rows are the newer truth and carrying
        // memory over them would mask a value that never reached disk.
        public void Reset(List<Track> tracks)
        {
            lock (_lock)
            {
                Tracks = tracks;
                InvalidateIndexes();
            }

            LibraryChanged?.Invoke(this, EventArgs.Empty);
        }

        public void UpdateTracks(List<Track> tracks)
        {
            int beforeCount, afterCount, carriedForwardCount, vanishedCount, revivedCount, deletedDownloadCount;
            bool unchanged;
            lock (_lock)
            {
                // Before anything else: a file removed on purpose is not a file
                // this scan found, however plainly it is sitting on disk.
                if (_excludedPaths.Count > 0)
                    tracks = WithoutExcluded(tracks);

                beforeCount = Tracks.Count;
                var previousByPath = Tracks
                    .Where(t => t.Path != null)
                    .GroupBy(t => t.Path!, PathRules)
                    .ToDictionary(g => g.Key, g => g.First(), PathRules);

                // Every path this scan turned up. Needed twice: to decide which
                // previously-known tracks are actually missing (just below),
                // and to decide which of them survive the scan at all (see
                // carriedForwardSyncTracks further down).
                var freshPaths = new HashSet<string>(
                    tracks.Where(t => t.Path != null).Select(t => t.Path!),
                    PathRules);

                // Fallback for a track whose exact Path string no longer
                // matches anything in this fresh scan - keyed by SyncKey
                // (Title/Artist/Album/Duration), which stays stable even when
                // Path doesn't. Two things move a file out from under its path:
                //
                //   - The user renaming or moving it inside a library folder.
                //     Without this the file comes back as a brand-new Track on
                //     the next scan: fresh Id, DateAdded reset to now, play
                //     counts at 0, unstarred, and dropped out of every playlist
                //     holding it - a rename made indistinguishable from a
                //     delete-plus-add. That is what this fallback is mainly for,
                //     and it applies to a server's own library just as much as a
                //     client's (Flower.Server's rescan runs through here too).
                //   - iOS reassigning the sandboxed app's Data container UUID
                //     across a reinstall, which shifts every absolute path under
                //     it (including Documents, where downloaded files and the
                //     database both live). Confirmed on a real device: the
                //     exact-Path match above then fails for a downloaded file
                //     whose content and filename are otherwise completely
                //     unchanged, and without this the stale old-container Track
                //     survives untouched below (see carriedForwardSyncTracks)
                //     alongside the freshly-rescanned one for the same physical
                //     file, showing up as a duplicate.
                //
                // Only tracks the scan did *not* rediscover at their own path
                // are eligible, and each is claimed at most once (removed on
                // use). Both guards exist to stop this handing one track's
                // identity to a second, still-present file that merely tags the
                // same: copying an album to a new folder while leaving the
                // original in place would otherwise give the copy the original's
                // Id, and two Tracks sharing an Id breaks every by-Id lookup
                // there is - playlist membership, the play queue, Track Info.
                //
                // Untitled tracks are excluded outright, because their SyncKey
                // recognizes nothing: with no title, no artist and no album, the
                // key collapses to the duration alone, and every untagged file
                // of the same length in the library shares it. A file with
                // nothing to be identified by is treated as new.
                var previousMissingByKey = Tracks
                    .Where(t => !string.IsNullOrWhiteSpace(t.Title))
                    .Where(t => t.Path == null || !freshPaths.Contains(t.Path))
                    .GroupBy(t => t.SyncKey)
                    // A file that moved is the row that had a file, when a
                    // server's second copy of the song tags the same.
                    .ToDictionary(g => g.Key, g => g.FirstOrDefault(t => t.Path != null) ?? g.First());

                var unrecognized = new List<Track>();
                var accountedFor = new HashSet<Guid>();
                foreach (var track in tracks)
                {
                    if (track.Path != null && previousByPath.TryGetValue(track.Path, out var previous))
                    {
                        CarryForwardMutableState(previous, track);
                        DateChangedFile(previous, track);
                    }
                    else if (previousMissingByKey.Remove(track.SyncKey, out var previousMoved))
                    {
                        if (previousMoved.Path == null)
                            BecomeFileOf(previousMoved, track);
                        else
                            CarryForwardMutableState(previousMoved, track);
                        accountedFor.Add(previousMoved.Id);
                        if (TryMarkAsNewVersion(previousMoved, track))
                            continue;
                        DateChangedFile(previousMoved, track);

                        // A file of this device's own, found somewhere new,
                        // that a paired server holds a copy of: the server is
                        // owed the news - see Track.MovedFromPath. The first
                        // place it was is the one kept, if it has moved twice
                        // since the server heard.
                        if (previousMoved is { Path: { } from, IsLocallyDownloaded: false, OriginTrackId.Length: > 0 })
                            track.MovedFromPath ??= from;
                    }
                    else
                        unrecognized.Add(track);
                }

                PairReplacements(unrecognized, freshPaths, accountedFor);
                var joinedCopies = JoinCopiesOfVanished(tracks, previousByPath, freshPaths, accountedFor);

                // A file nothing resident accounts for may still be one this
                // library has had before - see RemovedTracks.
                var revived = ReviveRemoved(unrecognized, tracks, dateChanges: true);

                // For everything the scan is responsible for, the scan's result
                // IS the library: a track it did not produce is a track that is
                // no longer there. The folder list (Settings > Library) is the
                // whole of what the user has asked Flower to scan, so emptying it
                // empties the library, and deleting a file removes its track -
                // without either needing a separate delete path to remember.
                //
                // Two kinds of track the scan is NOT responsible for survive it,
                // because their absence from a scan says nothing about them:
                //
                //   - A placeholder (Path == null): a peer's catalog entry with
                //     no local file at all (see MergeSyncedTracks). There is
                //     nothing on disk for a scan to find.
                //   - A file this device downloaded itself
                //     (IsLocallyDownloaded - see LibraryDownloadService): it can
                //     live in platform-private storage a scan never looks at,
                //     Android's app-private Downloads folder in particular.
                //
                // Both are excluded again if the fresh scan *did* turn up the
                // same path (iOS's Documents-folder scan legitimately
                // re-discovering a file this device downloaded earlier) or the
                // same SyncKey (the rename/move and container-UUID-drift cases
                // above) - either
                // way that fresh-scanned instance already carried this one's
                // DateAdded/PlayCount/origin metadata forward above, and keeping
                // both would duplicate the track.
                //
                // This test used to be OriginDeviceFingerprint != null, which
                // reads as the same thing only while that field means what its
                // own doc comment promises ("never set on a track this device
                // actually imported itself"). MergeSyncedTracks stopped honouring
                // that on purpose, stamping the origin onto local files a paired
                // server also has - so on any paired device the predicate
                // silently became "every track", and no rescan could ever remove
                // anything again. Observed as a client sitting on 16k tracks with
                // no library folders configured at all, logging "0 track(s) from
                // scan, 16115 synced-only track(s) carried forward" on every
                // launch.
                // The placeholder half of that carries one further condition,
                // and it is the one this device's own library was wrong about
                // for a whole release: a placeholder is only worth keeping
                // while somebody is still there to serve it. Unpairing used to
                // clear three fields in AppSettings and leave the catalog
                // alone, so a client that unpaired sat on a library made
                // entirely of rows that could not be played, relaunch after
                // relaunch - every click on one logging "no currently paired,
                // reachable origin device" and doing nothing visible at all.
                // UnpairServer now prunes them at the moment of unpairing (see
                // RemoveTracksFromOrigin); this is what heals a library that
                // was already in that state before it did.
                //
                // Matching tags only make a row the same song as a scanned
                // file while nothing says otherwise. A server can hold two
                // files that tag identically, under two ids: the row for the
                // copy this device has no file of is not a duplicate of the
                // file it does have. Dropping it had the next sync add it back
                // as a newcomer with a new Id, on every launch.
                var freshByKey = tracks.ToLookup(t => t.SyncKey);
                bool FreshFileAccountsFor(Track known) => accountedFor.Contains(known.Id) || freshByKey[known.SyncKey].Any(fresh =>
                    fresh.OriginDeviceFingerprint != known.OriginDeviceFingerprint
                    || fresh.OriginTrackId is not { Length: > 0 } freshId
                    || known.OriginTrackId is not { Length: > 0 } knownId
                    || freshId == knownId);

                // A download whose file is gone, though, goes back to being
                // the server's song, streamed - as Remove Download leaves it
                // (LibraryDownloadService.DeleteDownloadedFileAsync) - rather
                // than staying a row that says downloaded and plays nothing.
                // Deleting one in Finder is how that happens, and the folder
                // watcher has this scan run straight after. The disk is asked
                // rather than the scan, which is silent about the downloads it
                // never looks at - see DeletedDownload.
                var deletedDownloads = Tracks.Where(t =>
                    t is { IsLocallyDownloaded: true, Path: { } path }
                    && !freshPaths.Contains(path)
                    && !FreshFileAccountsFor(t)
                    && DeletedDownload(path))
                    .ToList();
                foreach (var track in deletedDownloads)
                {
                    track.Path = null;
                    track.IsLocallyDownloaded = false;
                    track.OriginFileStamp = null;
                }
                deletedDownloadCount = deletedDownloads.Count;

                var carriedForwardSyncTracks = Tracks.Where(t =>
                    (t.Path == null || t.IsLocallyDownloaded)
                    && (t.Path == null || !freshPaths.Contains(t.Path))
                    && !FreshFileAccountsFor(t)
                    && (t.Path != null || HasSomewhereToComeFrom(t)))
                    .ToList();

                var previousTracks = Tracks;
                Tracks = tracks.Concat(carriedForwardSyncTracks).ToList();

                // A rescan that found every song as it was - the usual case -
                // is not a change. Moving the token for it sent every paired
                // device a full catalog fetch, megabytes of it, for nothing
                // (CODE-REVIEW October C1.2), and rewrote every row with what
                // they already held. The fresh instances still go in, so the
                // play queue and the track lists, which were handed them, are
                // holding the library's own; only the index is rebuilt over
                // them, as UsePathRules does. A deleted download is checked
                // apart: it changed an instance both lists share.
                unchanged = deletedDownloads.Count == 0 && revived.Count == 0
                    && HaveSameState(previousTracks, Tracks);
                if (unchanged)
                    Interlocked.Increment(ref _indexGeneration);
                else
                    InvalidateIndexes();
                afterCount = Tracks.Count;
                carriedForwardCount = carriedForwardSyncTracks.Count;

                // What the scan no longer finds is kept on record rather than
                // forgotten. Only files this scan was responsible for: a
                // placeholder has nothing on disk to go missing, and a
                // download dropped above is a duplicate of a file that is
                // still here. A file the paired server knows is owed to it as
                // news - see RemovedTrack.OwedToOrigin, and
                // LibraryRemovalService for who decides whether to say so.
                var surviving = new HashSet<Guid>(Tracks.Select(t => t.Id));
                var vanished = previousTracks
                    .Where(t => t.Path != null && !t.IsLocallyDownloaded && !surviving.Contains(t.Id))
                    .Where(t => !joinedCopies.Contains(t.Id))
                    .ToList();
                vanishedCount = vanished.Count;
                revivedCount = revived.Count;
                RememberRemoved(vanished, owedToOrigin: true, deliberate: false);
                SettleRevived(revived);

                RebindPlaylistTracks();

                // Inside the lock, deliberately. Rescans, sync merges and
                // imports are triggered from independent sites with no
                // ordering between them, so two can overlap; writing here
                // means the rows go out in the same order the swaps happened
                // and an earlier reconciliation cannot land on top of a later
                // one. This is the ordering LibraryStore's own write lock used
                // to provide, back when remembering to call it was each
                // caller's job. Readers are unaffected - Tracks is
                // copy-on-write and read without the lock.
                if (!unchanged)
                    Persist(() => _store!.ReplaceAll(Tracks));
            }

            _logger.LogInformation("Library updated: {FreshCount} track(s) from scan, {CarriedForwardCount} placeholder/downloaded track(s) carried forward, {TotalBefore} -> {TotalAfter}",
                tracks.Count, carriedForwardCount, beforeCount, afterCount);
            if (deletedDownloadCount > 0)
            {
                _logger.LogInformation("{Count} downloaded song(s) are no longer on disk and are streamed again",
                    deletedDownloadCount);
            }
            if (vanishedCount > 0 || revivedCount > 0)
            {
                _logger.LogInformation("{VanishedCount} song(s) are no longer on disk and were put on record; {RevivedCount} came back and were restored from it",
                    vanishedCount, revivedCount);
            }

            PutBackPlaylistEntries();
            LibraryChanged?.Invoke(this, EventArgs.Empty);
        }

        // How far apart two files of one recording may be in length: an MP3's
        // and a FLAC's of the same master often round differently.
        private static readonly TimeSpan ReplacementLengthTolerance = TimeSpan.FromSeconds(2);

        // New files that replace ones the same scan found gone: the same title,
        // artist and album, about the same length, each the other's only
        // candidate. A replacement is what a file vanishing and another
        // appearing at once is; a second version kept beside the first leaves
        // nothing vanished, and forms no pair. Callers hold _lock.
        private void PairReplacements(List<Track> unrecognized, HashSet<string> freshPaths, HashSet<Guid> accountedFor)
        {
            if (unrecognized.Count == 0)
                return;

            static string KeyOf(Track t) => Track.BuildSyncKey(t.Title, t.Artists, t.Album, 0);

            var gone = Tracks
                .Where(t => t.Path is { } path && !string.IsNullOrWhiteSpace(t.Title)
                            && !freshPaths.Contains(path) && !accountedFor.Contains(t.Id)
                            && (!t.IsLocallyDownloaded || DeletedDownload(path)))
                .ToLookup(KeyOf);
            var arrived = unrecognized.Where(t => !string.IsNullOrWhiteSpace(t.Title)).ToLookup(KeyOf);

            static bool SameLength(Track a, Track b) => (a.Duration - b.Duration).Duration() <= ReplacementLengthTolerance;

            foreach (var group in arrived)
            {
                foreach (var track in group)
                {
                    var candidates = gone[group.Key].Where(g => SameLength(g, track)).ToList();
                    if (candidates.Count != 1 || group.Count(t => SameLength(candidates[0], t)) != 1)
                        continue;

                    var previous = candidates[0];
                    CarryForwardMutableState(previous, track);
                    accountedFor.Add(previous.Id);
                    unrecognized.Remove(track);
                    if (!TryMarkAsNewVersion(previous, track))
                    {
                        DateChangedFile(previous, track);
                        if (previous is { IsLocallyDownloaded: false, OriginTrackId.Length: > 0 })
                            track.MovedFromPath ??= previous.Path;
                    }

                    _logger.LogInformation("{Old} was replaced by {New}; the song is the same",
                        LogPath.Short(previous.Path!), LogPath.Short(track.Path!));
                }
            }
        }

        // A song whose file is gone, and a copy of it that a scan found while it
        // was still there: a move between drives, which Finder makes as a copy
        // and then a delete. The copy was read in as a new song; it becomes
        // this one, with its plays, star and Date Added (UF-43). Only a copy
        // that has nothing of its own yet - no plays, no star, not sent to a
        // server - and is the only one of the same song and size that came
        // later. Returns the ids the copies had, which are not songs that went.
        // Callers hold _lock.
        private HashSet<Guid> JoinCopiesOfVanished(
            List<Track> tracks, Dictionary<string, Track> previousByPath, HashSet<string> freshPaths, HashSet<Guid> accountedFor)
        {
            var gone = Tracks
                .Where(t => t is { Path: { } path, IsLocallyDownloaded: false, FileStamp: not null }
                            && !string.IsNullOrWhiteSpace(t.Title)
                            && !freshPaths.Contains(path) && !accountedFor.Contains(t.Id))
                .ToList();
            var formerIds = new HashSet<Guid>();
            if (gone.Count == 0)
                return formerIds;

            var joined = new HashSet<Track>(ReferenceEqualityComparer.Instance);
            foreach (var original in gone)
            {
                var copies = tracks
                    .Where(t => t.Path is { } path && previousByPath.TryGetValue(path, out var copy) && copy.Id == t.Id
                                && IsLaterCopyOf(copy, original) && !joined.Contains(t))
                    .Take(2)
                    .ToList();
                if (copies.Count != 1)
                    continue;

                var track = copies[0];
                joined.Add(track);
                formerIds.Add(track.Id);
                CarryForwardMutableState(original, track);
                accountedFor.Add(original.Id);
                if (original is { OriginTrackId.Length: > 0 })
                    track.MovedFromPath ??= original.Path;

                _logger.LogInformation("{Old} is gone and {New}, copied from it, takes its place",
                    LogPath.Short(original.Path!), LogPath.Short(track.Path!));
            }

            return formerIds;
        }

        private static bool IsLaterCopyOf(Track copy, Track original) =>
            copy.SyncKey == original.SyncKey
            && copy.DateAdded >= original.DateAdded
            && copy.FileStamp is { } stamp && FileStamp.SameLength(stamp, original.FileStamp!)
            && !HasOwnListening(copy) && !copy.Starred
            && copy.OriginTrackId is not { Length: > 0 } && !copy.IsLocallyDownloaded;

        // A file found in place of one of another format is a new version of
        // the song, not a move: the server would refuse to move it, and every
        // copy has to become it. A device's goes up as a changed file
        // (LibraryMirrorService), so it must not look like the file that was
        // sent; where nothing is upstream, this is where it is dated. A
        // download replaced by hand is this device's file until it has gone up.
        private bool TryMarkAsNewVersion(Track previous, Track track)
        {
            if (previous.Path is not { } was || track.Path is not { } now
                || string.Equals(System.IO.Path.GetExtension(was), System.IO.Path.GetExtension(now), StringComparison.OrdinalIgnoreCase)
                || previous.IsLocallyDownloaded && !DeletedDownload(was))
            {
                return false;
            }

            track.IsLocallyDownloaded = false;
            track.MovedFromPath = null;
            if (track.OriginTrackId is { Length: > 0 } || track.WithdrawnByOrigin)
                track.OriginFileStamp = ReplacedFileStamp;
            else
                track.FileReplacedAt = DateTimeOffset.UtcNow;
            return true;
        }

        // A server's own file, changed on its disk since it was last read: new
        // audio is a new version, and new tags or a new picture are an edit of
        // those, made now (DatesChangedFiles). Only a file that was really
        // written to: an importer that reads a tag differently is not news.
        //
        // Whether the audio is new is told from its properties, which no tag
        // edit moves. One with the very same properties is taken for a new
        // version only when nothing else explains the file's new length.
        private void DateChangedFile(Track previous, Track track)
        {
            if (!DatesChangedFiles || previous.FileStamp is not { } was || track.FileStamp is not { } now || was == now)
                return;

            var at = DateTimeOffset.UtcNow;
            var fields = TrackTags.Differences(TrackTags.Of(previous), TrackTags.Of(track));
            var newArt = previous.ArtHash != track.ArtHash;
            var newAudio = (previous.Duration, previous.Bitrate, previous.SampleRate, previous.Channels, previous.BitsPerSample, previous.Codec)
                           != (track.Duration, track.Bitrate, track.SampleRate, track.Channels, track.BitsPerSample, track.Codec);

            if (fields != TrackTagFieldSet.None)
                track.TagEdits = track.TagEdits.With(fields, After(at, track.TagEdits.Only(fields).Latest));
            if (newArt)
                track.ArtEditedAt = After(at, track.ArtEditedAt);
            if (newAudio || fields == TrackTagFieldSet.None && !newArt && !FileStamp.SameLength(was, now))
                track.FileReplacedAt = After(at, track.FileReplacedAt);
        }

        // When something done now is dated: later than what it replaces, even
        // if that was dated by a clock that is ahead.
        private static DateTimeOffset After(DateTimeOffset now, DateTimeOffset? replaced) =>
            replaced is { } then && then >= now ? then.AddTicks(1) : now;

        // Track.OriginFileStamp of a file that has never been sent as it is:
        // no real file looks like this.
        private const string ReplacedFileStamp = "replaced";

        // The same songs, each with every field as it was, in whatever order.
        private static bool HaveSameState(IReadOnlyList<Track> before, IReadOnlyList<Track> after)
        {
            if (before.Count != after.Count)
                return false;

            var byId = new Dictionary<Guid, Track>(before.Count);
            foreach (var track in before)
            {
                if (!byId.TryAdd(track.Id, track))
                    return false;
            }

            foreach (var track in after)
            {
                if (!byId.Remove(track.Id, out var was) || !was.HasSameStateAs(track))
                    return false;
            }
            return true;
        }

        // Whether a download's file was deleted, from under a folder this
        // device scans. Not gone from a drive that is unplugged, or a share
        // that did not mount - its downloads stay downloads until it is back
        // (LibraryFolders.WasDeleted). Nor from anywhere outside the scanned
        // folders, where there is no folder to ask about.
        private bool DeletedDownload(string path) =>
            PathRules.RootOf(path) is { } root && !File.Exists(path) && LibraryFolders.WasDeleted(path, root);

        // A scan's result minus the files removed from the library on purpose -
        // for a caller that hands the same list to something other than
        // UpdateTracks too (the play queue, on the client's rescans), which
        // UpdateTracks' own filtering cannot reach.
        //
        // A file at a removed song's path that is not the file removed - a new
        // rip saved under the same name - is not left out, and the path comes
        // off the list: what was removed is no longer there (UF-60).
        public List<Track> WithoutExcluded(List<Track> tracks)
        {
            List<Track> kept;
            var replaced = new List<string>();
            lock (_excludedGate)
            {
                if (_excludedPaths.Count == 0)
                    return tracks;

                kept = new List<Track>(tracks.Count);
                foreach (var track in tracks)
                {
                    if (track.Path is { } path && _excludedPaths.TryGetValue(path, out var excluded))
                    {
                        if (IsTheRemovedFile(excluded, track.FileStamp))
                            continue;
                        replaced.Add(path);
                    }
                    kept.Add(track);
                }
            }

            if (replaced.Count > 0)
            {
                TakeOffExcludedList(replaced);
                _logger.LogInformation("{Count} removed file(s) have a different file in their place, which a scan now reads", replaced.Count);
            }
            return kept;
        }

        // Whether the file now at a removed song's path is the one removed. A
        // record from before stamps were kept, or no file to compare, says yes.
        private static bool IsTheRemovedFile(ExcludedPath excluded, string? stamp) =>
            excluded.FileStamp == null || stamp == null || stamp == excluded.FileStamp;

        // The files RemoveTracks has been told to keep out of every scan, newest
        // removal first - what Settings' "Removed Songs" lists.
        public IReadOnlyList<ExcludedPath> ExcludedPaths
        {
            get
            {
                lock (_excludedGate)
                {
                    return _excludedPaths.Values
                        .OrderByDescending(e => e.ExcludedAt)
                        .ToList();
                }
            }
        }

        // Takes files back off that list - Settings' Restore. That is all it
        // does: the song reappears the next time a scan finds the file, which
        // is the caller's to start (a rescan is not this class's to run - see
        // UpdateTracks). Returns how many of the paths were on the list.
        public int RestoreExcludedPaths(IReadOnlyCollection<string> paths)
        {
            var restored = TakeOffExcludedList(paths);
            if (restored > 0)
                _logger.LogInformation("Restored {Count} removed file(s) to future scans", restored);
            return restored;
        }

        // The same list, shortened for the opposite reason: the files are
        // gone for good (see LibraryRemoval.DeleteRemovedFiles), so there is
        // nothing left for a scan to be kept away from.
        public int ForgetExcludedPaths(IReadOnlyCollection<string> paths) => TakeOffExcludedList(paths);

        // Kept out of scans, and the file there - if any - is the one removed:
        // a file waiting to be cleaned up, which may give way. Another file put
        // at that path since is somebody's (UF-60).
        public bool IsExcludedPath(string path) =>
            FindExcludedPath(path) is { } excluded && IsTheRemovedFile(excluded, FileStamp.Of(path));

        public ExcludedPath? FindExcludedPath(string path)
        {
            lock (_excludedGate)
                return _excludedPaths.GetValueOrDefault(path);
        }

        private int TakeOffExcludedList(IReadOnlyCollection<string> paths)
        {
            List<string> taken;
            lock (_excludedGate)
            {
                taken = [];
                foreach (var path in paths)
                {
                    if (_excludedPaths.Remove(path, out var stored))
                        taken.Add(stored.Path);
                }
            }

            if (taken.Count == 0)
                return 0;

            if (_excludedPathStore is { } exclusions)
            {
                try
                {
                    exclusions.RemoveExcludedPaths(taken);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Could not forget {Count} removed file(s); they will be excluded again after a restart", taken.Count);
                }
            }

            return taken.Count;
        }

        // Callers hold _lock. The writing half of RemoveTracks' exclusions,
        // for the other thing that removes a file from the library and leaves
        // it on disk: a paired server saying the song is gone (MergeSyncedTracks).
        private void ExcludePaths(IReadOnlyCollection<string> paths)
        {
            if (paths.Count == 0)
                return;

            var now = DateTimeOffset.UtcNow;
            var stored = new List<ExcludedPath>(paths.Count);
            lock (_excludedGate)
            {
                // Under the spelling already on the list, where there is one,
                // so the store holds one row for one file.
                foreach (var path in paths)
                {
                    var spelling = _excludedPaths.TryGetValue(path, out var existing) ? existing.Path : path;
                    var excluded = new ExcludedPath(spelling, now, FileStamp.Of(path));
                    _excludedPaths[path] = excluded;
                    stored.Add(excluded);
                }
            }

            if (_excludedPathStore is { } exclusions)
            {
                try
                {
                    exclusions.AddExcludedPaths(stored);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Could not record {Count} removed file(s); a rescan may bring them back", paths.Count);
                }
            }
        }

        // Takes tracks out of the library on purpose - the user's "Remove from
        // Library", on either host - as distinct from a rescan no longer
        // finding a file or a server no longer listing a song, which are what
        // every other removal in this class is.
        //
        // What that adds over simply dropping the rows:
        //
        //   - The tracks leave every ordinary playlist too, as an edit to that
        //     playlist - it syncs like one, so the removal reaches every other
        //     device's copy. A smart playlist is left to re-evaluate, since its
        //     contents are not an edit anyone made.
        //   - excludePaths are remembered, and no later scan brings them back.
        //     They are the files the caller is leaving on disk: without this, a
        //     song removed from the library but kept as a file would be found
        //     by the very next rescan and quietly put back. Deleting the files
        //     is the caller's business (see LibraryRemoval), because a Library
        //     is a model of files, not the thing that owns them.
        //
        // Returns the tracks actually removed.
        public IReadOnlyList<Track> RemoveTracks(IReadOnlyCollection<Track> tracks, IReadOnlyCollection<string> excludePaths)
        {
            var ids = tracks.Select(t => t.Id).ToHashSet();
            List<Track> removed;
            lock (_lock)
            {
                removed = Tracks.Where(t => ids.Contains(t.Id)).ToList();
                if (removed.Count > 0)
                {
                    // Where they stood in every playlist they are about to
                    // leave, so Restore puts them back there (UF-59).
                    var places = new Dictionary<Guid, List<PlaylistPlace>>();
                    foreach (var playlist in Playlists.Where(p => !p.IsSmart))
                    {
                        var entries = playlist.Entries;
                        for (var place = 0; place < entries.Count; place++)
                        {
                            if (entries[place].TrackId is { } id && ids.Contains(id))
                            {
                                if (!places.TryGetValue(id, out var kept))
                                    places[id] = kept = [];
                                kept.Add(new PlaylistPlace(playlist.Id, entries[place].EntryId, place));
                            }
                        }
                    }

                    Tracks = Tracks.Where(t => !ids.Contains(t.Id)).ToList();
                    InvalidateIndexes();
                    Persist(() => _store!.Delete(removed.Select(t => t.Id).ToList()));

                    // Kept on record, so the song is itself again if it is
                    // ever put back. Nothing is owed to a paired server: a
                    // removal asked for is carried out there first (see
                    // LibraryRemovalService).
                    RememberRemoved(removed, owedToOrigin: false, deliberate: true, places);
                }

                ExcludePaths(excludePaths);
            }

            if (removed.Count == 0)
                return removed;

            // Outside the lock: each is a playlist edit, and an edit raises
            // Changed, which runs subscriber code (persistence, the sidebar).
            foreach (var playlist in Playlists)
            {
                if (!playlist.IsSmart)
                    playlist.RemoveTracks(ids);
            }

            _logger.LogInformation("Removed {Count} track(s) from the library, keeping {Kept} file(s) on disk out of future scans",
                removed.Count, excludePaths.Count);
            RaiseTracksRemovedOnPurpose(removed.Select(t => t.Id).ToHashSet());
            LibraryChanged?.Invoke(this, EventArgs.Empty);
            return removed;
        }

        // ── Replaced files ─────────────────────────────────────────────────
        //
        // Files set aside by a replacement, newest first, until the owner puts
        // one back or deletes it (SongFileReplacer, LibraryRemoval). No scan
        // sees them: they are in a hidden folder.

        public IReadOnlyList<ReplacedFile> ReplacedFiles
        {
            get
            {
                lock (_replacedFiles)
                    return _replacedFiles.OrderByDescending(f => f.ReplacedAt).ToList();
            }
        }

        public ReplacedFile? FindReplacedFile(string path)
        {
            lock (_replacedFiles)
                return _replacedFiles.FirstOrDefault(f => PathRules.Equals(f.Path, path));
        }

        public void RememberReplacedFile(ReplacedFile file)
        {
            lock (_replacedFiles)
            {
                _replacedFiles.RemoveAll(f => PathRules.Equals(f.Path, file.Path));
                _replacedFiles.Add(file);
            }

            PersistReplaced(store => store.SaveReplacedFile(file));
        }

        public int ForgetReplacedFiles(IReadOnlyCollection<string> paths)
        {
            List<string> forgotten;
            lock (_replacedFiles)
            {
                forgotten = _replacedFiles.Where(f => paths.Any(p => PathRules.Equals(p, f.Path))).Select(f => f.Path).ToList();
                _replacedFiles.RemoveAll(f => forgotten.Contains(f.Path));
            }

            if (forgotten.Count > 0)
                PersistReplaced(store => store.DeleteReplacedFiles(forgotten));
            return forgotten.Count;
        }

        private void PersistReplaced(Action<IReplacedFileStore> write)
        {
            if (_replacedFileStore is not { } store)
                return;

            try
            {
                write(store);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not write the list of replaced files");
            }
        }

        // ── Removed songs ──────────────────────────────────────────────────
        //
        // A song that leaves the library is kept on record: removed on purpose
        // (RemoveTracks), or simply no longer found by a scan (UpdateTracks).
        // The record is what makes a song coming back the song it was - same
        // Id, so the playlists and the paired devices that knew it by one
        // still do; same Date Added; same plays, star and options. Without it
        // every one of those went with the row, which is survivable for a
        // deliberate delete and was a quiet disaster for the other kind: a
        // server whose music folder failed to mount for one scan came back
        // with every song added today, never played, and under an id no
        // client had heard of.
        //
        // Kept indefinitely. A record is a row of text, nothing reads one
        // unless a file turns up to claim it, and "re-added later" has no
        // deadline anyone could name.

        // Every song on record, for whoever reports them onward (see
        // LibraryRemovalService) and for the tests.
        public IReadOnlyList<RemovedTrack> RemovedTracks
        {
            get
            {
                lock (_lock)
                    return _removed.Values.ToList();
            }
        }

        // The paired server has been told about these, or turned out not to
        // need telling - see RemovedTrack.OwedToOrigin.
        public void SettleRemovedTracks(IReadOnlyCollection<Guid> ids)
        {
            var settled = new List<RemovedTrack>();
            lock (_lock)
            {
                foreach (var id in ids)
                {
                    if (_removed.TryGetValue(id, out var removed) && removed.OwedToOrigin)
                    {
                        removed = removed with { OwedToOrigin = false };
                        _removed[id] = removed;
                        settled.Add(removed);
                    }
                }

                PersistRemoved(store => store.SaveRemovedTracks(settled));
            }
        }

        // Callers hold _lock. A copy is what goes on record, not the track:
        // the instance may still be sitting in a playlist or the play queue,
        // being played and counted, and the record is what the library knew
        // at the moment the song left it.
        private void RememberRemoved(
            IReadOnlyCollection<Track> tracks, bool owedToOrigin, bool deliberate,
            IReadOnlyDictionary<Guid, List<PlaylistPlace>>? places = null)
        {
            if (tracks.Count == 0)
                return;

            var now = DateTimeOffset.UtcNow;
            var added = new List<RemovedTrack>(tracks.Count);
            foreach (var track in tracks)
            {
                var copy = track.Clone();
                // A removal asked for is a fresh start for this question: put
                // back, the file is one the user chose to have here again, and
                // is offered to the server like any other. A file that merely
                // went missing and returned is still the copy the server
                // withdrew. See Track.WithdrawnByOrigin.
                if (!owedToOrigin)
                    copy.WithdrawnTrackId = null;

                var removed = new RemovedTrack(copy, now,
                    owedToOrigin && track is { OriginTrackId.Length: > 0, OriginDeviceFingerprint.Length: > 0 },
                    deliberate, places?.GetValueOrDefault(track.Id));
                _removed[track.Id] = removed;
                added.Add(removed);
            }

            PersistRemoved(store => store.SaveRemovedTracks(added));
        }

        // The records of songs just revived, used up. Callers hold _lock, and
        // call PutBackPlaylistEntries once they let it go.
        private void SettleRevived(IReadOnlyCollection<Guid> ids)
        {
            foreach (var id in ids)
            {
                if (_removed.TryGetValue(id, out var removed) && removed.PlaylistPlaces is { } places)
                    _placesToPutBack.AddRange(places.Select(place => (id, place)));
            }

            ForgetRemoved(ids);
        }

        // Revived songs back in the playlists their removal took them out of,
        // where they stood. Not under _lock: each is a playlist edit.
        private void PutBackPlaylistEntries()
        {
            List<(Guid TrackId, PlaylistPlace Place)> pending;
            lock (_lock)
            {
                if (_placesToPutBack.Count == 0)
                    return;
                pending = [.. _placesToPutBack];
                _placesToPutBack.Clear();
            }

            var wanted = pending.Select(p => p.TrackId).ToHashSet();
            var tracks = Tracks.Where(t => wanted.Contains(t.Id)).ToDictionary(t => t.Id);
            foreach (var inPlaylist in pending.GroupBy(p => p.Place.PlaylistId))
            {
                if (Playlists.FirstOrDefault(p => p.Id == inPlaylist.Key) is not { IsOrdinary: true } playlist)
                    continue;

                playlist.PutBack([.. inPlaylist
                    .Where(p => tracks.ContainsKey(p.TrackId))
                    .Select(p => (p.Place.Place, new PlaylistEntry(p.Place.EntryId, tracks[p.TrackId])))]);
            }
        }

        // Callers hold _lock.
        private void ForgetRemoved(IReadOnlyCollection<Guid> ids)
        {
            if (ids.Count == 0)
                return;

            foreach (var id in ids)
                _removed.Remove(id);

            PersistRemoved(store => store.DeleteRemovedTracks(ids));
        }

        private void PersistRemoved(Action<IRemovedTrackStore> write)
        {
            if (_removedTrackStore is not { } store)
                return;

            try
            {
                write(store);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not write the record of songs removed from the library");
            }
        }

        // Restores whichever of these files the library has had before, and
        // returns the ids of the records used up. alsoPresent is everything
        // else about to be in the library, so an id is never handed out twice.
        // dateChanges is for files a scan found (DateChangedFile): one that was
        // uploaded is the sender's, which must not hear of it as news.
        // Callers hold _lock.
        private List<Guid> ReviveRemoved(IReadOnlyList<Track> tracks, IEnumerable<Track> alsoPresent, bool dateChanges)
        {
            var revived = new List<Guid>();
            if (tracks.Count == 0 || _removed.Count == 0)
                return revived;

            var taken = new HashSet<Guid>(Tracks.Select(t => t.Id));
            foreach (var present in alsoPresent)
                taken.Add(present.Id);

            var index = new RemovedTrackIndex(_removed.Values, PathRules);
            foreach (var track in tracks)
            {
                var removed = index.ClaimByPath(track) ?? index.ClaimByTags(track);
                if (removed == null)
                    continue;

                RestoreRemovedState(removed.Track, track, taken);
                if (dateChanges)
                    DateChangedFile(removed.Track, track);
                revived.Add(removed.Track.Id);
            }

            return revived;
        }

        // The pulling half of the same idea: a catalog entry that is new to
        // this library but not to this device. Only what is this device's own
        // to say comes back - the id, and its own plays. Everything else on a
        // placeholder is the source's answer and stays the source's.
        // Callers hold _lock.
        private List<Guid> ReviveRemovedAsPlaceholders(
            IReadOnlyList<Track> placeholders, IReadOnlyList<Track> merged, string sourceFingerprint, bool ownersDevice)
        {
            var revived = new List<Guid>();
            if (placeholders.Count == 0 || _removed.Count == 0)
                return revived;

            var taken = new HashSet<Guid>(merged.Select(t => t.Id));
            var index = new RemovedTrackIndex(_removed.Values, PathRules);
            var backInFavour = new List<string>();
            foreach (var placeholder in placeholders)
            {
                var removed = index.ClaimByOrigin(sourceFingerprint, placeholder.OriginTrackId) ?? index.ClaimByTags(placeholder);
                if (removed == null)
                    continue;

                var was = removed.Track;
                if (taken.Add(was.Id))
                    placeholder.Id = was.Id;
                placeholder.PlayCount = was.PlayCount;
                placeholder.ImportedPlayCount = was.ImportedPlayCount;
                MergeRemotePlayCounts(placeholder, was.RemotePlayCounts);
                placeholder.SkipCount = was.SkipCount;
                placeholder.ImportedSkipCount = was.ImportedSkipCount;
                MergeRemoteSkipCounts(placeholder, was.RemoteSkipCounts);
                MergeLastPlayed(placeholder, was);
                if (ownersDevice && was.DateAdded < placeholder.DateAdded)
                    placeholder.DateAdded = was.DateAdded;
                revived.Add(was.Id);

                // The song is back in the source's library, so this device's
                // own copy of it - set aside when the source removed it, if it
                // was - is wanted again. Taken off the list here; the next scan
                // finds the file and makes the placeholder a local song.
                if (was.Path is { } setAside)
                    backInFavour.Add(setAside);
            }

            if (backInFavour.Count > 0)
                TakeOffExcludedList(backInFavour);

            return revived;
        }

        // CarryForwardMutableState's list, from a record instead of from a
        // resident track - minus the sync origin. Whatever the record says
        // about which server had a copy is as old as the record; the next pull
        // restates it if it is still true.
        private static void RestoreRemovedState(Track was, Track track, HashSet<Guid> taken)
        {
            if (taken.Add(was.Id))
                track.Id = was.Id;

            // Whichever is older. A scanned file arrives saying "now", an
            // uploaded one saying when its own device first had it, and the
            // record may be older than either.
            if (was.DateAdded < track.DateAdded)
                track.DateAdded = was.DateAdded;
            track.PlayCount                = was.PlayCount;
            track.ImportedPlayCount        = was.ImportedPlayCount;
            track.LastPlayedAt             = was.LastPlayedAt;
            track.Starred                  = was.Starred;
            track.RememberPlaybackPosition = was.RememberPlaybackPosition;
            track.ResumePosition           = was.ResumePosition;
            track.IgnoreWhenShuffling      = was.IgnoreWhenShuffling;
            track.VolumeAdjustment         = was.VolumeAdjustment;
            track.WithdrawnTrackId         = was.WithdrawnTrackId;
            track.TagEdits                 = was.TagEdits;
            track.TagFieldsToSend          = was.TagFieldsToSend;
            track.ArtEditedAt              = was.ArtEditedAt;
            track.FileReplacedAt           = was.FileReplacedAt;
            track.SkipCount                = was.SkipCount;
            track.ImportedSkipCount        = was.ImportedSkipCount;
            MergeRemotePlayCounts(track, was.RemotePlayCounts);
            MergeRemoteSkipCounts(track, was.RemoteSkipCounts);
        }

        // Which record a returning song claims. By the path it had, first: a
        // file back where it was is the plainest case there is. Then by what
        // it is - the same tags and length, for a file put back somewhere
        // else, or uploaded from a device that keeps it under another name.
        // Never by tags for an untitled track, whose key is its duration and
        // nothing more (see UpdateTracks). The newest record wins where
        // several qualify, and each is claimed once.
        private sealed class RemovedTrackIndex
        {
            private readonly Dictionary<string, RemovedTrack> _byPath;
            private readonly Dictionary<string, List<RemovedTrack>> _byKey = new();
            private readonly Dictionary<(string, string), RemovedTrack> _byOrigin = new();
            private readonly HashSet<Guid> _claimed = new();

            public RemovedTrackIndex(IEnumerable<RemovedTrack> removed, PathRules paths)
            {
                _byPath = new Dictionary<string, RemovedTrack>(paths);
                foreach (var entry in removed.OrderByDescending(r => r.RemovedAt))
                {
                    var track = entry.Track;
                    if (track.Path != null)
                        _byPath.TryAdd(track.Path, entry);

                    if (track is { OriginDeviceFingerprint: { } origin, OriginTrackId: { Length: > 0 } originId })
                        _byOrigin.TryAdd((origin, originId), entry);

                    if (string.IsNullOrWhiteSpace(track.Title))
                        continue;

                    if (!_byKey.TryGetValue(track.SyncKey, out var sameKey))
                        _byKey[track.SyncKey] = sameKey = new List<RemovedTrack>();
                    sameKey.Add(entry);
                }
            }

            public RemovedTrack? ClaimByPath(Track track) =>
                track.Path != null && _byPath.TryGetValue(track.Path, out var removed) && _claimed.Add(removed.Track.Id)
                    ? removed
                    : null;

            public RemovedTrack? ClaimByOrigin(string fingerprint, string? originTrackId) =>
                originTrackId is { Length: > 0 }
                && _byOrigin.TryGetValue((fingerprint, originTrackId), out var removed)
                && _claimed.Add(removed.Track.Id)
                    ? removed
                    : null;

            public RemovedTrack? ClaimByTags(Track track)
            {
                if (string.IsNullOrWhiteSpace(track.Title) || !_byKey.TryGetValue(track.SyncKey, out var sameKey))
                    return null;

                foreach (var removed in sameKey)
                {
                    if (_claimed.Add(removed.Track.Id))
                        return removed;
                }

                return null;
            }
        }

        // One file arriving other than by a scan finding it - an upload from
        // an owner's device (see LibraryIngest). The single-track form of
        // UpdateTracks: the same recognition of a file the library already
        // has, the same restoring of one it has had before, without a scan of
        // everything else to get there.
        //
        // knownSince is when the device it came from first had the song. The
        // older of that and whatever this library already knew wins - see
        // ApplyReportedOwnerState on why Date Added only moves backwards.
        //
        // tagEdits is for a file whose tags are known to have been edited on
        // the way here - a new version of a song, sent because its device's
        // copy changed. An edit of this device's own that is newer stays owed.
        //
        // fileReplacedAt and fileStamp are for the same thing seen from either
        // end: a new version of a song's file, put where the old one was. The
        // server dates it; a device that fetched it records the date and what
        // its copy now looks like (Track.OriginFileStamp), so that having been
        // handed a file does not read as having changed one.
        //
        // replacing is the song whose file this is, for a replacement of
        // another format, whose path says nothing of it.
        public Track AddScannedTrack(
            Track track, DateTimeOffset? knownSince = null, TagEdits? tagEdits = null, DateTimeOffset? artEditedAt = null,
            DateTimeOffset? fileReplacedAt = null, string? fileStamp = null, Track? replacing = null)
        {
            lock (_lock)
            {
                var replaced = track.Path == null
                    ? null
                    : replacing != null && Tracks.FirstOrDefault(t => t.Id == replacing.Id) is { } named
                        ? named
                        : Tracks.FirstOrDefault(t => PathRules.Equals(t.Path, track.Path));

                List<Guid> revived = [];
                if (replaced == null && track.Path != null && PlaceholderLike(track) is { } placeholder)
                {
                    replaced = placeholder;
                    BecomeFileOf(placeholder, track);
                }
                else if (replaced != null)
                {
                    CarryForwardMutableState(replaced, track);
                    if (fileReplacedAt == null)
                        DateChangedFile(replaced, track);
                }
                else
                {
                    revived = ReviveRemoved([track], [], dateChanges: false);
                }

                if (knownSince is { } since && since < track.DateAdded)
                    track.DateAdded = since;
                if (tagEdits != null)
                    TakeDates(track, tagEdits);
                if (artEditedAt is { } repainted)
                    track.ArtEditedAt = repainted;
                if (fileReplacedAt is { } replacedAt)
                    track.FileReplacedAt = replacedAt;
                if (fileStamp != null)
                    track.OriginFileStamp = fileStamp;

                var next = new List<Track>(Tracks.Count + 1);
                foreach (var existing in Tracks)
                {
                    if (!ReferenceEquals(existing, replaced))
                        next.Add(existing);
                }
                next.Add(track);

                Tracks = next;
                InvalidateIndexes();
                SettleRevived(revived);

                // Only when an id that playlists may be holding has just
                // changed hands; a brand-new song is in none of them.
                if (replaced != null || revived.Count > 0)
                    RebindPlaylistTracks();

                Persist(() => _store!.Upsert(track));
            }

            // A song at a path on the removed list means the list is out of
            // date there: the watcher let in a different file (UF-60).
            if (track.Path is { } added && FindExcludedPath(added) != null)
                TakeOffExcludedList([added]);

            PutBackPlaylistEntries();
            LibraryChanged?.Invoke(this, EventArgs.Empty);
            return track;
        }

        // A server's dates for tags that are already here as it has them. An
        // edit of this device's own that is older is settled by that.
        private static void TakeDates(Track track, TagEdits theirs)
        {
            track.TagFieldsToSend &= track.TagEdits.NewerThan(theirs);
            track.TagEdits = track.TagEdits.Newest(theirs);
        }

        // The paired server now holds this device's file, under this id - what
        // an upload leaves behind (see LibraryMirrorService). The same stamps
        // MergeSyncedTracks puts on a local file the server also has, set here
        // rather than waited for so that the file stops being "one the server
        // lacks" the moment it is not.
        //
        // Resolved under the lock like a play is: an upload takes long enough
        // for a rescan to have replaced every Track in the meantime.
        //
        // fileStamp is what the file looked like when it was sent (see
        // Track.OriginFileStamp); null leaves the stamp alone, for a move,
        // which changes where the file is and nothing about it.
        public Track RecordOrigin(
            Track track, string originFingerprint, string originTrackId, string? originRelativePath,
            DateTimeOffset? originDateAdded, string? fileStamp = null, TagEdits? tagEdits = null,
            DateTimeOffset? artEditedAt = null, DateTimeOffset? fileReplacedAt = null)
        {
            Track current;
            lock (_lock)
            {
                current = ResolveCurrent(track);
                current.OriginDeviceFingerprint = originFingerprint;
                current.OriginTrackId = originTrackId;
                current.OriginRelativePath = originRelativePath;
                current.OriginFileExtension = current.Path is { } path
                    ? System.IO.Path.GetExtension(path).TrimStart('.').ToLowerInvariant()
                    : current.OriginFileExtension;
                current.WithdrawnTrackId = null;
                current.MovedFromPath = null;
                if (fileStamp != null)
                    current.OriginFileStamp = fileStamp;
                // What the server now dates this song's tags, when sending the
                // file is what changed them there: this device's are the same
                // tags, and are not older.
                if (tagEdits != null)
                    TakeDates(current, tagEdits);
                if (artEditedAt != null)
                    current.ArtEditedAt = artEditedAt;
                if (fileReplacedAt != null)
                    current.FileReplacedAt = fileReplacedAt;
                if (originDateAdded is { } theirs && theirs < current.DateAdded)
                    current.DateAdded = theirs;
                BumpChangeToken();
            }

            Persist(() => _store!.Upsert(current));
            RaiseTrackChanged([current], TrackChange.Origin);
            return current;
        }

        // These files of this device's are the paired server's songs now, lent
        // to it - imported here, and since taken in by the server. From now on
        // each is a download like any other: deleting it frees the space and
        // takes the song from nobody, it is never offered up again, and a
        // rescan carries it forward. Returns how many changed.
        public int LendFiles(IReadOnlyCollection<Track> tracks)
        {
            var lent = new List<Track>(tracks.Count);
            lock (_lock)
            {
                foreach (var track in tracks)
                {
                    var current = ResolveCurrent(track);
                    if (current.Path == null || current.IsLocallyDownloaded)
                        continue;

                    current.IsLocallyDownloaded = true;
                    current.MovedFromPath = null;
                    lent.Add(current);
                }
            }

            if (lent.Count == 0)
                return 0;

            Persist(() =>
            {
                foreach (var track in lent)
                    _store!.Upsert(track);
            });
            RaiseTrackChanged(lent, TrackChange.File);
            return lent.Count;
        }

        // The other way: downloads under these folders are this device's own
        // files again, because the server they were lent from is gone and a
        // scan of these folders will go on finding them - its folder kept on
        // unpairing, Local, iOS's Documents. Deleting one now deletes the
        // song. Returns how many changed.
        public int OwnFiles(IReadOnlyCollection<string> folders)
        {
            var owned = new List<Track>();
            lock (_lock)
            {
                foreach (var track in Tracks)
                {
                    if (track is { IsLocallyDownloaded: true, Path: { } path }
                        && folders.Any(folder => LibraryFolderWatcher.IsUnder(folder, path)))
                    {
                        track.IsLocallyDownloaded = false;
                        owned.Add(track);
                    }
                }
            }

            if (owned.Count == 0)
                return 0;

            Persist(() =>
            {
                foreach (var track in owned)
                    _store!.Upsert(track);
            });
            RaiseTrackChanged(owned, TrackChange.File);
            return owned.Count;
        }

        // What these files looked like when they were first matched with the
        // server's copies, or a move that turned out not to be one: bookkeeping
        // about this device's own files that nothing draws and no other device
        // is told, so it is written and not announced. One rewrite for a
        // library's worth - the first sync after pairing stamps every song the
        // two already had in common - and a row each for a handful.
        public void RecordOriginBookkeeping(IReadOnlyList<(Track Track, string? FileStamp, bool ClearMove)> entries)
        {
            if (entries.Count == 0)
                return;

            var changed = new List<Track>(entries.Count);
            lock (_lock)
            {
                foreach (var (track, fileStamp, clearMove) in entries)
                {
                    var current = ResolveCurrent(track);
                    if (fileStamp != null)
                        current.OriginFileStamp = fileStamp;
                    if (clearMove)
                        current.MovedFromPath = null;
                    changed.Add(current);
                }

                if (changed.Count > 32)
                    Persist(() => _store!.ReplaceAll(Tracks));
            }

            if (changed.Count <= 32)
            {
                Persist(() =>
                {
                    foreach (var track in changed)
                        _store!.Upsert(track);
                });
            }
        }

        // A song's file is somewhere else now - moved on the server because an
        // owner's device moved its own (see LibraryIngest.MoveAsync). The same
        // song in every other respect, which is the point of doing it here
        // rather than letting a scan find a missing file and a new one.
        public Track MoveTrack(Track track, string newPath)
        {
            Track current;
            lock (_lock)
            {
                current = ResolveCurrent(track);
                current.Path = newPath;
                InvalidateIndexes();
            }

            Persist(() => _store!.Upsert(current));
            RaiseTrackChanged([current], TrackChange.File);
            return current;
        }

        // Whether a track with no local file still has an origin that could
        // produce one. Three ways to say yes, and only one to say no:
        //
        //   - No IsOriginPaired hook at all: the host does not have a pairing
        //     model (Flower.Server), so it is in no position to call anything
        //     orphaned and the answer stays what it was before this existed.
        //   - No OriginDeviceFingerprint: not a sync placeholder in the first
        //     place. DeleteDownloadedFileAsync produces one of these by
        //     deleting the only copy of a purely local import - it is the
        //     user's own track, nobody else's, and nothing here may drop it.
        //   - The fingerprint is the currently paired Server: business as
        //     usual.
        private bool HasSomewhereToComeFrom(Track track) =>
            IsOriginPaired == null
            || track.OriginDeviceFingerprint == null
            || IsOriginPaired(track.OriginDeviceFingerprint);

        // Everything a given origin device was the only source of, dropped -
        // called when this device stops being paired with it (see
        // PeerSyncCoordinator.UnpairServer).
        //
        // Two different things carry that fingerprint and only one of them goes
        // away. A placeholder (Path == null) was never anything but a promise
        // that this peer would serve the file on request; with the pairing gone
        // the promise is void and the row is unplayable, so it is removed. A
        // real file (Path != null) is this device's own, whatever the sync once
        // said about who else has a copy - it stays, and only loses the origin
        // metadata, which is now stale and would otherwise have the mobile
        // delete-a-download warning still calling it re-downloadable.
        //
        // Returns how many tracks were removed, for the caller to log.
        public int RemoveTracksFromOrigin(string originFingerprint)
        {
            int removedCount;
            var dropped = new HashSet<Guid>();
            var listenedTo = new List<Track>();
            lock (_lock)
            {
                var kept = new List<Track>(Tracks.Count);
                foreach (var track in Tracks)
                {
                    // "That server had this and dropped it" is a statement
                    // about a pairing that is ending. The next server has not
                    // been asked yet.
                    // Nor is how its file compares with that server's copy.
                    if (track.WithdrawnByOrigin)
                        ClearOrigin(track);
                    track.WithdrawnTrackId = null;

                    if (track.OriginDeviceFingerprint != originFingerprint)
                    {
                        kept.Add(track);
                        continue;
                    }

                    if (track.Path == null)
                    {
                        dropped.Add(track.Id);
                        if (HasOwnListening(track))
                            listenedTo.Add(track);
                        continue;
                    }

                    ClearOrigin(track);
                    kept.Add(track);
                }

                // Plays and skips here may not have reached that server yet.
                // Kept on record, so that pairing again brings the song back
                // as itself with them (ReviveRemovedAsPlaceholders).
                RememberRemoved(listenedTo, owedToOrigin: false, deliberate: false);

                removedCount = Tracks.Count - kept.Count;
                Tracks = kept;
                InvalidateIndexes();
                RebindPlaylistTracks();

                // Inside the lock, for the ordering reason UpdateTracks'
                // own Persist call spells out. Unconditional, because the
                // origin metadata cleared above is a change worth writing even
                // when nothing was removed.
                Persist(() => _store!.ReplaceAll(Tracks));
            }

            _logger.LogInformation("Dropped {RemovedCount} placeholder(s) from origin {Origin} and cleared its metadata from the rest",
                removedCount, originFingerprint);

            RaiseTracksRemovedOnPurpose(dropped);
            LibraryChanged?.Invoke(this, EventArgs.Empty);
            return removedCount;
        }

        private static bool HasOwnListening(Track track) =>
            track.PlayCount > 0 || track.SkipCount > 0 || track.LastPlayedAt != null;

        // Points every playlist at the Track instances now in Tracks.
        //
        // PlaylistStore resolves playlist membership to Track object references
        // exactly once, at startup. Every launch then kicks off a background
        // rescan whose UpdateTracks replaces Tracks wholesale with brand-new
        // instances - and nothing used to re-point the playlists, so for the
        // rest of the session a playlist held a *different object graph* than
        // the library did for the same songs. A play count incremented on the
        // library's instance never showed up when viewing the playlist, and
        // vice versa; the two only agreed again after a restart, via
        // playlists.json's path round-trip.
        //
        // Deliberately not ReplaceAll: membership and order haven't changed,
        // only which object represents each entry, so bumping Playlist.
        // UpdatedAt here would make every single rescan look like a local edit
        // to PlaylistSyncPlanner's three-way merge and manufacture conflicts
        // out of nothing.
        //
        // An entry with no match left in Tracks keeps its existing instance
        // rather than being dropped: a scan not finding a file is not proof
        // it's gone (see carriedForwardSyncTracks above for the same
        // reasoning), and silently deleting a user's playlist entry is a much
        // worse failure than briefly showing a stale one.
        //
        // By Id first, and only then by what the entry says it is. An entry
        // whose Id has gone can still be a song this library has again: a
        // placeholder pruned while its server's library folder was briefly
        // unavailable, or dropped by an unpair, comes back from the next pull
        // as a new Track with a new Id - and the playlist entry, which kept
        // its old instance per the paragraph above, would otherwise stay
        // pointing at a row the library no longer has, forever. The server's
        // own id for the song is the better second key when the entry has
        // one (it survives a retag); SyncKey is the last.
        private void RebindPlaylistTracks()
        {
            var byId = new Dictionary<Guid, Track>(Tracks.Count);
            Dictionary<(string, string), Track>? byOrigin = null;
            Dictionary<string, Track>? byKey = null;
            foreach (var track in Tracks)
                byId.TryAdd(track.Id, track);

            Track? Current(Track entry)
            {
                if (byId.TryGetValue(entry.Id, out var current))
                    return current;

                if (entry is { OriginDeviceFingerprint: { } origin, OriginTrackId: { Length: > 0 } originId })
                {
                    byOrigin ??= Tracks
                        .Where(t => t is { OriginDeviceFingerprint: not null, OriginTrackId.Length: > 0 })
                        .GroupBy(t => (t.OriginDeviceFingerprint!, t.OriginTrackId!))
                        .ToDictionary(g => g.Key, g => g.First());
                    if (byOrigin.TryGetValue((origin, originId), out var sameSong))
                        return sameSong;
                }

                if (string.IsNullOrWhiteSpace(entry.Title))
                    return null;

                byKey ??= Tracks.GroupBy(t => t.SyncKey).ToDictionary(g => g.Key, g => g.First());
                return byKey.GetValueOrDefault(entry.SyncKey);
            }

            // Only built for a row that needs it, which most rescans have none of.
            PlaylistTrackIndex? songs = null;
            Track? BySong(PlaylistSyncTrackDto song) => (songs ??= new PlaylistTrackIndex(Tracks)).Find(song);

            foreach (var playlist in Playlists)
                playlist.RebindTracks(Current, id => byId.GetValueOrDefault(id), BySong);
        }

        // THE list of everything about a Track that a rescan must not reset.
        //
        // A rescan (see Importer) produces brand-new Track instances read
        // straight from file tags - fresh Id, DateAdded defaulting to "now",
        // play counts at 0, no sync origin - so every field here would be
        // silently lost on every single launch without this. It exists as one
        // method, called from both of UpdateTracks' match branches (exact
        // Path, SyncKey fallback), specifically so adding a new
        // persisted-but-not-rescannable field (Starred, Rating, a provider
        // Source tag) is one edit rather than two identical ones that are
        // easy to update only half of. LibraryTests pins that a rescan
        // preserves all of it.
        private void CarryForwardMutableState(Track previous, Track track)
        {
            // First, and separately worth calling out: Id is this track's
            // identity everywhere else in the app (playlist membership, the
            // play queue, Track Info navigation). Letting a rescan mint a new
            // one would silently orphan the track from every list holding it.
            track.Id                      = previous.Id;

            track.DateAdded               = previous.DateAdded;
            track.PlayCount               = previous.PlayCount;
            track.ImportedPlayCount       = previous.ImportedPlayCount;
            track.LastPlayedAt            = previous.LastPlayedAt;
            track.Starred                 = previous.Starred;
            track.OriginDeviceFingerprint = previous.OriginDeviceFingerprint;
            track.OriginTrackId           = previous.OriginTrackId;
            track.OriginFileExtension     = previous.OriginFileExtension;
            track.OriginRelativePath      = previous.OriginRelativePath;
            track.OriginAlbumArtId      = previous.OriginAlbumArtId;
            // Carried forward even though a rescan finding the file means it was
            // under a scanned folder after all: the flag also answers "is
            // deleting this file reversible" for the mobile download UI, and that
            // stays true of a downloaded file the scan happens to see.
            track.IsLocallyDownloaded     = previous.IsLocallyDownloaded;
            track.WithdrawnTrackId        = previous.WithdrawnTrackId;
            track.MovedFromPath           = previous.MovedFromPath;
            track.OriginFileStamp         = previous.OriginFileStamp;
            track.TagEdits                = previous.TagEdits;
            track.TagFieldsToSend         = previous.TagFieldsToSend;
            track.ArtEditedAt             = previous.ArtEditedAt;
            track.FileReplacedAt          = previous.FileReplacedAt;
            // Track Info's Options tab - Flower's own per-track playback state,
            // set by hand and unknowable to a scan of the file.
            track.RememberPlaybackPosition = previous.RememberPlaybackPosition;
            track.ResumePosition           = previous.ResumePosition;
            track.IgnoreWhenShuffling      = previous.IgnoreWhenShuffling;
            track.VolumeAdjustment         = previous.VolumeAdjustment;
            track.SkipCount                = previous.SkipCount;
            track.ImportedSkipCount        = previous.ImportedSkipCount;
            MergeRemotePlayCounts(track, previous.RemotePlayCounts);
            MergeRemoteSkipCounts(track, previous.RemoteSkipCounts);

            // Edited, or read again, after this reading of the file: what it
            // read is out of date. See Track.KnownAt.
            if (track.KnownAt is { } read && previous.KnownAt > read && PathRules.Equals(previous.Path, track.Path))
                track.TakeScannedFrom(previous);
        }

        // The streamed song a new file is of, told by its tags as a full scan
        // tells it. An untitled file's identify nothing. Callers hold _lock.
        private Track? PlaceholderLike(Track file) =>
            string.IsNullOrWhiteSpace(file.Title)
                ? null
                : Tracks.FirstOrDefault(t => t.Path == null && t.OriginTrackId is { Length: > 0 } && t.SyncKey == file.SyncKey);

        // A file found here of a song that was only streamed. The edits the
        // song is dated with go into the file, which may predate them: it would
        // otherwise pass for having them, and its old values go up in place of
        // an unsent one. Its cover is left for the next pull to settle. Being
        // the version it is is taken on trust (FileReplacedAt), or that pull
        // would overwrite a file somebody just put here.
        private void BecomeFileOf(Track placeholder, Track file)
        {
            CarryForwardMutableState(placeholder, file);
            file.ArtEditedAt = null;

            var tags = TrackTags.Of(placeholder);
            var fields = TrackTags.Differences(TrackTags.Of(file), tags) & placeholder.TagEdits.Fields;
            if (fields == TrackTagFieldSet.None)
                return;

            try
            {
                TrackTags.WriteToFile(file.Path!, tags, fields);
                TrackTags.ApplyTo(file, tags, fields);
                file.FileStamp = FileStamp.Of(file.Path!);
                file.KnownAt = Stopwatch.GetTimestamp();
            }
            catch (Exception ex)
            {
                // TagLib throws more than its own types. An unsent edit still
                // goes up; the rest is offered again by the next pull.
                _logger.LogWarning(ex, "Could not write the edited tags into {Path}", LogPath.Short(file.Path!));
                TrackTags.ApplyTo(file, tags, file.TagFieldsToSend);
                file.TagEdits = file.TagEdits.Only(file.TagFieldsToSend);
                file.KnownAt = Stopwatch.GetTimestamp();
            }
        }

        // Applies a peer's known-songs catalog (see LibrarySyncService,
        // SYNC-PLAN.md Phase 3): each incoming track becomes a new Path == null
        // placeholder if this device has nothing matching it by SyncKey, or - if
        // it already has a placeholder OR a real, Path-backed copy for the same
        // track - just updates which peer currently holds a copy
        // (OriginDeviceFingerprint) and its latest known album art
        // (OriginAlbumArtId). Every other device's play count
        // (RemotePlayCounts) is merged in either way, real file or placeholder -
        // see MergeRemotePlayCounts. Never replaces (or removes) a track this
        // device already has a real, Path-backed copy of - a peer's manifest
        // omitting something is never evidence to touch the user's own file.
        //
        // A never-downloaded placeholder (Path == null) IS removed if it was
        // last known to come from sourceDeviceFingerprint specifically but that
        // peer's current manifest no longer mentions it - the server is this
        // placeholder's only reason to exist, so once the server stops
        // vouching for it there's nothing left backing it locally. Confirmed
        // necessary against a real duplicate: a duration-rounding fix changed
        // what SyncKey a track computes to, and without this the old,
        // now-unreachable placeholder just sat there forever as an orphan
        // alongside the new, correctly-keyed one. Scoped to
        // sourceDeviceFingerprint (not "any placeholder no longer mentioned")
        // so a placeholder left over from a previous pairing to a *different*
        // server - this method's caller only ever syncs one peer at a time,
        // see SyncRolePolicy - is never swept up by an unrelated sync.
        //
        // OriginDeviceFingerprint/OriginFileExtension/OriginAlbumArtId and
        // DateAdded are the exceptions to "never touches an already-known
        // track": this method's only caller (LibrarySyncService) is always a
        // device pulling from its one paired server over
        // /api/flower/v1/library - Flower's own protocol, the only one it
        // speaks - so the peer here is always Flower.Server, and
        // OriginDeviceFingerprint is always that server's own fingerprint (see LibrarySyncMapper.ToPlaceholderTrack). Recording
        // it even when this device already has its own real file for the same
        // track (matched by SyncKey, e.g. a song the user separately imported
        // on both devices) is what lets MobileMainViewModel's delete-downloaded-
        // file warning correctly tell "the paired Server also has this, safe to
        // delete and re-download later" apart from "no known peer has this,
        // deleting it is permanent" - without this, that distinction would only
        // ever be known for a track that started life as a placeholder here,
        // not one this device already had a file for before pairing. Pairing's
        // whole premise is the Client's library *view* mirroring the Server's
        // (see ServerPickerView's confirmation dialog), so the Server's
        // DateAdded should win for Recently Added parity too, real file or
        // placeholder alike.
        //
        // Returns how many tracks were pruned, purely for the caller's own
        // logging (see LibrarySyncService.SyncWithAsync) - visibility that
        // would have made the bug this was built to fix obvious immediately
        // instead of needing a manual device-log investigation.
        //
        // starBaseline is which of the source's tracks it said were starred
        // the last time this device and it agreed - see MergeStar. Null when
        // there has never been a pull from it, in which case its stars win.
        //
        // resumeBaseline is, by the source's id, the resume position it last
        // served - see MergePlaybackOptions. Null the same way, with the same
        // answer.
        //
        // ownersDevice is true on a device the source made an admin - one of
        // the owner's own, as against a guest's. Two things follow from it.
        //
        // It keeps whichever Date Added is older instead of taking the
        // source's, and the push that follows the pull tells the source (see
        // ApplyReportedOwnerState). The owner's desktop has usually known a
        // song for longer than a server that scanned the same folder last
        // month, and "when did this enter my library" has one right answer
        // across the owner's devices - the earliest. Every other device
        // mirrors the source, as before.
        //
        // And a song the source says was removed leaves this library too, even
        // where this device has a file of its own for it - see removedAtSource.
        //
        // removedAtSource is the source's ids for the songs removed from its
        // library on purpose (LibrarySyncManifestDto.Removed). A file here that
        // was a copy of one is taken out of this library and set aside: off the
        // list, kept on disk and kept out of scans, exactly as "Remove from
        // Library" leaves a file, until Settings' Removed Songs restores it or
        // deletes it. Always for a download, which was the source's song lent;
        // for a file this device imported itself only when it is the owner's,
        // since a guest's own copy is not the owner's to take away.
        //
        // fileWork collects the songs this device has a *file* of whose copy at
        // the source has changed in a way this one should follow: newer tags
        // (Track.TagEdits), newer artwork (Track.ArtEditedAt), a file that
        // moved. They are handed back rather than applied, because applying
        // them means writing, moving or fetching a file, and files are the
        // caller's business (see LibrarySyncService, and ApplySyncedTags for
        // the library's half). A placeholder has no file and is simply
        // refreshed, here.
        //
        // Deliberately not driven by a song merely being absent from the
        // catalog. A server whose music folder failed to mount lists nothing,
        // and "the catalog is empty" must not be read by every device as an
        // instruction to drop its files. Absent and not named is the old case
        // below: the file stays and stops being vouched for.
        public int MergeSyncedTracks(
            string sourceDeviceFingerprint, IReadOnlyList<Track> incoming, IReadOnlySet<string>? starBaseline = null,
            bool ownersDevice = false, IReadOnlySet<string>? removedAtSource = null,
            SyncedFileWork? fileWork = null, IReadOnlyDictionary<string, TimeSpan?>? resumeBaseline = null)
        {
            int removedCount;
            HashSet<Guid> removedOnPurpose;
            bool reshaped;
            Dictionary<Track, TrackChange> changed;
            TrackChange inPlace;
            lock (_lock)
            {
                // Unpaired while this catalog was on its way: its songs would
                // be placeholders nothing can play. Under the lock that
                // RemoveTracksFromOrigin takes, so one runs wholly before the
                // other.
                if (IsOriginPaired is { } paired && !paired(sourceDeviceFingerprint))
                    return 0;

                var matches = SyncedTrackMatcher.Match(Tracks, sourceDeviceFingerprint, incoming);
                var claimed = new HashSet<Track>(ReferenceEqualityComparer.Instance);
                var newcomers = new List<Track>();

                // What the pull actually moved on the tracks this device
                // already had, by kind - see MergedTrackState. Most pulls move
                // a play count or two, or nothing at all. Those must not cost
                // a rewrite of every row and a rebuild of every list, which is
                // what they did.
                changed = new Dictionary<Track, TrackChange>(ReferenceEqualityComparer.Instance);

                var merged = new List<Track>(Tracks);
                for (var i = 0; i < incoming.Count; i++)
                {
                    var remote = incoming[i];
                    if (matches[i] is { } existing)
                    {
                        claimed.Add(existing);
                        var before = MergedTrackState.Of(existing);

                        // The source's file is somewhere new since the last
                        // pull. Noted before the line below forgets where it
                        // was - a first match has no "was", and is not a move.
                        if (existing is { Path: not null, OriginRelativePath: { } was }
                            && existing.OriginTrackId == remote.OriginTrackId
                            && remote.OriginRelativePath is { } now && was != now
                            // Another kind of file is a new version, and is fetched.
                            && string.Equals(System.IO.Path.GetExtension(was), System.IO.Path.GetExtension(now), StringComparison.OrdinalIgnoreCase))
                        {
                            fileWork?.Moved.Add((existing, was, now));
                        }

                        existing.OriginDeviceFingerprint = remote.OriginDeviceFingerprint;
                        existing.OriginTrackId = remote.OriginTrackId;
                        existing.OriginFileExtension = remote.OriginFileExtension;
                        existing.OriginRelativePath = remote.OriginRelativePath;
                        existing.OriginAlbumArtId = remote.OriginAlbumArtId;
                        existing.WithdrawnTrackId = null;
                        if (!ownersDevice || remote.DateAdded < existing.DateAdded)
                            existing.DateAdded = remote.DateAdded;
                        // A whole new file settles the other two: it has the
                        // tags and the picture in it. A placeholder has no
                        // file to replace and goes on to be refreshed.
                        if (existing.Path != null
                            && remote.FileReplacedAt is { } replacedAt
                            && (existing.FileReplacedAt is not { } have || replacedAt > have))
                        {
                            fileWork?.NewerFile.Add((existing, remote));
                        }
                        else
                        {
                            MergeArt(existing, remote, ownersDevice, fileWork);
                            MergeTags(existing, remote, ownersDevice, fileWork);
                        }
                        MergeListening(existing, remote, resumeBaseline);
                        MergeStar(existing, remote, starBaseline);

                        if (before.ChangesTo(MergedTrackState.Of(existing)) is not 0 and var change)
                            changed[existing] = changed.GetValueOrDefault(existing) | change;
                        continue; // Already known locally, real file or placeholder - only
                                  // the bookkeeping above needed updating, not a whole new Track.
                    }

                    merged.Add(remote);
                    claimed.Add(remote);
                    newcomers.Add(remote);
                }

                // A song this device has had before and no longer has a file
                // for - one whose drive is unplugged, say - comes back as the
                // source's placeholder with the id and the plays it had here,
                // so the playlists holding it never notice it left. Whatever
                // was still owed to the source about it is dropped with the
                // record: the source evidently still has the song, and the
                // user can see that it does.
                var revived = ReviveRemovedAsPlaceholders(newcomers, merged, sourceDeviceFingerprint, ownersDevice);
                SettleRevived(revived);

                // Whatever of this source's the pull did not account for. A
                // placeholder goes: the source was its only reason to exist. A
                // real file stays - it is this device's own - but stops
                // claiming the source has a copy, which it used to go on
                // claiming indefinitely: the phone's delete-a-download warning
                // then called deleting it reversible, of a song the server no
                // longer had. It is also marked as withdrawn, so an admin
                // device does not answer a removal by uploading its own copy
                // back - see Track.WithdrawnByOrigin.
                var stale = new HashSet<Track>(ReferenceEqualityComparer.Instance);
                var setAside = new List<Track>();
                foreach (var track in merged)
                {
                    if (track.OriginDeviceFingerprint != sourceDeviceFingerprint || claimed.Contains(track))
                        continue;

                    if (track.Path == null)
                    {
                        stale.Add(track);
                    }
                    else if ((ownersDevice || track.IsLocallyDownloaded)
                             && track.OriginTrackId is { } originId && removedAtSource?.Contains(originId) == true)
                    {
                        stale.Add(track);
                        setAside.Add(track);
                    }
                    else
                    {
                        Withdraw(track);
                        changed[track] = changed.GetValueOrDefault(track) | TrackChange.Origin;
                    }
                }
                removedCount = stale.Count;
                removedOnPurpose = stale
                    .Where(t => t.OriginTrackId is { } id && removedAtSource?.Contains(id) == true)
                    .Select(t => t.Id)
                    .ToHashSet();

                // Songs arriving or leaving reshape the library, and so does a
                // change to where a song comes from (what can be downloaded,
                // what deleting a file costs) or when it was added (Recently
                // Added, and a sort): rare, and every list has to hear it.
                // Anything else a pull moves is a row or two - see below.
                inPlace = changed.Values.Aggregate((TrackChange)0, (all, change) => all | change);
                reshaped = newcomers.Count > 0 || stale.Count > 0
                    || (inPlace & (TrackChange.Origin | TrackChange.DateAdded)) != 0;

                if (reshaped)
                {
                    merged.RemoveAll(stale.Contains);

                    // Removed there, so removed here: on record like any other
                    // removal, and the files left where they are, out of every
                    // scan's reach.
                    RememberRemoved(setAside, owedToOrigin: false, deliberate: true);
                    ExcludePaths(setAside.Select(t => t.Path!).ToList());

                    Tracks = merged;
                    InvalidateIndexes();
                    RebindPlaylistTracks();

                    // See UpdateTracks - same write, same reason for being under
                    // the lock. Without it a merge only lived in memory, and a
                    // relaunched app (mobile has no always-on background process)
                    // lost every not-yet-downloaded placeholder learned this way.
                    Persist(() => _store!.ReplaceAll(Tracks));
                }
                else if (changed.Count > 0)
                {
                    // Tracks is untouched, so nothing is rebound; only what
                    // moved is written, and the snapshot is thrown away only
                    // when a placeholder's tags moved.
                    BumpTokensFor(changed);
                    Persist(() => _store!.UpsertMany(changed.Keys));
                }
            }

            RaiseTracksRemovedOnPurpose(removedOnPurpose);
            PutBackPlaylistEntries();

            // An in-place change is announced as Remote, like every other
            // change that arrived from somewhere else: nothing in it is this
            // device's to report back.
            if (reshaped)
                LibraryChanged?.Invoke(this, EventArgs.Empty);
            else if (changed.Count > 0)
                RaiseTrackChanged(changed.Keys.ToList(), inPlace, ChangeSource.Remote);
            return removedCount;
        }

        // The listening half of a pull, on a song this device already has
        // from that source: what MergeSyncedTracks applies of it, and all that
        // MergeSyncedListening applies.
        private static void MergeListening(
            Track existing, Track remote, IReadOnlyDictionary<string, TimeSpan?>? resumeBaseline)
        {
            MergeRemotePlayCounts(existing, remote.RemotePlayCounts);
            // The higher of this device's and the library's Music.app count, so
            // every device settles on the highest any admin device read - see
            // TrackDto.ImportedPlayCount.
            existing.ImportedPlayCount = Math.Max(existing.ImportedPlayCount, remote.ImportedPlayCount);
            // Skips by the same two rules as plays.
            MergeRemoteSkipCounts(existing, remote.RemoteSkipCounts);
            existing.ImportedSkipCount = Math.Max(existing.ImportedSkipCount, remote.ImportedSkipCount);
            // Before MergeLastPlayed: which side played last is what decides
            // the options, and that has to be read before the server's date is
            // taken.
            MergePlaybackOptions(existing, remote, resumeBaseline);
            MergeLastPlayed(existing, remote);
        }

        // A GET /listening answer (ListeningChangesDto), applied to the songs
        // this device already has from that source by the rules a whole pull
        // applies to them (MergeListening) - so a device that follows a
        // server's plays this way ends up where re-reading its catalog would
        // have put it, at the cost of a few songs instead of all of them. See
        // ListeningToken.
        //
        // incoming is what LibrarySyncMapper.ToListeningTrack makes of each
        // song: the listening fields and the source's id, nothing else. A song
        // this device has nothing for from that source is skipped: a song
        // arriving moves the catalog token, and the whole pull that follows
        // brings it.
        //
        // Returns how many tracks moved.
        public int MergeSyncedListening(
            string sourceDeviceFingerprint, IReadOnlyList<Track> incoming,
            IReadOnlyDictionary<string, TimeSpan?>? resumeBaseline = null)
        {
            var changed = new Dictionary<Track, TrackChange>(ReferenceEqualityComparer.Instance);
            TrackChange inPlace;
            lock (_lock)
            {
                var bySourceId = new Dictionary<string, Track>(StringComparer.Ordinal);
                foreach (var track in Tracks)
                {
                    if (track.OriginDeviceFingerprint == sourceDeviceFingerprint && track.OriginTrackId is { } id)
                        bySourceId.TryAdd(id, track);
                }

                foreach (var remote in incoming)
                {
                    if (remote.OriginTrackId is not { } id || !bySourceId.TryGetValue(id, out var existing))
                        continue;

                    var before = MergedTrackState.Of(existing);
                    MergeListening(existing, remote, resumeBaseline);
                    if (before.ChangesTo(MergedTrackState.Of(existing)) is not 0 and var change)
                        changed[existing] = changed.GetValueOrDefault(existing) | change;
                }

                if (changed.Count == 0)
                    return 0;

                inPlace = changed.Values.Aggregate((TrackChange)0, (all, change) => all | change);
                BumpTokensFor(changed);
                Persist(() => _store!.UpsertMany(changed.Keys));
            }

            // Remote, like the rest of a pull: nothing in it is this device's
            // to report back.
            RaiseTrackChanged(changed.Keys.ToList(), inPlace, ChangeSource.Remote);
            return changed.Count;
        }

        // The source stopped listing this device's file. Which song of its it
        // was is kept, and so is whether the file had changed since it was
        // sent: the source may only have lost sight of its music folder.
        private static void Withdraw(Track track)
        {
            var (id, stamp, movedFrom) = (track.OriginTrackId, track.OriginFileStamp, track.MovedFromPath);
            ClearOrigin(track);
            track.WithdrawnTrackId = id ?? "";
            track.OriginFileStamp = stamp;
            track.MovedFromPath = movedFrom;
        }

        private static void ClearOrigin(Track track)
        {
            track.OriginDeviceFingerprint = null;
            track.OriginTrackId = null;
            track.OriginFileExtension = null;
            track.OriginRelativePath = null;
            track.OriginAlbumArtId = null;
            track.MovedFromPath = null;
            track.OriginFileStamp = null;
        }

        // A matched track kept its original metadata forever: the merge above
        // updated origin bookkeeping and play counts and then moved on, on the
        // reasoning that a SyncKey match means "already known". But SyncKey is
        // only Title|Artists|Album|rounded duration, so everything *outside* the
        // key was free to differ - and whatever this device first learned won
        // permanently, no matter what the origin said later.
        //
        // That is what made carrying AlbumArtists/IsCompilation over the wire
        // (see TrackDto.DisplayAlbumArtist) look like it had no effect: every
        // already-synced track matched by key, so the newly-populated fields
        // arrived and were dropped on the floor. It also means a retag on the
        // origin device never propagated at all.
        //
        // Placeholders only. A track with a Path is a real local file, and its
        // tags belong to whatever the importer last read off that file - letting
        // a peer's copy overwrite them would fight the next rescan, which would
        // just put the local values back. A placeholder has no local file and no
        // such authority: the origin device is the only source its metadata can
        // possibly come from.
        //
        // Restricted to the fields TrackDto actually carries (see
        // LibrarySyncMapper.ToPlaceholderTrack) rather than every tag on Track -
        // copying a field the wire never filled would blank out good data with a
        // default.
        //
        // All but the tags edited here that the source has not got yet: they
        // are on their way up, and would otherwise vanish until they arrive.
        private static void RefreshPlaceholderMetadata(Track existing, Track remote, bool ownersDevice)
        {
            if (existing.Path != null)
                return;

            var mine = ownersDevice ? existing.TagEdits.NewerThan(remote.TagEdits) : TrackTagFieldSet.None;
            var kept = mine == TrackTagFieldSet.None ? null : TrackTags.Of(existing);
            var keptDates = kept == null ? TagEdits.None : existing.TagEdits.Only(mine);

            // Extended catalog metadata is independent of edits. An absent
            // Tags object leaves fields an older/partial catalog did not send
            // alone. Unedited catalogs omit lyrics, so preserve those too.
            if (remote.TagsEditedAt != null)
                TrackTags.ApplyTo(existing, TrackTags.Of(remote));
            else if (remote.HasCatalogMetadata)
                TrackTags.ApplyTo(existing, TrackTags.Of(remote), TrackTagFieldSet.All & ~TrackTagFieldSet.Lyrics);
            existing.TagEdits = remote.TagEdits.With(keptDates);
            existing.TagFieldsToSend &= mine;
            existing.ArtEditedAt = remote.ArtEditedAt;
            existing.FileReplacedAt = remote.FileReplacedAt;

            // The key fields too, which a SyncKey match proves agree but a
            // match on the server's own id does not: that is how a title
            // fixed on the server reaches a placeholder that keeps its Id,
            // its playlist entries and its plays.
            existing.Title = remote.Title;
            existing.Artists = remote.Artists;
            existing.Album = remote.Album;
            existing.Duration = remote.Duration;
            existing.AlbumArtists = remote.AlbumArtists;
            existing.IsCompilation = remote.IsCompilation;
            existing.Genre = remote.Genre;
            existing.Year = remote.Year;
            existing.TrackNumber = remote.TrackNumber;
            existing.DiscNumber = remote.DiscNumber;
            existing.DiscCount = remote.DiscCount;
            existing.Bitrate = remote.Bitrate;
            existing.SampleRate = remote.SampleRate;
            existing.Channels = remote.Channels;
            existing.BitsPerSample = remote.BitsPerSample;
            existing.Codec = remote.Codec;
            existing.EncoderProfile = remote.EncoderProfile;
            existing.ArtWidth = remote.ArtWidth;
            existing.ArtHeight = remote.ArtHeight;
            // Never a placeholder's (Track.ArtHash). Cleared for one an older
            // Track Info stamped, which outlived the size the catalog corrected.
            existing.ArtHash = null;
            existing.TitleSort = remote.TitleSort;
            existing.ArtistsSort = remote.ArtistsSort;
            existing.AlbumSort = remote.AlbumSort;
            existing.ComposersSort = remote.ComposersSort;

            if (kept != null)
                TrackTags.ApplyTo(existing, kept, mine);
        }

        // Whose tags a matched song ends up with. The newest edit of each tag
        // wins (Track.TagEdits), and "never edited" is older than any edit.
        //
        // Editing a server's song is an owner's act, so there are two kinds of
        // device and they read the dates differently.
        //
        //  - An owner's device may have an edit of its own that the source has
        //    not heard yet. A tag whose date here is the newer one is left
        //    alone: the edit is on its way up
        //    (LibraryMirrorService.PushTagEditsAsync), and refreshing it from
        //    the catalog now would undo it on screen until the push lands.
        //  - Any other device has no edits of the source's songs to protect -
        //    it is not allowed to make one - so whatever the source says an
        //    owner edited is simply what the song's tags are.
        //
        // A placeholder is refreshed here. A file is handed back to the caller
        // to be written, and only when the source really has an edit: a song
        // nobody has edited keeps whatever its file's last scan read, on every
        // device, so pairing rewrites nothing.
        private static void MergeTags(Track existing, Track remote, bool ownersDevice, SyncedFileWork? fileWork)
        {
            if (existing.Path == null)
                RefreshPlaceholderMetadata(existing, remote, ownersDevice);
            else if (TagsToTake(existing, remote, ownersDevice) != TrackTagFieldSet.None)
                fileWork?.NewerTags.Add((existing, remote));
        }

        // Which of a song's tags this device should have from the source.
        public static TrackTagFieldSet TagsToTake(Track existing, Track remote, bool ownersDevice) =>
            ownersDevice ? remote.TagEdits.NewerThan(existing.TagEdits) : remote.TagEdits.DatedOtherThan(existing.TagEdits);

        // The artwork counterpart, by the same reading of the same kind of
        // date. Before MergeTags, which for a placeholder overwrites the date
        // this compares.
        private static void MergeArt(Track existing, Track remote, bool ownersDevice, SyncedFileWork? fileWork)
        {
            var mineIsNewer = ownersDevice
                              && existing.ArtEditedAt is { } mine
                              && (remote.ArtEditedAt is not { } theirs || mine > theirs);
            if (mineIsNewer || remote.ArtEditedAt == null || existing.ArtEditedAt == remote.ArtEditedAt)
                return;

            if (existing.Path == null)
                fileWork?.StaleArt.Add(existing);
            else
                fileWork?.NewerArt.Add((existing, remote));
        }

        // The per-track playback options (see Track's section of that name),
        // which unlike everything above apply to a real local file just as much
        // as to a placeholder - the point of syncing them is that a podcast
        // half-listened-to on the desktop resumes in the right place on the
        // phone, and the phone usually has the file.
        //
        // "Whoever played it last wins", not per-field max or "origin always
        // wins": a resume position is not a counter, and going *backwards* in a
        // file is a normal thing to do, so max is meaningless here. The device
        // that played the track most recently is the one whose idea of where it
        // got to is worth having, and the three settings ride along with it so
        // one sitting's worth of state stays internally consistent.
        //
        // A tie, or neither side ever having played it, goes to the origin. Its
        // library is what the pairing exists to mirror (see the notes on
        // DateAdded above), and this is a one-directional pull: the client has
        // no way to push its own answer back, so preferring the local one would
        // just mean the two never converge. What that costs is real and worth
        // naming, though it is now a window rather than a standing rule: a
        // client pushes the three settings on their own (see
        // MergeReportedTrackState, and LibrarySyncService's five-second tick),
        // so a change made on the phone is normally already the server's answer
        // by the time the next pull restates it. What is left is the race - a
        // pull landing between the edit and the tick that would have carried
        // it - and losing that race costs one setting on one track, which is
        // the cheaper end of the trade against giving up server-to-client
        // propagation of these entirely.
        //
        // Except for the position within a listen both sides agree on. A
        // listen only moves LastPlayedAt when it is counted, so a podcast
        // paused here and not yet reported ties with the server's copy - and
        // a tie handed to the origin put back the position the server had
        // before the pause. So, the way MergeStar settles a star: a position
        // the server has not moved since it last said it (resumeBaseline),
        // that this device's differs from, is this device's own and on its
        // way up, and is kept for the push that follows.
        private static void MergePlaybackOptions(
            Track existing, Track remote, IReadOnlyDictionary<string, TimeSpan?>? resumeBaseline)
        {
            if (existing.LastPlayedAt is { } mine && (remote.LastPlayedAt is not { } theirs || mine > theirs))
                return;

            var ownUnreportedPosition =
                existing.LastPlayedAt == remote.LastPlayedAt
                && remote.OriginTrackId is { } id
                && resumeBaseline != null
                && resumeBaseline.TryGetValue(id, out var served)
                && served == remote.ResumePosition
                && existing.ResumePosition != served;

            existing.RememberPlaybackPosition = remote.RememberPlaybackPosition;
            if (!ownUnreportedPosition)
                existing.ResumePosition = remote.ResumePosition;
            existing.IgnoreWhenShuffling = remote.IgnoreWhenShuffling;
            existing.VolumeAdjustment = remote.VolumeAdjustment;
        }

        // A listen somewhere else. This used to be missing: a pull merged the
        // play *count* of a track this device already had and left its date
        // wherever the first pull had put it, so a song played on the desktop
        // gained a play on the phone and stayed out of its History - 71 tracks
        // on a real phone, 47 of them "never played". Forward only, the same
        // high-water mark the server keeps (ApplyReportedOwnerState): a later
        // listen of this device's own is on its way up, not something for a
        // pull to walk back.
        private static void MergeLastPlayed(Track existing, Track remote)
        {
            if (remote.LastPlayedAt is { } theirs && (existing.LastPlayedAt is not { } mine || theirs > mine))
                existing.LastPlayedAt = theirs;
        }

        // A three-way merge, because a star is a toggle and has nothing to
        // order two values by. The baseline is what the server said last
        // time: if it says something else now, the server moved and its value
        // wins; if not, any difference is this device's own, not yet reported,
        // and is kept for the push that follows the pull to carry up.
        //
        // Taking neither, which is what this used to do, was worse than taking
        // either. The push compares this device's value against what the
        // server just served, so a star set on the desktop or in the browser
        // read as a local unstar here and was reported back as one - an admin
        // phone quietly undoing every star made anywhere else.
        private static void MergeStar(Track existing, Track remote, IReadOnlySet<string>? starBaseline)
        {
            if (existing.Starred == remote.Starred)
                return;

            var serverMoved = starBaseline is null
                || remote.OriginTrackId is not { } id
                || starBaseline.Contains(id) != remote.Starred;
            if (!serverMoved)
                return;

            existing.Starred = remote.Starred;
        }

        // Everything MergeSyncedTracks can move on a track this device already
        // has, read before the merge and again after it, so the merge can tell
        // "nothing moved" from "a play count moved" from "the library changed
        // shape" without each Merge* helper having to report what it did.
        //
        // The remote counts are compared by size and total rather than entry
        // by entry: MergeRemotePlayCounts only adds devices and raises counts,
        // so either one moving is exactly the count map having changed. Tags
        // are read only off a placeholder, the one kind of track a pull
        // retags (RefreshPlaceholderMetadata) - a file's tags change through
        // SyncedFileWork, written by the caller after this returns.
        private readonly record struct MergedTrackState(
            string? OriginDeviceFingerprint, string? OriginTrackId, string? OriginFileExtension,
            string? OriginRelativePath, string? OriginAlbumArtId, string? WithdrawnTrackId,
            DateTimeOffset DateAdded,
            int RemoteCountDevices, long RemoteCountTotal, int ImportedPlayCount,
            int RemoteSkipDevices, long RemoteSkipTotal, int ImportedSkipCount,
            DateTimeOffset? LastPlayedAt,
            bool Starred,
            bool RememberPlaybackPosition, TimeSpan? ResumePosition, bool IgnoreWhenShuffling, int VolumeAdjustment,
            TrackTagsDto? PlaceholderTags, TimeSpan Duration, int Bitrate, int SampleRate, int Channels,
            int BitsPerSample, string? Codec, string? EncoderProfile,
            TagEdits TagEdits, DateTimeOffset? ArtEditedAt, DateTimeOffset? FileReplacedAt,
            int ArtWidth, int ArtHeight, string? ArtHash)
        {
            public static MergedTrackState Of(Track track)
            {
                long total = 0;
                foreach (var count in track.RemotePlayCounts.Values)
                    total += count;
                long skips = 0;
                foreach (var count in track.RemoteSkipCounts.Values)
                    skips += count;

                return new MergedTrackState(
                    track.OriginDeviceFingerprint, track.OriginTrackId, track.OriginFileExtension,
                    track.OriginRelativePath, track.OriginAlbumArtId, track.WithdrawnTrackId,
                    track.DateAdded,
                    track.RemotePlayCounts.Count, total, track.ImportedPlayCount,
                    track.RemoteSkipCounts.Count, skips, track.ImportedSkipCount,
                    track.LastPlayedAt,
                    track.Starred,
                    track.RememberPlaybackPosition, track.ResumePosition, track.IgnoreWhenShuffling, track.VolumeAdjustment,
                    track.Path == null ? TrackTags.Of(track) : null, track.Duration, track.Bitrate, track.SampleRate,
                    track.Channels, track.BitsPerSample, track.Codec, track.EncoderProfile,
                    track.TagEdits, track.ArtEditedAt, track.FileReplacedAt,
                    track.ArtWidth, track.ArtHeight, track.ArtHash);
            }

            // Which kinds of change separate this state from `after`; zero for
            // none.
            public TrackChange ChangesTo(MergedTrackState after)
            {
                TrackChange change = 0;
                if ((OriginDeviceFingerprint, OriginTrackId, OriginFileExtension, OriginRelativePath, OriginAlbumArtId, WithdrawnTrackId)
                    != (after.OriginDeviceFingerprint, after.OriginTrackId, after.OriginFileExtension, after.OriginRelativePath, after.OriginAlbumArtId, after.WithdrawnTrackId))
                    change |= TrackChange.Origin;
                if (DateAdded != after.DateAdded)
                    change |= TrackChange.DateAdded;
                if ((RemoteCountDevices, RemoteCountTotal, ImportedPlayCount) != (after.RemoteCountDevices, after.RemoteCountTotal, after.ImportedPlayCount))
                    change |= TrackChange.PlayFinished;
                if ((RemoteSkipDevices, RemoteSkipTotal, ImportedSkipCount) != (after.RemoteSkipDevices, after.RemoteSkipTotal, after.ImportedSkipCount))
                    change |= TrackChange.Skipped;
                if (LastPlayedAt != after.LastPlayedAt)
                    change |= TrackChange.LastPlayed;
                if (Starred != after.Starred)
                    change |= TrackChange.Starred;
                if ((RememberPlaybackPosition, IgnoreWhenShuffling, VolumeAdjustment) != (after.RememberPlaybackPosition, after.IgnoreWhenShuffling, after.VolumeAdjustment))
                    change |= TrackChange.Options;
                if (ResumePosition != after.ResumePosition)
                    change |= TrackChange.ResumePosition;
                if (PlaceholderTags != after.PlaceholderTags
                    || (Duration, Bitrate, SampleRate, Channels, BitsPerSample, Codec, EncoderProfile, TagEdits, FileReplacedAt)
                    != (after.Duration, after.Bitrate, after.SampleRate, after.Channels, after.BitsPerSample, after.Codec, after.EncoderProfile, after.TagEdits, after.FileReplacedAt))
                    change |= TrackChange.Tags;
                if ((ArtEditedAt, ArtWidth, ArtHeight, ArtHash) != (after.ArtEditedAt, after.ArtWidth, after.ArtHeight, after.ArtHash))
                    change |= TrackChange.Artwork;
                return change;
            }
        }

        // Per-key max, not overwrite - see Track.RemotePlayCounts' own doc
        // comment: a device's own reported count only ever grows, so this is
        // safe to apply repeatedly, in any order, including a report relayed
        // through a third device rather than learned directly from its origin.
        private static void MergeRemotePlayCounts(Track existing, Dictionary<string, int> incoming) =>
            MergeCounts(existing.RemotePlayCounts, incoming);

        // Track.RemoteSkipCounts, by the same rule as the plays above.
        private static void MergeRemoteSkipCounts(Track existing, Dictionary<string, int> incoming) =>
            MergeCounts(existing.RemoteSkipCounts, incoming);

        private static void MergeCounts(Dictionary<string, int> into, Dictionary<string, int> incoming)
        {
            foreach (var (fingerprint, count) in incoming)
                into[fingerprint] = Math.Max(into.GetValueOrDefault(fingerprint), count);
        }

        // Atomically resolves whichever Track object currently represents
        // playedTrack.Path in the library and increments its PlayCount, under the
        // same lock UpdateTracks uses - so this can never race a concurrent rescan
        // the way a plain "find in Tracks, then increment" from the caller could
        // (see the comment on _lock above). playedTrack itself is the fallback for
        // tracks with no Path. Returns the object that was actually incremented,
        // since it may not be playedTrack.
        //
        // Stamps LastPlayedAt in the same step: a play is one event, counted
        // once it has been heard (ListenMeter), and a song is never "last
        // played" without having been played. They used to be two - the stamp
        // at play-start, the count once heard - so a song started and skipped
        // sat in History and in a "Plays is 0" smart playlist at once.
        public Track IncrementPlayCount(Track playedTrack)
        {
            var current = StampLastPlayed(BumpPlayCount(playedTrack));
            Persist(() => _store!.UpdateStats(current));
            RaiseTrackChanged([current], TrackChange.Plays);
            return current;
        }

        private Track BumpPlayCount(Track playedTrack)
        {
            Track current;
            int newCount;
            lock (_lock)
            {
                current = ResolveCurrent(playedTrack);
                current.PlayCount++;
                newCount = current.PlayCount;
                BumpListening(current);
            }

            // Outside the lock deliberately: formatting a message and handing it
            // to three sinks is not work that belongs in a section every rescan
            // and every concurrent play contends on. Read from the local copy
            // rather than `current` for the same reason - once the lock is
            // released, another play may already have bumped it again, and this
            // line should report the increment it is actually about.
            _logger.LogTrace("PlayCount incremented to {NewCount} for {Title}", newCount, current.Title);
            return current;
        }

        // A skip on this device (see Track.SkipCount): IncrementPlayCount's
        // resolve-under-lock and one stats write, without the LastPlayedAt
        // stamp - a song skipped was not played.
        public Track IncrementSkipCount(Track skippedTrack)
        {
            var current = BumpSkipCount(skippedTrack);
            Persist(() => _store!.UpdateStats(current));
            RaiseTrackChanged([current], TrackChange.Skipped);
            return current;
        }

        private Track BumpSkipCount(Track skippedTrack)
        {
            lock (_lock)
            {
                var current = ResolveCurrent(skippedTrack);
                current.SkipCount++;
                BumpListening(current);
                return current;
            }
        }

        // Whichever Track object currently represents playedTrack's file.
        // Callers must already hold _lock - the returned reference is only
        // meaningful for as long as Tracks isn't swapped underneath it, which
        // is the whole reason IncrementPlayCount/RecordPlayed mutate inside the
        // lock rather than resolving and returning first.
        private Track ResolveCurrent(Track playedTrack)
        {
            // By identity first, because a Path is not one. The browser head
            // plays a *clone* of the queued track carrying a minted stream URL
            // in Path (see PlaylistControlViewModel.ResolveForPlaybackAsync),
            // and that URL matches nothing in the path index - so resolving by
            // path alone silently fell through to the clone and every play a
            // tab made was counted onto a throwaway object that was discarded
            // at the next track change. Clone() keeps Id for exactly this kind
            // of reason.
            if (Snapshot.ById.GetValueOrDefault(playedTrack.Id) is { } byId)
                return byId;

            // Still by path as well. A rescan builds a new Track for every
            // file but carries each one's Id over (CarryForwardMutableState,
            // RescanCarryForwardGuardTests), so the id lookup above already
            // finds a pre-rescan reference; the path is for a Track whose Id
            // the library never issued, matched by the file it names.
            if (playedTrack.Path == null)
                return playedTrack;

            return PathIndex().TryGetValue(playedTrack.Path, out var current) ? current : playedTrack;
        }

        // The song whose file this is, if there is one.
        public Track? FindByPath(string path)
        {
            lock (_lock)
                return PathIndex().GetValueOrDefault(path);
        }

        // Called under _lock, but invalidated by NotifyTracksChanged without
        // it, so tagged by generation like Snapshot and for the same reason.
        private Dictionary<string, Track> PathIndex()
        {
            var generation = Volatile.Read(ref _indexGeneration);
            if (Volatile.Read(ref _byPath) is { } cached && cached.Generation == generation)
                return cached.Index;

            var built = BuildPathIndex();
            Volatile.Write(ref _byPath, new Built<Dictionary<string, Track>>(generation, built));
            return built;
        }

        // First match wins, matching the FirstOrDefault this replaced: two
        // library entries for the same path is not supposed to happen, but if
        // it does, incrementing a consistent one of them beats throwing.
        private Dictionary<string, Track> BuildPathIndex()
        {
            var index = new Dictionary<string, Track>(Tracks.Count, PathRules);
            foreach (var track in Tracks)
            {
                if (track.Path != null)
                    index.TryAdd(track.Path, track);
            }

            return index;
        }

        // Callers must hold _lock, except NotifyTracksChanged and
        // NotifyLibraryChanged - see the former.
        private void InvalidateIndexes()
        {
            Interlocked.Increment(ref _indexGeneration);
            BumpChangeToken();
        }

        // For in-place changes to tracks already in Tracks: the indexes go only
        // for a change that can move what they key on, the catalog token moves
        // for anything but listening, and the listening token for the tracks
        // whose listening moved - see ListeningToken.
        private void BumpTokensFor(IReadOnlyDictionary<Track, TrackChange> changes)
        {
            var all = changes.Values.Aggregate((TrackChange)0, (sum, change) => sum | change);
            if ((all & TrackChange.Reshaping) != 0)
                InvalidateIndexes();
            else if ((all & ~TrackChange.Listening) != 0)
                BumpChangeToken();

            var listened = changes.Where(kv => (kv.Value & TrackChange.Listening) != 0).Select(kv => kv.Key).ToList();
            if (listened.Count > 0)
                BumpListening(listened);
        }

        // Resolves whichever Track object currently represents playedTrack and
        // stamps LastPlayedAt to now, under the lock for the same reason
        // BumpPlayCount takes it (a concurrent rescan replacing Tracks
        // mid-flight).
        private Track StampLastPlayed(Track playedTrack)
        {
            lock (_lock)
            {
                var current = ResolveCurrent(playedTrack);
                current.LastPlayedAt = DateTimeOffset.UtcNow;
                BumpListening(current);
                return current;
            }
        }

        // Where a track was left off, for the tracks that ask to be resumed
        // rather than restarted (see Track.RememberPlaybackPosition). Null
        // clears it, which is what finishing a track does.
        //
        // Same resolve-under-lock pattern as RecordPlayed above and for the
        // same reason. Announced, as TrackChange.ResumePosition: a paired
        // server should hear where a podcast was put down without waiting for
        // anything else to happen. It fires on every pause and every track
        // change, which is why no subscriber rebuilds anything for it. Not
        // indexed, so no snapshot is thrown away - only the listening token
        // moves, since the manifest carries the position.
        public Track RecordResumePosition(Track track, TimeSpan? position)
        {
            Track current;
            lock (_lock)
            {
                current = ResolveCurrent(track);
                if (current.ResumePosition == position)
                    return current;

                current.ResumePosition = position;
                BumpListening(current);
            }

            Persist(() => _store!.Upsert(current));
            RaiseTrackChanged([current], TrackChange.ResumePosition);
            return current;
        }

        // Whichever Track a wire id names, or null. The id
        // vocabulary is the wire's, not this class's, which is why this
        // parses rather than taking a Guid: it is the boundary, and having
        // exactly one of them is the point (the playlist half has its own,
        // ResolveTracks below).
        public Track? Find(string? id) =>
            EntityId.FromWire(id) is { } parsed ? Snapshot.ById.GetValueOrDefault(parsed) : null;

        // A play that happened somewhere else, addressed by id - the browser
        // head reporting what it played back to the origin server that lent it
        // the track (see IPlayReporter).
        //
        // The count and the played-at stamp move together, as
        // IncrementPlayCount moves them on this device, in one stats write.
        //
        // Announced as Remote: the play happened on whatever reported it, and
        // that already knows.
        // Used by the server's durable event reporter. Stage on a copy, commit
        // the event id and count atomically, then publish in memory. A storage
        // failure escapes to the HTTP caller and leaves the event retryable.
        public bool RecordPlayEvent(PlayEventDto play, string fingerprint, bool callerIsAdmin,
            DateTimeOffset now, Func<Track, bool> commit)
        {
            if (string.IsNullOrEmpty(fingerprint))
                return false;
            Track changed;
            lock (_lock)
            {
                if (Find(play.TrackId) is not { } current)
                    return false;
                var updated = current.Clone();
                if (callerIsAdmin)
                {
                    if (play.Skipped)
                        updated.SkipCount++;
                    else
                    {
                        updated.PlayCount++;
                        updated.LastPlayedAt = now;
                    }
                }
                else
                {
                    var counts = play.Skipped ? updated.RemoteSkipCounts : updated.RemotePlayCounts;
                    counts[fingerprint] = counts.GetValueOrDefault(fingerprint) + 1;
                }
                if (!commit(updated))
                    return false;

                current.PlayCount = updated.PlayCount;
                current.SkipCount = updated.SkipCount;
                current.LastPlayedAt = updated.LastPlayedAt;
                current.RemotePlayCounts = updated.RemotePlayCounts;
                current.RemoteSkipCounts = updated.RemoteSkipCounts;
                BumpListening(current);
                changed = current;
            }
            var change = play.Skipped ? TrackChange.Skipped : callerIsAdmin ? TrackChange.Plays : TrackChange.PlayFinished;
            RaiseTrackChanged([changed], change, ChangeSource.Remote);
            return true;
        }

        public bool RecordPlay(string? id)
        {
            if (Find(id) is not { } track)
                return false;

            var current = StampLastPlayed(BumpPlayCount(track));
            Persist(() => _store!.UpdateStats(current));

            RaiseTrackChanged([current], TrackChange.Plays, ChangeSource.Remote);
            return true;
        }

        // RecordPlay's counterpart for a play reported as an event by a device
        // that is not one of the owner's: a listener's browser tab. RecordPlay
        // writes this library's own PlayCount and LastPlayed, which is the
        // owner speaking for the library - a guest's tab doing that is the
        // hole docs/SECURITY.md step 1 closes. So the play is filed
        // where a guest's phone files its plays through /track-state: under
        // its own fingerprint in RemotePlayCounts, one more each time.
        //
        // A finished play only. A start moves nothing a guest may move - it
        // would stamp LastPlayed - so it is not a play here at all.
        public bool RecordPlayFor(string? id, string deviceFingerprint)
        {
            if (string.IsNullOrEmpty(deviceFingerprint))
                return false;

            Track played;
            lock (_lock)
            {
                if (Find(id) is not { } track)
                    return false;

                track.RemotePlayCounts[deviceFingerprint] = track.RemotePlayCounts.GetValueOrDefault(deviceFingerprint) + 1;
                // So an owner's device following GET /listening hears of it -
                // see MergeReportedTrackState.
                BumpListening(track);
                played = track;
            }

            // Upsert, for MergeReportedTrackState's reason: the remote counts
            // live in their own child table, which UpdateStats does not write.
            Persist(() => _store!.Upsert(played));
            RaiseTrackChanged([played], TrackChange.PlayFinished, ChangeSource.Remote);
            return true;
        }

        // RecordPlay's skip: a browser tab of the owner's reporting one, which
        // moves this library's own SkipCount.
        public bool RecordSkip(string? id)
        {
            if (Find(id) is not { } track)
                return false;

            var current = BumpSkipCount(track);
            Persist(() => _store!.UpdateStats(current));

            RaiseTrackChanged([current], TrackChange.Skipped, ChangeSource.Remote);
            return true;
        }

        // RecordPlayFor's skip, filed under the guest device that made it and
        // for the same reason.
        public bool RecordSkipFor(string? id, string deviceFingerprint)
        {
            if (string.IsNullOrEmpty(deviceFingerprint))
                return false;

            Track skipped;
            lock (_lock)
            {
                if (Find(id) is not { } track)
                    return false;

                track.RemoteSkipCounts[deviceFingerprint] = track.RemoteSkipCounts.GetValueOrDefault(deviceFingerprint) + 1;
                BumpListening(track);
                skipped = track;
            }

            Persist(() => _store!.Upsert(skipped));
            RaiseTrackChanged([skipped], TrackChange.Skipped, ChangeSource.Remote);
            return true;
        }

        // What another device knows about the tracks this one serves, stated
        // as that device's own current values rather than as the changes that
        // got there - see TrackStateDto, and Track.RemotePlayCounts for the
        // merge rule the count half is the receiving end of.
        //
        // The complement of RecordPlay above, and deliberately not the same
        // method. A browser tab has no durable storage, so its plays can only
        // be reported as events and can only be counted here, in this server's
        // own PlayCount. A paired desktop or phone does have it, so its plays
        // stay attributed to it: filed under its fingerprint, merged per-key by
        // max, and therefore safe to re-apply on every sync without any of the
        // event-id bookkeeping the tab path needs.
        //
        // deviceFingerprint is the one the caller's signature proved, never one
        // a request body claimed - a device may only ever report its own count.
        //
        // callerIsAdmin splits the report in two, and the split is the whole
        // reason this method has an authorization argument at all. The count is
        // additive and attributed, so any paired device may state its own.
        // Everything else is a single-valued field on this library's copy of
        // the track: applying it is not adding a fact, it is replacing the
        // library's answer, which is an owner's act. A non-admin's report still
        // lands - its count does - it just cannot restar or re-time the track
        // for everybody else.
        //
        // The three admin fields each get the rule that suits what they are,
        // rather than one blanket last-writer-wins:
        //
        //  - LastPlayedAt moves forward only. It is a high-water mark of "when
        //    was this last played, anywhere", and a device reporting a play
        //    older than one the server already knows about is not news.
        //  - ResumePosition rides with it, exactly as MergePlaybackOptions has
        //    it ride in the pulling direction: a resume position is not a
        //    counter, going backwards in a file is normal, and the device that
        //    played the track most recently is the one whose idea of where it
        //    got to is worth having - including a later report from that same
        //    sitting, which is how a pause reaches the server.
        //  - Starred is taken as stated. It is a toggle with no timestamp, so
        //    there is no ordering to compare and max is meaningless. What keeps this
        //    from being a clobber is on the client: it reports state only for
        //    tracks whose value differs from what this server last told it
        //    (see LibrarySyncService.UnreportedTrackState), so a star only
        //    crosses the wire when an admin actually moved it.
        //  - RememberPlaybackPosition, IgnoreWhenShuffling and VolumeAdjustment
        //    are taken as stated for the same reason, and used to ride with
        //    LastPlayedAt instead. That made them unreachable: they are per-track
        //    settings an owner edits in the track info window, not state a
        //    sitting leaves behind, so requiring the editing device to also hold
        //    the most recent play meant a setting changed on a phone that had
        //    never played the track was refused here forever - and re-offered
        //    after every catalog pull, since the client had no way to know it
        //    was being refused.
        //
        // Returns how many tracks actually moved, so a caller can log a real
        // number: an id this server does not have, and a report that says
        // nothing this server did not already know, are both fine and both
        // count for nothing.
        public int MergeReportedTrackState(
            string deviceFingerprint, IReadOnlyList<TrackStateDto> reported, bool callerIsAdmin)
            => MergeReportedTrackStateWithTokens(deviceFingerprint, reported, callerIsAdmin).Applied;

        public TrackStateMergeResult MergeReportedTrackStateWithTokens(
            string deviceFingerprint, IReadOnlyList<TrackStateDto> reported, bool callerIsAdmin)
        {
            if (string.IsNullOrEmpty(deviceFingerprint))
            {
                lock (_lock)
                    return new TrackStateMergeResult(0, ChangeToken, ChangeToken, ListeningToken, ListeningToken);
            }
            ArgumentNullException.ThrowIfNull(reported);
            if (reported.Any(t => t == null || !t.IsValid()))
                throw new ArgumentException("Invalid track state report.", nameof(reported));

            var changed = new List<Track>();
            var listened = new List<Track>();
            var change = default(TrackChange);
            TrackStateMergeResult result;
            lock (_lock)
            {
                var previousCatalog = ChangeToken;
                var previousListening = ListeningToken;
                foreach (var entry in reported)
                {
                    if (Find(entry.TrackId) is not { } track)
                        continue;

                    var moved = default(TrackChange);

                    // Max, not assignment - the same rule MergeRemotePlayCounts
                    // applies to a pulled catalog. A report that arrives out of
                    // order, or twice, must not walk a count backwards.
                    if (entry.Count > 0 &&
                        track.RemotePlayCounts.GetValueOrDefault(deviceFingerprint) < entry.Count)
                    {
                        track.RemotePlayCounts[deviceFingerprint] = entry.Count;
                        moved |= TrackChange.PlayFinished;
                    }

                    // Skips by the same rule, and like the count open to any
                    // paired device: it is filed under the reporter's name.
                    if (entry.SkipCount > 0 &&
                        track.RemoteSkipCounts.GetValueOrDefault(deviceFingerprint) < entry.SkipCount)
                    {
                        track.RemoteSkipCounts[deviceFingerprint] = entry.SkipCount;
                        moved |= TrackChange.Skipped;
                    }

                    if (callerIsAdmin)
                        moved |= ApplyReportedOwnerState(track, entry);

                    if (moved != 0)
                    {
                        changed.Add(track);
                        change |= moved;
                    }
                    if ((moved & TrackChange.Listening) != 0)
                        listened.Add(track);
                }

                // So the next GET /library is not answered 304 with a catalog
                // that no longer matches what is stored here, and an owner's
                // device following GET /listening hears of a play - all of
                // this is part of what that manifest serves (see
                // LibraryDtoMapper.ToTrackDto). Each half moves only its own
                // token: a report of plays alone, which is nearly every
                // report, is not a reason for anybody to re-read the catalog.
                if ((change & ~TrackChange.Listening) != 0)
                    BumpChangeToken();
                if (listened.Count > 0)
                    BumpListening(listened);
                result = new TrackStateMergeResult(changed.Count, previousCatalog, ChangeToken,
                    previousListening, ListeningToken);
            }

            // Upsert rather than UpdateStats: the remote counts live in their
            // own child table, and UpdateStats deliberately writes only the
            // three columns on tracks itself - none of which is Starred or an
            // option either.
            foreach (var track in changed)
                Persist(() => _store!.Upsert(track));

            // One event for the whole report, and Remote: the device that sent
            // it already knows, and forwarding it would send it straight back.
            if (changed.Count > 0)
                RaiseTrackChanged(changed, change, ChangeSource.Remote);

            return result;
        }

        // The admin half of the report above, split out so the rule for each
        // field sits next to the field rather than inside a loop that is
        // already doing counts. Returns what actually changed, if anything.
        private static TrackChange ApplyReportedOwnerState(Track track, TrackStateDto entry)
        {
            var moved = default(TrackChange);

            if (entry.Starred is { } starred && track.Starred != starred)
            {
                track.Starred = starred;
                moved |= TrackChange.Starred;
            }

            // The settings, before the listening half below returns early on
            // them: what the reporting device holds is what it was told to
            // hold, and it only speaks up when that differs from what this
            // server last served it.
            if ((entry.RememberPlaybackPosition is { } remember && track.RememberPlaybackPosition != remember) ||
                (entry.IgnoreWhenShuffling is { } ignore && track.IgnoreWhenShuffling != ignore) ||
                (entry.VolumeAdjustment is { } volume && track.VolumeAdjustment != volume))
            {
                track.RememberPlaybackPosition = entry.RememberPlaybackPosition ?? track.RememberPlaybackPosition;
                track.IgnoreWhenShuffling = entry.IgnoreWhenShuffling ?? track.IgnoreWhenShuffling;
                track.VolumeAdjustment = entry.VolumeAdjustment ?? track.VolumeAdjustment;
                moved |= TrackChange.Options;
            }

            // Upwards only: the library keeps one Music.app count per song, the
            // highest any of the owner's devices read. The owner's Macs usually
            // share one Music.app history, so adding each Mac's would count every
            // play once per Mac (see TrackDto.ImportedPlayCount).
            if (entry.ImportedCount > track.ImportedPlayCount)
            {
                track.ImportedPlayCount = entry.ImportedCount;
                moved |= TrackChange.PlayFinished;
            }

            // Music.app's skips, by the same rule.
            if (entry.ImportedSkipCount > track.ImportedSkipCount)
            {
                track.ImportedSkipCount = entry.ImportedSkipCount;
                moved |= TrackChange.Skipped;
            }

            // Backwards only. Date Added is the earliest this song is known to
            // have been in the owner's library, on any of the owner's devices,
            // which makes it a low-water mark the way LastPlayedAt below is a
            // high-water one: an older date is news, a newer one is a device
            // that met the song later. The same rule ITunesDateAddedImporter
            // applies to Music.app's record, and for the same reason.
            if (entry.DateAdded is { } reportedAdded && reportedAdded < track.DateAdded)
            {
                track.DateAdded = reportedAdded;
                moved |= TrackChange.DateAdded;
            }

            var positionChanged = entry.ResumePositionChanged || entry.ResumePositionSeconds != null;
            if (entry.LastPlayedAt == null && !positionChanged)
                return moved;

            var resume = entry.ResumePositionSeconds is { } seconds
                ? TimeSpan.FromSeconds(seconds)
                : (TimeSpan?)null;

            // The same listen: a position belongs to the listen since the
            // last play was counted (LastPlayedAt moves only when one is), so
            // a device that agrees on that play - or, for a track nobody has
            // finished yet, agrees there was none - is saying where this one
            // has got to: a pause, a track change, the app going away.
            if (entry.LastPlayedAt == track.LastPlayedAt)
            {
                if (!positionChanged || track.ResumePosition == resume)
                    return moved;

                track.ResumePosition = resume;
                return moved | TrackChange.ResumePosition;
            }

            // Nothing to say about listening: a device that has not heard of
            // this server's last play, or whose own is older, leaves both the
            // timestamp and the position that rides with it alone.
            if (entry.LastPlayedAt is not { } reportedAt)
                return moved;
            if (track.LastPlayedAt is { } knownAt && knownAt > reportedAt)
                return moved;

            track.LastPlayedAt = reportedAt;
            if (positionChanged)
                track.ResumePosition = resume;

            return moved | TrackChange.LastPlayed;
        }

        public int SetStarred(string value, bool starred)
        {
            if (Find(value) is not { } track)
                return 0;

            lock (_lock)
            {
                track.Starred = starred;
                BumpChangeToken();
            }

            // Persist the identity actually resolved in memory, irrespective
            // of the wire spelling used by the caller.
            Persist(() => _store!.SetStarred([track.Id], starred));
            RaiseTrackChanged([track], TrackChange.Starred);
            return 1;
        }

        // The write half of a mutation, and the one part of it allowed to
        // fail without taking the mutation with it. Two reasons it is caught
        // here rather than left to the caller: the in-memory change has
        // already been applied and is what every reader sees, so a failed
        // write means the database is behind, not that the change did not
        // happen; and these run on threads where an escaping exception is
        // fatal rather than handled - IncrementPlayCount is called from
        // LibVLC's EndReached callback (see CLAUDE.md's Binding Notes), where
        // an unobserved throw takes the process down over a play count. This
        // is what LibraryStore.WriteStats used to catch on the client's
        // behalf, moved to where the write now happens so both hosts get it.
        private void Persist(Action write)
        {
            if (_store is null)
                return;

            try
            {
                write();
            }
            catch (Exception ex)
            {
                // Deliberately broad: the store is an interface here, so the
                // specific storage failures (a locked database, a data
                // directory deleted out from under a test) are not types this
                // class can name.
                _logger.LogError(ex, "Could not persist a library change; the in-memory library is ahead of the database");
            }
        }

        // The whole-library form, for a mutation applied across every track at
        // once - the iTunes play-count/date-added import. Rewrites the table,
        // because that is genuinely what changed, and raises LibraryChanged
        // rather than a TrackChanged naming every track: a subscriber handed
        // sixteen thousand tracks would only re-read everything anyway.
        public void NotifyLibraryChanged()
        {
            InvalidateIndexes();
            Persist(() => _store!.ReplaceAll(Tracks));
            LibraryChanged?.Invoke(this, EventArgs.Empty);
        }

        // Announces an in-place change to tracks already in Tracks, and
        // persists them - one upsert each, where every one of these call sites
        // used to rewrite the whole table to push a handful of rows. For
        // whoever mutated the tracks itself: Track Info's tags, artwork and
        // options, a download setting a placeholder's Path. The changes this
        // class makes itself (plays, stars, reports) raise the same event from
        // their own methods.
        //
        // The indexes are only thrown away for a change that can move what
        // they key on - a Path, an album or an artist. Anything else keeps them
        // and only moves a token (BumpTokensFor), since all of it rides in the
        // manifest. Neither takes _lock: nulling a field under it would buy
        // nothing, since a concurrent reader either sees the stale index and is
        // about to be told to re-read anyway, or rebuilds it fresh. What
        // matters is that the next resolve rebuilds rather than trusting an
        // index that predates a new Path.
        //
        // The tracks may be ones a scan has replaced since they were handed
        // out - a Track Info window left open across one - so the change is
        // carried over to the library's own (TakeChange).
        public void NotifyTracksChanged(IReadOnlyList<Track> changed, TrackChange change) =>
            NotifyTracksChanged(changed, change, TrackTagFieldSet.All, stampTags: false);

        private void NotifyTracksChanged(IReadOnlyList<Track> changed, TrackChange change, TrackTagFieldSet fields, bool stampTags)
        {
            if (changed.Count == 0)
                return;

            var current = new List<Track>(changed.Count);
            var changes = new Dictionary<Track, TrackChange>(ReferenceEqualityComparer.Instance);
            lock (_lock)
            {
                var now = DateTimeOffset.UtcNow;
                foreach (var track in changed)
                {
                    var known = ResolveCurrent(track);
                    if (!ReferenceEquals(known, track))
                        TakeChange(known, track, change, fields);

                    // An edit made here, by a person, just now, stamped so that
                    // it can travel: see Track.TagEdits.
                    if (stampTags)
                    {
                        known.TagEdits = known.TagEdits.With(fields, After(now, known.TagEdits.Only(fields).Latest));
                        known.TagFieldsToSend |= fields;
                    }

                    // Likewise new artwork (AlbumArtEditor) - see Track.ArtEditedAt.
                    if ((change & TrackChange.Artwork) != 0)
                        known.ArtEditedAt = After(now, known.ArtEditedAt);

                    if ((change & (TrackChange.Tags | TrackChange.Artwork)) != 0)
                        known.KnownAt = Stopwatch.GetTimestamp();

                    // What holds the old one may ask it what it still owes.
                    track.TagEdits = known.TagEdits;
                    track.TagFieldsToSend = known.TagFieldsToSend;
                    track.ArtEditedAt = known.ArtEditedAt;

                    current.Add(known);
                    changes[known] = change;
                }
            }

            BumpTokensFor(changes);

            Persist(() =>
            {
                foreach (var track in current)
                    _store!.Upsert(track);
            });

            RaiseTrackChanged(current, change);
        }

        // What was changed in place on a track the library no longer holds, put
        // on the one it does. Nothing else of it: the rest is as old as it is.
        private static void TakeChange(Track known, Track changed, TrackChange change, TrackTagFieldSet fields)
        {
            if ((change & TrackChange.Tags) != 0)
                TrackTags.ApplyTo(known, TrackTags.Of(changed), fields);
            if ((change & TrackChange.Artwork) != 0)
                ArtworkDimensions.Of(changed).ApplyTo(known);
            if ((change & TrackChange.Options) != 0)
            {
                known.RememberPlaybackPosition = changed.RememberPlaybackPosition;
                known.IgnoreWhenShuffling = changed.IgnoreWhenShuffling;
                known.VolumeAdjustment = changed.VolumeAdjustment;
                if (!changed.RememberPlaybackPosition)
                    known.ResumePosition = changed.ResumePosition;
            }
            if ((change & TrackChange.File) != 0)
            {
                known.Path = changed.Path;
                known.IsLocallyDownloaded = changed.IsLocallyDownloaded;
                known.OriginFileStamp = changed.OriginFileStamp;
                known.FileStamp = changed.FileStamp;
                known.Bitrate = changed.Bitrate;
                known.SampleRate = changed.SampleRate;
                known.Channels = changed.Channels;
                known.BitsPerSample = changed.BitsPerSample;
                known.Codec = changed.Codec;
                known.EncoderProfile = changed.EncoderProfile;
            }
        }

        // Around a write of Flower's own to a song's file: a file that was
        // still the one the server has goes on being it, apart from the edit,
        // which travels by itself (Track.OriginFileStamp). One that had changed
        // before the write is still to be sent.
        public T WritingTo<T>(string path, Func<T> write)
        {
            var before = FileStamp.Of(path);
            var result = write();
            if (before == null || FileStamp.Of(path) is not { } after || after == before)
                return result;

            lock (_lock)
            {
                if (PathIndex().TryGetValue(path, out var track))
                {
                    if (track.FileStamp == before)
                        track.FileStamp = after;
                    if (track.OriginFileStamp == before)
                        track.OriginFileStamp = after;
                }
            }

            return result;
        }

        public void WritingTo(string path, Action write) => WritingTo(path, () =>
        {
            write();
            return true;
        });

        // Tags that were edited somewhere else, arriving: on a server, from an
        // owner's device (TrackTags.ApplyEdits); on a device, from its server,
        // for a song it has a file of (LibrarySyncService). The caller has
        // already written them into the file where there is one - this is the
        // library catching up with it.
        //
        // Announced as Remote. The edit is known where it came from, and a
        // change announced as this device's own would be stamped as a new edit
        // and sent straight back.
        //
        // Fields are the values the edit changes here, and only those are
        // applied: a song keeps every other value exactly as its file has it.
        // Dates are of every tag the edit covers, those it changed nothing
        // about included.
        public void ApplySyncedTags(IReadOnlyList<(Track Track, TrackTagsDto Tags, TrackTagFieldSet Fields, TagEdits Dates)> edits)
        {
            if (edits.Count == 0)
                return;

            var changed = new List<Track>(edits.Count);
            lock (_lock)
            {
                foreach (var (track, tags, fields, dates) in edits)
                {
                    var current = ResolveCurrent(track);
                    TrackTags.ApplyTo(current, tags, fields);
                    current.TagEdits = current.TagEdits.With(dates);
                    current.TagFieldsToSend &= ~dates.Fields;
                    current.KnownAt = Stopwatch.GetTimestamp();
                    changed.Add(current);
                }

                InvalidateIndexes();
            }

            Persist(() =>
            {
                foreach (var track in changed)
                    _store!.Upsert(track);
            });

            RaiseTrackChanged(changed, TrackChange.Tags, ChangeSource.Remote);
        }

        // The artwork counterpart: a picture changed somewhere else, already
        // written into the file by the caller where there is one. Dated,
        // persisted, and announced as Remote for the reason above. Artwork is
        // what the file's picture measures now that it is written - the
        // caller's to say, since this class reads no files.
        public void ApplySyncedArt(IReadOnlyList<(Track Track, DateTimeOffset EditedAt, ArtworkDimensions Artwork)> edits)
        {
            if (edits.Count == 0)
                return;

            var changed = new List<Track>(edits.Count);
            lock (_lock)
            {
                foreach (var (track, editedAt, artwork) in edits)
                {
                    var current = ResolveCurrent(track);
                    current.ArtEditedAt = editedAt;
                    artwork.ApplyTo(current);
                    current.KnownAt = Stopwatch.GetTimestamp();
                    changed.Add(current);
                }

                InvalidateIndexes();
            }

            Persist(() =>
            {
                foreach (var track in changed)
                    _store!.Upsert(track);
            });

            RaiseTrackChanged(changed, TrackChange.Artwork, ChangeSource.Remote);
        }

        public void NotifyTrackChanged(Track changed, TrackChange change) => NotifyTracksChanged([changed], change);

        // A person edited these tags of these songs, here: what is sent to the
        // server is these fields and no others (Track.TagFieldsToSend).
        public void NotifyTagsEdited(IReadOnlyList<Track> edited, TrackTagFieldSet fields) =>
            NotifyTracksChanged(edited, TrackChange.Tags, fields, stampTags: true);

        // The server has taken these fields of an edit. Bookkeeping, so written
        // and not announced. A field edited again since is still owed. DatedAt
        // is the date the server gave the edit, where that was another; the
        // fields still dated as sent take it (TagEditRedatedDto).
        public void SettleSentTags(
            IReadOnlyList<(Track Track, DateTimeOffset EditedAt, TrackTagFieldSet Sent, DateTimeOffset DatedAt)> sent)
        {
            var changed = new List<Track>(sent.Count);
            lock (_lock)
            {
                foreach (var (track, editedAt, fields, datedAt) in sent)
                {
                    var current = ResolveCurrent(track);
                    if (datedAt != editedAt)
                    {
                        var unchanged = current.TagEdits.Only(fields).ByDate
                            .Where(e => e.At == editedAt)
                            .Aggregate(TrackTagFieldSet.None, (all, e) => all | e.Fields);
                        current.TagEdits = current.TagEdits.With(unchanged, datedAt);
                    }

                    current.TagFieldsToSend &= ~(fields & ~current.TagEdits.NewerThan(TagEdits.Of(fields, datedAt)));
                    changed.Add(current);
                }
            }

            Persist(() =>
            {
                foreach (var track in changed)
                    _store!.Upsert(track);
            });
        }

        // The artwork counterpart of SettleSentTags' redating: the server dated
        // a cover sent at sentAt as datedAt. A song whose cover changed again
        // since keeps its newer date. Bookkeeping, so not announced.
        public void RedateSentArt(IReadOnlyList<Track> sent, DateTimeOffset sentAt, DateTimeOffset datedAt)
        {
            var changed = new List<Track>(sent.Count);
            lock (_lock)
            {
                foreach (var track in sent)
                {
                    var current = ResolveCurrent(track);
                    if (current.ArtEditedAt != sentAt)
                        continue;

                    current.ArtEditedAt = datedAt;
                    changed.Add(current);
                }
            }

            Persist(() =>
            {
                foreach (var track in changed)
                    _store!.Upsert(track);
            });
        }

        private void RaiseTrackChanged(IReadOnlyList<Track> tracks, TrackChange change, ChangeSource source = ChangeSource.Local) =>
            TrackChanged?.Invoke(this, new TrackChangedEventArgs(tracks, change, source));

        public void AddPlaylist(Playlist playlist)
        {
            lock (_lock)
            {
                var next = new List<Playlist>(Playlists) { playlist };
                SwapPlaylists(next);
            }

            _logger.LogInformation("Playlist created: {Name} ({TrackCount} track(s))", playlist.Name, playlist.Tracks.Count);
            RaisePlaylistsChanged();
        }

        public void RemovePlaylist(Playlist playlist)
        {
            lock (_lock)
            {
                var next = new List<Playlist>(Playlists);
                if (!next.Remove(playlist))
                    return;

                SwapPlaylists(next);
            }

            _logger.LogInformation("Playlist deleted: {Name}", playlist.Name);
            RaisePlaylistsChanged();
        }

        // Atomically swaps in a merged playlist set from a sync session and notifies
        // listeners - see PlaylistsUpdated. Skipped entirely when the merge came out
        // identical to what's already here (the common case - most syncs find
        // nothing to reconcile): PlaylistsUpdated drives MainViewModel to rebuild the
        // sidebar's whole Playlists section, which - since this runs on whatever
        // debounce/poll cadence PlaylistSyncService uses, independent of the user -
        // would otherwise tear down and recreate every row, mid-rename or not, on
        // every single poll even when nothing actually changed.
        public void ReplacePlaylists(List<Playlist> playlists) => ReplacePlaylists(_ => playlists);

        // The same, for a set worked out from this one: compose is handed the
        // set as it is now, under the lock, and returns the set to install. A
        // sync session plans inside it (PlaylistSyncService), so what the user
        // did while the session read the server is planned from rather than
        // overwritten. Swapping in a merge planned from an earlier read is how
        // a deleted playlist once came straight back.
        //
        // compose runs under the lock: it must only compute, never touch the
        // library or raise anything. Returns the set installed.
        public List<Playlist> ReplacePlaylists(Func<IReadOnlyList<Playlist>, List<Playlist>> compose)
        {
            List<Playlist> installed;
            lock (_lock)
            {
                installed = compose(Playlists);
                if (PlaylistsUnchanged(Playlists, installed))
                    return installed;

                var outgoing = Playlists.ToDictionary(p => p.Id);
                foreach (var playlist in installed)
                {
                    if (outgoing.TryGetValue(playlist.Id, out var previous) && !ReferenceEquals(previous, playlist))
                        playlist.KeepUnavailableFrom(previous);
                }

                SwapPlaylists(new List<Playlist>(installed));
                // A catalog pull may have finished since the sync resolved
                // these rows. Bind under the same lock as catalog installs,
                // so neither ordering leaves available songs hidden.
                RebindPlaylistTracks();
            }

            // Outside the lock: both of these run arbitrary subscriber code
            // (a sidebar rebuild, a store write), and holding _lock across that
            // would let a subscriber that touches the library re-enter and
            // deadlock or, worse, observe a half-applied state.
            PlaylistsUpdated?.Invoke(this, EventArgs.Empty);
            RaisePlaylistsChanged();
            return installed;
        }

        // Rows took on another copy's ids (Playlist.TakeEntryIdsFrom): the same
        // songs in the same order, which still has to be saved, and which a
        // queue following the playlist has to hear about.
        public void NotePlaylistRowsRenamed() => RaisePlaylistsChanged();

        // A sync put its server's pool into a Vibe Playlist in place
        // (Playlist.Materialize): other songs, so beyond saving it, the list
        // on screen has to be rebuilt as for any playlist a sync installed.
        public void NotePlaylistsRefilled()
        {
            PlaylistsUpdated?.Invoke(this, EventArgs.Empty);
            RaisePlaylistsChanged();
        }

        // Installs a new playlist list, moving the Playlist.Changed subscription
        // from the outgoing set to the incoming one. That subscription is what
        // makes an *in-place* edit - a rename, a track added, a drag-reorder -
        // reach PlaylistsChanged at all; without it, persistence would still be
        // the caller announcing its own mutation, just under a new name.
        // Callers hold _lock.
        private void SwapPlaylists(List<Playlist> next)
        {
            foreach (var playlist in Playlists)
                playlist.Changed -= OnPlaylistChanged;

            Playlists = next;

            foreach (var playlist in Playlists)
                playlist.Changed += OnPlaylistChanged;
        }

        private void OnPlaylistChanged(object? sender, EventArgs e) => RaisePlaylistsChanged();

        // Persists first, then announces. Every playlist mutation ends here -
        // create, delete, sync replace, and (via Playlist.Changed above) an
        // in-place rename, track add/remove or drag-reorder - which is what
        // makes "the on-disk copy is stale" and "the write" the same event
        // rather than a rule each of the ~six call sites had to remember. The
        // whole set goes out, not one row: PlaylistRepository.Save is an
        // upsert plus a delete-not-in in one transaction, and a library has
        // tens of playlists.
        private void RaisePlaylistsChanged()
        {
            Interlocked.Increment(ref _playlistChangeCount);
            SavePlaylists();
            PlaylistsChanged?.Invoke(this, EventArgs.Empty);
        }

        // The write half of the above, on its own, for the one caller that has
        // to persist without announcing: SmartPlaylistRefresher, after a
        // recomputation replaced a smart playlist's materialized rows.
        //
        // A recomputation is deliberately not a playlist *change* - it does not
        // bump UpdatedAt (see Playlist.Materialize) and must not be visible to
        // sync. Routing it through PlaylistsChanged would also feed straight
        // back into the refresher, which subscribes to that event because a
        // membership rule makes one playlist's contents another's input; the
        // pass would settle on the second lap, but only by re-evaluating the
        // whole set to discover it had nothing to do.
        public void SavePlaylists()
        {
            if (_playlistStore is null)
                return;

            try
            {
                // One at a time, each reading the set once it holds the gate:
                // saves come from the UI thread, a sync session and a large
                // add in the background, and two side by side could commit
                // the older set last.
                lock (_playlistSaveGate)
                    _playlistStore.Save(Playlists);
            }
            catch (Exception ex)
            {
                // Same rule as Persist: the in-memory set is already
                // changed and is what every reader sees, and a failed
                // write is not a reason to take a rename down with it.
                _logger.LogError(ex, "Could not persist playlists; the in-memory set is ahead of the database");
            }
        }

        // Replaces the playlist set as loaded from storage - no write back, and
        // no PlaylistsChanged. The tracks counterpart of Reset: replaying what
        // is already on disk is not a change to persist, and announcing it as
        // one would have every startup write the set straight back out.
        public void ResetPlaylists(List<Playlist> playlists)
        {
            lock (_lock)
            {
                SwapPlaylists(new List<Playlist>(playlists));
            }
        }

        // Wire track ids -> the live Tracks they name, for a playlist built or
        // edited over the protocol. The only place ids are converted in bulk,
        // and deliberately so: past this point everything - Library, the
        // repository, the client, the server's endpoints - deals in Track
        // references, so both hosts agree on what a playlist *is* rather than
        // each holding it in the shape its own storage happened to want.
        //
        // An id that does not resolve is skipped rather than blocked by a
        // foreign key: a rescan can legitimately drop a track whose file was
        // deleted without that having to cascade through every playlist
        // referencing it. Same rule PlaylistRepository.Load applies on the way
        // back in.
        public List<Track> ResolveTracks(IEnumerable<string?> ids)
        {
            var byId = Snapshot.ById;
            var tracks = new List<Track>();
            foreach (var id in ids)
            {
                if (EntityId.FromWire(id) is { } parsed && byId.TryGetValue(parsed, out var track))
                    tracks.Add(track);
            }

            return tracks;
        }

        // Id+UpdatedAt (bumped by Playlist on every rename/track add/remove/reorder -
        // see Playlist.UpdatedAt) tells an edit apart from no edit, but not two
        // copies of one version apart from each other: a copy resolved against a
        // library missing some of its songs keeps the version's UpdatedAt and
        // holds fewer tracks. So the tracks are compared as well - by Id, which
        // is cheap next to the sidebar rebuild this exists to skip - or a sync
        // replacing that short copy with the whole one was skipped as "nothing
        // changed". Order matters too, since the sidebar renders playlists in
        // list order.
        private static bool PlaylistsUnchanged(IReadOnlyList<Playlist> a, IReadOnlyList<Playlist> b)
        {
            if (a.Count != b.Count)
                return false;

            for (var i = 0; i < a.Count; i++)
            {
                if (a[i].Id != b[i].Id || a[i].UpdatedAt != b[i].UpdatedAt)
                    return false;
                // The whole content, not the clock: a sync installs a copy
                // with another name, folder or place at the same UpdatedAt,
                // and skipping it as "unchanged" dropped that edit while the
                // server reported it applied.
                if (!ReferenceEquals(a[i], b[i])
                    && (!SameRows(a[i].Entries, b[i].Entries)
                        || PlaylistVersion.Of(a[i]) != PlaylistVersion.Of(b[i])))
                {
                    return false;
                }
            }

            return true;
        }

        // Rows the device cannot play count: two copies listing the same songs
        // can still differ by one that is hidden.
        private static bool SameRows(IReadOnlyList<PlaylistEntry> a, IReadOnlyList<PlaylistEntry> b)
        {
            if (a.Count != b.Count)
                return false;

            for (var i = 0; i < a.Count; i++)
            {
                if (a[i].EntryId != b[i].EntryId && (a[i].TrackId == null || a[i].TrackId != b[i].TrackId))
                    return false;
            }
            return true;
        }
    }
}
