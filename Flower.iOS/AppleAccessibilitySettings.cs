using System;

using Foundation;

using UIKit;

using Flower.Services;

namespace Flower.iOS;

// Settings > Accessibility: Larger Text and Reduce Motion.
public sealed class AppleAccessibilitySettings : IAccessibilitySettings
{
    public AppleAccessibilitySettings()
    {
        UIApplication.Notifications.ObserveContentSizeCategoryChanged((_, _) => Changed?.Invoke(this, EventArgs.Empty));
        NSNotificationCenter.DefaultCenter.AddObserver(
            UIView.ReduceMotionStatusDidChangeNotification,
            _ => Changed?.Invoke(this, EventArgs.Empty));
    }

    // What the body text style grows by at the size chosen.
    public double TextScale => UIFontMetrics.DefaultMetrics.GetScaledValue(100) / 100;

    public bool ReduceMotion => UIAccessibility.IsReduceMotionEnabled;

    public void ScreenChanged() =>
        UIAccessibility.PostNotification(UIAccessibilityPostNotification.ScreenChanged, null);

    public event EventHandler? Changed;
}
