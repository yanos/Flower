using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

using Microsoft.Extensions.Logging;

using Miniaudio;

namespace Flower.Audio
{
    // Plays the shared ring through an IQueuedAudioOutput rather than a
    // device: on macOS, the AVSampleBufferAudioRenderer that RoutedAudioSink
    // switches to while the app is routed to AirPlay.
    //
    // The same bridge and feeder as MiniaudioSink, so the output stage (EQ,
    // volume, declick, dither) is the same C. The bridge finds its state by
    // device pointer and never reads the device, so a placeholder pointer
    // stands in for one, as OutputStageHarness does in the tests, and
    // QueuedOutputPump calls the render callback where a device would.
    public sealed unsafe class QueuedOutputSink : ISwitchableAudioSink
    {
        // See QueuedOutputPump for why no more than this is queued.
        private static readonly TimeSpan Lookahead = TimeSpan.FromSeconds(1.5);
        private static readonly TimeSpan StartAfter = TimeSpan.FromMilliseconds(200);

        private readonly IQueuedAudioOutput _output;
        private readonly ILogger<QueuedOutputSink> _logger;
        private readonly object _gate = new();
        private readonly object _stageGate = new();
        private readonly ManualResetEventSlim _awake = new(false);

        private NativeAudioBridge? _bridge;
        private ma_device* _deviceKey;
        private AudioFeeder? _feeder;
        private QueuedOutputPump? _pump;
        private Thread? _thread;
        private volatile bool _running;
        private bool _playing;
        private bool _disposed;

        private volatile AudioTimingSettings _timing = new AudioTimingSettings().Clamped();
        private float _targetGain = 1f;
        private Equalizer? _equalizer;
        private volatile int _volumePercent = 100;

        public QueuedOutputSink(IQueuedAudioOutput output, PcmFormat format, ILogger<QueuedOutputSink> logger)
        {
            _output = output;
            Format = format;
            _logger = logger;
        }

        public PcmFormat Format { get; }

        public bool IsPlaying => _playing;

        public event EventHandler? Playing;
        public event EventHandler? Paused;
        public event EventHandler? Stopped;

        // Never raised: losing the route is RoutedAudioSink's to report.
        public event EventHandler? OutputDeviceLost
        {
            add { }
            remove { }
        }

        public void Start(GaplessRingBuffer ringBuffer)
        {
            lock (_gate)
            {
                if (_bridge != null || _disposed)
                    return;

                var capacityFrames = _timing.NativeBufferMs * (long)Format.SampleRate / 1000;
                var bridge = NativeAudioBridge.TryCreate((int)capacityFrames, DeviceSampleFormat.S24, Format.SampleRate);
                if (bridge == null)
                {
                    _logger.LogError("Could not create the native audio bridge; the external route will be silent");
                    return;
                }

                _deviceKey = (ma_device*)NativeMemory.AllocZeroed(1);
                if (!bridge.AttachTo(_deviceKey))
                    _logger.LogError("The native audio bridge could not register the external route; it will be silent");

                lock (_stageGate)
                {
                    _bridge = bridge;
                    bridge.SetTargetGain(_targetGain);
                    bridge.SetEqualizer(_equalizer);
                    PushTiming(bridge);
                }

                _feeder = new AudioFeeder(ringBuffer, bridge, Format.SampleRate, () => _timing);
                _feeder.Start();
                _pump = new QueuedOutputPump(new BridgeRenderer(bridge, _deviceKey), _output, Format.SampleRate, Lookahead, StartAfter);

                _running = true;
                _thread = new Thread(Run)
                {
                    IsBackground = true,
                    Name = "Flower queued output",
                    Priority = ThreadPriority.Highest,
                };
                _thread.Start();
            }
        }

        private void Run()
        {
            while (_running)
            {
                if (!_awake.IsSet)
                {
                    _awake.Wait();
                    continue;
                }

                // A tick that moved nothing found the output full or the bridge
                // empty; either way there is time before the next.
                if (!_pump!.Tick())
                    Thread.Sleep(10);
            }
        }

