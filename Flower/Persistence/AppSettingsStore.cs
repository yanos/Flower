using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Serilog.Events;

using Flower.Audio;
using Flower.Services;

namespace Flower.Persistence
{
    // Settings > Presentation > Theme - see Flower.Services.AppTheme for how this
    // translates into Avalonia's own ThemeVariant.
    [JsonConverter(typeof(JsonStringEnumConverter<AppThemePreference>))]
    public enum AppThemePreference
    {
        System,
        Light,
        Dark,
    }

    // Settings > General, and View > Playback Controls at Bottom - see
    // MainViewModel.PlaybackControlsPlacement. Which edge of the window the
    // player bar runs along - what is playing, the transport, the volume and
    // output - above the sidebar and the page, or under them. The bar is the
    // same either way.
    [JsonConverter(typeof(JsonStringEnumConverter<PlaybackControlsPlacement>))]
    public enum PlaybackControlsPlacement
    {
        Top,
        Bottom,
    }

    // Everything the app persists to settings.json. The library folders and the
    // two iTunes imports come from MusicLibrarySettings, which Flower.Server's own
    // options type derives from as well - see there for why only that much is
    // shared and the rest of this stays app-only.
    public class AppSettings : MusicLibrarySettings
    {
        // Main window geometry, saved on close and restored on the next
        // launch. Null until the window has been closed at least once (first
        // run falls back to Avalonia's own default size/placement).
        public double? WindowWidth       { get; set; }
        public double? WindowHeight      { get; set; }
        public double? WindowX           { get; set; }
        public double? WindowY           { get; set; }
        public bool    WindowIsMaximized { get; set; }

        // What was searched for on the phone's Search tab, most recent first -
        // offered under the box as it is typed into. See
        // MainViewModel.RememberSearch, which is the only thing that writes it.
        public List<string> RecentSearches { get; set; } = [];

        // Repeat/shuffle toggles in the currently-playing control, remembered between launches.
        public bool IsRepeatEnabled  { get; set; }
        public bool IsShuffleEnabled { get; set; }

        // Track list column state (width/visibility/order - see ColumnManager)
        // and sort state (see MainViewModel).
        public List<ColumnState>? ColumnStates { get; set; }
        public string? SortColumn    { get; set; }
        public bool    SortAscending { get; set; } = true;

        // When sorting by Artist, order each artist's albums by year instead of
        // however they happened to appear - see MainViewModel.SortArtistAlbumsByYear.
        public bool SortArtistAlbumsByYear { get; set; }

        // The order the album and artist screens are in, by screen - picked
        // from a phone screen's header menu, or the desktop's Sort button.
        // Keys are BrowseSortScreen names, values BrowseSort.Format's.
        public Dictionary<string, string> ScreenSorts { get; set; } = new();

        // The tabs a phone's bar shows, left to right, by MobileTab name - set
        // in the phone's Settings. Null until changed there, which is
        // MobileTabs.Default.
        public List<string>? MobileTabs { get; set; }

        // Whether those tabs have their names under their icons.
        public bool MobileTabLabels { get; set; } = true;

        // Whether an album's screen on a phone has its row of round buttons
        // (play, shuffle, add to playlist, download) between the art and the
        // songs. Everything in it is also in the screen's header menu, and a
        // tap on a song plays the album from there.
        public bool MobileAlbumButtons { get; set; } = true;

        // Set on a first run that found a Music.app library, and cleared by
        // the answer to the question that run asks - see ITunesLibraryOffer.
        // While it is set both imports are off, so nothing is taken from
        // Music.app before somebody has said yes.
        public bool ITunesLibraryOfferPending { get; set; }

        // Whether the track list keeps its album-art well, how big the covers
        // in it are, and whether an album too short for its cover is padded
        // out to show it anyway - see ColumnManager.ShowAlbumArt, AlbumArtSize
        // and AlwaysShowAlbumArt, which read and write these, and Settings'
        // Presentation tab, which sets them. On by default: the art is most of
        // what the list looks like.
        public bool ShowAlbumArtColumn { get; set; } = true;
        public double AlbumArtSize { get; set; } = Flower.Controls.ColumnManager.DefaultAlbumArtSize;
        public bool AlwaysShowAlbumArt { get; set; } = true;

