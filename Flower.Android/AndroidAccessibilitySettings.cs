using System;

using Android.Content;

using Flower.Services;

using GlobalSettings = Android.Provider.Settings.Global;

namespace Flower.Android;

// Settings > Display > Font size, and Accessibility > Remove animations, which
// Android keeps as an animation scale of 0.
public sealed class AndroidAccessibilitySettings(Context context) : IAccessibilitySettings
{
    public double TextScale => context.Resources?.Configuration?.FontScale is > 0 and var scale ? scale : 1;

    public bool ReduceMotion =>
        GlobalSettings.GetFloat(context.ContentResolver, GlobalSettings.AnimatorDurationScale, 1f) == 0f;

    public event EventHandler? Changed;

    public void ConfigurationChanged() => Changed?.Invoke(this, EventArgs.Empty);
}
