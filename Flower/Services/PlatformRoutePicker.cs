using Avalonia.Controls;

namespace Flower.Services
{
    // Apple's own AirPlay + Bluetooth route picker (AVKit's
    // AVRoutePickerView), surfaced inside Flower's UI. Deliberately not a
    // picker Flower draws: an in-app list built over whatever devices the
    // audio backend can enumerate (which is what the desktop status bar's
    // OutputDeviceControl is - see docs/AIRPLAY-BLUETOOTH-PLAN.md Phase 1)
    // cannot show or drive AirPlay receivers at all, and would sit alongside
    // the system picker the user already knows.
    //
    // The returned control is a NativeControlHost wrapping the real NSView, so
    // it can only be created by a platform head that has AVKit: Flower.MacOS.
    // Everywhere else Current stays null and RoutePickerControl hides itself.
    // iOS has none: a native view hosted in the phone's sheets drew over the
    // song title, and Control Center already offers the same picker.
    public interface IPlatformRoutePicker
    {
        Control CreatePicker();
    }

    // Set by the platform entry point (Flower.MacOS's Program) before
    // Avalonia starts - same timing/convention as PlatformNowPlaying.Current.
    public static class PlatformRoutePicker
    {
        public static IPlatformRoutePicker? Current { get; set; }
    }
}
