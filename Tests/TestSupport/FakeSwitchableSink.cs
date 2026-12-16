using System;
using System.Collections.Generic;

using Flower.Audio;

namespace Flower.Tests.TestSupport
{
    // A sink that only records what RoutedAudioSink tells it, raising the
    // events a real one would. Reads nothing from the ring.
    internal sealed class FakeSwitchableSink : ISwitchableAudioSink
    {
        public event EventHandler? Playing;
        public event EventHandler? Paused;
        public event EventHandler? Stopped;
        public event EventHandler? OutputDeviceLost;

        public bool IsPlaying { get; private set; }

        public int Volume { get; set; } = 100;

        public PcmFormat Format { get; set; } = PcmFormat.Default;

        public bool Started { get; private set; }

        public int DiscardCount { get; private set; }

        public long BufferedFrames { get; set; }

        public AudioTimingSettings? Timing { get; private set; }

        public void Start(GaplessRingBuffer ringBuffer) => Started = true;

        public void ApplyEqualizer(Equalizer? equalizer)
        {
        }

        public void ApplyTiming(AudioTimingSettings timing) => Timing = timing;

        public void Resume()
        {
            if (IsPlaying)
                return;

            IsPlaying = true;
            Playing?.Invoke(this, EventArgs.Empty);
        }

        public void Pause()
        {
            if (!IsPlaying)
                return;

            IsPlaying = false;
            Paused?.Invoke(this, EventArgs.Empty);
        }

        public void Stop()
        {
            if (!IsPlaying)
                return;

            IsPlaying = false;
            Stopped?.Invoke(this, EventArgs.Empty);
        }

        public void DiscardBuffered() => DiscardCount++;

        public void RaiseOutputDeviceLost() => OutputDeviceLost?.Invoke(this, EventArgs.Empty);

        public IReadOnlyList<AudioOutputDevice> GetOutputDevices() => [];

        public string? OutputDeviceId => null;

        public void SetOutputDevice(string? deviceId)
        {
        }

        public void Dispose()
        {
        }
    }
}
