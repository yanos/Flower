using Avalonia.Headless.XUnit;
using Flower.Models;
using Flower.Persistence;
using Flower.Services;
using Flower.Tests.TestSupport;

namespace Flower.Tests.ViewModels;

[Collection("PlatformDataDirectory")]
public class PeerSyncRetryTests : PinnedDataDirectory
{
    private MainViewModelHarness.Parts Client(out DiscoveredDevice server)
    {
        var parts = Own(MainViewModelHarness.BuildParts(new Library([]), new MainPlaylist([]),
            new AppSettings { PairedServerFingerprint = "server" }, stubSyncServices: true));
        server = new DiscoveredDevice
        {
            Fingerprint = "server", Alias = "Server", InstanceName = "server",
            BaseUri = new Uri("http://127.0.0.1:9"), LibraryToken = "same", PlaylistsToken = "same",
        };
        parts.Main.AddOrUpdateDeviceSidebarItem(server);
        return parts;
    }

    [AvaloniaTheory]
    [InlineData(SyncFailure.Refused)]
    [InlineData(SyncFailure.Unreachable)]
    [InlineData(SyncFailure.Throttled)]
    public void A_failed_initial_fetch_retries_without_another_discovery_change(SyncFailure failure)
    {
        var parts = Client(out var server);
        var now = DateTimeOffset.UtcNow;
        parts.Main.Sync.RetryNow = () => now;
        parts.StubLibrarySync!.Result = new LibrarySyncResult(false, 0, 0, Failure: failure);
        parts.Main.TriggerSyncIfReady(server);
        Assert.Single(parts.StubLibrarySync.SyncedWith);
        parts.Main.Sync.LogPushTick();
        Assert.Single(parts.StubLibrarySync.SyncedWith);

        parts.StubLibrarySync.Result = new LibrarySyncResult(true, 0, 0);
        now += TimeSpan.FromSeconds(62);
        parts.Main.Sync.LogPushTick();
        Assert.Equal(2, parts.StubLibrarySync.SyncedWith.Count);
        now += TimeSpan.FromMinutes(1);
        parts.Main.Sync.LogPushTick();
        Assert.Equal(2, parts.StubLibrarySync.SyncedWith.Count);
    }

    [AvaloniaFact]
    public void A_failed_changed_token_is_retried_with_backoff_until_it_succeeds()
    {
        var parts = Client(out var server);
        var now = DateTimeOffset.UtcNow;
        parts.Main.Sync.RetryNow = () => now;
        parts.Main.TriggerSyncIfPeerCatalogChanged(server);
        parts.StubLibrarySync!.Result = new LibrarySyncResult(false, 0, 0, Failure: SyncFailure.Refused);
        server.LibraryToken = "changed";
        parts.Main.TriggerSyncIfPeerCatalogChanged(server);
        Assert.Single(parts.StubLibrarySync.SyncedWith);
        now += TimeSpan.FromSeconds(5);
        parts.Main.Sync.LogPushTick();
        Assert.Equal(2, parts.StubLibrarySync.SyncedWith.Count);
        now += TimeSpan.FromSeconds(5);
        parts.Main.Sync.LogPushTick();
        Assert.Equal(2, parts.StubLibrarySync.SyncedWith.Count);
        parts.StubLibrarySync.Result = new LibrarySyncResult(true, 0, 0);
        now += TimeSpan.FromSeconds(5);
        parts.Main.Sync.LogPushTick();
        Assert.Equal(3, parts.StubLibrarySync.SyncedWith.Count);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_failed_playlist_session_is_retried_even_when_the_catalog_succeeds(bool throttled)
    {
        var parts = Client(out var server);
        var now = DateTimeOffset.UtcNow;
        parts.Main.Sync.RetryNow = () => now;
        parts.StubPlaylistSync!.Succeeds = false;
        parts.StubPlaylistSync.Throttled = throttled;
        parts.Main.TriggerSyncIfReady(server);
        Assert.Single(parts.StubPlaylistSync.SyncedWith);
        parts.StubPlaylistSync.Succeeds = true;
        parts.StubPlaylistSync.Throttled = false;
        now += TimeSpan.FromSeconds(throttled ? 62 : 5);
        parts.Main.Sync.LogPushTick();
        Assert.Equal(2, parts.StubPlaylistSync.SyncedWith.Count);
    }
}
