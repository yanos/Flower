using System;
using System.Threading;

using Microsoft.Extensions.Logging.Abstractions;

using Flower.Audio;
using Flower.Models;
using Flower.Tests.TestSupport;

namespace Flower.Tests.Playback;

// Exercises GaplessAudioManager's own glue logic - Time/Position math,
// Volume passthrough, Play/Resume/Pause/Stop delegation, event forwarding -
// against a GaplessCoordinator built with a fake ITrackDecoder factory (via
// the internal test seam constructor), so none of this touches real LibVLC
// decode. GaplessCoordinator's own handover/idempotency/generation state
// machine is already covered in GaplessCoordinatorTests.cs and isn't
// re-tested here.
[Collection("GaplessFormat")]
public class GaplessAudioManagerTests
{
    private static Track T(string title, TimeSpan duration) =>
        new() { Title = title, Path = $"/music/{title}.mp3", Duration = duration };

    private static (GaplessAudioManager Manager, GaplessCoordinator Coordinator, FakeAudioSink Sink) Make(
        IPlatformAudioSession? platformAudioSession = null)
    {
        var ring = new GaplessRingBuffer(4096);
        var coordinator = new GaplessCoordinator(ring, (track, r) => new FakeTrackDecoder(track));
        var sink = new FakeAudioSink();
        var manager = new GaplessAudioManager(ring, coordinator, sink, NullLogger<GaplessAudioManager>.Instance, platformAudioSession);
        return (manager, coordinator, sink);
    }

    private static (GaplessAudioManager Manager, FakeTrackDecoder Decoder, FakeAudioSink Sink, GaplessRingBuffer Ring) PlayTrack(Track track)
    {
        // Large enough to hold several seconds of canonical PCM in one
        // TryWrite() call - Time/Position tests below write/read whole
        // multi-second chunks at once rather than looping in small pieces.
        var ring = new GaplessRingBuffer(10 * (int)PcmFormat.Default.SampleRate * PcmFormat.Default.BytesPerFrame);
        FakeTrackDecoder? created = null;
        var coordinator = new GaplessCoordinator(ring, (t, r) =>
        {
            created = new FakeTrackDecoder(t);
            return created;
        });
        var sink = new FakeAudioSink();
        var manager = new GaplessAudioManager(ring, coordinator, sink, NullLogger<GaplessAudioManager>.Instance);

        manager.Play(track);

        return (manager, created!, sink, ring);
    }

    [Fact]
    public void Play_starts_the_coordinator_and_resumes_the_sink()
    {
        var (manager, coordinator, sink) = Make();
        var track = T("A", TimeSpan.FromSeconds(10));

        manager.Play(track);

        Assert.Same(track, coordinator.CurrentTrack);
        Assert.True(sink.IsPlaying);
    }

    [Fact]
    public void Playback_acquires_and_releases_the_platform_audio_session()
    {
        var platformAudioSession = new RecordingPlatformAudioSession();
        var (manager, _, _) = Make(platformAudioSession);

        manager.Resume();
        manager.Pause();
        manager.Play(T("A", TimeSpan.FromSeconds(10)));
        manager.Stop();

        Assert.Equal(2, platformAudioSession.ActivationCount);

        // Only the stop. A pause deliberately keeps the session, because on
        // iOS the session is what keeps the Lock Screen card up and the card is
        // where a pause is undone - see GaplessAudioManager.Pause.
        Assert.Equal(1, platformAudioSession.DeactivationCount);
    }

    [Fact]
    public void Pausing_keeps_the_platform_audio_session()
    {
        var platformAudioSession = new RecordingPlatformAudioSession();
        var (manager, _, sink) = Make(platformAudioSession);

        manager.Play(T("A", TimeSpan.FromSeconds(10)));
        manager.Pause();

        Assert.False(sink.IsPlaying);
        Assert.Equal(0, platformAudioSession.DeactivationCount);
    }

