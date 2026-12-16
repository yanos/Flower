using System;
using System.Collections.Generic;

using Flower.Audio;

namespace Flower.Tests.TestSupport
{
    // Stands in for AVSampleBufferAudioRenderer and its synchronizer: records
    // what is enqueued, and leaves the clock to the test, which moves
    // PlayedFrames to say how much has been heard.
    internal sealed class FakeQueuedAudioOutput : IQueuedAudioOutput
    {
        public bool IsReadyForMoreData { get; set; } = true;

        public long PlayedFrames { get; set; }

        public bool ClockRunning { get; private set; }

        public int ResetCount { get; private set; }

        // Presentation frame and length of every buffer since the last Reset.
        public List<(long Frame, int Count)> Queued { get; } = [];

        public event EventHandler? FlushedAutomatically;

        // Every byte enqueued, resets included, for a test that runs the real
        // bridge on QueuedOutputSink's own thread.
        public List<byte> Captured { get; } = [];

        public void Enqueue(ReadOnlySpan<byte> frames, int frameCount, long presentationFrame)
        {
            lock (Captured)
            {
                Queued.Add((presentationFrame, frameCount));
                Captured.AddRange(frames);
            }
        }

        public void Play() => ClockRunning = true;

        public void Pause() => ClockRunning = false;

        public void Reset()
        {
            ClockRunning = false;
            PlayedFrames = 0;
            Queued.Clear();
            ResetCount++;
        }

        // What a route change does to the real one.
        public void FlushOnItsOwn()
        {
            Queued.Clear();
            FlushedAutomatically?.Invoke(this, EventArgs.Empty);
        }

        public void Dispose()
        {
        }
    }
}
