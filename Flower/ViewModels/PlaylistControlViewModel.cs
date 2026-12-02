using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Avalonia.Threading;

using Microsoft.Extensions.Logging;

using Flower.Audio;
using Flower.Logging;
using Flower.Services;
using Flower.Models;
using Flower.Persistence;

namespace Flower.ViewModels
{
    // PlaylistControlViewModel.PlaybackFailed: the track that would not play,
    // and whether it was the last straw - the run of failures that stops
    // playback rather than skipping on (MaxConsecutiveFailures).
    public sealed class PlaybackFailedEventArgs(Track track, bool stoppedPlayback) : EventArgs
    {
        public Track Track { get; } = track;
        public bool StoppedPlayback { get; } = stoppedPlayback;
    }

    public class PlaylistControlViewModel : ViewModelBase, IDisposable
    {
        private readonly ILogger<PlaylistControlViewModel> _logger;

        private Playlist _currentPlaylist;
        private Track? _currentlyPlayingTrack;

        // Where CurrentlyPlayingTrack sits in _currentPlaylist, as a position
        // rather than a value to search for. Track equality is by Id (see
        // Track.Equals), so the same track queued twice - "add to playlist"
        // twice, or an album that repeats a song - is genuinely the same object
        // in two slots, and every IndexOf over the queue resolved to the first
        // of them: playing the second copy then advanced from the first, so
        // Next jumped backwards and auto-advance replayed a chunk of the queue.
        // -1 means "not known", which is every path that starts playback from a
        // bare Track (see Play(Track)) plus anything that invalidates the
        // position; ResolveQueueIndex falls back to IndexOf there, which is no
        // worse than what this replaced. See docs/ARCHITECTURE-REVIEW.md 0.2.
        private int _queueIndex = -1;

        // Bumped by every Play. A start deferred while its stream URL is minted
        // (see StartWhenResolved) carries the generation it was requested at and
        // gives up if anything has been started since - otherwise a URL that
        // took two seconds to arrive would hijack playback from whatever the
        // user asked for in the meantime.
        private int _playGeneration;
        private Track? _selectedTrack;
        private bool _isRepeatEnabled;
        private bool _isShuffleEnabled;
        private readonly Random _random = new();
        private readonly Library _library;

        // ── Per-track playback options (see Track's own section of the same
        //    name, and Track Info's Options tab where they are set) ──────────
        //
        // Which track _lastKnownTimeMs belongs to - deliberately not
        // CurrentlyPlayingTrack. Starting a new track can make the old one
        // raise Stopped *after* CurrentlyPlayingTrack has already moved on, and
        // saving the outgoing track's elapsed time onto the incoming one would
        // resume every track at the position of the one before it. Null means
        // "nothing to remember", which is both the normal case (the option is
        // off) and the state between tracks.
        private Track? _positionTrack;
        private long _lastKnownTimeMs;

        // Where to seek once the incoming track actually starts. Applied on the
        // Playing event rather than straight after Play(): at that moment the
        // decoder has not reported a length yet, and a seek expressed as a
        // fraction of an unknown length is a seek to nowhere.
        private TimeSpan? _pendingSeek;

        // How much of the playing track has been heard, which is what a play
        // count is counted on - see ListenMeter.
        private readonly ListenMeter _listen;

        private readonly AppSettings _appSettings;
        private readonly AppSettingsStore _appSettingsStore;

        private IAudioManager _audioManager { get; }

        // Loops the currently playing track instead of advancing when it ends.
        // Only applies to natural end-of-track auto-advance; manual Next()/Previous() still move.
        public bool IsRepeatEnabled
        {
            get => _isRepeatEnabled;
            set
            {
                _isRepeatEnabled = value;
                OnPropertyChanged();
            }
        }

        // Plays the queue in a shuffled order whenever it advances, whether
        // that's auto-advance on end-of-track or a manual Next(); Previous()
        // walks back along the songs that order has played.
        public bool IsShuffleEnabled
        {
            get => _isShuffleEnabled;
            set
            {
                _isShuffleEnabled = value;
                OnPropertyChanged();
            }
        }

        public Track? SelectedTrack
        { 
            get => _selectedTrack;
            set
            { 
                _selectedTrack = value;
                OnPropertyChanged();
            }
        }

        public Track? CurrentlyPlayingTrack 
        { 
            get => _currentlyPlayingTrack;
            private set
            {
                _currentlyPlayingTrack = value;
                OnPropertyChanged();
            }
        }

        public bool IsPlaying => _audioManager.IsPlaying;

        public bool CanResume => CurrentlyPlayingTrack != null;

        private readonly IStreamUrlResolver? _streamUrlResolver;

        public PlaylistControlViewModel(
            IAudioManager audioManager,
            MainPlaylist playlist,
            Library library,
            AppSettings appSettings,
            AppSettingsStore appSettingsStore,
            ILogger<PlaylistControlViewModel> logger,
            // Nullable and defaulted for the same reason MainViewModel's peer
            // dependencies are: the browser head registers no peer stack at all
            // (see App.axaml.cs), and a container cannot inject what is not
            // registered. Null simply means placeholders cannot be played here.
            IStreamUrlResolver? streamUrlResolver = null,
            // Defaulted to one of its own over no store, so a test that builds
            // this class directly still has a shelf to read - it just is not
            // written anywhere.
            AlbumProgressTracker? albumProgress = null,
            // Only ever passed by a test, which needs to own its clock.
            ListenMeter? listenMeter = null,
            // Null in a test that builds this class directly, so it neither
            // reads a queue left by the real app nor writes one.
            PlayQueueStore? queueStore = null)
        {
            _queueStore = queueStore;
            _streamUrlResolver = streamUrlResolver;
            AlbumProgress = albumProgress ?? new AlbumProgressTracker(library);
            _listen = listenMeter ?? new ListenMeter();
            _audioManager = audioManager;
            _currentPlaylist = playlist;
            _library = library;
            _appSettings = appSettings;
            _appSettingsStore = appSettingsStore;
            _logger = logger;
            _isRepeatEnabled = appSettings.IsRepeatEnabled;
            _isShuffleEnabled = appSettings.IsShuffleEnabled;

            // Said once, so a log from the browser head explains why there is a
            // gap between songs rather than leaving it to look like a bug.
            if (audioManager.Features != AudioFeatures.All)
                _logger.LogInformation("This player has no {Missing}", AudioFeatures.All & ~audioManager.Features);

            _subscriptions.Add<EventHandler>((s, e) =>
            {
                ApplyPendingSeek();
                OnPropertyChanged(nameof(IsPlaying));
            },
                h => _audioManager.Playing += h, h => _audioManager.Playing -= h);

            // The only source of "how far into this track are we" this class
            // has: Time is a live counter on the audio manager and is gone the
            // moment playback stops, so it has to be latched while it is still
            // being reported.
            _subscriptions.Add<EventHandler>((s, e) =>
            {
                var time = _audioManager.Time;
                _playheadMs = time;
                if (_positionTrack != null)
                    _lastKnownTimeMs = time;
                AlbumProgress.UpdatePosition(time);

                // The play is counted here, the moment enough of the track
                // has been heard, rather than when it is left - so skipping on
                // through a fade-out, stopping, or quitting does not lose it.
                if (_listen.Observe(time) is { } heard)
                {
                    CountPlay(heard);
                    AlbumProgress.TrackHeard(heard);
                }
            },
                h => _audioManager.PositionChanged += h, h => _audioManager.PositionChanged -= h);

            // Posted, not run inline: a stop is usually a UI gesture, but not
            // always - MiniaudioSink raises it from HandleUnexpectedStop when
            // the output device dies, on a backend thread - and everything
            // here mutates observable state the view is bound to.
            //
            // Nothing in the app asks for a stop - there is no stop button - so
            // one arriving is the output going away under it, and the song is
            // kept rather than dropped: parked where it was, as the end of the
            // queue parks at its top, so the queue is still there and play
            // carries on from the same place. Dropping it took the whole queue
            // off the Queue screen, which shows nothing with nothing playing.
            _subscriptions.Add<EventHandler>((s, e) => Dispatcher.UIThread.Post(() =>
            {
                var position = TimeSpan.FromMilliseconds(_playheadMs);
                LeavePlayingTrack();
                AlbumProgress.Flush();
                OnPropertyChanged(nameof(IsPlaying));
                if (CurrentlyPlayingTrack is { } stopped && !_parked)
                {
                    if (_playingHasLeft)
                        ParkPastLeftSong();
                    else
                        ParkAt(stopped, ResolveQueueIndex(stopped), position);
                }
            }),
                h => _audioManager.Stopped += h, h => _audioManager.Stopped -= h);

            // The queue ran out and the last track's audio has been heard - see
            // IAudioManager.PlayedOut, which is raised on the UI thread after
            // the manager has put its own output down. Not posted, unlike
            // Stopped above: this one arrives by contract on the thread that
            // owns the state it is about to change.
            _subscriptions.Add<EventHandler>((s, e) => ParkAtTopOfQueue(),
                h => _audioManager.PlayedOut += h, h => _audioManager.PlayedOut -= h);

            // Remembered but not forgotten: a pause is the most likely moment
            // for a long file to be put down for the day, and unlike Stopped
            // this leaves _positionTrack in place so resuming carries straight
            // on and a later stop still has something to save.
            _subscriptions.Add<EventHandler>((s, e) =>
            {
                SaveResumePosition();
                AlbumProgress.Flush();
                _listen.Suspend();
                OnPropertyChanged(nameof(IsPlaying));
                SaveQueue();
            },
                h => _audioManager.Paused += h, h => _audioManager.Paused -= h);

            // Raised on the finished track's decode thread, at the exact
            // moment the gapless seam is open: its decode is exhausted and
            // only what is left in the shared ring is still covering the
            // render callback. So nothing is done there at all. The queue
            // decision moves to the UI thread, because under shuffle it deals
            // the shuffle order - a List, a HashSet and a Random that Next(),
            // ToggleShuffle and every queue edit change on the UI thread, with
            // no lock between them. Raced, that was a wrong next song at best
            // and a "collection was modified" at worst, thrown into the
            // coordinator ahead of the handover it had not started yet. The
            // gapless output does not wait on it: the coordinator promotes
            // whatever was armed, and the decision only feeds the next
            // Play(..., immediate: false), which was always posted. The
            // bookkeeping (a play-count UPDATE that takes Library's lock,
            // which a background rescan can be holding for a while, plus a
            // possible resume-position write) goes on from there to the pool.
            _subscriptions.Add<EventHandler>((s, e) =>
            {
                // Which track ended is read here, on the decode thread, so
                // that a song the user has moved on from by the time the UI
                // thread gets to this is recognised as no longer the one
                // playing - their own skip already decided what comes next.
                if (CurrentlyPlayingTrack is not { } endedTrack)
                    return;

                OnUiThread(() =>
                {
                    if (!ReferenceEquals(CurrentlyPlayingTrack, endedTrack))
                        return;

                    var finishedTrack = endedTrack;
                    _logger.LogDebug("EndReached: {Title} ({Path})", finishedTrack.Title, LogPath.Short(finishedTrack.Path));

                    // Reaching the end is proof that playback works, so a run
                    // of failures before it was a run of bad files rather than
                    // a bad source - see MaxConsecutiveFailures. A track that
                    // produced no audio does not arrive here at all; the
                    // coordinator sends that one to TrackFailed instead.
                    _consecutiveFailures = 0;

                    // finishedTrack can be a stale reference: every launch kicks off a
                    // background rescan (see App.axaml.cs) that replaces _library.Tracks
                    // wholesale with brand-new Track instances, even for files that didn't
                    // change. If that rescan lands while this track is still playing (easily
                    // enough time if the user alt-tabs away for a bit - confirmed via a real
                    // repro), CurrentlyPlayingTrack still points at the old, now-orphaned
                    // object. IncrementPlayCount resolves the current object and applies the
                    // increment atomically under Library's own lock, so a rescan racing on
                    // another thread (the bookkeeping runs on the pool, and so does the
                    // rescan - see Library._lock) can't land
                    // between "resolve" and "increment" and silently discard it the way a
                    // plain find-then-increment here already proved it could.
                    // Reaching the end is the one way of leaving a track that
                    // must NOT be remembered: a podcast listened to the whole
                    // way through should start at the top next time, not at its
                    // final second. The in-memory half is cleared here, before
                    // the advance below, so the outgoing track is dealt with
                    // while it is still the one _positionTrack names; the
                    // store write goes with the rest of the bookkeeping.
                    var hadResumePosition = finishedTrack.ResumePosition != null;
                    _positionTrack = null;
                    _lastKnownTimeMs = 0;

                    // Reaching the end is not by itself a play - a track seeked
                    // through gets here too - and a long one heard properly was
                    // already counted on the way. What is left for this to
                    // say yes to is a track too short, or too badly tagged, to
                    // have crossed that line before its decoder ran out.
                    var playOwed = _listen.Finish(finishedTrack);

                    // Before the next song starts, which would make this one
                    // no longer the one playing as far as the shelf is
                    // concerned.
                    if (playOwed)
                        AlbumProgress.TrackHeard(finishedTrack);

                    var next = GetUpcomingEntry(finishedTrack, ResolveQueueIndex(finishedTrack));
                    if (next.Track != null)
                    {
                        _logger.LogDebug("Auto-advancing to {Title} (repeat={Repeat}, shuffle={Shuffle})", next.Track.Title, IsRepeatEnabled, IsShuffleEnabled);

                        // immediate: false - the queue advancing, not the
                        // user skipping, so whatever the finished track still
                        // has buffered gets played out rather than cut off.
                        Play(next.Track, next.Index, immediate: false);
                    }

                    // IncrementPlayCount raises Library.TrackChanged as a
                    // PlayFinished and persists the new count itself - a row
                    // refresh, not the full UI rebuild plus peer library sync
                    // a library change means. See ARCHITECTURE-REVIEW Tier 1.1.
                    // Caught rather than propagated: this is bookkeeping
                    // running on a pool thread with nobody to hand an
                    // exception to, where an unobserved one takes the process
                    // down.
                    OffPlaybackThread(() =>
                    {
                        try
                        {
                            if (playOwed)
                                _library.IncrementPlayCount(finishedTrack);

                            // Unconditionally once there is one, not only when
                            // the option is on: turning the option off should
                            // not leave a stale position behind to be honoured
                            // if it is ever turned back on.
                            if (hadResumePosition)
                                _library.RecordResumePosition(finishedTrack, null);

                            // Off this thread too, since it can mean grouping
                            // the library into albums. Racing the next song's
                            // start is harmless - see TrackFinished.
                            AlbumProgress.TrackFinished(finishedTrack);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "Post-playback bookkeeping failed for {Path}", LogPath.Short(finishedTrack.Path));
                            CrashReporting.ReportCaught(ex, "playback bookkeeping");
                        }
                    });
                });
            },
                h => _audioManager.EndReached += h, h => _audioManager.EndReached -= h);

