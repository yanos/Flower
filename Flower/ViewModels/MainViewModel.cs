using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;

using Avalonia.Media;
using Avalonia.Threading;

using CommunityToolkit.Mvvm.Input;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Flower.Controls;
using Flower.Importer;
using Flower.Logging;
using Flower.Models;
using Flower.Persistence;
using Flower.Services;
using Flower.ViewModels.Mobile;

using Material.Icons;

namespace Flower.ViewModels;

public partial class MainViewModel : ViewModelBase, IDisposable, IDeviceSidebarHost, IPeerSyncHost, IPlaylistManagementHost, ILibraryBrowseHost, ISidebarRenameHost
{
    // Defaults to a no-op logger for the parameterless design-time constructor
    // below, which never receives one via DI - overwritten by the real
    // constructor's injected ILogger<MainViewModel> otherwise.
    private ILogger _logger = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

    private readonly PlaylistControlViewModel _playlistControlViewModel;
    private AppSettings _appSettings;
    private IMusicImporter? _importer;
    private readonly FlowerFolder? _flowerFolder;
    private readonly LibraryMirrorService? _libraryMirror;
    private MainPlaylist?      _mainPlaylist;
    private DeviceIdentity? _deviceIdentity;

    // Kept, not just consumed in the constructor: "Server Settings..." signs a
    // request against the selected server with it (see
    // OpenSelectedServerSettingsAsync). Null on Flower.Web/WASM, same as
    // _deviceIdentity - see the constructor's note on the sync-stack parameters.
    private readonly DeviceSigningKey? _signingKey;

    // Kept for ArtEditorFor: changing the cover of a song that lives on the
    // paired server means finding that server and signing a request to it.
    private readonly PeerTrackResolver? _peerTrackResolver;
    private readonly IPeerCredentials? _peerCredentials;
    private PairedServerReachability? _reachability;

    // The paired server's icon (ServerIcon), shown on its sidebar row and the
    // phone's server row. Null on a head with no peer stack - the browser,
    // whose one server is the page it is on.
    public PairedServerIcon? PairedIcon { get; }

    // Looking for and offering a newer release - the banner across the page
    // and the Updates rows in Settings > General. Set at startup on a desktop
    // installed from a release (PlatformAppUpdater), and null everywhere
    // else, which hides both.
    private AppUpdatesViewModel? _updates;
    public AppUpdatesViewModel? Updates
    {
        get => _updates;
        set
        {
            _updates = value;
            OnPropertyChanged();
        }
    }

    // The last run's crash, offered for reporting - the banner across the
    // page on a desktop, atop Home on a phone. Set at startup when there is
    // one (PendingCrash) and null otherwise, which hides both.
    private CrashReportOfferViewModel? _crashReport;
    public CrashReportOfferViewModel? CrashReport
    {
        get => _crashReport;
        set
        {
            _crashReport = value;
            OnPropertyChanged();
        }
    }

    // That crash reports are on, said once to a new install
    // (CrashReportingNoticeViewModel) - beside CrashReport, on the same two
    // surfaces. Null once answered, or when there is nothing to say.
    private CrashReportingNoticeViewModel? _crashReportingNotice;
    public CrashReportingNoticeViewModel? CrashReportingNotice
    {
        get => _crashReportingNotice;
        private set
        {
            _crashReportingNotice = value;
            OnPropertyChanged();
        }
    }

    // Called at startup where reports actually leave (CrashReporting.Running).
    public void OfferCrashReportingNotice() =>
        CrashReportingNotice = CrashReportingNoticeViewModel.OfferFor(
            _appSettings, () => SendCrashReports = false, SaveSettings);

    // The same, for the phone's server row to bind: one of the two, or
    // neither.
    public IImage? PairedServerIconImage => PairedIcon?.Image;
    public string PairedServerIconEmoji => PairedIcon?.Image == null ? PairedIcon?.Emoji ?? "" : "";
    public bool HasPairedServerIconEmoji => PairedServerIconEmoji.Length > 0;
    public bool HasPairedServerIconImage => PairedServerIconImage != null;
    private AppSettingsStore? _appSettingsStore;

    // The P2P sync coordinator - when to sync, with whom, and the
    // pairing/trust handshake around it. Everything below that touches sync is
    // a forwarder onto it, kept here because XAML (MainView, ServerPickerView,
    // mobile's SettingsView) and MobileMainViewModel bind to this ViewModel.
    public PeerSyncCoordinator Sync { get; } = null!;

    public bool IsSyncing => Sync.IsSyncing;

    // Changing a cover, for the desktop Track Info window. Here because this
    // holds what that needs: the library, and the paired server and the
    // credentials to reach it.
    public AlbumArtEditor ArtEditorFor(IReadOnlyList<Track> tracks, ILogger logger) =>
        new(tracks, Library, _appSettings, _peerTrackResolver, _peerCredentials, logger);

    // Where Track Info puts a cover it changes: the album's folder, or the
    // songs' files (AppSettings.ArtworkPlacement). This device's own setting,
    // switched in Settings on either head - desktop's Library tab, the phone's
    // Album Art card.
    public bool SavesArtInAlbumFolder
    {
        get => _appSettings.ArtworkPlacement == ArtworkPlacement.Folder;
        set
        {
            var placement = value ? ArtworkPlacement.Folder : ArtworkPlacement.Files;
            if (_appSettings.ArtworkPlacement == placement)
                return;
            _appSettings.ArtworkPlacement = placement;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    // Where a song copied into the library is filed (SongPathFormat). Unpaired,
    // this device's own; paired, its server's as last heard, even while the
    // server is out of reach, and the default until it has said. The own one
    // is kept meanwhile for when this device is unpaired. See docs/SYNC-PLAN.md,
    // "Where added songs go".
    public SongPathFormat ImportPathFormat => IsPairedToServer
        ? _appSettings.PairedServerSongPathFormat is { } server ? SongPathFormat.From(server) : SongPathFormat.Default
        : SongPathFormat.From(_appSettings);

    private bool IsPairedToServer => !string.IsNullOrEmpty(_appSettings.PairedServerFingerprint);

    // This device's own format's three settings, as Settings > Library edits
    // them (LocalSettingsBackend). Never the server's.
    public (string FolderFormat, bool Rename, string FileNameFormat) OwnSongPathFormat =>
        (_appSettings.ImportFolderFormat ?? "", _appSettings.RenameImportsFromTags, _appSettings.ImportFileNameFormat ?? "");

    // What Settings shows: the server's on a paired device, else this one's.
    public (string FolderFormat, bool Rename, string FileNameFormat) ShownSongPathFormat =>
        IsPairedToServer && ImportPathFormat is var server
            ? (server.FolderFormat ?? "", server.FileNameFormat != null, server.FileNameFormat ?? SongPathFormat.DefaultFileNameFormat)
            : OwnSongPathFormat;

    public void SetOwnSongPathFormat(string folderFormat, bool rename, string fileNameFormat)
    {
        if (OwnSongPathFormat == (folderFormat, rename, fileNameFormat))
            return;
        var before = SongPathFormat.From(_appSettings);
        _appSettings.ImportFolderFormat = folderFormat;
        _appSettings.RenameImportsFromTags = rename;
        _appSettings.ImportFileNameFormat = fileNameFormat;
        SaveSettings();
        _logger.LogInformation("Added songs are filed by {Format}, until now {Previous}", SongPathFormat.From(_appSettings), before);
    }

    // What Track Info shows and edits, on either head - see TrackInfoViewModel.
    // Built here for the same reason as ArtEditorFor: this holds who may edit
    // what and which server a song comes from.
    public TrackInfoViewModel TrackInfo() =>
        new(Library, CanEditTagsOf, PairedServerSourceName, LoggerFactory.CreateLogger<TrackInfoViewModel>());

    // What decides a song or album menu's entries for these songs - see
    // ActionMenus. removal is null on a head with no LibraryRemovalService,
    // which then offers no Remove from Library.
    public MenuFacts MenuFactsFor(IReadOnlyList<Track> tracks, LibraryRemovalService? removal) =>
        new(tracks.Count,
            tracks.Count(Availability.IsDownloadable),
            Downloads.IsBulkDownloading,
            LocalFileDeletion.LocalFiles(tracks).Count,
            removal?.Removable(tracks).Count ?? 0,
            _replacement?.Replaceable(tracks).Count ?? 0);

    // Replace File… over these songs, on either head. Null when none of them
    // can be replaced from here, or the head has no files to replace them with.
    public ReplaceFilesViewModel? ReplaceFiles(IReadOnlyList<Track> tracks) =>
        CanReplaceFiles(tracks)
            ? new ReplaceFilesViewModel(_replacement!, tracks, LoggerFactory.CreateLogger<ReplaceFilesViewModel>())
            : null;

    public bool CanReplaceFiles(IReadOnlyList<Track> tracks) => _replacement?.Replaceable(tracks).Count > 0;

    // Files set aside by a replacement, put back: how many, and why one was not.
    public (int Restored, string? Error) RestoreReplacedFiles(IReadOnlyList<string> paths) =>
        _replacement?.Restore(paths) ?? (0, null);

    private readonly SongReplacementService? _replacement;

    // The paired server's name when every one of these tracks is one of its
    // songs rather than a file here; null otherwise. Track Info names it where
    // a file path would go.
    public string? PairedServerSourceName(IReadOnlyList<Track> tracks) =>
        AlbumArtEditor.PairedServerSourceName(tracks, _appSettings);

    // Whether Track Info may edit this song - see SyncRolePolicy.MayEditSong
    // for the rule. A song of this device's own, always; a song of the paired
    // server's, only on a device that server made an administrator, and then
    // whether or not there is a file of it here: the edit is sent to the
    // server (LibraryMirrorService.PushTagEditsAsync), written into its file,
    // and comes back to every device from there. Track Info used to accept an
    // edit to a song with no file and silently drop it, and to let a guest
    // retitle a downloaded copy that the next sync then put back.
    public bool CanEditTagsOf(Track track) =>
        SyncRolePolicy.MayEditSong(
            track, _appSettings.PairedServerFingerprint,
            _reachability?.PairedServerDevice?.WeAreAdmin ?? _appSettings.PairedServerGrantsAdmin);

    // The pairing as last heard, for Settings to say which Music.app imports
    // this device may run (SyncRolePolicy.MayImportFromMusicApp).
    public bool AdministersPairedServer => _appSettings.PairedServerGrantsAdmin;
    public bool PairedServerImportsMusicAppPlays => _appSettings.PairedServerImportsMusicAppPlays;
    public bool MayImportFromMusicApp => SyncRolePolicy.MayImportFromMusicApp(_appSettings);
    public bool MayImportPlayCountsFromMusicApp => SyncRolePolicy.MayImportPlayCountsFromMusicApp(_appSettings);
    public bool MayAddSongsFromMusicApp => SyncRolePolicy.MayAddSongsFromMusicApp(_appSettings);

    // Whether this administrator's Mac takes the songs in its Music.app
    // library in, and sends the server the ones it lacks - see
    // AppSettings.AddSongsFromMusicApp. Persist-immediately, like the two
    // switches below, and the folder is scanned (or let go of) at once.
    public bool AddSongsFromMusicApp
    {
        get => _appSettings.AddSongsFromMusicApp;
        set
        {
            if (_appSettings.AddSongsFromMusicApp == value)
                return;
            _logger.LogInformation("AddSongsFromMusicApp changed {Old} -> {New}", _appSettings.AddSongsFromMusicApp, value);
            _appSettings.AddSongsFromMusicApp = value;
            OnPropertyChanged();
            SaveSettings();
            FollowScanFolders();
        }
    }

    public void ScheduleContentSync() => Sync.ScheduleContentSync();

    public void DiscardNewPlaylist(SidebarItem row) => Playlists.DiscardNew(row);

    public ICommand? OpenAppDataLocationCommand  { get; private set; }
    public ICommand? SortByColumnCommand         { get; private set; }
    public ICommand? OpenSettingsCommand         { get; private set; }
    public ICommand? OpenColumnSelectorCommand   { get; private set; }
    public ICommand? TogglePlaybackControlsPlacementCommand { get; private set; }
    public ICommand? OpenLogWindowCommand        { get; private set; }
    public ICommand? OpenEqualizerWindowCommand  { get; private set; }
    public ICommand? NewPlaylistCommand          { get; private set; }
    public ICommand? NewSmartPlaylistCommand     { get; private set; }
    public ICommand? RenamePlaylistCommand       { get; private set; }
    public ICommand? DeletePlaylistCommand       { get; private set; }
    public ICommand? ToggleAlbumExpandedCommand  { get; private set; }

    // Backing the "Controls" menu (MainWindow.axaml) - PlaylistControls' own
    // transport buttons call these same three operations directly on
    // _playlistControlViewModel (or, for play/pause, PlayOrPauseFromCurrentView
    // itself) rather than through an ICommand at all, since a plain UserControl
    // doesn't need one; a NativeMenuItem does, and MainWindow's DataContext is
    // this ViewModel, not PlaylistControlViewModel, so these just forward.
    public ICommand? PlayOrPauseCommand          { get; private set; }
    public ICommand? PlayViewCommand             { get; private set; }
    public ICommand? ShuffleViewCommand          { get; private set; }
    public ICommand? NextTrackCommand            { get; private set; }
    public ICommand? PreviousTrackCommand        { get; private set; }
    public ICommand? ToggleRepeatCommand         { get; private set; }
    public ICommand? ToggleShuffleCommand        { get; private set; }

    // Concrete-typed twins of RenamePlaylistCommand/DeletePlaylistCommand, kept
    // alongside the public ICommand? properties above (same pattern as the rest
    // of this class) purely so OnSidebarSelectionChanged can re-query CanExecute
    // - a plain ICommand reference cannot call NotifyCanExecuteChanged itself.
    private RelayCommand?      _renamePlaylistCommand;
    private AsyncRelayCommand? _deletePlaylistCommand;

    public event EventHandler? ColumnSelectorRequested;
    public event EventHandler? LogWindowRequested;
    public event EventHandler? EqualizerWindowRequested;
    public event EventHandler<Track>? NavigateToTrackRequested;
    public event EventHandler<PlaylistConflictEventArgs>? PlaylistConflictRequested;

    // The view is asked to put the rule editor on screen; nothing here knows
    // what a window is. IsNew tells it that cancelling should also undo the
    // playlist that was created to hold the rules - see
    // SmartPlaylistEditorViewModel.Cancel.
    public event EventHandler<SmartPlaylistEditorEventArgs>? SmartPlaylistEditorRequested;

    // Forwards PairedServerReachability.Changed - see the constructor's own
    // subscription to it. Lets MobileMainViewModel (Search.SongResults, a row
    // list that doesn't live on Rows) react without needing its own direct
    // reference to the reachability service.
    public event EventHandler? ReachabilityChanged;

    // Raised by the "Playlist > Rename Playlist" main-menu command - unlike
    // deleting, renaming needs the sidebar's own inline-rename textbox (see
    // MainView.axaml.cs's BeginRename), which is a View concern this ViewModel
    // cannot reach directly.
    public event EventHandler? RenamePlaylistRequested;

    // See DeletePlaylistConfirmationEventArgs above.
    public event EventHandler<DeletePlaylistConfirmationEventArgs>? DeletePlaylistConfirmationRequested;

    // See DuplicateTracksConfirmationEventArgs.
    public event EventHandler<DuplicateTracksConfirmationEventArgs>? DuplicateTracksConfirmationRequested;

    public Library Library { get; private set; }

    public IReadOnlyList<string> LibraryPaths => _appSettings.LibraryPaths;

    // The folders this device scans that are not among its library folders:
    // Flower chose them - the paired server's folder, Music.app's music - and
    // Settings shows them without letting them be removed.
    public IReadOnlyList<string> FlowersOwnFolders
    {
        get
        {
            var chosen = PathRules.For(_appSettings.LibraryPaths).RootComparer;
            return [.. DeviceLibraryFolders.ScanPaths(_appSettings).Where(p => !_appSettings.LibraryPaths.Contains(p, chosen))];
        }
    }

    // What this device calls itself to peers - see PeerSyncCoordinator.DeviceAlias.
    public string DeviceAlias
    {
        get => Sync.DeviceAlias;
        set => Sync.DeviceAlias = value;
    }

    // Whether to import per-track play counts from iTunes/Music.app on every
    // launch - see ITunesPlayCountImporter. Persisted immediately on change,
    // like SortArtistAlbumsByYear below. The import it asks for is
    // LocalSettingsBackend's to start.
    public bool SyncPlayCountFromITunes
    {
        get => _appSettings.SyncPlayCountFromITunes;
        set
        {
                if (_appSettings.SyncPlayCountFromITunes == value)
                return;
            // Logged because of a user report of this flag silently flipping
            // off without the checkbox ("Settings > Library" is its only UI)
            // being touched, which turned up nothing conclusive in the code -
            // a timestamped trail if it happens again. This used to append
            // Environment.StackTrace to catch a programmatic caller; that never
            // caught anything and put a full stack trace in the log on every
            // toggle, so it is gone. The setter is the only writer, so the
            // timestamp and the old/new pair are the part that carries the
            // information.
            _logger.LogInformation("SyncPlayCountFromITunes changed {Old} -> {New}", _appSettings.SyncPlayCountFromITunes, value);
            _appSettings.SyncPlayCountFromITunes = value;
            SaveSettings();
        }
    }

    // Whether to import per-track "Date Added" from iTunes/Music.app on every
    // launch - see ITunesDateAddedImporter. Same persist-immediately-but-
    // OK-gated-sync pattern as SyncPlayCountFromITunes above.
    public bool SyncDateAddedFromITunes
    {
        get => _appSettings.SyncDateAddedFromITunes;
        set
        {
                if (_appSettings.SyncDateAddedFromITunes == value)
                return;
            // See SyncPlayCountFromITunes's own comment on this same logging.
            _logger.LogInformation("SyncDateAddedFromITunes changed {Old} -> {New}", _appSettings.SyncDateAddedFromITunes, value);
            _appSettings.SyncDateAddedFromITunes = value;
            SaveSettings();
        }
    }

    // Whether this device pushes its recent log lines to its paired server
    // after each library sync - on by default, so a listener who cannot be
    // asked to read a log file still leaves one where the owner can find it.
    // See AppSettings.ShareLogsWithPairedServer for what the payload carries.
    // Persist-immediately, same as the two above.
    public bool ShareLogsWithPairedServer
    {
        get => _appSettings.ShareLogsWithPairedServer;
        set
        {
            if (_appSettings.ShareLogsWithPairedServer == value)
                return;
            _appSettings.ShareLogsWithPairedServer = value;
            OnPropertyChanged();
            SaveSettings();
        }
    }

    // Whether this device tells its server what it is playing
    // (AppSettings.ShareNowPlaying). Turning it off takes back what the server
    // was last told.
    public bool ShareNowPlaying
    {
        get => _appSettings.ShareNowPlaying;
        set
        {
            if (_appSettings.ShareNowPlaying == value)
                return;
            _appSettings.ShareNowPlaying = value;
            OnPropertyChanged();
            SaveSettings();
        }
    }

    // Whether this device sends its crashes, anonymised, to Flower's
    // developer (AppSettings.SendCrashReports). Live: CrashReporting reads the
    // switch on every event, so off means nothing more leaves from now on.
    public bool SendCrashReports
    {
        get => _appSettings.SendCrashReports;
        set
        {
            if (_appSettings.SendCrashReports == value)
                return;
            _appSettings.SendCrashReports = value;
            CrashReporting.Enabled = value;
            OnPropertyChanged();
            if (!value)
                CrashReportingNotice?.Close();
            SaveSettings();
        }
    }

    // Endless Play on this device (AppSettings.EndlessPlay): a queue that runs
    // out goes on with songs like the last few, asked of the server - which
    // has to offer it too (EndlessPlayOffered). Persist-immediately, same as
    // above; PlaylistControlViewModel reads it as each queue nears its end.
    public bool EndlessPlay
    {
        get => _appSettings.EndlessPlay;
        set
        {
            if (_appSettings.EndlessPlay == value)
                return;
            _appSettings.EndlessPlay = value;
            OnPropertyChanged();
            SaveSettings();
        }
    }

    // Vibe Playlists on this device (AppSettings.UseVibePlaylists): off, it no
    // longer offers to make one, whatever its server can do, and the ones it
    // has are hidden from its lists (IPlaylistManagementHost.
    // HidesVibePlaylists) - kept, and shown again when it is turned back on.
    // Persist-immediately, same as above.
    public bool UseVibePlaylists
    {
        get => _appSettings.UseVibePlaylists;
        set
        {
            if (_appSettings.UseVibePlaylists == value)
                return;
            _appSettings.UseVibePlaylists = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanMakeVibePlaylists));
            Playlists.RefreshSidebarItems();
            SaveSettings();
        }
    }