        public int Volume
        {
            get => _volumePercent;
            set
            {
                var percent = Math.Clamp(value, 0, 100);
                _volumePercent = percent;
                lock (_stageGate)
                {
                    _targetGain = VolumeCurve.GainForPercent(percent);
                    _bridge?.SetTargetGain(_targetGain);
                }
            }
        }

        public void ApplyEqualizer(Equalizer? equalizer)
        {
            lock (_stageGate)
            {
                if (ReferenceEquals(_equalizer, equalizer))
                    return;

                _equalizer = equalizer;
                _bridge?.SetEqualizer(equalizer);
            }
        }

        public void ApplyTiming(AudioTimingSettings timing)
        {
            lock (_stageGate)
            {
                _timing = timing.Clamped();
                if (_bridge is { } bridge)
                    PushTiming(bridge);
            }
        }

        private void PushTiming(NativeAudioBridge bridge)
        {
            var timing = _timing;
            bridge.SetTiming(Frames(timing.GainRampMs), Frames(timing.DeclickFadeMs));
        }

        private int Frames(int milliseconds) => (int)(milliseconds * (long)Format.SampleRate / 1000);

        public long BufferedFrames
        {
            get
            {
                lock (_gate)
                    return (_feeder?.BufferedFrames ?? 0) + (_pump?.QueuedFrames ?? 0);
            }
        }

        public void Resume()
        {
            lock (_gate)
            {
                if (_pump == null || _playing)
                    return;

                _feeder!.Resume();
                _pump.Play();
                _awake.Set();
                _playing = true;
            }

            Playing?.Invoke(this, EventArgs.Empty);
        }

        public void Pause()
        {
            if (!Halt(stop: false))
                return;

            Paused?.Invoke(this, EventArgs.Empty);
        }

        public void Stop()
        {
            if (!Halt(stop: true))
                return;

            Stopped?.Invoke(this, EventArgs.Empty);
        }

        private bool Halt(bool stop)
        {
            lock (_gate)
            {
                if (_pump == null || !_playing)
                    return false;

                if (stop)
                    _pump.Stop();
                else
                    _pump.Pause();

                _feeder!.Pause();
                _awake.Reset();
                _playing = false;
                return true;
            }
        }

        public void DiscardBuffered()
        {
            lock (_gate)
            {
                if (_pump == null || _playing)
                    return;

                _pump.Stop();
                // Nothing renders while paused, which is the contract FlushNow
                // needs: the pump's Tick returns before touching the bridge.
                _bridge?.FlushNow();
            }
        }

        // There is one route and nothing to choose between.
        public IReadOnlyList<AudioOutputDevice> GetOutputDevices() => [];

        public string? OutputDeviceId => null;

        public void SetOutputDevice(string? deviceId)
        {
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed)
                    return;

                _disposed = true;
                _pump?.Stop();
                _running = false;
                _awake.Set();
                _thread?.Join(TimeSpan.FromSeconds(1));

                var feederExited = _feeder?.Stop() ?? true;
                lock (_stageGate)
                {
                    _bridge?.DetachFromDevice();
                    // A feeder still inside a Write keeps its bridge: see
                    // MiniaudioSink.CloseDevice.
                    if (feederExited)
                        _bridge?.Dispose();

                    _bridge = null;
                }

                if (_deviceKey != null)
                {
                    NativeMemory.Free(_deviceKey);
                    _deviceKey = null;
                }

                _output.Dispose();
            }
        }

        private sealed class BridgeRenderer(NativeAudioBridge bridge, ma_device* deviceKey) : IBridgeRenderer
        {
            public int AvailableFrames => bridge.Available / GaplessFormat.BytesPerFrame;

            public bool IsPrimed => bridge.IsPrimed;

            public long FlushAcked => bridge.FlushAcked;

            public void Render(Span<byte> destination, int frameCount)
            {
                // The callback ignores a null output, and an empty span pins to
                // null, so a zero-frame render would not acknowledge a flush.
                byte placeholder = 0;
                fixed (byte* output = destination)
                    NativeAudioBridge.RenderCallback(deviceKey, output != null ? output : &placeholder, null, (uint)frameCount);
            }
        }
    }
}
