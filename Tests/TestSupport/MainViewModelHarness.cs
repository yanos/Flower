using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

using Avalonia.Threading;

using Microsoft.Extensions.Logging.Abstractions;

using Flower.Importer;
using Flower.Logging;
using Flower.Audio;
using Flower.Models;
using Flower.Persistence;
using Flower.Persistence.Sql;
using Flower.Services;
using Flower.ViewModels;
using Flower.ViewModels.Mobile;

using Xunit;

namespace Flower.Tests.TestSupport;

// Builds a fully wired MainViewModel - and, on top of it, a
// MobileMainViewModel - out of real dependencies, for tests that need the
// actual thing rather than a stub.
//
// Every one of these dependencies is either a plain data holder or a service
// whose constructor only wires up event subscriptions: none of them start
// network listeners or timers on their own (NetworkDiscoveryService's polling
// needs an explicit Start(), which MainViewModel's constructor never calls),
// so building one touches neither
// the network nor the real filesystem beyond whatever PlatformDataDirectory
// is currently pinned to. Callers must pin it (see PinnedDataDirectory), or
// these will write into the developer's own settings.json.
//
// Extracted from MainViewModelSidebarNavigationTests - the only place this
// existed - once ScreenStackPanelSwipeTests needed the same thing.
public static class MainViewModelHarness
{
    public sealed class FakeMusicImporter : IMusicImporter
    {
        public Task<List<Track>> ImportAsync(IEnumerable<string>? libraryPaths = null, IProgress<SongProgress>? progress = null) =>
            Task.FromResult(new List<Track>());
    }

    // A real EC key pair, just not one anything here actually signs or
    // verifies with.
    public static DeviceSigningKey MakeSigningKey()
    {
        var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var q = ecdsa.ExportParameters(false).Q;
        var raw = new byte[65];
        raw[0] = 0x04;
        Buffer.BlockCopy(q.X!, 0, raw, 1, 32);
        Buffer.BlockCopy(q.Y!, 0, raw, 33, 32);
        return new DeviceSigningKey(ecdsa, raw);
    }

    // The pieces a test may want to reach past MainViewModel for - it does not
    // expose its own collaborators.
    //
    // Disposable, and every caller must dispose it: PeerSyncCoordinator's
    // constructor starts a periodic _logPushTimer, so a MainViewModel that is
    // built and dropped leaves a DispatcherTimer ticking on the shared headless
    // dispatcher for the rest of the run - the leak written up in
    // AssemblySetup.cs, and the reason a leaked short-interval timer could
    // destabilize unrelated [AvaloniaFact]s. Disposal is also what takes back
    // MainViewModel's sixteen event subscriptions and PlaylistControl's/
    // CurrentlyPlaying's handlers on the shared FakeAudioManager, so one test's
    // ViewModels stop reacting to the next test's events.
    public sealed record Parts(
        MainViewModel Main,
        PlaylistControlViewModel PlaylistControl,
        CurrentlyPlayingControlViewModel CurrentlyPlaying,
        FakeAudioManager Audio,
        AppSettings AppSettings,
        Library Library,
        MainPlaylist MainPlaylist,
        NetworkDiscoveryService NetworkDiscovery,
        PairedServerReachability Reachability,
        FakeMdnsBackend MdnsBackend,
        // Non-null only when the caller asked for stubbed sync services - see
        // BuildParts' stubSyncServices.
        StubLibrarySyncService? StubLibrarySync = null,
        StubPlaylistSyncService? StubPlaylistSync = null) : IDisposable
    {
        // Disposes everything BuildParts constructed that owns a timer, a
        // socket or a subscription - MainViewModel.Dispose already covers its
        // own bag and PeerSyncCoordinator (hence the log-push timer), but the
        // two other ViewModels and the three services were built here and are
        // owned by nobody else. Every member is individually idempotent, so a
        // test that disposes one of them itself (ViewModelDisposalTests does)
        // can still dispose the Parts.
        public void Dispose()
        {
            Main.Dispose();
            PlaylistControl.Dispose();
            CurrentlyPlaying.Dispose();
            Reachability.Dispose();
            NetworkDiscovery.Dispose();
        }
    }

    // The mobile shell plus the desktop Parts underneath it, so a test that
    // only wants MobileMainViewModel still has something to dispose - the
    // MainViewModel it wraps is what owns the log-push timer.
    public sealed record MobileParts(MobileMainViewModel Mobile, Parts Parts) : IDisposable
    {
        public void Dispose()
        {
            Mobile.Dispose();
            Parts.Dispose();
        }
    }

