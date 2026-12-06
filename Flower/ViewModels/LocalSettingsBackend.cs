using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Flower.Importer;
using Flower.Persistence;
using Flower.Services;

namespace Flower.ViewModels;

// This device's own settings, i.e. everything SettingsWindow used to do by
// reaching into MainViewModel from code-behind. Nothing here is new behaviour -
// it is the same property sets, the same stores and the same unawaited rescan,
// moved behind ISettingsBackend so the identical XAML can also be pointed at a
// remote server (see RemoteServerSettingsBackend).
public sealed class LocalSettingsBackend(MainViewModel viewModel, Flower.Controls.ColumnManager? trackListColumns = null) : ISettingsBackend
{
    public MainViewModel ViewModel { get; } = viewModel;

    public MainViewModel Device => ViewModel;

    public Flower.Controls.ColumnManager? TrackListColumns => trackListColumns;

    public SettingsCapabilities Capabilities { get; } = new()
    {
        ThemePicker = true,
        PlaybackControlsPicker = true,
        HomeShelves = true,
        ITunesIntegration = true,
        // The app has no master switch: its first run asks about the Music.app
        // library instead (ITunesLibraryOffer), and the two imports are each
        // simply on or off.
        ITunesMasterSwitch = false,
        PairedServerPicker = true,
        TrustedDevices = false,
        RevealInFileManager = PlatformShell.IsAvailable,
        // The app has its own Log window (View > Log...), showing this device's
        // live log through the very same viewer this tab would - a second copy
        // of it here, fetched rather than live, would be strictly worse.
        Log = false,
        // Handing out pairing codes is the server's job; this device redeems a
        // code, it never issues one.
        PairingCodes = false,
        ServerNetwork = false,
    };

    public Task<SettingsSnapshot> LoadAsync(CancellationToken ct = default) => Task.FromResult(new SettingsSnapshot
    {
        Alias = ViewModel.DeviceAlias,
        LibraryPaths = ViewModel.LibraryPaths.ToList(),
        FlowersOwnFolders = ViewModel.FlowersOwnFolders,
        Paths = PathRules.For(ViewModel.LibraryPaths),
        SyncPlayCountFromITunes = ViewModel.SyncPlayCountFromITunes,
        SyncDateAddedFromITunes = ViewModel.SyncDateAddedFromITunes,
        ITunesLibraryDescription = ITunesIntegration.DescribeSource(),
        // Not the media folder: this device has no master switch to adopt it
        // with, and finding it would read Music.app's preferences, which brings
        // up macOS's Media & Apple Music prompt every time Settings opens.
        HasMusicAppLibrary = ITunesIntegration.IsMusicAppInstalled(),
        DataDirectory = AppDataDirectory.Path,
        Version = AppVersion.Display,
        IsPairedToServer = !string.IsNullOrEmpty(ViewModel.PairedServerFingerprint),
        AdministersPairedServer = ViewModel.AdministersPairedServer,
        PairedServerImportsMusicAppPlays = ViewModel.PairedServerImportsMusicAppPlays,
        PairedServerName = ViewModel.PairedServerAlias,
        PairedServerEndlessPlay = ViewModel.EndlessPlayOffered(),
        // The format songs added here are filed by: the server's on a paired
        // device, shown and never saved over this device's own.
        ImportFolderFormat = ViewModel.ShownSongPathFormat.FolderFormat,
        RenameImportsFromTags = ViewModel.ShownSongPathFormat.Rename,
        ImportFileNameFormat = ViewModel.ShownSongPathFormat.FileNameFormat,
    });

    // The Library tab's *content* only stops making sense once this device is
    // actually pulling its library from a paired server. A device that hasn't
    // paired with anyone yet still has - and can keep curating - its own local
    // library, right up until it picks one.
    //
    // Read off the *live* pairing rather than the snapshot taken when the
    // screen opened, so unpairing re-enables the tab immediately - the panel
    // re-asks on every change.
    public bool CanManageLocalLibrary => string.IsNullOrEmpty(ViewModel.PairedServerFingerprint);

    // Deliberately applied property-by-property rather than through one settings
    // object: each of these setters already persists and already no-ops when the
    // value is unchanged (see MainViewModel), and the library paths kick off a
    // rescan that a bulk write would have to reimplement.
    public async Task<string?> SaveAsync(SettingsDraft draft, CancellationToken ct = default)
    {
        // An empty alias is never persisted (it would show peers a blank name);
        // the field just keeps its last real value.
        if (!string.IsNullOrWhiteSpace(draft.Alias))
            ViewModel.DeviceAlias = draft.Alias.Trim();

        // An import runs now only for a box this OK just turned on. One that
        // was already on has its import run at every launch (App.axaml.cs's
        // startup rescan); running it again on every OK re-ran Music.app's
        // AppleScript export - and its automation prompt - for a dialog
        // dismissed over something else entirely.
        var playCountTurnedOn = draft.SyncPlayCountFromITunes && !ViewModel.SyncPlayCountFromITunes;
        var dateAddedTurnedOn = draft.SyncDateAddedFromITunes && !ViewModel.SyncDateAddedFromITunes;

        ViewModel.SyncPlayCountFromITunes = draft.SyncPlayCountFromITunes;
        ViewModel.SyncDateAddedFromITunes = draft.SyncDateAddedFromITunes;

        // Paired, the page showed the server's format, which is not this
        // device's to change.
        if (CanManageLocalLibrary)
            ViewModel.SetOwnSongPathFormat(draft.ImportFolderFormat, draft.RenameImportsFromTags, draft.ImportFileNameFormat);

        if (draft.LibraryPathsChanged)
            await ViewModel.SaveLibraryPathsAsync(draft.LibraryPaths.ToList());

        // Gated on SyncRolePolicy's rule as well as each box's own value: a disabled
        // CheckBox still reports whatever it was set to before it went
        // disabled, so trusting IsChecked alone would let a guest device kick
        // off an iTunes import it is not supposed to run.
        var syncPlayCount = playCountTurnedOn && ViewModel.MayImportPlayCountsFromMusicApp;
        var syncDateAdded = dateAddedTurnedOn && ViewModel.MayImportFromMusicApp;

        // All three run unawaited, on purpose: the screen closes as soon as the
        // (fast) settings write lands, and the (potentially long) rescan/import
        // shows progress on the now-visible MainView's busy spinner rather than
        // behind a still-modal window.
        if (draft.LibraryPathsChanged)
            _ = ViewModel.RescanLibraryAsync();
        if (syncPlayCount)
            _ = ViewModel.SyncITunesPlayCountAsync();
        if (syncDateAdded)
            _ = ViewModel.SyncITunesDateAddedAsync();

        return null;
    }