    // Whether this head's server offers Endless Play, null where there is no
    // server or it hasn't said. Set by the app, beside VibePlaylistsState.
    public Func<bool?> EndlessPlayOffered { get; set; } = () => null;

    // For the switch, which greys while the server doesn't offer it.
    public bool CanEditEndlessPlay => EndlessPlayOffered() == true;

    // Whether this device uploads its own songs to its paired server over a
    // connection that is not the server's local network - off by default. See
    // AppSettings.UploadWhenAwayFromHome. Persist-immediately, same as above.
    public bool UploadWhenAwayFromHome
    {
        get => _appSettings.UploadWhenAwayFromHome;
        set
        {
            if (_appSettings.UploadWhenAwayFromHome == value)
                return;
            _appSettings.UploadWhenAwayFromHome = value;
            OnPropertyChanged();
            SaveSettings();

            // Turning it on is a reason to go and look: the songs that were
            // waiting for home can go now.
            if (value)
                ScheduleContentSync();
        }
    }

    public string? PairedServerFingerprint => Sync.PairedServerFingerprint;
    public string? PairedServerAlias       => Sync.PairedServerAlias;

    // Shown on the paired server's own detail page so it can be compared
    // against what that server displays about itself - see
    // PeerSyncCoordinator.PairedServerPinnedFingerprint for why it is the
    // pinned value and not the announced one. Only meaningful for the server
    // this device is paired with, so it is blank on every other row.
    public string? SelectedDevicePinnedFingerprint =>
        IsSelectedDevicePaired ? Sync.PairedServerPinnedFingerprint : null;

    public bool HasSelectedDevicePinnedFingerprint => !string.IsNullOrEmpty(SelectedDevicePinnedFingerprint);

    public IEnumerable<DiscoveredDevice> AvailableServers => Sync.AvailableServers;

    // Whether that list has anything in it, so mobile's Settings sheet can say
    // "none found yet" instead of leaving an empty gap under a heading - a
    // phone that has never paired has no other clue about whether discovery is
    // working at all.
    public bool HasAvailableServers => AvailableServers.Any();

    public void PairWithServer(DiscoveredDevice device, string pairingCode) =>
        Sync.PairWithServer(device, pairingCode);

    public void UnpairServer() => Sync.UnpairServer();

    // What unpairing costs, said the same way by all three places that ask
    // before doing it: the server's detail page, Settings' Devices tab, and
    // the phone's Settings sheet. What it says is PeerSyncCoordinator.
    // UnpairServer's behaviour: a downloaded file is this device's own and
    // stays, a placeholder was only ever a promise the server would stream it
    // and goes (see Library.RemoveTracksFromOrigin).
    public static string UnpairConsequences(string alias) =>
        $"Songs you downloaded from \"{alias}\" stay in your library. The rest of its songs will be removed from this device, since nothing can play them once it stops being paired. "
        + "To get them back, pair again with a new code from the server.";

    public bool IsPairedServerReachable => Sync.IsPairedServerReachable;

    // The two above as one bindable value, for the views that hand "what
    // counts as playable right now" down to rows they build themselves - see
    // AlbumGridView.Availability, which pushes it into an expanded album's
    // track rows. Everything else in the app gets availability already
    // computed onto its rows/tiles (TrackAvailability.Apply) and has no need
    // of this.
    public TrackAvailabilityContext Availability => new(StreamingServerFingerprint, IsStreamingServerReachable);

    // The server a streamed track plays from, and whether it can right now -
    // what every row's and tile's dimming is worked out against. The paired
    // server everywhere but a browser tab, which pairs with nothing through
    // PeerSyncCoordinator and so has no paired server or reachability at all:
    // its server is the origin it was loaded from, and asked through those
    // two instead, every track in it read as a placeholder with nobody to
    // stream it and the whole library came up greyed out. Counted as
    // reachable for as long as the tab is open - a tab whose origin has gone
    // cannot do anything else either, and has no second address to wait on.
    private string? StreamingServerFingerprint => BrowserOriginFingerprint ?? PairedServerFingerprint;
    private bool IsStreamingServerReachable => BrowserOriginFingerprint != null || IsPairedServerReachable;

    string? ILibraryBrowseHost.PairedServerFingerprint => StreamingServerFingerprint;
    bool ILibraryBrowseHost.IsPairedServerReachable => IsStreamingServerReachable;

    // Gates mobile SettingsView's "Server not reachable" line - separate
    // from IsPairedServerReachable's own negation so it only shows once
    // actually paired with something; "not paired with a server at all" is
    // a different, non-error state that already has its own message there.
    public bool ShowPairedServerUnreachableWarning =>
        !string.IsNullOrEmpty(PairedServerFingerprint) && !IsPairedServerReachable;

    // See PeerSyncCoordinator.PairedServerRouteDescription - null while the
    // server is reached the ordinary way, on the local network.
    public string? PairedServerRouteDescription => Sync.PairedServerRouteDescription;

    // Servers reached by an address the user typed rather than by discovery -
    // see PeerSyncCoordinator.AddManualServerAsync.
    public IEnumerable<string> ManualServerAddresses => Sync.ManualServerAddresses;

    public Task<ManualServerResult> AddManualServerAsync(string address) => Sync.AddManualServerAsync(address);

    // Why a pairing link opened from outside the app (PairingLinkInbox) cannot
    // be acted on as it stands, or null when it can. Switching servers is an
    // explicit unpair first, never a link's side effect - the same rule the
    // Pair button keeps (PairActionHint) - and a link for the server already
    // paired with has nothing left to do.
    public string? PairingLinkRefusal(PairingInvite invite)
    {
        if (string.IsNullOrEmpty(PairedServerFingerprint))
            return null;

        var alias = PairedServerAlias ?? "a server";
        return string.Equals(PairedServerFingerprint, invite.Fingerprint, StringComparison.OrdinalIgnoreCase)
            ? $"This device is already paired with {alias}."
            : $"This device is paired with {alias}. To use this link, unpair from {alias} first, then open the link again.";
    }

    // The server's own page in the sidebar, with the link in its code box:
    // where a pairing started from a link reports how it went, since a
    // refused code is said next to that box (PairingCodeError). False when the
    // row is not listed yet; the pairing itself does not depend on it.
    public bool ShowServerPage(string fingerprint, string pairingCode)
    {
        if (_sidebarItems.FirstOrDefault(i => string.Equals(i.Device?.Fingerprint, fingerprint, StringComparison.OrdinalIgnoreCase)) is not { } row)
            return false;

        SelectedSidebarItem = row;
        PairingCode = pairingCode;
        return true;
    }

    public void RemoveManualServer(string address) => Sync.RemoveManualServer(address);

    public bool CanForceSync => Sync.CanForceSync;

    public string? LastForceSyncResult => Sync.LastForceSyncResult;

    public string? UnwrittenWarning => Sync.UnwrittenWarning;

    // The phone shows UnwrittenWarning on its server card; desktop puts it
    // in the banner the browser uses for the same news from the server's side
    // (ServerLibraryWriteWarning). Only when the text itself changes, so a
    // dismissed banner stays dismissed until the count does, and a browser
    // tab - which never has any - keeps the server's warning it was given.
    private string? _lastUnwrittenWarning;

    private void OnUnwrittenChanged()
    {
        var warning = UnwrittenWarning;
        if (warning == _lastUnwrittenWarning)
            return;

        _lastUnwrittenWarning = warning;
        OnPropertyChanged(nameof(UnwrittenWarning));
        ServerLibraryWriteWarning = warning;
    }

    // When the paired server last successfully synced - see
    // PeerSyncCoordinator.LastSyncedAt.
    public DateTimeOffset? LastSyncedAt => Sync.LastSyncedAt;

    // Plain English rather than a timestamp: the question this answers is "is
    // what I'm looking at current?", and "8 min ago" answers it without the
    // reader subtracting anything. Falls back to a date once it is old enough
    // that the exact gap has stopped mattering. Null before a pairing's first
    // successful sync - which is exactly while the screen is still saying
    // "Waiting for server...". Shown on both settings screens (desktop's
    // ServerPickerView row, mobile's SettingsView).
    public string? LastSyncedDisplay
    {
        get
        {
            if (LastSyncedAt is not { } at)
                return null;

            return $"Synced {SpokenTime.Ago(at, DateTimeOffset.Now)}";
        }
    }

    public void ForceSyncNow() => Sync.ForceSyncNow();

    // Settings' Appearance picker (Follow System / Light / Dark) - see
    // Flower.Services.AppTheme for how this becomes an actual Avalonia
    // ThemeVariant. Same apply-immediately, persist-immediately pattern as
    // SyncPlayCountFromITunes above.
    public AppThemePreference ThemePreference
    {
        get => _appSettings.ThemePreference;
        set
        {
                if (_appSettings.ThemePreference == value)
                return;
            _appSettings.ThemePreference = value;
            SaveSettings();
            OnPropertyChanged();
            AppTheme.Apply(value);
        }
    }