    // The end of the album, and the two things it must leave behind: the output
    // put down (rather than a device left open rendering silence, which is what
    // the coordinator dropping its decoder used to leave) and a PlayedOut for
    // the ViewModel to park the queue on. Notably not a Stopped - see
    // IAudioManager.PlayedOut.
    [Fact]
    public void A_queue_that_runs_out_plays_out_once_the_tail_has_been_heard()
    {
        var (manager, decoder, sink, _) = PlayTrack(T("A", TimeSpan.FromSeconds(1)));
        manager.QuietBeforePlayedOut = TimeSpan.Zero;
        manager.PostToUiThread = action => action();

        var playedOut = 0;
        var stopped = 0;
        manager.PlayedOut += (_, _) => playedOut++;
        manager.Stopped += (_, _) => stopped++;

        // Nothing armed behind it, so the coordinator lets its decoder go and
        // the ring is all that is left - which nothing here ever filled.
        decoder.RaiseDrained();

        // The first check only starts the clock: a queue advancing on its own
        // passes through this same state for a moment.
        manager.CheckWhetherPlayedOut();
        Assert.Equal(0, playedOut);
        Assert.True(sink.IsPlaying);

        manager.CheckWhetherPlayedOut();

        Assert.Equal(1, playedOut);
        Assert.Equal(0, stopped);
        Assert.False(sink.IsPlaying);
    }

    // The window the quiet period exists for: the decode thread has finished a
    // track and the Play for the next one is still on its way, so the ring can
    // legitimately be empty with nothing decoding.
    [Fact]
    public void A_track_starting_before_the_quiet_period_is_out_is_not_a_played_out_queue()
    {
        var (manager, decoder, sink, _) = PlayTrack(T("A", TimeSpan.FromSeconds(1)));
        manager.PostToUiThread = action => action();

        var playedOut = 0;
        manager.PlayedOut += (_, _) => playedOut++;

        decoder.RaiseDrained();
        manager.CheckWhetherPlayedOut();

        manager.Play(T("B", TimeSpan.FromSeconds(1)));
        manager.CheckWhetherPlayedOut();

        Assert.Equal(0, playedOut);
        Assert.True(sink.IsPlaying);
    }

    [Fact]
    public void Stop_also_retires_the_current_decoder()
    {
        var (manager, decoder, _, _) = PlayTrack(T("A", TimeSpan.FromSeconds(1)));

        manager.Stop();

        Assert.True(decoder.RetireCalled);
    }

    // Time/Position are driven off the shared ring's actual consumption
    // (GaplessCoordinator.CurrentTrackBytesProduced), not
    // FakeTrackDecoder.BytesProduced directly - see GaplessCoordinatorTests
    // for why a decode-side counter can't stand in for real playback
    // position. These write/read through the real ring to simulate "the
    // decoder produced N bytes and the sink consumed them".
    [Fact]
    public void Time_is_bytes_consumed_from_the_ring_converted_to_milliseconds()
    {
        var (manager, _, _, ring) = PlayTrack(T("A", TimeSpan.FromSeconds(10)));

        // Play() resumed the sink, and the sink's pump reads the same ring
        // this test is about to read. The ring is single-consumer by
        // contract, so the pump has to be off before the test can stand in
        // for it - FakeAudioSink.Pause() does not return until it is.
        manager.Pause();

        // 2 seconds of canonical PCM, consumed by the sink.
        var bytes = PcmFormat.Default.SampleRate * PcmFormat.Default.BytesPerFrame * 2;
        ring.TryWrite(new byte[bytes]);
        ring.Read(new byte[bytes]);

        Assert.Equal(2000, manager.Time);
    }

    [Fact]
    public void Position_setter_delegates_to_the_coordinators_seek()
    {
        var (manager, decoder, _, _) = PlayTrack(T("A", TimeSpan.FromSeconds(10)));

        manager.Position = 0.25f;

        Assert.Equal(0.25f, decoder.LastSeekPosition);
    }

