using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Avalonia.Media;
using Avalonia.Threading;

using CommunityToolkit.Mvvm.Input;

using Flower.Logging;
using Flower.Persistence;
using Flower.Services;

using Microsoft.Extensions.Logging;

namespace Flower.ViewModels;

// The settings of this device or of a remote Flower server, for the Settings
// page and the server's page - the difference is entirely which
// ISettingsBackend it was handed.
//
// A server's are a *draft*: edits live here until Save, and Revert drops them.
// Every write there is a request, and one per keystroke is not an option. This
// device's apply as they are changed, and what only a device has is bound
// straight to Device (see ISettingsBackend.Device).
public sealed partial class SettingsViewModel : ViewModelBase
{
    private readonly ISettingsBackend _backend;
    private SettingsSnapshot _snapshot = new();
    private IReadOnlyList<string> _originalPaths = [];

    // False until LoadAsync has populated everything - the iTunes master switch
    // edits the pending paths list as a side effect, which must not happen while
    // merely restoring the persisted state.
    private bool _loaded;

    // appSettings/appSettingsStore are the Logs tab's viewer preferences (font
    // size, minimum level, word wrap) - shared with the app's own Log window,
    // so the two read the way the same person set them up - and where this
    // screen remembers which tab and which log it was left on. Defaulted
    // because not every caller has either: the tests construct this bare, and
    // a bare AppSettings with no store behind it remembers within the session
    // and forgets on exit, which is the right nothing-configured behaviour.
    public SettingsViewModel(
        ISettingsBackend backend,
        AppSettings? appSettings = null,
        AppSettingsStore? appSettingsStore = null,
        ILogger<SettingsViewModel>? logger = null)
    {
        _logger = logger;
        _backend = backend;
        Capabilities = backend.Capabilities;
        _appSettings = appSettings ?? new AppSettings();
        _appSettingsStore = appSettingsStore;
        LogViewer = new LogViewerViewModel(_appSettings, appSettingsStore);
        AiFeatures = new AiFeaturesSettingsViewModel(backend);
        ServerUpdate = new ServerUpdateViewModel(backend);
        PropertyChanged += (_, e) => OnEdited(e.PropertyName);
        AiFeatures.PropertyChanged += (_, e) => OnEdited(e.PropertyName);
    }

    // The server's version, updates and restart (Capabilities.ServerUpdates).
    public ServerUpdateViewModel ServerUpdate { get; }

    // The Semantic audio section (Capabilities.AiFeatures).
    public AiFeaturesSettingsViewModel AiFeatures { get; }

    private readonly AppSettings _appSettings;

    // Null on a screen whose remembered place is not worth persisting - the
    // tests, which have no store to write to and must not touch the
    // developer's real settings.json.
    private readonly AppSettingsStore? _appSettingsStore;

    // This device's settings rather than a server's: only the local backend
    // pairs to anything.
    private bool IsOwnSettings => Capabilities.PairedServerPicker;

    private void PersistPlace()
    {
        if (_appSettingsStore != null)
            _ = _appSettingsStore.SaveAsync(_appSettings);
    }

    // The Logs tab's viewer, the same one the app's Log window uses - see
    // LogViewerViewModel. What differs is only what gets loaded into it: there,
    // this device's live log; here, whichever row of LogSources is selected.
    public LogViewerViewModel LogViewer { get; }

    public ISettingsBackend Backend => _backend;
    public SettingsCapabilities Capabilities { get; }

    public ObservableCollection<LibraryPathRow> LibraryPaths { get; } = [];
    public ObservableCollection<TrustedPeerRow> Devices { get; } = [];

    // The Library tab's "Removed Songs" - see ISettingsBackend.LoadRemovedFilesAsync.
    // Hidden while empty, which it is for anyone who has never removed a song
    // and kept its file.
    public ObservableCollection<RemovedFileRow> RemovedFiles { get; } = [];
    public bool HasRemovedFiles => RemovedFiles.Count > 0;

    // The pending list, which the rows above are a rendering of. Kept separately
    // because the rows carry a song count that has to be recomputed whenever the
    // list changes, and because comparing against _originalPaths on save is a set
    // comparison over plain strings.
    private readonly List<string> _paths = [];

