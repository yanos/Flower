using System;
using System.Diagnostics;
using System.Threading;

using AVFoundation;

using CoreFoundation;

using CoreMedia;

using Flower.Audio;
using Flower.Logging;

using Foundation;

using Microsoft.Extensions.Logging;

namespace Flower.MacOS;

// Whether Flower's own output is routed to AirPlay. Nothing public says so,
// so a renderer that never plays is kept full of silence: on the Mac it takes
// about 1s, routed to AirPlay about 12s, because AirPlay 2 buffers ahead
// (measured on macOS 27 against Shairport Sync, docs/AIRPLAY-BLUETOOTH-PLAN.md).
// A route change empties it, so it is filled again and measured whenever a
// renderer reports one, and every RecheckInterval besides: one route change
// in five reached only the renderer that was playing.
public sealed class AppleAirPlayRoute : IExternalAudioRoute, IDisposable
{
    private const uint ProbeRate = 48000;
    private const int ProbeBufferFrames = (int)ProbeRate / 2;

    // Between the Mac's 1s and AirPlay's 12s.
    private const double AirPlayDepthSeconds = 4;

    private static readonly TimeSpan CheckInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan RecheckInterval = TimeSpan.FromSeconds(10);

    // A route change follows a pick by however long AirPlay takes to connect,
    // after the picker has closed.
    private static readonly TimeSpan PickerGrace = TimeSpan.FromSeconds(15);

    private readonly AVSampleBufferAudioRenderer _probe = new();
    private readonly AVSampleBufferRenderSynchronizer _clock = new();
    private readonly CMAudioFormatDescription _format = AppleQueuedAudioOutput.CreatePackedS24Format(ProbeRate);
    private readonly CMBlockBuffer _silence;
    private readonly DispatchQueue _queue = new("Flower AirPlay route probe");
    private readonly NSObject _flushObserver;
    private readonly Timer _timer;

    // Frames enqueued since the probe was last emptied; only touched on _queue.
    private long _probeFrames;
    private long _lastRecheck;

    private volatile bool _isActive;
    private volatile bool _changedByUser;
    private volatile bool _pickerOpen;
    private long _pickerClosedAt;
    private ILogger? _logger;

    public AppleAirPlayRoute()
    {
        _silence = CMBlockBuffer.FromMemoryBlock(new byte[ProbeBufferFrames * 6], 0, CMBlockBufferFlags.AssureMemoryNow, out _)!;
        _clock.Add(_probe);
        _flushObserver = AVSampleBufferAudioRenderer.Notifications.ObserveAudioRendererWasFlushedAutomatically(
            _probe, (_, _) => Recheck());
        _probe.RequestMediaData(_queue, Fill);
        _lastRecheck = Stopwatch.GetTimestamp();
        _timer = new Timer(_ => _queue.DispatchAsync(Check), null, CheckInterval, CheckInterval);
    }

    public bool IsActive => _isActive;

    public bool ChangedByUser => _changedByUser;

    public event EventHandler? Changed;

    private ILogger Logger => _logger ??= AppLogging.CreateLogger<AppleAirPlayRoute>();

    public IQueuedAudioOutput CreateOutput(uint sampleRate)
    {
        var output = new AppleQueuedAudioOutput(sampleRate);
        output.FlushedAutomatically += (_, _) => Recheck();
        return output;
    }

    // From AppleRoutePicker, on the main thread.
    internal void NotePickerOpened() => _pickerOpen = true;

    internal void NotePickerClosed()
    {
        _pickerOpen = false;
        Interlocked.Exchange(ref _pickerClosedAt, Stopwatch.GetTimestamp());
    }

    private bool UserIsChoosing() =>
        _pickerOpen
        || Interlocked.Read(ref _pickerClosedAt) is var closed and not 0
           && Stopwatch.GetElapsedTime(closed) < PickerGrace;

    private void Fill()
    {
        while (_probe.ReadyForMoreMediaData)
        {
            using var sample = CMSampleBuffer.CreateReadyWithPacketDescriptions(
                _silence, _format, ProbeBufferFrames, new CMTime(_probeFrames, (int)ProbeRate), null, out _);
            if (sample == null)
                return;

            _probe.Enqueue(sample);
            _probeFrames += ProbeBufferFrames;
        }
    }

    private void Recheck() => _queue.DispatchAsync(() =>
    {
        _probe.Flush();
        _probeFrames = 0;
        _lastRecheck = Stopwatch.GetTimestamp();
        Fill();
    });

    private void Check()
    {
        if (Stopwatch.GetElapsedTime(_lastRecheck) > RecheckInterval)
        {
            _probe.Flush();
            _probeFrames = 0;
            _lastRecheck = Stopwatch.GetTimestamp();
            Fill();
        }

        // Still filling, so the depth says nothing yet: mid-fill, a switch
        // between two AirPlay receivers would read as the Mac.
        if (_probe.ReadyForMoreMediaData)
            return;

        var depth = (double)_probeFrames / ProbeRate;
        var isAirPlay = depth > AirPlayDepthSeconds;
        if (isAirPlay == _isActive)
            return;

        _changedByUser = UserIsChoosing();
        _isActive = isAirPlay;
        Logger.LogInformation(
            "Flower's route is now {Route} ({Depth:F1}s buffered ahead){Chosen}",
            isAirPlay ? "AirPlay" : "this Mac", depth, _changedByUser ? ", chosen in the route picker" : "");
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        _timer.Dispose();
        _flushObserver.Dispose();
        _probe.StopRequestingMediaData();
        _probe.Flush();
        _probe.Dispose();
        _clock.Dispose();
        _silence.Dispose();
        _format.Dispose();
    }
}
