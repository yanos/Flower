using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Timers;

using Avalonia.Media.Imaging;
using Avalonia.Threading;

using Microsoft.Extensions.Logging;

using Flower.Audio;
using Flower.Logging;
using Flower.Services;
using Flower.Models;

namespace Flower.ViewModels
{
    public class CurrentlyPlayingControlViewModel : ViewModelBase, IDisposable, AlbumArtLoader.IShowsAlbumArt
    {
        private readonly PlaylistControlViewModel _playlistControlViewModel;
        private readonly IAudioManager _audioManager;
        private readonly Library _library;
        private readonly AlbumArtLoader _albumArtLoader;

        private double _seekPosition;
        private bool _isUpdatingFromAudio;
        private Bitmap? _albumArt;

        // Debounces the seek bar: a drag fires SeekPosition's setter on
        // every pointer-move tick, and each one used to issue an immediate
        // native LibVLC seek. Firing those back-to-back, faster than a seek
        // can settle, was confirmed (via GaplessCoordinator/TrackDecoder
        // logging during a real repro) to wedge the decode pipeline
        // permanently - the shared ring's writer just stops producing PCM
        // forever, and the render sink starts repeating its last buffer.
        // Only the last position after a short pause in dragging is ever
        // actually sent to the audio manager.
        private readonly Timer _seekDebounceTimer;
        private float _pendingSeekPosition;

        // From the moment the thumb is moved until its seek has gone out, the
        // audio still reports where it was, and the 250ms position tick would
        // put the thumb back there: click, snap back, then jump to the click
        // once the seek lands. So the ticks leave the thumb alone while a seek
        // is pending. The generation, bumped on every move and read only on the
        // UI thread, keeps a seek that went out mid-drag from ending the hold
        // the drag still needs.
        private bool _seekPending;
        private int _seekGeneration;

        public Track? CurrentlyPlayingTrack => _playlistControlViewModel.CurrentlyPlayingTrack;

        public bool IsRepeatEnabled => _playlistControlViewModel.IsRepeatEnabled;

        public bool IsShuffleEnabled => _playlistControlViewModel.IsShuffleEnabled;

        // Always rendered (never IsVisible=false) so the control's height stays constant
        // whether or not a track is playing, instead of growing when playback starts.
        //
        // The year is parenthesised only when there is one: an untagged file used
        // to render a bare "()" after the album. Possible on any head, but caught
        // in the browser, where every row comes from a server whose own import
        // may not have had a year to give.
        // The album alone, with its year when there is one - the phone's Now
        // Playing gives the artist and the album a line each, each a way to
        // that artist or album, as the desktop's player bar does too.
        public string AlbumLine => CurrentlyPlayingTrack is { } track
            ? string.IsNullOrWhiteSpace(track.Year) || string.IsNullOrWhiteSpace(track.Album) ? track.Album ?? "" : $"{track.Album} ({track.Year})"
            : "";

        // The song playing's star, beside its name in the desktop's player
        // bar - set and cleared the way Track Info's star does it
        // (Library.SetStarred), so the change is kept and synced the same.
        public bool IsStarred => CurrentlyPlayingTrack?.Starred == true;

        public void ToggleStar()
        {
            if (CurrentlyPlayingTrack is not { } track)
                return;
            _library.SetStarred(track.Id.ToString(), !track.Starred);
            OnPropertyChanged(nameof(IsStarred));
            OnPropertyChanged(nameof(StarSpokenName));
        }

        // What a screen reader says for the phone's Now Playing controls, whose
        // icons and bare times say nothing by themselves.
        public string StarSpokenName => IsStarred ? "Star, starred" : "Star, not starred";
        public string ShuffleSpokenName => IsShuffleEnabled ? "Shuffle, on" : "Shuffle, off";
        public string RepeatSpokenName => IsRepeatEnabled ? "Repeat, on" : "Repeat, off";
        public string ArtistSpokenName => SpokenLink("Go to artist", CurrentlyPlayingTrack?.Artists);
        public string AlbumSpokenName => SpokenLink("Go to album", CurrentlyPlayingTrack?.Album);
        private static string SpokenLink(string action, string? name) =>
            string.IsNullOrWhiteSpace(name) ? action : $"{action}, {name}";
        public string PositionSpokenName => TotalTime is { } total
            ? $"Position, {ElapsedTime ?? "0:00"} of {total}"
            : "Position";

