using System;
using System.Threading;
using System.Threading.Tasks;

using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;

namespace Flower.Services
{
    // Where a newer Flower comes from, for a desktop installed from a release.
    // Everything about when to look and what to say is shared
    // (AppUpdatesViewModel); only finding and installing differ,
    // and they differ by head:
    //
    // - Flower.Desktop (Windows, Linux) was installed by Velopack, which
    //   downloads the new version in the background and swaps it in on a
    //   restart (Flower.Desktop's VelopackUpdater).
    // - Flower.MacOS ships as a plain dmg, because Velopack's macOS updates
    //   need a signed app, and replaces its own bundle (MacAppUpdater).
    //
    // Null on the phones, which the stores update, in the browser, and on any
    // build that was not installed from a release - a run from the IDE or from
    // `dotnet run` has nothing to update in place, and offering it the latest
    // release would be telling a developer to downgrade.
    public interface IAppUpdater
    {
        // The newest build `channel` offers, if it is newer than this one;
        // null when it is not. Never a downgrade, so a beta moved back to
        // Stable waits for the next release. Throws when it cannot tell -
        // offline, GitHub refusing.
        Task<AppUpdate?> FindAsync(UpdateChannel channel, CancellationToken ct = default);
    }

    public abstract class AppUpdate(string version)
    {
        // As the release names it - "0.5.0".
        public string Version { get; } = version;

        // What the banner says about it.
        public virtual string Description => $"Flower {Version} is available. Installing it restarts Flower.";

        // Downloads whatever is not here yet, puts it in place and restarts
        // into it: once this returns, the app is on its way out. Throws when
        // it could not, with the running Flower untouched.
        public abstract Task InstallAsync(IProgress<double>? progress, CancellationToken ct = default);
    }

    // Set by the platform entry point before Avalonia starts - same
    // timing/convention as PlatformRoutePicker.Current.
    public static class PlatformAppUpdater
    {
        public static IAppUpdater? Current { get; set; }

        // Out through the windows' Closing, like a Quit from the menu, so
        // everything saved on the way out is. An update's helper is waiting
        // for this process to end.
        public static void QuitForUpdate() => Dispatcher.UIThread.Post(() =>
        {
            IsQuittingForUpdate = true;
            (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
        });

        // Shutdown closes the windows whatever their Closing answers, so a
        // question asked there would only skip what is saved on the way out.
        public static bool IsQuittingForUpdate { get; private set; }
    }
}