            // A track that couldn't be decoded (corrupt file, unsupported
            // format, unreadable path) used to arrive on EndReached like any
            // finished track, so it picked up a PlayCount on its way past and
            // was indistinguishable from one the user actually listened to.
            // Advance the same way, but count nothing and don't stamp
            // LastPlayedAt - and re-raise for whoever wants to tell the user.
            // On the UI thread, like EndReached and for the same reason: the
            // next track comes out of state the UI thread owns.
            _subscriptions.Add<EventHandler<TrackFailedEventArgs>>((_, e) => OnUiThread(() =>
            {
                _logger.LogWarning("Skipping {Title} ({Path}) - it could not be played", e.Track.Title, LogPath.Short(e.Track.Path));

                var gaveUp = ++_consecutiveFailures >= MaxConsecutiveFailures;
                PlaybackFailed?.Invoke(this, new PlaybackFailedEventArgs(e.Track, gaveUp));
                if (gaveUp)
                {
                    _logger.LogWarning(
                        "Stopping after {Count} tracks in a row that could not be played - at that point the problem is the source, not any one track",
                        _consecutiveFailures);
                    return;
                }

                // Repeat would re-attempt the same broken file forever, so the
                // next track here is always the *next* one, never a repeat of
                // this one.
                var next = GetNextEntry(e.Track, ResolveQueueIndex(e.Track));
                if (next.Track != null && next.Track != e.Track)
                    Play(next.Track, next.Index, immediate: false);
            }),
                h => _audioManager.TrackFailed += h, h => _audioManager.TrackFailed -= h);

            // On the UI thread, which owns the queue: a removal can arrive
            // from a sync.
            _subscriptions.Add<EventHandler<IReadOnlySet<Guid>>>((_, ids) => OnUiThread(() => TakeOutOfQueue(ids)),
                h => _library.TracksRemovedOnPurpose += h, h => _library.TracksRemovedOnPurpose -= h);

            // Likewise, since a playlist can change under a sync. Every edit
            // to any playlist lands here, and FollowSource sorts out whether
            // it was this queue's.
            _subscriptions.Add<EventHandler>((_, _) =>
            {
                if (_queueSource != null)
                    OnUiThread(FollowSource);
            },
                h => _library.PlaylistsChanged += h, h => _library.PlaylistsChanged -= h);
        }

        // Skipping past a track that won't play is the right thing to do once.
        // Doing it forever is what a broken *source* looks like from in here:
        // an unreachable server, a disconnected drive, a container the decoder
        // cannot open. Every track fails the same way, each failure advances to
        // the next, and the queue empties itself at two tracks a second without
        // a sound - fifteen tracks in twenty seconds, then round again, because
        // repeat put it back at the top.
        //
        // One count and one limit rather than a rule per mode. Repeat-one,
        // repeat-all, shuffle and no repeat at all differ only in *which* track
        // comes next, and none of them has an answer for "none of them work";
        // asking each mode when to give up would be four ways of writing five.
        // Five is enough to be sure it is not one bad file, few enough that
        // nobody sits through it, and short enough that the notification each
        // failure raises still reads as a handful rather than a flood.
        private const int MaxConsecutiveFailures = 5;

        // Reset by anything that proves playback works: a track that reaches
        // its end with audio behind it, and any track the user starts by hand.
        // Not reset by the automatic advance itself, which is the run being
        // counted.
        private int _consecutiveFailures;

        // How work that must not run on the decode thread gets off it - see
        // the EndReached handler above for why. Settable so a test can run it
        // inline and assert straight after raising the event instead of
        // racing a threadpool item; nothing in the app changes it.
        public Action<Action> OffPlaybackThread { get; set; } = work => Task.Run(work);

        // How the end of a track and a failed one reach the UI thread, which
        // owns the queue - see the EndReached handler. Settable for the same
        // reason as OffPlaybackThread: a test without a running dispatcher
        // runs it inline.
        public Action<Action> OnUiThread { get; set; } = work => Dispatcher.UIThread.Post(work);

        // Enough of the track has been heard, part-way through it. Handed off
        // like the end-of-track bookkeeping and for a version of the same
        // reason: this is the position timer's thread, every other subscriber
        // to PositionChanged is queued behind this one, and Library's lock is
        // something a rescan can hold for a while - the seek bar should not
        // freeze over a play count.
        private void CountPlay(Track track)
        {
            OffPlaybackThread(() =>
            {
                try
                {
                    _library.IncrementPlayCount(track);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Counting a play failed for {Path}", LogPath.Short(track.Path));
                    CrashReporting.ReportCaught(ex, "play count");
                }
            });
        }

        // A skip, handed off the UI thread like CountPlay and for its reason:
        // Library's lock is something a rescan can hold for a while.
        private void CountSkip(Track track)
        {
            OffPlaybackThread(() =>
            {
                try
                {
                    _library.IncrementSkipCount(track);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Counting a skip failed for {Path}", LogPath.Short(track.Path));
                    CrashReporting.ReportCaught(ex, "skip count");
                }
            });
        }

        // Every event this class attaches to in its constructor, paired with
        // its teardown - see SubscriptionBag, and docs/ARCHITECTURE-REVIEW.md
        // Tier 2.3.
        private readonly SubscriptionBag _subscriptions = new();

        // A singleton in the app, so in practice this runs at process exit and
        // never matters. It exists so a test can build one, use it, and let go
        // without leaving five handlers attached to a shared IAudioManager -
        // which is exactly how one test's ViewModel used to keep reacting to
        // the next test's playback events.
        public void Dispose() => _subscriptions.Dispose();

        // A track that could not be played, on the UI thread, saying whether
        // it was the one that made playback give up (MaxConsecutiveFailures).
        // MainViewModel turns it into a status message on both heads.
        public event EventHandler<PlaybackFailedEventArgs>? PlaybackFailed;

        // The Home screen's Continue Playing shelf - which albums are part-way
        // through, and where. Fed from here because every start, end and pause
        // already passes through this class.
        public AlbumProgressTracker AlbumProgress { get; }

        // The queue Next/Previous/auto-advance walk. Exposed read-only so a
        // test can assert what a view actually anchored it to - see
        // MainViewModel.SetPlayQueue.
        public Playlist CurrentPlaylist => _currentPlaylist;

        // source is the playlist this queue is a copy of, when it is one, and
        // followsOrder whether it was played in that playlist's own order
        // (see FollowSource).
        public void SetCurrentPlaylist(Playlist playlist, Playlist? source = null, bool followsOrder = false)
        {
            _currentPlaylist = playlist;
            _queueSource = source == null ? null : new QueueSource(source.Id, followsOrder, source.Entries);
            _playingHasLeft = false;

            // Playing anything else ends a Vibe Playlist's endless queue; the
            // songs it queued stay where they are (see PlayVibe). And any
            // Endless Play answer still on its way is for a queue gone.
            EndVibe();
            StopEndless();

            // A position into the old queue means nothing in the new one. Every
            // caller re-anchors the queue immediately before starting a track,
            // so this is normally overwritten by the Play that follows; when it
            // isn't (the queue changed under a track that keeps playing),
            // ResolveQueueIndex searches the new list instead.
            _queueIndex = -1;
            _linedUpCount = 0;
            ForgetShuffleOrder();
            OnPropertyChanged(nameof(CurrentPlaylist));
        }

        // The slot CurrentlyPlayingTrack occupies in the queue, or -1 when it
        // isn't in there at all. Exposed so a test can assert that playing the
        // second of two identical entries actually anchors to the second.
        public int QueueIndex => ResolveQueueIndex(CurrentlyPlayingTrack);