        // Follows the OS light/dark setting by default; Light/Dark force that
        // variant regardless of the OS - see Settings' Theme picker and
        // Flower.Services.AppTheme.
        public AppThemePreference ThemePreference { get; set; } = AppThemePreference.System;

        // Where the desktop's transport and what is playing sit - see
        // PlaybackControlsPlacement above. Under the page by default, where a
        // player's controls usually are.
        public PlaybackControlsPlacement PlaybackControlsPlacement { get; set; } = PlaybackControlsPlacement.Bottom;

        // What Home's shelves hold, on every head - set in Settings (the
        // desktop's General tab, the phone's Home card) and read by
        // HomeViewModel. Continue Playing is capped at so many albums, Recently
        // Played at so many songs, Recently Added at so many months back. Zero
        // hides that shelf.
        public int HomeContinuePlayingLimit { get; set; } = HomeDefaults.ContinuePlayingLimit;
        public int HomeRecentlyPlayedLimit  { get; set; } = HomeDefaults.RecentlyPlayedLimit;
        public int HomeRecentlyAddedMonths  { get; set; } = HomeDefaults.RecentlyAddedMonths;

        // Where Track Info puts a cover it changes: into the songs' files, or
        // into their album's folder (ArtworkPlacement). Set in Settings on
        // both heads (MainViewModel.SavesArtInAlbumFolder).
        [JsonConverter(typeof(JsonStringEnumConverter<ArtworkPlacement>))]
        public ArtworkPlacement ArtworkPlacement { get; set; } = ArtworkPlacement.Files;

        // Songs taken off Recently Played from their menu, each with the last
        // time it had started when it was - see
        // HomeViewModel.HideFromRecentlyPlayed. Keyed by song id.
        public Dictionary<string, DateTimeOffset> HomeRecentlyPlayedHidden { get; set; } = new();

        // The order of those shelves, top to bottom, by name - see
        // HomeShelfOrder. Null is its default.
        public List<string>? HomeShelfOrder { get; set; }

        // Which sidebar view (and, for a Playlist, which one - by name, since
        // Playlist objects themselves aren't stable across a relaunch) and how
        // far scrolled into it the user was, saved on close (MainWindow.Closing,
        // same synchronous-Save timing as the window geometry above) and
        // restored on the next launch - see MainViewModel.BuildSidebarItems and
        // MainView.axaml.cs's SaveCurrentViewState/RestoreInitialViewState.
        // LastSidebarKind is SidebarItemKind's own name ("Songs", "Albums",
        // "Playlist", etc.), not a raw int, so a future enum reorder can't
        // silently restore the wrong view. LastArtistName is the Artists
        // page's last pick.
        public string? LastSidebarKind    { get; set; }
        public string? LastPlaylistName   { get; set; }
        public string? LastArtistName     { get; set; }
        public double  LastScrollOffsetY  { get; set; }

        // Whether a desktop installed from a release looks for a newer one on
        // its own, when it last did, and which builds it takes
        // (releases, betas, dev builds) - see AppUpdatesViewModel, which is the only thing
        // that reads them. The date is what keeps a check to one a day across
        // launches as well as within one.
        public bool            CheckForUpdatesAutomatically { get; set; } = true;
        public DateTimeOffset? LastUpdateCheck              { get; set; }
        public UpdateChannel   UpdateChannel                { get; set; } = UpdateChannel.Stable;

        // The playlist folders shown closed in the sidebar, by Playlist.Id's
        // key - see PlaylistManagementViewModel.SetFolderExpanded. A folder
        // not listed is open, so a new one, and one that arrived by sync,
        // shows what is in it. This device's view only: it never syncs.
        public List<string> CollapsedPlaylistFolders { get; set; } = new();

        // The one server this device currently syncs with, picked manually
        // from MainViewModel.AvailableServers - null if not yet paired. PairedServerAlias is a display-only cache so Settings can
        // show the paired server's name even while it is not currently
        // reachable, without a live lookup.
        public string? PairedServerFingerprint { get; set; }
        public string? PairedServerAlias       { get; set; }

