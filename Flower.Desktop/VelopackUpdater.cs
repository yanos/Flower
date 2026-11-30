using System;
using System.Threading;
using System.Threading.Tasks;

using Flower.Services;

using Velopack;

namespace Flower.Desktop;

// Updates for a Flower installed by Setup.exe or run from the AppImage, read
// from the GitHub releases tests.yml publishes - each carries this OS's feed
// (releases.win.json, releases.linux.json) and the package it names. Which
// release is the update channel's choice (ChannelGithubSource).
//
// The new version is downloaded before anyone is told about it, so the
// banner's button restarts straight into it. Not pressing it costs nothing:
// VelopackApp.Run applies a downloaded update at the next launch anyway.
sealed class VelopackUpdater(UpdateManager manager, ChannelGithubSource source) : IAppUpdater
{
    public const string RepositoryUrl = "https://github.com/" + ReleaseFeed.Repository;

    // Null when this run was not installed by Velopack - `dotnet run`, the
    // IDE, a publish folder - which has nothing to update in place.
    public static VelopackUpdater? ForThisInstall()
    {
        var source = new ChannelGithubSource(ReleaseFeed.CreateClient());
        var manager = new UpdateManager(source);
        return manager.IsInstalled ? new VelopackUpdater(manager, source) : null;
    }

    // On the thread pool: the download hashes the whole package as it lands.
    public Task<AppUpdate?> FindAsync(UpdateChannel channel, CancellationToken ct = default) => Task.Run<AppUpdate?>(async () =>
    {
        source.Channel = channel;

        // Already downloaded is good enough, except on the dev channel, where
        // a newer build has usually followed by the time anyone restarts.
        var pending = manager.UpdatePendingRestart;
        if (pending != null && channel != UpdateChannel.Dev)
            return new DownloadedUpdate(manager, pending);

        var info = await manager.CheckForUpdatesAsync();
        if (info is null || (pending != null && info.TargetFullRelease.Version <= pending.Version))
            return pending is null ? null : new DownloadedUpdate(manager, pending);

        await manager.DownloadUpdatesAsync(info, progress: null, cancelToken: ct);
        return new DownloadedUpdate(manager, info.TargetFullRelease);
    }, ct);

    private sealed class DownloadedUpdate(UpdateManager manager, VelopackAsset release)
        : AppUpdate(release.Version.ToString())
    {
        public override string Description =>
            $"Flower {Version} is ready. Install it now, which restarts Flower, or it goes in the next time Flower starts.";

        // Not ApplyUpdatesAndRestart, which ends the process where it stands:
        // this leaves the same way as quitting, so the window's place and the
        // rest of what is saved on the way out are saved.
        public override Task InstallAsync(IProgress<double>? progress, CancellationToken ct = default)
        {
            manager.WaitExitThenApplyUpdates(release, silent: false, restart: true);
            PlatformAppUpdater.QuitForUpdate();
            return Task.CompletedTask;
        }
    }
}