        // The queue entry playing, or null. A queue made from a list's rows is
        // made of their entries (QueueOf), so in a playlist the queue was
        // played from this is the row playing, even where the playlist holds
        // its song twice - and in the queue's own list, the row it is.
        public Guid? CurrentlyPlayingEntryId =>
            QueueIndex is >= 0 and var index ? _currentPlaylist.ShownEntries[index].EntryId : null;

        // A queue of these songs, or of these entries. A song from a playlist
        // keeps that playlist's entry id, which is how the queue knows where
        // each of its songs came from - the playlist it follows names them
        // (QueueFollowsPlaylist); one lined up by hand has an id of its own.
        private static Playlist QueueOf(IReadOnlyList<Track> tracks) =>
            new("Now Playing Queue", new List<Track>(tracks));

        private static Playlist QueueOf(IReadOnlyList<PlaylistEntry> entries) =>
            new(Guid.NewGuid(), "Now Playing Queue", [], DateTimeOffset.UtcNow, entries: entries);

        private List<PlaylistEntry> QueueEntries() => [.. _currentPlaylist.ShownEntries];

        // Trusts the remembered position only while it still holds the track it
        // was recorded for - the queue can be replaced wholesale (a rescan
        // rebinding instances, SetCurrentPlaylist, a playlist edit) between the
        // Play that recorded it and the advance that reads it.
        private int ResolveQueueIndex(Track? track)
        {
            if (track == null)
                return -1;

            var tracks = _currentPlaylist.Tracks;
            if (_queueIndex >= 0 && _queueIndex < tracks.Count && tracks[_queueIndex] == track)
                return _queueIndex;

            return IndexOfInQueue(track);
        }

        // Playlist.Tracks is an IReadOnlyList, which has no IndexOf of its own.
        private int IndexOfInQueue(Track track)
        {
            var tracks = _currentPlaylist.Tracks;
            for (var i = 0; i < tracks.Count; i++)
            {
                if (tracks[i] == track)
                    return i;
            }

            return -1;
        }

        // ── A Vibe Playlist's endless queue ───────────────────────────────
        //
        // docs/VIBE-PLAYLIST-PLAN.md, "The endless queue": while a Vibe
        // Playlist is what is playing, VibeQueueSource keeps VibeQueueSource.Ahead
        // songs queued after the one playing, drawn from its pool, and asks
        // the server for more once most of the pool has played. Shuffle and
        // repeat don't apply to it. Playing anything else (SetCurrentPlaylist)
        // ends it and leaves what it queued where it is; the queue's own
        // edits - Play Next, a drag, a removal - don't.

        private VibeQueueSource? _vibe;
        private CancellationTokenSource? _vibeExtend;

        // The source playing, or null. For a test, and for the Queue screen to
        // say where its songs come from.
        public VibeQueueSource? VibeSource => _vibe;

        // Where an extension is asked for, and where a skip is written down.
        // Set by the app once it has them; null leaves the pool as it is and
        // skips for the session.
        public IVibePlaylists? VibePlaylists { get; set; }

        public IVibeSkipStore? VibeSkips { get; set; }

        /// <summary>Starts <paramref name="playlist"/>'s endless queue, from
        /// <paramref name="first"/> when one was picked and from a song drawn
        /// from the pool otherwise.</summary>
        public void PlayVibe(Playlist playlist, Track? first = null)
        {
            var source = new VibeQueueSource(playlist, VibeSkips?.Load(playlist.Id));
            var queue = new List<Track>();
            if (first != null)
            {
                queue.Add(first);
                source.Queued(first);
            }
            else if (source.Next(queue) is { } drawn)
                queue.Add(drawn);
            else
                return;

            Fill(source, queue, 0);
            SetCurrentPlaylist(QueueOf(queue));
            _vibe = source;
            OnPropertyChanged(nameof(VibeSource));
            OnPropertyChanged(nameof(Shuffles));
            Play(queue[0], 0);
        }

        private static void Fill(VibeQueueSource source, List<Track> queue, int playing)
        {
            while (queue.Count - 1 - playing < VibeQueueSource.Ahead && source.Next(queue) is { } next)
                queue.Add(next);
        }

        // The songs Fill would add after these.
        private static List<Track> Drawn(VibeQueueSource source, IReadOnlyList<Track> queue, int playing)
        {
            var filled = new List<Track>(queue);
            Fill(source, filled, playing);
            return filled.GetRange(queue.Count, filled.Count - queue.Count);
        }

        private static void Append(List<PlaylistEntry> queue, IEnumerable<Track> tracks)
        {
            foreach (var track in tracks)
                queue.Add(PlaylistEntry.Of(track));
        }

        // Keeps the songs ahead topped up as the queue moves on. Called by
        // Play once the slot is known, before the song starts, so what it
        // arms behind it is already the topped-up queue.
        private void TopUpVibe()
        {
            if (_vibe is not { } source || _queueIndex < 0)
                return;

            if (_currentPlaylist.Tracks.Count - 1 - _queueIndex < VibeQueueSource.Ahead)
            {
                var queue = QueueEntries();
                Append(queue, Drawn(source, _currentPlaylist.Tracks, _queueIndex));
                _currentPlaylist = QueueOf(queue);
                OnPropertyChanged(nameof(CurrentPlaylist));
            }

            if (source.WantsMore && _vibeExtend is null && VibePlaylists is { } vibes)
                ExtendVibeAsync(source, vibes).Forget(_logger, "Extending a Vibe Playlist");
        }

        private async Task ExtendVibeAsync(VibeQueueSource source, IVibePlaylists vibes)
        {
            using var cancel = _vibeExtend = new CancellationTokenSource();
            try
            {
                var more = await vibes.ExtendAsync(source.Playlist, source.Extensions, cancel.Token);
                OnUiThread(() => source.Add(more));
            }
            finally
            {
                if (ReferenceEquals(_vibeExtend, cancel))
                    _vibeExtend = null;
            }
        }

        private void EndVibe()
        {
            if (_vibe is null)
                return;

            _vibe = null;
            _vibeExtend?.Cancel();
            _vibeExtend = null;
            OnPropertyChanged(nameof(VibeSource));
            OnPropertyChanged(nameof(Shuffles));
        }

        // A song skipped soon after it started, while its playlist's queue
        // plays, is drawn less often from then on.
        private void NoteVibeSkip()
        {
            if (_vibe is not { } source || CurrentlyPlayingTrack is not { } track)
                return;
            if (_audioManager.Time >= VibeQueueSource.SkipWithin.TotalMilliseconds || source.WasSkipped(track))
                return;

            source.RecordSkip(track);
            VibeSkips?.Record(source.Playlist.Id, track.Id);
        }

        // Shuffle and repeat, as they apply to the queue playing: not at all
        // to a Vibe Playlist's. Public for the Queue screen, which shows the
        // order the queue plays in.
        public bool Shuffles => IsShuffleEnabled && _vibe == null;

        private bool Repeats => IsRepeatEnabled && _vibe == null;

        // ── Endless Play ──────────────────────────────────────────────────
        //
        // docs/VIBE-PLAYLIST-PLAN.md, "Endless Play": a queue about to run out
        // - its last song has started with nothing after it, under no repeat,
        // no shuffle (which never runs out) and no Vibe Playlist (which keeps
        // its own queue going) - asks the server for songs like the last few
        // while that song plays, so the first of them follows it gaplessly.
        // A few are drawn from the answer the way a Vibe Playlist's queue
        // draws (VibeQueueSource: weighted to the best, albums and artists
        // kept apart) and added to the end, where they are the queue's own:
        // the next time it runs out it asks again from them, so a long
        // session drifts the way listening does. Anything else lined up, or
        // played, before the answer comes wins over it.

        // How many of the last songs the next ones should sound like.
        public const int EndlessSeeds = 5;

        // How many songs one run-out adds.
        public const int EndlessBatch = 10;

        // How far back the queue is left out of the answer, so the songs just
        // heard don't come straight back.
        private const int EndlessExcludeWindow = 500;

        // This device's switch and the server offering it. Set by the app;
        // false leaves a queue to end as it always has.
        public Func<bool> EndlessPlays { get; set; } = () => false;

        private CancellationTokenSource? _endless;
        private int _endlessAskedFor = -1;
        // The queue played out while the answer was on its way: when it comes,
        // it starts playing rather than waiting behind a parked song.
        private bool _ranOut;

        // The request in flight, for a test to wait on.
        public Task EndlessPass { get; private set; } = Task.CompletedTask;

        private void ContinueEndlesslyAfter(Track playing)
        {
            if (_endless != null || _endlessAskedFor == _playGeneration || _vibe != null || Repeats || Shuffles)
                return;
            if (VibePlaylists is not { } vibes || !EndlessPlays())
                return;

            var tracks = _currentPlaylist.Tracks;
            var index = _queueIndex;
            if (index < 0 || index != tracks.Count - 1 || tracks[index] != playing)
                return;

            var seeds = tracks.Skip(Math.Max(0, index + 1 - EndlessSeeds)).ToList();
            var exclude = tracks.Skip(Math.Max(0, tracks.Count - EndlessExcludeWindow)).ToList();
            _endlessAskedFor = _playGeneration;
            var cancel = _endless = new CancellationTokenSource();
            _logger.LogInformation("Endless Play: asking for songs like the last {Count}, ending with {Title}", seeds.Count, playing.Title);
            EndlessPass = AskEndlesslyAsync(vibes, seeds, exclude, playing, index, _playGeneration, cancel);
        }

        private async Task AskEndlesslyAsync(
            IVibePlaylists vibes, List<Track> seeds, List<Track> exclude, Track last, int index, int generation, CancellationTokenSource cancel)
        {
            IReadOnlyList<Track> found = [];
            try
            {
                found = await vibes.EndlessAsync(seeds, exclude, cancel.Token);
            }
            catch (OperationCanceledException)
            {
                // Another queue took over.
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Endless Play: couldn't ask the server for more songs");
            }

            // Always back on the UI thread, so the next run-out can ask again
            // whatever happened to this one.
            var done = new TaskCompletionSource();
            OnUiThread(() =>
            {
                try
                {
                    if (ReferenceEquals(_endless, cancel))
                        _endless = null;
                    if (!cancel.IsCancellationRequested && found.Count > 0)
                        AppendEndless(found, last, index, generation);
                    else if (found.Count == 0)
                        _logger.LogInformation("Endless Play: no songs like {Title}", last.Title);
                }
                finally
                {
                    done.SetResult();
                }
            });
            await done.Task;
            cancel.Dispose();
        }

        private void AppendEndless(IReadOnlyList<Track> found, Track last, int index, int generation)
        {
            // Something else started meanwhile, or was lined up after the song
            // this was asked for: that is what plays, not this.
            var tracks = _currentPlaylist.Tracks;
            if (generation != _playGeneration || index != tracks.Count - 1 || tracks[index] != last)
                return;

            var recent = tracks.Skip(Math.Max(0, tracks.Count - EndlessExcludeWindow)).Select(t => t.Id).ToHashSet();
            var pool = found.Where(t => !recent.Contains(t.Id)).DistinctBy(t => t.Id).ToList();
            if (pool.Count == 0)
            {
                _logger.LogInformation("Endless Play: every song like {Title} is in the queue already", last.Title);
                return;
            }

            var source = new VibeQueueSource(new Playlist("Endless Play", pool));
            var drawn = new List<Track>(tracks);
            for (var i = 0; i < Math.Min(EndlessBatch, pool.Count) && source.Next(drawn) is { } next; i++)
                drawn.Add(next);

            _logger.LogInformation("Endless Play: adding {Count} songs like the last few", drawn.Count - tracks.Count);
            var queue = QueueEntries();
            Append(queue, drawn.Skip(tracks.Count));
            if (_ranOut && _parked)
            {
                // Ran out while asking: carry on from the first of them.
                _currentPlaylist = QueueOf(queue);
                OnPropertyChanged(nameof(CurrentPlaylist));
                Play(queue[index + 1].Track!, index + 1);
                return;
            }

            ReplaceQueueKeepingPlace(queue, _parked ? _queueIndex : index);
        }

