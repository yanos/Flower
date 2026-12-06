using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Flower.Logging;
using Flower.Persistence;
using Flower.SemanticAudio;
using Flower.Services;

namespace Flower.ViewModels;

// Which parts of the settings screen make sense for a given backend. One XAML
// (SettingsPanel.axaml) renders both this device's own settings and a remote
// server's, and the difference between them is entirely which of these are true -
// so the panel binds visibility to these rather than being forked into two
// near-identical views that would then drift.
public sealed record SettingsCapabilities
{
    // Theme is a property of the app you are looking at, not of the machine you
    // are configuring: a browser tab administering a headless server has no theme
    // to set on it.
    public bool ThemePicker { get; init; }

    // Where the desktop's playback controls sit (AppSettings.
    // PlaybackControlsPlacement). The app's own only: a server has no window.
    public bool PlaybackControlsPicker { get; init; }

    // How much Home's shelves hold (AppSettings.HomeContinuePlayingLimit and
    // friends). The app's own only: a server has no Home screen.
    public bool HomeShelves { get; init; }

    // macOS/Windows Music.app integration - a headless server has no Music.app,
    // and neither does a browser.
    public bool ITunesIntegration { get; init; }

    // "Use iTunes/Music.app library", over the two imports. A server has it
    // (FlowerServerOptions.IntegrateWithITunes) because it adopts Music.app's
    // folder on its own and that switch is what stops it; the app asks once on
    // its first run instead, so there the two imports stand alone.
    public bool ITunesMasterSwitch { get; init; }

    // "Send diagnostic logs to server", and the Devices tab's server picker: the
    // things that only mean something for a device that pairs *to* a server.
    // A Flower.Server does none of them - it is the thing being paired with.
    public bool PairedServerPicker { get; init; }

    // The Devices tab's roster of devices allowed to sync with the thing being
    // configured, and the Forget/rename actions on it. Server-only for the same
    // reason: a client accepts no incoming connections, so it has no roster.
    public bool TrustedDevices { get; init; }

    // "Open app data location", and the reveal button beside each library
    // folder: only meaningful when those paths are on the machine the UI is
    // running on, and that machine has a file manager to show them in
    // (PlatformShell.IsAvailable).
    public bool RevealInFileManager { get; init; }

    // Advertised host, mDNS announcement, LanGuard CIDRs, the public-access
    // switch. Server-only: the app's own equivalents are not
    // operator-configurable, and a client accepts no incoming connections at
    // all, so it has no door to open.
    public bool ServerNetwork { get; init; }

    // Issue a pairing code for a new device. Server-only - it is the end that
    // hands codes out.
    public bool PairingCodes { get; init; }

    // A Logs tab reading the log of the thing being configured.
    public bool Log { get; init; }

    // The icon a server shows as beside its name (ServerIcon): an emoji, or a
    // picture. Server-only - a device's own name is never shown with one.
    public bool ServerIconPicker { get; init; }

    // The AI Features tab: the master switch over every feature that runs a
    // model, and each feature's own - for now Vibe Playlist, with its clips
    // per song and where its job stands (docs/VIBE-PLAYLIST-PLAN.md, "The
    // settings page"). A server's for now; a device on its own gets it with
    // the engine in-process (phase 5), and a paired device only ever shows
    // the server's answer.
    public bool AiFeatures { get; init; }

    // The server's version: its update channel, installing an update and
    // restarting it (ServerUpdateViewModel). Server-only - a device's own
    // updates are AppUpdatesViewModel's.
    public bool ServerUpdates { get; init; }

    // A Rescan files button: a server's, scanned from afar. The app has
    // none - its folder watcher keeps the library in step on its own.
    public bool RescanButton { get; init; }
}

// Everything the settings screen reads once, when it opens. A record rather than
// a bag of out-parameters so a backend can fill it in one round trip - which for
// the remote backend is literally one GET.
public sealed record SettingsSnapshot
{
    public string Alias { get; init; } = "";
    // The server's icon - see SettingsCapabilities.ServerIconPicker. The
    // picture itself is fetched on its own (ISettingsBackend.LoadServerIconAsync).
    public string IconEmoji { get; init; } = "";
    public bool HasIconPicture { get; init; }
    public IReadOnlyList<string> LibraryPaths { get; init; } = [];
    // Folders scanned that are not library folders and cannot be removed -
    // a paired device's server folder. Shown below LibraryPaths.
    public IReadOnlyList<string> FlowersOwnFolders { get; init; } = [];
    public PathRules Paths { get; init; } = PathRules.Default;
    // A server's only - see SettingsCapabilities.ITunesMasterSwitch. The app's
    // own backend leaves it unset here and ignores it in the draft.
    public bool IntegrateWithITunes { get; init; }
    public bool SyncPlayCountFromITunes { get; init; }
    public bool SyncDateAddedFromITunes { get; init; }
    public string AdvertisedHost { get; init; } = "";
    public bool AdvertiseOnLan { get; init; } = true;
    public bool TrustTailscaleRange { get; init; } = true;
    public IReadOnlyList<string> AllowedCidrs { get; init; } = [];
    public bool AllowPublicAccess { get; init; }