        // The paired server's icon (ServerIcon), remembered for the same
        // reason as its alias: the sidebar row shows it from launch, before
        // the server has answered, and while it cannot. The picture itself is
        // a file beside this one (PairedServerIcon); the token names which.
        public string PairedServerIconEmoji { get; set; } = "";
        public string PairedServerIconToken { get; set; } = "";

        // Set once a bulk sync with PairedServerFingerprint has actually
        // succeeded - i.e. the server really did accept the redeemed pairing
        // code, not merely that this device pointed itself at one. False the whole time
        // PairedServerFingerprint is set but every sync attempt is still
        // getting a 403 - see MainViewModel.IsAwaitingServerApproval, shown
        // as the device-detail header's "Waiting for server..." spinner.
        // Reset to false on every new PairWithServer call (a fresh pairing
        // request starts unconfirmed again).
        public bool PairedServerTrustConfirmed { get; set; }

        // Whether the paired server last said this device is one of its
        // administrators (DiscoveredDevice.WeAreAdmin, from /info). Remembered
        // rather than only read live, because what it gates has to be decided
        // offline too: whether this device may edit the server's songs at all
        // (SyncRolePolicy.MayEditSong) is asked the moment Track Info opens,
        // server in reach or not, and an owner's phone on a plane is still the
        // owner's phone. Display and local-edit policy only - the server
        // re-checks on every request, so a device that lies to itself about
        // this gains nothing there.
        public bool PairedServerGrantsAdmin { get; set; }

        // Whether the paired server reads play counts from a Music.app library
        // of its own (DiscoveredDevice.ServerImportsMusicAppPlays), so this
        // device leaves its own Music.app plays alone rather than counting them
        // a second time. Remembered for the same reason as the field above:
        // the import runs at startup, before the server has necessarily
        // answered.
        public bool PairedServerImportsMusicAppPlays { get; set; }

        // Whether the paired server makes Vibe Playlists
        // (DiscoveredDevice.ServerVibePlaylists): "off", "analysing" or
        // "ready", and the percent heard while analysing. Remembered so New
        // Vibe Playlist… is offered while the server is out of reach too; null
        // until it has said, which offers nothing.
        public string? PairedServerVibePlaylists { get; set; }

        public int? PairedServerVibePercent { get; set; }

        // Whether the paired server offers Endless Play
        // (DiscoveredDevice.ServerEndlessPlay), which this device's own
        // switch needs. Null until it has said.
        public bool? PairedServerEndlessPlay { get; set; }

        // The paired server's song path format (DiscoveredDevice.ServerSongPathFormat),
        // which files every song added here while paired - see
        // MainViewModel.ImportPathFormat. Remembered, with when it was first
        // heard, for a drop made while the server is out of reach. Null until
        // it has said, which files by SongPathFormat.Default.
        public SongPathFormatDto? PairedServerSongPathFormat { get; set; }
        public DateTimeOffset? PairedServerSongPathFormatSince { get; set; }

        // Songs uploaded from the server's folder that the server filed
        // somewhere else, and that are still to be moved there here: their
        // paths on this device. See LibraryMirrorService.PutWhereServerFiled.
        public List<string> SongsAwaitingServerPath { get; set; } = [];

        // This device's master switch over its AI features (Settings > AI
        // Features): off, it uses neither Vibe Playlists nor Endless Play,
        // whatever their own switches below and its server say - each keeps
        // its own setting for when this comes back on. On by default, so the
        // features' own defaults decide.
        public bool UseAiFeatures { get; set; } = true;

        // Endless Play on this device: when the queue runs out, carry on with
        // songs that sound like the last few (docs/VIBE-PLAYLIST-PLAN.md,
        // "Endless Play"). Off by default, since it changes what plays
        // without anyone asking; and only where a server offers it.
        public bool EndlessPlay { get; set; }

        // Vibe Playlists on this device: whether it offers to make one at all
        // while its server can (MainViewModel.CanMakeVibePlaylists), and
        // whether the ones there are show in its lists. On by default. The listener's own switch, beside Endless Play's; how the
        // server listens, and whether it does, stay in the server's settings.
        public bool UseVibePlaylists { get; set; } = true;

