using System;

using Flower.Audio;

namespace Flower.Tests.TestSupport
{
    // The bridge as QueuedOutputPump sees it: frames the feeder has written,
    // whether the prime latch has let them through, and flushes the render
    // acknowledges, which drop everything queued, as the C callback does.
    internal sealed class FakeBridgeRenderer : IBridgeRenderer
    {
        private bool _flushPending;

        public int AvailableFrames { get; set; }

        public bool IsPrimed { get; set; } = true;

        public long FlushAcked { get; private set; }

        public long RenderedFrames { get; private set; }

        // What a seek does: the feeder asks, and the next render acknowledges.
        public void RequestFlush() => _flushPending = true;

        public void Render(Span<byte> destination, int frameCount)
        {
            if (_flushPending)
            {
                _flushPending = false;
                AvailableFrames = 0;
                FlushAcked++;
            }

            var read = Math.Min(frameCount, AvailableFrames);
            AvailableFrames -= read;
            RenderedFrames += read;
        }
    }
}