        private void StopEndless()
        {
            _endless?.Cancel();
            _endless = null;
        }

        // ── Lining songs up ───────────────────────────────────────────────
        //
        // Play Next and Add to Queue: songs put into the queue that is playing
        // rather than replacing it. The queue is replaced whole on every
        // change rather than edited in place, because it is not always a list
        // of the queue's own - before anything has played it is MainPlaylist,
        // the library itself - and a Playlist's Tracks are copy-on-write
        // anyway (see Playlist._tracks).

        // How many entries straight after the playing one were put there by
        // Play Next or Add to Queue - the songs the user lined up, which play
        // in the order they were lined up even under shuffle. Without this,
        // Play Next with shuffle on put a song after the current one in a
        // list shuffle never walks in order, and the next song was still a
        // roll of the dice. Shrinks by one as each of them starts, and is
        // forgotten on a jump elsewhere or a new queue.
        private int _linedUpCount;

        /// <summary>The number of entries after the playing one that were lined up
        /// by hand and play next in order, shuffle or not.</summary>
        public int LinedUpCount => _linedUpCount;

        /// <summary>Puts <paramref name="tracks"/> straight after the song playing,
        /// ahead of anything lined up before them.</summary>
        public void PlayNext(IReadOnlyList<Track> tracks) => LineUp(tracks, next: true);

        /// <summary>Puts <paramref name="tracks"/> at the end of the queue - or,
        /// under shuffle, where the queue has no end to speak of, after whatever
        /// else has been lined up.</summary>
        public void AddToQueue(IReadOnlyList<Track> tracks) => LineUp(tracks, next: false);

        private void LineUp(IReadOnlyList<Track> tracks, bool next)
        {
            if (tracks.Count == 0)
                return;

            // Nothing playing: there is nothing for these to come after, and
            // the queue as it stands was never lined up by anyone - so they
            // become the queue, and start.
            if (CurrentlyPlayingTrack is not { } current)
            {
                SetCurrentPlaylist(QueueOf(tracks));
                Play(tracks[0], 0);
                return;
            }

            var queue = QueueEntries();
            var index = ResolveQueueIndex(current);

            // Playing something the queue does not hold (the queue was replaced
            // under it): the song playing is put back at the head of a queue of
            // its own, so there is a place to come after.
            if (index < 0)
            {
                queue = [PlaylistEntry.Of(current)];
                index = 0;
                _linedUpCount = 0;
            }

            int at;
            if (next)
                at = index + 1;
            else if (Shuffles)
                at = index + 1 + _linedUpCount;
            else
                at = queue.Count;

            queue.InsertRange(at, tracks.Select(PlaylistEntry.Of));
            if (at <= index + 1 + _linedUpCount)
                _linedUpCount += tracks.Count;

            _logger.LogInformation("Lined up {Count} songs to play {Where}", tracks.Count, next ? "next" : "last");
            ReplaceQueueKeepingPlace(queue, index);
        }

        /// <summary>Moves the entry at <paramref name="from"/> to sit before the
        /// one at <paramref name="insertBefore"/>, or at the end when that is the
        /// queue's length - both as slots in <see cref="CurrentPlaylist"/>, since
        /// a queue can hold one song twice. The song playing stays where it is,
        /// and nothing moves in front of it.</summary>
        public bool MoveQueueEntry(int from, int insertBefore) => MoveQueueEntries([from], insertBefore);

        /// <summary>Several rows dragged together (UF-15): the entries at
        /// <paramref name="slots"/> moved, in the order given, to just before
        /// the one at <paramref name="insertBefore"/> (or to the end, for the
        /// queue's length), so they land side by side in that order. Each by
        /// MoveQueueEntry's rules, one after another, and the queue replaced
        /// once at the end.</summary>
        public bool MoveQueueEntries(IReadOnlyList<int> slots, int insertBefore)
        {
            var queue = QueueEntries();
            var index = QueueIndex;
            if (insertBefore < 0 || insertBefore > queue.Count)
                return false;

            // Where each entry is now, followed through the moves.
            var order = Enumerable.Range(0, queue.Count).ToList();
            var moved = false;
            foreach (var slot in slots)
            {
                var from = order.IndexOf(slot);
                var to = insertBefore == queue.Count ? order.Count : order.IndexOf(insertBefore);
                if (from < 0 || !MoveWithin(queue, ref index, from, to))
                    continue;

                order.RemoveAt(from);
                order.Insert(to > from ? to - 1 : to, slot);
                moved = true;
            }

            if (moved)
                ReplaceQueueKeepingPlace(queue, index);
            return moved;
        }

        private bool MoveWithin(List<PlaylistEntry> queue, ref int index, int from, int insertBefore)
        {
            if (from < 0 || from >= queue.Count || from == index)
                return false;
            if (insertBefore <= index || insertBefore > queue.Count)
                return false;
            if (insertBefore == from || insertBefore == from + 1)
                return false;

            // The lined-up block keeps its own length as songs cross into or out
            // of it - see _linedUpCount.
            var blockEnd = index + 1 + _linedUpCount;
            var wasInBlock = index >= 0 && from > index && from < blockEnd;
            // Dropped right after the last of them is still among them for a
            // song that was, and just after them for one that was not.
            var landsInBlock = index >= 0 && (insertBefore < blockEnd || (wasInBlock && insertBefore == blockEnd));
            if (wasInBlock && !landsInBlock)
                _linedUpCount--;
            else if (!wasInBlock && landsInBlock)
                _linedUpCount++;

            var entry = queue[from];
            queue.RemoveAt(from);
            queue.Insert(insertBefore > from ? insertBefore - 1 : insertBefore, entry);

            // Only something moved from before the playing song to after it
            // shifts it - a move behind it, or between two songs after it,
            // leaves its slot alone.
            if (index >= 0 && from < index)
                index--;
            return true;
        }

        /// <summary>Takes the entry at <paramref name="slot"/> out of the queue.
        /// Not the song playing, which is left to Next or Stop.</summary>
        public void RemoveQueueEntry(int slot)
        {
            var queue = QueueEntries();
            var index = QueueIndex;
            if (slot < 0 || slot >= queue.Count || slot == index)
                return;

            if (index >= 0 && slot > index && slot <= index + _linedUpCount)
                _linedUpCount--;
            queue.RemoveAt(slot);
            if (index >= 0 && slot < index)
                index--;

            ReplaceQueueKeepingPlace(queue, index);
        }

        /// <summary>Whether there is anything in the queue besides the song playing.</summary>
        public bool CanClearQueue => CurrentlyPlayingTrack != null && _currentPlaylist.Tracks.Count > 1;

        /// <summary>Empties the queue of everything but the song playing, which
        /// is left to finish - after it, nothing plays.</summary>
        public void ClearQueue()
        {
            if (!CanClearQueue || CurrentlyPlayingTrack is not { } current)
                return;

            _linedUpCount = 0;
            ForgetShuffleOrder();
            if (Shuffles)
            {
                _shufflePlayed.Add(current.Id);
                _shufflePlayedOrder.Add(current.Id);
            }
            _logger.LogInformation("Cleared the queue");
            ReplaceQueueKeepingPlace(
                [QueueIndex is >= 0 and var at ? _currentPlaylist.ShownEntries[at] : PlaylistEntry.Of(current)], 0);
        }

        // A new queue with the song playing still at its own slot in it, and
        // the song after it armed again: what plays next is exactly what an
        // edit here changes, and the gapless pipeline has already decoded ahead
        // into whatever it was before.
        private void ReplaceQueueKeepingPlace(List<PlaylistEntry> queue, int index)
        {
            // Not SetCurrentPlaylist, which forgets the place: the change is
            // announced with the place already kept, so whatever rebuilds off
            // it finds the playing song at its own slot rather than at the
            // first copy of it.
            _currentPlaylist = QueueOf(queue);
            _queueIndex = index;
            OnPropertyChanged(nameof(LinedUpCount));
            OnPropertyChanged(nameof(CurrentPlaylist));

            if (CurrentlyPlayingTrack is { } current && !_parked)
            {
                ArmUpcoming(GetUpcomingEntry(current, _queueIndex).Track);
                // An edit can leave the song playing last - the songs after
                // it removed, or the queue cleared.
                ContinueEndlesslyAfter(current);
            }
            SaveQueue();
        }

        // ── The queue following what it was made from ─────────────────────
        //
        // The queue is a copy, so an edit to the list it came from has to be
        // carried across or the next song contradicts the screen.

        // The playlist this queue was played from, by id because a sync
        // replaces the Playlist object, and its entries as last followed.
        // Which of the queue's songs came from it the queue's own entries say:
        // each of those is one of the playlist's (QueueOf).
        private sealed record QueueSource(Guid Id, bool FollowsOrder, IReadOnlyList<PlaylistEntry> Seen);

        private QueueSource? _queueSource;

        // The song playing left the library or the playlist the queue follows.
        // It plays to its end, as a song taken out of the queue by hand would,
        // and leaves with the next move.
        private bool _playingHasLeft;

        // A smart playlist too: a song that stops matching its rules has left
        // it as surely as one removed by hand, and kept playing in shuffle it
        // contradicts the list on screen. A Vibe Playlist has its own source.
        public static bool CanFollow(Playlist playlist) => playlist.IsOrdinary || playlist.IsSmart;

        // A recompute is not a PlaylistsChanged (Library.SavePlaylists), so
        // the smart playlists it moved are handed in by MainViewModel.
        public void SourcesRecomputed(IReadOnlyCollection<Playlist> changed) => OnUiThread(() =>
        {
            if (_queueSource is { } followed && changed.Any(p => p.Id == followed.Id))
                FollowSource();
        });

        // One path for every edit, wherever it was made: a drag, a menu, or
        // another device's arriving by sync. See QueueFollowsPlaylist.
        private void FollowSource()
        {
            if (_queueSource is not { } followed)
                return;

            // Deleted: the queue carries on as a list of its own.
            if (_library.Playlists.FirstOrDefault(p => p.Id == followed.Id) is not { } source || !CanFollow(source))
            {
                _queueSource = null;
                return;
            }

            var now = source.Entries;
            if (now.SequenceEqual(followed.Seen))
                return;

            var edit = QueueFollowsPlaylist.Apply(
                _currentPlaylist.ShownEntries, QueueIndex, _linedUpCount, _playingHasLeft,
                followed.FollowsOrder, followed.Seen, now);
            _queueSource = followed with { Seen = now };

            // The same entries in a new object: a sync that changed nothing
            // here, or one that gave them the other side's ids.
            if (!edit.Changed)
            {
                if (edit.Renamed)
                {
                    _currentPlaylist = QueueOf(edit.Queue);
                    OnPropertyChanged(nameof(CurrentPlaylist));
                    SaveQueue();
                }
                return;
            }

            _playingHasLeft = edit.PlayingLeft;

            // Parked, there is nothing to finish: the place moves on now.
            if (_parked && edit.PlayingLeft)
            {
                _currentPlaylist = QueueOf(edit.Queue);
                _queueIndex = edit.Place;
                ParkPastLeftSong();
                return;
            }

            ReplaceQueueKeepingPlace(edit.Queue, edit.Place);
        }