        // When a bulk sync with PairedServerFingerprint last actually succeeded.
        // Persisted rather than kept in memory because the question it answers -
        // "is what I'm looking at current?" - is asked right after a relaunch as
        // often as during a session. Cleared on unpair, along with the pointer
        // itself. Shown under the server's name in Settings > Devices.
        public DateTimeOffset? PairedServerLastSyncedAt { get; set; }

        // Every address the paired Server has told us it can be reached on,
        // from the addresses field of its /info handshake (see
        // SyncInfoResponseDto and LocalAddresses). Refreshed - replaced, not
        // merged - on each successful handshake, so an address the server has
        // stopped reporting stops being probed.
        //
        // This is what makes a paired server survive leaving the house. Before
        // it, reachability *was* mDNS discovery, and mDNS is link-local: off
        // the home network the paired server simply vanished, with no record of
        // any address to fall back on. See PairedServerReachability and
        // docs/REMOTE-ACCESS.md.
        public List<string> PairedServerAddresses { get; set; } = [];

        // Addresses the user typed in themselves, for a server they have never
        // shared a network with and therefore could never discover. Kept apart
        // from PairedServerAddresses because these are the user's to remove and
        // must survive the refresh above, which otherwise overwrites whatever
        // the server most recently reported.
        public List<string> ManualServerAddresses { get; set; } = [];

        // Whether this Client pushes its own recent log lines to its paired
        // Server at the end of each library sync (LibrarySyncService.
        // PushLogSnapshotAsync). The server merges overlapping snapshots into
        // the rolling seven-day history shown in its Logs tab.
        //
        // On by default: the person who runs the server is the person who ends
        // up diagnosing a listener's phone, and a listener cannot be talked
        // through finding a log file over the phone. A snapshot that is only
        // there when somebody thought to turn it on ahead of time is a
        // snapshot that is never there when it is wanted.
        //
        // Still a switch, because of what the payload is: exception text and
        // absolute filesystem paths, i.e. usernames and library layout, which
        // nothing else in the sync protocol exposes. Anyone who would rather
        // not hand that over, even to their own server, can say so.
        public bool ShareLogsWithPairedServer { get; set; } = true;

        // Whether this device tells its server what it is playing, for that
        // server's administrators to see (NowPlayingReporter). On by default.
        public bool ShareNowPlaying { get; set; } = true;

        // Whether this device sends its crashes, anonymised, to Flower's
        // developer (CrashReporting, docs/PRIVACY.md). On by
        // default: nothing in a report names a person, a song or a server,
        // and a bug nobody reports is a bug nobody fixes. Read once before
        // anything else at startup (ReadSendCrashReports), then live.
        public bool SendCrashReports { get; set; } = true;

        // Whether this install has been told that crash reports are on
        // (CrashReportingNoticeViewModel), once, the first time it ran with
        // reporting actually sending. Either answer sets it.
        public bool CrashReportingNoticeSeen { get; set; }

        // The duplicate songs (Track.SyncKey) the banner has already been
        // answered about - see DuplicateSongsNoticeViewModel.
        public List<string> DismissedDuplicateSongs { get; set; } = new();

        // Whether an admin device sends its own files to the paired server
        // when it is reaching that server from somewhere other than the
        // server's own network - over a tailnet, a forwarded port, a phone's
        // cellular connection (see LibraryMirrorService).
        //
        // Off by default. On the LAN an upload is free and fast, and happens
        // without anyone asking; away from it the same upload is an album's
        // worth of somebody's data plan, or an afternoon over a relayed link,
        // and that is a thing to opt into rather than discover on a bill.
        // Nothing is lost by leaving it off: the files wait, and go up the
        // next time the device is home.
        //
        // Only the files - in either direction: a new version of a song that
        // this device has a copy of is fetched under the same rule. Telling
        // the server a song was deleted, moved or retagged, or sending it a
        // cover, is small, and goes over whatever connection there is.
        public bool UploadWhenAwayFromHome { get; set; }

