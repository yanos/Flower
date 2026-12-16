using System;

namespace Flower.Audio
{
    // An output the app itself can be routed to that the local device API
    // cannot reach. On macOS that is AirPlay: AVRoutePickerView routes the
    // app's own AVFoundation output, not CoreAudio's default device, so
    // miniaudio never hears about it (docs/AIRPLAY-BLUETOOTH-PLAN.md).
    // RoutedAudioSink switches to a QueuedOutputSink over CreateOutput while
    // IsActive. Set by the platform head as PlatformAudioManager.ExternalRoute.
    public interface IExternalAudioRoute
    {
        bool IsActive { get; }

        // IsActive changed. Raised on any thread.
        event EventHandler? Changed;

        // Whether the latest change came from the user choosing in the route
        // picker. A route that falls back to local without that is a lost
        // receiver, which pauses like an unplugged device.
        bool ChangedByUser { get; }

        IQueuedAudioOutput CreateOutput(uint sampleRate);
    }
}
