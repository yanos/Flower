using System;

namespace Flower.Services;

// What the phone's own accessibility settings ask of the app, which Avalonia
// does not report: Dynamic Type and Reduce Motion on iOS, the font size and
// animation scale on Android.
public interface IAccessibilitySettings
{
    /// <summary>How much larger than usual text should be; 1 by default.</summary>
    double TextScale { get; }

    bool ReduceMotion { get; }

    /// <summary>
    /// Another screen or sheet has come up. VoiceOver has to be told, or it
    /// stays on what was there before; TalkBack notices by itself.
    /// </summary>
    void ScreenChanged() { }

    /// <summary>Raised on the UI thread when either changes while the app runs.</summary>
    event EventHandler? Changed;
}

// Set by the phone heads (Flower.iOS's AppDelegate, Flower.Android's
// FlowerApplication). Null on the desktop and in the browser.
public static class PlatformAccessibility
{
    public static IAccessibilitySettings? Current { get; set; }
}