    // Every origin the thing being configured believes it can be dialled at,
    // shown read-only. The network page is otherwise asking an operator to
    // reason about reachability with no idea what address they are reasoning
    // about - and once public access is on, this is the address to hand out.
    public IReadOnlyList<string> Addresses { get; init; } = [];

    // What the internet sees the server as, when it could be found out - see
    // PublicAddressProbe. Null on a client (nothing there asks), and null on a
    // server that has no way out or was refused an answer; the page then simply
    // does not show the line. None of the addresses above is this one: a machine
    // behind a router cannot see its own public address.
    public string? PublicAddress { get; init; }

    // The origin the server advertises to clients from that address, and
    // whether it could reach itself there - see ServerSettingsDto.PublicOrigin.
    // Null unless the server has opened itself to the internet without naming
    // an address of its own.
    public string? PublicOrigin { get; init; }

    // The name the server is actually announced under, when another server
    // already had Alias - see ServerSettingsDto.AdvertisedAs.
    public string? AdvertisedAs { get; init; }

    // Settings something outside the page sets, with what sets them - see
    // ServerSettingsDto.Overridden. Empty on a client, which has no such thing.
    public IReadOnlyDictionary<string, string> Overridden { get; init; } = new Dictionary<string, string>();
    public string? PublicReachability { get; init; }

    // Shown read-only, for the "where does this thing keep its stuff" question
    // that is otherwise unanswerable about a machine you are not sitting at.
    public string DataDirectory { get; init; } = "";
    public string? Version { get; init; }

    // This thing's own identity fingerprint. Shown so a paired device can be
    // checked against it: the device displays what it pinned, and only the
    // server can say whether that was the right key - see
    // PeerSyncCoordinator.PairedServerPinnedFingerprint.
    public string? Fingerprint { get; init; }

    // Where play counts would actually come from, described without doing the
    // slow work of exporting them (see SettingsWindow.DescribeITunesLibrarySource).
    public string ITunesLibraryDescription { get; init; } = "";

    // Music.app's configured media folder, when there is one. The iTunes master
    // switch adds/removes it from the pending library-paths list. Only a
    // backend with that switch (a server) fills it in.
    public string? AppleMusicFolder { get; init; }

    // Whether the machine being configured has a Music.app library to bring
    // in, which every Music.app switch is gated on. A server knows its media
    // folder; this device asks only whether Music.app is installed, because
    // finding the folder means reading Music.app's preferences, which macOS
    // guards behind its "Media & Apple Music" prompt - see
    // ITunesIntegration.IsMusicAppInstalled.
    public bool HasMusicAppLibrary { get; init; }

    // Whether this device is currently paired to a server. Its library is then
    // synced in rather than locally curated, so the library-folder controls are
    // disabled - see SettingsViewModel.CanManageLibrary.
    public bool IsPairedToServer { get; init; }

    // Whether that server has made this device one of its administrators,
    // and whether it reads play counts from a Music.app library of its own:
    // between them, which of the two Music.app imports this device may run
    // (SyncRolePolicy.MayImportFromMusicApp and its play-count twin).
    public bool AdministersPairedServer { get; init; }
    public bool PairedServerImportsMusicAppPlays { get; init; }

    // On a paired device: which server it is, named in
    // SettingsViewModel.EndlessPlayNote.
    public string? PairedServerName { get; init; }

    // The AI features' master switch, each feature's own, and the clips per
    // song they share (MusicLibrarySettings.AiFeaturesEnabled).
    public bool AiFeaturesEnabled { get; init; }
    public bool VibeEnabled { get; init; } = true;
    public bool EndlessPlayEnabled { get; init; }
    public int VibeClipsPerSong { get; init; } = ClipGrid.DefaultClipsPerSong;