    // Canned answers for the two sync entry points, so a test can drive
    // ForceSyncNow's reachable path (its result strings, the trust
    // confirmation it performs on success) without a peer to sync against -
    // see docs/ARCHITECTURE-REVIEW.md Tier 5.6.
    public sealed class StubLibrarySyncService : LibrarySyncService
    {
        public StubLibrarySyncService(Library library, DeviceIdentity identity, DeviceSigningKey key,
            AppSettings appSettings)
            : base(library, identity, key, appSettings,
                   new ServerStarBaselineStore(NullLogger<ServerStarBaselineStore>.Instance),
                   TestLogArchive.InTempDirectory(),
                   NullLogger<LibrarySyncService>.Instance,
                   NullLogger<RemoteLibraryImporter>.Instance, NullLogger<Flower.Importer.Importer>.Instance) { }

        public LibrarySyncResult Result { get; set; } = new(Success: true, FetchedCount: 0, AddedCount: 0);
        public List<DiscoveredDevice> SyncedWith { get; } = new();

        public List<DiscoveredDevice> PushedLogsTo { get; } = new();
        public Queue<bool> LogPushResults { get; } = new();

        public override Task<LibrarySyncResult> SyncWithAsync(DiscoveredDevice device)
        {
            SyncedWith.Add(device);
            return Task.FromResult(Result);
        }

        // Kept apart from SyncedWith: what several tests check is that a play
        // somewhere else costs this, and not a catalog pull.
        public LibrarySyncResult ListeningResult { get; set; } = new(Success: true, FetchedCount: 0, AddedCount: 0);
        public List<DiscoveredDevice> ListeningSyncedWith { get; } = new();

        public override Task<LibrarySyncResult> SyncListeningAsync(DiscoveredDevice device)
        {
            ListeningSyncedWith.Add(device);
            return Task.FromResult(ListeningResult);
        }

        // Tokens this device is to claim its own track-state reporting caused,
        // so a test can drive the echo-suppression path in
        // TriggerSyncIfPeerCatalogChanged without a server to report to.
        public HashSet<string> TokensThisDeviceCaused { get; } = new();

        public override bool CausedPeerLibraryToken(string fingerprint, string token) =>
            TokensThisDeviceCaused.Contains(token);

        public override bool CausedPeerListeningToken(string fingerprint, string token) =>
            TokensThisDeviceCaused.Contains(token);

        // Recorded rather than sent, so a test can see a push being asked for.
        // Takes what is pending the way the real one does.
        public List<DiscoveredDevice> PushedTrackStateTo { get; } = new();

        public override Task<bool> PushTrackStateAsync(DiscoveredDevice device)
        {
            PushedTrackStateTo.Add(device);
            TakeTrackStateCandidates();
            return Task.FromResult(true);
        }

        // Recorded separately from SyncedWith: the point of several tests is
        // that the periodic log push happens *without* a catalog pull.
        public override Task<bool> PushLogsOnlyAsync(DiscoveredDevice device)
        {
            PushedLogsTo.Add(device);
            return Task.FromResult(LogPushResults.TryDequeue(out var result) ? result : true);
        }
    }

    public sealed class StubPlaylistSyncService : PlaylistSyncService
    {
        public StubPlaylistSyncService(Library library, DeviceIdentity identity, DeviceSigningKey key,
            AppSettings appSettings, PlaylistAgreementRepository agreements, DeviceNicknameStore nicknames)
            : base(library, identity, key, appSettings, agreements, nicknames,
                   NullLogger<PlaylistSyncService>.Instance) { }

        public List<DiscoveredDevice> SyncedWith { get; } = new();

        public bool Succeeds { get; set; } = true;
        public bool Throttled { get; set; }

        public override Task<PlaylistSyncResult> SyncWithAsync(DiscoveredDevice device)
        {
            SyncedWith.Add(device);
            return Task.FromResult(new PlaylistSyncResult(Succeeds, Throttled));
        }
    }

    // Deliberately returns Parts rather than a bare MainViewModel: the caller
    // has to hold something disposable, or the log-push timer leaks (see Parts).
    public static Parts Build(Library library, MainPlaylist mainPlaylist, AppSettings? appSettings = null) =>
        BuildParts(library, mainPlaylist, appSettings);