        // Songs removed on purpose leave the queue at once, except the one
        // playing, which finishes. One that is only parked has nothing to
        // finish, and the place moves to the song after it.
        private void TakeOutOfQueue(IReadOnlySet<Guid> ids)
        {
            // First: a Vibe Playlist's pool can hold a song not queued yet.
            _vibe?.Remove(ids);

            var tracks = _currentPlaylist.Tracks;
            if (CurrentlyPlayingTrack == null || !tracks.Any(t => ids.Contains(t.Id)))
                return;

            var index = QueueIndex;
            var currentLeft = index >= 0 && ids.Contains(tracks[index].Id);
            var finishes = currentLeft && !_parked;

            var entries = _currentPlaylist.ShownEntries;
            var queue = new List<PlaylistEntry>(tracks.Count);
            var place = -1;
            var keptBefore = 0;
            var linedUp = 0;
            for (var i = 0; i < tracks.Count; i++)
            {
                if (ids.Contains(tracks[i].Id) && !(i == index && finishes))
                    continue;

                if (i == index)
                    place = queue.Count;
                else if (i < index)
                    keptBefore++;
                else if (index >= 0 && i <= index + _linedUpCount)
                    linedUp++;
                queue.Add(entries[i]);
            }

            _logger.LogInformation("Took {Count} removed songs out of the queue", tracks.Count - queue.Count);
            _playingHasLeft |= finishes;

            if (currentLeft && _parked)
            {
                _currentPlaylist = QueueOf(queue);
                _linedUpCount = Math.Max(0, linedUp - 1);
                ParkInQueue(keptBefore);
                OnPropertyChanged(nameof(LinedUpCount));
                OnPropertyChanged(nameof(CurrentPlaylist));
                SaveQueue();
                return;
            }

            _linedUpCount = linedUp;
            ReplaceQueueKeepingPlace(queue, place);
        }

        // Takes the song that left out of the queue now that it is being left,
        // answering where `slot` is afterwards. leftAt is the row it was
        // playing from, when the place has already moved on: by then a search
        // for the song could find its twin.
        private int LetGoOfLeftSong(int slot, int leftAt = -1)
        {
            if (!_playingHasLeft)
                return slot;

            _playingHasLeft = false;
            var tracks = _currentPlaylist.Tracks;
            var at = leftAt >= 0 && leftAt < tracks.Count && tracks[leftAt] == CurrentlyPlayingTrack
                ? leftAt
                : ResolveQueueIndex(CurrentlyPlayingTrack);
            if (at < 0)
                return slot;

            var queue = QueueEntries();
            queue.RemoveAt(at);
            var moved = slot > at ? slot - 1 : slot == at ? -1 : slot;
            _currentPlaylist = QueueOf(queue);
            _queueIndex = moved;
            OnPropertyChanged(nameof(CurrentPlaylist));
            return moved;
        }

        // The output went away under a song that has left: there is nothing
        // to come back to, so the place is the song after it.
        private void ParkPastLeftSong()
        {
            var slot = ResolveQueueIndex(CurrentlyPlayingTrack);
            LetGoOfLeftSong(slot);
            if (_linedUpCount > 0)
            {
                _linedUpCount--;
                OnPropertyChanged(nameof(LinedUpCount));
            }
            ParkInQueue(slot);
            SaveQueue();
        }

        public void ToggleRepeat()
        {
            IsRepeatEnabled = !IsRepeatEnabled;
            _logger.LogInformation("Repeat {State}", IsRepeatEnabled ? "enabled" : "disabled");
            _appSettings.IsRepeatEnabled = IsRepeatEnabled;
            _ = _appSettingsStore.SaveAsync(_appSettings);

            // Repeat/shuffle change what "upcoming" resolves to, so a
            // gapless IAudioManager needs to hear about it even though the
            // currently playing track itself isn't changing.
            if (CurrentlyPlayingTrack is { } currentTrack)
                ArmUpcoming(GetUpcomingEntry(currentTrack, ResolveQueueIndex(currentTrack)).Track);
        }

        public void ToggleShuffle()
        {
            IsShuffleEnabled = !IsShuffleEnabled;
            ForgetShuffleOrder();
            if (IsShuffleEnabled && CurrentlyPlayingTrack is { } playing)
            {
                _shufflePlayed.Add(playing.Id);
                _shufflePlayedOrder.Add(playing.Id);
            }
            _logger.LogInformation("Shuffle {State}", IsShuffleEnabled ? "enabled" : "disabled");
            _appSettings.IsShuffleEnabled = IsShuffleEnabled;
            _ = _appSettingsStore.SaveAsync(_appSettings);

            if (CurrentlyPlayingTrack is { } currentTrack)
                ArmUpcoming(GetUpcomingEntry(currentTrack, ResolveQueueIndex(currentTrack)).Track);
        }

        // What should play after the entry at currentIndex, given the current
        // repeat/shuffle state - carrying the position along with the track so
        // the advance lands on a slot rather than on the first entry that
        // happens to hold the same track.
        //
        // Deliberately does not wrap: an album that has played its last track is
        // over, and the queue advancing on its own past the end and starting it
        // again is a loop nobody asked for - that is what repeat is for. Manual
        // Next() still wraps (it goes through GetNextEntry directly), because a
        // press of the skip button on the last track is a request for
        // *something*, and there is nowhere else for it to go.
        //
        // Answering (null, -1) here is also what arms nothing behind the last
        // track, which is what eventually lets the audio manager notice it has
        // played out - see IAudioManager.PlayedOut and ParkAtTopOfQueue below.
        private (Track? Track, int Index) GetUpcomingEntry(Track currentTrack, int currentIndex) =>
            Repeats && !_playingHasLeft ? (currentTrack, currentIndex) : GetNextEntry(currentTrack, currentIndex, wrap: false);

        private (Track? Track, int Index) GetNextEntry(Track currentTrack, int currentIndex, bool wrap = true)
        {
            var tracks = _currentPlaylist.Tracks;
            if (tracks.Count == 0)
                return (null, -1);

            // What was lined up by hand plays in the order it was lined up,
            // shuffle or not - see _linedUpCount.
            if (Shuffles && _linedUpCount > 0 && currentIndex >= 0 && currentIndex + 1 < tracks.Count)
                return (tracks[currentIndex + 1], currentIndex + 1);

            if (Shuffles && tracks.Count > 1)
            {
                // Re-rolls on the current *slot*, not the current track: with
                // duplicates in the queue, excluding by value would refuse to
                // shuffle into the other copy, and a queue of nothing but
                // copies of one track would spin here forever.
                //
                // Picked from a candidate list rather than by re-rolling until
                // something acceptable comes up, because Track.IgnoreWhenShuffling
                // can exclude almost the whole queue and rejection sampling
                // against a 1-in-500 hit rate is a loop with no bound worth
                // trusting on the UI thread.
                if (ShuffleOrderFor(tracks, currentIndex) is [var index, ..])
                    return (tracks[index], index);

                // Every other slot is marked "ignore when shuffling" - which
                // makes the marks meaningless here, since the alternative is
                // refusing to advance at all. Fall back to an unrestricted pick.
                int any;
                do
                {
                    any = _random.Next(tracks.Count);
                } while (any == currentIndex);
                return (tracks[any], any);
            }

            // Off the end of a queue nobody asked to loop - the end of the
            // album, and the one case that answers "nothing".
            if (!wrap && currentIndex >= 0 && currentIndex + 1 >= tracks.Count)
                return (null, -1);

            // Off the end, or playing something that isn't in this queue at
            // all, both wrap round to the front - the behaviour the old
            // Playlist.GetNextTrack had, moved here with it.
            var next = currentIndex < 0 || currentIndex + 1 >= tracks.Count ? 0 : currentIndex + 1;
            return (tracks[next], next);
        }

        private (Track? Track, int Index) GetPreviousEntry(int currentIndex)
        {
            var tracks = _currentPlaylist.Tracks;
            if (tracks.Count == 0)
                return (null, -1);

            // Previous from the first entry stays on the first entry, and an
            // unknown position starts there too - deliberately not wrapping
            // backwards to the end the way Next wraps forwards.
            var previous = currentIndex <= 0 ? 0 : currentIndex - 1;
            return (tracks[previous], previous);
        }

        public void PlayOrPause()
        {
            var trackToPlay = SelectedTrack ?? _currentPlaylist.Tracks.FirstOrDefault();

            if (trackToPlay != null)
            {
                PlayOrPause(trackToPlay);
            }
        }

        // Starts a track whose position in the queue the caller doesn't know -
        // the position is searched for, so a duplicated track resolves to its
        // first copy. Prefer the overload below wherever the caller activated a
        // specific row and therefore does know.
        public void Play(Track track) => Play(track, -1);

        // queueIndex is where in CurrentPlaylist this track was activated from,
        // or -1 for "work it out". It is validated rather than trusted: callers
        // hand over an index into the list they were displaying, which is only
        // the queue because they re-anchored it immediately beforehand.
        // immediate says whether this start came from a user gesture or from
        // the queue advancing on its own - see IAudioManager.Play. Every
        // public caller is a gesture, so it defaults that way and only the
        // auto-advance handlers pass false.
        //
        // startAt starts the track part-way through rather than at the top -
        // Continue Playing picking an album up where it was left.
        public void Play(Track track, int queueIndex, bool immediate = true, TimeSpan? startAt = null)
        {
            // A gesture is the user saying "try again", so it starts the count
            // of consecutive failures over - otherwise a source that came back
            // (the server reachable again, the drive remounted) would still be
            // five failures deep and give up on the first stumble.
            if (immediate)
                _consecutiveFailures = 0;

            // Worked out against the track as queued - the placeholder - since
            // that is what the queue holds. ResolveForPlayback's copy keeps
            // Track.Id, so this stays correct either way, but doing it first
            // makes that independent of the copy's behaviour.
            var previousIndex = _queueIndex;
            _queueIndex = queueIndex >= 0 && queueIndex < _currentPlaylist.Tracks.Count && _currentPlaylist.Tracks[queueIndex] == track
                ? queueIndex
                : IndexOfInQueue(track);

            NoteShufflePlayed(track);
            TopUpVibe();

            // Moving on into the songs lined up by hand uses up the ones passed;
            // a jump anywhere else - back, or past the end of them - leaves
            // nothing lined up. Starting the same slot again (repeat) is neither.
            if (_linedUpCount > 0 && _queueIndex != previousIndex)
            {
                _linedUpCount = LinedUpAfterMoving(previousIndex, _queueIndex);
                OnPropertyChanged(nameof(LinedUpCount));
            }

            // The other copy of the song counts as moving on, too.
            if (track != CurrentlyPlayingTrack || _queueIndex != previousIndex)
                _queueIndex = LetGoOfLeftSong(_queueIndex, previousIndex);

            // Every start of playback ages out any earlier one still waiting on
            // a stream URL - see StartWhenResolved.
            var generation = ++_playGeneration;

            // Every way a track can start playing arrives here - a double-
            // clicked row, Next/Previous, PlayOrPause's fallback, auto-advance
            // on EndReached, the skip-on-failure handler - so this is the one
            // place a placeholder has to become playable. It used to be done by
            // MainViewModel.PlayResolvingPlaceholder, above this class, and the
            // half of those callers that never went through MainViewModel
            // crashed the decoder instead (see IStreamUrlResolver).
            var pending = ResolveOrUseArmed(track);
            if (!pending.IsCompleted)
            {
                StartWhenResolved(pending, generation, immediate, startAt);
                return;
            }

            // IsCompletedSuccessfully, not IsCompleted: reading .Result off a
            // faulted task rethrows, and this runs on the UI thread on the
            // caller's stack - so a resolver that threw instead of returning
            // null (the contract, but not something this class can enforce)
            // turned "activate a track that cannot be played" into a crash.
            // A track that cannot be resolved is simply not played.
            if (!pending.IsCompletedSuccessfully || pending.Result is not { } playable)
            {
                LogUnplayable(track, pending);
                return;
            }

            Start(playable, immediate, startAt);
        }

