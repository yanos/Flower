using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Timers;

using Timer = System.Timers.Timer;

using Avalonia.Threading;

using Microsoft.Extensions.Logging;


using Flower.Audio.Ffmpeg;
using Flower.Logging;
using Flower.Models;

namespace Flower.Audio
{
    // The one IAudioManager implementation used on every platform: decode
    // (via GaplessCoordinator/TrackDecoder) and render (via the injected
    // IAudioSink) are fully decoupled, so gapless playback itself needs
    // nothing platform-specific - and today no platform even differs: the
    // sink is MiniaudioSink everywhere, since Apple output routing turned out
    // to be a session concern rather than a sink one (see
    // docs/AIRPLAY-BLUETOOTH-PLAN.md Phase 2).
    public sealed class GaplessAudioManager : IAudioManager, IDisposable
    {
        // ~2s of canonical PCM - just enough headroom between the decoder
        // and the render sink to absorb normal scheduling jitter; the real
        // decode-ahead buffering for gapless transitions happens in each
        // TrackDecoder's own staging ring (see GaplessCoordinator), not here.
        private readonly GaplessRingBuffer _sharedRing;
        private readonly GaplessCoordinator _coordinator;
        private readonly IAudioSink _sink;
        private readonly IPlatformAudioSession? _platformAudioSession;
        private readonly Timer _positionTimer;
        private readonly ILogger<GaplessAudioManager> _logger;
        private long _lastDiagnosticTimestamp = Stopwatch.GetTimestamp();

        public event EventHandler? Paused;
        public event EventHandler? Stopped;
        public event EventHandler? Playing;
        public event EventHandler? PositionChanged;
        public event EventHandler? VolumeChanged;
        public event EventHandler? EndReached;
        public event EventHandler<TrackFailedEventArgs>? TrackFailed;
        public event EventHandler? PlayedOut;

        public GaplessAudioManager(
            IAudioSink sink,
            ILogger<GaplessAudioManager> logger,
            ILogger<GaplessCoordinator>? coordinatorLogger = null,
            ILogger<FfmpegTrackDecoder>? ffmpegDecoderLogger = null)
            : this(StartSink(sink), sink, logger, coordinatorLogger, ffmpegDecoderLogger)
        {
        }

        private GaplessAudioManager(
            GaplessRingBuffer sharedRing,
            IAudioSink sink,
            ILogger<GaplessAudioManager> logger,
            ILogger<GaplessCoordinator>? coordinatorLogger,
            ILogger<FfmpegTrackDecoder>? ffmpegDecoderLogger)
            : this(sharedRing,
                   new GaplessCoordinator(sharedRing, coordinatorLogger, ffmpegDecoderLogger: ffmpegDecoderLogger, format: sink.Format),
                   sink, logger, sinkAlreadyStarted: true)
        {
        }

        // The whole of the canonical format's ordering, in one place because
        // getting it wrong is silent: the sample format has to be asked for
        // when the sink opens a device (that open is the device's chance to
        // refuse it) and before any decoder is constructed against it, and the
        // sink's Start is also what settles the rate. Everything downstream -
        // the coordinator, its staging rings, every decoder - is built after
        // this returns, from the sink's Format.
        private static GaplessRingBuffer StartSink(IAudioSink sink)
        {
            // Before the open, because the open is what freezes the rate. A
            // platform whose output is not ready yet answers "what rate are
            // you?" with a placeholder, and that placeholder is then the
            // pipeline's rate forever - see IPlatformAudioSession.
            //
            // Read off the static seam rather than taken as an argument because
            // this runs from a constructor initialiser, which is the same
            // reason the instance field below defaults to it. Null on every
            // platform that has no session work to do, which is every platform
            // but iOS - so this is one unconditional line here rather than a
            // platform test.
            PlatformAudioSession.Current?.PrepareForOutput();

            // The device tells MiniaudioSink its native rate during Start,
            // which is after this - so the ring is sized for the fallback
            // rather than for what the device will say. The conservative 48k
            // gives 44.1k a little more than two seconds of headroom and
            // higher-rate devices a little less.
            var ring = new GaplessRingBuffer(2 * (int)GaplessFormat.DefaultSampleRate * GaplessFormat.BytesPerFrame);
            sink.Start(ring);
            return ring;
        }