    public int CountSongsUnder(string folder)
    {
        var prefix = folder.TrimEnd('/', '\\') + Path.DirectorySeparatorChar;
        // Path is null for a sync placeholder track (a peer's catalog entry not
        // yet downloaded to this device - see LibraryDownloadService) - it can't
        // be "under" any local folder, so it just doesn't count, rather than
        // crashing the whole Settings screen open.
        var paths = ViewModel.Library.PathRules;
        return ViewModel.Library.Tracks.Count(
            t => t.Path is { } path && path.StartsWith(prefix, paths.ComparisonFor(path)));
    }

    // Capabilities.TrustedDevices is false here, so the panel never renders the
    // roster that would call any of these - see ISettingsBackend's note on why
    // an unsupported action throws rather than quietly doing nothing. A device
    // that accepts no incoming connections has no roster to show: the list of
    // devices allowed to sync lives on the server, and is edited there.
    private static NotSupportedException NoRoster() =>
        new("This device has no trusted-device roster - it does not accept incoming connections.");

    public Task<IReadOnlyList<TrustedPeerRow>> LoadDevicesAsync(CancellationToken ct = default) => throw NoRoster();

    public Task ForgetDeviceAsync(TrustedPeerRow device, CancellationToken ct = default) => throw NoRoster();

    public Task RescanAsync(CancellationToken ct = default) => ViewModel.RescanLibraryAsync();

    public Task<IReadOnlyList<RemovedFileRow>> LoadRemovedFilesAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<RemovedFileRow>>(ViewModel.Library.ExcludedPaths
            .Select(e => new RemovedFileRow(e.Path, e.ExcludedAt, File.Exists(e.Path)))
            .Concat(ViewModel.Library.ReplacedFiles
                .Select(f => new RemovedFileRow(f.Path, f.ReplacedAt, File.Exists(f.Path), f.Title, f.Quality)))
            .ToList());

    // Unawaited rescan, like SaveAsync's: it shows on the main window's busy
    // spinner, and the settings screen has nothing to wait for.
    public Task<string> RestoreRemovedFilesAsync(IReadOnlyList<string> paths, CancellationToken ct = default)
    {
        var (putBack, error) = ViewModel.RestoreReplacedFiles(paths);
        var restored = ViewModel.Library.RestoreExcludedPaths(paths) + putBack;
        if (restored > 0)
            _ = ViewModel.RescanLibraryAsync();
        return Task.FromResult(error ?? RestoredMessage(restored));
    }

    public Task<string> DeleteRemovedFilesAsync(IReadOnlyList<string> paths, CancellationToken ct = default)
    {
        var (deleted, notDeleted) = LibraryRemoval.DeleteRemovedFiles(
            ViewModel.Library, paths, Flower.Importer.Importer.ScanRoots(ViewModel.ScannedFolders ?? ViewModel.LibraryPaths),
            ViewModel.LoggerFactory.CreateLogger<LocalSettingsBackend>());
        return Task.FromResult(DeletedMessage(deleted, notDeleted));
    }

    internal static string DeletedMessage(int deleted, int notDeleted) =>
        (deleted == 1 ? "Deleted 1 file for good." : $"Deleted {deleted} files for good.")
        + (notDeleted == 0 ? "" : $" {notDeleted} could not be deleted and are still listed.");

    internal static string RestoredMessage(int restored) => restored switch
    {
        0 => "Nothing to restore.",
        1 => "Restored. The song will be back once the library has been rescanned.",
        _ => $"Restored {restored} files. They will be back once the library has been rescanned.",
    };

    public Task<(string Code, string Invite)> IssuePairingCodeAsync(bool grantsAdmin, CancellationToken ct = default) =>
        throw new NotSupportedException("An app peer pairs by approving a request, not by issuing a code.");

    public Task<Logging.LogSlice> LoadLogAsync(int limit, long afterSequence, CancellationToken ct = default) =>
        throw new NotSupportedException("The app has its own Log window.");

    public Task<IReadOnlyList<Logging.InMemoryLogEntry>?> LoadDeviceLogAsync(string fingerprint, int limit, CancellationToken ct = default) =>
        throw new NotSupportedException("The app has its own Log window.");
}