        private int LinedUpAfterMoving(int from, int to)
        {
            if (_linedUpCount == 0 || to == from)
                return _linedUpCount;
            var step = to - from;
            return from >= 0 && step > 0 && step <= _linedUpCount ? _linedUpCount - step : 0;
        }

        /// <summary>
        /// Plays the entry at <paramref name="slot"/> under shuffle as a jump
        /// along the order the Queue screen shows - <paramref name="before"/>,
        /// it, then <paramref name="after"/>, all slots - rather than as a song
        /// pulled out of it: what was above it counts as played, and what was
        /// below it plays next in the order it was shown. Without this the
        /// song tapped moved up to sit under the one it replaced, and the
        /// songs it was tapped past dropped below it.
        /// </summary>
        public void JumpInShuffledOrder(int slot, IReadOnlyList<int> before, IReadOnlyList<int> after)
        {
            var tracks = _currentPlaylist.Tracks;
            if (slot < 0 || slot >= tracks.Count)
                return;

            // The songs lined up by hand play next whatever the order says,
            // so the ones still lined up after the jump stay out of it.
            var linedUpEnd = slot + LinedUpAfterMoving(_queueIndex, slot);

            _shufflePlayed.Clear();
            _shufflePlayedOrder.Clear();
            foreach (var played in before)
            {
                if (played >= 0 && played < tracks.Count && _shufflePlayed.Add(tracks[played].Id))
                    _shufflePlayedOrder.Add(tracks[played].Id);
            }
            _shuffleOrder = after.Where(s => s >= 0 && s < tracks.Count && s != slot && !(s > slot && s <= linedUpEnd)).ToList();
            _shuffledFor = tracks;

            Play(tracks[slot], slot);
        }

        // Makes tracks the queue and starts the one at index, part-way through
        // it when startAt says so - an album picked back up from the shelf.
        public void PlayQueueFrom(IReadOnlyList<Track> tracks, int index, TimeSpan startAt)
        {
            if (index < 0 || index >= tracks.Count)
                return;

            SetCurrentPlaylist(QueueOf(tracks));
            Play(tracks[index], index, startAt: startAt > TimeSpan.Zero ? startAt : null);
        }

        // Everything after the track is known to be playable. Split out only so
        // the deferred path below can rejoin here rather than restating it.
        private void Start(Track track, bool immediate, TimeSpan? startAt)
        {
            _logger.LogInformation("Playing {Title} by {Artist} ({Path})", track.Title, track.Artists, LogPath.Short(track.Path));

            // Everything owed to the track being left behind, before anything
            // about the new one is set - see _positionTrack on why the order
            // matters.
            LeavePlayingTrack();

            // Before Play, like everything else here about the song being
            // left: a position reported by the new one must not be written
            // down as the old one's.
            AlbumProgress.TrackStarted(track, IsShuffleEnabled);

            _parked = false;
            _parkedStartAt = null;
            _playheadMs = startAt is { } at ? (long)at.TotalMilliseconds : 0;
            SelectedTrack = track;
            CurrentlyPlayingTrack = track;

            // Both worked out before Play, not after: Play can raise Playing
            // synchronously on some heads, and ApplyPendingSeek reads _pendingSeek
            // from that handler.
            _pendingSeek = startAt ?? ResumeTargetFor(track);
            _positionTrack = track.RememberPlaybackPosition ? track : null;
            _lastKnownTimeMs = 0;
            _listen.Begin(track);

            _audioManager.Play(track, immediate);
            ApplyVolumeAdjustment(track);

            // Arms decode-ahead for whichever track should follow this one,
            // so the gapless pipeline can splice it in with no gap.
            ArmUpcoming(GetUpcomingEntry(track, _queueIndex).Track);

            // The last song of the queue: Endless Play asks for what follows
            // it now, while it plays, so the answer can be armed behind it.
            _ranOut = false;
            ContinueEndlesslyAfter(track);

            // Nothing about the play is written down yet: LastPlayedAt and
            // the count move together once the track has been heard (see
            // ListenMeter and Library.IncrementPlayCount).
            SaveQueue();
        }

        // The browser path: the stream URL is a round trip away (a ticket has to
        // be minted for this exact track - see StreamTicketUrlResolver), so the
        // start finishes when it lands instead of on this stack. Every other
        // head resolves synchronously and never reaches here.
        //
        // Back onto the UI thread, because Start touches observable properties
        // the view is bound to. The generation check is what makes a slow
        // resolve safe: pressing Next twice while the first URL is still in
        // flight must not have the first track suddenly take over once it
        // arrives - only the most recent request may still start something.
        private void StartWhenResolved(Task<Track?> pending, int generation, bool immediate, TimeSpan? startAt)
        {
            _ = pending.ContinueWith(resolved => Dispatcher.UIThread.Post(() =>
            {
                if (generation != _playGeneration)
                {
                    _logger.LogDebug("Discarding a stream URL that arrived after another track was started");
                    return;
                }

                if (resolved.IsCompletedSuccessfully && resolved.Result is { } playable)
                    Start(playable, immediate, startAt);
                else
                    LogUnplayable(null, resolved);
            }));
        }

        // Hands the audio pipeline whatever should follow the current track.
        // Deferred exactly like the start above when the URL isn't in hand yet -
        // which is also what primes the browser's ticket cache, so auto-advance
        // onto a streamed track normally finds a URL already minted rather than
        // pausing for one.
        private void ArmUpcoming(Track? upcoming)
        {
            // Decode-ahead starts a track at its beginning and splices it in
            // with no gap, which is the one thing a track that resumes part-way
            // through must not do. Arming nothing means the advance goes through
            // the ordinary Play path on EndReached instead - a small gap, and
            // the right position.
            if (upcoming != null && ResumeTargetFor(upcoming) != null)
                upcoming = null;

            var pending = ResolveForPlaybackAsync(upcoming);
            if (pending.IsCompleted)
            {
                // Same faulted-task care as Play above - arming nothing is the
                // right answer for a track that could not be resolved, and it
                // is what SetUpcoming(null) already means.
                SetUpcoming(pending.IsCompletedSuccessfully ? pending.Result : null);
                return;
            }

            var generation = _playGeneration;
            _ = pending.ContinueWith(resolved => Dispatcher.UIThread.Post(() =>
            {
                // Nothing to arm for a track that is no longer the current one's
                // successor.
                if (generation == _playGeneration)
                    SetUpcoming(resolved.IsCompletedSuccessfully ? resolved.Result : null);
            }));
        }

        private void SetUpcoming(Track? playable)
        {
            _armedPlayable = playable;
            _audioManager.SetUpcoming(playable);
        }

        // The playable copy last handed to SetUpcoming - for a streamed track,
        // the one carrying the stream URL the pipeline is decoding ahead from.
        private Track? _armedPlayable;

        // What Play starts: the track made playable afresh, or - when that
        // fails - the copy armed for it, if it is the track armed. A track that
        // fails makes the pipeline promote what was armed behind it on its
        // own (GaplessCoordinator.HandleDrainedOrFaulted), and the skip that
        // follows here plays that same track. Resolving it again asks whether
        // the server is reachable right now, and on a phone whose network is
        // changing every few seconds the answer can be no - from a real
        // phone log: the next song played for two and a half minutes behind a
        // Now Playing sheet still showing the one that had failed, because
        // the skip gave up at "no stream URL could be built" and never got as
        // far as saying what was playing. The armed copy's URL is the one the
        // pipeline already opened; if it no longer works, that fails like any
        // other track.
        private Task<Track?> ResolveOrUseArmed(Track track)
        {
            var pending = ResolveForPlaybackAsync(track);
            if (_armedPlayable is not { } armed || armed.Id != track.Id
                || (pending.IsCompletedSuccessfully && pending.Result != null))
                return pending;
            return OrArmed(pending, armed);

            async Task<Track?> OrArmed(Task<Track?> resolving, Track fallback)
            {
                try
                {
                    if (await resolving is { } resolved)
                        return resolved;
                }
                catch (Exception ex)
                {
                    LogUnplayable(track, Task.FromException<Track?>(ex));
                }
                _logger.LogInformation("Playing {Title} from the stream it was armed with", track.Title);
                return fallback;
            }
        }

        // One line for either way a track fails to become playable: the
        // resolver answered "no" (already logged by it, with the reason), or it
        // threw, which is a bug in the resolver worth naming here rather than
        // swallowing silently.
        private void LogUnplayable(Track? track, Task<Track?> resolve)
        {
            if (resolve.Exception is { } ex)
                _logger.LogWarning(ex, "Resolving {Title} for playback threw instead of declining it", track?.Title);
        }

        // A track ready to hand to IAudioManager, or null if it is not playable
        // right now. A local file passes straight through; a placeholder needs a
        // stream URL from the peer that holds it, and gets a transient copy
        // carrying that URL rather than having its own Path mutated - the
        // placeholder lives in Library.Tracks and a stream URL must never be
        // persisted there.
        //
        // Clone() rather than a `with` expression on a record, because Clone
        // keeps Track.Id: the copy is still the same track as far as the play
        // queue is concerned. A differing Path once made the copy compare
        // unequal to the queued placeholder, so IndexOf returned -1 and
        // auto-advance jumped back to the front of the queue.
        //
        // A task because one head cannot answer without a network round trip -
        // see IStreamUrlResolver. Everywhere else the returned task is already
        // completed and playback still starts on the caller's own stack.
        private async Task<Track?> ResolveForPlaybackAsync(Track? track)
        {
            if (track == null || track.Path != null)
                return track;

            string? streamUrl = null;
            if (_streamUrlResolver != null)
                streamUrl = await _streamUrlResolver.ResolveAsync(track);

            if (streamUrl == null)
            {
                // Already logged by the resolver, with the actual reason.
                _logger.LogWarning("Not playing {Title}: it is not downloaded and no stream URL could be built", track.Title);
                return null;
            }

            var streaming = track.Clone();
            streaming.Path = streamUrl;
            return streaming;
        }