        // Whether an admin device takes the songs in its Music.app library into
        // Flower and sends the server the ones it lacks - Settings > Library's
        // "Add songs from Music.app to Flower". Only on a device paired to a
        // server as one of its administrators (SyncRolePolicy.
        // MayAddSongsFromMusicApp); a device of its own takes the folder in as
        // a library folder instead. Add-only: a song Music.app deletes is
        // dropped from this device and from nothing else (DeviceLibraryFolders).
        //
        // Off by default, because turning it on can send gigabytes.
        public bool AddSongsFromMusicApp { get; set; }

        // Where Flower's own folder is, when it is not where it would be by
        // default - set once, when ~/Music/Flower turned out to be somebody
        // else's and the answer was not to take it over. See FlowerFolder.
        public string? FlowerFolderPath { get; set; }

        // The folder each server this device has paired with keeps its songs
        // in, under Flower's folder's Servers/. By name, not by path: on iOS
        // the container's path changes across a reinstall. See FlowerFolder.
        public List<ServerFolderRecord> ServerFolders { get; set; } = [];

        // Log viewer preferences, remembered between launches the same way
        // IsRepeatEnabled/IsShuffleEnabled are - see LogViewerViewModel. Shared
        // by both places a log is read: the app's own Log window (View > Log...)
        // and the Logs tab of a server's settings.
        public double        LogFontSize        { get; set; } = 12;
        public LogEventLevel LogMinimumLevel    { get; set; } = LogEventLevel.Verbose;
        public bool          LogWordWrapEnabled { get; set; } = false;
        public bool          LogGroupRepeats    { get; set; } = false;

        // Where the settings screen was left, so coming back to it comes back
        // to the same place instead of to General every time - see
        // SettingsViewModel.RememberedTab. Two of them rather than one: a
        // device's own settings and a server's are different screens with
        // different tabs, and a single shared key would land somebody on
        // "Network" in a screen that has no network to configure. Empty until
        // they have been somewhere other than the first tab.
        public string SettingsTab       { get; set; } = "";
        public string ServerSettingsTab { get; set; } = "";

        // Whose log that server's Logs tab was showing: the fingerprint of a
        // device on its roster, or empty for the server's own log. A remembered
        // device that is not on the roster of whatever server is being looked
        // at now (it was forgotten, or this is a different server) falls back
        // to the server's own.
        public string ServerSettingsLogSource { get; set; } = "";

        // The floor for what reaches the log at all, as opposed to LogMinimumLevel
        // above, which only filters what an already-written entry shows as. Debug
        // by default: the per-tick lines (discovery polls every 5s, decoder
        // callback tracing) sit at Verbose so they are not written unless someone
        // is actually chasing a bug. Raising this to Verbose is the "turn the
        // noise on" switch; read at startup by App.axaml.cs, so it takes effect
        // on the next launch rather than immediately.
        // Written as a name rather than a number, unlike LogMinimumLevel above:
        // this is the one log setting somebody edits by hand, because turning it
        // up is what you do *before* the run you want logged, and "Verbose"
        // survives being read back by a human where 0 does not.
        [JsonConverter(typeof(JsonStringEnumConverter<LogEventLevel>))]
        public LogEventLevel LogFileMinimumLevel { get; set; } = LogEventLevel.Debug;

        // EQ window (View > Equalizer...) preferences, remembered between
        // launches the same way IsRepeatEnabled/IsShuffleEnabled are - see
        // EqualizerViewModel. Null until the user opens the Equalizer window
        // at least once (distinct from Enabled=false, which is an explicit
        // bypass) - eagerly re-applied at startup in App.axaml.cs, not only
        // when the window is opened.
        public EqualizerSettings? EqualizerSettings { get; set; }

        // Render-path latency/declick tuning - see AudioTimingSettings. Not
        // null-by-default like EqualizerSettings above: there is no "the user
        // has never touched this" state to distinguish, only defaults that can
        // be overridden by hand-editing settings.json. Applied at startup in
        // App.axaml.cs the same way the equalizer is.
        public AudioTimingSettings AudioTiming { get; set; } = new();
    }