        // Lets tests substitute a GaplessCoordinator built against a fake
        // ITrackDecoder factory, so this class's own glue logic (Time/
        // Position math, event forwarding, Play/Resume/Pause/Stop
        // delegation) can be exercised without a real LibVLC - mirrors
        // GaplessCoordinator's own fake-decoder-factory constructor, which
        // exists for exactly the same reason.
        public GaplessAudioManager(
            GaplessRingBuffer sharedRing,
            GaplessCoordinator coordinator,
            IAudioSink sink,
            ILogger<GaplessAudioManager> logger,
            IPlatformAudioSession? platformAudioSession = null,
            bool sinkAlreadyStarted = false)
        {
            _sink = sink;
            _logger = logger;
            _platformAudioSession = platformAudioSession ?? PlatformAudioSession.Current;

            _sharedRing = sharedRing;
            _coordinator = coordinator;
            _coordinator.EndReached += track =>
            {
                // Trace: PlaylistControlViewModel logs the same event with the
                // track title and the queue decision it led to, which is the
                // version worth reading. This one is the plumbing underneath it.
                _logger.LogTrace("EndReached: {Path}", LogPath.Short(track.Path));
                EndReached?.Invoke(this, EventArgs.Empty);
            };
            _coordinator.TrackFailed += track =>
            {
                // Warning, not Information: this is a file the user asked for
                // and did not get. The user is told too (MainViewModel's
                // playback notice, from PlaybackFailed); this is the line that
                // says which file and why.
                _logger.LogWarning("Playback failed for {Path} - decode error, skipping", LogPath.Short(track.Path));
                TrackFailed?.Invoke(this, new TrackFailedEventArgs(track));
            };

            // Unsubscribed in Dispose: the platform session is a process-wide
            // singleton set once at startup, so it outlives every manager built
            // against it - a test that builds and drops one must not leave it
            // still pausing a disposed sink.
            if (_platformAudioSession != null)
            {
                _platformAudioSession.OutputDeviceLost += OnOutputDeviceLost;
                _platformAudioSession.PlaybackInterrupted += OnPlaybackInterrupted;
                _platformAudioSession.PlaybackInterruptionEnded += OnPlaybackInterruptionEnded;
            }

            // The same fact from the other direction, and deliberately the
            // same handler: on iOS only the AVAudioSession can see a route
            // vanish, and everywhere else only the sink's own backend can. The
            // two never both fire, and what to do about it is one decision, so
            // it is written once.
            _sink.OutputDeviceLost += OnOutputDeviceLost;

            _sink.Playing += (_, e) => Playing?.Invoke(this, e);
            _sink.Paused += (_, e) => Paused?.Invoke(this, e);
            _sink.Stopped += (_, e) => Stopped?.Invoke(this, e);
            _userVolume = _sink.Volume;
            if (!sinkAlreadyStarted)
                _sink.Start(_sharedRing);

            // The former VlcAudioManager's single MediaPlayer used to raise
            // PositionChanged on its own as it played; splitting decode from
            // render means nothing does that automatically anymore, so this
            // polls CurrentlyPlayingControlViewModel's seek bar/elapsed-time
            // dependency at the same cadence VLC's own event fired at.
            _positionTimer = new Timer(250);
            _positionTimer.Elapsed += (_, _) =>
            {
                if (IsPlaying)
                {
                    PositionChanged?.Invoke(this, EventArgs.Empty);
                    LogDiagnosticSnapshotIfDue();
                }

                CheckWhetherPlayedOut();
            };
            _positionTimer.Start();
        }

        public AudioFeatures Features => AudioFeatures.All;

        public bool IsPlaying => _sink.IsPlaying;

        // The user's own volume, kept here rather than read back off the sink:
        // the sink carries Volume + VolumeOffset, so once a track with its own
        // adjustment is playing the sink no longer knows what the user asked
        // for. Seeded from the sink so the slider starts where the backend
        // actually is.
        private int _userVolume;
        private int _volumeOffset;

