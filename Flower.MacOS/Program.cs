using System;
using System.IO;
using System.Linq;
using System.Reflection;

using AppKit;

using Foundation;

using Avalonia;

using Flower.Apple;
using Flower.Audio;
using Flower.Logging;
using Flower.Persistence;
using Flower.Platform;
using Flower.Services;

namespace Flower.MacOS;

// The macOS entry point. Flower.Desktop still builds and runs on macOS, but
// it is plain net10.0 and so has no Apple frameworks; this head exists to get
// at them - AVKit, for the AirPlay/Bluetooth route picker (see
// docs/AIRPLAY-BLUETOOTH-PLAN.md Phase 2), AppKit for native context menus -
// and it is the natural home for the
// AppKit-backed pieces that currently go through hand-rolled objc_msgSend.
class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        App.CatchFatalExceptions();

        if (CrashReportRelaunch.RelaunchIfNeeded(args, AppSettingsStore.ReadSendCrashReports))
            return;

        App.StartCrashReporting();

        // Brings up the ObjC<->managed bridge that every AppKit/AVKit type
        // here depends on. Deliberately *not* followed by NSApplication.Main:
        // Avalonia runs the run loop itself, and calling both would start two.
        NSApplication.Init();

        // An exception thrown by managed code AppKit called into - a menu
        // item's action, a timer, a delegate - goes back out through
        // Objective-C, and the run loop swallows it: no crash, and
        // AppDomain.UnhandledException never hears of it (found with a
        // throwing NSTimer). Sentry's .NET build has no macOS hook for it
        // either, only iOS's. So it is logged and reported here, as unhandled
        // but not fatal, since Flower does carry on.
        ObjCRuntime.Runtime.MarshalManagedException += (_, e) => App.RecordSurvived(e.Exception, "Runtime.MarshalManagedException");

        // Apple's AirPlay/Bluetooth route button, hosted by
        // Flower.UserControls.RoutePickerControl, and the AirPlay route it
        // picks, which App plays through a RoutedAudioSink. Set before
        // Avalonia starts, same timing/convention as Flower.iOS's AppDelegate,
        // since RoutePickerControl reads Current once in its constructor.
        var airPlay = new AppleAirPlayRoute();
        PlatformAudioManager.ExternalRoute = airPlay;
        PlatformRoutePicker.Current = new AppleRoutePicker(airPlay);

        // Context menus as NSMenus rather than Avalonia's own - see
        // Flower.Services.PlatformContextMenu. Before Avalonia starts too: the
        // hook that catches XAML-declared menus has to be in place before the
        // first window's XAML assigns one.
        PlatformContextMenu.Current = new AppleContextMenu();

        // Control Center's Now Playing card and the keyboard's media keys -
        // see AppleNowPlaying, shared with Flower.iOS. Before Avalonia
        // starts, since NowPlayingIntegrationService reads it once at
        // construction.
        PlatformNowPlaying.Current = new AppleNowPlaying();

        // File > Import as one panel for songs and folders alike. Before
        // Avalonia starts, since MainWindow builds its menu from it.
        PlatformImportPicker.Current = new AppleImportPicker();

        // Select All, copy and paste in the system's open and save panels.
        ApplePanelEditKeys.Install();

        // A newer dmg, looked for on GitHub and installed over this bundle -
        // only in the dmg itself (see FlowerReleaseBuild in the csproj).
        // Velopack updates the other two desktops; here it would need the app
        // signed.
        if (IsReleaseBuild())
        {
            PlatformAppUpdater.Current = new MacAppUpdater(
                ReleaseFeed.CreateClient(),
                new MacBundleInstaller(NSBundle.MainBundle.BundlePath, Path.Combine(AppLogging.LogsDirectory, "update.txt")),
                PlatformAppUpdater.QuitForUpdate);
        }

        ActiveDisplay.WaitForOne();
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    private static bool IsReleaseBuild() =>
        typeof(Program).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Any(m => m.Key == "FlowerReleaseBuild" && m.Value == "true");

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithFlowerFonts()
            .LogToTrace()
            // Runs once native platform setup (incl. NSApplication) exists -
            // see MacDockIcon for why this can't just be Window.Icon.
            .AfterSetup(_ =>
            {
                MacDockIcon.Apply();
                ActiveDisplay.LogWait();
            });
}
