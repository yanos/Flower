using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Content.Res;
using Android.OS;
using Android.Runtime;

using Avalonia;
using Avalonia.Android;

using Flower.Importer;
using Flower.Logging;
using Flower.Persistence;
using Flower.Services;

namespace Flower.Android;

// Avalonia 12 splits Android startup across two objects: an Application
// (Application.OnCreate runs before any Activity exists - this is where the
// AppBuilder is built and Avalonia's framework initialization completes) and
// an Activity (created afterward, purely for hosting the AvaloniaView).
// Platform hooks that only need a Context (PlatformDataDirectory,
// PlatformPermissions, PlatformMulticastLock, crash-exit-reason collection)
// are wired here; PlatformMusicImporter - the one hook below that genuinely
// needs a live Activity, for ActivityCompat.RequestPermissions' result
// callback (see AndroidMediaStoreImporter) - is wired from MainActivity
// instead. See Flower/App.axaml.cs's IActivityApplicationLifetime branch for
// how OnFrameworkInitializationCompleted defers its own bootstrap until
// MainActivity has had a chance to run.
[Application]
public class FlowerApplication(nint javaReference, JniHandleOwnership transfer)
    : AvaloniaAndroidApplication<App>(javaReference, transfer)
{
    private AndroidAccessibilitySettings? _accessibility;

    // A new font size, among others.
    public override void OnConfigurationChanged(Configuration newConfig)
    {
        base.OnConfigurationChanged(newConfig);
        _accessibility?.ConfigurationChanged();
    }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        // First: both of the calls below write under it.
        PlatformDataDirectory.Current = FilesDir!.AbsolutePath;
        App.CatchFatalExceptions();

        // Sentry's Android SDK catches Java and native (NDK) crashes the .NET
        // side cannot, but sends them itself - past CrashReporting's
        // BeforeSend, so past its scrubbing, its throttle and the switch in
        // Settings, unless told to hand them over. Its automatic breadcrumbs
        // (activities, network, system events, taps) go too: no breadcrumb is
        // sent from any head (docs/PRIVACY.md).
        CrashReporting.ConfigurePlatform = options =>
        {
            options.Native.EnableBeforeSend = true;
            options.Native.EnableActivityLifecycleBreadcrumbs = false;
            options.Native.EnableAppComponentBreadcrumbs = false;
            options.Native.EnableAppLifecycleBreadcrumbs = false;
            options.Native.EnableNetworkEventBreadcrumbs = false;
            options.Native.EnableSystemEventBreadcrumbs = false;
            options.Native.EnableUserInteractionBreadcrumbs = false;
        };
        App.StartCrashReporting();

        PlatformPermissions.Current = new AndroidMediaPermissionStatus(this);
        PlatformMulticastLock.Current = new AndroidMulticastLockHolder(this);
        PlatformNetworkChange.Current = new AndroidNetworkChange(this);
        PlatformAccessibility.Current = _accessibility = new AndroidAccessibilitySettings(this);
        // Android's own text field, laid over a box while it is typed in -
        // see INativeTextFieldFactory. Before Avalonia starts: every
        // TextInput reads it as it is built.
        PlatformNativeTextField.Factory = new AndroidNativeTextFieldFactory();

        PlatformCrashInfo.PendingAndroidExitReasons = CollectCrashExitReasons();

        // 600dp is where Android itself starts calling a screen a tablet's.
        ThisDevice.IsTablet = Resources?.Configuration?.SmallestScreenWidthDp >= 600;

        return base.CustomizeAppBuilder(builder)
            .WithFlowerFonts();
    }

    // A native crash (e.g. inside libffaudio.so) bypasses .NET's own exception
    // handling entirely - Android's own record of why the previous process
    // died (ApplicationExitInfo, API 30+) goes in the log and, with reporting
    // off, the GitHub banner. Sentry hears of the crash from its own handler
    // (DescribeAndroidExitReasons). Stashed via
    // PlatformCrashInfo rather than logged directly - AppLogging hasn't been
    // initialized yet at this point in startup, see its own doc comment.
    private IReadOnlyList<string>? CollectCrashExitReasons()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(30))
            return null;

        if (GetSystemService(Context.ActivityService) is not ActivityManager activityManager)
            return null;

        var exitInfos = activityManager.GetHistoricalProcessExitReasons(PackageName, 0, 0);
        if (exitInfos == null || exitInfos.Count == 0)
            return null;

        var markerPath = Path.Combine(AppLogging.LogsDirectory, "android-crash-scan.marker");
        var since = ReadMarker(markerPath);
        var newest = since;
        var reasons = new List<string>();

        foreach (var info in exitInfos)
        {
            var timestamp = DateTimeOffset.FromUnixTimeMilliseconds(info.Timestamp);
            if (timestamp <= since)
                continue;
            if (info.Reason != (int)ApplicationExitInfoReason.CrashNative && info.Reason != (int)ApplicationExitInfoReason.Crash)
                continue;

            reasons.Add($"{timestamp:O} reason={info.Reason} description={info.Description}");
            if (timestamp > newest)
                newest = timestamp;
        }

        WriteMarker(markerPath, newest);
        return reasons;
    }

    private static DateTimeOffset ReadMarker(string path)
    {
        try
        {
            if (File.Exists(path) &&
                DateTimeOffset.TryParse(File.ReadAllText(path), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var since))
                return since;
        }
        catch
        {
            // Best effort - fall through to "the beginning of time" below, which just means every crash in Android's (short) retained history gets logged once.
        }
        return DateTimeOffset.MinValue;
    }

    private static void WriteMarker(string path, DateTimeOffset timestamp)
    {
        try
        {
            Directory.CreateDirectory(AppLogging.LogsDirectory);
            File.WriteAllText(path, timestamp.ToString("o", CultureInfo.InvariantCulture));
        }
        catch
        {
            // Best effort - if this fails we just rescan the same window next time.
        }
    }
}

// SingleTask, and the intent filter: a flower:// pairing link (PairingInvite)
// opened in another app comes to this activity, the one already running when
// there is one, rather than starting a second copy of it inside the sender's
// task. Avalonia raises the link through IActivatableLifetime, from the launch
// intent and from OnNewIntent alike, and App.axaml.cs passes it to
// PairingLinkInbox.
[Activity(
    Label = "Flower.Android",
    Theme = "@style/MyTheme.NoActionBar",
    Icon = "@mipmap/icon",
    MainLauncher = true,
    LaunchMode = LaunchMode.SingleTask,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode)]
[IntentFilter(
    [Intent.ActionView],
    Categories = [Intent.CategoryDefault, Intent.CategoryBrowsable],
    DataScheme = PairingInvite.Scheme)]
public class MainActivity : AvaloniaMainActivity
{
    // AvaloniaActivity.OnCreate (our base) calls InitializeAvaloniaView - which
    // invokes App.axaml.cs's deferred MainViewFactory/Bootstrap() - as the very
    // first thing it does, before its own base.OnCreate() even runs. Setting
    // PlatformMusicImporter.Current here, before calling base.OnCreate(), is
    // what guarantees it's already wired by the time Bootstrap() reads it.
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        PlatformMusicImporter.Current = new AndroidMediaStoreImporter(this);
        // Through this activity's window, so here rather than with the
        // Context-only hooks above.
        PlatformHaptics.Current = new AndroidHaptics(this);

        base.OnCreate(savedInstanceState);
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        AndroidMediaStoreImporter.HandlePermissionResult(requestCode, grantResults);
    }
}