    public bool IsLoaded
    {
        get => _loaded;
        private set => SetProperty(ref _loaded, value);
    }

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        private set => SetProperty(ref _isBusy, value);
    }

    // Shown inline rather than raised as a dialog: every failure reachable from
    // this screen (not an admin, server went away, a folder that cannot be
    // written) is an ordinary outcome of clicking a button, and the panel is
    // rendered in a browser where there is no Window to own a dialog anyway.
    private string? _errorMessage;
    public string? ErrorMessage
    {
        get => _errorMessage;
        private set => SetProperty(ref _errorMessage, value);
    }

    private string? _statusMessage;
    public string? StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    private string _alias = "";
    public string Alias
    {
        get => _alias;
        set => SetProperty(ref _alias, value);
    }

    // The server's icon (ServerIcon): an emoji, saved with everything else on
    // Save, or a picture, which applies the moment it is chosen or removed. The
    // preview beside them shows what Save will leave: an emoji typed wins over
    // the picture, since saving one takes the picture away.
    private string _iconEmoji = "";
    public string IconEmoji
    {
        get => _iconEmoji;
        set
        {
            if (!SetProperty(ref _iconEmoji, value))
                return;
            OnPropertyChanged(nameof(IconPreviewEmoji));
            OnIconPreviewChanged();
        }
    }

    private IImage? _iconPicture;
    public IImage? IconPicture
    {
        get => _iconPicture;
        private set
        {
            if (!SetProperty(ref _iconPicture, value))
                return;
            OnPropertyChanged(nameof(HasIconPicture));
            OnIconPreviewChanged();
        }
    }

    public bool HasIconPicture => IconPicture != null;
    public string IconPreviewEmoji => ServerIcon.CleanEmoji(IconEmoji);
    public bool PreviewsIconEmoji => IconPreviewEmoji.Length > 0;
    public bool PreviewsIconPicture => !PreviewsIconEmoji && HasIconPicture;
    public bool PreviewsNoIcon => !PreviewsIconEmoji && !HasIconPicture;
    public SettingLock IconEmojiLock => LockFor("IconEmoji");

    private void OnIconPreviewChanged()
    {
        OnPropertyChanged(nameof(PreviewsIconEmoji));
        OnPropertyChanged(nameof(PreviewsIconPicture));
        OnPropertyChanged(nameof(PreviewsNoIcon));
    }

    // The picture as drafted: sent, or taken off the server, by Save.
    private byte[]? _newIconPicture;
    private bool _removesIconPicture;
    private IImage? _savedIconPicture;

    private bool IconPictureChanged => _newIconPicture != null || _removesIconPicture;

    // Shrunk here, so what the server gets and what is shown are the same.
    public Task SetIconPictureAsync(byte[] picture) => SetIconPictureAsync(() => Task.FromResult(picture));

    public Task SetIconPictureAsync(Func<Task<byte[]>> read) => RunAsync(async ct =>
    {
        byte[] picture;
        try
        {
            picture = await read();
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Could not read the picture chosen for the server");
            ErrorMessage = "That file couldn't be read.";
            return;
        }

        if (await Task.Run(() => ServerIconPicture.Prepare(picture), ct) is not { } png)
        {
            ErrorMessage = "That file isn't a picture Flower can read.";
            return;
        }

        _newIconPicture = png;
        _removesIconPicture = false;
        IconPicture = ServerIconPicture.Decode(png);
        IconEmoji = "";
    });

    [RelayCommand]
    private void RemoveIconPicture()
    {
        _newIconPicture = null;
        _removesIconPicture = _savedIconPicture != null;
        IconPicture = null;
    }

    private async Task SaveIconPictureAsync(CancellationToken ct)
    {
        if (_newIconPicture is { } png)
            await _backend.SetServerIconAsync(png, ct);
        else if (_removesIconPicture)
            await _backend.RemoveServerIconAsync(ct);
        else
            return;

        _newIconPicture = null;
        _removesIconPicture = false;
        _savedIconPicture = IconPicture;
        RefreshChanges();
    }

    // This device, when these are its own settings - see ISettingsBackend.
    // Device. Null for a server's.
    public MainViewModel? Device => _backend.Device;

    // The track list's album art, for the Presentation tab - see
    // ISettingsBackend.TrackListColumns. Null hides that part of it.
    public Flower.Controls.ColumnManager? TrackListColumns => _backend.TrackListColumns;

    // How the app looks: its theme, where the playback controls sit and the
    // track list's covers. Only for the app's own settings - a server has
    // none of them.
    public bool ShowsPresentation =>
        Capabilities.ThemePicker || Capabilities.PlaybackControlsPicker || TrackListColumns != null;

    // Home's shelves - see AppSettings.HomeContinuePlayingLimit. The panel's
    // boxes are held to these ceilings, and HomeViewModel clamps again.
    public int MaxHomeShelfAlbums => HomeViewModel.MaxAlbumsPerShelf;
    public int MaxHomeRecentlyAddedMonths => HomeViewModel.MaxRecentlyAddedMonths;

    private bool _integrateWithITunes;
    public bool IntegrateWithITunes
    {
        get => _integrateWithITunes;
        set
        {
            if (!SetProperty(ref _integrateWithITunes, value))
                return;

            OnPropertyChanged(nameof(CanSyncFromITunes));
            OnPropertyChanged(nameof(CanSyncPlayCountFromITunes));
            OnPropertyChanged(nameof(CanEditPlayCountSwitch));
            OnPropertyChanged(nameof(CanEditDateAddedSwitch));
            ApplyAppleMusicFolder();
        }
    }

    // Whether the machine being configured - this device, or the server this page
    // administers - actually has a Music.app library to integrate with
    // (SettingsSnapshot.HasMusicAppLibrary says how each one knows). Every switch
    // here is gated on it: they are real, remembered settings, but with no
    // library found there is nothing for them to turn on, and a switch
    // that silently does nothing is worse than one that explains itself (see
    // ITunesUnavailableMessage, shown in its place).
    public bool HasAppleMusicFolder => _snapshot.HasMusicAppLibrary;

    public bool CanIntegrateWithITunes => HasAppleMusicFolder && CanManageLibrary;

    // Whether this machine's Music.app history may be read in here at all:
    // where the library is this machine's own to manage, or - on a device
    // paired to a server - where that server made it an administrator, whose
    // imports go up to the server (SyncRolePolicy.MayImportFromMusicApp).
    // Taking the folder itself in stays CanIntegrateWithITunes's.
    private bool MayImportITunesHistory =>
        HasAppleMusicFolder && (CanManageLibrary || _snapshot.AdministersPairedServer);

    // On a server the two per-track imports only mean anything while the
    // integration as a whole is on. Disabled rather than unchecked, so each keeps
    // whatever had already been chosen for when it is switched back on.
    //
    // The app has no such switch (SettingsCapabilities.ITunesMasterSwitch), so
    // there a Music.app library existing is all it takes - including after a no
    // to the first-run question (ITunesLibraryOffer), which turned both off and
    // is exactly the answer somebody comes here to change.
    //
    // Date Added's switch; play counts have one more condition, below.
    public bool CanSyncFromITunes =>
        MayImportITunesHistory && (IntegrateWithITunes || !Capabilities.ITunesMasterSwitch);

    // Not on a device whose server reads play counts from a Music.app library
    // of its own: those plays are counted there already
    // (SyncRolePolicy.MayImportPlayCountsFromMusicApp).
    public bool CanSyncPlayCountFromITunes =>
        CanSyncFromITunes && !(_snapshot.IsPairedToServer && _snapshot.PairedServerImportsMusicAppPlays);

    public bool ShowsITunesSource => MayImportITunesHistory;

    // The songs themselves, on a device paired to a server - see
    // AppSettings.AddSongsFromMusicApp. Shown to any paired device with a
    // Music.app library, and switchable by an administrator's
    // (SyncRolePolicy.MayAddSongsFromMusicApp), so a guest can see what it
    // is not offered rather than not see it at all. This device's own
    // setting, bound through Device rather than drafted.
    public bool ShowsAddSongsFromMusicApp => Device != null && _snapshot.IsPairedToServer && HasAppleMusicFolder;
    public bool CanAddSongsFromMusicApp => _snapshot.AdministersPairedServer;

    // What the two switches do on a paired device, or why they are off there -
    // the panel's other note (ITunesUnavailableMessage) covers a machine with
    // no Music.app library at all. Null where neither applies.
    public string? ITunesImportNote =>
        !_snapshot.IsPairedToServer || !HasAppleMusicFolder ? null
        : !_snapshot.AdministersPairedServer
            ? "Only an administrator's device can bring Music.app songs and history to the server."
        : _snapshot.PairedServerImportsMusicAppPlays
            ? "Dates added go to the server. Play counts come from the server's own Music.app library."
        : "Play counts and dates added go to the server. With several Macs, it keeps each song's highest Music.app count.";

    public bool ShowsITunesUnavailable => Capabilities.ITunesIntegration && !HasAppleMusicFolder;

    public string ITunesUnavailableMessage =>
        "No iTunes/Music.app library folder could be found" +
        (Capabilities.ServerNetwork ? " on the server." : " on this device.");

    private bool _syncPlayCountFromITunes;
    public bool SyncPlayCountFromITunes
    {
        get => _syncPlayCountFromITunes;
        set => SetProperty(ref _syncPlayCountFromITunes, value);
    }

    private bool _syncDateAddedFromITunes;
    public bool SyncDateAddedFromITunes
    {
        get => _syncDateAddedFromITunes;
        set => SetProperty(ref _syncDateAddedFromITunes, value);
    }

    // This device's Semantic audio section, with Vibe Playlist's and Endless
    // Play's switches - shown wherever there is a server to make
    // them: a paired device, or a browser tab, whose server is its origin.
    // Endless Play is greyed while that server doesn't offer it.
    public bool ShowsAiFeatures => Device != null && _snapshot.PairedServerEndlessPlay != null;

    public bool CanEditEndlessPlay => _snapshot.PairedServerEndlessPlay == true;

    public string? EndlessPlayNote => _snapshot.PairedServerEndlessPlay == false
        ? "Endless Play is off on the server. Its owner can turn it on in its settings."
        : null;

    // ── Words that depend on who is paired ────────────────────────────────

    private static readonly string[] WordedForWhoIsPaired =
    [
        nameof(NameDescription), nameof(CanEditFolders), nameof(ExampleNote), nameof(RemovedSongsNote),
        nameof(ShowsRemovedSongsHere), nameof(ShowsOwnSongPathFormat), nameof(AdvertisedHostPlaceholder),
        nameof(CanEditMusicAppSwitch), nameof(CanEditPlayCountSwitch), nameof(CanEditDateAddedSwitch),
        nameof(ImportFolderFormatLock), nameof(RenameImportsFromTagsLock), nameof(ImportFileNameFormatLock),
        nameof(ShowsMusicApp),
    ];

    public static string VersionTitle { get; } = $"Flower {AppVersion.Display}";

    public string NameDescription => ShowsShareLogs
        ? "The server shows this name in its device list."
        : "A server you pair with shows this name in its device list.";

    public static string PairedFoldersNote { get; } = $"Folders can be added or removed only while {ThisDevice.Name} is not paired.";
    public static string PrivacyNote { get; } = $"Everything that leaves {ThisDevice.Name} is listed in";

    public static string EmojiHint { get; } =
        OperatingSystem.IsMacOS() ? "Press Control-Command-Space to pick one."
        : OperatingSystem.IsWindows() ? "Press Windows-period to pick one."
        : "Type or paste one emoji.";

    public static string TransferDescription { get; } = $"Songs transfer even when {ThisDevice.Name} is not on the local network.";
    public static string ShareNowPlayingDescription { get; } = $"Lets the server's administrators see the song playing on {ThisDevice.Name}.";
    public string AdvertisedHostPlaceholder => PublicOrigin is { Length: > 0 } origin && Uri.TryCreate(origin, UriKind.Absolute, out var uri)
        ? uri.Authority : "host:port";

    // What is hidden, and from whom, for either side's list of removed songs.
    public string RemovedSongsNote => IsOwnSettings
        ? $"These songs are hidden from {ThisDevice.Name}. Their files stay here until you delete them."
        : "These songs are hidden from every device. Their files stay on the server until you delete them.";

    // Beside its server's on that server's page, once there is one.
    public bool ShowsRemovedSongsHere => IsUnpaired && HasRemovedFiles;

    public string ExampleNote => IsOwnSettings
        ? "Songs already in the library stay where they are."
        : "Songs already on the server stay where they are.";

    public bool CanEditFolders => CanManageLibrary && LibraryPathsLock.IsEditable;

    // A device that is neither its server's administrator nor on its own has
    // no use for its Music.app library.
    public bool ShowsMusicApp => HasAppleMusicFolder && (ShowsITunesSource || ShowsAddSongsFromMusicApp);

    public bool CanEditMusicAppSwitch => CanIntegrateWithITunes && IntegrateWithITunesLock.IsEditable;
    public bool CanEditPlayCountSwitch => CanSyncPlayCountFromITunes && SyncPlayCountFromITunesLock.IsEditable;
    public bool CanEditDateAddedSwitch => CanSyncFromITunes && SyncDateAddedFromITunesLock.IsEditable;

    public SettingLock ImportFolderFormatLock => LockFor("ImportFolderFormat");
    public SettingLock RenameImportsFromTagsLock => LockFor("RenameImportsFromTags");
    public SettingLock ImportFileNameFormatLock => LockFor("ImportFileNameFormat");

    // ── Where added songs go (SongPathFormat) ──────────────────────────────

    // A server's always; this device's only where songs can be added to it.
    public bool ShowsSongPathFormat => Device == null || Device.AcceptsDroppedSongs;

    // This device's own format, which a paired one leaves to its server.
    public bool ShowsOwnSongPathFormat => ShowsSongPathFormat && !(Device != null && _snapshot.IsPairedToServer);

    // Not on a paired device, which files by its server's format; nor where
    // the server's configuration sets it (LockFor).
    public bool CanEditSongPathFormat =>
        !(Device != null && _snapshot.IsPairedToServer)
        && LockFor("ImportFolderFormat").IsEditable
        && LockFor("RenameImportsFromTags").IsEditable
        && LockFor("ImportFileNameFormat").IsEditable;

    public bool CanEditSongFileNameFormat => CanEditSongPathFormat && RenamesSongsFromTags;

    public string? SongPathFormatNote => Device != null && _snapshot.IsPairedToServer
        ? "The server decides where added songs are filed."
        : null;

    private string _songFolderFormat = "";
    public string SongFolderFormat
    {
        get => _songFolderFormat;
        set
        {
            if (SetProperty(ref _songFolderFormat, value ?? ""))
                OnPropertyChanged(nameof(SongPathExample));
        }
    }

    private bool _renamesSongsFromTags;
    public bool RenamesSongsFromTags
    {
        get => _renamesSongsFromTags;
        set
        {
            if (!SetProperty(ref _renamesSongsFromTags, value))
                return;
            OnPropertyChanged(nameof(SongPathExample));
            OnPropertyChanged(nameof(CanEditSongFileNameFormat));
        }
    }

    private string _songFileNameFormat = "";
    public string SongFileNameFormat
    {
        get => _songFileNameFormat;
        set
        {
            if (SetProperty(ref _songFileNameFormat, value ?? ""))
                OnPropertyChanged(nameof(SongPathExample));
        }
    }

    // What the formats make of a made-up song, shown under them.
    public string SongPathExample =>
        new SongPathFormat(SongFolderFormat, RenamesSongsFromTags ? SongFileNameFormat : null).Example();

    public static string SongFormatTags { get; } =
        "Tags: " + string.Join(", ", SongPathFormat.TagNames.Select(t => "{" + t + "}"))
        + ". \"/\" starts a folder; text in [ ] is left out when a tag in it is empty.";

    private string _advertisedHost = "";
    public string AdvertisedHost
    {
        get => _advertisedHost;
        set => SetProperty(ref _advertisedHost, value);
    }

    private bool _advertiseOnLan = true;
    public bool AdvertiseOnLan
    {
        get => _advertiseOnLan;
        set => SetProperty(ref _advertiseOnLan, value);
    }

    private bool _trustTailscaleRange = true;
    public bool TrustTailscaleRange
    {
        get => _trustTailscaleRange;
        set => SetProperty(ref _trustTailscaleRange, value);
    }

    // Off by default and deliberately blunt about what it does: with this on,
    // the only thing between the library and the open internet is the signature
    // check on every route that matters. See FlowerServerOptions
    // .AllowPublicAccess, and docs/OPEN-INTERNET-REVIEW.md for the read-through
    // that decided this was survivable.
    private bool _allowPublicAccess;
    public bool AllowPublicAccess
    {
        get => _allowPublicAccess;
        set => SetProperty(ref _allowPublicAccess, value);
    }

    // One CIDR per line. A list control for four rarely-touched strings would be
    // more chrome than content, and this is a field an operator pastes into.
    private string _allowedCidrsText = "";
    public string AllowedCidrsText
    {
        get => _allowedCidrsText;
        set => SetProperty(ref _allowedCidrsText, value);
    }

    private string _pairingCode = "";
    public string PairingCode
    {
        get => _pairingCode;
        private set => SetProperty(ref _pairingCode, value);
    }

    // The same code as a flower:// link, which additionally names this
    // server's fingerprint. Shown next to the bare code rather than instead of
    // it: a code is what gets read down a phone line, but a device handed the
    // link can check it reached the server the link came from, and a device
    // handed five characters cannot - see PairingEntry.
    private string _pairingInvite = "";
    public string PairingInvite
    {
        get => _pairingInvite;
        private set => SetProperty(ref _pairingInvite, value);
    }

    public string DataDirectory => _snapshot.DataDirectory;

    // This server's identity, shown so it can be read off against what a paired
    // device says it pinned. The device can display what it trusts but cannot
    // vouch for it - only the machine itself can, and only over a channel that
    // is not the connection being checked, which is to say a screen a person is
    // looking at. See PeerSyncCoordinator.PairedServerPinnedFingerprint.
    public string? Fingerprint => _snapshot.Fingerprint;
    public bool HasFingerprint => !string.IsNullOrEmpty(_snapshot.Fingerprint);
    public string ITunesLibraryDescription => _snapshot.ITunesLibraryDescription;

    // Read-only, one row per origin, by form. An operator deciding what to type into a
    // client that cannot discover the server needs them in front of them.
    public IReadOnlyList<ServerAddressGroup> AddressGroups => ServerAddressGroup.From(_snapshot.Addresses);
    public bool HasAddresses => _snapshot.Addresses.Count > 0;

    // Sits under the switch that opens this server to the internet, because it
    // is what that switch is about: the addresses listed on the General tab are
    // all inside-the-house ones, and none of them is what a phone off the LAN
    // would dial. Read-only, and absent rather than apologetic when there is no
    // answer - see SettingsSnapshot.PublicAddress.
    // The bare address, with the sentence around it left to the view - it reads
    // as prose plus one value to copy, and gluing them together would make the
    // whole line monospace or the address unselectable on its own.
    public string PublicAddressDisplay => _snapshot.PublicAddress ?? "";

    public bool HasPublicAddress => _snapshot.PublicAddress is { Length: > 0 };

    // Whether the address the server advertises from outside led back to it -
    // see PublicReachability on the server. Shown under the public address as
    // a check mark or a warning, and not at all when the server advertises no
    // such address (door shut, or an advertised address of its own).
    // One per server setting the page edits: greyed out, with the reason under
    // it, when something the page cannot change sets it - an environment
    // variable in a compose file, say. Keyed by the FlowerServerOptions names
    // the server reports them under.
    public SettingLock AliasLock => LockFor("Alias");
    public SettingLock AdvertisedHostLock => LockFor("AdvertisedHost");
    public SettingLock AdvertiseOnLanLock => LockFor("AdvertiseOnLan");
    public SettingLock TrustTailscaleRangeLock => LockFor("TrustTailscaleRange");
    public SettingLock AllowedCidrsLock => LockFor("AllowedCidrs");
    public SettingLock LibraryPathsLock => LockFor("LibraryPaths");
    public SettingLock IntegrateWithITunesLock => LockFor("IntegrateWithITunes");
    public SettingLock SyncPlayCountFromITunesLock => LockFor("SyncPlayCountFromITunes");
    public SettingLock SyncDateAddedFromITunesLock => LockFor("SyncDateAddedFromITunes");
    public SettingLock AllowPublicAccessLock => LockFor("AllowPublicAccess");

    private SettingLock LockFor(string setting) =>
        _snapshot.Overridden.TryGetValue(setting, out var source) ? new SettingLock(source) : SettingLock.None;

    public bool HasAdvertisedAs => _snapshot.AdvertisedAs is { Length: > 0 };

    public string AdvertisedAsMessage =>
        $"Another server on this network is already called \"{_snapshot.Alias}\", so this one appears as \"{_snapshot.AdvertisedAs}\". Choose another name to tell them apart.";

    public bool HasPublicReachability => _snapshot.PublicOrigin is { Length: > 0 };

    public bool IsPubliclyReachable => _snapshot.PublicReachability == "Reachable";

    public bool IsPubliclyUnreachable => HasPublicReachability && !IsPubliclyReachable;

    public string? PublicOrigin => _snapshot.PublicOrigin;

    // Whether the server, as saved, answers the internet.
    public bool AcceptsInternet => _snapshot.AllowPublicAccess;

    public string PublicReachabilityMessage => _snapshot.PublicReachability switch
    {
        "Reachable" => $"{_snapshot.PublicOrigin} led back to the server.",
        "OtherServerAnswered" =>
            $"Something other than the server answered at {_snapshot.PublicOrigin}. Check that your router forwards that port to it.",
        _ =>
            $"Nothing answered at {_snapshot.PublicOrigin}. Check that your router forwards that port to the server. Some routers cannot connect back to themselves, so try from a phone off Wi-Fi.",
    };

    public string? Version => _snapshot.Version;

    // This device with no server, whose Settings then offer one to pair with.
    public bool IsUnpaired => IsOwnSettings && !_snapshot.IsPairedToServer;

    // See SettingsSnapshot.IsPairedToServer. A server always manages its own
    // library; a device that pairs to one stops managing its own the moment it
    // does, because from then on the library is synced in rather than curated.
    public bool CanManageLibrary =>
        !Capabilities.PairedServerPicker || !_snapshot.IsPairedToServer;

    // Logs go to the paired server, so with none there is nothing to switch.
    public bool ShowsShareLogs => Capabilities.PairedServerPicker && _snapshot.IsPairedToServer;

    public bool HasDevices => Devices.Count > 0;

    public async Task LoadAsync(CancellationToken ct = default)
    {
        IsBusy = true;
        try
        {
            var snapshot = await _backend.LoadAsync(ct);
            if (!HasChanges)
                _snapshot = snapshot;

            // Something changed and not saved outlives a refresh of the rest.
            if (!HasChanges)
            {
                if (Capabilities.ServerIconPicker)
                    _savedIconPicture = _snapshot.HasIconPicture ? ServerIconPicture.Decode(await _backend.LoadServerIconAsync(ct)) : null;
                ShowSaved();
            }

            OnPropertyChanged(nameof(DataDirectory));
            OnPropertyChanged(nameof(AddressGroups));
            OnPropertyChanged(nameof(HasAddresses));
            OnPropertyChanged(nameof(PublicAddressDisplay));
            OnPropertyChanged(nameof(HasPublicAddress));
            OnPropertyChanged(nameof(AliasLock));
            OnPropertyChanged(nameof(IconEmojiLock));
            OnPropertyChanged(nameof(AdvertisedHostLock));
            OnPropertyChanged(nameof(AdvertiseOnLanLock));
            OnPropertyChanged(nameof(TrustTailscaleRangeLock));
            OnPropertyChanged(nameof(AllowedCidrsLock));
            OnPropertyChanged(nameof(LibraryPathsLock));
            OnPropertyChanged(nameof(IntegrateWithITunesLock));
            OnPropertyChanged(nameof(SyncPlayCountFromITunesLock));
            OnPropertyChanged(nameof(SyncDateAddedFromITunesLock));
            OnPropertyChanged(nameof(AllowPublicAccessLock));
            OnPropertyChanged(nameof(Fingerprint));
            OnPropertyChanged(nameof(Version));
            OnPropertyChanged(nameof(IsUnpaired));
            OnPropertyChanged(nameof(ShowsAiFeatures));
            OnPropertyChanged(nameof(CanEditEndlessPlay));
            OnPropertyChanged(nameof(EndlessPlayNote));
            OnPropertyChanged(nameof(HasAdvertisedAs));
            OnPropertyChanged(nameof(AdvertisedAsMessage));
            OnPropertyChanged(nameof(HasPublicReachability));
            OnPropertyChanged(nameof(PublicOrigin));
            OnPropertyChanged(nameof(AcceptsInternet));
            OnPropertyChanged(nameof(IsPubliclyReachable));
            OnPropertyChanged(nameof(IsPubliclyUnreachable));
            OnPropertyChanged(nameof(PublicReachabilityMessage));
            OnPropertyChanged(nameof(ITunesLibraryDescription));
            OnPropertyChanged(nameof(CanManageLibrary));
            OnPropertyChanged(nameof(ShowsShareLogs));
            OnPropertyChanged(nameof(HasAppleMusicFolder));
            OnPropertyChanged(nameof(CanIntegrateWithITunes));
            OnPropertyChanged(nameof(CanSyncFromITunes));
            OnPropertyChanged(nameof(CanSyncPlayCountFromITunes));
            OnPropertyChanged(nameof(ShowsITunesSource));
            OnPropertyChanged(nameof(ShowsAddSongsFromMusicApp));
            OnPropertyChanged(nameof(CanAddSongsFromMusicApp));
            OnPropertyChanged(nameof(ITunesImportNote));
            OnPropertyChanged(nameof(ShowsITunesUnavailable));
            OnPropertyChanged(nameof(ITunesUnavailableMessage));
            OnPropertyChanged(nameof(ShowsSongPathFormat));
            OnPropertyChanged(nameof(CanEditSongPathFormat));
            OnPropertyChanged(nameof(CanEditSongFileNameFormat));
            OnPropertyChanged(nameof(SongPathFormatNote));
            foreach (var worded in WordedForWhoIsPaired)
                OnPropertyChanged(worded);

            // Only ask a backend that actually has a roster. LocalSettingsBackend
            // throws NotSupportedException from LoadDevicesAsync (a client
            // approves nobody), and that throw used to be caught below as a
            // failure - painting the red error line under every tab of this
            // device's own settings, and leaving IsLoaded false so the iTunes
            // switch's ApplyAppleMusicFolder side effect never armed.
            if (Capabilities.TrustedDevices)
                await RefreshDevicesAsync(ct);

            await RefreshRemovedFilesAsync(ct);
            await AiFeatures.RefreshAsync(ct);
            await RefreshLibraryStatusAsync(ct);
            _ = ServerUpdate.LoadAsync(ct);

            IsLoaded = true;
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ── The server's library, as it stands ────────────────────────────────

    private AdminLibraryStatusDto? _libraryStatus;

    public bool HasLibraryStatus => _libraryStatus != null;

    public string SongCountText => _libraryStatus switch
    {
        null => "",
        { TrackCount: 1 } => "1 song",
        { TrackCount: var count } => $"{count:N0} songs",
    };

    // For the footer of the server's folders.
    public string LibraryStatusText => $"{SongCountText} · {LastScanText}";

    public string LastScanText => _libraryStatus switch
    {
        { Rescanning: true, SongsScanned: { } done, SongsToScan: > 0 and { } total } => $"Scanning: {done:N0} of {total:N0}",
        { Rescanning: true } => "Scanning now",
        { LastError: { Length: > 0 } } => "The last scan failed",
        { LastCompletedAt: { } at } => $"Scanned {SpokenTime.On(at, DateTimeOffset.Now)}",
        _ => "Not scanned yet",
    };

    // Best effort: these lines are left out rather than the page failed.
    private async Task RefreshLibraryStatusAsync(CancellationToken ct = default)
    {
        if (!Capabilities.ServerNetwork)
            return;

        try
        {
            _libraryStatus = await _backend.GetLibraryStatusAsync(ct);
        }
        catch (Exception ex) when (!ServerFailure.IsCancelled(ex))
        {
            _logger?.LogDebug(ex, "Could not read how the server's library stands");
        }

        OnPropertyChanged(nameof(HasLibraryStatus));
        OnPropertyChanged(nameof(SongCountText));
        OnPropertyChanged(nameof(LastScanText));
        OnPropertyChanged(nameof(LibraryStatusText));
    }

    // What changes by itself on the server's page while it is looked at: its
    // devices, what they play, and its library. Says nothing of a failure,
    // which on a timer is one dropped request.
    public async Task RefreshLiveAsync(CancellationToken ct = default)
    {
        try
        {
            if (Capabilities.TrustedDevices)
                await RefreshDevicesAsync(ct);
            await RefreshLibraryStatusAsync(ct);
        }
        catch (Exception ex) when (!ServerFailure.IsCancelled(ex))
        {
            _logger?.LogDebug(ex, "Could not refresh the server's page");
        }
    }

    private void ShowSaved()
    {
        _isShowingSaved = true;
        try
        {
            Alias = _snapshot.Alias;
            IconEmoji = _snapshot.IconEmoji;
            _newIconPicture = null;
            _removesIconPicture = false;
            IconPicture = _savedIconPicture;
            IntegrateWithITunes = _snapshot.IntegrateWithITunes;
            SyncPlayCountFromITunes = _snapshot.SyncPlayCountFromITunes;
            SyncDateAddedFromITunes = _snapshot.SyncDateAddedFromITunes;
            AdvertisedHost = _snapshot.AdvertisedHost;
            AdvertiseOnLan = _snapshot.AdvertiseOnLan;
            TrustTailscaleRange = _snapshot.TrustTailscaleRange;
            AllowPublicAccess = _snapshot.AllowPublicAccess;
            AiFeatures.Load(_snapshot);
            AllowedCidrsText = string.Join(Environment.NewLine, _snapshot.AllowedCidrs);
            SongFolderFormat = _snapshot.ImportFolderFormat;
            RenamesSongsFromTags = _snapshot.RenameImportsFromTags;
            SongFileNameFormat = _snapshot.ImportFileNameFormat;

            _paths.Clear();
            _paths.AddRange(_snapshot.LibraryPaths);
            _originalPaths = _snapshot.LibraryPaths.ToList();
            RefreshPathRows();
        }
        finally
        {
            _isShowingSaved = false;
        }

        _saved = BuildDraft();
        RefreshChanges();
    }

    // ── What is changed and not saved ─────────────────────────────────────
    //
    // This device's settings apply as they are changed (ApplySoon). A server's
    // are a draft, compared here with what it last said, for the page to say
    // how many differ and offer Revert and Save.

    private SettingsDraft? _saved;
    private bool _isShowingSaved;
    private IReadOnlyList<string> _changes = [];

    // By SettingsDraft's own names.
    private static readonly Dictionary<string, Func<SettingsDraft, object>> DraftedSettings = new()
    {
        [nameof(SettingsDraft.Alias)] = d => d.Alias.Trim(),
        [nameof(SettingsDraft.IconEmoji)] = d => d.IconEmoji,
        [nameof(SettingsDraft.LibraryPaths)] = d => string.Join('\n', d.LibraryPaths),
        [nameof(SettingsDraft.IntegrateWithITunes)] = d => d.IntegrateWithITunes,
        [nameof(SettingsDraft.SyncPlayCountFromITunes)] = d => d.SyncPlayCountFromITunes,
        [nameof(SettingsDraft.SyncDateAddedFromITunes)] = d => d.SyncDateAddedFromITunes,
        [nameof(SettingsDraft.AdvertisedHost)] = d => d.AdvertisedHost.Trim(),
        [nameof(SettingsDraft.AdvertiseOnLan)] = d => d.AdvertiseOnLan,
        [nameof(SettingsDraft.TrustTailscaleRange)] = d => d.TrustTailscaleRange,
        [nameof(SettingsDraft.AllowedCidrs)] = d => string.Join('\n', d.AllowedCidrs),
        [nameof(SettingsDraft.AllowPublicAccess)] = d => d.AllowPublicAccess,
        [nameof(SettingsDraft.VibeEnabled)] = d => d.VibeEnabled,
        [nameof(SettingsDraft.EndlessPlayEnabled)] = d => d.EndlessPlayEnabled,
        [nameof(SettingsDraft.VibeClipsPerSong)] = d => d.VibeClipsPerSong,
        [nameof(SettingsDraft.ImportFolderFormat)] = d => d.ImportFolderFormat,
        [nameof(SettingsDraft.RenameImportsFromTags)] = d => d.RenameImportsFromTags,
        [nameof(SettingsDraft.ImportFileNameFormat)] = d => d.ImportFileNameFormat,
    };

    // The properties here and on AiFeatures that hold one of those.
    private static readonly HashSet<string> EditedProperties =
    [
        nameof(Alias), nameof(IconEmoji), nameof(IconPicture), nameof(IntegrateWithITunes), nameof(SyncPlayCountFromITunes),
        nameof(SyncDateAddedFromITunes), nameof(AdvertisedHost), nameof(AdvertiseOnLan), nameof(TrustTailscaleRange),
        nameof(AllowPublicAccess), nameof(AllowedCidrsText), nameof(SongFolderFormat), nameof(RenamesSongsFromTags),
        nameof(SongFileNameFormat), nameof(AiFeaturesSettingsViewModel.VibeEnabled),
        nameof(AiFeaturesSettingsViewModel.EndlessPlayEnabled), nameof(AiFeaturesSettingsViewModel.ClipsPerSong),
    ];

    // Typed rather than picked, so applied once the typing pauses.
    private static readonly HashSet<string> TypedProperties =
        [nameof(Alias), nameof(SongFolderFormat), nameof(SongFileNameFormat)];

    public bool HasChanges => _changes.Count > 0;

    public string ChangesText => _changes.Count == 1 ? "1 change not saved" : $"{_changes.Count} changes not saved";

    // For a text box to mark itself with, where a switch shows its own state.
    public bool IsAliasChanged => _changes.Contains(nameof(SettingsDraft.Alias));
    public bool IsAdvertisedHostChanged => _changes.Contains(nameof(SettingsDraft.AdvertisedHost));
    public bool AreAllowedCidrsChanged => _changes.Contains(nameof(SettingsDraft.AllowedCidrs));
    public bool IsSongFolderFormatChanged => _changes.Contains(nameof(SettingsDraft.ImportFolderFormat));
    public bool IsSongFileNameFormatChanged => _changes.Contains(nameof(SettingsDraft.ImportFileNameFormat));

    private void OnEdited(string? property)
    {
        if (_isShowingSaved || _saved == null || property == null || !EditedProperties.Contains(property))
            return;

        if (IsOwnSettings)
            ApplySoon(TypedProperties.Contains(property));
        else
            RefreshChanges();
    }

    private List<string> ChangesIn(SettingsDraft draft)
    {
        var changes = DraftedSettings.Where(s => _saved == null || !s.Value(draft).Equals(s.Value(_saved))).Select(s => s.Key).ToList();
        if (IconPictureChanged && !changes.Contains(nameof(SettingsDraft.IconEmoji)))
            changes.Add(nameof(SettingsDraft.IconEmoji));
        return changes;
    }

    private void RefreshChanges()
    {
        if (IsOwnSettings || _saved == null)
            return;

        var changes = ChangesIn(BuildDraft());
        if (changes.SequenceEqual(_changes))
            return;

        _changes = changes;
        OnPropertyChanged(nameof(HasChanges));
        OnPropertyChanged(nameof(ChangesText));
        OnPropertyChanged(nameof(IsAliasChanged));
        OnPropertyChanged(nameof(IsAdvertisedHostChanged));
        OnPropertyChanged(nameof(AreAllowedCidrsChanged));
        OnPropertyChanged(nameof(IsSongFolderFormatChanged));
        OnPropertyChanged(nameof(IsSongFileNameFormatChanged));
    }

    [RelayCommand]
    private void Revert()
    {
        ErrorMessage = null;
        ShowSaved();
    }

    [RelayCommand]
    private Task SaveChangesAsync() => SaveAsync();

    // How long typing has to pause before it is applied.
    private static readonly TimeSpan TypingPause = TimeSpan.FromMilliseconds(700);

    private int _applyRequest;
    private bool _applyPending;

    private async void ApplySoon(bool typed)
    {
        var request = ++_applyRequest;
        _applyPending = true;
        if (typed)
            await Task.Delay(TypingPause);
        if (request == _applyRequest)
            await ApplyPendingAsync();
    }

    // Applies what was typed without waiting for the pause: the page is going.
    public Task ApplyPendingAsync()
    {
        if (!_applyPending)
            return Task.CompletedTask;

        _applyPending = false;
        return SaveAsync();
    }

    private SettingsDraft BuildDraft() => new()
    {
        Alias = Alias,
        IconEmoji = ServerIcon.CleanEmoji(IconEmoji),
        LibraryPaths = _paths.ToList(),
        LibraryPathsChanged = !_paths.ToHashSet(PathsFor(_paths).RootComparer).SetEquals(_originalPaths),
        IntegrateWithITunes = IntegrateWithITunes,
        SyncPlayCountFromITunes = SyncPlayCountFromITunes,
        SyncDateAddedFromITunes = SyncDateAddedFromITunes,
        AdvertisedHost = AdvertisedHost,
        AdvertiseOnLan = AdvertiseOnLan,
        TrustTailscaleRange = TrustTailscaleRange,
        AllowPublicAccess = AllowPublicAccess,
        VibeEnabled = AiFeatures.VibeEnabled,
        EndlessPlayEnabled = AiFeatures.EndlessPlayEnabled,
        VibeClipsPerSong = AiFeatures.ClipsPerSong,
        ImportFolderFormat = SongFolderFormat,
        RenameImportsFromTags = RenamesSongsFromTags,
        ImportFileNameFormat = SongFileNameFormat,
        AllowedCidrs = ParseCidrs(),
    };

    // One save at a time: two switches flicked in a row are two of them.
    private readonly SemaphoreSlim _saving = new(1, 1);

    public async Task<bool> SaveAsync(CancellationToken ct = default)
    {
        await _saving.WaitAsync(ct);
        IsBusy = true;
        ErrorMessage = null;
        try
        {
            var draft = BuildDraft();
            draft = draft with { Changed = ChangesIn(draft) };
            StatusMessage = await _backend.SaveAsync(draft, ct);
            _saved = draft;
            _originalPaths = draft.LibraryPaths;
            await SaveIconPictureAsync(ct);
            RefreshChanges();
            AiFeatures.Saved();
            await AiFeatures.RefreshAsync(ct);

            // What the server makes of it: an address opened to the internet
            // is only checked once the setting is in.
            if (!IsOwnSettings && !HasChanges)
                await LoadAsync(ct);
            return true;
        }
        catch (Exception ex)
        {
            Fail(ex);
            return false;
        }
        finally
        {
            IsBusy = false;
            _saving.Release();
        }
    }


    private PathRules PathsFor(IEnumerable<string> paths) =>
        IsOwnSettings ? PathRules.For(paths) : _snapshot.Paths;

    public void AddLibraryPath(string path)
    {
        if (_paths.Contains(path, PathsFor(_paths.Append(path)).RootComparer))
            return;

        _paths.Add(path);
        OnPathsEdited();
    }

    private void OnPathsEdited()
    {
        RefreshPathRows();
        if (IsOwnSettings)
            ApplySoon(typed: false);
        else
            RefreshChanges();
    }

    [RelayCommand]
    private void RemoveLibraryPath(LibraryPathRow? row)
    {
        if (row is null or { IsFlowers: true })
            return;

        _paths.RemoveAll(p => PathsFor(_paths).RootComparer.Equals(p, row.Path));
        OnPathsEdited();
    }

    [RelayCommand]
    private async Task RescanAsync()
    {
        await RunAsync(async ct =>
        {
            await _backend.RescanAsync(ct);
            StatusMessage = "Scanning the library folders.";
            await RefreshLibraryStatusAsync(ct);
        });
    }

    // Straight away rather than on Save, like Forget: it is
    // an action on the library, not a setting waiting to be committed.
    [RelayCommand]
    private Task RestoreRemovedFileAsync(RemovedFileRow? row) =>
        row == null ? Task.CompletedTask : RestoreRemovedFilesAsync([row.Path]);

    // The removed songs only. A replaced file put back takes its song's new
    // file out again, which is a choice about one song at a time.
    [RelayCommand]
    private Task RestoreAllRemovedFilesAsync() =>
        RestoreRemovedFilesAsync(RemovedFiles.Where(r => !r.IsReplaced).Select(r => r.Path).ToList());

    public bool CanRestoreAllRemovedFiles => RemovedFiles.Any(r => !r.IsReplaced);

    private Task RestoreRemovedFilesAsync(IReadOnlyList<string> paths) => RunAsync(async ct =>
    {
        if (paths.Count == 0)
            return;

        var message = await _backend.RestoreRemovedFilesAsync(paths, ct);
        await RefreshRemovedFilesAsync(ct);
        StatusMessage = message;
    });

    // Every file on the list, deleted from disk for good - the library's
    // manual clean-up. All of them or none: the list is what "no longer in
    // the library" means, and a song worth keeping is one to Restore first.
    //
    // Two presses. The first only arms it and rewrites the button to say what
    // the second will do, because this is the one thing on the screen that
    // cannot be taken back, and it sits beside a button that looks just like
    // it. A press rather than a dialog so it works the same in a window, on a
    // phone and in a browser tab, which is three places this panel is shown.
    private bool _deleteRemovedFilesArmed;

    public string DeleteRemovedFilesLabel => !_deleteRemovedFilesArmed
        ? "Delete files…"
        : RemovedFiles.Count == 1 ? "Delete 1 file for good?" : $"Delete {RemovedFiles.Count} files for good?";

    private void DisarmDeleteRemovedFiles()
    {
        _deleteRemovedFilesArmed = false;
        OnPropertyChanged(nameof(DeleteRemovedFilesLabel));
    }

    [RelayCommand]
    private Task DeleteAllRemovedFilesAsync()
    {
        if (!_deleteRemovedFilesArmed)
        {
            _deleteRemovedFilesArmed = RemovedFiles.Count > 0;
            OnPropertyChanged(nameof(DeleteRemovedFilesLabel));
            return Task.CompletedTask;
        }

        return RunAsync(async ct =>
        {
            var paths = RemovedFiles.Select(r => r.Path).ToList();
            var message = await _backend.DeleteRemovedFilesAsync(paths, ct);
            await RefreshRemovedFilesAsync(ct);
            StatusMessage = message;
        });
    }

    public async Task RefreshRemovedFilesAsync(CancellationToken ct = default)
    {
        RemovedFiles.Clear();
        foreach (var row in await _backend.LoadRemovedFilesAsync(ct))
            RemovedFiles.Add(row);
        OnPropertyChanged(nameof(HasRemovedFiles));
        OnPropertyChanged(nameof(ShowsRemovedSongsHere));
        OnPropertyChanged(nameof(CanRestoreAllRemovedFiles));
        DisarmDeleteRemovedFiles();
    }

    // What the code on screen grants, or the next one when there is none. A
    // listener's unless asked for otherwise, each time: one left on would turn
    // the next guest into an administrator.
    private bool _pairingCodeGrantsAdmin;
    public bool PairingCodeGrantsAdmin
    {
        get => _pairingCodeGrantsAdmin;
        set
        {
            if (!SetProperty(ref _pairingCodeGrantsAdmin, value))
                return;
            OnPropertyChanged(nameof(InviteGrantsText));
            OnPropertyChanged(nameof(InviteGrantsActionText));
        }
    }

    public string InviteGrantsText => PairingCodeGrantsAdmin
        ? "Can also change settings and manage devices"
        : "Can listen and keep its own playlists";

    public string InviteGrantsActionText => PairingCodeGrantsAdmin ? "Make listener" : "Make administrator";

    // A code already made grants what it was made for, so it leaves the screen.
    // Making the other kind is a press of its own.
    [RelayCommand]
    private void ToggleInviteGrants()
    {
        PairingCode = PairingInvite = "";
        PairingCodeGrantsAdmin = !PairingCodeGrantsAdmin;
    }

    // For the next person, the last code being used or expired.
    [RelayCommand]
    private Task IssueAnotherPairingCodeAsync()
    {
        PairingCode = PairingInvite = "";
        PairingCodeGrantsAdmin = false;
        return IssuePairingCodeAsync();
    }

    [RelayCommand]
    private Task IssuePairingCodeAsync() => RunAsync(async ct =>
    {
        var grantsAdmin = PairingCodeGrantsAdmin;
        (PairingCode, PairingInvite) = await _backend.IssuePairingCodeAsync(grantsAdmin, ct);
    });

    [RelayCommand]
    private Task ForgetDeviceAsync(TrustedPeerRow? device) => RunAsync(async ct =>
    {
        if (device == null)
            return;

        await _backend.ForgetDeviceAsync(device, ct);
        await RefreshDevicesAsync(ct);
    });

    // Which logs the Logs tab can show: the server's own, then one row per
    // device on its roster. Rebuilt from that roster whenever it is loaded, so
    // the two cannot disagree about who exists.
    public ObservableCollection<LogSourceRow> LogSources { get; } = [];

    private LogSourceRow? _selectedLogSource;
    public LogSourceRow? SelectedLogSource
    {
        get => _selectedLogSource;
        set
        {
            if (!SetProperty(ref _selectedLogSource, value))
                return;

            // Only a real row is remembered. The list is cleared and rebuilt on
            // every roster load, and a bound ListBox pushes null back through
            // here while that happens - remembering that would wipe the reader's
            // choice a moment before RefreshDevicesAsync restores it.
            if (value != null)
                RememberedLogSource = value.Fingerprint ?? "";

            _ = RefreshLogAsync();
        }
    }

    // The fingerprint of the log source last looked at, or "" for the server's
    // own log - see AppSettings.ServerSettingsLogSource. Only meaningful on a
    // server's screen; the app's own settings have no Logs tab.
    private string RememberedLogSource
    {
        get => _appSettings.ServerSettingsLogSource;
        set
        {
            if (_appSettings.ServerSettingsLogSource == value)
                return;
            _appSettings.ServerSettingsLogSource = value;
            PersistPlace();
        }
    }

    // Guards against a slow fetch for a row the user has already moved away
    // from painting its lines under a different name - the same stale-response
    // problem PeerLibraryViewModel solves with its own _requestId, and the one
    // failure here that would actively mislead rather than merely annoy.
    private int _logRequestId;

    // A busy client can produce tens of thousands of diagnostic lines in the
    // seven days ClientLogStore retains. Ask for the whole practical window;
    // the server still applies this as a hard ceiling to the response.
    private const int LogLimit = 100_000;

    // How often the tab re-asks while it is the one on screen. A log is read to
    // watch something happen - starting a rescan, pairing a phone, chasing an
    // error that is being reproduced right now - and a pane that only moves when
    // the reader remembers to press Refresh is the wrong shape for that. Two
    // seconds is under the threshold where a line feels late, and the server's
    // own log is answered from memory as a delta (see LoadLogAsync's
    // afterSequence), so a tick that finds nothing costs one small 200.
    private static readonly TimeSpan LogPollInterval = TimeSpan.FromSeconds(2);

    // Only ticks while the Logs tab is actually showing - see SetLogTabActive.
    // Created lazily rather than in the constructor because a DispatcherTimer
    // needs a Dispatcher, and most of the things that construct this ViewModel
    // (the local backend, the tests) never open a Logs tab at all.
    private DispatcherTimer? _logPollTimer;

    // Guards a slow tick against the next one landing on top of it.
    private bool _logPollInFlight;

    // Cursor into the server's own log numbering: what the viewer has already
    // been shown. Reset by a full read, advanced by every tick.
    private long _logSequence = InMemoryLogStore.BeforeFirstSequence;

    // How many entries the device snapshot on screen had. A device's log is not
    // sequenced - it is a merged file history the device re-pushes at the end of
    // each sync - so "has it changed" is answered by its size, and a change
    // re-renders the whole thing rather than appending to it.
    private int _deviceLogCount;

    // False while the pane is showing a placeholder rather than log lines, so a
    // tick that finally finds something replaces the sentence instead of
    // appending its first line underneath it.
    private bool _logHasContent;

    // Called by ServerPageViewModel as the Logs tab comes and goes (including
    // the page itself being left). Polling a server every two seconds for a
    // pane nobody is looking at would be pure waste, and on a browser tab
    // administering a remote server it would also be the only traffic left once
    // the reader moved on.
    public void SetLogTabActive(bool active)
    {
        if (!Capabilities.Log)
            return;

        if (!active)
        {
            _logPollTimer?.Stop();
            return;
        }

        if (_logPollTimer == null)
        {
            _logPollTimer = new DispatcherTimer { Interval = LogPollInterval };
            _logPollTimer.Tick += OnLogPollTick;
        }

        _logPollTimer.Start();
    }

    private async void OnLogPollTick(object? sender, EventArgs e)
    {
        if (_logPollInFlight)
            return;

        _logPollInFlight = true;
        try
        {
            await FollowLogAsync();
        }
        finally
        {
            _logPollInFlight = false;
        }
    }

    // One poll: whatever has been logged since the last look, appended to what
    // is already on screen. Public because it is also the whole of what the
    // timer does, and a test that had to wait out real two-second ticks to
    // observe it would be testing DispatcherTimer rather than this.
    public Task FollowLogAsync() => ReadLogAsync(fromScratch: false);

    [RelayCommand]
    private Task RefreshLogAsync() => ReadLogAsync(fromScratch: true);

    // fromScratch is the difference between the reader asking (a new selection,
    // the Refresh button) and the poll asking: the first says "(loading...)",
    // starts the cursor over and repaints the pane whatever comes back, while
    // the second is silent about everything - including failures, which on a
    // two-second timer are far more likely to be one dropped request than
    // anything the reader needs a sentence about.
    private async Task ReadLogAsync(bool fromScratch)
    {
        var source = SelectedLogSource;

        if (fromScratch)
        {
            _logSequence = InMemoryLogStore.BeforeFirstSequence;
            _deviceLogCount = 0;
            _logHasContent = false;
            _logRequestId++;
        }

        var requestId = _logRequestId;

        if (source == null)
        {
            if (fromScratch)
                ShowLogPlaceholder("(nothing selected)");
            return;
        }

        if (fromScratch)
            ShowLogPlaceholder("(loading...)");

        // Deliberately not RunAsync: that owns the panel's busy flag and its
        // one error line, both of which belong to saving and to the roster.
        // Reading a log is a browse, and a failed one has its own pane to say
        // so in rather than a banner over the whole screen.
        try
        {
            if (source.Fingerprint == null)
                await ReadServerLogAsync(requestId);
            else
                await ReadDeviceLogAsync(source, requestId);
        }
        catch (Exception ex)
        {
            if (fromScratch && requestId == _logRequestId)
                ShowLogPlaceholder($"(could not read this log: {ServerFailure.Describe(ex)})");
        }
    }

    private async Task ReadServerLogAsync(int requestId)
    {
        var after = _logSequence;
        var slice = await _backend.LoadLogAsync(LogLimit, after);
        if (requestId != _logRequestId)
            return; // The selection moved on while this was in flight.

        // Another read from the same cursor landed first - a poll ticking while
        // a slow full read was still out, or the other way round. Its lines are
        // already on screen, so these are the same lines again.
        if (after != _logSequence)
            return;

        _logSequence = slice.LastSequence;

        if (slice.Entries.Count == 0)
        {
            if (!_logHasContent)
                ShowLogPlaceholder("(the server has logged nothing yet)");
            return;
        }

        if (_logHasContent)
        {
            // The viewer coalesces a burst of these into one batch itself, so
            // handing it a slice a line at a time costs nothing extra.
            foreach (var entry in slice.Entries)
                LogViewer.Append(entry);
            return;
        }

        _logHasContent = true;
        LogViewer.ShowLog(slice.Entries);
    }

    private async Task ReadDeviceLogAsync(LogSourceRow source, int requestId)
    {
        var entries = await _backend.LoadDeviceLogAsync(source.Fingerprint!, LogLimit);
        if (requestId != _logRequestId)
            return;

        if (entries == null)
        {
            // Deliberately not the same sentence as an empty log: nothing has
            // arrived from this device yet, which is a different thing from
            // this device having been quiet, and only the first is worth
            // waiting on.
            if (!_logHasContent)
                ShowLogPlaceholder(
                    $"(no log snapshot received from \"{source.Name}\" yet - it sends one at the end of each sync, if log sharing is on there)");
            return;
        }

        if (entries.Count == 0)
        {
            if (!_logHasContent)
                ShowLogPlaceholder($"(\"{source.Name}\" pushed a log with nothing in it)");
            return;
        }

        // Unchanged since the last look: repainting would be invisible except
        // for throwing away the reader's scroll position and selection.
        if (_logHasContent && entries.Count == _deviceLogCount)
            return;

        _deviceLogCount = entries.Count;
        _logHasContent = true;
        LogViewer.ShowLog(entries);
    }

    private void ShowLogPlaceholder(string message)
    {
        _logHasContent = false;
        LogViewer.ShowPlaceholder(message);
    }

    public async Task RefreshDevicesAsync(CancellationToken ct = default)
    {
        MergeDevices(await _backend.LoadDevicesAsync(ct));

        // Keep the Logs tab's list in step with the roster it names - but only
        // when that roster has actually changed. This runs on every load,
        // including the catch-up one a panel does when it comes back on screen,
        // and clearing the list to rebuild it identically would drop the
        // selection through null on the way: a refetched log and a lost place
        // in it, to end up exactly where it already was.
        //
        // Only devices with a log to read. A roster collects pairings nobody
        // uses any more - every reinstall of the app is a new key and a new
        // row - and a picker listing each of them, to open onto "nothing has
        // arrived from this device", is mostly noise. The Devices tab still
        // lists everyone, which is where forgetting them happens.
        var sources = new List<LogSourceRow> { new("Server", null, "Its own log") };
        sources.AddRange(Devices
            .Where(device => device.HasLog)
            .Select(device => new LogSourceRow(
                device.Alias, device.Fingerprint,
                Devices.Count(d => d.HasLog && d.Alias == device.Alias) > 1 ? $"Shared, paired {device.ApprovedAt.LocalDateTime:d}" : "Shared")));
        if (!LogSources.SequenceEqual(sources))
        {
            LogSources.Clear();
            foreach (var source in sources)
                LogSources.Add(source);
        }

        // Whatever was being read stays being read; only a screen that has not
        // chosen yet falls back to what the last one remembered. Matched by
        // fingerprint, never by position, so a forgotten device cannot hand its
        // place to whoever now sits where it was - and a remembered device that
        // is gone (or belongs to a different server) lands on the server's own
        // log instead. LogSourceRow is a record, so re-selecting the row that
        // is already selected is a no-op rather than a reload.
        var wanted = SelectedLogSource != null ? SelectedLogSource.Fingerprint ?? "" : RememberedLogSource;
        SelectedLogSource = LogSources.FirstOrDefault(s => (s.Fingerprint ?? "") == wanted) ?? LogSources[0];

        OnPropertyChanged(nameof(HasDevices));
        OnPropertyChanged(nameof(DeviceCountText));
        OnPropertyChanged(nameof(SharesNoLogs));
    }

    public string DeviceCountText => Devices.Count == 1 ? "1 device" : $"{Devices.Count} devices";
    public bool SharesNoLogs => LogSources.Count <= 1;

    // Keeps the row of a device that is still there.
    private void MergeDevices(IReadOnlyList<TrustedPeerRow> loaded)
    {
        var ordered = loaded.OrderByDescending(d => d.IsThisDevice).ToList();
        for (var i = Devices.Count - 1; i >= 0; i--)
        {
            if (ordered.All(d => d.Fingerprint != Devices[i].Fingerprint || d.Alias != Devices[i].Alias))
                Devices.RemoveAt(i);
        }

        for (var i = 0; i < ordered.Count; i++)
        {
            var at = Devices.ToList().FindIndex(d => d.Fingerprint == ordered[i].Fingerprint);
            if (at < 0)
            {
                Devices.Insert(i, ordered[i]);
                continue;
            }

            Devices[at].Update(ordered[i]);
            if (at != i)
                Devices.Move(at, i);
        }
    }

    // Turning the iTunes integration on - a server's switch; the app has none,
    // see SettingsCapabilities.ITunesMasterSwitch - adds Music.app's media folder
    // to the pending paths list immediately, so it shows up in the folders list right
    // here instead of only appearing on some later launch. Editing the pending
    // list rather than saving directly keeps it cancellable and routes it
    // through the same "did the paths change" rescan as Add/Remove Folder.
    //
    // Turning it *off* deliberately leaves that folder where it is. It used to
    // remove it, which meant unchecking one box silently emptied the entire
    // library of anyone whose library is Music.app's folder and nothing else -
    // no folders to scan means no tracks (see Importer.Import), so 16k songs
    // disappeared as a side effect of declining two metadata imports. What this
    // switch governs is whether Flower reaches into Music.app at all: adopting
    // that folder in the first place, and the two per-track imports. A folder
    // already in the list is a folder the user has, and taking it back out is
    // the Remove Folder button's job, directly below it. Off is still what makes
    // such a removal stick - see LibraryImportService.AdoptAppleMusicFolderAsync,
    // which re-adopts the folder on every scan for as long as this is on.
    private void ApplyAppleMusicFolder()
    {
        if (_isShowingSaved || !IsLoaded || !IntegrateWithITunes || _snapshot.AppleMusicFolder is not { } folder)
            return;

        if (_paths.Contains(folder, PathsFor(_paths.Append(folder)).RootComparer))
            return;

        _paths.Add(folder);
        OnPathsEdited();
    }

    public bool HasLibraryPaths => LibraryPaths.Count > 0;

    private void RefreshPathRows()
    {
        LibraryPaths.Clear();
        foreach (var path in _paths)
            LibraryPaths.Add(new LibraryPathRow(path, _backend.CountSongsUnder(path)));
        foreach (var path in _snapshot.FlowersOwnFolders)
            LibraryPaths.Add(new LibraryPathRow(path, _backend.CountSongsUnder(path), IsFlowers: true));
        OnPropertyChanged(nameof(HasLibraryPaths));
    }

    private List<string> ParseCidrs() =>
        AllowedCidrsText
            .Split(['\n', '\r', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

    private async Task RunAsync(Func<CancellationToken, Task> action, CancellationToken ct = default)
    {
        IsBusy = true;
        ErrorMessage = null;
        StatusMessage = null;
        try
        {
            await action(ct);
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    // A browser refuses the clipboard to a page served over plain http.
    public void ReportCopyFailed(Exception ex)
    {
        _logger?.LogWarning(ex, "Could not copy to the clipboard");
        ErrorMessage = "Couldn't copy to the clipboard. Select the text and copy it instead.";
    }

    private readonly ILogger<SettingsViewModel>? _logger;

    // The server's own words where it gave any (ServerAdminException carries the
    // problem document's detail), the exception's otherwise.
    //
    // Logged as well as shown: ErrorMessage is a label in a panel the user is
    // about to close, so every failure to read or write server settings used to
    // leave no trace at all once they did. The message alone is what the user
    // gets; the exception is what makes the failure diagnosable afterwards.
    private void Fail(Exception ex)
    {
        _logger?.LogWarning(ex, "A settings operation failed: {Message}", ex.Message);
        ErrorMessage = ServerFailure.Describe(ex);
    }
}
