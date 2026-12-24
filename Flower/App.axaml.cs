using System;
using System.Diagnostics;
using System.Linq;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Threading;

using CommunityToolkit.Mvvm.DependencyInjection;


using FFAudio;

using Flower.Controls;
using Flower.Logging;
using Flower.Audio;
using Flower.Audio.Ffmpeg;
using Flower.Models;
using Flower.Persistence;
using Flower.Persistence.Sql;
using Flower.Services;
using Flower.ViewModels;
using Flower.ViewModels.Mobile;
using Flower.Views;
using Flower.Views.Mobile;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Serilog;

namespace Flower;

public partial class App : Application
{
    // The Sentry SDK for the life of the process (CrashReporting), or null
    // where it does not run - the browser, a test. Held, never disposed: it
    // flushes on its own as the process exits.
    private static IDisposable? _crashReporting;

    // How long startup took, from the log being up to the main view built -
    // the one trace a client sends (CrashReporting's sample rate decides
    // whether this launch's is kept).
    private static Sentry.ITransactionTracer? _startupTrace;

    private static string? _logPath;

    private static bool _catchingFatalExceptions;
    private static bool _crashReportingStarted;
    private static bool _survivingUiExceptions;

    // The first thing every head does, so that nothing it does afterwards can
    // die unrecorded. Needs nothing set up: before the log exists, the record
    // PendingCrash leaves is still there for the next launch.
    public static void CatchFatalExceptions()
    {
        if (_catchingFatalExceptions)
            return;
        _catchingFatalExceptions = true;

        var logger = AppLogging.CreateLogger<App>();
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.IsTerminating && e.ExceptionObject is Exception exception)
                RecordFatal(exception);
            else
                logger.LogCritical(e.ExceptionObject as Exception, "Unhandled exception (IsTerminating={IsTerminating})", e.IsTerminating);
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            logger.LogError(e.Exception, "Unobserved task exception");
            e.SetObserved();
        };
    }

    // Sentry, as early as a head can: right after CatchFatalExceptions, except
    // on a desktop, where the process that only waits on the app must not run
    // it (CrashReportRelaunch). A release only, and only while Settings'
    // switch is on (CrashReporting). The switch is peeked because the settings
    // are not loaded yet.
    public static void StartCrashReporting()
    {
        if (_crashReportingStarted)
            return;
        _crashReportingStarted = true;

        CrashReporting.Enabled = AppSettingsStore.ReadSendCrashReports();
        _crashReporting = CrashReporting.StartForApp(AppVersion.Full);
    }

    // An exception that is about to take the process down: logged, and left
    // for the next launch to offer reporting (PendingCrash), since this one
    // has no time left to ask. Then the log is flushed, or Serilog's buffered
    // write never reaches disk and the line is lost along with the crash it
    // records. AppDomain.UnhandledException calls it on every head; iOS also
    // from Runtime.MarshalManagedException (the phone head's AppDelegate),
    // because there an exception thrown on the UI thread goes out through
    // Objective-C and AppDomain's event never fires. With the SDK running, its
    // own hook on those same events sends the exception.
    public static void RecordFatal(Exception exception)
    {
        AppLogging.CreateLogger<App>().LogCritical(exception, "Unhandled exception, Flower is about to quit");
        (PendingCrash.FromException(exception, AppVersion.Full, _logPath, DateTimeOffset.Now)
            with { ReachedSentry = CrashReporting.Running }).Record();
        AppLogging.Shutdown();
    }

    // An exception nothing caught, which the process survives anyway: logged
    // and reported (CrashReporting.ReportUnhandled), but no crash to offer at
    // the next launch, since there was none. From the macOS head's
    // Runtime.MarshalManagedException, and the UI thread's dispatcher.
    public static void RecordSurvived(Exception exception, string mechanism)
    {
        AppLogging.CreateLogger<App>().LogError(exception, "Unhandled exception in {Mechanism}; Flower carries on", mechanism);
        CrashReporting.ReportUnhandled(exception, mechanism);
    }

    // Once the app is on screen, a failed click or a bad binding need not stop
    // the music (UiExceptionPolicy). Handling it here takes it away from
    // AppDomain's event and so from Sentry's hook, which is why RecordSurvived
    // reports it. Before that the app is half built, and crashing is right.
    // Never in a test, where it would hide the failure.
    private static void SurviveUiExceptionsOnceShown(Control mainView)
    {
        if (_survivingUiExceptions || CrashReporting.DisabledForTests)
            return;
        _survivingUiExceptions = true;

        void Shown(object? sender, RoutedEventArgs e)
        {
            mainView.Loaded -= Shown;
            var policy = new UiExceptionPolicy();
            Dispatcher.UIThread.UnhandledException += (_, unhandled) =>
            {
                if (!policy.Survives(unhandled.Exception, DateTimeOffset.UtcNow))
                    return;

                unhandled.Handled = true;
                RecordSurvived(unhandled.Exception, "Dispatcher.UnhandledException");
            };
        }
        mainView.Loaded += Shown;
    }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    private void AboutMenuItem_OnClick(object? sender, System.EventArgs e) =>
        new AboutWindow(Ioc.Default.GetRequiredService<MainViewModel>().Updates).Show();

    // The same command as Cmd/Ctrl+, - one place knows how to open Settings.
    private void SettingsMenuItem_OnClick(object? sender, System.EventArgs e) =>
        Ioc.Default.GetRequiredService<MainViewModel>().OpenSettingsCommand?.Execute(null);

    public override void OnFrameworkInitializationCompleted()
    {
        // Must run before anything below can log to a real file - classes with
        // a static logger field (Library, the *Store classes, etc.) resolve it
        // to whatever AppLogging.UseLoggerFactory below has configured *the
        // first time that class is touched*, so these two calls need to be the
        // very first thing that happens.
        //
        // The level comes from settings.json via a deliberately minimal peek -
        // see AppSettingsStore.ReadLogFileMinimumLevel for why the full Load()
        // cannot run this early. Debug unless the user has opted into Verbose,
        // which is what makes the per-tick Trace lines (discovery polls, decoder
        // callback tracing) free rather than merely cheap.
        var logPath = AppLogging.Initialize(minimumLevel: AppSettingsStore.ReadLogFileMinimumLevel());
        _logPath = logPath;

        // Every head has already done both, first thing in its Main. Here for
        // the one that has no such place: the browser.
        CatchFatalExceptions();
        StartCrashReporting();
        if (_crashReporting != null)
            _startupTrace = Sentry.SentrySdk.StartTransaction("app.startup", "app.start");

        // DI container setup starts here, near the top of startup - logging is
        // the first thing registered on it (via the standard
        // Microsoft.Extensions.Logging AddLogging(...)/AddSerilog() pipeline,
        // wrapping the Log.Logger Initialize() just configured) rather than
        // AppLogging building its own separate factory. `services` keeps
        // accumulating registrations as Bootstrap constructs each piece of the
        // app below; only the final Ioc.Default.ConfigureServices(...) call
        // actually builds and hands off the finished container, since
        // CommunityToolkit.Mvvm's Ioc.Default can only be configured once.
        // One factory, registered as the container's ILoggerFactory rather
        // than built from a throwaway provider of its own - the previous
        // BuildServiceProvider() here produced a second, never-disposed
        // container that existed solely to fetch this (ARCHITECTURE-REVIEW 2.3).
        // Registering the instance after AddLogging makes it win resolution, so
        // every injected ILogger<T> comes from the very same factory the
        // non-DI, static-field loggers in Flower.Core use.
        var loggerFactory = LoggerFactory.Create(builder => builder.AddSerilog());
        AppLogging.UseLoggerFactory(loggerFactory);

        // The one platform seam that arrives as a factory rather than a ready
        // instance, because its implementation wants an injected ILogger<T> and
        // the entry point that registers it (Flower.iOS's AppDelegate) runs
        // before any of this. Here is the first moment it can be given one.
        //
        // It has to stay ahead of GaplessAudioManager below, and not only
        // because that is what reads Current: constructing the session is what
        // puts iOS's audio category in place, and the manager's constructor
        // starts the sink, which is where the CoreAudio output unit is created.
        // An output unit built before the category is Playback keeps behaving
        // like the SoloAmbient default - silent through the phone's own speaker,
        // dead as soon as the screen locks.
        PlatformAudioSession.Materialize(loggerFactory);

        var services = new ServiceCollection()
            .AddLogging(builder => builder.AddSerilog())
            .AddSingleton(loggerFactory);

        var logger = AppLogging.CreateLogger<App>();

        // A *native* crash (e.g. inside libvlc) bypasses UnhandledException
        // above entirely - it never becomes a managed exception. Pick up
        // whatever the OS/runtime already recorded about the previous run's
        // crash, if any, and fold it into this run's log instead. See
        // CrashReportScanner's own comment for how each platform's evidence
        // gets there.
        //
        // What either finds is offered for reporting too, unless the hook
        // above already left the same crash's managed exception, which says
        // more (see PendingCrash). Its log is the previous run's.
        var nativeCrash = CrashReportScanner.ScanAndLog(logger);
        if (PlatformCrashInfo.PendingAndroidExitReasons is { Count: > 0 } androidExitReasons)
        {
            foreach (var reason in androidExitReasons)
                logger.LogCritical("Crash found in Android's process exit history: {Reason}", reason);
            nativeCrash = CrashReportScanner.DescribeAndroidExitReasons(androidExitReasons, DateTimeOffset.Now);
            PlatformCrashInfo.PendingAndroidExitReasons = null;
        }
        if (nativeCrash != null)
            (nativeCrash with { LogFile = PendingCrash.PreviousLogFile(logPath) }).RecordUnlessPending();

        // Which build this is and when it was built, first - a log is only
        // evidence once it says which build wrote it.
        logger.LogInformation("Flower starting: {Build}. Log file: {LogPath}", AppVersion.StartupDescription, logPath);

        // A flower:// pairing link opened from outside the app, where the
        // platform delivers one to the running process: macOS, iOS and Android
        // (each head's Info.plist / intent filter registers the scheme).
        // Windows and Linux start a process with it on the command line instead
        // - see Flower.Desktop's Program. Subscribed this early, before any
        // window exists, because the link that launched the app is delivered
        // as soon as the run loop starts; PairingLinkInbox holds it until the
        // UI below is ready to ask about it.
        if (this.TryGetFeature<IActivatableLifetime>() is { } activatable)
        {
            activatable.Activated += (_, e) =>
            {
                if (e is ProtocolActivatedEventArgs { Kind: ActivationKind.OpenUri } opened)
                    PairingLinkInbox.Current.Deliver(opened.Uri.OriginalString);
            };
        }

        if (ApplicationLifetime is IActivityApplicationLifetime activityLifetime)
        {
            // Avalonia 12's Android host builds the AppBuilder (and calls this
            // method) from Application.OnCreate, which Android guarantees
            // completes before any Activity is created - so MainActivity hasn't
            // had a chance yet to wire Importer.PlatformMusicImporter.Current
            // (the one platform hook Bootstrap reads below that genuinely needs
            // a live Activity, for ActivityCompat.RequestPermissions' result
            // callback - see AndroidMediaStoreImporter). MainViewFactory is the
            // sanctioned way to defer content creation until an Activity
            // actually exists: it's only invoked from AvaloniaMainActivity.
            // InitializeAvaloniaView, i.e. after MainActivity.OnCreate has
            // already run.
            activityLifetime.MainViewFactory = () => Bootstrap(logger, services)!;
        }
        else
        {
            Bootstrap(logger, services);
        }
    }

    // Registration only - nothing here constructs a service; the container
    // does that when it is resolved.
    internal static void RegisterServices(IServiceCollection services)
    {
        services
            // The database itself, shared by every repository-backed store.
            // Registered as a singleton so one FlowerDb governs the process's
            // connection settings (see FlowerDb.Open's pragmas) - and, for a
            // test pointing at an in-memory database, so its keep-alive
            // connection outlives the individual repository calls. (The
            // schema is FlowerDb's own responsibility - see its constructor.)
            .AddSingleton(sp => FlowerDb.OpenDefault(sp.GetRequiredService<ILogger<FlowerDb>>()))

            // Persistence. Every store takes an ILogger<T> and the FlowerDb
            // above, so the container builds them outright.
            .AddSingleton<TrackRepository>()
            .AddSingleton<PlaylistRepository>()
            .AddSingleton<LibraryStore>()
            .AddSingleton<AppSettingsStore>()
            // Only does anything where the platform set a secure store (iOS),
            // which is where a reinstall would otherwise lose the pairing.
            .AddSingleton(sp => new PairingBackup(
                PlatformSecureStore.Current,
                sp.GetRequiredService<TrustedPeerStore>(),
                sp.GetRequiredService<ILogger<PairingBackup>>()))
            .AddSingleton<PlaylistStore>()
            .AddSingleton<DeviceKeyStore>()
            .AddSingleton<DeviceIdentityStore>()
            .AddSingleton<DeviceNicknameStore>()
            .AddSingleton<SidebarRenameService>()
            .AddSingleton<TrustedPeerStore>()
            // What this device last agreed with its server about each
            // playlist, in flower.db beside the playlists - see
            // PlaylistAgreementRepository.
            .AddSingleton(sp => new PlaylistAgreementRepository(sp.GetRequiredService<FlowerDb>()))
            .AddSingleton<ServerStarBaselineStore>()
            .AddSingleton<AlbumProgressStore>()
            .AddSingleton<PlayQueueStore>()
            .AddSingleton(InMemoryLogStore.Instance)
            // A week of this device's own logs on disk, so what gets pushed to
            // the paired server is not limited to what one process's memory
            // ring happened to survive with. Deliberately the same store, and
            // the same on-disk layout, the server keeps received logs in - see
            // DeviceLogArchive.
            .AddSingleton(_ => new ClientLogStore(Path.Combine(AppDataDirectory.Path, "logs", "devices")))
            .AddSingleton<DeviceLogArchive>()

            // Loaded-from-disk state. AppSettings and the cached library are
            // values a store produces, not services, so they need a factory -
            // resolving either one is what reads the file.
            .AddSingleton(sp => sp.GetRequiredService<AppSettingsStore>().Load())
            // The repositories are handed in as Library's ITrackStore and
            // IPlaylistStore, so a play count, a star or a playlist edit is
            // written the moment it is applied -
            // exactly how Flower.Server registers the same type. It used to be
            // the caller's job here (PlaylistControlViewModel bumping the count
            // and then remembering to call LibraryStore.SaveStats), which is
            // the same structural problem Library.PlaylistsChanged exists to
            // solve for playlists: a new mutation path could simply forget.
            .AddSingleton(sp =>
            {
                // No track store in a browser tab. Its database file lives on
                // the WASM runtime's in-memory filesystem, which nothing mounts
                // onto persistent storage, so it is gone on every reload and
                // the tab re-fetches the whole catalog anyway. Writing it was
                // pure cost: ReplaceAll of a 16k-track catalog took 3.6s under
                // the interpreter, on the tab's only thread, straight after the
                // UI appeared - a page that ignored every click for five
                // seconds. Playlists and exclusions keep their stores: a few
                // rows each, and harmless.
                var library = new Library(
                    sp.GetRequiredService<LibraryStore>().Load(),
                    sp.GetRequiredService<ILogger<Library>>(),
                    OperatingSystem.IsBrowser() ? null : sp.GetRequiredService<TrackRepository>(),
                    sp.GetRequiredService<PlaylistRepository>(),
                    sp.GetRequiredService<TrackRepository>(),
                    // Kept in a tab too, like the exclusions: a few rows, and
                    // harmless where nothing persists.
                    sp.GetRequiredService<TrackRepository>(),
                    sp.GetRequiredService<TrackRepository>());

                // The app's answer to "is this placeholder's origin still
                // someone we can ask" - the same rule PeerTrackResolver applies
                // before dialing a peer at all, so a rescan cannot decide to
                // keep a row that playback would then refuse to resolve. Read
                // through the settings object on every call rather than
                // captured, because unpairing changes the answer while the
                // library is alive. See Library.IsOriginPaired.
                var appSettings = sp.GetRequiredService<AppSettings>();
                library.IsOriginPaired = fingerprint =>
                    SyncRolePolicy.MayRequestFrom(appSettings.PairedServerFingerprint, fingerprint);

                return library;
            })
            .AddSingleton(sp => new MainPlaylist(sp.GetRequiredService<Library>().Tracks))

            // Keeps smart playlists in step with the library they are a query
            // over - see SmartPlaylistRefresher, started below once the stored
            // playlists have been loaded into Library.
            .AddSingleton<SmartPlaylistRefresher>()

            // The platform hook wins when a head has installed one (Android's
            // MediaStore importer); otherwise the shared filesystem scanner.
            // The browser branch below replaces this outright - there are no
            // folders to scan in a sandbox, and its library is a server's.
            .AddSingleton(sp => Importer.PlatformMusicImporter.Current
                                ?? new Importer.Importer(sp.GetRequiredService<ILogger<Importer.Importer>>()))

            .AddSingleton<ColumnManager>()
            // Constructed by hand rather than by type: its two peer dependencies
            // are genuinely optional (see its own constructor remarks) and are
            // simply not registered on Flower.Web/WASM, and a nullable *type* is
            // not something the container treats as optional - only a defaulted
            // parameter is, which the trailing ILogger rules out here. Asking for
            // them with GetService is what actually makes them optional; the
            // type-based registration threw CannotResolveService and took the
            // whole browser app down before its first frame.
            .AddSingleton(sp => new AlbumArtLoader(
                sp.GetService<ICoverArtUrlResolver>(),
                sp.GetService<IPeerCredentials>(),
                sp.GetRequiredService<ILogger<AlbumArtLoader>>()))

            // Artists' pictures, drawn where their covers would be - see
            // AlbumCollage.ForArtist. Optional like AlbumArtLoader's peer
            // dependencies: a head that registers no IOnlineMetadata draws the
            // covers alone.
            .AddSingleton(sp => new ArtistPictureLoader(
                sp.GetService<IOnlineMetadata>(),
                sp.GetRequiredService<ILogger<ArtistPictureLoader>>()))

            // One per-frame clock for every animation in the app - see
            // AnimationClock. Injected into MainViewModel (which threads it
            // down to the track rows); the Controls that also animate reach it
            // through AnimationClock.Current, set from this instance below.
            .AddSingleton<AnimationClock>()

            // The status bar's busy indicator, shared between MainViewModel
            // (which surfaces it as IsBusy/BusyMessage) and the collaborators
            // split out of it that run long operations - see BusyState.
            .AddSingleton<BusyState>()
            .AddSingleton<ITunesImportCoordinator>()
            .AddSingleton<AlbumProgressTracker>()

            // ViewModels are singletons because they hold app-lifetime state,
            // not because they cannot be let go of any more: every one of them
            // below now pairs each "+=" with its "-=" through a SubscriptionBag
            // and disposes it (ARCHITECTURE-REVIEW 2.3/4.2), so the container
            // disposing this provider really does detach them.
            .AddSingleton<PlaylistControlViewModel>()
            .AddSingleton<MainViewModel>()
            .AddSingleton<VolumeControlViewModel>()
            .AddSingleton<OutputDeviceControlViewModel>()
            .AddSingleton<CurrentlyPlayingControlViewModel>()
            .AddSingleton<MobileMainViewModel>()
            .AddSingleton<LogViewModel>()
            .AddSingleton<EqualizerViewModel>()
            .AddSingleton<NowPlayingIntegrationService>();

        RegisterAudio(services);

        // Flower.Web/WASM has no P2P sync stack at all: .NET-for-WASM's crypto
        // backend has no asymmetric crypto support whatsoever (verified
        // directly - ECDsa.Create()/RSA.Create() both throw
        // PlatformNotSupportedException for every curve/key size), so
        // DeviceSigningKey - and every service below, which all depend on it
        // transitively - simply cannot be constructed there. They are left
        // unregistered rather than registered-as-null; MainViewModel takes all
        // of them as nullable, defaulted constructor parameters specifically to
        // accommodate that (see its own doc comment).
        if (OperatingSystem.IsBrowser())
        {
            RegisterBrowserServices(services);
            return;
        }

        services
            // This device's cryptographic identity (see DeviceSigningKey/
            // SignatureVerifier). DeviceIdentity is derived from it, since
            // Fingerprint is the public key's hash rather than an independent
            // random value (see DeviceIdentityStore.Load).
            .AddSingleton(sp =>
            {
                var (deviceKey, devicePublicKeyRaw) = sp.GetRequiredService<DeviceKeyStore>().Load();
                return new DeviceSigningKey(deviceKey, devicePublicKeyRaw);
            })
            // One shared, mutable identity object rather than separate
            // fingerprint/alias strings handed to each service - MainViewModel.
            // DeviceAlias edits it in place (and persists via
            // DeviceIdentityStore) when the user renames this device in
            // Settings, and every service below reads .Alias live off the same
            // instance, so the new name takes effect immediately without
            // needing to reconstruct or restart anything.
            .AddSingleton(sp => sp.GetRequiredService<DeviceIdentityStore>()
                .Load(sp.GetRequiredService<DeviceSigningKey>().Fingerprint))

            // Built by hand rather than by type so the signing credentials are
            // actually passed: they are a defaulted constructor parameter (the
            // test seams beside them have to stay optional), and leaving the
            // container to decide whether to fill one is how the /info poll
            // would quietly go out unsigned - which now costs it the address
            // list. Safe to require here: IPeerCredentials is registered a few
            // lines below, on this same non-browser branch.
            .AddSingleton(sp => new NetworkDiscoveryService(
                sp.GetRequiredService<DeviceIdentity>(),
                sp.GetRequiredService<ILogger<NetworkDiscoveryService>>(),
                credentials: sp.GetRequiredService<IPeerCredentials>()))
            .AddSingleton<PlaylistSyncService>()
            .AddSingleton<LibrarySyncService>()
            // Where downloads, and a paired device's imports, are kept - and
            // the one place that asks before taking over a folder by that name
            // that is somebody else's (the desktop wires the question up once
            // its window exists).
            .AddSingleton(sp => new FlowerFolder(
                sp.GetRequiredService<AppSettings>(),
                () => sp.GetRequiredService<AppSettingsStore>().SaveAsync(sp.GetRequiredService<AppSettings>()),
                sp.GetRequiredService<ILogger<FlowerFolder>>()))
            .AddSingleton<LibraryDownloadService>()
            .AddSingleton<PeerPairingService>()
            .AddSingleton<PairedServerReachability>()
            .AddSingleton<PeerTrackResolver>()
            // "Remove from Library" - here because a song the paired server
            // serves is removed there first, which needs the peer stack.
            .AddSingleton<LibraryRemovalService>()
            .AddSingleton<IAudioProbe, FfmpegAudioProbe>()
            .AddSingleton<SongReplacementService>()
            // The other direction of the same idea: this device's own files
            // going to the server, and its own deletions following them there.
            // Does nothing unless the server made this device an admin.
            .AddSingleton<LibraryMirrorService>()
            // How this device proves who it is to a peer, for every signed call
            // into one (see IPeerCredentials). On this branch because it needs
            // the signing key, which the browser head has no way to produce.
            .AddSingleton<IPeerCredentials, SignedDeviceCredentials>()
            // Registered here, on the peer-stack branch, because that is what it
            // resolves against - a paired peer found over mDNS, addressed with
            // this device's signing key. PlaylistControlViewModel takes it as an
            // optional dependency (see IStreamUrlResolver) precisely so the
            // browser head, which has neither, still constructs.
            .AddSingleton<IStreamUrlResolver, PeerStreamUrlResolver>()
            // Album art resolves against the same peer, by the same rule, and
            // so belongs on the same branch - see ICoverArtUrlResolver.
            .AddSingleton<ICoverArtUrlResolver, PeerCoverArtUrlResolver>()
            // What is looked up online (docs/ONLINE-METADATA-PLAN.md): by this
            // device for its own songs, by the paired server for the server's,
            // chosen per artist (RoutedOnlineMetadata).
            .AddSingleton(sp => new OnlineMetadataEngine(
                OnlineLookup.CreateClient(),
                Path.Combine(AppDataDirectory.Path, "ArtistPictures"),
                sp.GetRequiredService<ILogger<OnlineMetadataEngine>>()))
            .AddSingleton<IOnlineMetadata>(sp =>
            {
                var appSettings = sp.GetRequiredService<AppSettings>();
                var reachability = sp.GetRequiredService<PairedServerReachability>();
                return new RoutedOnlineMetadata(
                    new LocalOnlineMetadata(sp.GetRequiredService<OnlineMetadataEngine>()),
                    new ServerOnlineMetadata(
                        PeerHttpClient.Create(TimeSpan.FromSeconds(30)),
                        sp.GetRequiredService<IPeerCredentials>(),
                        () => reachability.IsReachable && reachability.PairedServerDevice is { } server ? server.Url("/") : null,
                        Path.Combine(AppDataDirectory.Path, "ArtistPictureCache"),
                        closesConnection: true,
                        sp.GetRequiredService<ILogger<ServerOnlineMetadata>>()),
                    () => appSettings.PairedServerFingerprint);
            })
            // Vibe Playlists' songs, which the paired server ranks for every
            // device paired to it (docs/VIBE-PLAYLIST-PLAN.md, "Where it
            // runs"), and the songs skipped in their endless queues, kept here.
            .AddSingleton<IVibePlaylists>(sp =>
            {
                var reachability = sp.GetRequiredService<PairedServerReachability>();
                return new VibePlaylistClient(
                    PeerHttpClient.Create(TimeSpan.FromSeconds(30)),
                    sp.GetRequiredService<IPeerCredentials>(),
                    () => reachability.IsReachable && reachability.PairedServerDevice is { } server ? server.Url("/") : null,
                    sp.GetRequiredService<Library>(),
                    closesConnection: true,
                    sp.GetRequiredService<ILogger<VibePlaylistClient>>());
            })
            .AddSingleton(sp =>
            {
                var reachability = sp.GetRequiredService<PairedServerReachability>();
                return CreateNowPlayingReporter(
                    sp, PeerHttpClient.Create(TimeSpan.FromSeconds(15)),
                    () => reachability.IsReachable && reachability.PairedServerDevice is { } server ? server.Url("/") : null,
                    closesConnection: true);
            })
            .AddSingleton<IVibeSkipStore>(sp => new VibeSkipRepository(sp.GetRequiredService<FlowerDb>()))
            // Continue Playing, kept in step with the listener's other devices
            // through the paired server, while there is one to reach.
            .AddSingleton(sp =>
            {
                var reachability = sp.GetRequiredService<PairedServerReachability>();
                return new AlbumProgressSyncService(
                    sp.GetRequiredService<Library>(),
                    sp.GetRequiredService<AlbumProgressTracker>(),
                    sp.GetRequiredService<IPeerCredentials>(),
                    PeerHttpClient.Create(TimeSpan.FromSeconds(30)),
                    () => reachability.IsReachable && reachability.PairedServerDevice is { } server ? server.Url("/") : null,
                    sp.GetRequiredService<ILogger<AlbumProgressSyncService>>());
            });
    }

    private static NowPlayingReporter CreateNowPlayingReporter(
        IServiceProvider services, HttpClient http, Func<Uri?> server, bool closesConnection)
    {
        var settings = services.GetRequiredService<AppSettings>();
        var playback = services.GetRequiredService<PlaylistControlViewModel>();
        return new NowPlayingReporter(
            () => NowPlayingReporter.Describe(playback), () => settings.ShareNowPlaying, server,
            services.GetRequiredService<IPeerCredentials>(), http, closesConnection,
            services.GetRequiredService<ILogger<NowPlayingReporter>>());
    }

    // Everything the browser head has instead of the peer-to-peer stack above.
    //
    // A tab *is* a device now. It cannot discover (no mDNS from a sandbox) and
    // has no folders to scan, but it holds its own non-extractable P-256 keypair
    // through WebCrypto and signs every request with it exactly like a desktop
    // or a phone - see BrowserPeerCredentials, which is what closes
    // docs/OPEN-INTERNET-REVIEW.md finding 7. What remains particular to this
    // head is that it has exactly one server, the origin it was served from.
    //
    // Registered last, so these win over the shared registrations above for the
    // services they replace (IMusicImporter in particular).
    private static void RegisterBrowserServices(IServiceCollection services)
    {
        // Read here rather than where it is used because reading it consumes it
        // - see BrowserSession.
        var session = BrowserSession.FromPageUrl();
        services.AddSingleton(session);

        // No fork on whether the page arrived with a credential, which is what
        // this used to open with. A tab that has paired before needs nothing in
        // its URL - its key is the credential, and it gets its library on an
        // ordinary visit to the bare address. A tab that has not paired and was
        // given no code registers all of this anyway and is simply refused by
        // the server, arriving at the same empty library the old fork produced,
        // without this branch having to guess which case it is in.
        var origin = BrowserLocation.Origin;

        services
            // One shared client, which under WASM is a thin wrapper over the
            // browser's own fetch stack rather than anything holding sockets -
            // so the usual reasons not to register an HttpClient as a singleton
            // do not apply here, and there is nothing to dispose.
            .AddSingleton(_ => new HttpClient())

            // The browser's entire authentication story - see
            // BrowserPeerCredentials. Registered under both its own type and the
            // interface: the settings overlay signs through the interface like
            // everything else, but startup also asks the concrete type whether
            // this tab has an identity at all.
            .AddSingleton(sp => new BrowserPeerCredentials(
                sp.GetRequiredService<HttpClient>(),
                origin,
                session.PairingCode,
                sp.GetRequiredService<ILogger<BrowserPeerCredentials>>()))
            .AddSingleton<IPeerCredentials>(sp => sp.GetRequiredService<BrowserPeerCredentials>())

            // The library: the origin server's catalog, as placeholders. This is
            // the registration that makes "local files" versus "a self-hosted
            // server" a choice of IMusicImporter rather than a second code path,
            // which is what that abstraction was introduced for.
            .AddSingleton<Importer.IMusicImporter>(sp => new Importer.OriginLibraryImporter(
                sp.GetRequiredService<HttpClient>(),
                origin.ToString(),
                sp.GetRequiredService<IPeerCredentials>(),
                sp.GetRequiredService<ILogger<Importer.RemoteLibraryImporter>>(),
                sp.GetRequiredService<ILogger<Importer.OriginLibraryImporter>>()))

            // Playback: a ticket per track, because an <audio> element cannot
            // carry credentials of its own - see StreamTicketUrlResolver.
            .AddSingleton<IStreamUrlResolver>(sp => new StreamTicketUrlResolver(
                sp.GetRequiredService<HttpClient>(),
                origin,
                sp.GetRequiredService<IPeerCredentials>(),
                sp.GetRequiredService<ILogger<StreamTicketUrlResolver>>()))

            // Album art: no ticket needed, because AlbumArtLoader fetches it
            // with its own HttpClient and signs the request like any other -
            // see OriginCoverArtUrlResolver.
            .AddSingleton<ICoverArtUrlResolver>(_ => new OriginCoverArtUrlResolver(origin))

            // Artists' pictures: always the origin's to look up. A tab has a
            // server anyway, and could not ask Deezer itself - it sends no
            // Access-Control-Allow-Origin.
            .AddSingleton<IOnlineMetadata>(sp => new ServerOnlineMetadata(
                sp.GetRequiredService<HttpClient>(),
                sp.GetRequiredService<IPeerCredentials>(),
                () => origin,
                Path.Combine(AppDataDirectory.Path, "ArtistPictureCache"),
                closesConnection: false,
                sp.GetRequiredService<ILogger<ServerOnlineMetadata>>()))

            // The origin's playlists, mirrored read-only into this tab - see
            // OriginPlaylistImporter for why a tab is not a party to the
            // peer-to-peer playlist merge the desktop runs.
            .AddSingleton<Importer.IPlaylistImporter>(sp => new Importer.OriginPlaylistImporter(
                sp.GetRequiredService<HttpClient>(),
                origin.ToString(),
                sp.GetRequiredService<IPeerCredentials>(),
                sp.GetRequiredService<ILogger<Importer.OriginPlaylistImporter>>()))

            // ...and back the other way, which is the one thing a browser tab
            // could not do until now - see IPlaylistWriter. Still not the
            // peer-to-peer merge: a tab's playlists are the server's, so an
            // edit here is an edit there.
            .AddSingleton<Importer.IPlaylistWriter>(sp => new Importer.OriginPlaylistWriter(
                sp.GetRequiredService<HttpClient>(),
                origin.ToString(),
                sp.GetRequiredService<IPeerCredentials>(),
                sp.GetRequiredService<ILogger<Importer.OriginPlaylistWriter>>()))

            // Vibe Playlists, made by the origin like everything else here.
            .AddSingleton<IVibePlaylists>(sp => new VibePlaylistClient(
                sp.GetRequiredService<HttpClient>(),
                sp.GetRequiredService<IPeerCredentials>(),
                () => origin,
                sp.GetRequiredService<Library>(),
                closesConnection: false,
                sp.GetRequiredService<ILogger<VibePlaylistClient>>()))

            // And what the tab *plays*, which until now changed here and
            // stayed here - lost at the next refresh, since a tab's filesystem
            // is an in-memory one. Same premise again: a play of the server's
            // track is the server's play. See IPlayReporter.
            .AddSingleton<Importer.IPlayReporter>(sp => new Importer.OriginPlayReporter(
                sp.GetRequiredService<HttpClient>(),
                origin.ToString(),
                sp.GetRequiredService<IPeerCredentials>(),
                sp.GetRequiredService<ILogger<Importer.OriginPlayReporter>>()))

            // Continue Playing, which for a tab is also the only thing that
            // outlives a refresh - see AlbumProgressSyncService.
            .AddSingleton(sp => new AlbumProgressSyncService(
                sp.GetRequiredService<Library>(),
                sp.GetRequiredService<AlbumProgressTracker>(),
                sp.GetRequiredService<IPeerCredentials>(),
                sp.GetRequiredService<HttpClient>(),
                () => origin,
                sp.GetRequiredService<ILogger<AlbumProgressSyncService>>()));
    }

    // The one platform fork the audio pipeline needs.
    //
    // Decoding is ffaudio and rendering is MiniaudioSink, on every
    // platform. ffaudio comes from the FFAudio.NET packages everywhere;
    // miniaudio is the Miniaudio-CS NuGet on the desktops and vendored
    // builds (native/miniaudio) on Android and iOS.
    //
    // Neither of those ships a browser/WASM build (see SYNC-PLAN.md's
    // Flower.Web section), so Flower.Web gets WebAudioManager instead, driving
    // a browser <audio> element via [JSImport] rather than going through
    // IAudioSink/GaplessCoordinator at all (see its own remarks for why).
    internal static void RegisterAudio(IServiceCollection services)
    {
        if (OperatingSystem.IsBrowser())
        {
            services.AddSingleton<IAudioManager>(_ => new WebAudioManager());
            return;
        }

        services
            .AddSingleton(CreateAudioSink)
            .AddSingleton<IAudioManager>(sp =>
            {
                // There is no second decoder to fall back to any more, so a
                // façade that will not load is worth saying out loud once,
                // here, rather than as an identical fault on every track. It
                // is not fatal on purpose: browsing a library, editing tags
                // and running a sync all still work, and refusing to start
                // would take those away too.
                if (!Decoder.IsAvailable)
                {
                    sp.GetRequiredService<ILogger<GaplessAudioManager>>().LogCritical(
                        "ffaudio is not loadable here, so nothing can be decoded.");
                }

                return new GaplessAudioManager(
                    sp.GetRequiredService<IAudioSink>(),
                    sp.GetRequiredService<ILogger<GaplessAudioManager>>(),
                    sp.GetRequiredService<ILogger<GaplessCoordinator>>(),
                    sp.GetRequiredService<ILogger<FfmpegTrackDecoder>>());
            });
    }

    // MiniaudioSink, wrapped where the platform has an external route the
    // device API cannot reach: AirPlay on macOS (RoutedAudioSink).
    private static IAudioSink CreateAudioSink(IServiceProvider sp)
    {
        if (PlatformAudioManager.Current is { } platformSink)
            return platformSink;

        var local = new MiniaudioSink(sp.GetRequiredService<ILogger<MiniaudioSink>>());
        if (PlatformAudioManager.ExternalRoute is not { } route)
            return local;

        return new RoutedAudioSink(
            local,
            route,
            format => new QueuedOutputSink(route.CreateOutput(format.SampleRate), format, sp.GetRequiredService<ILogger<QueuedOutputSink>>()),
            sp.GetRequiredService<ILogger<RoutedAudioSink>>());
    }

    // The composition root. Every service is registered by *type* (or by a
    // factory when it needs something the container cannot produce on its own -
    // a platform hook, a loaded-from-disk value), and the container does the
    // constructing. Adding a dependency to an existing service is therefore an
    // edit to that service's constructor and nothing else; this method only
    // changes when a genuinely new service appears. It used to `new` all ~30 of
    // them by hand in dependency order and register them as instances, which
    // meant constructor injection was bypassed everywhere and every new
    // dependency was also an edit here (docs/ARCHITECTURE-REVIEW.md 2.3).
    private Control? Bootstrap(Microsoft.Extensions.Logging.ILogger logger, IServiceCollection services)
    {
        RegisterServices(services);

        // CommunityToolkit.Mvvm's Ioc.Default can only be configured once, so
        // this is the single hand-off point from registration to resolution.
        var provider = services.BuildServiceProvider();
        Ioc.Default.ConfigureServices(provider);

        // Which TLS certificates this device will accept from a Flower server:
        // the ones whose key it already paired with. Set here rather than
        // injected because the HttpClients that consult it are static or
        // self-constructed - see PeerHttpClient.IsPinnedServerKey for why that
        // shape, and DeviceCertificate for why a paired key is a sufficient
        // answer on its own.
        //
        // TrustedPeerStore caches, and every approval and revocation goes
        // through it, so a server paired after this line is accepted without
        // anything being re-registered and a revoked one stops being accepted
        // at once.
        {
            var trustedPeers = provider.GetRequiredService<TrustedPeerStore>();
            PeerHttpClient.IsPinnedServerKey = publicKey =>
                trustedPeers.IsTrusted(SignedRequestCanonicalizer.ComputeFingerprint(publicKey));
        }

        // What the audio pipeline's client signs each of its requests with.
        // Set the same way and for the same reason as the pin above: the
        // client that reads it is a static field on TrackDecoder, built before
        // any of this ran. Resolved per request rather than captured, so it
        // costs nothing here and is always the registered implementation.
        PeerHttpClient.SigningCredentials = () => Ioc.Default.GetService<IPeerCredentials>();

        // Where the audio pipeline's stream requests go, for the same reason:
        // a decoder is built without a container, and asks per request so a
        // track playing across a network change follows the server to its
        // new address - see PairedServerReachability.RouteStream. Absent on
        // the browser head, which streams through an <audio> element instead.
        //
        // And when the route changes under a track that is playing, it moves
        // then, rather than when its old connection finally goes quiet.
        if (provider.GetService<PairedServerReachability>() is { } reachability)
        {
            FfmpegTrackDecoder.RouteStream = reachability.RouteStream;
            reachability.Changed += (_, _) => FfmpegTrackDecoder.RerouteStreams();
        }

        var appSettings = provider.GetRequiredService<AppSettings>();
        // Before any window is created, so the very first frame already
        // renders in the saved variant instead of flashing OS-default then
        // switching.
        AppTheme.ApplyPalette(this);
        AppTheme.Apply(appSettings.ThemePreference);

        var library = provider.GetRequiredService<Library>();
        var playlistStore = provider.GetRequiredService<PlaylistStore>();

        // ResetPlaylists, not a loop of AddPlaylist: replaying the on-disk set
        // back into Library is not a change, and every mutation path persists
        // itself now (see Library's IPlaylistStore), so adding them one at a
        // time would write the whole set back out once per playlist.
        //
        // This subscription used to live here - the one place playlists were
        // written, covering the ~six mutation sites that each used to save by
        // hand. It moved into Library for the same reason the track writes
        // did: a rule the composition root enforces is still a rule something
        // else has to be wired up to, and Flower.Server had to wire up its own
        // equivalent separately. Library.RaisePlaylistsChanged is now the
        // single place a playlist set reaches disk, for both hosts.
        library.ResetPlaylists(playlistStore.Load(library.Tracks));

        // Immediately after, and not later with the other startup services: a
        // smart playlist's stored contents are as old as the last session, so
        // the sooner the opening pass runs the less chance the user sees a
        // stale "Recently Added". Start subscribes to the library events that
        // trigger later passes, so the background rescan below is covered by
        // having done this before it, not after.
        provider.GetRequiredService<SmartPlaylistRefresher>().Start();

        // Resolving IAudioManager is what actually opens the audio device (see
        // AddAudio), so it happens here rather than lazily under the first
        // ViewModel that happens to want it.
        var audioManager = provider.GetRequiredService<IAudioManager>();
        // Re-apply the persisted EQ curve before the very first frame of audio
        // plays, rather than waiting for the user to open the Equalizer window
        // this session - see EqualizerViewModel.
        if (appSettings.EqualizerSettings is { Enabled: true } eqSettings)
            audioManager.ApplyEqualizer(eqSettings);

        // Same idea for the render path's own tuning - prebuffer depth, fade
        // and ramp lengths. Clamped on the way in, since settings.json is
        // meant to be hand-edited here (there is no UI for these).
        audioManager.ApplyAudioTiming(appSettings.AudioTiming);

        // AlbumArtLoader is reached from `init`-only ViewModels built by static
        // builders (TrackListBuilder, AlbumGridBuilder), which have no
        // container and no constructor to inject through - so its dependencies
        // are handed to one instance here instead of it reaching into
        // Ioc.Default from inside a static method, which is what made it
        // untestable. Threading the instance the rest of the way down to
        // TrackRowViewModel/AlbumTileViewModel belongs with their decomposition
        // (docs/ARCHITECTURE-REVIEW.md 4.2).
        AlbumArtLoader.Current = provider.GetRequiredService<AlbumArtLoader>();
        ArtistPictureLoader.Current = provider.GetRequiredService<ArtistPictureLoader>();

        // Same seam, same reason: MainView, ScreenStackPanel and
        // RubberBandScroll animate from code-behind, where there is no
        // constructor to inject through. Everything with a constructor gets
        // the instance handed to it instead (MainViewModel ->
        // LibraryBrowserViewModel -> TrackRowViewModel).
        AnimationClock.Current = provider.GetRequiredService<AnimationClock>();

        var mainViewModel = Ioc.Default.GetRequiredService<MainViewModel>();

        // The last run's crash, if it left one and nobody has answered it
        // yet. With reporting on it goes to Sentry, unless it has been already
        // (PendingCrash.ReachedSentry), and nobody is asked anything. With it
        // off, the GitHub banner asks.
        if (PendingCrash.Read() is { } crash)
        {
            if (CrashReporting.Enabled && CrashReporting.Running)
            {
                if (!crash.ReachedSentry)
                {
                    logger.LogInformation("Reporting the last run's crash to Sentry: {Summary}", crash.Summary);
                    CrashReporting.CaptureRecorded(crash);
                }
                PendingCrash.Clear();
            }
            else
            {
                logger.LogInformation("Offering to report the last run's crash: {Summary}", crash.Summary);
                mainViewModel.CrashReport = new CrashReportOfferViewModel(crash, AppVersion.Full, IssueLink.Platform, IssueLink.HomeDirectory);
            }
        }

        // A new install hears once that its crashes are reported - only
        // where they really are, so a pre-release says nothing.
        if (CrashReporting.Running && CrashReporting.Enabled)
            mainViewModel.OfferCrashReportingNotice();

        // An update for the server this device administers, if it is one.
        mainViewModel.WatchServerUpdates();

        // Completed unless a first-run question is on screen - see below. The
        // startup rescan waits on it.
        var firstRunQuestion = Task.CompletedTask;

        Control? mainView = null;
        var watchesLibraryFolders = ApplicationLifetime is IClassicDesktopStyleApplicationLifetime;
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            ModalTooltips.Install();
            var window = new MainWindow(
                appSettings,
                provider.GetRequiredService<ColumnManager>(),
                provider.GetRequiredService<AppSettingsStore>())
            {
                DataContext = mainViewModel
            };
            desktop.MainWindow = window;
            mainView = window;

            // Once the window is on screen, since what a link does first is
            // ask - see MainWindow.OpenPairingLink.
            void TakePairingLinks(object? sender, EventArgs e)
            {
                window.Opened -= TakePairingLinks;
                PairingLinkInbox.Current.Attach(window.OpenPairingLink);
            }
            window.Opened += TakePairingLinks;

            // A first run that found a Music.app library asks before using it
            // (see ITunesLibraryOffer). Asked once the window is up, because a
            // dialog needs a visible owner - and the rescan below is held
            // until it is answered, so the one pass that follows scans the
            // folder and runs the two imports exactly as was just chosen. A
            // rescan started alongside the question would finish against the
            // settings from before it, and a second one started by the answer
            // would then race the first for which gets to write the library.
            //
            // A library that has stopped being found since the question was
            // armed leaves it armed: there is nothing to offer this launch.
            if (appSettings.ITunesLibraryOfferPending &&
                Importer.Importer.TryResolveAppleMusicFolder(logger) is { } offeredFolder)
            {
                var answered = new TaskCompletionSource();
                firstRunQuestion = answered.Task;
                var settingsStore = provider.GetRequiredService<AppSettingsStore>();

                async void AskAboutITunesLibrary(object? sender, EventArgs e)
                {
                    window.Opened -= AskAboutITunesLibrary;
                    try
                    {
                        var answer = await ITunesLibraryOfferWindow.ShowAsync(window, offeredFolder);
                        logger.LogInformation(
                            "Music.app library offer answered: add {Add}, play counts {SyncPlayCount}, date added {SyncDateAdded}",
                            answer != null, answer?.SyncPlayCount, answer?.SyncDateAdded);
                        ITunesLibraryOffer.Apply(appSettings, offeredFolder, answer);
                        await settingsStore.SaveAsync(appSettings);
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Asking about the Music.app library failed");
                    }
                    finally
                    {
                        answered.TrySetResult();
                    }
                }

                window.Opened += AskAboutITunesLibrary;
            }

            // A newer release, looked for once a day on a desktop installed
            // from one - see AppUpdatesViewModel.
            if (PlatformAppUpdater.Current is { } updater)
            {
                var settingsStore = provider.GetRequiredService<AppSettingsStore>();
                var updates = new AppUpdatesViewModel(
                    updater,
                    appSettings,
                    () => settingsStore.SaveAsync(appSettings),
                    provider.GetRequiredService<ILogger<AppUpdatesViewModel>>());
                mainViewModel.Updates = updates;
                window.AddCheckForUpdatesMenuItem(updates);
                updates.Start();
            }

            // A ~/Music/Flower that somebody else made is asked about, over
            // this window, the first time Flower needs the folder - a
            // download, a drop, the move of old downloads below.
            if (provider.GetService<FlowerFolder>() is { } flowerFolder)
            {
                flowerFolder.AskToTakeOver = folder => Dispatcher.UIThread.InvokeAsync(() => ConfirmDialogWindow.ShowAsync(
                    window,
                    "Use This Folder?",
                    $"{folder} already has files in it that Flower didn't put there.\n\n"
                    + "Flower keeps the songs it downloads, and the songs you add, in a folder of its own, "
                    + "and moves and deletes files in it. If it uses this one, what is already there becomes part of your library.",
                    "Use It",
                    "Use Another Folder"));
            }

            // Songs kept from a server this device was paired with before go
            // up to the one it is paired with now only on a yes, asked once
            // per folder - see LibraryMirrorService.AskToSendFolder.
            if (provider.GetService<LibraryMirrorService>() is { } mirror)
            {
                var store = provider.GetRequiredService<AppSettingsStore>();
                mirror.SaveSettings = () => store.SaveAsync(appSettings);
                mirror.AskToSendFolder = folder => Dispatcher.UIThread.InvokeAsync(() => ConfirmDialogWindow.ShowAsync(
                    window,
                    $"Copy \"{folder}\" to the server?",
                    $"This computer keeps the songs it had from \"{folder}\", a server it was paired with before. "
                    + "Copying them adds the ones the new server doesn't have to its library, for everyone who uses it.",
                    "Copy Them",
                    "Keep Them Here"));
            }

            // Avalonia's DBus integration can tear down after the dispatcher
            // has already stopped, and its observers then throw an unhandled
            // TaskCanceledException on a thread-pool thread, crashing the
            // process on an otherwise clean quit (AvaloniaUI/Avalonia#19523,
            // open as of 11.3.x). By the time Exit is raised every save has
            // already run (MainWindow.Closing flushes settings, columns, the
            // library, and the log), so end the process here before the DBus
            // teardown can race the dead dispatcher.
            if (OperatingSystem.IsLinux())
            {
                desktop.Exit += (_, _) =>
                {
                    AppLogging.Shutdown();
                    Environment.Exit(0);
                };
            }
        }
        else if (ApplicationLifetime is ISingleViewApplicationLifetime singleViewPlatform)
        {
            // Avalonia.Browser reports the same single-view lifetime iOS and
            // Android do, but a browser is a desktop-shaped surface, so it gets
            // the full MainView rather than the touch-first MobileMainView.
            //
            // Both are UserControls with no Background of their own - on
            // desktop MainWindow supplies the window background, and there is
            // no Window in a single-view lifetime. Without one the top level
            // composites onto the transparent page and every DynamicResource
            // themed brush underneath has nothing to sit on. Hosting the view
            // in a themed Panel gives it the surface MainWindow otherwise would.
            Control singleView;
            if (OperatingSystem.IsBrowser())
            {
                var browserMainView = new MainView { DataContext = mainViewModel };
                var browserRoot = new Border { Child = browserMainView };
                browserRoot[!Border.BackgroundProperty] =
                    new DynamicResourceExtension("SystemControlBackgroundAltHighBrush");
                singleView = browserRoot;

                WireBrowserPairing(mainViewModel);
                OpenSettingsFromUrl(mainViewModel, logger);
            }
            else
            {
                var mobileViewModel = Ioc.Default.GetRequiredService<MobileMainViewModel>();
                singleView = new MobileMainView { DataContext = mobileViewModel };
                PairingLinkInbox.Current.Attach(mobileViewModel.Pairing.OpenPairingLink);
            }

            singleViewPlatform.MainView = singleView;
            mainView = singleView;
        }

        // Animations tick on the display's own frames from here on, rather than
        // on a timer that knows nothing of them - see AnimationClock. Asked
        // lazily: a single view has no TopLevel until the platform attaches it,
        // and until then the clock falls back to its timer.
        if (mainView != null)
        {
            AnimationClock.Current.TopLevelProvider = () => TopLevel.GetTopLevel(mainView);
            SurviveUiExceptionsOnceShown(mainView);
        }

        // Where a half-listened track got to has to survive the app going away,
        // not just a pause - see PlaylistControlViewModel.SavePlaybackState.
        // Two hooks because the platforms end differently and neither raises
        // the other's event: a desktop window closes, and a phone app is
        // deactivated (Avalonia raises Deactivated for backgrounding, which is
        // as close to "about to be killed" as iOS/Android ever get).
        var playbackControls = provider.GetRequiredService<PlaylistControlViewModel>();

        // And the queue itself, which a phone otherwise lost every time it put
        // the app away - see PlayQueueStore.
        playbackControls.RestoreQueue();

        // Vibe Playlists, where this head has a server to make them: what it
        // offers follows what that server says (/info's vibePlaylists).
        if (provider.GetService<IVibePlaylists>() is { } vibes)
        {
            mainViewModel.VibePlaylists = vibes;
            playbackControls.VibePlaylists = vibes;
            playbackControls.VibeSkips = provider.GetService<IVibeSkipStore>();
            // The skips of Vibe Playlists deleted since, off the UI thread.
            if (playbackControls.VibeSkips is VibeSkipRepository skips)
            {
                var playlists = provider.GetRequiredService<Library>().Playlists.Select(p => p.Id).ToList();
                _ = Task.Run(() =>
                {
                    try
                    {
                        skips.Prune(playlists);
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "Could not prune the skips of deleted Vibe Playlists");
                    }
                });
            }
            var settingsForVibes = provider.GetRequiredService<AppSettings>();
            var originImporter = provider.GetService<Importer.IMusicImporter>() as Importer.OriginLibraryImporter;
            mainViewModel.VibePlaylistsState = originImporter != null
                ? () => originImporter.OriginVibePlaylists
                : () => string.IsNullOrEmpty(settingsForVibes.PairedServerFingerprint) ? null : settingsForVibes.PairedServerVibePlaylists;
            // And Endless Play: this device's switches, and the server offering it.
            mainViewModel.EndlessPlayOffered = originImporter != null
                ? () => originImporter.OriginEndlessPlay
                : () => string.IsNullOrEmpty(settingsForVibes.PairedServerFingerprint) ? null : settingsForVibes.PairedServerEndlessPlay;
            playbackControls.EndlessPlays = () => mainViewModel.EndlessPlay && mainViewModel.EndlessPlayOffered() == true;
        }

        // Constructed eagerly, for the same reason as NowPlayingIntegrationService
        // below: nothing else asks for it, and its exchanges have to start.
        // Absent where no head registered one (a test's container).
        var albumProgressSync = provider.GetService<AlbumProgressSyncService>();
        if (albumProgressSync != null)
            mainViewModel.Home.Shown += (_, _) => _ = albumProgressSync.ExchangeNowAsync();

        if (mainView is Window mainWindowForShutdown)
        {
            mainWindowForShutdown.Closing += (_, e) =>
            {
                // Settings is asking about unsaved changes first (MainWindow).
                if (e.Cancel)
                    return;

                playbackControls.SavePlaybackState();

                // Two things the paired server is told before the process
                // goes: where the album got to, and every track's state -
                // which on a desktop cannot be left to the push
                // SavePlaybackState sets off, since that one is posted to a
                // dispatcher about to stop. Both on the pool (PushTrackStateNowAsync
                // is already), so their continuations do not queue behind this
                // blocked thread; both at once, under one budget, so a server
                // that is not answering holds the window open two seconds
                // rather than four. What misses it still goes out next launch,
                // which restates every track. BoundedWait rather than
                // Task.Wait - see there for the debugger freeze that cost.
                var progress = albumProgressSync is { } sync ? Task.Run(sync.ExchangeNowAsync) : Task.CompletedTask;
                BoundedWait.ForAll(TimeSpan.FromSeconds(2), progress, mainViewModel.Sync.PushTrackStateNowAsync());
            };
        }
        if (TryGetFeature(typeof(IActivatableLifetime)) is IActivatableLifetime activatable)
            activatable.Deactivated += (_, _) =>
            {
                playbackControls.SavePlaybackState();
                // Now rather than after the usual debounce: a phone put in a
                // pocket may not run anything a second from now, and this is
                // exactly when the listener is likely to carry on elsewhere.
                _ = albumProgressSync?.ExchangeNowAsync();
            };

        // Constructed eagerly (nothing else references it) so its
        // subscriptions to PlaylistControlViewModel/IAudioManager start
        // immediately rather than lazily on first use - see
        // NowPlayingIntegrationService.cs / docs/MEDIA-KEYS-PLAN.md.
        Ioc.Default.GetRequiredService<NowPlayingIntegrationService>();

        // What this device plays, told to its server (docs/PRIVACY.md). Not
        // from a browser tab, which has no switch to turn it off with.
        if (provider.GetService<NowPlayingReporter>() is { } nowPlaying)
        {
            nowPlaying.Follow(playbackControls);
            mainViewModel.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MainViewModel.ShareNowPlaying))
                    nowPlaying.ReportSoon();
            };
        }

        base.OnFrameworkInitializationCompleted();

        // See SYNC-PLAN.md: mDNS discovery, then the /info handshake against
        // whatever it finds. Browse-only - this app has nothing to advertise,
        // because it is not a server (see NetworkDiscoveryService's own
        // top-of-file comment).
        //
        // Not under WASM: NetworkDiscoveryService sends and receives mDNS
        // multicast UDP, flatly unavailable inside a browser sandbox. A tab
        // does not need to discover anything anyway - it was served by the one
        // server it talks to (see SYNC-PLAN.md).
        if (!OperatingSystem.IsBrowser())
        {
            // Registered only on the matching !IsBrowser() branch of
            // RegisterServices, so resolving it is safe exactly here.
            var networkDiscovery = provider.GetRequiredService<NetworkDiscoveryService>();

            // Still needed with nothing to advertise: Android drops inbound
            // multicast without it, so this is what lets a browse be answered
            // at all (see AndroidMulticastLockHolder).
            PlatformMulticastLock.Current?.Acquire();
            networkDiscovery.Start();

            // Told the moment the network moves - Wi-Fi to cellular walking
            // out of the house - rather than finding out from a request to
            // an address that no longer exists. See INetworkChangeSource.
            networkDiscovery.ListenForNetworkChanges(PlatformNetworkChange.Current ?? new DotNetNetworkChangeSource());

            // Every address the paired server has told us about, registered as
            // a peer so the ordinary poll loop starts probing them. This is
            // what a client off its home network has instead of discovery -
            // mDNS is link-local, so away from home there is nothing to find
            // and this is the only route back to the server. See
            // PairedServerReachability and docs/REMOTE-ACCESS.md.
            _ = provider.GetRequiredService<PairedServerReachability>().RestoreRememberedAsync();
        }

        // Refresh the library in the background while the UI is already showing.
        //
        // Whatever IMusicImporter is registered: folders on disk for a desktop
        // or phone, the origin server's catalog for a browser tab (see
        // RegisterBrowserServices). This used to be skipped outright under WASM,
        // back when the only importer was a filesystem scanner and there was
        // nothing for the browser to scan - the sole remaining fork is the two
        // iTunes syncs below, which are about *this* machine's music library and
        // mean nothing for a catalog pulled off a server.
        var importer = provider.GetRequiredService<Importer.IMusicImporter>();
        var isLocalImporter = importer.ScansLocalFiles;
        var mainPlaylist = provider.GetRequiredService<MainPlaylist>();

        // Only the browser registers one - see IPlaylistWriter. PlaylistsChanged
        // rather than PlaylistsUpdated, because this needs to fire for exactly
        // the case that one deliberately skips: a local edit. It is already the
        // event that means "the on-disk copy is stale", and for a head whose
        // playlists live on a server, the server's copy is the on-disk copy.
        var playlistWriter = provider.GetService<Importer.IPlaylistWriter>();
        if (playlistWriter != null)
            library.PlaylistsChanged += (_, _) => playlistWriter.Schedule(library.Playlists);

        // Likewise the browser only - see IPlayReporter. A play raises
        // TrackChanged once it has been heard (Library.IncrementPlayCount), so
        // this needs no knowledge of the playback pipeline. The reporter picks
        // the plays out of everything else the event carries.
        var playReporter = provider.GetService<Importer.IPlayReporter>();
        if (playReporter != null)
            library.TrackChanged += (_, e) => playReporter.Report(e);

        // As soon as the server has said who this tab is, not once the whole
        // catalog has arrived - until then the page is held blank (see
        // BrowserPairingViewModel.IsChecking).
        if (importer is Importer.OriginLibraryImporter origin)
            origin.HandshakeAnswered += () => ReportBrowserPairing(origin, mainViewModel);

        _ = Task.Run(async () =>
        {
            var rescanLogger = AppLogging.CreateLogger("Flower.Rescan");
            // Before the busy scope, not inside it: a spinner saying
            // "Refreshing Library" behind an unanswered question would be
            // describing work that has not started.
            await firstRunQuestion;
            // Covers the whole sequence below, not just the two iTunes syncs'
            // own brief individual scopes - the rescan itself is the longest
            // part (~9s against a large real library) and previously had no
            // busy-spinner coverage of its own at all, which is why the
            // spinner was so easy to miss at startup.
            using var scan = mainViewModel.FirstMusic.BeginScan();
            using var busy = mainViewModel.BeginBusyScope("Refreshing Library");
            try
            {
                // A remote catalog has no paths, and logging this device's
                // (which still default to ~/Music even where nothing can read
                // it) would misdescribe what is about to happen.
                // What this device scans - its library folders, or on a
                // paired device Flower's own folder and Music.app's music -
                // see DeviceLibraryFolders.
                var scanPaths = DeviceLibraryFolders.ScanPaths(appSettings);
                if (isLocalImporter)
                {
                    // Downloads from before Flower had a folder of its own
                    // sat in ~/Music, and a server's songs at the top of
                    // Flower's folder from before each server had its own.
                    // Moved in before the scan, so it finds them where they
                    // now are.
                    if (provider.GetService<FlowerFolder>() is { } flowerFolder)
                    {
                        if (watchesLibraryFolders)
                            await flowerFolder.MoveOldDownloadsAsync(library);
                        await flowerFolder.MoveIntoServerFolderAsync(library);
                        scanPaths = DeviceLibraryFolders.ScanPaths(appSettings);
                    }

                    mainViewModel.ScannedFolders = scanPaths;
                    rescanLogger.LogInformation("Startup rescan starting for paths: {LibraryPaths}", string.Join(", ", scanPaths));
                }
                else
                {
                    rescanLogger.LogInformation("Startup library refresh starting from the remote catalog");
                }

                var stopwatch = Stopwatch.StartNew();
                // So the scan's paths are matched the way these folders'
                // filesystems compare names - see PathRules.
                library.UsePathRules(PathRules.For(Importer.Importer.ScanRoots(scanPaths)));
                // Minus anything removed from the library on purpose, before
                // the queue sees it as well as the library - see
                // Library.RemoveTracks.
                var freshTracks = library.WithoutExcluded(await importer.ImportAsync(scanPaths, busy.CountingSongs("Refreshing library")));
                rescanLogger.LogInformation("Startup rescan found {TrackCount} tracks in {ElapsedMs}ms", freshTracks.Count, stopwatch.ElapsedMilliseconds);

                // A tab has no system fonts, so the ones this catalog's text
                // needs - Japanese, emoji, whatever it contains - are fetched
                // here, before the tracks reach the UI, so the rows are first
                // laid out with them rather than as boxes to be redrawn. See
                // BrowserFonts.
                if (OperatingSystem.IsBrowser())
                {
                    await BrowserFonts.EnsureForAsync(
                        freshTracks.SelectMany(t => new[] { t.Title, t.Artists, t.Album, t.AlbumArtists, t.Genre, t.Composers }),
                        provider.GetRequiredService<HttpClient>(), BrowserLocation.Origin, rescanLogger);
                }

                // Update the playlist first so navigation is consistent when LibraryChanged fires
                mainPlaylist.ReplaceAll(freshTracks);
                // Persisted by UpdateTracks itself - see Library's
                // ITrackStore. Flower.Server's rescan is the same two
                // lines for the same reason.
                library.UpdateTracks(freshTracks);
                rescanLogger.LogInformation("Library saved ({TrackCount} tracks)", library.Tracks.Count);

                // Only the browser registers one - see IPlaylistImporter. After
                // UpdateTracks rather than before, because a playlist on the
                // wire names its tracks by description and can only be resolved
                // against a library that has already arrived.
                //
                // ReplacePlaylists, not ResetPlaylists. Reset is for replaying
                // the on-disk set into a Library before any window exists, and
                // deliberately announces nothing; this runs on a background task
                // with the UI already up, so nothing would rebuild the sidebar
                // and the playlists would be fetched and then invisible. Replace
                // also no-ops when the set came back identical, which is the
                // normal case on every rescan after the first.
                if (provider.GetService<Importer.IPlaylistImporter>() is { } playlistImporter)
                {
                    var origin = await playlistImporter.ImportAsync(library.Tracks);
                    var remotePlaylists = origin.Playlists;
                    // The same as the catalog's above, for a playlist called
                    // something its songs are not.
                    if (OperatingSystem.IsBrowser())
                    {
                        await BrowserFonts.EnsureForAsync(
                            remotePlaylists.Select(p => p.Name),
                            provider.GetRequiredService<HttpClient>(), BrowserLocation.Origin, rescanLogger);
                    }

                    // Before the install, not after: ReplacePlaylists raises
                    // PlaylistsChanged exactly as a user's own edit does, and
                    // the writer below has no other way to tell the two apart -
                    // without this every rescan would push the server's own
                    // playlists straight back at it.
                    playlistWriter?.NoteOriginState(origin);
                    library.ReplacePlaylists(remotePlaylists);
                    rescanLogger.LogInformation("Playlists refreshed from the remote catalog ({PlaylistCount})", remotePlaylists.Count);
                }

                // SyncITunesPlayCountAsync/SyncITunesDateAddedAsync each do their
                // own save (either may run again later via its own Settings
                // checkbox, independent of this startup rescan) and layer their
                // own more specific BusyMessage on top of this outer scope's.
                //
                // Who may is SyncRolePolicy's: a device of its own, or one of
                // its server's administrators, whose imports reach the server
                // through the track-state push - minus play counts when the
                // server reads Music.app itself. Settings enables the switches
                // by the same rule, and LocalSettingsBackend.SaveAsync applies
                // it to its own two.
                if (isLocalImporter && appSettings.SyncPlayCountFromITunes && SyncRolePolicy.MayImportPlayCountsFromMusicApp(appSettings))
                    await mainViewModel.SyncITunesPlayCountAsync();
                if (isLocalImporter && appSettings.SyncDateAddedFromITunes && SyncRolePolicy.MayImportFromMusicApp(appSettings))
                    await mainViewModel.SyncITunesDateAddedAsync();

                // From here on the library follows its folders - see
                // LibraryFolderWatcher. Started only now so that nothing it
                // does can race the scan above. Desktop only: a phone's
                // library folder is one only Flower writes to.
                if (isLocalImporter && watchesLibraryFolders)
                {
                    var watcher = new LibraryFolderWatcher(
                        library, mainViewModel.RescanLibraryAsync,
                        provider.GetRequiredService<ILogger<LibraryFolderWatcher>>(),
                        provider.GetRequiredService<ILogger<Importer.Importer>>());
                    watcher.Watch(scanPaths);
                    mainViewModel.FolderWatcher = watcher;
                }
            }
            catch (Exception ex)
            {
                // Without this, a failure here (e.g. a library path became
                // unreadable) would just be an unobserved task fault - logged
                // above via TaskScheduler.UnobservedTaskException, eventually,
                // but only once the GC finalizes the task; log it immediately
                // here instead.
                rescanLogger.LogError(ex, "Startup rescan failed");
            }
            finally
            {
                // A server that never answered leaves nothing to wait for: the
                // page shows what it has rather than staying blank.
                if (OperatingSystem.IsBrowser())
                    Dispatcher.UIThread.Post(() => mainViewModel.BrowserPairing.IsChecking = false);
            }
        });

        _startupTrace?.Finish();
        _startupTrace = null;

        return mainView;
    }

    // The browser half of the desktop client's "Server Settings..." button.
    //
    // That button issues an admin-granting pairing code against the server and
    // opens this page at #pair=<code>&page=settings. The page= half is what
    // decides whether the overlay opens: the code alone does not imply it, since
    // an ordinary listener pairs a tab to get a jukebox and nothing more. (See
    // ServerAdministrationViewModel.OpenInBrowserAsync and
    // WebUiHosting.BuildBrowserPairingUrl.)
    //
    // The tab administers with its own key, signed through the same
    // IPeerCredentials as everything else - there is no browser-specific
    // credential left to special-case here.
    //
    // The settings shown are then the *server's*, not this app's: a
    // RemoteServerSettingsBackend over the origin the page was served from, which
    // is the server itself.
    //
    // It lands the reader on the sidebar's Settings row rather than
    // opening a screen of its own, so arriving from that button and finding the
    // page yourself are the same place - and so the top bar's transport stays
    // on screen either way.
    private static void OpenSettingsFromUrl(MainViewModel mainViewModel, Microsoft.Extensions.Logging.ILogger logger)
    {
        try
        {
            // Off the container, not off the URL: reading the fragment consumes
            // it, and RegisterBrowserServices got there first because the code
            // it carries is what pairs this tab (see BrowserSession).
            var session = Ioc.Default.GetRequiredService<BrowserSession>();
            if (!string.Equals(session.Page, "settings", StringComparison.OrdinalIgnoreCase))
                return;

            // Posted rather than called inline: the view is not attached to a
            // visual tree yet at this point in OnFrameworkInitializationCompleted.
            // A request rather
            // than a selection, because the row only exists once the server has
            // said this tab is an administrator - which it has not yet.
            Dispatcher.UIThread.Post(mainViewModel.RequestSettingsPage);
        }
        catch (Exception ex)
        {
            // A malformed fragment, or a browser that would not give us one, must
            // not stop the app from starting - the user can still open Settings
            // themselves, they just will not be administering the server.
            logger.LogWarning(ex, "Could not open the server settings page");
        }
    }

    // The settings of the server this tab was served from. Browser-only: every
    // service it resolves is registered on RegisterBrowserServices' branch and
    // nowhere else.
    //
    // Asked for once per tab, by ServerAdministrationViewModel.ShowOrigin, and
    // shared by the Settings page and the server's own.
    //
    // The settings shown are the server's, never the tab's own. MainView's
    // no-Window branch used to build a LocalSettingsBackend, and a WASM tab's
    // own settings are nearly all inapplicable (no library folders, no
    // Music.app, no app-data folder to reveal) and written to an in-memory
    // filesystem a refresh empties.
    //
    // Reached only from a tab the server made an administrator: the sidebar
    // row that opens it is added once /info says so (MainViewModel.IsBrowserAdmin).
    // The server still re-checks every request, so this is a display decision.
    // What the server's /info answer means for this tab (see MainViewModel's
    // browser pairing section): unpaired shows the pairing screen and nothing
    // else, and only an administrator's tab is offered Server Settings. A page
    // that cannot hold a key never had anything to pair, so its reason wins -
    // a code box would send its user round a loop (see
    // BrowserPeerCredentials.UnauthenticatedReason).
    private static void ReportBrowserPairing(Importer.OriginLibraryImporter origin, MainViewModel mainViewModel)
    {
        var cannotPair = Ioc.Default.GetService<BrowserPeerCredentials>()?.UnauthenticatedReason;
        var unpaired = origin.OriginTrustsThisClient == false;
        var admin = origin.OriginCallerIsAdmin == true;
        var originFingerprint = origin.OriginFingerprint;
        var originName = origin.OriginAlias ?? "";

        Dispatcher.UIThread.Post(() =>
        {
            mainViewModel.BrowserOriginFingerprint = originFingerprint;
            mainViewModel.BrowserPairing.CannotPairReason = cannotPair;
            mainViewModel.BrowserPairing.IsUnpaired = unpaired;
            mainViewModel.BrowserOriginName = originName;
            mainViewModel.IsBrowserAdmin = admin;
            mainViewModel.BrowserPairing.IsChecking = false;
        });

        // An administrator's tab only: the route is theirs alone, and a
        // listener has no use for knowing how the owner mounted a disk.
        if (admin)
            _ = ReportLibraryWriteAccessAsync(mainViewModel);
    }

    // Whether the server can write to its music folders, asked once per page
    // load and shown as a banner when it cannot - see LibraryWriteWarning.
    // Best effort: a server that will not answer leaves the page without a
    // banner, not with an error about a warning.
    private static async Task ReportLibraryWriteAccessAsync(MainViewModel mainViewModel)
    {
        try
        {
            var status = await CreateOriginAdminClient().GetLibraryStatusAsync();
            var warning = LibraryWriteWarning.For(status.UnwritableFolders);
            Dispatcher.UIThread.Post(() => mainViewModel.ServerLibraryWriteWarning = warning);
        }
        catch (Exception ex)
        {
            AppLogging.CreateLogger("Flower.Browser").LogDebug(ex, "Could not ask the server whether it can write to its library");
        }
    }

    // The pairing screen's two hooks, for the browser head only: spending a
    // typed code with this tab's own key, and starting the page over once it
    // is spent.
    private static void WireBrowserPairing(MainViewModel mainViewModel)
    {
        var credentials = Ioc.Default.GetRequiredService<BrowserPeerCredentials>();
        mainViewModel.BrowserPairing.IsChecking = true;
        mainViewModel.BrowserPairing.Pairer = credentials.PairAsync;
        mainViewModel.BrowserPairing.AfterPaired = BrowserLocation.Reload;
        mainViewModel.OriginServerSettings = () => CreateOriginServerSettings(mainViewModel.BeginBusyScope);
    }

    // beginBusyScope is the tab's own status bar, where a rescan the page
    // starts is followed - see ServerRescanWatch.
    internal static SettingsViewModel CreateOriginServerSettings(Func<string?, IBusyScope>? beginBusyScope)
    {
        var client = CreateOriginAdminClient();
        var rescans = new ServerRescanWatch(client.GetLibraryStatusAsync, beginBusyScope, "Scanning the server",
            logger: AppLogging.CreateLogger("Flower.Browser"));
        return new(
            new RemoteServerSettingsBackend(client, rescans,
                async () => (await Ioc.Default.GetRequiredService<BrowserPeerCredentials>().IdentityAsync())?.Fingerprint),
            Ioc.Default.GetRequiredService<AppSettings>(),
            Ioc.Default.GetRequiredService<AppSettingsStore>(),
            AppLogging.CreateTypedLogger<SettingsViewModel>());
    }

    // The admin API of the server this page was served from, signed with the
    // tab's own key.
    private static ServerAdminClient CreateOriginAdminClient()
    {
        // The fourth argument is why this page is worth special-casing at all: a
        // tab served over plain http to anything but localhost has no
        // crypto.subtle, so it holds no key, so every request it makes is
        // unsigned and comes back 401 - which the settings panel would otherwise
        // report as "not paired", sending the user to pair again and again.
        // BrowserPeerCredentials knows the real reason; this hands it to whoever
        // shows the error.
        var browserCredentials = Ioc.Default.GetRequiredService<BrowserPeerCredentials>();
        return new ServerAdminClient(
            Ioc.Default.GetRequiredService<HttpClient>(), BrowserLocation.Origin,
            ServerAdminClient.SignWith(browserCredentials),
            () => browserCredentials.UnauthenticatedReason,
            AppLogging.CreateTypedLogger<ServerAdminClient>());
    }
}