    // Settings' Playback Controls picker and View > Playback Controls at
    // Bottom - see Flower.Persistence.PlaybackControlsPlacement. MainView
    // binds PlaybackControlsAtBottom to move its player bar to the window's
    // foot; the menu item binds it as its check.
    public PlaybackControlsPlacement PlaybackControlsPlacement
    {
        get => _appSettings.PlaybackControlsPlacement;
        set
        {
            if (_appSettings.PlaybackControlsPlacement == value)
                return;
            _appSettings.PlaybackControlsPlacement = value;
            SaveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(PlaybackControlsAtBottom));
        }
    }

    // Settings' Tint open albums - see AppSettings.TintOpenAlbums.
    public bool TintOpenAlbums
    {
        get => _appSettings.TintOpenAlbums;
        set
        {
            if (_appSettings.TintOpenAlbums == value)
                return;
            _appSettings.TintOpenAlbums = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    // Home's three settings - see AppSettings.HomeContinuePlayingLimit. Set
    // from Settings on either head; applied to the shelves at once, and saved.
    public int HomeContinuePlayingLimit
    {
        get => _appSettings.HomeContinuePlayingLimit;
        set => SetHomeSetting(value, v => _appSettings.HomeContinuePlayingLimit = v, v => Home.ContinuePlayingLimit = v,
            () => Home.ContinuePlayingLimit);
    }

    public int HomeRecentlyPlayedLimit
    {
        get => _appSettings.HomeRecentlyPlayedLimit;
        set => SetHomeSetting(value, v => _appSettings.HomeRecentlyPlayedLimit = v, v => Home.RecentlyPlayedLimit = v,
            () => Home.RecentlyPlayedLimit);
    }

    public int HomeRecentlyAddedMonths
    {
        get => _appSettings.HomeRecentlyAddedMonths;
        set => SetHomeSetting(value, v => _appSettings.HomeRecentlyAddedMonths = v, v => Home.RecentlyAddedMonths = v,
            () => Home.RecentlyAddedMonths);
    }

    // The shelves as Settings lists them on either head, in Home's order,
    // each with its amount - dragged by a handle to move one (MoveHomeShelf).
    public ObservableCollection<HomeShelfSettingRow> HomeShelfSettings { get; } = new();

    public void MoveHomeShelf(HomeShelf shelf, int index)
    {
        var order = HomeShelfOrder.Move(Home.ShelfOrder, shelf, index);
        if (order.SequenceEqual(Home.ShelfOrder))
            return;

        Home.ShelfOrder = order;
        _appSettings.HomeShelfOrder = order.Select(s => s.ToString()).ToList();
        SaveSettings();

        var from = HomeShelfSettings.ToList().FindIndex(row => row.Shelf == shelf);
        HomeShelfSettings.Move(from, order.ToList().IndexOf(shelf));
    }

    // Home clamps; what it kept is what gets saved, so a value typed past the
    // ceiling is stored as the ceiling rather than as what was typed.
    private void SetHomeSetting(int value, Action<int> store, Action<int> apply, Func<int> applied,
        [System.Runtime.CompilerServices.CallerMemberName] string? property = null)
    {
        apply(value);
        store(applied());
        SaveSettings();
        OnPropertyChanged(property);
    }

    // The desktop's page filter, on Home, narrows the shelves. Only while Home
    // is the page: the phone shares this view model, and sets Home's filter
    // from its own pull-down box instead (MobileMainViewModel.ApplyScreenFilter),
    // which a word typed into a track list's filter must not overwrite.
    private void SyncHomeFilter()
    {
        if (IsShowingHome)
            Home.Filter = FilterText;
    }

    public bool PlaybackControlsAtBottom => PlaybackControlsPlacement == PlaybackControlsPlacement.Bottom;

    // Both delegate to ITunesImportCoordinator, which owns the cooldown and
    // the apply/notify/save sequence - kept here as forwarders because
    // App.axaml.cs's startup rescan and LocalSettingsBackend both reach them through
    // this ViewModel.
    public Task SyncITunesPlayCountAsync() => ITunesImport.SyncPlayCountAsync();
    public Task SyncITunesDateAddedAsync() => ITunesImport.SyncDateAddedAsync();

    // ── Child ViewModels the player bar binds to ──────────────────────────────

    // Exposed so MainView.axaml can hand each control its DataContext
    // declaratively ({Binding PlaybackControls} and friends) instead of the
    // control reaching into Ioc.Default for its own ViewModel from its
    // constructor - see docs/ARCHITECTURE-REVIEW.md Tier 2.3. Same forwarding
    // face 4.2 gave the collaborators split out of this class: the container
    // is consulted once, here, and everything below flows down the visual tree.
    public PlaylistControlViewModel PlaybackControls => _playlistControlViewModel;
    public VolumeControlViewModel Volume { get; }
    public OutputDeviceControlViewModel OutputDevice { get; }
    public CurrentlyPlayingControlViewModel NowPlaying { get; }

    // The two non-modal windows MainView opens on command (Log, Equalizer) and
    // the sidebar rename service it drives from a TextBox teardown. Same
    // reasoning as the three above: MainView is instantiated by XAML and has no
    // constructor to inject through, so what it needs arrives through the one
    // object it is already given - its DataContext.
    // The tag-edit views (TrackInfoWindow, mobile's TrackInfoView) persist
    // through this after writing tags back to disk. Exposed for the same
    // reason as the rest of this block - they are windows and screens with no
    // constructor the container reaches.

    public LogViewModel? Log { get; }
    public EqualizerViewModel Equalizer { get; }
    public SidebarRenameService Rename { get; }

    // Settings, Library (ServerPickerView) used to resolve these out of
    // Ioc.Default in its own field initializers. They arrive the same way as
    // everything above now - through the one object the view is handed - which
    // is what lets a test build that view against fakes. The nullable one is
    // the discovery stack, which does not exist on WASM at all; the views that
    // read it are only ever constructed on a platform that has it.
    public DeviceNicknameStore DeviceNicknames { get; }
    public NetworkDiscoveryService? NetworkDiscovery { get; }

    // ── Selection ─────────────────────────────────────────────────────────────

    public Track? SelectedTrack
    {
        get => _playlistControlViewModel.SelectedTrack;
        set => _playlistControlViewModel.SelectedTrack = value;
    }

    public Track? CurrentlyPlayingTrack => _playlistControlViewModel.CurrentlyPlayingTrack;

    // Backing the Controls menu's checkable Repeat/Shuffle items (MainWindow.axaml)
    // - same read-only passthrough + PropertyChanged-forwarding pattern
    // CurrentlyPlayingControlViewModel already uses for its own repeat/shuffle
    // icon buttons, so the menu's checkmarks and those icons never disagree
    // regardless of which one was used to toggle it.
    public bool IsRepeatEnabled => _playlistControlViewModel.IsRepeatEnabled;
    public bool IsShuffleEnabled => _playlistControlViewModel.IsShuffleEnabled;

    // Every settings-backed property below persists immediately on change
    // rather than waiting for an OK button - this is the one place that write
    // happens, replacing the nine hand-repeated
    // "lazily create, mutate, fire-and-forget SaveAsync" triplets this class
    // used to carry (ARCHITECTURE-REVIEW Tier 4.2). The store is null only for
    // the design-time constructor, which has nothing to persist.
    private void SaveSettings() => _ = (_appSettingsStore?.SaveAsync(_appSettings) ?? Task.CompletedTask);

    // ── Recent searches ───────────────────────────────────────────────

    // How many are kept. More than the dropdown under the search box shows
    // at once, so narrowing it by typing still has older ones to find.
    public const int MaxRecentSearches = RecentSearchHistory.MaxCount;

    public IReadOnlyList<string> RecentSearches => _appSettings.RecentSearches;

    // Moves a query to the front, adding it if it is new. Matched ignoring
    // case, so "Radiohead" and "radiohead" are one entry, spelled the latest way.
    public void RememberSearch(string? query)
    {
        if (!RecentSearchHistory.Remember(_appSettings.RecentSearches, query))
            return;
        SaveSettings();
        OnPropertyChanged(nameof(RecentSearches));
    }

    public void ClearRecentSearches()
    {
        if (_appSettings.RecentSearches.Count == 0)
            return;
        _appSettings.RecentSearches.Clear();
        SaveSettings();
        OnPropertyChanged(nameof(RecentSearches));
    }

    // ── Library browsing ──────────────────────────────────────────────

    // Rows, the search filter, the three sort states, the tile grids and the
    // Artists sub-list all live in LibraryBrowserViewModel; the members below
    // forward onto it because MainView.axaml, MusicListView and
    // MobileMainViewModel all bind through this ViewModel.
    public LibraryBrowserViewModel Browser { get; } = null!;

    // The Home screen's shelves - Continue Playing, Recently Played, Recently
    // Added. Shared with the phone, whose Home tab binds the same instance.
    public HomeViewModel Home { get; } = null!;

    // What is playing and what plays after it, as rows - the desktop's Queue
    // sidebar row and the phone's Queue tab draw the same instance.
    public QueueViewModel Queue { get; } = null!;

    public ObservableCollection<TrackRowViewModel> Rows => Browser.Rows;
    public IReadOnlyList<Track> DisplayedTracks         => Browser.DisplayedTracks;

    public string? FilterText
    {
        get => Browser.FilterText;
        set => Browser.FilterText = value;
    }

    // The Artists column's box, over the names alone - see
    // LibraryBrowserViewModel.ArtistFilterText.
    public string? ArtistFilterText
    {
        get => Browser.ArtistFilterText;
        set => Browser.ArtistFilterText = value;
    }

    public string SortColumn   => Browser.SortColumn;
    public bool   SortAscending => Browser.SortAscending;

    public bool SortArtistAlbumsByYear
    {
        get => Browser.SortArtistAlbumsByYear;
        set => Browser.SortArtistAlbumsByYear = value;
    }

    public ObservableCollection<AlbumTileViewModel> AlbumGridTiles         => Browser.AlbumGridTiles;

    public AlbumTileKey? ExpandedAlbumKey                 => Browser.ExpandedAlbumKey;
    public string? ExpandedAlbumName                     => Browser.ExpandedAlbumName;
    public string? ExpandedAlbumGroupKey                 => Browser.ExpandedAlbumGroupKey;
    public ObservableCollection<Track> ExpandedAlbumTracks => Browser.ExpandedAlbumTracks;

    public ObservableCollection<string> SubListItems => Browser.SubListItems;

    // What the desktop Artists column lists: SubListItems narrowed by the
    // filter - see LibraryBrowserViewModel.VisibleSubListItems.
    public ObservableCollection<string> VisibleSubListItems => Browser.VisibleSubListItems;

    public IReadOnlyCollection<string> SelectedSubItems => Browser.SelectedSubItems;

    public string? SelectedSubItem
    {
        get => Browser.SelectedSubItem;
        set => Browser.SelectedSubItem = value;
    }

    public void SetSelectedSubItems(IReadOnlyList<string> items) => Browser.SetSelectedSubItems(items);
    public void MoveToAlbum(AlbumTileViewModel tile) => Browser.MoveToAlbum(tile);

    public string CurrentViewKey => Browser.CurrentViewKey;

    public IEnumerable<Track> GetTracksForSubListItems(IEnumerable<string> items) =>
        Browser.GetTracksForSubListItems(items);

    public Task<bool> RebuildRowsImmediatelyAsync(bool includeGridTiles = true) =>
        Browser.RebuildRowsImmediatelyAsync(includeGridTiles);

    private void ScheduleFilter() => Browser.ScheduleFilter();

    // ── ILibraryBrowseHost ────────────────────────────────────────────────

    SidebarItemKind? ILibraryBrowseHost.CurrentKind => _selectedSidebarItem?.Kind;
    Playlist? ILibraryBrowseHost.CurrentPlaylist    => _selectedSidebarItem?.Playlist;
    Guid? ILibraryBrowseHost.CurrentlyPlayingEntryId => _playlistControlViewModel.CurrentlyPlayingEntryId;

    void ILibraryBrowseHost.PersistSort(string column, bool ascending)
    {
        _appSettings.SortColumn    = column;
        _appSettings.SortAscending = ascending;
        SaveSettings();
    }

    void ILibraryBrowseHost.PersistSortArtistAlbumsByYear(bool value)
    {
        _appSettings.SortArtistAlbumsByYear = value;
        SaveSettings();
    }

    // ── Page header (desktop) ─────────────────────────────────────────────

    // The desktop Artists page, for the one artist picked - see
    // ArtistPageViewModel.
    public ArtistPageViewModel ArtistPage { get; } = new();

    private void RefreshArtistPage(bool force = false) =>
        ArtistPage.Show(
            _selectedSidebarItem?.Kind == SidebarItemKind.Artists && SelectedSubItems.Count == 1
                ? SelectedSubItems.First()
                : null,
            Library.Tracks, FilterText, Availability, CurrentlyPlayingTrack?.Id, SortOf(BrowseSortScreen.ArtistAlbums),
            Browser.ArtistIcons, force);

    // The band above a list on desktop: the page's name in the display serif,
    // how much is in it, and the filter box. Over every list and over Home -
    // not over a server's page, which is about the server, nor over Artists,
    // whose column of names heads itself and whose artist has a header of
    // their own.
    public bool ShowsPageHeader => _selectedSidebarItem?.Kind is
        SidebarItemKind.Home or SidebarItemKind.Queue or SidebarItemKind.Songs or SidebarItemKind.Albums
        or SidebarItemKind.History or SidebarItemKind.Playlist or SidebarItemKind.Duplicates;

    // Home's name stands alone; its shelves say what they hold.
    public bool ShowsPageSubtitle => !IsShowingHome;

    // Play and Shuffle in the header, over the pages that are a list of songs.
    public bool ShowsPagePlay => _selectedSidebarItem?.Kind is
        SidebarItemKind.Songs or SidebarItemKind.History or SidebarItemKind.Playlist;

    // Not over the queue, as on the phone: it is in the order it plays in,
    // and a filtered one would hide what is next.
    public bool ShowsPageFilter => !IsShowingQueue;

    // The Sort button beside it, over the two pages whose order is a choice
    // (BrowseSort): the Albums grid, and the Artists page - its column of
    // names and the picked artist's albums. Songs sorts by its column headers.
    public bool ShowsSortButton => IsShowingAlbumGrid || IsShowingArtistPage;

    public string? PageTitle => _selectedSidebarItem?.Name;

    // What the page holds once filtered: albums over the grid, songs
    // anywhere else. Not over Home (ShowsPageSubtitle) or Artists, whose
    // column of names counts them itself.
    public string PageSubtitle => _selectedSidebarItem?.Kind switch
    {
        SidebarItemKind.Albums => CountOf(AlbumGridTiles.Count, "album"),
        // How long the queue is, and - when what plays next is not simply the
        // next row down - why not.
        SidebarItemKind.Queue => Queue.Caption is { } caption
            ? $"{CountOf(Queue.UpcomingCount, "song")} · {caption}"
            : CountOf(Queue.UpcomingCount, "song"),
        _ => UnavailableSongsIn(_selectedSidebarItem?.Playlist) is { } unavailable
            ? $"{CountOf(DisplayedTracks.Count, "song")} · {unavailable}"
            : CountOf(DisplayedTracks.Count, "song"),
    };

    // What a playlist's page says about the rows this device cannot play.
    // Nothing on a paired device whose catalog has not arrived, when every row
    // is waiting for it and the words would only alarm for a moment.
    public string? UnavailableSongsIn(Playlist? playlist)
    {
        if (playlist is not { IsOrdinary: true, UnavailableCount: > 0 })
            return null;

        var server = PairedServerFingerprint;
        return string.IsNullOrEmpty(server) || Library.Tracks.Any(t => t.OriginDeviceFingerprint == server)
            ? PlaylistSummaryText.Unavailable(playlist.UnavailableCount)
            : null;
    }

    private static string CountOf(int count, string noun) =>
        count == 1 ? $"1 {noun}" : $"{count:N0} {noun}s";

    // The order an album or artist screen is in - picked from a phone
    // screen's header menu or the desktop's Sort button (BrowseSort). Read
    // through to settings every time rather than cached: it is asked on a
    // rebuild and on a menu opening, neither of which is a hot path.
    public (BrowseSortOrder Order, bool Ascending) SortOf(BrowseSortScreen screen) =>
        BrowseSort.Parse(_appSettings.ScreenSorts.GetValueOrDefault(screen.ToString()), screen);

    // Picks an order for a screen - picked again, it turns round - and puts
    // the desktop's own screens in it. The phone rebuilds its own.
    public void ChooseSort(BrowseSortScreen screen, BrowseSortOrder order)
    {
        var (picked, ascending) = BrowseSort.Pick(SortOf(screen), order);
        _appSettings.ScreenSorts[screen.ToString()] = BrowseSort.Format(picked, ascending);
        SaveSettings();

        switch (screen)
        {
            case BrowseSortScreen.Albums:
                Browser.ResortAlbumGrid();
                OnPropertyChanged(nameof(AlbumGridIsAlphabetical));
                OnPropertyChanged(nameof(AlbumGridRunsZToA));
                break;
            case BrowseSortScreen.Artists:
                Browser.ResortArtists();
                OnPropertyChanged(nameof(ArtistsAreAlphabetical));
                OnPropertyChanged(nameof(ArtistsRunZToA));
                break;
            case BrowseSortScreen.ArtistAlbums:
                RefreshArtistPage(force: true);
                break;
        }
    }

    // Whether the album grid and the artists are sorted on something with a
    // letter, and so whether their index bar can be letters (ScrollIndexBar.
    // ShowsLetters) - on both heads. Any other order - a year, a date, a
    // count - has no letter to jump to, and the bar is dots, a scrubber over
    // the whole scroll. The ZToA pair turns the bar round with a reversed
    // sort (ScrollIndexBar.LettersDescending).
    public bool AlbumGridIsAlphabetical =>
        SortOf(BrowseSortScreen.Albums).Order is BrowseSortOrder.Name or BrowseSortOrder.Artist;

    public bool AlbumGridRunsZToA => AlbumGridIsAlphabetical && !SortOf(BrowseSortScreen.Albums).Ascending;

    public bool ArtistsAreAlphabetical =>
        SortOf(BrowseSortScreen.Artists).Order == BrowseSortOrder.Name;

    public bool ArtistsRunZToA => ArtistsAreAlphabetical && !SortOf(BrowseSortScreen.Artists).Ascending;

    // What an album on the grid is filed under on the bar: its artist when the
    // grid is sorted by artist, its own name otherwise.
    public string? AlbumGridLetterText(AlbumTileViewModel tile) =>
        SortOf(BrowseSortScreen.Albums).Order == BrowseSortOrder.Artist ? tile.Artist : tile.Name;

    (BrowseSortOrder Order, bool Ascending) ILibraryBrowseHost.SortOf(BrowseSortScreen screen) => SortOf(screen);

    // The tabs a phone's bar shows, in order - null when never chosen. See
    // MobileMainViewModel's "Tab bar".
    public IReadOnlyList<string>? MobileTabsSetting => _appSettings.MobileTabs;

    public void PersistMobileTabs(IEnumerable<string> tabs)
    {
        _appSettings.MobileTabs = tabs.ToList();
        SaveSettings();
    }

    public bool MobileTabLabelsSetting => _appSettings.MobileTabLabels;

    public void PersistMobileTabLabels(bool value)
    {
        _appSettings.MobileTabLabels = value;
        SaveSettings();
    }

    public bool MobileAlbumButtonsSetting => _appSettings.MobileAlbumButtons;

    public void PersistMobileAlbumButtons(bool value)
    {
        _appSettings.MobileAlbumButtons = value;
        SaveSettings();
    }

    // ── Busy state ────────────────────────────────────────────────────

    // The counter itself lives in BusyState, shared with the collaborators
    // split out of this class (see ITunesImportCoordinator) so they can raise
    // the same one status-bar spinner without a back-reference here; these two
    // are the bindable face of it (MainView.axaml).
    private readonly BusyState _busy;

    // Owns the iTunes/Music.app play-count and Date Added imports (see that
    // class); public so App.axaml.cs's startup rescan can drive it directly
    // rather than through this ViewModel's own two forwarders below.
    public ITunesImportCoordinator ITunesImport { get; }

    public bool    IsBusy      => _busy.IsBusy;
    public string? BusyMessage => _busy.Message;

    // The phone's status pill over the same work (see DelayedBusyStatus).
    // Made on first use: the desktop has its status tab instead, and never
    // asks.
    private DelayedBusyStatus? _busyStatus;
    public DelayedBusyStatus BusyStatus => _busyStatus ??= new DelayedBusyStatus(_busy);

    // A sentence about a song that would not play, where the person can see
    // it: the desktop's status bar, and on the phone the mini player's second
    // line, in place of the artist. Skipping one is said for a few seconds;
    // giving up on a run of them (PlaylistControlViewModel.
    // MaxConsecutiveFailures) stays until something plays, because that is
    // the moment the app looks like it is playing with nothing coming out.
    // The mini player has room for about 25 letters: PlaybackNoticeShort.
    private string? _playbackNotice;
    public string? PlaybackNotice
    {
        get => _playbackNotice;
        private set => SetProperty(ref _playbackNotice, value);
    }

    private string? _playbackNoticeShort;
    public string? PlaybackNoticeShort
    {
        get => _playbackNoticeShort;
        private set => SetProperty(ref _playbackNoticeShort, value);
    }

    private static readonly TimeSpan SkippedNoticeDuration = TimeSpan.FromSeconds(5);
    private DispatcherTimer? _playbackNoticeTimer;
    private bool _playbackNoticeLastsUntilPlaying;

    private void ShowPlaybackNotice(PlaybackFailedEventArgs e)
    {
        _playbackNoticeTimer?.Stop();
        _playbackNoticeLastsUntilPlaying = e.StoppedPlayback;
        var title = string.IsNullOrWhiteSpace(e.Track.Title) ? "a song" : $"\"{e.Track.Title}\"";
        // Before the full one, whose change is what shows the line.
        PlaybackNoticeShort = e.StoppedPlayback ? "Stopped: songs won't play" : $"Skipped {title}";
        PlaybackNotice = e.StoppedPlayback
            ? "Stopped: the last few songs could not be played."
            : $"Could not play {title}. Skipped it.";

        if (e.StoppedPlayback)
            return;

        if (_playbackNoticeTimer == null)
        {
            _playbackNoticeTimer = new DispatcherTimer { Interval = SkippedNoticeDuration };
            _playbackNoticeTimer.Tick += (_, _) =>
            {
                _playbackNoticeTimer.Stop();
                PlaybackNotice = null;
            };
        }
        _playbackNoticeTimer.Start();
    }

    // Public entry point for App.axaml.cs's startup sequence, which needs to
    // keep the spinner up across the whole rescan + both iTunes syncs as one
    // continuous scope (nesting further scopes inside it just updates
    // BusyMessage as each step starts - see BusyState) rather than relying on
    // each step's own brief individual scope, since the rescan itself - the
    // longest part by far, ~9s against a large real library - had no busy
    // coverage of its own at all.
    public BusyState.Scope BeginBusyScope(string? message = null) => _busy.BeginScope(message);

    // ── Sidebar ───────────────────────────────────────────────────────────────

    private ObservableCollection<SidebarItem> _sidebarItems = new();
    public ObservableCollection<SidebarItem> SidebarItems
    {
        get => _sidebarItems;
        private set { _sidebarItems = value; OnPropertyChanged(); }
    }

    private SidebarItem? _selectedSidebarItem;
    public SidebarItem? SelectedSidebarItem
    {
        get => _selectedSidebarItem;
        set
        {
            if (value != null && !value.IsSelectable)
                return;
            // Settings asks before a server's unsaved changes are left behind,
            // and comes back here once it has its answer.
            if (IsShowingSettings && value?.Kind != SidebarItemKind.Settings
                && !SettingsPage.MayLeave(() => SelectedSidebarItem = value))
            {
                Dispatcher.UIThread.Post(() => OnPropertyChanged());
                return;
            }

            var leftDuplicates = _selectedSidebarItem?.Kind == SidebarItemKind.Duplicates
                && value?.Kind != SidebarItemKind.Duplicates;
            _selectedSidebarItem = value;
            // Before the page changes, so the album it closes on the way out
            // stays open in the page left behind (RecordOpenAlbum).
            ScheduleRecordPlace();
            OnPropertyChanged();
            OnSidebarSelectionChanged();
            if (leftDuplicates)
                Dispatcher.UIThread.Post(RefreshDuplicateSongs);
        }
    }

    // Artists still uses the plain-text picker; Albums was replaced by
    // AlbumGridTiles below (see IsShowingAlbumGrid) - same underlying
    // SelectedSubItem/_selectedSubItems mechanism either way, just a
    // different picker UI in front of it for Albums now.
    public bool IsSubListVisible => _selectedSidebarItem?.Kind == SidebarItemKind.Artists;

    // Album art tile grid - shown instead of the track list while on Albums,
    // mirroring mobile's own Albums tab (see MobileMainViewModel.AlbumGridRows).
    // Unlike the old plain-text SubList this replaced, an album's songs are
    // shown in-place (see ExpandedAlbumName below) rather than by navigating
    // to a separate track-list view, so this is unconditional - always true
    // while on Albums.
    public bool IsShowingAlbumGrid => _selectedSidebarItem?.Kind == SidebarItemKind.Albums;

    // The Home shelves (see HomeViewModel) in place of any list.
    public bool IsShowingHome => _selectedSidebarItem?.Kind == SidebarItemKind.Home;

    // The queue (see QueueViewModel) in the track list, in place of the
    // browser's rows - MainView swaps which rows the list is handed.
    public bool IsShowingQueue => _selectedSidebarItem?.Kind == SidebarItemKind.Queue;

    public bool IsShowingTrackList =>
        !IsShowingDeviceDetail && !IsShowingAlbumGrid && !IsShowingHome && !IsShowingSearch && !IsShowingSettings && !IsShowingArtistPage;

    // ── Search (desktop) ─────────────────────────────────────────────────────
    //
    // The phone's Search tab as a page of its own: one box, and what it finds
    // across the whole library as albums, artists and songs - the same
    // SearchViewModel, suggestions and past searches included. Not the page
    // header's filter, which narrows the page it heads; this is a lookup that
    // leads to an album or an artist, or plays a song.
    public bool IsShowingSearch => _selectedSidebarItem?.Kind == SidebarItemKind.Search;

    // Made the first time the page is shown: the phone has its own, and
    // never opens this page.
    private SearchViewModel? _search;
    public SearchViewModel Search => _search ??= CreateSearch();

    // The songs found, as the Albums grid's open album lists its own
    // (AlbumTrackList): selected, played, downloaded and given the song menu
    // the same way. Played from, they are the queue.
    public SearchSongsViewModel SearchSongs { get; } = new();

    private SearchViewModel CreateSearch()
    {
        var search = new SearchViewModel(this);
        search.ResultsChanged += (_, _) =>
        {
            SearchSongs.Availability = Availability;
            SearchSongs.CurrentlyPlayingTrackId = CurrentlyPlayingTrack?.Id;
            SearchSongs.ExpandedTracks = search.SongResults.Select(r => r.Track).ToList();
        };
        PropertyChanged += (_, e) =>
        {
            switch (e.PropertyName)
            {
                case nameof(RecentSearches):
                    search.RefreshSuggestions();
                    break;
                case nameof(CurrentlyPlayingTrack):
                    SearchSongs.CurrentlyPlayingTrackId = CurrentlyPlayingTrack?.Id;
                    break;
                case nameof(Availability):
                    search.ApplyAvailability(StreamingServerFingerprint, IsStreamingServerReachable);
                    SearchSongs.Availability = Availability;
                    break;
            }
        };
        return search;
    }


    // Artists: the column of names beside the picked artist's page - their
    // header and an album card each (ArtistHeader, ArtistAlbums) - in place of
    // a track list.
    public bool IsShowingArtistPage => _selectedSidebarItem?.Kind == SidebarItemKind.Artists;

    public bool IsShowingPlaylist => _selectedSidebarItem?.Kind == SidebarItemKind.Playlist;

    // ── Download All (desktop) ───────────────────────────────────────────────
    //
    // One icon for every song on the page not yet on this device - a
    // playlist's, or the picked artist's - the phone's album and playlist
    // headers' Download All. Not over Songs: the whole library behind one
    // click is a trap rather than a shortcut. Its own indicator, so it spins
    // for as long as its batch runs (TrackDownloadRunner.DownloadAlbumAsync);
    // an album opened in the grid has its tile's.
    public BulkDownloadIndicatorViewModel PageDownload { get; } = new();

    private IReadOnlyList<Track> PageDownloadTracks =>
        IsShowingArtistPage ? ArtistPage.AllTracks
        : IsShowingPlaylist ? DisplayedTracks
        : [];

    // Not while its own batch runs: a song landing mid-batch is a library
    // change, and the last one going local would take the spinner away
    // before the batch is over.
    private void RefreshPageDownload()
    {
        if (PageDownload.IsDownloading)
            return;
        var availability = Availability;
        PageDownload.IsDownloadable = PageDownloadTracks.Any(availability.IsDownloadable);
    }

    public Task DownloadPageAsync() => Downloads.DownloadAlbumAsync(PageDownload, PageDownloadTracks.ToList());

    public bool IsShowingDeviceDetail => _selectedSidebarItem?.Kind == SidebarItemKind.Device;

    // The Settings page, and the page of the server picked in the sidebar.
    // Made the first time either is asked for: the phone never shows them.
    public bool IsShowingSettings => _selectedSidebarItem?.Kind == SidebarItemKind.Settings;

    private SettingsPageViewModel? _settingsPage;
    public SettingsPageViewModel SettingsPage => _settingsPage ??= CreateSettingsPage();

    private ServerPageViewModel? _serverPage;
    public ServerPageViewModel ServerPage => _serverPage ??= CreateServerPage();

    // The track list's columns, whose covers Settings changes. Handed over by
    // MainView, which has the list.
    public Flower.Controls.ColumnManager? TrackListColumns { get; set; }

    // A browser tab's stand-in for the paired server: the settings of the
    // server it was loaded from.
    public Func<SettingsViewModel>? OriginServerSettings { get; set; }

    private SettingsPageViewModel CreateSettingsPage()
    {
        var device = HostsOriginServer
            ? null
            : new SettingsViewModel(
                new LocalSettingsBackend(this, TrackListColumns), _appSettings, _appSettingsStore,
                LoggerFactory.CreateLogger<SettingsViewModel>());
        var page = new SettingsPageViewModel(this, device);
        page.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SettingsPageViewModel.Section) && IsShowingSettings)
                ScheduleRecordPlace();
        };
        return page;
    }

    private ServerPageViewModel CreateServerPage()
    {
        var page = new ServerPageViewModel(this);
        page.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ServerPageViewModel.Tab) && IsShowingDeviceDetail)
                ScheduleRecordPlace();
        };
        return page;
    }

    // Whether the window may close. False while Settings holds something
    // unsaved: it asks, and close runs once that is answered.
    public bool MayClose(Action close)
    {
        if (_settingsPage is not { } page)
            return true;

        page.Device?.ApplyPendingAsync().Forget(_logger, "Applying the last settings change");
        return !IsShowingSettings || page.MayLeave(close);
    }

    // Opens Settings, at a section of it when one is named.
    public void ShowSettings(SettingsSection? section = null)
    {
        if (_sidebarItems.FirstOrDefault(i => i.Kind == SidebarItemKind.Settings) is not { } row)
            return;

        if (section is { } wanted && !IsShowingSettings)
            SettingsPage.Show(wanted);
        SelectedSidebarItem = row;
        if (section is { } shown)
            SettingsPage.Show(shown);
    }

    // The paired server's page.
    public void ShowPairedServer()
    {
        if (PairedServerRow is { } row)
            SelectedSidebarItem = row;
    }

    public SidebarItem? PairedServerRow =>
        _sidebarItems.FirstOrDefault(i => i is { Kind: SidebarItemKind.Device, IsPairedServer: true });

    public DiscoveredDevice? SelectedDevice => _selectedSidebarItem?.Device;

    // Administering the paired server - see ServerAdministrationViewModel.
    // Made on first use, so the designer's constructor has one too.
    private ServerAdministrationViewModel? _serverAdmin;
    public ServerAdministrationViewModel ServerAdmin => _serverAdmin ??= CreateServerAdmin();

    private ServerAdministrationViewModel CreateServerAdmin()
    {
        var admin = new ServerAdministrationViewModel(CreateServerAdminClient, _appSettings, _appSettingsStore, _logger, BeginBusyScope,
            _deviceIdentity?.Fingerprint);
        admin.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ServerAdministrationViewModel.IsOpening))
                OnPropertyChanged(nameof(IsOpenSelectedServerSettingsEnabled));
        };
        return admin;
    }

    // Whether the device-detail header's Pair/Unpair button should show at
    // all for SelectedDevice. Every discovered device is a server now, so the
    // only question left is whether there is a row to act on: a live one, or
    // the pinned paired-server row while it is unreachable (SelectedDevice
    // null - see RemoveDeviceItem), so "Unpair" stays available even with
    // nothing currently answering.
    public bool CanPairWithSelectedDevice =>
        SelectedDevice != null || (_selectedSidebarItem?.IsPairedServer ?? false);

    // Driven by the sidebar row's own IsPairedServer flag rather than
    // re-matching SelectedDevice's Fingerprint - stays correct even while
    // the pinned paired-server row is unreachable and SelectedDevice is
    // temporarily null (see RemoveDeviceItem).
    public bool IsSelectedDevicePaired => _selectedSidebarItem?.IsPairedServer ?? false;

    // True once the currently-paired server has actually approved this
    // device (see AppSettings.PairedServerTrustConfirmed), independent of
    // sidebar selection - drives the green checkmark next to the server's
    // name (desktop's device-detail header, via IsSelectedDeviceTrustConfirmed
    // below) and mobile's SettingsView server row, which has no concept of a
    // "selected" device to key off of.
    public bool IsPairedServerTrustConfirmed => !string.IsNullOrEmpty(PairedServerFingerprint) && _appSettings.PairedServerTrustConfirmed;

    // Paired but not yet approved - the request has been sent and is sitting
    // at the server's own approval popup. Drives the "Waiting for server..."
    // label/spinner on both surfaces above, until either the server approves
    // it (ConfirmServerTrust) or the user gives up and clicks Unpair.
    public bool IsPairedServerAwaitingApproval => !string.IsNullOrEmpty(PairedServerFingerprint) && !IsPairedServerTrustConfirmed;

    // SelectedDevice-scoped versions of the two above, for the device-detail
    // header specifically - SelectedDevice is only ever the paired server
    // here (IsSelectedDevicePaired), so these track IsPairedServerTrustConfirmed/
    // IsPairedServerAwaitingApproval 1:1 whenever they're true, but stay false
    // if the user is merely looking at some *other*, unpaired device.
    public bool IsSelectedDeviceTrustConfirmed => IsSelectedDevicePaired && IsPairedServerTrustConfirmed;
    public bool IsPairAwaitingApproval => IsSelectedDevicePaired && IsPairedServerAwaitingApproval;

    // The two ways the paired server can be mid-conversation, as the one thing
    // a reader sees: ConnectionStatusIcon shows a single glyph, so waiting for
    // approval and syncing have to arrive as one state rather than two that
    // could both be true. See that control's remarks - it was a lit check with
    // a spinner beside it that prompted the whole thing.
    public bool IsSelectedDeviceBusy => IsPairAwaitingApproval || (IsSelectedDevicePaired && IsSyncing);
    public bool IsPairedServerBusy => IsPairedServerAwaitingApproval || IsSyncing;

    // Mirrors ServerRow's ActionLabel/IsActionEnabled/HintText
    // (ServerPickerView, in Settings, Library) - same states, surfaced
    // inline in the device-detail header so pairing doesn't need a trip to
    // Settings. Switching to a different server still requires an explicit
    // unpair-first step (PairActionHint), same as ServerPickerView. Clicking
    // "Waiting for server..." still runs the Unpair flow (PairActionButton_Click
    // branches on IsSelectedDevicePaired, not on trust) - it's the only way
    // to cancel a pending request.
    // "Pair" rather than "Ask to pair": nothing is being asked. The code the
    // admin already issued is the approval, so the action completes in one
    // round trip instead of leaving a request sitting at somebody else's
    // prompt - which is just as well, since a headless server has no prompt.
    public string PairActionLabel =>
        !IsSelectedDevicePaired ? "Pair" :
        IsSelectedDeviceTrustConfirmed ? "Unpair" :
        "Waiting for server...";

    // Whether to show the pairing-code box next to the button. A server already
    // paired with has nothing left to redeem.
    public bool IsPairingCodeRequired => !IsSelectedDevicePaired;

    // Whether the device-detail header offers "Server Settings...". Only for a
    // server that has already accepted this device, since that button opens its
    // browser UI.
    //
    // Deliberately not also gated on this device being an *admin* of that server:
    // nothing here can know that without asking, TrustedPeer.IsAdmin lives on the
    // server, and a hidden button is a worse answer than a button that says why it
    // did not work (see ServerAdministrationViewModel.OpenError).
    public bool CanOpenSelectedServerSettings =>
        IsSelectedDeviceTrustConfirmed && _signingKey != null && _deviceIdentity != null;

    // ── Browser pairing ───────────────────────────────────────────────────
    //
    // The pairing screen a browser tab the server does not know shows instead
    // of everything else - see BrowserPairingViewModel. Left as it is on every
    // other head.
    public BrowserPairingViewModel BrowserPairing { get; } = new();

    // The server this tab was loaded from, once it has said who it is: the
    // one server a tab's tracks can stream from - see
    // StreamingServerFingerprint.
    private string? _browserOriginFingerprint;
    public string? BrowserOriginFingerprint
    {
        get => _browserOriginFingerprint;
        set
        {
            if (_browserOriginFingerprint == value)
                return;
            _browserOriginFingerprint = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(Availability));
            Browser.ApplyTrackAvailability(StreamingServerFingerprint, IsStreamingServerReachable);
            Home.ApplyAvailability();
            Queue.ApplyAvailability();
        }
    }

    // Whether the server made this tab one of its administrators. Decides
    // whether the sidebar offers Server Settings: a listener's tab can play
    // everything, and would only be refused on that page. False until the
    // server has said otherwise.
    private bool _isBrowserAdmin;
    public bool IsBrowserAdmin
    {
        get => _isBrowserAdmin;
        set
        {
            if (_isBrowserAdmin == value)
                return;
            _isBrowserAdmin = value;
            OnPropertyChanged();
            RefreshServerAdministration();
            UpdateOriginServerRows();
        }
    }

    // What the server said about writing to its music folders, for an
    // administrator's tab - see LibraryWriteWarning - or, on a desktop, edits
    // and files from here that it could not write (OnUnwrittenChanged). Null when
    // there is nothing to say, and after the banner's own close button: a
    // server left read-only on purpose should be able to stop being told so,
    // and the page asks again on its next load.
    private string? _serverLibraryWriteWarning;
    public string? ServerLibraryWriteWarning
    {
        get => _serverLibraryWriteWarning;
        set
        {
            if (_serverLibraryWriteWarning == value)
                return;
            _serverLibraryWriteWarning = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasServerLibraryWriteWarning));
        }
    }

    public bool HasServerLibraryWriteWarning => !string.IsNullOrEmpty(_serverLibraryWriteWarning);

    private RelayCommand? _dismissServerLibraryWriteWarningCommand;
    public ICommand DismissServerLibraryWriteWarningCommand =>
        _dismissServerLibraryWriteWarningCommand ??= new RelayCommand(() => ServerLibraryWriteWarning = null);

    // A page opened at #page=settings asks for the settings before the server
    // has said whether this tab may see them.
    private bool _settingsRequested;

    // Lands on Settings now if this tab may see it, or as soon as the server
    // says it may.
    public void RequestSettingsPage()
    {
        if (_sidebarItems.Any(i => i.Kind == SidebarItemKind.Settings))
            ShowSettings();
        else
            _settingsRequested = true;
    }

    // Whether this is a browser tab, whose one server is where it was loaded
    // from. A property so a test can stand in for one.
    internal bool HostsOriginServer
    {
        get => _hostsOriginServer;
        set
        {
            _hostsOriginServer = value;
            if (value && _sidebarItems.FirstOrDefault(i => i.Kind == SidebarItemKind.Settings) is { } row)
                _sidebarItems.Remove(row);
        }
    }
    private bool _hostsOriginServer = OperatingSystem.IsBrowser();

    // What that server is called, once it has said.
    public string BrowserOriginName { get; set; } = "";

    // The server and Settings in a browser's sidebar, for a tab its server
    // made an administrator: a listener's would only be refused there.
    private void UpdateOriginServerRows()
    {
        if (!HostsOriginServer)
            return;

        var there = _sidebarItems.Any(i => i.Kind == SidebarItemKind.Settings);
        if (IsBrowserAdmin && !there)
        {
            AddOriginServerRows();
            if (_settingsRequested)
            {
                _settingsRequested = false;
                ShowSettings();
            }
        }
        else if (!IsBrowserAdmin && there)
        {
            if (SelectedSidebarItem is { Kind: SidebarItemKind.Settings } or { IsOrigin: true })
                SelectedSidebarItem = _sidebarItems.FirstOrDefault(i => i.Kind == SidebarItemKind.Songs);
            foreach (var row in _sidebarItems.Where(i =>
                         i is { Kind: SidebarItemKind.Settings } or { IsOrigin: true } or { Kind: SidebarItemKind.Header, Name: "Server" }).ToList())
                _sidebarItems.Remove(row);
        }
    }

    private void AddOriginServerRows()
    {
        _sidebarItems.Add(new SidebarItem(SidebarItemKind.Header, "Server"));
        _sidebarItems.Add(new SidebarItem(
            SidebarItemKind.Device, BrowserOriginName is { Length: > 0 } name ? name : "Server", MaterialIconKind.ServerOutline)
        {
            IsOrigin = true,
            IsPairedServer = true,
            IsReachable = true,
        });
        AddSettingsRow();
    }

    private void AddSettingsRow() =>
        _sidebarItems.Add(new SidebarItem(SidebarItemKind.Settings, "Settings", MaterialIconKind.CogOutline));

    // Whether the selected server can be talked to right now. Read off the
    // sidebar row's own glyph (SidebarItem.ShowUnreachableIcon) rather than
    // worked out again here, so the device-detail header and the row beside it
    // cannot disagree about it - they once did, a warning in the sidebar and a
    // green check in the header for the same unreachable server. A row with no
    // live endpoint at all (the pinned paired-server placeholder, see
    // DeviceSidebarSection.RemoveItem) has no address to reach, whatever it
    // says.
    public bool IsSelectedServerReachable =>
        SelectedDevice != null && !(_selectedSidebarItem?.ShowUnreachableIcon ?? false);

    // Open in Browser stays visible for a paired server that has dropped off
    // the network, so it is clear the action exists, but greyed out: it has to
    // sign a request against that server, and there is nothing to send it to.
    public bool IsOpenSelectedServerSettingsEnabled => IsSelectedServerReachable && !ServerAdmin.IsOpening;

    // Opens the selected server's own settings page in the OS browser - see
    // ServerAdministrationViewModel.OpenInBrowserAsync.
    public Task OpenSelectedServerSettingsAsync() =>
        SelectedDevice is { } device && _signingKey != null && _deviceIdentity != null
            ? ServerAdmin.OpenInBrowserAsync(device)
            : Task.CompletedTask;

    // ── Handing out pairing codes ─────────────────────────────────────────────

    // "Generate Pairing Code" on mobile's Settings sheet, and what came of
    // it - see PairingCodeIssuerViewModel.
    public PairingCodeIssuerViewModel PairingCodes { get; } = new();

    // Whether mobile's Settings sheet offers to hand out a pairing code. A phone
    // has no sidebar to select a server in, so it asks the one server it is
    // paired with - resolved through PairedServerReachability, which knows the
    // server's current address whether it was found on this link or remembered
    // from home (see docs/REMOTE-ACCESS.md).
    //
    // Gated on this device being one of that server's administrators
    // (DiscoveredDevice.WeAreAdmin, answered on the same 5s /info poll
    // everything else here rides on): a control whose every press returns the
    // server's 403 reads as broken rather than as forbidden. Still only a
    // display decision - AdminEndpoints re-checks TrustedPeer.IsAdmin on every
    // request, so a client that lies to itself about this gains nothing.
    public bool CanInviteDeviceToPairedServer =>
        _reachability?.PairedServerDevice is { WeAreAdmin: true }
        && IsPairedServerTrustConfirmed && _signingKey != null && _deviceIdentity != null;

    public Task InviteDeviceToPairedServerAsync()
    {
        if (_reachability?.PairedServerDevice is not { } device || _signingKey == null || _deviceIdentity == null)
            return Task.CompletedTask;

        return PairingCodes.IssueAsync(http => CreateServerAdminClient(http, device), device.BaseUri, _logger);
    }

    // The paired server's version and restart, on mobile's Settings sheet for
    // an administrator's phone; desktop has the same on the server's own page.
    // Also the notice across a desktop's page and atop a phone's Home that
    // the server has an update (ServerUpdateViewModel.ShowsNotice), looked
    // for by WatchServerUpdates. Kept while the server is away, since a
    // restart is followed by it.
    private ServerUpdateViewModel? _pairedServerUpdate;
    public ServerUpdateViewModel? PairedServerUpdate
    {
        get => _pairedServerUpdate;
        private set => SetProperty(ref _pairedServerUpdate, value);
    }

    private (string Fingerprint, Uri BaseUri)? _pairedServerUpdateFor;
    private HttpClient? _pairedServerUpdateHttp;

    // Told when the sheet opens.
    public void RefreshPairedServerUpdate()
    {
        if (CurrentPairedServerUpdate() is { } update)
            _ = update.LoadAsync();
    }

    // Made for the paired server when this device administers it and it can
    // be reached, otherwise null - unless it is following a restart.
    private ServerUpdateViewModel? CurrentPairedServerUpdate()
    {
        if (PairedServerUpdate is { IsBusy: true } && _pairedServerUpdateFor?.Fingerprint == PairedServerFingerprint)
            return null;

        if (!CanInviteDeviceToPairedServer || _reachability?.PairedServerDevice is not { } device)
        {
            if (_pairedServerUpdateFor?.Fingerprint != PairedServerFingerprint)
                PairedServerUpdate = null;
            return null;
        }

        if (PairedServerUpdate is null || _pairedServerUpdateFor != (device.Fingerprint, device.BaseUri))
        {
            _pairedServerUpdateFor = (device.Fingerprint, device.BaseUri);
            _pairedServerUpdateHttp ??= PeerHttpClient.Create(TimeSpan.FromSeconds(15));
            PairedServerUpdate = new ServerUpdateViewModel(
                new RemoteServerSettingsBackend(CreateServerAdminClient(_pairedServerUpdateHttp, device)));
        }

        return PairedServerUpdate;
    }

    // How often an administrator's app asks its server about an update. The
    // server asks GitHub at most every 15 minutes, whoever asks it.
    private static readonly TimeSpan ServerUpdatePoll = TimeSpan.FromHours(1);

    private bool _watchingServerUpdates;

    // The server and version last answered about, so a server that comes back
    // as another version (updated from elsewhere) is asked again at once.
    private (string Fingerprint, string? Version)? _serverUpdateAnsweredFor;

    // Runs for the life of the app, from the UI thread. Async void, so
    // nothing may leave it: CheckQuietlyAsync keeps a failed check to itself.
    public async void WatchServerUpdates(CancellationToken ct = default)
    {
        _watchingServerUpdates = true;
        try
        {
            while (true)
            {
                await CheckServerUpdateQuietlyAsync(ct);
                await Task.Delay(ServerUpdatePoll, ct);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    // On every change of the paired server's reachability: one that has come
    // back, or comes back another version, is asked now rather than within
    // the hour.
    private void CheckServerUpdateIfStale()
    {
        if (!_watchingServerUpdates || _reachability?.PairedServerDevice is not { } device)
            return;

        if (_serverUpdateAnsweredFor != (device.Fingerprint, device.ServerVersion))
            _ = CheckServerUpdateQuietlyAsync();
    }

    private bool _checkingServerUpdate;

    private async Task CheckServerUpdateQuietlyAsync(CancellationToken ct = default)
    {
        if (_checkingServerUpdate || CurrentPairedServerUpdate() is not { } update || _reachability?.PairedServerDevice is not { } device)
            return;

        _checkingServerUpdate = true;
        try
        {
            var answeredFor = (device.Fingerprint, device.ServerVersion);
            if (await update.CheckQuietlyAsync(ct))
                _serverUpdateAnsweredFor = answeredFor;
        }
        finally
        {
            _checkingServerUpdate = false;
        }
    }

    // Every admin call this ViewModel and ServerAdmin make signs as this
    // device with the same identity; only the route differs.
    private ServerAdminClient CreateServerAdminClient(HttpClient http, DiscoveredDevice device) =>
        CreateServerAdminClient(http, () => device.BaseUri);

    private ServerAdminClient CreateServerAdminClient(HttpClient http, Func<Uri> address) =>
        new(http, address,
            ServerAdminClient.SignWith(new SignedDeviceCredentials(_deviceIdentity!, _signingKey!)));

    // Points ServerAdmin at the paired server while this device administers it.
    private void RefreshServerAdministration()
    {
        if (HostsOriginServer)
        {
            ServerAdmin.ShowOrigin(IsBrowserAdmin ? OriginServerSettings : null);
            return;
        }

        var row = PairedServerRow;
        var administers = IsPairedServerTrustConfirmed && _signingKey != null && _deviceIdentity != null
            && (row?.Device is { WeAreAdmin: true } || AdministersPairedServer);
        ServerAdmin.Show(administers ? PairedServerFingerprint : null, row?.Device);
        OnPropertyChanged(nameof(PairedServerRow));
        OnPropertyChanged(nameof(AdministersPairedServer));
    }

    // What the user typed into that box. Cleared on a successful pair and
    // whenever the sidebar selection moves, so a code left over from one
    // attempt is never silently submitted against a different server.
    private string _pairingCode = "";
    public string PairingCode
    {
        get => _pairingCode;
        set
        {
            if (_pairingCode == value)
                return;
            _pairingCode = value;
            OnPropertyChanged();
            // The error is about one attempt, not a standing condition -
            // editing the code is the user retrying, so it clears.
            PairingCodeError = null;
            OnPropertyChanged(nameof(IsPairSubmittable));
        }
    }

    // Set when a redeem came back rejected (see PeerSyncCoordinator's
    // PairingCodeRejected), cleared the moment the user edits the code -
    // the message is about one attempt, not a standing condition.
    private string? _pairingCodeError;
    public string? PairingCodeError
    {
        get => _pairingCodeError;
        set
        {
            if (_pairingCodeError == value)
                return;
            _pairingCodeError = value;
            OnPropertyChanged();
        }
    }

    // The button is only actionable once there is something to submit -
    // otherwise "Pair" on an empty box would round-trip just to be rejected.
    public bool IsPairSubmittable =>
        !IsPairingCodeRequired || !string.IsNullOrWhiteSpace(PairingCode);
    public bool IsPairActionEnabled => IsSelectedDevicePaired || string.IsNullOrEmpty(PairedServerFingerprint);
    public string? PairActionHint =>
        !IsSelectedDevicePaired && !string.IsNullOrEmpty(PairedServerFingerprint) ? $"Unpair from {PairedServerAlias} first" : null;

    // Single place raising every pair-button property's PropertyChanged -
    // called whenever any input to them changes: the sidebar selection
    // (OnSidebarSelectionChanged), the paired server
    // (PairWithServer/UnpairServer), server
    // approval (ConfirmServerTrust), or SelectedDevice's underlying
    // DiscoveredDevice being refreshed (RefreshDeviceDisplayNames).
    //
    // Diffed against the last-notified values rather than re-raised
    // unconditionally: RefreshDeviceDisplayNames is one of the call sites and
    // runs off the 5s peer poll, where the answer is the same every time, and
    // each of these is a computed property the bindings then re-evaluate.
    // See docs/ARCHITECTURE-REVIEW.md Tier 1.5.
    private (bool, bool, bool, bool, bool, bool, string?, bool, string?, bool, bool, bool, bool)? _lastPairButtonState;

    private void NotifyPairButtonPropertiesChanged()
    {
        var state = (
            CanPairWithSelectedDevice,
            IsSelectedDevicePaired,
            IsPairedServerTrustConfirmed,
            IsPairedServerAwaitingApproval,
            IsSelectedDeviceTrustConfirmed,
            IsPairAwaitingApproval,
            PairActionLabel,
            IsPairActionEnabled,
            PairActionHint,
            IsPairingCodeRequired,
            CanOpenSelectedServerSettings,
            IsSelectedServerReachable,
            // Carries its own term because it is gated on being an administrator
            // of the server in question, which the 5s /info poll can flip on its
            // own - see DiscoveredDevice.WeAreAdmin.
            CanInviteDeviceToPairedServer);

        // Every time, not only on a change below: it follows the server's
        // address, which none of those carry.
        RefreshServerAdministration();

        if (_lastPairButtonState == state)
            return;

        _lastPairButtonState = state;

        OnPropertyChanged(nameof(CanPairWithSelectedDevice));
        OnPropertyChanged(nameof(IsSelectedDevicePaired));
        // Appears with the pairing and goes with it - it reads off the trusted
        // store, which PairWithServer/UnpairServer are what change.
        OnPropertyChanged(nameof(SelectedDevicePinnedFingerprint));
        OnPropertyChanged(nameof(HasSelectedDevicePinnedFingerprint));
        OnPropertyChanged(nameof(IsPairedServerTrustConfirmed));
        OnPropertyChanged(nameof(IsPairedServerAwaitingApproval));
        OnPropertyChanged(nameof(IsSelectedDeviceTrustConfirmed));
        OnPropertyChanged(nameof(IsPairAwaitingApproval));
        OnPropertyChanged(nameof(IsSelectedDeviceBusy));
        OnPropertyChanged(nameof(IsPairedServerBusy));
        OnPropertyChanged(nameof(PairActionLabel));
        OnPropertyChanged(nameof(IsPairActionEnabled));
        OnPropertyChanged(nameof(PairActionHint));
        OnPropertyChanged(nameof(IsPairingCodeRequired));
        OnPropertyChanged(nameof(IsPairSubmittable));
        OnPropertyChanged(nameof(CanOpenSelectedServerSettings));
        OnPropertyChanged(nameof(IsSelectedServerReachable));
        OnPropertyChanged(nameof(IsOpenSelectedServerSettingsEnabled));
        // Mobile's Settings sheet asks the *paired* server rather than the
        // selected one.
        OnPropertyChanged(nameof(CanInviteDeviceToPairedServer));
        // Being made an administrator is answered on the /info poll, after
        // the server became reachable.
        CheckServerUpdateIfStale();
    }

    // ── Constructors ──────────────────────────────────────────────────────────

    // Design-time only, so the Avalonia XAML previewer/designer can construct
    // a DataContext instance via reflection - never invoked at runtime, so
    // the non-nullable fields/properties below are never actually observed
    // unpopulated.
#pragma warning disable CS8618
    // The container's logger factory, for what this view model builds itself
    // (Browser, Sync) and for the views it is handed to - TrackInfoWindow,
    // MainView, the mobile TrackInfoView - which are built by XAML or by a
    // view, have no constructor the container fills, and used to reach for
    // AppLogging's static factory instead. The designer's constructor gets a
    // factory that logs nothing.
    public ILoggerFactory LoggerFactory { get; }

    public MainViewModel()
    {
        // The collaborators this class forwards to are constructed even here:
        // most of what MainView.axaml binds (Rows, PageSubtitle, SubListItems,
        // the tile grids) now reads through Browser, so leaving it null would
        // make the previewer throw on the first binding rather than render an
        // empty window. Over an empty Library, so nothing touches disk.
        _appSettings = new AppSettings();
        LoggerFactory = NullLoggerFactory.Instance;
        Library   = new Library(new List<Track>());
        Browser   = new LibraryBrowserViewModel(Library, this, LoggerFactory.CreateLogger<LibraryBrowserViewModel>());
        Playlists = new PlaylistManagementViewModel(Library, _sidebarItems, this);
        Home      = new HomeViewModel(Library, new AlbumProgressTracker(Library), null);
        Downloads = CreateDownloadRunner();
    }
#pragma warning restore CS8618

    public MainViewModel(
        PlaylistControlViewModel playlistControlViewModel,
        Library library,
        AppSettings appSettings,
        IMusicImporter importer,
        MainPlaylist mainPlaylist,
        AppSettingsStore appSettingsStore,
        DeviceIdentityStore deviceIdentityStore,
        DeviceNicknameStore deviceNicknameStore,
        TrustedPeerStore trustedPeerStore,
        BusyState busy,
        ITunesImportCoordinator iTunesImport,
        AnimationClock animationClock,
        VolumeControlViewModel volume,
        OutputDeviceControlViewModel outputDevice,
        CurrentlyPlayingControlViewModel nowPlaying,
        EqualizerViewModel equalizer,
        SidebarRenameService rename,
        ILogger<MainViewModel> logger,
        ILoggerFactory loggerFactory,
        // Trailing + defaulted (not just nullable-typed) deliberately: these
        // don't exist at all on Flower.Web/WASM (no P2P sync stack there - see
        // DeviceSigningKey, which .NET-for-WASM's crypto backend cannot
        // produce at all), and aren't registered in that
        // platform's DI container. A bare "T? x" parameter with no "= null"
        // is NOT enough for the container to pick this constructor over the
        // parameterless one above when T isn't registered - verified directly
        // against Microsoft.Extensions.DependencyInjection's actual constructor-
        // selection behavior, which only treats a parameter as satisfiable-
        // when-unregistered if it has a real default value (nullable
        // annotations alone aren't consulted). Every platform that does have a
        // P2P sync stack still gets its real, non-null instances here exactly
        // as before - registered services always win over the default.
        NetworkDiscoveryService? networkDiscovery = null,
        PairedServerReachability? reachability = null,
        PlaylistSyncService? playlistSyncService = null,
        LibrarySyncService? librarySyncService = null,
        LibraryDownloadService? libraryDownloadService = null,
        PeerPairingService? peerPairingService = null,
        PeerTrackResolver? peerTrackResolver = null,
        DeviceIdentity? deviceIdentity = null,
        DeviceSigningKey? signingKey = null,
        // Trailing + defaulted for the same reason as the sync stack above,
        // though for a different reason on the other side: a test that only
        // wants a MainViewModel should not have to stand up the log buffer and
        // the settings store to get one.
        LogViewModel? log = null,
        // Trailing + defaulted for the same reason as log above: nothing in a
        // MainViewModel test needs smart playlists recomputing, and the rule
        // editor is the only thing that asks for this.
        SmartPlaylistRefresher? smartPlaylists = null,
        // Trailing + defaulted for the same reason: only a cover change on a
        // server's song signs with it (ArtEditorFor). The container hands in
        // whichever this head has - a device key, or the browser's pairing.
        IPeerCredentials? peerCredentials = null,
        // Trailing + defaulted like the rest of the sync stack: only a head
        // with files of its own and a server to send them to has one.
        LibraryMirrorService? libraryMirrorService = null,
        // Trailing + defaulted like the rest: only a head with files of its
        // own has a folder of its own to put dropped songs in.
        FlowerFolder? flowerFolder = null,
        // Trailing + defaulted like the rest of the sync stack.
        SongReplacementService? replacement = null)
    {
        Library                = library;
        _replacement           = replacement;
        _flowerFolder          = flowerFolder;
        _libraryMirror         = libraryMirrorService;
        SmartPlaylists         = smartPlaylists;
        _playlistControlViewModel = playlistControlViewModel;
        Volume                 = volume;
        OutputDevice           = outputDevice;
        NowPlaying             = nowPlaying;
        Log                    = log;
        Equalizer              = equalizer;
        Rename                 = rename;
        _appSettings           = appSettings;
        _importer              = importer;
        _mainPlaylist          = mainPlaylist;
        _reachability          = reachability;
        _deviceIdentity        = deviceIdentity;
        _signingKey            = signingKey;
        _peerTrackResolver     = peerTrackResolver;
        _peerCredentials       = peerCredentials;
        DeviceNicknames        = deviceNicknameStore;
        NetworkDiscovery       = networkDiscovery;
        _appSettingsStore      = appSettingsStore;
        _busy                  = busy;
        ITunesImport           = iTunesImport;
        _logger                = logger;
        LoggerFactory          = loggerFactory;
        if (networkDiscovery != null && peerCredentials != null)
        {
            PairedIcon = new PairedServerIcon(appSettings, appSettingsStore, peerCredentials,
                PeerHttpClient.Create(TimeSpan.FromSeconds(15)), LoggerFactory.CreateLogger<PairedServerIcon>());
        }

        Browser = new LibraryBrowserViewModel(library, this, LoggerFactory.CreateLogger<LibraryBrowserViewModel>(), animationClock);
        Browser.RestoreSort(
            appSettings.SortColumn ?? "TrackNumber",
            appSettings.SortColumn is null || appSettings.SortAscending,
            appSettings.SortArtistAlbumsByYear);
        Browser.LastSelectedArtist = appSettings.LastArtistName;

        // The browser owns the state; these re-raise it on this ViewModel,
        // which is what every binding actually watches - along with the page
        // header's own summaries of it.
        _subscriptions.Add<PropertyChangedEventHandler>(
            (_, e) =>
            {
                OnPropertyChanged(e.PropertyName);
                switch (e.PropertyName)
                {
                    case nameof(LibraryBrowserViewModel.DisplayedTracks):
                        OnPropertyChanged(nameof(PageSubtitle));
                        RefreshPageDownload();
                        break;
                    case nameof(LibraryBrowserViewModel.AlbumGridTiles):
                        OnPropertyChanged(nameof(PageSubtitle));
                        break;
                    case nameof(LibraryBrowserViewModel.SelectedSubItems):
                        RefreshArtistPage();
                        RefreshPageDownload();
                        if (IsShowingArtistPage)
                            ScheduleRecordPlace();
                        break;
                    case nameof(LibraryBrowserViewModel.ExpandedAlbumKey):
                        RecordOpenAlbum();
                        break;
                    // A rescan or a sync replaced the library: the cards hold
                    // the tracks they were built from.
                    case nameof(LibraryBrowserViewModel.SubListItems):
                        RefreshArtistPage(force: true);
                        RefreshPageDownload();
                        OnPropertyChanged(nameof(PageSubtitle));
                        break;
                    case nameof(LibraryBrowserViewModel.VisibleSubListItems):
                        OnPropertyChanged(nameof(PageSubtitle));
                        break;
                    case nameof(LibraryBrowserViewModel.FilterText):
                        SyncHomeFilter();
                        RefreshArtistPage();
                        RefreshPageDownload();
                        break;
                }
            },
            h => Browser.PropertyChanged += h, h => Browser.PropertyChanged -= h);

        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(CurrentlyPlayingTrack) or nameof(Availability))
                ArtistPage.UpdateRows(Availability, CurrentlyPlayingTrack?.Id);
            if (e.PropertyName is nameof(Availability))
                RefreshPageDownload();
        };

        Playlists = new PlaylistManagementViewModel(library, _sidebarItems, this, _appSettings.CollapsedPlaylistFolders);
        Downloads = CreateDownloadRunner();

        // Where a cover tapped on it leads is the view's to decide - the Albums
        // grid here (ShowAlbumAsync, wired by MainView), an album screen on a
        // phone (MobileMainViewModel) - so nothing here answers AlbumOpened.
        Home = new HomeViewModel(library, playlistControlViewModel.AlbumProgress, playlistControlViewModel,
            () => (StreamingServerFingerprint, IsStreamingServerReachable))
        {
            ContinuePlayingLimit = _appSettings.HomeContinuePlayingLimit,
            RecentlyPlayedLimit = _appSettings.HomeRecentlyPlayedLimit,
            RecentlyAddedMonths = _appSettings.HomeRecentlyAddedMonths,
            ShelfOrder = HomeShelfOrder.Parse(_appSettings.HomeShelfOrder),
            HiddenFromRecentlyPlayed = _appSettings.HomeRecentlyPlayedHidden,
        };
        _subscriptions.Add<EventHandler>((_, _) =>
        {
            _appSettings.HomeRecentlyPlayedHidden = new Dictionary<string, DateTimeOffset>(Home.HiddenFromRecentlyPlayed);
            SaveSettings();
        },
            h => Home.HiddenFromRecentlyPlayedChanged += h, h => Home.HiddenFromRecentlyPlayedChanged -= h);
        foreach (var shelf in Home.ShelfOrder)
            HomeShelfSettings.Add(new HomeShelfSettingRow(shelf, this));

        _subscriptions.Add<EventHandler<PlaybackFailedEventArgs>>((_, e) => ShowPlaybackNotice(e),
            h => playlistControlViewModel.PlaybackFailed += h, h => playlistControlViewModel.PlaybackFailed -= h);
        _subscriptions.Add<PropertyChangedEventHandler>((_, e) =>
        {
            if (e.PropertyName == nameof(PlaylistControlViewModel.IsPlaying)
                && _playbackNoticeLastsUntilPlaying && playlistControlViewModel.IsPlaying)
            {
                _playbackNoticeLastsUntilPlaying = false;
                PlaybackNotice = null;
            }
        },
            h => playlistControlViewModel.PropertyChanged += h, h => playlistControlViewModel.PropertyChanged -= h);

        Queue = new QueueViewModel(playlistControlViewModel,
            () => (StreamingServerFingerprint, IsStreamingServerReachable));
        _subscriptions.Add<System.ComponentModel.PropertyChangedEventHandler>((_, e) =>
        {
            if (e.PropertyName is nameof(QueueViewModel.Rows) or nameof(QueueViewModel.Caption) && IsShowingQueue)
                OnPropertyChanged(nameof(PageSubtitle));
        },
            h => Queue.PropertyChanged += h, h => Queue.PropertyChanged -= h);

        _subscriptions.Add<EventHandler<DeletePlaylistConfirmationEventArgs>>(
            (_, e) => DeletePlaylistConfirmationRequested?.Invoke(this, e),
            h => Playlists.DeleteConfirmationRequested += h, h => Playlists.DeleteConfirmationRequested -= h);
        _subscriptions.Add<EventHandler<DuplicateTracksConfirmationEventArgs>>(
            // Nobody to ask - a test, a head without a window yet - adds them.
            (_, e) =>
            {
                if (DuplicateTracksConfirmationRequested is { } ask)
                    ask.Invoke(this, e);
                else
                    e.Confirmed.TrySetResult(true);
            },
            h => Playlists.DuplicateConfirmationRequested += h, h => Playlists.DuplicateConfirmationRequested -= h);

        // A recompute changes a playlist's contents without going through
        // PlaylistsChanged (deliberately - see Library.SavePlaylists), so this
        // is the only signal that the list on screen is now out of date. Only
        // the playlist actually being shown matters; the rest will be right
        // whenever they are next selected. Marshalled because a pass runs on
        // whichever thread its debounce timer completed on.
        if (smartPlaylists != null)
        {
            _subscriptions.Add<EventHandler<SmartPlaylistsRefreshedEventArgs>>(
                (_, e) =>
                {
                    _playlistControlViewModel.SourcesRecomputed(e.Changed);
                    if (_selectedSidebarItem?.Playlist is not { } shown || !e.Changed.Contains(shown))
                        return;

                    Dispatcher.UIThread.Post(ScheduleFilter);
                },
                h => smartPlaylists.Refreshed += h, h => smartPlaylists.Refreshed -= h);
        }

        OpenAppDataLocationCommand  = new RelayCommand(OpenAppDataLocation);
        SortByColumnCommand         = new RelayCommand<string>(Browser.SortByColumn);
        OpenSettingsCommand         = new RelayCommand(() => ShowSettings());
        OpenColumnSelectorCommand   = new RelayCommand(() => ColumnSelectorRequested?.Invoke(this, EventArgs.Empty));
        TogglePlaybackControlsPlacementCommand = new RelayCommand(() =>
            PlaybackControlsPlacement = PlaybackControlsAtBottom
                ? PlaybackControlsPlacement.Top
                : PlaybackControlsPlacement.Bottom);
        OpenLogWindowCommand        = new RelayCommand(() => LogWindowRequested?.Invoke(this, EventArgs.Empty));
        OpenEqualizerWindowCommand  = new RelayCommand(
            () => EqualizerWindowRequested?.Invoke(this, EventArgs.Empty), () => Equalizer.IsAvailable);
        NewPlaylistCommand          = new AsyncRelayCommand(() => CreatePlaylistWithTrack(null));
        NewSmartPlaylistCommand     = new RelayCommand(NewSmartPlaylist);
        PlayOrPauseCommand          = new RelayCommand(PlayOrPauseFromCurrentView);
        PlayViewCommand             = new RelayCommand(() => PlayView(shuffle: false));
        ShuffleViewCommand          = new RelayCommand(() => PlayView(shuffle: true));
        NextTrackCommand            = new RelayCommand(_playlistControlViewModel.Next);
        PreviousTrackCommand        = new RelayCommand(_playlistControlViewModel.Previous);
        ToggleRepeatCommand         = new RelayCommand(_playlistControlViewModel.ToggleRepeat);
        ToggleShuffleCommand        = new RelayCommand(_playlistControlViewModel.ToggleShuffle);

        _renamePlaylistCommand = new RelayCommand(
            () => RenamePlaylistRequested?.Invoke(this, EventArgs.Empty),
            Playlists.CanRenameOrDeleteSelected);
        RenamePlaylistCommand = _renamePlaylistCommand;

        _deletePlaylistCommand = new AsyncRelayCommand(Playlists.DeleteSelectedAsync, Playlists.CanRenameOrDeleteSelected);
        DeletePlaylistCommand = _deletePlaylistCommand;

        ToggleAlbumExpandedCommand = new RelayCommand<AlbumTileViewModel>(Browser.ToggleAlbumExpanded);

        Sync = new PeerSyncCoordinator(
            this, appSettings, appSettingsStore, deviceIdentityStore,
            LoggerFactory.CreateLogger<PeerSyncCoordinator>(),
            networkDiscovery, reachability, playlistSyncService, librarySyncService,
            libraryDownloadService, peerPairingService, peerTrackResolver, trustedPeerStore, deviceIdentity, signingKey,
            Library, libraryMirrorService);

        _deviceSidebar = new DeviceSidebarSection(_sidebarItems, this, deviceNicknameStore, reachability, networkDiscovery, PairedIcon);
        if (PairedIcon != null)
        {
            _subscriptions.Add<EventHandler>((_, _) => Dispatcher.UIThread.Post(() =>
            {
                _deviceSidebar.RefreshIcons();
                OnPropertyChanged(nameof(PairedServerIconImage));
                OnPropertyChanged(nameof(PairedServerIconEmoji));
                OnPropertyChanged(nameof(HasPairedServerIconEmoji));
                OnPropertyChanged(nameof(HasPairedServerIconImage));
            }),
                h => PairedIcon.Changed += h, h => PairedIcon.Changed -= h);
        }

        // The coordinator owns the state; these re-raise it on this ViewModel,
        // which is what every binding actually watches.
        _subscriptions.Add<PropertyChangedEventHandler>(
            (_, e) =>
        {
            switch (e.PropertyName)
            {
                case nameof(PeerSyncCoordinator.IsSyncing):
                    OnPropertyChanged(nameof(IsSyncing));
                    OnPropertyChanged(nameof(IsSelectedDeviceBusy));
                    OnPropertyChanged(nameof(IsPairedServerBusy));
                    _deviceSidebar.SetPairedServerSyncing(Sync.IsSyncing);
                    break;
                case nameof(PeerSyncCoordinator.LastForceSyncResult):
                    OnPropertyChanged(nameof(LastForceSyncResult));
                    break;
                case nameof(PeerSyncCoordinator.UnwrittenWarning):
                    OnUnwrittenChanged();
                    break;
                case nameof(PeerSyncCoordinator.LastSyncedAt):
                    OnPropertyChanged(nameof(LastSyncedAt));
                    OnPropertyChanged(nameof(LastSyncedDisplay));
                    break;
            }
        },
            h => Sync.PropertyChanged += h, h => Sync.PropertyChanged -= h);

        _subscriptions.Add<EventHandler>((_, _) =>
        {
            OnPropertyChanged(nameof(PairedServerFingerprint));
            OnPropertyChanged(nameof(PairedServerAlias));
            OnPropertyChanged(nameof(Availability));
            OnUnwrittenChanged();
            NotifyPairButtonPropertiesChanged();
            // Identity first, then the reachability glyph - SyncPairedServerRow
            // only ever touches a row that is already pinned, so pinning has to
            // happen here rather than inside it (see DeviceSidebarSection).
            if (Sync.PairedServerFingerprint is { Length: > 0 } fingerprint)
                _deviceSidebar.PinPairedServerRow(fingerprint);
            else
                _deviceSidebar.UnpinPairedServerRow();
            _deviceSidebar.SyncPairedServerRow();
            PairedIcon?.FollowPairing();
            _deviceSidebar.RefreshIcons();
            OnPropertyChanged(nameof(CanMakeVibePlaylists));
            OnPropertyChanged(nameof(CanEditEndlessPlay));
            // Pairing, unpairing and being made an administrator each change
            // which folders this device scans - see DeviceLibraryFolders.
            FollowScanFolders();
        },
            h => Sync.PairingChanged += h, h => Sync.PairingChanged -= h);

        // The redeem happens off the UI thread, so the message it produces has
        // to come back onto it before a binding reads it.
        _subscriptions.Add<EventHandler<string>>((_, reason) => Dispatcher.UIThread.Post(() =>
                PairingCodeError = reason),
            h => Sync.PairingCodeRejected += h, h => Sync.PairingCodeRejected -= h);

        _subscriptions.Add<EventHandler>((_, _) =>
        {
            OnPropertyChanged(nameof(IsBusy));
            OnPropertyChanged(nameof(BusyMessage));
        },
            h => _busy.Changed += h, h => _busy.Changed -= h);

        BuildSidebarItems();
        RefreshDuplicateSongs();
        Home.IsActive = IsShowingHome;
        Queue.IsActive = IsShowingQueue;
        Browser.Repopulate();

        // Everything here runs on the UI thread, not just the rebuilds. Both
        // events can be raised off it - a play count bumped as a track ends,
        // a rescan's Task.Run - and ScheduleContentSync's continuation goes on
        // to enumerate _sidebarItems, a plain ObservableCollection the UI
        // thread mutates through AddOrUpdateDeviceSidebarItem/RemoveDeviceItem.
        _subscriptions.Add<EventHandler>((_, _) => Dispatcher.UIThread.Post(() =>
        {
            Browser.Repopulate();
            RefreshDuplicateSongs();
            FirstMusic.Refresh();
            if (IsShowingSearch)
                Search.RefreshNow();
            // A merge in flight means this fired because one of our own
            // syncs just merged something (see RunTrackedSync's doc comment) -
            // not a genuine local change - so don't treat it as one.
            if (!Sync.IsMergingOwnSync)
                ScheduleContentSync();
            else
                _logger.LogDebug("LibraryChanged fired mid-sync - not scheduling a resync");
        }),
            h => library.LibraryChanged += h, h => library.LibraryChanged -= h);
        _subscriptions.Add<EventHandler<TrackChangedEventArgs>>(
            (_, e) => Dispatcher.UIThread.Post(() => OnTrackChanged(e)),
            h => library.TrackChanged += h, h => library.TrackChanged -= h);

        // Same reasoning as LibraryChanged above - PlaylistsUpdated is raised
        // from the sync path, off the UI thread.
        _subscriptions.Add<EventHandler>((_, _) => Dispatcher.UIThread.Post(() =>
        {
            Playlists.RefreshSidebarItems();
            OnPropertyChanged(nameof(PageSubtitle));
            if (!Sync.IsMergingOwnSync)
                ScheduleContentSync();
            else
                _logger.LogDebug("PlaylistsUpdated fired mid-sync - not scheduling a resync");
        }),
            h => library.PlaylistsUpdated += h, h => library.PlaylistsUpdated -= h);

        // Reachability itself is handled entirely by PairedServerReachability's
        // own DeviceDiscovered/DeviceLost subscription + this single Changed
        // handler below - these two lambdas keep only their other,
        // unrelated responsibilities (general device-list sidebar upkeep,
        // trust-change handling, sync triggering).
        if (networkDiscovery != null)
        {
            _subscriptions.Add<EventHandler<DiscoveredDevice>>((_, device) =>
        {
            Dispatcher.UIThread.Post(() => AddOrUpdateDeviceSidebarItem(device));
            Dispatcher.UIThread.Post(() =>
            {
                OnPropertyChanged(nameof(AvailableServers));
                OnPropertyChanged(nameof(HasAvailableServers));
                OnPropertyChanged(nameof(ManualServerAddresses));
            });
            Sync.HandlePeerTrustChanged(device);
            if (PairedIcon != null)
                PairedIcon.ObserveAsync(device).Forget(_logger, "The paired server's icon");
            TriggerSyncIfPeerCatalogChanged(device);
            TriggerSyncIfPeerPlaylistsChanged(device);
            TriggerSyncIfReady(device);
        },
                h => networkDiscovery.DeviceDiscovered += h, h => networkDiscovery.DeviceDiscovered -= h);

            _subscriptions.Add<EventHandler<string>>((_, instanceName) =>
        {
            Dispatcher.UIThread.Post(() => RemoveDeviceSidebarItem(instanceName));
            Dispatcher.UIThread.Post(() =>
            {
                OnPropertyChanged(nameof(AvailableServers));
                OnPropertyChanged(nameof(HasAvailableServers));
                OnPropertyChanged(nameof(ManualServerAddresses));
            });
        },
                h => networkDiscovery.DeviceLost += h, h => networkDiscovery.DeviceLost -= h);
        }

        // The one place reachability propagates outward - see
        // PairedServerReachability's own doc comment. Fires already on the UI
        // thread.
        if (reachability != null)
            _subscriptions.Add<EventHandler>((_, _) =>
        {
            OnPropertyChanged(nameof(IsPairedServerReachable));
            OnPropertyChanged(nameof(Availability));
            OnPropertyChanged(nameof(ShowPairedServerUnreachableWarning));
            OnPropertyChanged(nameof(PairedServerRouteDescription));
            OnPropertyChanged(nameof(CanForceSync));
            // Whether the paired server can be asked for a code at all turns on
            // it being reachable right now - see CanInviteDeviceToPairedServer,
            // which resolves the server through this same service.
            OnPropertyChanged(nameof(CanInviteDeviceToPairedServer));
            CheckServerUpdateIfStale();
            _deviceSidebar.SyncPairedServerRow();
            // After the row's glyph, which IsSelectedServerReachable reads.
            NotifyPairButtonPropertiesChanged();
            Browser.ApplyTrackAvailability(StreamingServerFingerprint, IsStreamingServerReachable);
            Home.ApplyAvailability();
            Queue.ApplyAvailability();
            RefreshDuplicateSongsIfRoleChanged();
            ReachabilityChanged?.Invoke(this, EventArgs.Empty);
        },
                h => reachability.Changed += h, h => reachability.Changed -= h);

        // MainView asks on desktop and MobileMainViewModel on a phone. With
        // neither attached yet nobody can be asked, and the sync must not wait
        // on e.Resolution forever, so the conflict is left open for the next
        // session - never settled in favour of one side.
        if (playlistSyncService != null)
            _subscriptions.Add<EventHandler<PlaylistConflictEventArgs>>((_, e) =>
        {
            if (PlaylistConflictRequested == null)
            {
                e.Resolution.TrySetResult(PlaylistConflictChoice.NotAsked);
                return;
            }
            Dispatcher.UIThread.Post(() => PlaylistConflictRequested?.Invoke(this, e));
        },
                h => playlistSyncService.ConflictDetected += h, h => playlistSyncService.ConflictDetected -= h);

        // A paired Server no longer trusting us surfaces here every time this
        // device is in any kind of contact with it - not just while actively
        // syncing - so it's noticed on (roughly) the same timetable regardless
        // of whether the revoke happened while this device was reachable or
        // not: NetworkDiscoveryService.ResolveAliasAsync polls every known
        // peer's /info roughly every 5s independent of any sync attempt (see
        // DiscoveredDevice.TrustsUs and Flower.Server's DiscoveryEndpoints
        // trustsCaller field), and DeviceDiscovered re-fires whenever that (or
        // anything else in a device's /info) changes - handled by
        // HandlePeerTrustChanged below. PlaylistSyncService/LibrarySyncService's
        // PeerTrustRejected is the same information arriving slightly earlier,
        // opportunistically, off the 403 an actual gated sync request gets in
        // the meantime - both converge on the exact same check, so a revoke is
        // never missed just because the two devices happened not to be
        // "connecting" in one specific sense of the word at the right moment.
        void HandlePeerTrustRejected(object? _, PeerTrustRejectedEventArgs e) =>
            Sync.HandleTrustRevoked(e.Alias, e.Fingerprint);
        if (playlistSyncService != null)
            _subscriptions.Add<EventHandler<PeerTrustRejectedEventArgs>>(HandlePeerTrustRejected,
                h => playlistSyncService.PeerTrustRejected += h, h => playlistSyncService.PeerTrustRejected -= h);
        if (librarySyncService != null)
            _subscriptions.Add<EventHandler<PeerTrustRejectedEventArgs>>(HandlePeerTrustRejected,
                h => librarySyncService.PeerTrustRejected += h, h => librarySyncService.PeerTrustRejected -= h);

        // An upload round in the status bar, where a rescan and a download
        // batch already say what they are doing. It can run for as long as an
        // album takes to cross the network, and a spinner beside the server's
        // name with no words next to it reads as a sync that has hung.
        if (libraryMirrorService != null)
        {
            IDisposable? uploadBusy = null;
            _subscriptions.Add<Action<int, int>>((done, total) => Dispatcher.UIThread.Post(() =>
            {
                // The new scope before the old one goes, so the indicator does
                // not blink off between two songs (see BusyState on nesting).
                var next = total > 0
                    ? _busy.BeginScope($"Uploading song {done + 1} of {total} to the server")
                    : null;
                uploadBusy?.Dispose();
                uploadBusy = next;
            }),
                h => libraryMirrorService.UploadProgress += h, h => libraryMirrorService.UploadProgress -= h);
        }
        _subscriptions.Add<PropertyChangedEventHandler>((_, e) =>
        {
            if (e.PropertyName == nameof(PlaylistControlViewModel.SelectedTrack))
                OnPropertyChanged(nameof(SelectedTrack));
            if (e.PropertyName == nameof(PlaylistControlViewModel.CurrentlyPlayingTrack))
            {
                OnPropertyChanged(nameof(CurrentlyPlayingTrack));
                Browser.UpdatePlayingIndicators();
            }
            if (e.PropertyName == nameof(PlaylistControlViewModel.IsRepeatEnabled))
                OnPropertyChanged(nameof(IsRepeatEnabled));
            if (e.PropertyName == nameof(PlaylistControlViewModel.IsShuffleEnabled))
                OnPropertyChanged(nameof(IsShuffleEnabled));
        },
            h => _playlistControlViewModel.PropertyChanged += h, h => _playlistControlViewModel.PropertyChanged -= h);
    }

    // Every event this class attaches to in its constructor, paired with its
    // teardown - see SubscriptionBag, and docs/ARCHITECTURE-REVIEW.md Tier 2.3.
    private readonly SubscriptionBag _subscriptions = new();

    // Registered in the container as a singleton, so in the app this runs at
    // process exit and never matters. It exists for the case that used to be
    // impossible: constructing a MainViewModel, using it, and letting go of it
    // without leaving sixteen handlers attached to services that outlive it.
    // ── Technical details ────────────────────────────────────────────────────
    //
    // Settings' debugging corner on both heads: what Flower is costing this
    // device (ResourceUsageViewModel - polled only while a settings screen
    // showing it is open, which starts and stops it), and whether the
    // frame-rate readout (FrameMeter) is drawn over the window. That one for
    // this session only: a debugging aid, gone on the next launch.
    public ResourceUsageViewModel Resources { get; } = new();

    private bool _showsFrameMeter;
    public bool ShowsFrameMeter
    {
        get => _showsFrameMeter;
        set => SetProperty(ref _showsFrameMeter, value);
    }

    public void Dispose()
    {
        _subscriptions.Dispose();
        _busyStatus?.Dispose();
        Resources.Dispose();
        _pairedServerUpdateHttp?.Dispose();
        _playbackNoticeTimer?.Stop();
        // Stops the page asking its server for news.
        if (_serverPage != null)
            _serverPage.IsActive = false;
        Home.Dispose();
        Queue.Dispose();
        Sync.Dispose();
    }

    // ── Playback ─────────────────────────────────────────────────────────────

    // Plays a specific track the user picked from whatever's currently displayed
    // (Songs, an album/artist drill-down, or a playlist), establishing that view's
    // current order as the Next/Previous queue - see PlaylistControlViewModel's
    // SetCurrentPlaylist. Unconditional: activating a row is always "start a new
    // queue from here," regardless of what was playing before.
    public void PlayTrack(Track track) => PlayTrack(track, -1);

    // queueIndex is the row's position in the list the user activated it from,
    // which SyncPlayQueueToCurrentView has just made the queue - Rows and
    // DisplayedTracks are both built from the same TrackListBuilder plan, in
    // the same order, so a row index is a queue index. Passing it through is
    // what lets the second of two identical playlist entries play as the second
    // entry rather than re-anchoring onto the first (ARCHITECTURE-REVIEW 0.2).
    public void PlayTrack(Track track, int queueIndex)
    {
        // A Vibe Playlist's songs play as its endless queue, from the one
        // picked.
        if (_selectedSidebarItem?.Playlist is { IsVibe: true } vibe && !IsShowingSearch)
        {
            PlayVibePlaylist(vibe, track);
            return;
        }

        SyncPlayQueueToCurrentView();
        _playlistControlViewModel.Play(track, queueIndex);
    }

    // Double-click on an album tile in the Albums grid (see
    // MainView.axaml.cs's AlbumGrid_PointerPressed) - queues the whole album
    // in track order and starts playing from the first track, and makes sure
    // it ends up expanded rather than toggling closed (unlike a plain click's
    // ToggleAlbumExpandedCommand).
    public void PlayAlbum(AlbumTileViewModel tile)
    {
        var tracks = LibraryBrowserViewModel.ExpandedTracksFor(tile);
        if (tracks.Count == 0)
            return;

        // Unlike a plain click's ToggleAlbumExpandedCommand, this always ends
        // expanded rather than toggling closed.
        if (Browser.ExpandedAlbumKey != tile.Key)
            Browser.ToggleAlbumExpanded(tile);

        SetPlayQueue(tracks);
        _playlistControlViewModel.Play(tracks[0], 0);
    }

    // A cover tapped on Home: the album, open, in the Albums grid - the same
    // place a click on it there leads, so there is one way an album is shown
    // on desktop rather than a second screen for albums reached from Home.
    // Matched as the Albums grid groups an album (AlbumGroup).
    public Task ShowAlbumAsync(AlbumTileViewModel album) =>
        ShowAlbumAsync(tiles => tiles.FirstOrDefault(t => t.AlbumGroupKey == album.AlbumGroupKey));

    private async Task ShowAlbumAsync(Func<IReadOnlyList<AlbumTileViewModel>, AlbumTileViewModel?> pick)
    {
        if (_sidebarItems.FirstOrDefault(i => i.Kind == SidebarItemKind.Albums) is not { } albums)
            return;

        if (!string.IsNullOrEmpty(FilterText))
            FilterText = null;
        SelectedSidebarItem = albums;
        if (!await RebuildRowsImmediatelyAsync())
            return;

        if (pick(AlbumGridTiles) is not { } tile)
            return;

        if (Browser.ExpandedAlbumKey != tile.Key)
            Browser.ToggleAlbumExpanded(tile);
        AlbumRevealRequested?.Invoke(this, tile.Key);
    }

    // The Albums grid should scroll the tile with this key into view - see
    // ShowAlbumAsync.
    public event EventHandler<AlbumTileKey>? AlbumRevealRequested;

    // Enter/double-click on a song in one album's own list - the Albums
    // grid's expanded album, or an album card on Artists (AlbumTrackList) -
    // as opposed to double-clicking the album tile itself (PlayAlbum above).
    // Deliberately does NOT go through PlayTrack/SyncPlayQueueToCurrentView:
    // that sources the queue from DisplayedTracks, which for the Albums grid is
    // driven by _selectedSubItems - the Ctrl/Shift multi-select used for
    // drag-to-playlist (see ExpandedAlbumName's remarks), not by which album is
    // actually expanded on screen. Left-over multi-selected tiles from that
    // gesture made the queue silently become empty, or a union of tracks across
    // every selected album - playback would run off the end of the displayed
    // album straight into a different one. Queuing the list the song was
    // played from keeps the queue matching what's actually on screen.
    // A smart playlist editor's preview (SmartPlaylistEditorViewModel.
    // PreviewTracks) as track rows, on either head: the phone's sheet and the
    // desktop editor window. In the rules' own order unless a column is
    // given - a limit's "most played" picks in that order, and it is the
    // order the saved playlist will have.
    public List<TrackRowViewModel> SmartPlaylistPreviewRows(
        IReadOnlyList<Track> tracks, string sortColumn = "PlaylistOrder", bool sortAscending = true) =>
        TrackListBuilder.Build(tracks, null, sortColumn, sortAscending, CurrentlyPlayingTrack,
            pairedServerFingerprint: PairedServerFingerprint,
            pairedServerReachable: IsPairedServerReachable);

    public void PlayTrackInAlbum(IReadOnlyList<Track> albumTracks, Track track)
    {
        if (albumTracks.Count == 0)
            return;

        SetPlayQueue(albumTracks);
        _playlistControlViewModel.Play(track, albumTracks.ToList().IndexOf(track));
    }

    // Space bar / toolbar play-pause button. Only snapshots a fresh queue when
    // PlaylistControlViewModel.PlayOrPause is actually about to start a track from
    // scratch (nothing currently playing or paused) - mirrors the exact condition
    // under which it calls Play(track) internally. Toggling pause/resume of an
    // already-playing/paused track must never touch the queue, or switching views
    // while paused would silently redirect Next/Previous to the new view (the bug
    // this whole thing exists to avoid).
    public void PlayOrPauseFromCurrentView()
    {
        if (!_playlistControlViewModel.IsPlaying && !_playlistControlViewModel.CanResume)
        {
            SyncPlayQueueToCurrentView();

            // PlaylistControlViewModel.PlayOrPause()'s own SelectedTrack-or-
            // first-track fallback used to be re-implemented here, because that
            // one went straight into IAudioManager.Play and crashed on an
            // undownloaded placeholder. Play() resolves placeholders itself now
            // (see IStreamUrlResolver), so the fallback below is enough - except
            // that this view's first track, not the queue's, is the right one to
            // fall back to.
            var trackToPlay = _playlistControlViewModel.SelectedTrack ?? DisplayedTracks.FirstOrDefault();
            if (trackToPlay != null)
            {
                _playlistControlViewModel.Play(trackToPlay);
                return;
            }
        }

        _playlistControlViewModel.PlayOrPause();
    }

    // Whether PlayOrPauseFromCurrentView has anything to act on: a song
    // playing or paused, or one it would start - the one selected, or this
    // view's first. The Controls menu greys Play/Pause on it.
    public bool CanPlayOrPause =>
        _playlistControlViewModel.IsPlaying
        || _playlistControlViewModel.CanResume
        || _playlistControlViewModel.SelectedTrack != null
        || DisplayedTracks.Count > 0;

    private void SyncPlayQueueToCurrentView() => SetPlayQueue(Browser.DisplayedListing);

    // Every song on screen from the top, or shuffled from a random one - the
    // Artists page header's play and shuffle circles, which are the phone's
    // album-header ones (MobileMainViewModel.PlayAlbum). On Artists that is
    // the cards' songs in the cards' order, album after album, not the row
    // order the hidden track list keeps.
    public void PlayView(bool shuffle)
    {
        if (_selectedSidebarItem?.Playlist is { IsVibe: true } vibe && !IsShowingArtistPage && !IsShowingSearch)
        {
            PlayVibePlaylist(vibe);
            return;
        }

        if (IsShowingArtistPage)
            PlayTracks(ArtistPage.AllTracks, shuffle);
        else
            PlayListed(Browser.DisplayedListing, shuffle);
    }

    // These songs as the queue, from the top or shuffled from a random one -
    // the Artists header's circles over everything on the page, the Albums
    // grid's open album's Play and Shuffle over that album, and every Play and
    // Shuffle on the phone. Through ToggleShuffle rather than the property, so
    // the choice persists like the Now Playing toggle.
    public void PlayTracks(IReadOnlyList<Track> tracks, bool shuffle)
    {
        if (tracks.Count == 0)
            return;
        if (_playlistControlViewModel.IsShuffleEnabled != shuffle)
            _playlistControlViewModel.ToggleShuffle();

        var index = shuffle ? Random.Shared.Next(tracks.Count) : 0;
        SetPlayQueue(tracks);
        _playlistControlViewModel.Play(tracks[index], index);
    }

    // The same over rows, each the entry it is in a playlist.
    public void PlayListed(IReadOnlyList<ListedTrack> listed, bool shuffle)
    {
        if (listed.Count == 0)
            return;
        if (_playlistControlViewModel.IsShuffleEnabled != shuffle)
            _playlistControlViewModel.ToggleShuffle();

        var index = shuffle ? Random.Shared.Next(listed.Count) : 0;
        SetPlayQueue(listed);
        _playlistControlViewModel.Play(listed[index].Track, index);
    }

    // Re-anchors Next/Previous/auto-advance to a specific list of tracks.
    // Public because mobile needs the same thing over a different source: its
    // search results are a separate mirror of Rows rather than Rows itself, so
    // it cannot just call SyncPlayQueueToCurrentView above - which is what left
    // it with its own copy of this until now.
    //
    // A queue of the shown playlist's rows (all of them, or the ones a filter
    // left) follows that playlist's edits. One sorted by a column takes its
    // additions and removals and keeps an order of its own. Its songs are the
    // rows' entries, so it knows which of two copies of a song each one is.
    //
    // Songs alone are a playlist's entries only when they are the whole
    // playlist shown, in its order - its Play and Shuffle.
    public void SetPlayQueue(IEnumerable<Track> tracks)
    {
        var queue = tracks as IReadOnlyList<Track> ?? tracks.ToList();
        SetPlayQueue(_selectedSidebarItem?.Playlist is { } shown && PlaylistControlViewModel.CanFollow(shown) && IsWhole(queue, shown)
            ? shown.ShownEntries.Select(ListedTrack.Of)
            : queue.Select(t => new ListedTrack(t)));
    }

    private static bool IsWhole(IReadOnlyList<Track> tracks, Playlist playlist) =>
        tracks.Count == playlist.Tracks.Count && tracks.SequenceEqual(playlist.Tracks, ReferenceEqualityComparer.Instance);

    public void SetPlayQueue(IEnumerable<ListedTrack> listed)
    {
        var queue = listed
            .Select(row => row.EntryId is { } id ? new PlaylistEntry(id, row.Track) : PlaylistEntry.Of(row.Track))
            .ToList();
        var source = _selectedSidebarItem?.Playlist is { } shown && PlaylistControlViewModel.CanFollow(shown) && IsAllWithin(queue, shown.ShownEntries)
            ? shown
            : null;
        _playlistControlViewModel.SetCurrentPlaylist(
            new Playlist(Guid.NewGuid(), "Now Playing Queue", [], DateTimeOffset.UtcNow, entries: queue), source,
            followsOrder: source != null && IsInOrderWithin(queue, source.ShownEntries));
    }

    private static bool IsAllWithin(List<PlaylistEntry> queue, IReadOnlyList<PlaylistEntry> entries)
    {
        var ids = entries.Select(e => e.EntryId).ToHashSet();
        return queue.All(row => ids.Contains(row.EntryId));
    }

    private static bool IsInOrderWithin(List<PlaylistEntry> queue, IReadOnlyList<PlaylistEntry> entries)
    {
        var matched = 0;
        foreach (var entry in entries)
        {
            if (matched < queue.Count && queue[matched].EntryId == entry.EntryId)
                matched++;
        }
        return matched == queue.Count;
    }

    // Into the queue that is playing, rather than in place of it - see
    // PlaylistControlViewModel.PlayNext/AddToQueue.
    public void PlayNext(IReadOnlyList<Track> tracks) => _playlistControlViewModel.PlayNext(tracks);

    public void AddToQueue(IReadOnlyList<Track> tracks) => _playlistControlViewModel.AddToQueue(tracks);

    // ── Sidebar ───────────────────────────────────────────────────────────────

    private void BuildSidebarItems()
    {
        _sidebarItems.Clear();
        _sidebarItems.Add(new SidebarItem(SidebarItemKind.Header,        "Library"));
        _sidebarItems.Add(new SidebarItem(SidebarItemKind.Home,    "Home",    MaterialIconKind.HomeOutline));
        _sidebarItems.Add(new SidebarItem(SidebarItemKind.Search,  "Search",  MaterialIconKind.Magnify));
        _sidebarItems.Add(new SidebarItem(SidebarItemKind.Queue,   "Queue",   MaterialIconKind.PlaylistMusicOutline));
        _sidebarItems.Add(new SidebarItem(SidebarItemKind.History, "History", MaterialIconKind.ClockTimeEightOutline));
        _sidebarItems.Add(new SidebarItem(SidebarItemKind.Songs,   "Songs",   MaterialIconKind.Music));
        _sidebarItems.Add(new SidebarItem(SidebarItemKind.Albums,  "Albums",  MaterialIconKind.Album));
        _sidebarItems.Add(new SidebarItem(SidebarItemKind.Artists, "Artists", MaterialIconKind.AccountOutline));

        var playlistRows = Playlists.CreateSidebarRows();
        if (playlistRows.Count > 0)
        {
            _sidebarItems.Add(new SidebarItem(SidebarItemKind.Header, "Playlists"));
            foreach (var row in playlistRows)
                _sidebarItems.Add(row);
        }

        // The paired server's row is pinned in place for the whole session
        // (see RemoveDeviceItem) instead of only existing while mDNS
        // currently has it in view like an ordinary row - added here up
        // front so it shows immediately at launch, before this
        // session's first DeviceDiscovered has had a chance to find it (or
        // even if it never does, this run). AddOrUpdateDeviceSidebarItem's
        // FindDeviceSidebarItem claims this same row once the peer actually
        // is (re)discovered, rather than creating a second one for it.
        if (_appSettings.PairedServerFingerprint is { Length: > 0 } && _appSettings.PairedServerAlias is { } pairedAlias)
        {
            _sidebarItems.Add(new SidebarItem(SidebarItemKind.Header, "Servers"));
            _sidebarItems.Add(new SidebarItem(SidebarItemKind.Device, pairedAlias, MaterialIconKind.ServerOutline)
            {
                IsPairedServer = true,
                IsReachable = false,
                IconEmoji = PairedIcon?.Emoji ?? "",
                IconImage = PairedIcon?.Image,
            });
        }

        // Last, under everything the library offers. A browser's is added with
        // its server's row once the server has said the tab is an
        // administrator's.
        if (!HostsOriginServer)
            AddSettingsRow();
        else if (IsBrowserAdmin)
            AddOriginServerRows();

        // Restores whichever view (see AppSettings.LastSidebarKind/
        // LastPlaylistName's own doc comment) the user was on when the app
        // last closed, falling back to Home - on a genuine first run, when the saved view no longer exists (a
        // deleted playlist), or when nothing was ever saved at all.
        var restored = ResolveLastSidebarItem();
        WasLastViewRestored = restored != null;
        _selectedSidebarItem = restored ?? _sidebarItems.FirstOrDefault(i => i.Kind == SidebarItemKind.Home);
        OnPropertyChanged(nameof(SelectedSidebarItem));
    }

    // Whether BuildSidebarItems above actually found and restored the saved
    // view, rather than falling back to Songs - consulted by MainView.axaml.cs
    // (SeedRestoredViewState) to decide whether LastScrollOffsetY below is
    // even meaningful for whatever SelectedSidebarItem ended up being: a
    // scroll offset captured for a since-deleted playlist has nothing to do
    // with the Songs view a failed restore falls back to.
    public bool WasLastViewRestored { get; private set; }

    public double LastScrollOffsetY => _appSettings.LastScrollOffsetY;

    private SidebarItem? ResolveLastSidebarItem()
    {
        if (_appSettings.LastSidebarKind is not { } kindText || !Enum.TryParse<SidebarItemKind>(kindText, out var kind))
            return null;

        if (kind == SidebarItemKind.Playlist)
            return _appSettings.LastPlaylistName is { } name
                ? _sidebarItems.FirstOrDefault(i => i.Kind == SidebarItemKind.Playlist && i.Name == name)
                : null;

        // Header/Device are never a saved selection in practice (see
        // SaveLastView below, which only ever writes one of these four), but
        // guarded anyway since this reads straight back out of a JSON file a
        // user could hand-edit.
        return kind is SidebarItemKind.Songs or SidebarItemKind.Albums or SidebarItemKind.Artists or SidebarItemKind.Home or SidebarItemKind.Queue or SidebarItemKind.History
            ? _sidebarItems.FirstOrDefault(i => i.Kind == kind)
            : null;
    }

    // Called from MainView.axaml.cs (MainWindow.Closing, alongside the window
    // geometry save) with whichever scroll offset is relevant to the view
    // showing at that moment (MusicListView's or one of the album grids',
    // depending on IsShowingAlbumGrid) - this
    // class has no visibility into either control's own scroll position
    // itself. Synchronous Save, not SaveAsync, for the same reason
    // MainWindow.SaveWindowGeometry uses it: the process may exit before an
    // async write completes.
    public void SaveLastView(double scrollOffsetY)
    {
        _appSettings.LastSidebarKind = _selectedSidebarItem?.Kind.ToString();
        _appSettings.LastPlaylistName = _selectedSidebarItem?.Kind == SidebarItemKind.Playlist
            ? _selectedSidebarItem.Playlist?.Name
            : null;
        _appSettings.LastArtistName = Browser.LastSelectedArtist;
        _appSettings.LastScrollOffsetY = scrollOffsetY;
        _appSettingsStore?.Save(_appSettings);
    }

    // The Devices/Server sections of the sidebar - the whole row state machine
    // lives in DeviceSidebarSection, which operates over _sidebarItems and
    // reaches back here only through IDeviceSidebarHost below.
    private DeviceSidebarSection _deviceSidebar = null!;

    // internal, not private, so MainViewModelDeviceSidebarTests can drive the
    // device-row state machine through this ViewModel as it always did.
    internal void AddOrUpdateDeviceSidebarItem(DiscoveredDevice device) => _deviceSidebar.AddOrUpdate(device);

    internal void RemoveDeviceSidebarItem(string instanceName) => _deviceSidebar.Remove(instanceName);

    // Called by every place a device's nickname can change (the sidebar's own
    // "Rename Device" context menu, TrustedDevicesView's pencil-icon rename).
    public void RefreshDeviceDisplayNames() => _deviceSidebar.RefreshDisplayNames();

    // ── IDeviceSidebarHost ────────────────────────────────────────────────

    // Where selection lands when whatever was selected disappears - shared by
    // IDeviceSidebarHost and IPlaylistManagementHost, which ask the same
    // question.
    private SidebarItem? DefaultSelection =>
        _sidebarItems.FirstOrDefault(i => i.Kind == SidebarItemKind.Songs);

    SidebarItem? IDeviceSidebarHost.DefaultSelection => DefaultSelection;
    SidebarItem? IPlaylistManagementHost.DefaultSelection => DefaultSelection;

    void IDeviceSidebarHost.ForgetSyncedDevice(string fingerprint) => Sync.ForgetSyncedDevice(fingerprint);

    // ── IPeerSyncHost ─────────────────────────────────────────────────────

    // The sidebar's own view of *who* is out there, rather than
    // NetworkDiscoveryService.KnownDevices - see IPeerSyncHost.ListedPeers for
    // why the set is a sidebar question.
    //
    // *Where* each of them is dialled is not a sidebar question, and is
    // resolved here rather than read off the row (see IPeerEndpointResolver).
    // A row holds the endpoint that was current when it was last touched by
    // discovery, which can be minutes old by the time a sync or a log push
    // reads it; this is read at the moment of use, so walking back onto the
    // home WiFi moves the very next request onto the LAN address without
    // waiting for the row to be updated by something else.
    IReadOnlyList<DiscoveredDevice> IPeerSyncHost.ListedPeers =>
        _sidebarItems.Where(i => i.Kind == SidebarItemKind.Device && i.Device != null)
            .Select(i => NetworkDiscovery?.EndpointFor(i.Device!.Fingerprint) ?? i.Device!)
            .ToList();

    void IDeviceSidebarHost.DeviceRowsChanged()
    {
        // The code being typed stays: a server found again is not another one.
        OnPropertyChanged(nameof(SelectedDevice));
        NotifyPairButtonPropertiesChanged();
    }

    public Task<TrackDownloadResult> DownloadTrackAsync(Track track) => Sync.DownloadTrackAsync(track);

    // The UI-side driver for the above: per-row spinner state and batch
    // throttling, shared by desktop's track-list download icon and right-click
    // Download items and by mobile's own download button (see
    // TrackDownloadRunner, and MobileMainViewModel, which forwards to this
    // rather than keeping a second copy). Rows are resolved through Rows by
    // SyncKey on demand - see DownloadAllAsync for why not by instance.
    public TrackDownloadRunner Downloads { get; private set; }

    public int DeleteLocalFiles(IReadOnlyList<Track> tracks) => Sync.DeleteLocalFiles(tracks);

    private TrackDownloadRunner CreateDownloadRunner() =>
        new(DownloadTrackAsync,
            syncKey => Rows.FirstOrDefault(r => r.Track.SyncKey == syncKey),
            BeginBusyScope);


    // internal for MainViewModelSyncTriggerTests, which drive the discovery
    // handlers directly - reaching them through the real
    // NetworkDiscoveryService would mean standing up an mDNS backend AND an
    // HTTP /info endpoint per case, just to choose a Fingerprint.
    internal void TriggerSyncIfPeerCatalogChanged(DiscoveredDevice device) => Sync.TriggerSyncIfPeerCatalogChanged(device);

    internal void TriggerSyncIfPeerPlaylistsChanged(DiscoveredDevice device) => Sync.TriggerSyncIfPeerPlaylistsChanged(device);

    internal void TriggerSyncIfReady(DiscoveredDevice device) => Sync.TriggerSyncIfReady(device);

    // What a change to known tracks costs this view depends on what moved.
    //
    // A tag edit, new artwork or a download can move a row to another album
    // group or sort position, or change how it draws, so the list is rebuilt
    // and the paired server offered the change - the same as a rescan.
    //
    // A play, a star or a playback option changes a cell or two on the rows
    // showing those tracks, so only those are re-raised. None of them
    // schedules a content sync either: the periodic track-state push
    // (PeerSyncCoordinator.LogPushTick) already carries play counts, stars and
    // options to the server within seconds, without a catalog pull.
    private void OnTrackChanged(TrackChangedEventArgs e)
    {
        if (e.Reshapes)
        {
            Browser.Repopulate();
            RefreshDuplicateSongs();
            if (e.Source == ChangeSource.Local && !Sync.IsMergingOwnSync)
                ScheduleContentSync();
            return;
        }

        Browser.NotifyTracksChanged(e.Tracks);
    }

    // Playlist CRUD, membership and the sidebar's Playlists section all live
    // in PlaylistManagementViewModel; these forward because MainView's context
    // menus, the Playlist main menu and MobileMainViewModel all reach them
    // through this ViewModel.
    public PlaylistManagementViewModel Playlists { get; } = null!;

    public Task CreatePlaylistWithTrack(Track? track) => Playlists.CreateWithTrack(track);

    public Task CreatePlaylistWithTracks(IEnumerable<Track> tracks, Playlist? folder = null) => Playlists.CreateWithTracks(tracks, folder);

    public Task CreatePlaylistFolder(Playlist? parent) => Playlists.CreateFolder(parent);

    public Task MovePlaylists(IReadOnlyList<Playlist> playlists, Playlist? folder) => Playlists.Move(playlists, folder);

    public void PlacePlaylists(IReadOnlyList<Playlist> playlists, Playlist? folder, int index) => Playlists.Place(playlists, folder, index);

    // The mobile flow: the name is typed before anything is created - see
    // PlaylistManagementViewModel.CreateNamed.
    public Task CreatePlaylistNamed(string name, IEnumerable<Track> tracks) => Playlists.CreateNamed(name, tracks);

    public Task DeletePlaylistAsync(Playlist playlist) => Playlists.DeleteAsync(playlist);

    public Task DeletePlaylistsAsync(IReadOnlyList<Playlist> playlists) => Playlists.DeleteAsync(playlists);

    // Pushed by MainView on every sidebar selection change: the ListBox owns
    // the multiple selection, and SelectedSidebarItem carries only one of it.
    public IReadOnlyList<Playlist> SelectedPlaylists { get; private set; } = Array.Empty<Playlist>();

    public void SetSelectedPlaylists(IReadOnlyList<Playlist> playlists) => SelectedPlaylists = playlists;

    public Task AddTrackToPlaylist(Track track, Playlist playlist) => Playlists.AddTrack(track, playlist);

    public Task AddTracksToPlaylist(IEnumerable<Track> tracks, Playlist playlist) => Playlists.AddTracks(tracks, playlist);

    // By row, because a playlist can hold one song twice and the row is what
    // says which copy was meant (PlaylistRowSlots). A null insertBefore is the
    // end of the playlist.
    public Task ReorderPlaylistRows(Playlist playlist, IReadOnlyList<TrackRowViewModel> dragged, TrackRowViewModel? insertBefore)
    {
        var slots = PlaylistRowSlots.SlotsOf(playlist, dragged);
        if (slots.Count == 0)
            return Task.CompletedTask;

        if (insertBefore == null)
            return Playlists.ReorderEntries(playlist, slots, playlist.Tracks.Count);

        return PlaylistRowSlots.SlotsOf(playlist, [insertBefore]) is [var before]
            ? Playlists.ReorderEntries(playlist, slots, before)
            : Task.CompletedTask;
    }

    public Task RemoveRowsFromPlaylist(Playlist playlist, IReadOnlyCollection<TrackRowViewModel> rows) =>
        Playlists.RemoveEntries(playlist, PlaylistRowSlots.SlotsOf(playlist, rows));

    // ── Smart playlists ───────────────────────────────────────────────────

    // Null on Flower.Web/WASM and in tests that did not ask for one - see the
    // constructor. Everything below no-ops without it rather than offering a
    // rule editor that cannot recompute what it saves.
    public SmartPlaylistRefresher? SmartPlaylists { get; }

    // Opens the editor on a new, empty playlist that is not in the library
    // yet: it joins it, smart, when the editor saves rules onto it, and a
    // cancel leaves nothing behind - see PlaylistManagementViewModel.EditEnded.
    public void NewSmartPlaylist()
    {
        if (SmartPlaylists is null)
            return;

        var playlist = new Playlist("New Smart Playlist", new List<Track>());
        SmartPlaylistEditorRequested?.Invoke(this, new SmartPlaylistEditorEventArgs(playlist, IsNew: true));
    }

    public void EditSmartPlaylist(Playlist playlist)
    {
        if (SmartPlaylists is null)
            return;

        SmartPlaylistEditorRequested?.Invoke(this, new SmartPlaylistEditorEventArgs(playlist, IsNew: false));
    }

    public Task ConvertPlaylistToOrdinary(Playlist playlist) => Playlists.ConvertToOrdinary(playlist);

    // ── Vibe Playlists ────────────────────────────────────────────────────

    // Where this head asks for a Vibe Playlist's songs - its server, for a
    // paired device or a browser tab - and whether that server makes them
    // ("off", "analysing", "ready", or null when it hasn't said). Set by the
    // app once both exist; left null, nothing about Vibe Playlists is offered.
    public IVibePlaylists? VibePlaylists { get; set; }

    public Func<string?> VibePlaylistsState { get; set; } = () => null;

    // New Vibe Playlist… is offered while the server can make one - once it
    // has started listening, since a pool made of the songs heard so far
    // grows as it goes on - and this device has not turned them off
    // (UseVibePlaylists).
    public bool CanMakeVibePlaylists =>
        UseVibePlaylists && VibePlaylists != null && VibePlaylistsState() is "analysing" or "ready";

    public event EventHandler<VibePlaylistEditorEventArgs>? VibePlaylistEditorRequested;

    public void NewVibePlaylist()
    {
        if (!CanMakeVibePlaylists)
            return;

        var playlist = new Playlist("New Vibe Playlist", new List<Track>());
        VibePlaylistEditorRequested?.Invoke(this, new VibePlaylistEditorEventArgs(playlist, IsNew: true));
    }

    public void EditVibePlaylist(Playlist playlist)
    {
        if (VibePlaylists is null || !playlist.IsVibe)
            return;

        VibePlaylistEditorRequested?.Invoke(this, new VibePlaylistEditorEventArgs(playlist, IsNew: false));
    }

    // Its endless queue, from `first` when one was picked.
    public void PlayVibePlaylist(Playlist playlist, Track? first = null)
    {
        if (!playlist.IsVibe)
            return;

        _playlistControlViewModel.PlayVibe(playlist, first);
    }

    // ── IPlaylistManagementHost ───────────────────────────────────────────

    // A playlist currently on screen gained/lost/reordered tracks. One discrete
    // user action, not a rapid-fire one like typing a search, so it bypasses
    // ScheduleFilter's 250ms debounce the way a navigation does - through it, a
    // dropped row sat back in its old place for the debounce plus the rebuild,
    // well over a second on a phone, before jumping to where it was dropped.
    void IPlaylistManagementHost.PlaylistContentChanged() =>
        RebuildRowsImmediatelyAsync().Forget(_logger, "Playlist content rebuild");

    void IPlaylistManagementHost.PlaylistFoldersCollapsedChanged() => SaveSettings();

    bool IPlaylistManagementHost.HidesVibePlaylists => !UseVibePlaylists;

    private void OnSidebarSelectionChanged()
    {
        Browser.CollapseExpandedAlbum();

        OnPropertyChanged(nameof(IsSubListVisible));
        OnPropertyChanged(nameof(IsShowingAlbumGrid));
        OnPropertyChanged(nameof(IsShowingHome));
        SyncHomeFilter();
        Home.IsActive = IsShowingHome;
        OnPropertyChanged(nameof(IsShowingQueue));
        OnPropertyChanged(nameof(ShowsPageFilter));
        OnPropertyChanged(nameof(ShowsSortButton));
        Queue.IsActive = IsShowingQueue;
        OnPropertyChanged(nameof(IsShowingTrackList));
        OnPropertyChanged(nameof(IsShowingArtistPage));
        OnPropertyChanged(nameof(IsShowingPlaylist));
        OnPropertyChanged(nameof(IsShowingSearch));
        // What it finds is scanned again on the way in, the library having
        // perhaps changed while it was away; the query and the results stay
        // meanwhile, so coming back shows them at once.
        if (IsShowingSearch)
            Search.RefreshNow();
        else
            _search?.CancelRebuild();
        OnPropertyChanged(nameof(IsShowingDeviceDetail));
        OnPropertyChanged(nameof(IsShowingSettings));
        // Whichever is left first: the two share the server's own polling.
        if (!IsShowingSettings && _settingsPage != null)
            _settingsPage.IsActive = false;
        if (!IsShowingDeviceDetail && _serverPage != null)
            _serverPage.IsActive = false;
        if (IsShowingSettings)
            SettingsPage.IsActive = true;
        if (IsShowingDeviceDetail)
            ServerPage.IsActive = true;
        OnPropertyChanged(nameof(IsShowingDuplicateSongs));
        OnPropertyChanged(nameof(ShowsPageHeader));
        OnPropertyChanged(nameof(ShowsPageSubtitle));
        OnPropertyChanged(nameof(ShowsPagePlay));
        OnPropertyChanged(nameof(PageTitle));
        OnPropertyChanged(nameof(PageSubtitle));
        RefreshArtistPage();
        RefreshPageDownload();
        OnPropertyChanged(nameof(SelectedDevice));
        // A code typed for one server must never be submitted against
        // another, so the box empties whenever the selection moves.
        PairingCode = "";
        PairingCodeError = null;
        // Likewise for a code handed *out* for one server: it is worthless
        // against another, and leaving it on screen under a different server's
        // name says otherwise. Cleared only here and not in DeviceRowsChanged,
        // which also runs on the 5s peer poll - a code that vanished every few
        // seconds could not be read out loud.
        PairingCodes.Clear();
        ServerAdmin.ForgetOpenError();
        NotifyPairButtonPropertiesChanged();
        // History carries its own independent sort state (see SortColumn), so
        // switching to/from it changes what these computed properties report.
        Browser.NotifySortChanged();
        Browser.RebuildSubListItems();
        _renamePlaylistCommand?.NotifyCanExecuteChanged();
        _deletePlaylistCommand?.NotifyCanExecuteChanged();

        var initial = Browser.InitialSubItemForCurrentView();
        Browser.ApplySubItemSelection(initial != null ? new[] { initial } : Array.Empty<string>(), immediate: true);
    }

    // ── Database ops ──────────────────────────────────────────────────────────

    private void OpenAppDataLocation()
    {
        var dir = Path.GetDirectoryName(LibraryStore.StorePath)!;
        Directory.CreateDirectory(dir);
        PlatformShell.OpenFolder(dir);
    }

    // Mobile has no library-paths UI to rescan as a side effect of (desktop's
    // Settings, Library) — it needs to trigger a rescan directly,
    // e.g. after granting a previously-denied Android media permission.
    public async Task RescanLibraryAsync()
    {
        if (_importer == null || _mainPlaylist == null)
            return;
        using var scan = FirstMusic.BeginScan();
        using var busy = _busy.BeginScope("Rebuilding library…");
        var libraryPaths = DeviceLibraryFolders.ScanPaths(_appSettings);
        ScannedFolders = libraryPaths;
        Library.UsePathRules(PathRules.For(Importer.Importer.ScanRoots(libraryPaths)));
        var freshTracks = Library.WithoutExcluded(await _importer.ImportAsync(libraryPaths, busy.CountingSongs("Rebuilding library")));
        _mainPlaylist.ReplaceAll(freshTracks);
        Library.UpdateTracks(freshTracks);
    }

    // Persists the path list only - deliberately doesn't also rescan, so
    // Settings is not held up by however long the (potentially large) library
    // scan takes; it calls RescanLibraryAsync separately, unawaited.
    public async Task SaveLibraryPathsAsync(List<string> paths)
    {
        var folders = PathRules.For(paths.Concat(_appSettings.LibraryPaths)).RootComparer;
        var added = paths.Except(_appSettings.LibraryPaths, folders).ToList();
        var removed = _appSettings.LibraryPaths.Except(paths, folders).ToList();
        if (added.Count > 0 || removed.Count > 0)
            _logger.LogInformation("Library folders changed - added: [{Added}], removed: [{Removed}]",
                string.Join(", ", added), string.Join(", ", removed));

        _appSettings.LibraryPaths = paths;
        await (_appSettingsStore?.SaveAsync(_appSettings) ?? Task.CompletedTask);
        FolderWatcher?.Watch(DeviceLibraryFolders.ScanPaths(_appSettings));
    }

    // The folders the last scan walked (DeviceLibraryFolders.ScanPaths) - set
    // by the startup scan and every rescan. Null until the startup scan has
    // begun, which is what tells FollowScanFolders there is nothing to follow
    // yet: that scan reads the folders as they are by then.
    public IReadOnlyList<string>? ScannedFolders { get; set; }

    // Rescans, and watches the new set, when the folders this device scans are
    // no longer the ones it last scanned - after pairing, unpairing, being made
    // an administrator, or a change to the Music.app switch. Every other time
    // it is asked, nothing has changed and it does nothing.
    public void FollowScanFolders()
    {
        if (_importer?.ScansLocalFiles != true || OperatingSystem.IsBrowser() || ScannedFolders is not { } scanned)
            return;

        var folders = DeviceLibraryFolders.ScanPaths(_appSettings);
        if (PathRules.SameRoots(folders, scanned))
            return;

        _logger.LogInformation("The folders this device scans changed to [{Folders}] - rescanning", string.Join(", ", folders));
        ScannedFolders = folders;
        FolderWatcher?.Watch(folders);
        _ = RescanLibraryAsync();
    }

    // Keeps the library in step with its folders between scans - desktop
    // only, and set by the composition root once the startup scan is done
    // (App.axaml.cs). Null until then, and on every other head.
    public LibraryFolderWatcher? FolderWatcher { get; set; }

    // What the desktop's pages show while the library is empty.
    private FirstMusicViewModel? _firstMusic;
    public FirstMusicViewModel FirstMusic => _firstMusic ??= new FirstMusicViewModel(this, _appSettings);

    // What an empty library says on a device paired to a server.
    public string EmptyServerLibraryMessage
    {
        get
        {
            var server = PairedServerAlias is { Length: > 0 } alias ? alias : "your server";
            return IsPairedServerReachable
                ? $"The songs on {server} show up here once they have synced."
                : $"Can't reach {server}. Its songs show up here once it answers.";
        }
    }

    // Whether songs can be dropped on the window: only where the library is
    // this machine's own folders. A browser tab's is a server's catalog.
    public bool AcceptsDroppedSongs => _importer?.ScansLocalFiles == true && !OperatingSystem.IsBrowser();

    // Songs dropped on the window or chosen with File > Import - files,
    // folders, or both. Those already in a library folder are added where
    // they are; the rest are copied into the first one (LibraryDrop) and added
    // from there, at once rather than when the watcher next notices.
    public async Task AddDroppedSongsAsync(IReadOnlyList<string> paths)
    {
        if (!AcceptsDroppedSongs || paths.Count == 0)
            return;

        // A song from anywhere else is copied into a folder of Flower's own:
        // on a device paired to a server, that server's folder - never a
        // library folder, and never Music.app's even when that one is taken
        // in. Unpaired, Local, while it is one of the library folders. See
        // docs/SYNC-PLAN.md, "Flower's folder: Local and one folder per
        // server".
        var paired = !string.IsNullOrEmpty(_appSettings.PairedServerFingerprint);
        string? own = null;
        if (_flowerFolder != null && (paired || DeviceLibraryFolders.ListedLocal(_appSettings) != null))
        {
            own = paired ? await _flowerFolder.ClaimServerFolderAsync() : await _flowerFolder.ClaimLocalAsync();
            if (own == null)
            {
                using var refused = _busy.BeginScope("Flower's folder isn't available, so the songs were not added");
                await Task.Delay(TimeSpan.FromSeconds(4));
                return;
            }
        }

        var roots = Importer.Importer.ScanRoots(DeviceLibraryFolders.ScanPaths(_appSettings));
        if (own != null)
        {
            var sameFolder = PathRules.For([own, .. roots]).RootComparer;
            roots = [own, .. roots.Where(r => !sameFolder.Equals(r, own))];
        }

        if (roots.Count == 0)
        {
            // Said where the drop was made, for long enough to read.
            using var notice = _busy.BeginScope("Add a library folder in Settings to add songs");
            await Task.Delay(TimeSpan.FromSeconds(4));
            return;
        }

        string? outcome;
        using (var busy = _busy.BeginScope("Adding songs…"))
        {
            var format = ImportPathFormat;
            if (IsPairedToServer)
            {
                _logger.LogInformation(
                    "Filing dropped songs by {Server}'s format {Format}, in effect since {Since}; last synced {LastSynced}",
                    _appSettings.PairedServerAlias, format,
                    _appSettings.PairedServerSongPathFormatSince?.ToString("u") ?? "never, so the default",
                    _appSettings.PairedServerLastSyncedAt?.ToString("u") ?? "never");
            }
            var result = await new LibraryDrop(roots, _logger, path => _libraryMirror?.NoteWhole(path), format: format).PrepareAsync(paths, busy.CountingSongs("Copying into the library"));
            _logger.LogInformation("Dropped songs: {Count} to add, {Copied} copied into {Root}, {Failed} could not be copied",
                result.Files.Count, result.Copied, roots[0], result.Failed);

            var (restored, unreadable) = await LibraryDrop.AddAsync(
                Library, FolderWatcher, RescanLibraryAsync, result.Files, busy.CountingSongs("Adding to the library"));
            foreach (var file in unreadable)
                _logger.LogWarning("Dropped file {File} could not be read as a song", file);

            // The first drop on a paired device is what makes the server's folder
            // one this device scans. After the songs are in, not before: a
            // rescan that read the folder ahead of the copy would write the
            // library back without them.
            if (result.Files.Count > 0)
                FollowScanFolders();
            outcome = LibraryDrop.Outcome(result.Failed + unreadable.Count, restored);
        }

        // Said where the drop was made, for long enough to read, rather than
        // only logged (UF-13).
        if (outcome != null)
        {
            using var notice = _busy.BeginScope(outcome);
            await Task.Delay(TimeSpan.FromSeconds(4));
        }
    }

    // ── Go to currently playing track (Cmd/Ctrl+L) ───────────────────────────

    public async Task GoToCurrentlyPlayingTrackAsync()
    {
        var track = CurrentlyPlayingTrack;
        if (track == null)
            return;

        // By Id: a streamed placeholder is playing as a transient copy carrying
        // a stream URL (Track.Clone keeps the Id - see
        // PlaylistControlViewModel.ResolveForPlaybackAsync), so its Path matches
        // nothing in the library, while every *undownloaded* placeholder's null
        // Path matches every other one.
        // The queue starts with the song playing, so on its page it is
        // already there - the browser's rows, which that page does not show,
        // would send this off to Songs.
        if (IsShowingQueue || DisplayedTracks.Any(t => t.Id == track.Id))
        {
            NavigateToTrackRequested?.Invoke(this, track);
            return;
        }

        // Hidden by an active search and/or being scoped to the wrong
        // playlist/album/artist — fix whichever applies, then rebuild
        // immediately (bypassing the normal debounce) so the jump feels instant.
        if (!string.IsNullOrEmpty(FilterText))
            FilterText = null;

        switch (_selectedSidebarItem?.Kind)
        {
            case SidebarItemKind.Playlist
                when _selectedSidebarItem.Playlist is not { } shown
                     || !PlaylistTree.TracksOf(shown, Library.Playlists).Any(t => t.Id == track.Id):
                var songs = _sidebarItems.FirstOrDefault(i => i.Kind == SidebarItemKind.Songs);
                if (songs != null)
                    SelectedSidebarItem = songs;
                break;
            case SidebarItemKind.Albums:
                SelectedSubItem = AlbumGroup.KeyOf(track);
                break;
            case SidebarItemKind.Artists:
                if (!string.IsNullOrEmpty(ArtistFilterText))
                    ArtistFilterText = null;
                SelectedSubItem = track.Artists;
                break;
        }

        if (!await RebuildRowsImmediatelyAsync())
            return; // Superseded by a newer filter/navigation change - let that one win.

        NavigateToTrackRequested?.Invoke(this, track);
    }

    // ── Go to the album or artist playing ────────────────────────────────────
    //
    // The player bar's menu and the Controls menu, as the phone's Now Playing
    // menu has them: the album open in the Albums grid, or the artist's page.
    // The album is the tile holding the very song playing, where one does -
    // two albums can share a name - and by name otherwise. A song list's menu
    // goes the same way from the song right-clicked (GoToAlbumAsync).

    public Task GoToCurrentlyPlayingAlbumAsync() =>
        CurrentlyPlayingTrack is { } track ? GoToAlbumAsync(track) : Task.CompletedTask;

    public Task GoToCurrentlyPlayingArtistAsync() =>
        CurrentlyPlayingTrack is { } track ? GoToArtistAsync(track) : Task.CompletedTask;

    public Task GoToAlbumAsync(Track track)
    {
        if (string.IsNullOrEmpty(track.Album))
            return Task.CompletedTask;

        return ShowAlbumAsync(tiles =>
            tiles.FirstOrDefault(t => t.Tracks.Any(x => x.Id == track.Id))
            ?? tiles.FirstOrDefault(t => t.AlbumGroupKey == AlbumGroup.KeyOf(track)));
    }

    public Task GoToArtistAsync(Track track) =>
        track.Artists is { Length: > 0 } artist ? ShowArtistAsync(artist) : Task.CompletedTask;

    // Whether a song menu over these songs has one album, or one artist, to
    // go to: every one of them is from it, as the Albums grid groups an
    // album (AlbumGroup) and by the raw field the Artists column goes by.
    public static bool ShareAlbum(IReadOnlyList<Track> tracks) =>
        tracks.Count > 0 && AlbumGroup.KeyOf(tracks[0]) is { } album && tracks.All(t => AlbumGroup.KeyOf(t) == album);

    public static bool ShareArtist(IReadOnlyList<Track> tracks) =>
        tracks.Count > 0 && !string.IsNullOrEmpty(tracks[0].Artists) && tracks.All(t => t.Artists == tracks[0].Artists);

    // The artist's page, their name picked and scrolled to in the column of
    // names (ArtistRevealRequested). By the same raw field the column lists.
    public async Task ShowArtistAsync(string artist)
    {
        if (_sidebarItems.FirstOrDefault(i => i.Kind == SidebarItemKind.Artists) is not { } artists)
            return;

        if (!string.IsNullOrEmpty(FilterText))
            FilterText = null;
        if (!string.IsNullOrEmpty(ArtistFilterText))
            ArtistFilterText = null;
        SelectedSidebarItem = artists;
        SelectedSubItem = artist;
        if (!await RebuildRowsImmediatelyAsync())
            return;

        ArtistRevealRequested?.Invoke(this, artist);
    }

    public event EventHandler<string>? ArtistRevealRequested;

    // ── Back and Forward (desktop) ───────────────────────────────────────────
    //
    // Through the pages visited - a sidebar row, the artist picked on Artists,
    // with the album that was open on Albums - by the sidebar's arrows, the
    // View menu, and a mouse's own back and forward buttons.

    private readonly NavigationHistory _history = new();
    private bool _recordPlacePending;

    public bool CanGoBack => _history.CanGoBack;
    public bool CanGoForward => _history.CanGoForward;

    private RelayCommand? _goBackCommand;
    public IRelayCommand GoBackCommand => _goBackCommand ??= new RelayCommand(() => GoBackAsync().Forget(_logger, "Back"), () => CanGoBack);

    private RelayCommand? _goForwardCommand;
    public IRelayCommand GoForwardCommand => _goForwardCommand ??= new RelayCommand(() => GoForwardAsync().Forget(_logger, "Forward"), () => CanGoForward);

    public Task GoBackAsync()
    {
        RecordPlaceNow();
        return MayGoTo(_history.PeekBack(IsThere), GoBackAsync) ? GoToAsync(_history.Back(IsThere)) : Task.CompletedTask;
    }

    public Task GoForwardAsync()
    {
        RecordPlaceNow();
        return MayGoTo(_history.PeekForward(IsThere), GoForwardAsync) ? GoToAsync(_history.Forward(IsThere)) : Task.CompletedTask;
    }

    // Asked before the history moves, so that staying on the page leaves Back
    // and Forward where they were.
    private bool MayGoTo(NavigationPlace? place, Func<Task> go)
    {
        if (place == null || !IsShowingSettings)
            return true;
        if (place.Kind == SidebarItemKind.Settings
            && Enum.TryParse<SettingsSection>(place.Section, out var section) && SettingsPageViewModel.IsServers(section))
            return true;
        return SettingsPage.MayLeave(() => go().Forget(_logger, "Leaving Settings"));
    }

    private NavigationPlace? CurrentPlace() =>
        _selectedSidebarItem is { IsSelectable: true } item
            ? NavigationPlace.Of(item, SelectedSubItem, Browser.ExpandedAlbumKey, item.Kind switch
            {
                SidebarItemKind.Settings => SettingsPage.Section.ToString(),
                SidebarItemKind.Device => ServerPage.Tab.ToString(),
                _ => null,
            })
            : null;

    private bool IsThere(NavigationPlace place) => _sidebarItems.Any(place.IsRow);

    // Once whatever moved the window has finished moving it: a jump to an
    // artist picks Artists, then whoever it remembered, then the one asked for,
    // and only the last is a page visited.
    private void ScheduleRecordPlace()
    {
        if (_recordPlacePending)
            return;
        _recordPlacePending = true;
        Dispatcher.UIThread.Post(RecordPlaceNow);
    }

    private void RecordPlaceNow()
    {
        if (!_recordPlacePending)
            return;
        _recordPlacePending = false;
        if (CurrentPlace() is { } place)
            _history.Visit(place);
        NotifyHistoryChanged();
    }

    // An album opened or closed in the grid belongs to the page it is on. One
    // closed because the page is being left is left to RecordPlaceNow, which
    // has not yet recorded the next page.
    private void RecordOpenAlbum()
    {
        if (_recordPlacePending || !IsShowingAlbumGrid || CurrentPlace() is not { } place)
            return;
        _history.Visit(place);
    }

    private async Task GoToAsync(NavigationPlace? place)
    {
        NotifyHistoryChanged();
        if (place is null || _sidebarItems.FirstOrDefault(place.IsRow) is not { } item)
            return;

        if (place.Artist is { } artist)
            await ShowArtistAsync(artist);
        else if (place.Album is { } album)
            await ShowAlbumAsync(tiles => tiles.FirstOrDefault(t => t.Key == album));
        else
            GoToRow(item, place.Section);
    }

    private void GoToRow(SidebarItem item, string? section)
    {
        SelectedSidebarItem = item;
        if (item.Kind == SidebarItemKind.Settings && Enum.TryParse<SettingsSection>(section, out var shown))
            SettingsPage.Show(shown);
        else if (item.Kind == SidebarItemKind.Device && Enum.TryParse<ServerPageTab>(section, out var tab))
            ServerPage.Tab = tab;
    }

    private void NotifyHistoryChanged()
    {
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
        _goBackCommand?.NotifyCanExecuteChanged();
        _goForwardCommand?.NotifyCanExecuteChanged();
    }
}