        // Set while a song is parked: the queue played out and wound back to
        // its first track, the output stopped under the song playing, or the
        // queue was restored at launch. Something is "currently playing" as far
        // as the rest of the app and the OS now-playing card are concerned, but
        // nothing is loaded behind it, so play has to start that track - from
        // _parkedStartAt, when it was left part-way - rather than resume.
        private bool _parked;
        private TimeSpan? _parkedStartAt;

        private void ParkAt(Track track, int index, TimeSpan? startAt)
        {
            _queueIndex = index;
            _parked = true;
            _parkedStartAt = startAt > TimeSpan.Zero ? startAt : null;
            _playheadMs = (long)(_parkedStartAt?.TotalMilliseconds ?? 0);
            SelectedTrack = track;
            CurrentlyPlayingTrack = track;
            OnPropertyChanged(nameof(IsPlaying));
        }

        // The album finished. Rather than clearing the current track - which is
        // what a stop does, and which takes the Lock Screen/Control Center card
        // down with it - the queue is wound back to its first track and left
        // there, paused at the beginning. The card stays up showing that track,
        // so the album can be started again from it without opening the app,
        // and pressing play anywhere does exactly what it says.
        //
        // Only ever reached with nothing playing: the audio manager raises
        // PlayedOut after it has put its own output down. See
        // GaplessAudioManager.CheckWhetherPlayedOut.
        private void ParkAtTopOfQueue()
        {
            // The finished track's own bookkeeping - its resume position (the
            // EndReached handler has already cleared it, but a queue that ran
            // out after a run of failures has not) and its volume adjustment,
            // which must not be left applied to whatever plays next.
            LeavePlayingTrack();
            LetGoOfLeftSong(-1);

            var first = _currentPlaylist.Tracks.FirstOrDefault();
            _logger.LogInformation(
                "Queue played out; parking at {Title}", first?.Title ?? "nothing - the queue is empty");
            // Endless Play's answer, if one is still coming, starts playing.
            _ranOut = _endless != null;

            ParkInQueue(0);
            SaveQueue();
        }

        // Parks at this slot, or the last one when it is past the end, and
        // on nothing at all when the queue is empty.
        private void ParkInQueue(int slot)
        {
            var tracks = _currentPlaylist.Tracks;
            if (tracks.Count > 0)
            {
                slot = Math.Clamp(slot, 0, tracks.Count - 1);
                ParkAt(tracks[slot], slot, null);
                return;
            }

            _queueIndex = -1;
            _parked = false;
            CurrentlyPlayingTrack = null;
            OnPropertyChanged(nameof(IsPlaying));
        }

        // The seek bar's seek, from any thread. Paused, the place is latched
        // here since no position tick will report it; parked, nothing is
        // loaded to seek, so it becomes where play will start.
        public void Seek(float position) => OnUiThread(() =>
        {
            if (CurrentlyPlayingTrack is not { } track)
                return;

            position = Math.Clamp(position, 0f, 1f);
            var lengthMs = _audioManager.Length > 0 && !_parked
                ? _audioManager.Length
                : (long)track.Duration.TotalMilliseconds;
            var targetMs = (long)(lengthMs * (double)position);

            // A resume point still waiting on Playing must not undo this.
            _pendingSeek = null;
            _playheadMs = targetMs;
            if (_parked)
            {
                _parkedStartAt = targetMs > 0 ? TimeSpan.FromMilliseconds(targetMs) : null;
                return;
            }

            if (_positionTrack != null)
                _lastKnownTimeMs = targetMs;
            _audioManager.Position = position;
        });

        public void PlayOrPause(Track track)
        {
            if (_audioManager.IsPlaying)
            {
                _audioManager.Pause();
            }
            else if (_parked && CurrentlyPlayingTrack is { } parked)
            {
                // Parked: there is nothing to resume - the coordinator let its
                // decoder go, or never had one - so this starts the parked song,
                // from where it was left, which is what the card showing it
                // promises.
                Play(parked, _queueIndex, startAt: _parkedStartAt);
            }
            else
            {
                if (CanResume)
                {
                    _audioManager.Resume();
                }
                else
                {
                    Play(track);
                }
            }
        }

        // ── Per-track playback options ─────────────────────────────────────
        //
        // Three options that live on the Track and only mean anything at the
        // moment it starts or stops playing: resume where it left off, stay out
        // of shuffle's way, and play at its own volume. See Track's section of
        // the same name for what each one is for; this is where they take
        // effect.

        // ── The shuffled order ────────────────────────────────────────────
        //
        // Shuffle plays the queue in an order dealt once, like a shuffled deck,
        // rather than rolling for each song as the last one ends. Rolling each
        // time had two faults. A song could come round again before the rest
        // had played at all. And there was no upcoming order to show, so the
        // Queue page listed the queue as it stands - which is the library's
        // order, album after album - under a line saying the next song would
        // be picked from these at random; read as the queue, it looked like no
        // shuffle at all.
        //
        // _shuffleOrder is the slots still to come in this pass, in the order
        // they will play; the song playing is not among them, nor the songs
        // lined up by hand behind it, which play first anyway (see
        // _linedUpCount). _shufflePlayed is the songs this pass has already
        // played, by Id, so that an order dealt again - after the queue
        // changes - does not play them twice - and _shufflePlayedOrder the same
        // songs in the order they played, which is what the Queue page lists
        // above the song playing. A pass ends when nothing is left to deal, and
        // the next starts over with everything but the song playing.
        private List<int> _shuffleOrder = [];
        private IReadOnlyList<Track>? _shuffledFor;
        private readonly HashSet<Guid> _shufflePlayed = [];
        private readonly List<Guid> _shufflePlayedOrder = [];

        /// <summary>The slots of <see cref="CurrentPlaylist"/> still to play in
        /// this shuffle pass, in the order they will - what the Queue page
        /// lists after the song playing and the ones lined up by hand. Empty
        /// with shuffle off.</summary>
        public IReadOnlyList<int> ShuffleUpcomingSlots =>
            Shuffles ? ShuffleOrderFor(_currentPlaylist.Tracks, QueueIndex).ToList() : [];

        /// <summary>The slots of <see cref="CurrentPlaylist"/> this shuffle pass
        /// has played, in the order it played them, not counting the song
        /// playing - what the Queue page lists above it. Empty with shuffle
        /// off.</summary>
        public IReadOnlyList<int> ShufflePlayedSlots
        {
            get
            {
                if (!Shuffles || _shufflePlayedOrder.Count == 0)
                    return [];

                // Copies of one song take their slots in turn, as in Deal.
                var tracks = _currentPlaylist.Tracks;
                var current = QueueIndex;
                var slotsOf = new Dictionary<Guid, Queue<int>>();
                for (var i = 0; i < tracks.Count; i++)
                {
                    if (i == current)
                        continue;
                    if (!slotsOf.TryGetValue(tracks[i].Id, out var slots))
                        slotsOf[tracks[i].Id] = slots = new Queue<int>();
                    slots.Enqueue(i);
                }

                var played = new List<int>(_shufflePlayedOrder.Count);
                foreach (var id in _shufflePlayedOrder)
                {
                    if (slotsOf.TryGetValue(id, out var slots) && slots.Count > 0)
                        played.Add(slots.Dequeue());
                }
                return played;
            }
        }

        // Previous under shuffle: the song that played before this one, not the
        // one before it in the queue - which under shuffle is nothing that was
        // heard. The song left goes back to the top of the order, with the
        // songs lined up behind it, so Next returns to it rather than dealing
        // another; a press with nothing played before starts the song again.
        private (Track? Track, int Index) StepBackInShuffledOrder(Track current, int currentIndex)
        {
            var tracks = _currentPlaylist.Tracks;
            var at = _shufflePlayedOrder.LastIndexOf(current.Id);
            for (var before = (at >= 0 ? at : _shufflePlayedOrder.Count) - 1; before >= 0; before--)
            {
                var slot = SlotOf(tracks, _shufflePlayedOrder[before], except: currentIndex);
                if (slot < 0)
                    continue;

                if (at >= 0)
                {
                    _shufflePlayedOrder.RemoveAt(at);
                    if (!_shufflePlayedOrder.Contains(current.Id))
                        _shufflePlayed.Remove(current.Id);
                }
                if (currentIndex >= 0)
                {
                    DealIfChanged(tracks, currentIndex);
                    var returning = Enumerable.Range(currentIndex, 1 + Math.Min(_linedUpCount, tracks.Count - 1 - currentIndex)).ToList();
                    _shuffleOrder.RemoveAll(returning.Contains);
                    _shuffleOrder.InsertRange(0, returning);
                }
                return (tracks[slot], slot);
            }

            return (current, currentIndex);
        }

        private static int SlotOf(IReadOnlyList<Track> tracks, Guid id, int except)
        {
            for (var i = 0; i < tracks.Count; i++)
            {
                if (i != except && tracks[i].Id == id)
                    return i;
            }
            return -1;
        }

        private void ForgetShuffleOrder()
        {
            _shuffleOrder = [];
            _shuffledFor = null;
            _shufflePlayed.Clear();
            _shufflePlayedOrder.Clear();
        }

        // A song starting is played, in this pass, wherever it was in the
        // order - the next one dealt, or a row tapped further down.
        private void NoteShufflePlayed(Track track)
        {
            if (!Shuffles)
                return;

            if (_shufflePlayed.Add(track.Id))
                _shufflePlayedOrder.Add(track.Id);
            if (ReferenceEquals(_shuffledFor, _currentPlaylist.Tracks))
                _shuffleOrder.Remove(_queueIndex);
        }

        // The order for this queue, dealt again when the queue is not the one
        // it was dealt for. A queue changes whole (copy-on-write - see
        // ReplaceQueueKeepingPlace), so a different list is a changed queue.
        private List<int> ShuffleOrderFor(IReadOnlyList<Track> tracks, int currentIndex)
        {
            DealIfChanged(tracks, currentIndex);

            // Everything has played: the next pass, with all of it again -
            // whether the order ran out as it played or was dealt empty.
            if (_shuffleOrder.Count == 0 && _shufflePlayed.Count > 0)
            {
                _shufflePlayed.Clear();
                _shufflePlayedOrder.Clear();
                if (currentIndex >= 0 && currentIndex < tracks.Count)
                {
                    _shufflePlayed.Add(tracks[currentIndex].Id);
                    _shufflePlayedOrder.Add(tracks[currentIndex].Id);
                }
                _shuffleOrder = Deal(tracks, currentIndex, keepOrderOf: []);
            }

            return _shuffleOrder;
        }

        private void DealIfChanged(IReadOnlyList<Track> tracks, int currentIndex)
        {
            if (ReferenceEquals(_shuffledFor, tracks))
                return;

            _shuffleOrder = Deal(tracks, currentIndex, keepOrderOf: _shuffledFor is { } dealtFor
                ? _shuffleOrder.Where(slot => slot < dealtFor.Count).Select(slot => dealtFor[slot]).ToList()
                : []);
            _shuffledFor = tracks;
        }

