using System;

namespace Flower.Services;

// What the device Flower runs on is called in the text shown on it.
public static class ThisDevice
{
    // Set at startup by the phone heads: a tablet is not told from a phone
    // by its operating system's name.
    public static bool IsTablet { get; set; }

    // In a sentence: "this Mac".
    public static string Name =>
        OperatingSystem.IsMacOS() ? "this Mac"
        : OperatingSystem.IsWindows() ? "this PC"
        : OperatingSystem.IsIOS() ? IsTablet ? "this iPad" : "this iPhone"
        : OperatingSystem.IsAndroid() ? IsTablet ? "this tablet" : "this phone"
        : OperatingSystem.IsBrowser() ? "this browser"
        : "this computer";

    // As a heading: "This Mac".
    public static string Title => char.ToUpperInvariant(Name[0]) + Name[1..];

    // The system whose light or dark appearance "Automatic" follows.
    public static string System =>
        OperatingSystem.IsMacOS() ? "macOS"
        : OperatingSystem.IsWindows() ? "Windows"
        : "the system";
}