    // Where a song added to the library is filed (SongPathFormat). On a
    // paired device, its server's as last heard, shown read-only
    // (SettingsViewModel.CanEditSongPathFormat).
    public string ImportFolderFormat { get; init; } = SongPathFormat.DefaultFolderFormat;
    public bool RenameImportsFromTags { get; init; }
    public string ImportFileNameFormat { get; init; } = SongPathFormat.DefaultFileNameFormat;

    // On a paired device: whether its server carries a queue on once it runs
    // out, which this device's own Endless Play switch needs
    // (SettingsViewModel.EndlessPlayNote). Null before it has said.
    public bool? PairedServerEndlessPlay { get; init; }
}

// The subset the OK button writes back. Only what the user can actually edit -
// DataDirectory, Version and the iTunes description are read-only above - and
// only what a server has too: this device's own settings are not drafted at
// all (see ISettingsBackend.Device).
public sealed record SettingsDraft
{
    public required string Alias { get; init; }
    public required string IconEmoji { get; init; }
    public required IReadOnlyList<string> LibraryPaths { get; init; }
    public required bool LibraryPathsChanged { get; init; }
    public required bool IntegrateWithITunes { get; init; }
    public required bool SyncPlayCountFromITunes { get; init; }
    public required bool SyncDateAddedFromITunes { get; init; }
    public required string AdvertisedHost { get; init; }
    public required bool AdvertiseOnLan { get; init; }
    public required bool TrustTailscaleRange { get; init; }
    public required IReadOnlyList<string> AllowedCidrs { get; init; }
    public required bool AllowPublicAccess { get; init; }
    public required bool AiFeaturesEnabled { get; init; }
    public required bool VibeEnabled { get; init; }
    public required bool EndlessPlayEnabled { get; init; }
    public required int VibeClipsPerSong { get; init; }
    public required string ImportFolderFormat { get; init; }
    public required bool RenameImportsFromTags { get; init; }
    public required string ImportFileNameFormat { get; init; }
}

// What a settings screen can do, independent of whether "settings" means this
// device's own (LocalSettingsBackend) or a Flower server's, reached over its admin
// API (RemoteServerSettingsBackend).
//
// Methods whose Capabilities flag is false are never called and may throw
// NotSupportedException - the panel does not render the control that would call
// them. That is deliberately not "return a harmless default": a backend silently
// no-opping an action the user can see and click is the failure mode this
// interface exists to prevent.
public interface ISettingsBackend
{
    SettingsCapabilities Capabilities { get; }

    // The device whose own settings these are, or null for a server's. What
    // only a device has - its theme, where its player bar sits, Home's
    // shelves, its logs and uploads - is bound straight to it and applies the
    // moment it is touched, the way the phone's Settings does, so each of
    // those is one property in one place rather than a field in the snapshot,
    // the draft, this backend and SettingsViewModel as well. The draft is for
    // what a server shares, where a save is one request.
    MainViewModel? Device => null;

    // The track list's album art (ColumnManager.ShowAlbumArt and friends) -
    // the Presentation tab - applied as touched, like Device. Null for a
    // server's, which has no track list.
    Flower.Controls.ColumnManager? TrackListColumns => null;

    Task<SettingsSnapshot> LoadAsync(CancellationToken ct = default);

    // The server's picture (Capabilities.ServerIconPicker). Setting and
    // removing it apply at once rather than on Save, like a pairing code: a
    // picture is bytes, not a field the draft carries. png is already sized
    // for it - see ServerIconPicture.
    Task<byte[]?> LoadServerIconAsync(CancellationToken ct = default) =>
        throw new NotSupportedException("Only a server has an icon.");
    Task SetServerIconAsync(byte[] png, CancellationToken ct = default) =>
        throw new NotSupportedException("Only a server has an icon.");
    Task RemoveServerIconAsync(CancellationToken ct = default) =>
        throw new NotSupportedException("Only a server has an icon.");

    // Returns a human-readable note about anything that did not take effect
    // immediately (a server alias needs a restart to be re-announced over mDNS),
    // or null when there is nothing to say.
    Task<string?> SaveAsync(SettingsDraft draft, CancellationToken ct = default);

    // Where Vibe Playlist stands (Capabilities.AiFeatures), polled while its
    // tab shows, and starting again after an error.
    Task<VibeStatusDto> LoadVibeStatusAsync(CancellationToken ct = default) =>
        throw new NotSupportedException("Vibe Playlists aren't made here.");
    Task<VibeStatusDto> RetryVibeAsync(CancellationToken ct = default) =>
        throw new NotSupportedException("Vibe Playlists aren't made here.");

