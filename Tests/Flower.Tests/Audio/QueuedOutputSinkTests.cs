using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;

using Flower.Audio;
using Flower.Tests.TestSupport;

using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace Flower.Tests.Audio
{
    // QueuedOutputSink runs the real native bridge with no device: its thread
    // calls the render callback against a placeholder device pointer, which is
    // what these check end to end, down to the S24 the renderer is handed.
    public class QueuedOutputSinkTests
    {
        private const int Frames = 4096;

        private static AudioTimingSettings Transparent() => new()
        {
            PrebufferMs = 0,
            RebufferMs = 0,
            TransportFadeMs = 0,
            DeclickFadeMs = 0,
            GainRampMs = 0,
            FadeOutWaitMs = 0,
        };

        private static short[] Ramp()
        {
            var samples = new short[Frames * (int)GaplessFormat.Channels];
            for (var i = 0; i < samples.Length; i++)
                samples[i] = (short)((i % 251) * 97 - 12000);

            return samples;
        }

        private static void WaitFor(Func<bool> condition)
        {
            var watch = Stopwatch.StartNew();
            while (!condition())
            {
                Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), "timed out");
                Thread.Sleep(5);
            }
        }

        private static int CapturedBytes(FakeQueuedAudioOutput output)
        {
            lock (output.Captured)
                return output.Captured.Count;
        }

        [Fact]
        public void Plays_the_ring_through_the_output_stage_into_the_output()
        {
            var ring = new GaplessRingBuffer(256 * 1024);
            var output = new FakeQueuedAudioOutput();
            using var sink = new QueuedOutputSink(output, PcmFormat.Default, NullLogger<QueuedOutputSink>.Instance);
            sink.ApplyTiming(Transparent());
            sink.Start(ring);

            var ramp = Ramp();
            ring.TryWrite(Pcm.FromS16(ramp));
            sink.Resume();
            WaitFor(() => CapturedBytes(output) >= Frames * 6);

            byte[] captured;
            lock (output.Captured)
                captured = output.Captured.Take(Frames * 6).ToArray();

            // From the second frame: the first is the declick's, which starts
            // from silence on a device too.
            for (var i = (int)GaplessFormat.Channels; i < ramp.Length; i++)
            {
                var s24 = captured[i * 3] | captured[i * 3 + 1] << 8 | (sbyte)captured[i * 3 + 2] << 16;
                Assert.InRange(s24 / 256.0 - ramp[i], -1.0, 1.0);
            }

            Assert.True(output.ClockRunning);
        }

        [Fact]
        public void A_seek_empties_the_output_and_queues_what_follows_from_a_fresh_clock()
        {
            var ring = new GaplessRingBuffer(256 * 1024);
            var output = new FakeQueuedAudioOutput();
            using var sink = new QueuedOutputSink(output, PcmFormat.Default, NullLogger<QueuedOutputSink>.Instance);
            sink.ApplyTiming(Transparent());
            sink.Start(ring);
            ring.TryWrite(Pcm.FromS16(Ramp()));
            sink.Resume();
            WaitFor(() => CapturedBytes(output) >= Frames * 6);

            ring.Reset();
            WaitFor(() => output.ResetCount == 1);
            ring.TryWrite(Pcm.FromS16(Ramp()));
            WaitFor(() => CapturedBytes(output) >= 2 * Frames * 6);

            lock (output.Captured)
            {
                Assert.Equal(0, output.Queued[0].Frame);
                Assert.Equal(Frames, output.Queued.Sum(b => b.Count));
            }
        }
    }
}
