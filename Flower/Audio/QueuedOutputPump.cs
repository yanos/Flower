using System;

namespace Flower.Audio
{
    // Moves rendered audio from the bridge into an IQueuedAudioOutput, standing
    // in for the device callback that drives the bridge on a miniaudio device.
    // Ticked by QueuedOutputSink's thread; everything here is ordinary logic a
    // fake output and renderer can drive.
    //
    // The output stage still runs in the bridge, so every control lags by what
    // sits queued in the output. That is why only Lookahead is queued, though an
    // AirPlay route would take minutes: AVSampleBufferAudioRenderer's own volume
    // never reached an AirPlay receiver, so volume and EQ have to stay in the
    // samples, and 1.5s queued put them about 2s behind on a receiver
    // (docs/AIRPLAY-BLUETOOTH-PLAN.md).
    internal sealed class QueuedOutputPump
    {
        private const int ChunkFrames = 1024;

        private readonly object _gate = new();
        private readonly IBridgeRenderer _source;
        private readonly IQueuedAudioOutput _output;
        private readonly long _lookaheadFrames;
        private readonly long _startFrames;
        private readonly byte[] _chunk;

        // Frames enqueued since the clock was last put back at 0, which is also
        // the presentation frame of the next one.
        private long _enqueued;
        private bool _clockRunning;
        private bool _playing;
        private long _lastFlushAcked;
        private volatile bool _flushedAutomatically;

        public QueuedOutputPump(IBridgeRenderer source, IQueuedAudioOutput output, uint sampleRate, TimeSpan lookahead, TimeSpan startAfter)
        {
            _source = source;
            _output = output;
            _lookaheadFrames = (long)(lookahead.TotalSeconds * sampleRate);
            _startFrames = (long)(startAfter.TotalSeconds * sampleRate);
            _chunk = new byte[ChunkFrames * DeviceSampleFormat.S24.BytesPerFrame()];
            _lastFlushAcked = source.FlushAcked;
            output.FlushedAutomatically += (_, _) => _flushedAutomatically = true;
        }

        public bool IsPlaying
        {
            get
            {
                lock (_gate)
                    return _playing;
            }
        }

        // Frames handed to the output and not played yet.
        public long QueuedFrames
        {
            get
            {
                lock (_gate)
                    return Queued();
            }
        }

        // How often the output was emptied and its clock restarted, for the log.
        public long ResetCount { get; private set; }

        public void Play()
        {
            lock (_gate)
            {
                if (_playing)
                    return;

                _playing = true;
                if (_clockRunning)
                    _output.Play();
            }
        }

        // Immediate on any route: the clock stops at once, and what is queued
        // stays to be resumed.
        public void Pause()
        {
            lock (_gate)
            {
                _playing = false;
                _output.Pause();
            }
        }

        public void Stop()
        {
            lock (_gate)
            {
                _playing = false;
                Reset();
            }
        }

        public bool Tick()
        {
            lock (_gate)
            {
                if (!_playing)
                    return false;

                if (_flushedAutomatically)
                {
                    _flushedAutomatically = false;
                    Reset();
                }

                // A seek flushes the bridge, and the audio queued in the output
                // is from before it. Rendering nothing is how the flush gets
                // acknowledged when the bridge has nothing to render.
                _source.Render(Span<byte>.Empty, 0);
                var acked = _source.FlushAcked;
                if (acked != _lastFlushAcked)
                {
                    _lastFlushAcked = acked;
                    Reset();
                }

                // The output ran dry and its clock kept going, so anything
                // enqueued now would already be late: start the clock again.
                if (_clockRunning && _output.PlayedFrames >= _enqueued && HasAudio())
                    Reset();

                var moved = 0;
                while (HasAudio() && _output.IsReadyForMoreData && Queued() < _lookaheadFrames)
                {
                    var frames = Math.Min(ChunkFrames, _source.AvailableFrames);
                    var bytes = _chunk.AsSpan(0, frames * DeviceSampleFormat.S24.BytesPerFrame());
                    _source.Render(bytes, frames);
                    _output.Enqueue(bytes, frames, _enqueued);
                    _enqueued += frames;
                    moved += frames;
                }

                // Started once there is enough to ride out a late tick, or once
                // the bridge has nothing more to give: the last of a queue.
                if (!_clockRunning && _enqueued > 0 && (_enqueued >= _startFrames || _source.IsPrimed && !HasAudio()))
                {
                    _output.Play();
                    _clockRunning = true;
                }

                return moved > 0;
            }
        }

        // Only what the bridge actually holds: an unprimed or empty bridge
        // renders silence, and silence queued ahead would delay what follows.
        private bool HasAudio() => _source.IsPrimed && _source.AvailableFrames > 0;

        private long Queued() => _clockRunning ? Math.Max(0, _enqueued - _output.PlayedFrames) : _enqueued;

        private void Reset()
        {
            _output.Reset();
            _enqueued = 0;
            _clockRunning = false;
            ResetCount++;
        }
    }
}
