using System;

namespace Flower.Audio
{
    // The consuming side of an audio bridge, for a sink with no device
    // callback to drive it: QueuedOutputPump calls Render where a device would
    // call the bridge's render callback.
    internal interface IBridgeRenderer
    {
        // Pipeline frames queued in the bridge. Only the renderer consumes, so
        // this can only grow between a read of it and a Render.
        int AvailableFrames { get; }

        bool IsPrimed { get; }

        long FlushAcked { get; }

        // Runs the output stage over frameCount frames into destination, as
        // packed S24. Zero frames acknowledges a pending flush and renders
        // nothing.
        void Render(Span<byte> destination, int frameCount);
    }
}