    // The owner's pause on the listening, applied at once and kept across a
    // restart (MusicLibrarySettings.SemanticAudioPaused).
    Task<VibeStatusDto> SetVibePausedAsync(bool paused, CancellationToken ct = default) =>
        throw new NotSupportedException("Vibe Playlists aren't made here.");

    // The server's own version and restart (Capabilities.ServerUpdates), all
    // applied at once and each answering with where things then stand.
    Task<ServerUpdateDto> LoadServerUpdateAsync(CancellationToken ct = default) =>
        throw new NotSupportedException("Only a server is updated from here.");
    Task<ServerUpdateDto> CheckServerUpdateAsync(bool force, CancellationToken ct = default) =>
        throw new NotSupportedException("Only a server is updated from here.");
    Task<ServerUpdateDto> SetServerUpdateChannelAsync(UpdateChannel channel, CancellationToken ct = default) =>
        throw new NotSupportedException("Only a server is updated from here.");
    Task<ServerUpdateDto> InstallServerUpdateAsync(CancellationToken ct = default) =>
        throw new NotSupportedException("Only a server is updated from here.");
    Task<ServerUpdateDto> RestartServerAsync(CancellationToken ct = default) =>
        throw new NotSupportedException("Only a server is restarted from here.");

    // How many of the library's tracks live under this folder, or -1 for "cannot
    // say cheaply" (see LibraryPathRow.SongCount).
    int CountSongsUnder(string folder);

    Task<IReadOnlyList<TrustedPeerRow>> LoadDevicesAsync(CancellationToken ct = default);
    Task ForgetDeviceAsync(TrustedPeerRow device, CancellationToken ct = default);

    // Both renderings of one code. The bare Code is what gets read out over
    // the phone; Invite is the flower:// link that also names this server's
    // fingerprint, and is the only one of the two that lets the new device
    // check which server it is pairing with - see PairingEntry. Returned
    // together because a surface that showed only the code would quietly
    // remove that check from every pairing it was used for.
    Task<(string Code, string Invite)> IssuePairingCodeAsync(bool grantsAdmin, CancellationToken ct = default);

    // Kicks off a library rescan and returns once it has *started*, not once it
    // has finished - a full scan outlasts any sensible request timeout, and on the
    // local backend it deliberately runs unawaited behind the app's busy spinner.
    Task RescanAsync(CancellationToken ct = default);

    // This server's own log. Structured entries rather than rendered lines:
    // the Logs tab is a real log viewer now (see LogViewerViewModel), and its
    // minimum-level filter needs each entry's level, not a string that happens
    // to start with one.
    //
    // afterSequence is a cursor into the log's own numbering, so the tab can
    // follow a live log by asking every couple of seconds for nothing but what
    // has been logged since - InMemoryLogStore.BeforeFirstSequence for the
    // first read, then the LastSequence of the slice before. The returned
    // LastSequence is the log's high-water mark, not the last entry returned:
    // anything in between fell out of the ring and is not coming back.
    Task<LogSlice> LoadLogAsync(int limit, long afterSequence, CancellationToken ct = default);

    // The Library tab's "Removed Songs": files removed from the library and
    // kept on disk, which every scan leaves out (see Library.ExcludedPaths).
    // Both backends have one - this device's own library and a server's.
    Task<IReadOnlyList<RemovedFileRow>> LoadRemovedFilesAsync(CancellationToken ct = default);

    // Takes them off that list and starts the rescan that brings the songs
    // back. Returns a sentence for the status line.
    Task<string> RestoreRemovedFilesAsync(IReadOnlyList<string> paths, CancellationToken ct = default);

    // The other way off that list: the files are deleted from disk for good.
    // Nothing else ever does this to a removed song's file - see
    // LibraryRemoval.DeleteRemovedFiles. Returns a sentence for the status line.
    Task<string> DeleteRemovedFilesAsync(IReadOnlyList<string> paths, CancellationToken ct = default);

    // One paired device's own log, as last pushed to the server at the end of a
    // sync (see AppSettings.ShareLogsWithPairedServer on the pushing side). The
    // point of the feature is that the person who runs the server is the one who
    // ends up diagnosing a listener's phone, and the listener cannot be talked
    // through finding a log file.
    //
    // Null for a device that has never pushed anything - distinct from an empty
    // list (a device that pushed a log with nothing in it), and rendered as a
    // sentence rather than as a blank pane.
    Task<IReadOnlyList<InMemoryLogEntry>?> LoadDeviceLogAsync(string fingerprint, int limit, CancellationToken ct = default);
}