    // appSettings is injectable so a test can construct a MainViewModel that
    // already has, say, a saved PairedServerFingerprint - several things
    // (BuildSidebarItems' pinned paired-server placeholder, the restored last
    // view) only ever happen once, in the constructor, off whatever settings
    // exist at that moment.
    // stubSyncServices swaps the two sync entry points for canned ones (see
    // StubLibrarySyncService); discoveryHttpClient answers the /info handshake,
    // so a test can make a peer genuinely discovered - which is what
    // PairedServerReachability.PairedServerDevice, and therefore ForceSyncNow's
    // reachable path, depends on.
    public static Parts BuildParts(
        Library library,
        MainPlaylist mainPlaylist,
        AppSettings? appSettings = null,
        bool stubSyncServices = false,
        HttpClient? discoveryHttpClient = null,
        SmartPlaylistRefresher? smartPlaylists = null)
    {
        appSettings ??= new AppSettings();
        var audio = new FakeAudioManager();
        var libraryStore = new LibraryStore(NullLogger<LibraryStore>.Instance);
        var appSettingsStore = new AppSettingsStore(NullLogger<AppSettingsStore>.Instance);
        var playlistControl = new PlaylistControlViewModel(
            audio, mainPlaylist, library, appSettings, appSettingsStore,
            NullLogger<PlaylistControlViewModel>.Instance);
        var currentlyPlaying = new CurrentlyPlayingControlViewModel(
            playlistControl, audio, library, new AlbumArtLoader(null, null, NullLogger<AlbumArtLoader>.Instance));

        var deviceIdentity = new DeviceIdentity { Fingerprint = "test-device", Alias = "Test Device" };
        var signingKey = MakeSigningKey();

        var mdnsBackend = new FakeMdnsBackend();
        var networkDiscovery = new NetworkDiscoveryService(
            deviceIdentity, NullLogger<NetworkDiscoveryService>.Instance, mdnsBackend, discoveryHttpClient);
        var reachability = new PairedServerReachability(
            networkDiscovery, appSettings, appSettingsStore, NullLogger<PairedServerReachability>.Instance);
        var syncStateStore = new PlaylistAgreementRepository(FlowerDb.OpenDefault());
        var deviceNicknameStore = new DeviceNicknameStore(NullLogger<DeviceNicknameStore>.Instance);
        var stubPlaylistSync = stubSyncServices
            ? new StubPlaylistSyncService(library, deviceIdentity, signingKey, appSettings, syncStateStore, deviceNicknameStore)
            : null;
        var stubLibrarySync = stubSyncServices
            ? new StubLibrarySyncService(library, deviceIdentity, signingKey, appSettings)
            : null;
        var playlistSyncService = (PlaylistSyncService?)stubPlaylistSync ?? new PlaylistSyncService(
            library, deviceIdentity, signingKey, appSettings, syncStateStore, deviceNicknameStore,
            NullLogger<PlaylistSyncService>.Instance);
        var librarySyncService = (LibrarySyncService?)stubLibrarySync ?? new LibrarySyncService(
            library, deviceIdentity, signingKey, appSettings,
                   new ServerStarBaselineStore(NullLogger<ServerStarBaselineStore>.Instance),
                   TestLogArchive.InTempDirectory(),
            NullLogger<LibrarySyncService>.Instance, NullLogger<RemoteLibraryImporter>.Instance,
            NullLogger<Flower.Importer.Importer>.Instance);
        var flowerFolder = new FlowerFolder(appSettings, () => Task.CompletedTask, NullLogger<FlowerFolder>.Instance);
        var libraryDownloadService = new LibraryDownloadService(
            library, deviceIdentity, signingKey, appSettings, flowerFolder,
            NullLogger<LibraryDownloadService>.Instance);
        var peerPairingService = new PeerPairingService(
            deviceIdentity, signingKey, NullLogger<PeerPairingService>.Instance);
        var peerTrackResolver = new PeerTrackResolver(reachability);
        var trustedPeerStore = new TrustedPeerStore(NullLogger<TrustedPeerStore>.Instance);
        var deviceIdentityStore = new DeviceIdentityStore(NullLogger<DeviceIdentityStore>.Instance);

        var busy = new BusyState();
        var main = new MainViewModel(
            playlistControl, library, appSettings, new FakeMusicImporter(), mainPlaylist,
            appSettingsStore, deviceIdentityStore, deviceNicknameStore, trustedPeerStore,
            busy,
            new ITunesImportCoordinator(library, busy, NullLogger<ITunesImportCoordinator>.Instance),
            new AnimationClock(),
            new VolumeControlViewModel(audio),
            new OutputDeviceControlViewModel(audio),
            currentlyPlaying,
            new EqualizerViewModel(audio, appSettings, appSettingsStore),
            new SidebarRenameService(deviceNicknameStore, NullLogger<SidebarRenameService>.Instance),
            NullLogger<MainViewModel>.Instance,
            NullLoggerFactory.Instance,
            networkDiscovery, reachability, playlistSyncService, librarySyncService, libraryDownloadService,
            peerPairingService, peerTrackResolver, deviceIdentity, signingKey,
            flowerFolder: flowerFolder,
            smartPlaylists: smartPlaylists);

        return new Parts(main, playlistControl, currentlyPlaying, audio, appSettings, library, mainPlaylist,
            networkDiscovery, reachability, mdnsBackend, stubLibrarySync, stubPlaylistSync);
    }

