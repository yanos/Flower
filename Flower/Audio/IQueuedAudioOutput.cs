using System;

namespace Flower.Audio
{
    // An output that takes timestamped PCM ahead of time and plays it against
    // its own clock: AVSampleBufferAudioRenderer under an
    // AVSampleBufferRenderSynchronizer on macOS, the only API there whose audio
    // follows an AirPlay route picked in the app (docs/AIRPLAY-BLUETOOTH-PLAN.md).
    // QueuedOutputPump decides what goes in and when; this only carries it out.
    //
    // Frames are packed S24 stereo at the rate the output was made for, and
    // positions are frames on the clock's timeline, which Reset puts back at 0.
    public interface IQueuedAudioOutput : IDisposable
    {
        // Whether the output would take another buffer. An AirPlay route keeps
        // saying yes for minutes of audio, so this is a ceiling, not a target.
        bool IsReadyForMoreData { get; }

        // Where the clock is: the frame being played now.
        long PlayedFrames { get; }

        void Enqueue(ReadOnlySpan<byte> frames, int frameCount, long presentationFrame);

        // Runs the clock from wherever it stands.
        void Play();

        // Stops the clock, keeping what is queued.
        void Pause();

        // Stops the clock, drops everything queued and puts the clock back at 0.
        void Reset();

        // The output dropped what it had queued on its own, which is what a
        // route change does. Raised on any thread.
        event EventHandler? FlushedAutomatically;
    }
}