    // A decode error - e.g. a network outage partway through a streamed
    // track - reaches the coordinator as Faulted rather than Drained (see
    // TrackDecoder.EncounteredError). The pipeline handles both the same way
    // (advance or stop), but they surface as different events all the way up:
    // PlaylistControlViewModel counts a play on EndReached, so a track that
    // failed must not arrive there.
    [Fact]
    public void TrackFailed_is_forwarded_from_the_coordinator_when_the_decoder_faults()
    {
        var track = T("A", TimeSpan.FromSeconds(1));
        var (manager, decoder, _, _) = PlayTrack(track);
        Track? failed = null;
        var endReached = false;
        manager.TrackFailed += (_, e) => failed = e.Track;
        manager.EndReached += (_, _) => endReached = true;

        decoder.RaiseFaulted();

        Assert.Same(track, failed);
        Assert.False(endReached);
    }

    [Fact]
    public void PositionChanged_fires_periodically_while_playing()
    {
        var (manager, _, _) = Make();
        manager.Resume();

        var raisedCount = 0;
        manager.PositionChanged += (_, _) => Interlocked.Increment(ref raisedCount);

        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref raisedCount) > 0, TimeSpan.FromSeconds(2)),
            "PositionChanged should fire at least once within the polling interval while playing");
    }

    [Fact]
    public void PositionChanged_does_not_fire_while_paused()
    {
        var (manager, _, _) = Make();

        var raisedCount = 0;
        manager.PositionChanged += (_, _) => Interlocked.Increment(ref raisedCount);

        Thread.Sleep(500);

        Assert.Equal(0, Volatile.Read(ref raisedCount));
    }

    // docs/AIRPLAY-BLUETOOTH-PLAN.md Phase 2: iOS reports a vanished output
    // (AirPods out, Bluetooth speaker off, headphones unplugged) through the
    // platform session, every other platform reports the same thing through
    // the sink, and the response - pause rather than carry on out loud - is
    // shared logic that lives here, not on either of them.
    [Fact]
    public void A_vanished_output_device_pauses_playback()
    {
        var platformAudioSession = new RecordingPlatformAudioSession();
        var (manager, _, sink) = Make(platformAudioSession);
        var paused = 0;
        manager.Paused += (_, _) => paused++;

        manager.Play(T("A", TimeSpan.FromSeconds(10)));
        platformAudioSession.LoseOutputDevice();

        Assert.False(sink.IsPlaying);
        Assert.Equal(1, paused);

        // Routed through Pause() rather than straight at the sink, so this
        // lands in exactly the state a tapped pause button would - the session,
        // and with it the now-playing card, kept.
        Assert.Equal(0, platformAudioSession.DeactivationCount);
    }

    [Fact]
    public void A_vanished_output_device_is_ignored_when_nothing_is_playing()
    {
        var platformAudioSession = new RecordingPlatformAudioSession();
        var (manager, _, _) = Make(platformAudioSession);
        var paused = 0;
        manager.Paused += (_, _) => paused++;

        platformAudioSession.LoseOutputDevice();

        Assert.Equal(0, paused);
        Assert.Equal(0, platformAudioSession.DeactivationCount);
    }

    // The platform session is a process-wide singleton set once at startup, so
    // it outlives every manager built against it.
    [Fact]
    public void A_disposed_manager_stops_listening_for_output_device_loss()
    {
        var platformAudioSession = new RecordingPlatformAudioSession();
        var (manager, _, _) = Make(platformAudioSession);
        var paused = 0;
        manager.Paused += (_, _) => paused++;

        manager.Play(T("A", TimeSpan.FromSeconds(10)));
        manager.Dispose();
        platformAudioSession.LoseOutputDevice();

        Assert.Equal(0, paused);
        Assert.Equal(0, platformAudioSession.DeactivationCount);
    }

    // The desktop half of the same policy. There is no IPlatformAudioSession
    // on macOS/Windows/Linux at all; MiniaudioSink notices its own device
    // disappearing and reports it here instead, and lands on exactly the same
    // handler.
    [Fact]
    public void A_sink_reported_device_loss_pauses_playback_too()
    {
        var (manager, _, sink) = Make();
        var paused = 0;
        manager.Paused += (_, _) => paused++;

        manager.Play(T("A", TimeSpan.FromSeconds(10)));
        sink.RaiseOutputDeviceLost();

        Assert.False(sink.IsPlaying);
        Assert.Equal(1, paused);
    }

    [Fact]
    public void A_sink_reported_device_loss_is_ignored_when_nothing_is_playing()
    {
        var (manager, _, sink) = Make();
        var paused = 0;
        manager.Paused += (_, _) => paused++;

        sink.RaiseOutputDeviceLost();

        Assert.Equal(0, paused);
    }

    [Fact]
    public void A_disposed_manager_stops_listening_to_the_sink_for_device_loss()
    {
        var (manager, _, sink) = Make();
        var paused = 0;
        manager.Paused += (_, _) => paused++;

        manager.Play(T("A", TimeSpan.FromSeconds(10)));
        manager.Dispose();
        sink.RaiseOutputDeviceLost();

        Assert.Equal(0, paused);
    }

    // A phone call, Siri, an alarm: iOS has already silenced the app by the
    // time it says so, and the state has to follow or the transport controls
    // and the Lock Screen card go on claiming a track is playing in silence.
    [Fact]
    public void An_interruption_pauses_playback()
    {
        var platformAudioSession = new RecordingPlatformAudioSession();
        var (manager, _, _) = Make(platformAudioSession);
        var paused = 0;
        manager.Paused += (_, _) => paused++;

        manager.Play(T("A", TimeSpan.FromSeconds(10)));
        platformAudioSession.Interrupt();

        Assert.Equal(1, paused);
        Assert.False(manager.IsPlaying);
    }

    [Fact]
    public void Playback_resumes_when_the_interruption_ends_and_the_system_allows_it()
    {
        var platformAudioSession = new RecordingPlatformAudioSession();
        var (manager, _, _) = Make(platformAudioSession);

        manager.Play(T("A", TimeSpan.FromSeconds(10)));
        platformAudioSession.Interrupt();
        platformAudioSession.EndInterruption(shouldResume: true);

        Assert.True(manager.IsPlaying);
        // The OS took the session away with the interruption, so coming back
        // has to ask for it again rather than assume it is still held.
        Assert.Equal(2, platformAudioSession.ActivationCount);
    }

    // The flag is the OS's own answer to "may this app start again by itself",
    // and honouring it is what keeps a Flower that was interrupted into silence
    // from bursting into song in someone's pocket.
    [Fact]
    public void Playback_stays_paused_when_the_system_does_not_offer_to_resume()
    {
        var platformAudioSession = new RecordingPlatformAudioSession();
        var (manager, _, _) = Make(platformAudioSession);

        manager.Play(T("A", TimeSpan.FromSeconds(10)));
        platformAudioSession.Interrupt();
        platformAudioSession.EndInterruption(shouldResume: false);

        Assert.False(manager.IsPlaying);
    }

    // A call arriving while Flower sits paused must not leave it playing when
    // the call ends - ShouldResume means "you may", not "you were".
    [Fact]
    public void An_interruption_while_paused_does_not_start_playback_when_it_ends()
    {
        var platformAudioSession = new RecordingPlatformAudioSession();
        var (manager, _, _) = Make(platformAudioSession);

        manager.Play(T("A", TimeSpan.FromSeconds(10)));
        manager.Pause();
        platformAudioSession.Interrupt();
        platformAudioSession.EndInterruption(shouldResume: true);

        Assert.False(manager.IsPlaying);
    }

    // AirPods taken by another device reach iOS as a lost route and an
    // interruption at once, the route first. Its pause is not the user's, so
    // the interruption still counts Flower as playing.
    [Fact]
    public void Playback_resumes_after_an_interruption_that_came_with_a_lost_device()
    {
        var platformAudioSession = new RecordingPlatformAudioSession();
        var (manager, _, _) = Make(platformAudioSession);

        manager.Play(T("A", TimeSpan.FromSeconds(10)));
        platformAudioSession.LoseOutputDevice();
        platformAudioSession.Interrupt();
        platformAudioSession.EndInterruption(shouldResume: true);

        Assert.True(manager.IsPlaying);
    }

    [Fact]
    public void A_device_lost_long_before_an_interruption_keeps_it_paused_after()
    {
        var platformAudioSession = new RecordingPlatformAudioSession();
        var (manager, _, _) = Make(platformAudioSession);
        manager.SameMomentAsLostDevice = TimeSpan.Zero;

        manager.Play(T("A", TimeSpan.FromSeconds(10)));
        platformAudioSession.LoseOutputDevice();
        platformAudioSession.Interrupt();
        platformAudioSession.EndInterruption(shouldResume: true);

        Assert.False(manager.IsPlaying);
    }

    [Fact]
    public void A_disposed_manager_stops_listening_for_interruptions()
    {
        var platformAudioSession = new RecordingPlatformAudioSession();
        var (manager, _, _) = Make(platformAudioSession);
        var paused = 0;
        manager.Paused += (_, _) => paused++;

        manager.Play(T("A", TimeSpan.FromSeconds(10)));
        manager.Dispose();
        platformAudioSession.Interrupt();

        Assert.Equal(0, paused);
    }

    // The pipeline's sample rate is read off the device the sink opens and then
    // frozen for the life of the process, so a platform that needs to make its
    // output real before being asked has exactly one chance to do it: before
    // Start. iOS is that platform - an AVAudioSession that has never been
    // activated reports 8000Hz - and the cost of getting this ordering wrong is
    // a whole library resampled down to telephone bandwidth, which is in tune,
    // the right length, and therefore invisible to every other check here.
    //
    // Goes through the production constructor deliberately: the ordering under
    // test lives in StartSink, which the test-seam constructor skips.
    [Fact]
    public void The_platform_session_is_prepared_before_the_sink_opens_a_device()
    {
        var previousSession = PlatformAudioSession.Current;

        var sink = new FakeAudioSink();
        var session = new RecordingPlatformAudioSession();
        var sinkWasStartedFirst = true;
        session.OnPrepareForOutput = () => sinkWasStartedFirst = sink.IsStarted;

        try
        {
            PlatformAudioSession.Current = session;
            using var manager = new GaplessAudioManager(sink, NullLogger<GaplessAudioManager>.Instance);

            Assert.Equal(1, session.PrepareForOutputCount);
            Assert.False(sinkWasStartedFirst);
            Assert.True(sink.IsStarted);
        }
        finally
        {
            PlatformAudioSession.Current = previousSession;
        }
    }

    private sealed class RecordingPlatformAudioSession : IPlatformAudioSession
    {
        public int ActivationCount { get; private set; }
        public int DeactivationCount { get; private set; }
        public int PrepareForOutputCount { get; private set; }

        public event EventHandler? OutputDeviceLost;
        public event EventHandler? PlaybackInterrupted;
        public event EventHandler<PlaybackInterruptionEndedEventArgs>? PlaybackInterruptionEnded;

        // Lets a test observe the world at the moment PrepareForOutput runs,
        // which is the only thing that makes it worth calling at all.
        public Action? OnPrepareForOutput { get; set; }

        public void PrepareForOutput()
        {
            PrepareForOutputCount++;
            OnPrepareForOutput?.Invoke();
        }
        public void ActivateForPlayback() => ActivationCount++;
        public void DeactivateAfterPlayback() => DeactivationCount++;

        public void LoseOutputDevice() => OutputDeviceLost?.Invoke(this, EventArgs.Empty);

        public void Interrupt() => PlaybackInterrupted?.Invoke(this, EventArgs.Empty);

        public void EndInterruption(bool shouldResume) =>
            PlaybackInterruptionEnded?.Invoke(this, new PlaybackInterruptionEndedEventArgs(shouldResume));
    }
}