    public class ServerFolderRecord
    {
        public string Fingerprint { get; set; } = "";
        public string Name        { get; set; } = "";

        // Whether this folder's songs may go up to another server this device
        // is paired with as an administrator, by that server's fingerprint.
        // Missing means not asked yet, which holds them back.
        public Dictionary<string, bool> SendTo { get; set; } = [];
    }

    public class ColumnState
    {
        public string Id        { get; set; } = "";
        public bool   IsVisible { get; set; } = true;
        public double Width     { get; set; } = 100;
        public int    Order     { get; set; } = 0;
    }

    public class AppSettingsStore
    {
        private readonly ILogger<AppSettingsStore> _logger;

        // Convenience overload for the many call sites (mostly tests) that don't
        // care about log output - production code always goes through the other
        // constructor instead (see App.axaml.cs), which gets a real, properly
        // DI-configured ILogger<AppSettingsStore>.
        public AppSettingsStore() : this(NullLogger<AppSettingsStore>.Instance) { }

        public AppSettingsStore(ILogger<AppSettingsStore> logger) : this(logger, null) { }

        // pairingBackup keeps the pairing in the platform's secure store as
        // well, so it survives the app being reinstalled - see PairingBackup.
        // Null in tests, and wherever there is nothing to back up into.
        public AppSettingsStore(ILogger<AppSettingsStore> logger, PairingBackup? pairingBackup)
        {
            _logger = logger;
            _pairingBackup = pairingBackup;
        }

        private readonly PairingBackup? _pairingBackup;

        public static string StorePath => Path.Combine(AppDataDirectory.Path, "settings.json");

        // Where this store reads and writes: StorePath as it stood when the
        // store was made. An app sets its data directory once, before any
        // store exists, so this is the same file either way there. A test
        // run is where it differs. Each test class pins a directory of its
        // own, and a save that comes late - ColumnManager's debounced one,
        // 500ms after a column moved, or any fire-and-forget SaveAsync of a
        // test long finished - used to resolve the path when it ran, and so
        // wrote into whichever test had the directory by then. On the iOS
        // simulator, where every suite shares one process, that put TestIoc's
        // default AppSettings over AppSettingsStoreTests' own file mid-test.
        private readonly string _path = StorePath;

        public AppSettings Load()
        {
            var stored = LoadFromDisk();
            var settings = stored ?? new AppSettings();
            var changed = false;

            // No settings file at all is a fresh install - which, when the
            // secure store still holds a pairing, means a reinstall. Put the
            // pairing back before anything reads the settings.
            if (stored is null && _pairingBackup?.RestoreInto(settings) == true)
                changed = true;

            // A first run that finds a Music.app library asks before taking it
            // (ITunesLibraryOfferWindow, shown over the main window), and that
            // question is the only way the folder gets in on its own. It used
            // to be added here on every load for as long as a master switch
            // was on; now it is a folder like any other once it is in the
            // list, and Add Folder is how it comes back after a no. Only a Mac
            // ever finds one, which is what keeps this to the desktop.
            var offeredFolder = stored is null ? Importer.Importer.TryResolveAppleMusicFolder(_logger) : null;
            if (offeredFolder != null)
            {
                _logger.LogInformation("First run - found a Music.app library at {Folder}, to be offered rather than adopted", offeredFolder);
                ITunesLibraryOffer.Arm(settings);
                changed = true;
            }

            // First run only (no settings file on disk yet), and only if nothing
            // above already gave this device a folder: start from Local, the
            // folder Flower copies the songs it is given into (FlowerFolder),
            // so a fresh install has somewhere to put them. Not ~/Music, as it
            // used to be: that nests Local inside another library folder, and
            // on a default Mac it is the Music.app library being offered
            // above. Seeded into the persisted list rather than applied as a
            // scan-time default, so that it is visible in Settings and stays
            // removed once removed. A browser tab has no folders, and the
            // phones none to seed: Android scans via MediaStore rather than a
            // path, and iOS's own Documents directory is handled inside
            // Importer, since its absolute path can change across a reinstall
            // and so must not be persisted here.
            if (stored is null && settings.LibraryPaths.Count == 0 &&
                !OperatingSystem.IsIOS() && !OperatingSystem.IsAndroid() && !OperatingSystem.IsBrowser())
            {
                var local = FlowerFolder.LocalPathFor(settings);
                _logger.LogInformation("First run - seeding library folders with {Local}", local);
                settings.LibraryPaths.Add(local);
                changed = true;
            }

            if (changed)
                Save(settings);
            else
                // An install that was already paired before the secure store
                // existed is backed up now, rather than at whatever settings
                // save happens to come next - the reinstall it is meant for
                // could come first.
                _pairingBackup?.Mirror(settings);

            return settings;
        }