        // The slots left to deal, shuffled - except that songs still to come
        // from the order this replaces keep their places relative to each other,
        // so taking one song out of the queue, or lining one up, does not
        // reshuffle everything else on the Queue page. Songs new to the order
        // go in at random places among them.
        private List<int> Deal(IReadOnlyList<Track> tracks, int currentIndex, List<Track> keepOrderOf)
        {
            var linedUpEnd = currentIndex >= 0 ? currentIndex + _linedUpCount : -1;
            var free = new Dictionary<Track, Queue<int>>();
            for (var i = 0; i < tracks.Count; i++)
            {
                if (i == currentIndex || (i > currentIndex && i <= linedUpEnd))
                    continue;
                if (tracks[i].IgnoreWhenShuffling || _shufflePlayed.Contains(tracks[i].Id))
                    continue;
                if (!free.TryGetValue(tracks[i], out var slots))
                    free[tracks[i]] = slots = new Queue<int>();
                slots.Enqueue(i);
            }

            // Copies of one song take their slots in turn, so a queue holding
            // it twice keeps both.
            var kept = new List<int>();
            foreach (var track in keepOrderOf)
            {
                if (free.TryGetValue(track, out var slots) && slots.Count > 0)
                    kept.Add(slots.Dequeue());
            }

            var added = free.Values.SelectMany(slots => slots).ToList();
            for (var i = added.Count - 1; i > 0; i--)
            {
                var j = _random.Next(i + 1);
                (added[i], added[j]) = (added[j], added[i]);
            }

            // The two merged at random, each place taken from one or the other
            // in proportion to what each has left: every arrangement of the new
            // songs among the kept ones equally likely, the kept ones still in
            // their order, and one pass over the lot - "Shuffle" on the whole
            // library is sixteen thousand songs, dealt on the UI thread.
            var order = new List<int>(kept.Count + added.Count);
            int k = 0, a = 0;
            while (k < kept.Count || a < added.Count)
            {
                var keptLeft = kept.Count - k;
                var addedLeft = added.Count - a;
                order.Add(_random.Next(keptLeft + addedLeft) < keptLeft ? kept[k++] : added[a++]);
            }

            return order;
        }

        // Where this track should start, or null for "at the beginning" - which
        // covers the option being off, nothing recorded yet, and the two edge
        // cases worth naming: a position in the first few seconds is not worth
        // restoring, and one within a few seconds of the end would restart the
        // track only to have it end immediately.
        private static readonly TimeSpan ResumeThreshold = TimeSpan.FromSeconds(5);

        private static TimeSpan? ResumeTargetFor(Track track)
        {
            if (!track.RememberPlaybackPosition || track.ResumePosition is not { } position)
                return null;

            if (position < ResumeThreshold)
                return null;

            if (track.Duration > TimeSpan.Zero && position > track.Duration - ResumeThreshold)
                return null;

            return position;
        }

        private void ApplyPendingSeek()
        {
            if (_pendingSeek is not { } target)
                return;

            _pendingSeek = null;

            // Length is what the decoder actually reports for the file being
            // played; Duration is what the tag said when it was scanned. They
            // normally agree, and where they don't the decoder is the one that
            // Position is a fraction of.
            var lengthMs = _audioManager.Length > 0
                ? _audioManager.Length
                : (long)((_positionTrack ?? CurrentlyPlayingTrack)?.Duration.TotalMilliseconds ?? 0);

            if (lengthMs <= 0)
                return;

            _audioManager.Position = (float)Math.Clamp(target.TotalMilliseconds / lengthMs, 0d, 1d);
            _listen.ResumedAt(target);
            _logger.LogDebug("Resuming at {Position}", target);
        }

        // Called whenever playback of the current track ends for any reason -
        // a new track starting, a stop, the queue emptying. Saves where it got
        // to and hands the volume back.
        private void LeavePlayingTrack()
        {
            SaveResumePosition();
            _positionTrack = null;
            RestoreVolume();
        }

        // The app is going away (quit on desktop, backgrounded on a phone) while
        // something may still be playing. Every other way of leaving a track
        // goes through a pause/stop/track-change event, and quitting goes
        // through none of them - so without this, listening to a podcast and
        // then quitting is precisely the case that loses the position, which is
        // the case the option exists for. Synchronous: Library writes the one
        // row on the spot, and there is no later to defer to.
        //
        // Wired in App.axaml.cs - the desktop window's Closing, and the
        // activatable lifetime's Deactivated on mobile.
        public void SavePlaybackState()
        {
            SaveResumePosition();
            AlbumProgress.Flush(synchronously: true);
            SaveQueue(synchronously: true);
        }

        // ── The queue between launches ────────────────────────────────────
        //
        // See PlayQueueStore. Written whenever a song starts, the queue is
        // edited, playback pauses, and the app goes away - the last with the
        // playhead, so a relaunch picks the song up where it was left.

        private readonly PlayQueueStore? _queueStore;

        // Where playback is in the song playing, latched off PositionChanged
        // like _lastKnownTimeMs but for every song, since the queue's place is
        // kept whether or not the song's own option to remember it is on.
        private long _playheadMs;

        private PlayQueueState? QueueSnapshot()
        {
            if (CurrentlyPlayingTrack is not { } playing)
                return null;

            var index = ResolveQueueIndex(playing);
            if (index < 0)
                return null;

            var entries = _currentPlaylist.ShownEntries;
            var ids = new List<Guid>(entries.Count);
            var rows = new List<Guid>(entries.Count);
            foreach (var entry in entries)
            {
                ids.Add(entry.Track!.Id);
                rows.Add(entry.EntryId);
            }

            // Quit during a song that has left: the next launch comes back to
            // the song after it, since it cannot come back to this one.
            if (_playingHasLeft)
            {
                ids.RemoveAt(index);
                rows.RemoveAt(index);
                if (ids.Count == 0)
                    return null;
                return new PlayQueueState(ids, Math.Min(index, ids.Count - 1), 0, Math.Max(0, _linedUpCount - 1),
                    _queueSource?.Id, _queueSource?.FollowsOrder ?? false, rows);
            }

            return new PlayQueueState(ids, index, _playheadMs, _linedUpCount,
                _queueSource?.Id, _queueSource?.FollowsOrder ?? false, rows);
        }

        private void SaveQueue(bool synchronously = false)
        {
            if (_queueStore == null || QueueSnapshot() is not { } state)
                return;

            try
            {
                if (synchronously)
                    _queueStore.Save(state);
                else
                    _ = SaveQueueAsync(_queueStore, state);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not save the queue");
            }
        }

        private async Task SaveQueueAsync(PlayQueueStore store, PlayQueueState state)
        {
            try
            {
                await store.SaveAsync(state);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not save the queue");
            }
        }

        // The queue left at the last launch, parked on the song that was
        // playing - nothing starts until play is pressed. Songs the library no
        // longer has are left out, and the place is the playing song's slot
        // among those that remain; if that song is one of the missing, there
        // is no place to come back to and nothing is restored.
        public void RestoreQueue()
        {
            if (_queueStore?.Load() is not { } state || CurrentlyPlayingTrack != null)
                return;
            if (state.Index < 0 || state.Index >= state.TrackIds.Count)
                return;

            var byId = new Dictionary<Guid, Track>();
            foreach (var track in _library.Tracks)
                byId.TryAdd(track.Id, track);

            var queue = new List<PlaylistEntry>(state.TrackIds.Count);
            var index = -1;
            var linedUp = 0;
            for (var i = 0; i < state.TrackIds.Count; i++)
            {
                if (!byId.TryGetValue(state.TrackIds[i], out var track))
                    continue;
                if (i == state.Index)
                    index = queue.Count;
                else if (i > state.Index && i <= state.Index + state.LinedUpCount)
                    linedUp++;
                queue.Add(state.EntryIds?.Count == state.TrackIds.Count
                    ? new PlaylistEntry(state.EntryIds[i], track)
                    : PlaylistEntry.Of(track));
            }

            if (index < 0)
                return;

            _currentPlaylist = QueueOf(queue);
            _queueSource = state.SourcePlaylistId is { } sourceId
                && _library.Playlists.FirstOrDefault(p => p.Id == sourceId) is { } source && CanFollow(source)
                    ? new QueueSource(source.Id, state.SourceFollowsOrder, source.Entries)
                    : null;
            _linedUpCount = linedUp;
            OnPropertyChanged(nameof(CurrentPlaylist));
            OnPropertyChanged(nameof(LinedUpCount));
            var parkedOn = queue[index].Track!;
            ParkAt(parkedOn, index, TimeSpan.FromMilliseconds(state.PositionMs));
            _logger.LogInformation("Restored a queue of {Count} songs, parked at {Title}", queue.Count, parkedOn.Title);
        }

        private void SaveResumePosition()
        {
            if (_positionTrack is not { } track || _lastKnownTimeMs <= 0)
                return;

            _library.RecordResumePosition(track, TimeSpan.FromMilliseconds(_lastKnownTimeMs));
        }

        // The track's own adjustment, handed to the audio manager as an offset
        // on top of whatever the user's volume currently is (see
        // IAudioManager.VolumeOffset). Nothing here touches Volume itself, so
        // the slider does not move, and a drag mid-track sets the volume this
        // offset then applies against rather than being fought over.
        private void ApplyVolumeAdjustment(Track track)
        {
            _audioManager.VolumeOffset = track.VolumeAdjustment;
            if (track.VolumeAdjustment != 0)
            {
                _logger.LogDebug(
                    "Per-track volume adjustment {Adjustment:+#;-#;0} for {Title}",
                    track.VolumeAdjustment, track.Title);
            }
        }

        private void RestoreVolume() => _audioManager.VolumeOffset = 0;

        public void Next()
        {
            if (CurrentlyPlayingTrack != null)
            {
                NoteVibeSkip();

                var currentIndex = ResolveQueueIndex(CurrentlyPlayingTrack);
                var next = GetNextEntry(CurrentlyPlayingTrack, currentIndex);

                // Alone in the queue after leaving the library: there is
                // nothing to skip to, and starting it again would fail.
                if (next.Track != null && !(_playingHasLeft && next.Index == currentIndex))
                {
                    // Inside the check, so an empty queue's Next - which goes
                    // nowhere - leaves the song uncounted.
                    if (_listen.Skip(CurrentlyPlayingTrack, _audioManager.Time))
                        CountSkip(CurrentlyPlayingTrack);

                    Play(next.Track, next.Index);
                }
            }
        }

        // How far into a track Previous() rewinds it instead of stepping back a
        // track - the CD player convention: a press a few seconds in restarts
        // the song, and a second press, now at the start, goes to the one
        // before it.
        private static readonly TimeSpan PreviousRewindThreshold = TimeSpan.FromSeconds(3);

        public void Previous()
        {
            if (CurrentlyPlayingTrack != null)
            {
                if (_audioManager.Time > PreviousRewindThreshold.TotalMilliseconds)
                {
                    _audioManager.Position = 0;
                    return;
                }

                var currentIndex = ResolveQueueIndex(CurrentlyPlayingTrack);
                var previous = Shuffles
                    ? StepBackInShuffledOrder(CurrentlyPlayingTrack, currentIndex)
                    : GetPreviousEntry(currentIndex);

                // Nothing before a song that has left: back to its start
                // rather than opening a file that may be gone.
                if (_playingHasLeft && previous.Index == currentIndex)
                {
                    _audioManager.Position = 0;
                    return;
                }

                if (previous.Track != null)
                {
                    Play(previous.Track, previous.Index);
                }
            }
        }
    }
}
