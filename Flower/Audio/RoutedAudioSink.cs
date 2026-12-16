using System;
using System.Collections.Generic;

using Avalonia.Threading;

using Microsoft.Extensions.Logging;

namespace Flower.Audio
{
    // Plays through the local sink, and through a second sink while the app is
    // routed somewhere the local one cannot reach: on macOS, AirPlay picked in
    // Flower's route button (IExternalAudioRoute). Both sinks read the same
    // ring, so only the active one is ever resumed.
    //
    // A switch while playing carries on on the other side, skipping what the
    // sink left behind had buffered. A switch back to local that the user did
    // not choose is a receiver lost, and reported as OutputDeviceLost exactly
    // like an unplugged device: still playing until GaplessAudioManager's
    // pause, so the Mac's speakers never start up in its place.
    public sealed class RoutedAudioSink : IAudioSink
    {
        private readonly ISwitchableAudioSink _local;
        private readonly IExternalAudioRoute _route;
        private readonly Func<PcmFormat, ISwitchableAudioSink> _createExternal;
        private readonly ILogger<RoutedAudioSink> _logger;
        private readonly Action<Action> _post;
        private readonly object _gate = new();

        private ISwitchableAudioSink? _external;
        private bool _onExternal;
        private bool _switching;
        private bool _holdingPlay;

        // What the external sink is given when it is made, at Start.
        private Equalizer? _equalizer;
        private AudioTimingSettings? _timing;

        public RoutedAudioSink(
            ISwitchableAudioSink local,
            IExternalAudioRoute route,
            Func<PcmFormat, ISwitchableAudioSink> createExternal,
            ILogger<RoutedAudioSink> logger,
            Action<Action>? post = null)
        {
            _local = local;
            _route = route;
            _createExternal = createExternal;
            _logger = logger;
            _post = post ?? (action => Dispatcher.UIThread.Post(action));

            Subscribe(_local);
        }

        public event EventHandler? Playing;
        public event EventHandler? Paused;
        public event EventHandler? Stopped;
        public event EventHandler? OutputDeviceLost;

        private ISwitchableAudioSink Active => _onExternal && _external != null ? _external : _local;

        public bool IsPlaying
        {
            get
            {
                lock (_gate)
                    return _holdingPlay || Active.IsPlaying;
            }
        }

        public int Volume
        {
            get => _local.Volume;
            set
            {
                lock (_gate)
                {
                    _local.Volume = value;
                    if (_external != null)
                        _external.Volume = value;
                }
            }
        }

        public PcmFormat Format => _local.Format;

        public long BufferedFrames
        {
            get
            {
                lock (_gate)
                    return Active.BufferedFrames;
            }
        }

        public void Start(GaplessRingBuffer ringBuffer)
        {
            lock (_gate)
            {
                _local.Start(ringBuffer);

                // Made now, because the local sink's open is what settles the
                // pipeline's rate, and both must render at it.
                var external = _createExternal(_local.Format);
                external.Volume = _local.Volume;
                external.ApplyEqualizer(_equalizer);
                if (_timing != null)
                    external.ApplyTiming(_timing);

                external.Start(ringBuffer);
                Subscribe(external);
                _external = external;
            }

            _route.Changed += OnRouteChanged;
            if (_route.IsActive)
                ApplyRoute();
        }

        public void ApplyEqualizer(Equalizer? equalizer)
        {
            lock (_gate)
            {
                _equalizer = equalizer;
                _local.ApplyEqualizer(equalizer);
                _external?.ApplyEqualizer(equalizer);
            }
        }

        public void ApplyTiming(AudioTimingSettings timing)
        {
            lock (_gate)
            {
                _timing = timing;
                _local.ApplyTiming(timing);
                _external?.ApplyTiming(timing);
            }
        }

        public void Resume()
        {
            lock (_gate)
            {
                _holdingPlay = false;
                Active.Resume();
            }
        }

        public void Pause()
        {
            lock (_gate)
            {
                if (!_holdingPlay)
                {
                    Active.Pause();
                    return;
                }

                _holdingPlay = false;
            }

            Paused?.Invoke(this, EventArgs.Empty);
        }

        public void Stop()
        {
            lock (_gate)
            {
                if (!_holdingPlay)
                {
                    Active.Stop();
                    return;
                }

                _holdingPlay = false;
            }

            Stopped?.Invoke(this, EventArgs.Empty);
        }

        // The local sink's devices, whichever route is playing: the external
        // route is chosen in the route picker, not here.
        public IReadOnlyList<AudioOutputDevice> GetOutputDevices() => _local.GetOutputDevices();

        public string? OutputDeviceId => _local.OutputDeviceId;

        public void SetOutputDevice(string? deviceId) => _local.SetOutputDevice(deviceId);

        private void OnRouteChanged(object? sender, EventArgs e) => _post(ApplyRoute);

        private void ApplyRoute()
        {
            var lost = false;
            lock (_gate)
            {
                var toExternal = _route.IsActive && _external != null;
                if (toExternal == _onExternal)
                    return;

                var from = Active;
                var wasPlaying = _holdingPlay || from.IsPlaying;
                var byUser = _route.ChangedByUser;
                _logger.LogInformation(
                    "Output moving to the {Route} route ({Reason}); playing={Playing}",
                    toExternal ? "external" : "local", byUser ? "chosen in the route picker" : "not chosen in Flower", wasPlaying);

                _switching = true;
                try
                {
                    from.Pause();
                    from.DiscardBuffered();
                    _onExternal = toExternal;

                    if (wasPlaying && (toExternal || byUser))
                    {
                        _holdingPlay = false;
                        Active.Resume();
                    }
                    else if (wasPlaying)
                    {
                        _holdingPlay = true;
                        lost = true;
                    }
                }
                finally
                {
                    _switching = false;
                }
            }

            if (lost)
                OutputDeviceLost?.Invoke(this, EventArgs.Empty);
        }

        private void Subscribe(ISwitchableAudioSink sink)
        {
            sink.Playing += (s, e) => Forward(s, Playing, e);
            sink.Paused += (s, e) => Forward(s, Paused, e);
            sink.Stopped += (s, e) => Forward(s, Stopped, e);
            sink.OutputDeviceLost += (s, e) => Forward(s, OutputDeviceLost, e);
        }

        // Only the active sink speaks for this one, and not while a switch is
        // pausing one and resuming the other: playback never stopped.
        private void Forward(object? sender, EventHandler? handler, EventArgs e)
        {
            lock (_gate)
            {
                if (_switching || !ReferenceEquals(sender, Active))
                    return;
            }

            handler?.Invoke(this, e);
        }

        public void Dispose()
        {
            _route.Changed -= OnRouteChanged;
            _external?.Dispose();
            _local.Dispose();
        }
    }
}