        // With nothing to play, the bar names the app and its build rather
        // than standing empty - the one place the version is on screen without
        // opening About.
        public string Title => CurrentlyPlayingTrack?.Title ?? "Flower";

        // The line under the title: who it is by, the way the phone's Now
        // Playing gives the artist a line of its own above the album's.
        public string ArtistLine => CurrentlyPlayingTrack is { } track
            ? track.Artists ?? ""
            : $"Version {AppVersion.Display}";

        // Not disposed on replacement, and deliberately so. These bitmaps come
        // from AlbumArtLoader, which caches them per album and hands the same
        // instance to every track row showing that album - disposing one here
        // would blank the list. The loader owns their lifetime (weak-referenced,
        // so the GC can still reclaim them); this only holds a reference.
        // Before the shared loader, each was a private decode this class had
        // made itself, and disposing was correct.
        public Bitmap? AlbumArt
        {
            get => _albumArt;
            private set { _albumArt = value; OnPropertyChanged(); }
        }

        public double SeekPosition
        {
            get => _seekPosition;
            set
            {
                _seekPosition = value;
                OnPropertyChanged();
                // Paused counts: a drag while paused is where play resumes.
                if (_isUpdatingFromAudio || CurrentlyPlayingTrack == null)
                    return;

                _pendingSeekPosition = (float)value;
                _seekPending = true;
                System.Threading.Interlocked.Increment(ref _seekGeneration);
                _seekDebounceTimer.Stop();
                _seekDebounceTimer.Start();
            }
        }

        public string? ElapsedTime => _audioManager.Time > 0
            ? FormatDuration(TimeSpan.FromMilliseconds(_audioManager.Time))
            : null;

        public string? TotalTime
        {
            get
            {
                var track = CurrentlyPlayingTrack;
                TimeSpan ts;
                if (track != null && track.Duration > TimeSpan.Zero)
                    ts = track.Duration;
                else if (_audioManager.Length > 0)
                    ts = TimeSpan.FromMilliseconds(_audioManager.Length);
                else
                    return null;
                return FormatDuration(ts);
            }
        }

        private static string FormatDuration(TimeSpan ts)
            => (int)ts.TotalHours > 0 ? ts.ToString(@"h\:mm\:ss") : ts.ToString(@"m\:ss");

        // Which track's art is wanted now. A remote fetch is a network round
        // trip (see AlbumArtLoader.LoadRemoteAsync), so pressing Next twice in
        // quick succession can land the first track's art after the second's -
        // the same out-of-order hazard PlaylistControlViewModel guards with its
        // own _playGeneration. Reading a local file was fast enough that this
        // never showed up before there was a browser head.
        private int _artGeneration;

        private void LoadAlbumArt(Track? track)
        {
            var generation = ++_artGeneration;

            if (track == null)
            {
                AlbumArt = null;
                return;
            }

            _ = Task.Run(async () =>
            {
                // The one implementation of "what is this track's art", shared
                // with the track list and TrackInfoWindow: the song's own
                // picture, so a song with none shows none.
                var bitmap = await _albumArtLoader.LoadAsync(track);

                Dispatcher.UIThread.Post(() =>
                {
                    if (generation == _artGeneration)
                        AlbumArt = bitmap;
                });
            });
        }

        public void AlbumArtReplaced() => LoadAlbumArt(_playlistControlViewModel.CurrentlyPlayingTrack);