        private AppSettings? LoadFromDisk() =>
            AtomicJsonFile.Read(_path, FlowerJsonContext.Default.AppSettings, _logger);

        // Reads LogFileMinimumLevel alone, before anything else has run. This
        // exists because of an ordering knot: AppLogging.Initialize has to be
        // the very first thing in startup (classes with a static logger field
        // bind whatever factory exists the first time they are touched), but the
        // level it should use is stored in settings.json - and a full Load()
        // logs, seeds library paths and can write the file back, none of which
        // may happen this early. So this peeks at the one field and nothing
        // else, deliberately without a logger: there is no log to write to yet,
        // and a settings file that cannot be read is already reported properly
        // by the real Load() moments later. Any failure just means the default.
        public static LogEventLevel ReadLogFileMinimumLevel()
        {
            try
            {
                using var stream = File.OpenRead(StorePath);
                using var document = JsonDocument.Parse(stream);
                if (!document.RootElement.TryGetProperty(nameof(AppSettings.LogFileMinimumLevel), out var level))
                    return LogEventLevel.Debug;

                // Both forms accepted. The property serializes as a name, but a
                // settings.json written before that converter existed - or by
                // hand, or by anything else round-tripping the enum - carries a
                // number instead, and refusing to read it would silently reset
                // somebody's chosen level to the default.
                if (level.ValueKind == JsonValueKind.String
                    && Enum.TryParse<LogEventLevel>(level.GetString(), ignoreCase: true, out var named))
                {
                    return named;
                }

                if (level.ValueKind == JsonValueKind.Number
                    && level.TryGetInt32(out var ordinal)
                    && Enum.IsDefined(typeof(LogEventLevel), ordinal))
                {
                    return (LogEventLevel)ordinal;
                }
            }
            catch
            {
                // Missing, unreadable or malformed - the default is the right
                // answer for all three, and this is not the place to say so.
            }

            return LogEventLevel.Debug;
        }

        // SendCrashReports alone, for the same reason as the level above:
        // crash reporting starts before the full Load() may run, so a crash
        // during startup is caught too. Any failure means the default, on.
        public static bool ReadSendCrashReports()
        {
            try
            {
                using var stream = File.OpenRead(StorePath);
                using var document = JsonDocument.Parse(stream);
                if (document.RootElement.TryGetProperty(nameof(AppSettings.SendCrashReports), out var send)
                    && send.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    return send.GetBoolean();
                }
            }
            catch
            {
                // Missing, unreadable or malformed - the default.
            }

            return true;
        }

        // ColumnManager's debounced save fires on every column resize/reorder/
        // hide, so overlapping writes to settings.json are routine rather than
        // exceptional - the same reason LibraryStore needed a lock, applied here
        // too rather than left as the one unprotected store.
        private readonly SemaphoreSlim _writeLock = new(1, 1);

        public async Task SaveAsync(AppSettings settings)
        {
            await _writeLock.WaitAsync();
            try
            {
                await AtomicJsonFile.WriteAsync(_path, settings, FlowerJsonContext.Default.AppSettings);
                _pairingBackup?.Mirror(settings);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        // Synchronous counterpart for the Window.Closing handler, where the
        // process may exit before an async save completes.
        public void Save(AppSettings settings)
        {
            _writeLock.Wait();
            try
            {
                AtomicJsonFile.Write(_path, settings, FlowerJsonContext.Default.AppSettings);
                _pairingBackup?.Mirror(settings);
            }
            finally
            {
                _writeLock.Release();
            }
        }
    }
}