        public int Volume
        {
            get => _userVolume;
            set
            {
                _userVolume = Math.Clamp(value, 0, 100);
                ApplyVolume();
                VolumeChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public int VolumeOffset
        {
            get => _volumeOffset;
            set
            {
                if (_volumeOffset == value)
                    return;

                _volumeOffset = value;
                ApplyVolume();
            }
        }

        private void ApplyVolume() => _sink.Volume = VolumeCurve.EffectivePercent(_userVolume, _volumeOffset);

        public float Position
        {
            get
            {
                var length = Length;
                return length > 0 ? (float)Time / length : 0f;
            }
            set => _coordinator.Seek(value);
        }

        public long Time
        {
            get
            {
                // Less whatever the sink has taken but not yet played: the
                // coordinator counts bytes read out of the shared ring, and a
                // sink that buffers downstream of it reads ahead of the
                // speaker by exactly that much.
                var format = _coordinator.Format;
                var framesProduced = Math.Max(0,
                    _coordinator.CurrentTrackBytesProduced / format.BytesPerFrame - _sink.BufferedFrames);
                return (long)(framesProduced / (double)format.SampleRate * 1000);
            }
        }

        public long Length => (long)(_coordinator.CurrentTrack?.Duration.TotalMilliseconds ?? 0);

        public void Play(Track track, bool immediate = true)
        {
            _logger.LogInformation(
                "Playback requested: {Title} ({Path}), tagged duration {DurationMs}ms, immediate={Immediate}",
                track.Title, LogPath.Short(track.Path), track.Duration.TotalMilliseconds, immediate);
            _coordinator.Play(track, immediate);
            _platformAudioSession?.ActivateForPlayback();
            _sink.Resume();
        }

        public void SetUpcoming(Track? next) => _coordinator.SetUpcoming(next);

        public void Resume()
        {
            _logger.LogInformation("Playback resumed at {ElapsedMs}ms", Time);
            _platformAudioSession?.ActivateForPlayback();
            _sink.Resume();
        }

        // Deliberately does NOT hand the platform audio session back, which
        // Stop below still does. On iOS the session is what makes Flower the
        // "now playing" app, so deactivating it takes the Lock Screen/Control
        // Center card down with it - and a pause is not the end of listening,
        // it is the middle of it. The card has to survive a pause for the same
        // reason every other music player's does: it is where playback is
        // resumed from, and having it vanish the instant it is used is worse
        // than the one thing giving it up buys, which is telling whatever
        // Flower interrupted that it may resume. See AppleAudioSession, and
        // PlaylistControlViewModel's park-at-the-top-of-the-queue handler for
        // the other half of keeping that card alive.
        public void Pause()
        {
            _logger.LogInformation("Playback paused at {ElapsedMs}ms; IsPlaying={IsPlaying}", Time, IsPlaying);
            _pausedForLostDeviceAt = 0;
            _sink.Pause();
        }

        public void Stop()
        {
            _logger.LogInformation("Playback stopped at {ElapsedMs}ms; IsPlaying={IsPlaying}", Time, IsPlaying);
            _pausedForLostDeviceAt = 0;
            // Sink first: its stop fades the output down over
            // TransportFadeMs, and the coordinator's Reset() would leave it
            // nothing but silence to fade.
            var wasPlaying = _sink.IsPlaying;
            _sink.Stop();
            _coordinator.Stop();
            if (wasPlaying)
                _platformAudioSession?.DeactivateAfterPlayback();
        }

        // Built here, at the rate the sink renders, which nothing above this
        // class needs to know.
        public void ApplyEqualizer(EqualizerSettings? settings) =>
            _sink.ApplyEqualizer(settings == null ? null : Equalizer.BuildFrom(settings, _coordinator.Format.SampleRate));

        public void ApplyAudioTiming(AudioTimingSettings timing) => _sink.ApplyTiming(timing);

        public IReadOnlyList<AudioOutputDevice> GetOutputDevices() => _sink.GetOutputDevices();

        public string? OutputDeviceId => _sink.OutputDeviceId;

        public void SetOutputDevice(string? deviceId)
        {
            _logger.LogInformation("Output device changed to {DeviceId}", deviceId ?? "the system default");
            _sink.SetOutputDevice(deviceId);
        }

        // How long the "nothing left anywhere" condition below has held, or 0
        // while it is not holding at all.
        private long _playedOutSince;

        // Long enough that an auto-advance in flight always wins the race. The
        // queue decision is made on the decode thread (see
        // GaplessCoordinator.HandleDrainedOrFaulted) and the Play it leads to
        // is posted to the UI thread, so there is a window in which nothing is
        // decoding and the ring may legitimately be empty while the next track
        // is already on its way. Four position ticks of silence is not that
        // window.
        //
        // Settable only so a test need not spend a real second of wall clock
        // proving the condition holds; nothing in the app changes it.
        internal TimeSpan QuietBeforePlayedOut { get; set; } = TimeSpan.FromMilliseconds(1000);

        // The queue ran out: the last track's decode finished, nothing was
        // armed behind it (repeat off at the end of the album), and the tail it
        // left in the ring has now been rendered too. Nothing else notices -
        // the coordinator drops its current decoder and says so in the log, but
        // the sink goes on asking for samples and getting silence, so without
        // this the device stays open and the app looks like it is still
        // playing.
        //
        // Put down rather than stopped: Pause leaves the platform audio session
        // alone, and the session is what keeps the Lock Screen card up. The
        // card is the point - PlayedOut is what PlaylistControlViewModel parks
        // the queue back at its first track on, so the album that just finished
        // can be started again from the card without opening the app.
        internal void CheckWhetherPlayedOut()
        {
            if (!_sink.IsPlaying
                || _coordinator.CurrentTrack != null
                || _sharedRing.AvailableBytes > 0
                || _sink.BufferedFrames > 0)
            {
                _playedOutSince = 0;
                return;
            }

            var now = Stopwatch.GetTimestamp();
            if (_playedOutSince == 0)
            {
                _playedOutSince = now;
                return;
            }

            if (Stopwatch.GetElapsedTime(_playedOutSince, now) < QuietBeforePlayedOut)
                return;

            _playedOutSince = 0;
            _logger.LogInformation("Nothing left to play and nothing buffered; putting playback down at the end of the queue");

            // Onto the UI thread, same contract as every other event this class
            // raises (see MiniaudioSink's own OutputDeviceLost post): the timer
            // runs on a threadpool thread, and both the sink's Paused event and
            // PlayedOut land in ViewModels the view is bound to.
            PostToUiThread(() =>
            {
                _sink.Pause();
                _coordinator.Stop();
                PlayedOut?.Invoke(this, EventArgs.Empty);
            });
        }

        // Settable so a test can run the hand-off inline instead of needing a
        // real dispatcher loop; nothing in the app changes it.
        internal Action<Action> PostToUiThread { get; set; } = action => Dispatcher.UIThread.Post(action);

        private void LogDiagnosticSnapshotIfDue()
        {
            var now = Stopwatch.GetTimestamp();
            var previous = Volatile.Read(ref _lastDiagnosticTimestamp);
            if (Stopwatch.GetElapsedTime(previous, now) < TimeSpan.FromSeconds(10))
                return;

            if (Interlocked.CompareExchange(ref _lastDiagnosticTimestamp, now, previous) != previous)
                return;

            _coordinator.LogDiagnosticSnapshot(renderStarted: _sink.IsPlaying);
        }

        // The user's headphones/Bluetooth output disappeared. Pausing is what
        // every music app on the platform does; the alternative is Flower
        // carrying on at full volume through the handset speaker, or the
        // laptop's, in a quiet room. Routed through Pause() rather than
        // straight at the sink so this leaves exactly the state a tapped pause
        // button would, the now-playing card included.
        //
        // Reached from either reporter - IPlatformAudioSession on iOS,
        // IAudioSink everywhere else - because the decision is the same one
        // whichever of them noticed. Both arrive on the UI thread by contract.
        private void OnOutputDeviceLost(object? sender, EventArgs e)
        {
            if (!IsPlaying)
                return;

            _logger.LogInformation("Output device disappeared; pausing playback");
            Pause();
            _pausedForLostDeviceAt = Stopwatch.GetTimestamp();
        }

        // When a lost device last paused playback, or 0 once anything else has
        // paused or stopped it since. iOS reports AirPods taken by another
        // device as a lost route and an interruption at the same moment, and
        // the route can land first: its pause must not make the interruption
        // think Flower was already paused, or iOS's later offer to resume is
        // turned down.
        private long _pausedForLostDeviceAt;

        // How close the two have to be to count as one event. Not open-ended:
        // headphones unplugged before a call must not make the call's end
        // start the music. Settable only so a test can make "long ago" now.
        internal TimeSpan SameMomentAsLostDevice { get; set; } = TimeSpan.FromSeconds(1);

        private bool PausedForLostDeviceJustNow() =>
            _pausedForLostDeviceAt != 0
            && Stopwatch.GetElapsedTime(_pausedForLostDeviceAt) < SameMomentAsLostDevice;

        // Unlike a lost output device, an interruption is expected to end, and
        // whether Flower was playing when it began is the whole question at
        // that point: a call arriving while the app sits paused must not leave
        // it playing when the call ends.
        private bool _wasPlayingWhenInterrupted;

        private void OnPlaybackInterrupted(object? sender, EventArgs e)
        {
            _wasPlayingWhenInterrupted = IsPlaying || PausedForLostDeviceJustNow();
            if (!IsPlaying)
                return;

            _logger.LogInformation("Audio interrupted; pausing playback");
            Pause();
        }

        private void OnPlaybackInterruptionEnded(object? sender, PlaybackInterruptionEndedEventArgs e)
        {
            var wasPlaying = _wasPlayingWhenInterrupted;
            _wasPlayingWhenInterrupted = false;

            if (!wasPlaying || !e.ShouldResume)
            {
                _logger.LogInformation(
                    "Audio interruption ended; staying paused (was playing: {WasPlaying}, may resume: {ShouldResume})",
                    wasPlaying, e.ShouldResume);
                return;
            }

            // Resume rather than Play: the coordinator still holds the track and
            // its position, and this is the same road the play button takes -
            // including re-activating the session the OS took away.
            _logger.LogInformation("Audio interruption ended; resuming playback");
            Resume();
        }

        public void Dispose()
        {
            if (_platformAudioSession != null)
            {
                _platformAudioSession.OutputDeviceLost -= OnOutputDeviceLost;
                _platformAudioSession.PlaybackInterrupted -= OnPlaybackInterrupted;
                _platformAudioSession.PlaybackInterruptionEnded -= OnPlaybackInterruptionEnded;
            }

            _sink.OutputDeviceLost -= OnOutputDeviceLost;

            _positionTimer.Dispose();
            _coordinator.Dispose();
            _sink.Dispose();
        }
    }
}
