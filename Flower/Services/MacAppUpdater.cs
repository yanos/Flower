using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Flower.Services
{
    // Updates for Flower.MacOS: the dmg of the newest build its channel
    // offers (ReleaseFeed), put in place of the running bundle
    // (MacBundleInstaller) by the app itself.
    public sealed class MacAppUpdater(HttpClient http, MacBundleInstaller installer, Action quit) : IAppUpdater
    {
        private const string AssetSuffix = "-macos-arm64.dmg";

        public async Task<AppUpdate?> FindAsync(UpdateChannel channel, CancellationToken ct = default) =>
            await new ReleaseFeed(http).NewestAsync(channel, AssetSuffix, ct) is { } asset
            && ReleaseVersion.IsNewer(asset.Version, AppVersion.Display)
                ? new DmgUpdate(http, installer, quit, asset)
                : null;

        private sealed class DmgUpdate(HttpClient http, MacBundleInstaller installer, Action quit, ReleaseAsset asset)
            : AppUpdate(asset.Version)
        {
            public override Task InstallAsync(IProgress<double>? progress, CancellationToken ct = default) => Task.Run(async () =>
            {
                // Before the download, so a place it cannot install to is
                // said at once rather than 70 MB later.
                installer.ThrowIfNotReplaceable();

                var work = Directory.CreateTempSubdirectory("flower-update-").FullName;
                try
                {
                    var dmg = Path.Combine(work, asset.Name);
                    await UpdateDownload.FetchAsync(http, asset, dmg, progress, ct);
                    await installer.InstallOnExitAsync(dmg, work, ct);
                }
                catch
                {
                    MacBundleInstaller.TryDelete(work);
                    throw;
                }

                quit();
            }, ct);
        }
    }
}