        public CurrentlyPlayingControlViewModel(
            PlaylistControlViewModel playlistControlViewModel,
            IAudioManager audioManager,
            Library library,
            AlbumArtLoader albumArtLoader)
        {
            _playlistControlViewModel = playlistControlViewModel;
            _audioManager = audioManager;
            _library = library;
            _albumArtLoader = albumArtLoader;

            // Always showing a cover, or about to: one replaced is loaded again
            // for the song playing, whichever album it was (AlbumArtLoader.Shown).
            AlbumArtLoader.Shown(this);

            _seekDebounceTimer = new Timer(150) { AutoReset = false };
            _seekDebounceTimer.Elapsed += (_, _) =>
            {
                var generation = System.Threading.Volatile.Read(ref _seekGeneration);
                _playlistControlViewModel.Seek(_pendingSeekPosition);

                // Behind the seek and any tick already queued, so a tick read
                // before the seek went out is still held off. Paused, no tick
                // comes to update the elapsed time, so this does.
                Dispatcher.UIThread.Post(() =>
                {
                    if (generation == _seekGeneration)
                        _seekPending = false;
                    OnPropertyChanged(nameof(ElapsedTime));
                    OnPropertyChanged(nameof(PositionSpokenName));
                });
            };

            _subscriptions.Add<System.ComponentModel.PropertyChangedEventHandler>((s, e) =>
            {
                if (e.PropertyName == nameof(_playlistControlViewModel.CurrentlyPlayingTrack))
                {
                    OnPropertyChanged(nameof(CurrentlyPlayingTrack));
                    OnPropertyChanged(nameof(Title));
                    OnPropertyChanged(nameof(ArtistLine));
                    OnPropertyChanged(nameof(AlbumLine));
                    OnPropertyChanged(nameof(ArtistSpokenName));
                    OnPropertyChanged(nameof(AlbumSpokenName));
                    OnPropertyChanged(nameof(IsStarred));
                    OnPropertyChanged(nameof(StarSpokenName));
                    OnPropertyChanged(nameof(TotalTime));
                    OnPropertyChanged(nameof(PositionSpokenName));
                    LoadAlbumArt(_playlistControlViewModel.CurrentlyPlayingTrack);
                }
                else if (e.PropertyName == nameof(_playlistControlViewModel.IsRepeatEnabled))
                {
                    OnPropertyChanged(nameof(IsRepeatEnabled));
                    OnPropertyChanged(nameof(RepeatSpokenName));
                }
                else if (e.PropertyName == nameof(_playlistControlViewModel.IsShuffleEnabled))
                {
                    OnPropertyChanged(nameof(IsShuffleEnabled));
                    OnPropertyChanged(nameof(ShuffleSpokenName));
                }
            },
                h => _playlistControlViewModel.PropertyChanged += h, h => _playlistControlViewModel.PropertyChanged -= h);

            // Starred or unstarred from anywhere else - Track Info, a menu, a
            // sync from another device.
            _subscriptions.Add<EventHandler<TrackChangedEventArgs>>((_, e) =>
            {
                if ((e.Change & TrackChange.Starred) != 0 && CurrentlyPlayingTrack is { } track && e.Tracks.Contains(track))
                    Dispatcher.UIThread.Post(() =>
                    {
                        OnPropertyChanged(nameof(IsStarred));
                        OnPropertyChanged(nameof(StarSpokenName));
                    });
            },
                h => _library.TrackChanged += h, h => _library.TrackChanged -= h);

            _subscriptions.Add<EventHandler>((s, e) =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (!_seekPending)
                    {
                        _isUpdatingFromAudio = true;
                        SeekPosition = _audioManager.Position;
                        _isUpdatingFromAudio = false;
                    }
                    OnPropertyChanged(nameof(ElapsedTime));
                    OnPropertyChanged(nameof(TotalTime));
                    OnPropertyChanged(nameof(PositionSpokenName));
                });
            },
                h => _audioManager.PositionChanged += h, h => _audioManager.PositionChanged -= h);

            _subscriptions.Add<EventHandler>((s, e) =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    _isUpdatingFromAudio = true;
                    SeekPosition = 0;
                    _isUpdatingFromAudio = false;
                    OnPropertyChanged(nameof(ElapsedTime));
                    OnPropertyChanged(nameof(TotalTime));
                    OnPropertyChanged(nameof(PositionSpokenName));
                });
            },
                h => _audioManager.Stopped += h, h => _audioManager.Stopped -= h);
        }

        // Every event this class attaches to in its constructor, paired with
        // its teardown - see SubscriptionBag, and docs/ARCHITECTURE-REVIEW.md
        // Tier 2.3. The seek-debounce Timer is owned outright rather than
        // subscribed to, so it is disposed rather than unsubscribed.
        private readonly SubscriptionBag _subscriptions = new();

        public void Dispose()
        {
            _subscriptions.Dispose();
            _seekDebounceTimer.Dispose();
        }
    }
}