    // The bar the mobile tests were written against, from before it was the
    // user's to choose: opening on its first tab (Home now, Recently Added
    // then), with every tab to the right
    // of it in the order they read. Most of those tests are about navigation -
    // which side a tab arrives from, what a swipe pages to - and that is still
    // what they check; which tabs the app ships with is MobileTabsTests'.
    public static readonly IReadOnlyList<MobileTab> SuiteTabs =
    [
        MobileTab.Home, MobileTab.Songs, MobileTab.Albums,
        MobileTab.Artists, MobileTab.Playlists, MobileTab.Search,
    ];

    // For a test building its own MobileMainViewModel over these parts:
    // before constructing it, which is when the bar is read.
    public static void UseSuiteTabs(Parts parts, IReadOnlyList<MobileTab>? tabs = null) =>
        parts.AppSettings.MobileTabs = (tabs ?? SuiteTabs).Select(t => t.ToString()).ToList();

    // smartPlaylists is the caller's to dispose, like any other service it
    // hands in - it is what lets the rule editor open at all.
    //
    // tabs is the bar, left to right. Left out, it is SuiteTabs rather than
    // the app's own default: see there.
    public static MobileParts BuildMobile(Library library, MainPlaylist mainPlaylist,
        SmartPlaylistRefresher? smartPlaylists = null, IReadOnlyList<MobileTab>? tabs = null)
    {
        var parts = BuildParts(library, mainPlaylist, smartPlaylists: smartPlaylists);
        UseSuiteTabs(parts, tabs);
        var mobile = new MobileMainViewModel(parts.Main, parts.PlaylistControl, parts.CurrentlyPlaying, NullLogger<MobileMainViewModel>.Instance);
        return new MobileParts(mobile, parts);
    }

    // Drilling into an album is fire-and-forget over an async rebuild
    // (MobileMainViewModel.SelectAlbumOrArtist -> DrillIntoAsync ->
    // RebuildRowsImmediatelyAsync), and the filter/sort pass at the bottom of
    // that runs on the thread pool. Dispatcher.UIThread.RunJobs() only drains
    // what has already been posted back to the dispatcher, so calling it once
    // is a bet that the pool got there first - which it wins on a developer
    // Mac and loses on a loaded CI runner. Wait for the state the test is
    // about instead.
    //
    // RunJobs rather than MainLoop: the headless session owns the dispatcher
    // thread, so a test that parks it in MainLoop holds up every
    // [AvaloniaFact] queued behind it.
    //
    // Failing loudly here rather than letting the caller's own assertion trip
    // matters more than it looks: with no rows, the visual tree has no track
    // rows either, and every assertion downstream fails as "not found in
    // collection: []" - which reads like the feature under test is broken
    // rather than like the drill-in never happened.
    // The album of that name, as a tap on its cover picks it (AlbumGroup) -
    // the first, where two albums share the name.
    public static string AlbumKey(MobileMainViewModel mobile, string album) => AlbumKey(mobile.Main.Library, album);

    public static string AlbumKey(Library library, string album) =>
        AlbumGroup.KeyOf(library.Tracks.First(t => t.Album == album))!;

    public static bool HasDrilledInto(MobileMainViewModel mobile, string album) =>
        mobile.IsShowingAlbumTrackList && mobile.CurrentAlbumHeader?.Name == album && mobile.AlbumDetailRows.Count > 0;

    public static void WaitForTheDrillIn(MobileMainViewModel mobile, string album, int timeoutMs = 2000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            Dispatcher.UIThread.RunJobs();
            if (HasDrilledInto(mobile, album))
                return;
            if (Environment.TickCount64 >= deadline)
                break;
            Thread.Sleep(10);
        }

        Assert.Fail($"the drill-in into \"{album}\" never landed within {timeoutMs}ms: "
            + $"album track list {mobile.IsShowingAlbumTrackList}, "
            + $"header {(mobile.CurrentAlbumHeader == null ? "none" : "built")}, "
            + $"{mobile.AlbumDetailRows.Count} row(s)");
    }
}
