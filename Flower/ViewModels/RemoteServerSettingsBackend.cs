using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Flower.Logging;
using Flower.Persistence;
using Flower.Services;

namespace Flower.ViewModels;

// A Flower server's settings, over its admin API - the backend behind the
// settings page in the server's own web UI.
//
// Everything here is one call to ServerAdminClient; the interesting part is what
// is *absent*. There is no theme (a browser tab administering a headless box has
// no app theme to set), no Client/Server role choice (a server is one,
// unconditionally).
//
// Music.app integration is *not* absent, though the browser has none of its own:
// the switches administer the machine the server runs on, which is very often a
// Mac with an existing Music.app library, and the server applies them in its own
// scan (LibraryImportService). When that machine has no Music.app library the
// server reports a null AppleMusicFolder and the page disables all three.
//
// rescans follows a scan this screen started - a rescan, a save, a restore -
// into the app's status bar (ServerRescanWatch). Unfollowed when null.
// ownFingerprint picks this device out of the server's list; a browser tab knows
// its own only once it has a key.
public sealed class RemoteServerSettingsBackend(
    ServerAdminClient client, ServerRescanWatch? rescans = null, Func<Task<string?>>? ownFingerprint = null) : ISettingsBackend
{
    private ServerSettingsDto? _lastLoaded;

    public SettingsCapabilities Capabilities { get; } = new()
    {
        ServerNetwork = true,
        PairingCodes = true,
        Log = true,
        ServerIconPicker = true,
        ThemePicker = false,
        ITunesIntegration = true,
        ITunesMasterSwitch = true,
        PairedServerPicker = false,
        TrustedDevices = true,
        RevealInFileManager = false,
        RescanButton = true,
        AiFeatures = true,
        ServerUpdates = true,
    };

    public async Task<SettingsSnapshot> LoadAsync(CancellationToken ct = default)
    {
        var settings = await client.GetSettingsAsync(ct);
        _lastLoaded = settings;

        return new SettingsSnapshot
        {
            Alias = settings.Alias,
            IconEmoji = settings.IconEmoji,
            HasIconPicture = settings.IconToken != null,
            LibraryPaths = settings.LibraryPaths,
            Paths = PathRules.FromDto(settings.PathPolicy),
            IntegrateWithITunes = settings.IntegrateWithITunes,
            SyncPlayCountFromITunes = settings.SyncPlayCountFromITunes,
            SyncDateAddedFromITunes = settings.SyncDateAddedFromITunes,
            AppleMusicFolder = settings.AppleMusicFolder,
            HasMusicAppLibrary = settings.AppleMusicFolder is { Length: > 0 },
            ITunesLibraryDescription = settings.ITunesLibraryDescription,
            AdvertisedHost = settings.AdvertisedHost,
            AdvertiseOnLan = settings.AdvertiseOnLan,
            TrustTailscaleRange = settings.TrustTailscaleRange,
            AllowedCidrs = settings.AllowedCidrs,
            AllowPublicAccess = settings.AllowPublicAccess,
            Addresses = settings.Addresses,
            PublicAddress = settings.PublicAddress,
            PublicOrigin = settings.PublicOrigin,
            AdvertisedAs = settings.AdvertisedAs,
            Overridden = settings.Overridden ?? [],
            PublicReachability = settings.PublicReachability,
            DataDirectory = settings.DataDirectory,
            Version = settings.Version,
            Fingerprint = settings.Fingerprint,
            VibeEnabled = settings.VibeEnabled,
            EndlessPlayEnabled = settings.EndlessPlayEnabled,
            VibeClipsPerSong = settings.VibeClipsPerSong,
            ImportFolderFormat = settings.ImportFolderFormat,
            RenameImportsFromTags = settings.RenameImportsFromTags,
            ImportFileNameFormat = settings.ImportFileNameFormat,
        };
    }

    public async Task<string?> SaveAsync(SettingsDraft draft, CancellationToken ct = default)
    {
        // Only what was changed here: a page left open holds old values for the
        // rest, and sending those undid what another administrator had set.
        bool Is(string setting) => draft.Changed.Contains(setting);

        // Sent as one PUT rather than a call per field: the server writes them to
        // flower-server.json in a single read-modify-write, and half-applied
        // settings after a dropped connection is not a state worth being able to
        // reach.
        var result = await client.UpdateSettingsAsync(
            new ServerSettingsUpdateDto(
                Is(nameof(draft.Alias)) ? draft.Alias : null,
                Is(nameof(draft.AdvertisedHost)) ? draft.AdvertisedHost : null,
                Is(nameof(draft.AdvertiseOnLan)) ? draft.AdvertiseOnLan : null,
                Is(nameof(draft.TrustTailscaleRange)) ? draft.TrustTailscaleRange : null,
                Is(nameof(draft.AllowedCidrs)) ? draft.AllowedCidrs.ToList() : null,
                Is(nameof(draft.LibraryPaths)) ? draft.LibraryPaths.ToList() : null,
                Is(nameof(draft.IntegrateWithITunes)) ? draft.IntegrateWithITunes : null,
                Is(nameof(draft.SyncPlayCountFromITunes)) ? draft.SyncPlayCountFromITunes : null,
                Is(nameof(draft.SyncDateAddedFromITunes)) ? draft.SyncDateAddedFromITunes : null,
                Is(nameof(draft.AllowPublicAccess)) ? draft.AllowPublicAccess : null,
                Is(nameof(draft.IconEmoji)) ? draft.IconEmoji : null,
                Is(nameof(draft.VibeEnabled)) ? draft.VibeEnabled : null,
                Is(nameof(draft.VibeClipsPerSong)) ? draft.VibeClipsPerSong : null,
                Is(nameof(draft.EndlessPlayEnabled)) ? draft.EndlessPlayEnabled : null,
                Is(nameof(draft.ImportFolderFormat)) ? draft.ImportFolderFormat : null,
                Is(nameof(draft.RenameImportsFromTags)) ? draft.RenameImportsFromTags : null,
                Is(nameof(draft.ImportFileNameFormat)) ? draft.ImportFileNameFormat : null),
            ct);
        _lastLoaded = result;

        // A changed library folder is only half the job - the tracks under it are
        // not in the catalog until something scans them, and an operator who adds
        // a folder and sees nothing happen reasonably concludes it did not work.
        if (draft.LibraryPathsChanged)
            await client.RescanAsync(ct);
        // Whether or not this asked for one: a changed Music.app switch starts
        // a scan of the server's own accord. Followed past this call, which
        // returns now and closes the screen.
        Follow();

        return draft.LibraryPathsChanged ? "Saved. Scanning the library folders now." : null;
    }

    public Task<VibeStatusDto> LoadVibeStatusAsync(CancellationToken ct = default) => client.GetVibeStatusAsync(ct);
    public Task<VibeStatusDto> RetryVibeAsync(CancellationToken ct = default) => client.RetryVibeAsync(ct);
    public Task<VibeStatusDto> SetVibePausedAsync(bool paused, CancellationToken ct = default) => client.SetVibePausedAsync(paused, ct);

    public Task<ServerUpdateDto> LoadServerUpdateAsync(CancellationToken ct = default) => client.GetUpdateAsync(ct);
    public Task<ServerUpdateDto> CheckServerUpdateAsync(bool force, CancellationToken ct = default) => client.CheckUpdateAsync(force, ct);
    public Task<ServerUpdateDto> SetServerUpdateChannelAsync(UpdateChannel channel, CancellationToken ct = default) => client.SetUpdateChannelAsync(channel.ToString(), ct);
    public Task<ServerUpdateDto> InstallServerUpdateAsync(CancellationToken ct = default) => client.InstallUpdateAsync(ct);
    public Task<ServerUpdateDto> RestartServerAsync(CancellationToken ct = default) => client.RestartServerAsync(ct);

    public Task<byte[]?> LoadServerIconAsync(CancellationToken ct = default) => client.GetServerIconAsync(ct);
    public Task SetServerIconAsync(byte[] png, CancellationToken ct = default) => client.SetServerIconAsync(png, ct);
    public Task RemoveServerIconAsync(CancellationToken ct = default) => client.RemoveServerIconAsync(ct);

    // A server's catalog is not in this process, and attributing tracks to folders
    // would mean pulling the whole thing over the wire just to render a subtitle.
    public int CountSongsUnder(string folder) => -1;

    public async Task<IReadOnlyList<TrustedPeerRow>> LoadDevicesAsync(CancellationToken ct = default)
    {
        var own = ownFingerprint == null ? null : await ownFingerprint();
        return (await client.GetDevicesAsync(ct))
            .OrderByDescending(d => d.ApprovedAt)
            .Select(d => new TrustedPeerRow
            {
                Fingerprint = d.Fingerprint,
                Alias = d.Alias,
                ApprovedAt = d.ApprovedAt,
                IsAdmin = d.IsAdmin,
                IsThisDevice = d.Fingerprint == own,
                LastSeenAt = d.LastSeenAt,
                HasLog = d.HasLog,
                NowPlaying = d.NowPlaying,
            })
            .ToList();
    }

    public Task ForgetDeviceAsync(TrustedPeerRow device, CancellationToken ct = default) =>
        client.ForgetDeviceAsync(device.Fingerprint, ct);

    public async Task<(string Code, string Invite)> IssuePairingCodeAsync(bool grantsAdmin, CancellationToken ct = default)
    {
        var issued = await client.IssuePairingCodeAsync(grantsAdmin, ct);
        return (issued.Code, issued.Invite);
    }

    public async Task RescanAsync(CancellationToken ct = default)
    {
        await client.RescanAsync(ct);
        Follow();
    }

    // Not awaited and not this call's cancellation: the scan outlives the
    // request that started it, and the screen too.
    private void Follow() => _ = rescans?.FollowAsync();

    public async Task<IReadOnlyList<RemovedFileRow>> LoadRemovedFilesAsync(CancellationToken ct = default) =>
        (await client.GetRemovedFilesAsync(ct))
            .Select(f => new RemovedFileRow(f.Path, f.RemovedAt, f.StillOnDisk, f.ReplacedTitle, f.ReplacedQuality))
            .ToList();

    // The server starts its own rescan once the list has changed - see
    // AdminEndpoints' /library/removed/restore.
    public async Task<string> DeleteRemovedFilesAsync(IReadOnlyList<string> paths, CancellationToken ct = default)
    {
        var response = await client.DeleteRemovedFilesAsync(new DeleteRemovedFilesRequestDto(paths.ToList()), ct);
        return LocalSettingsBackend.DeletedMessage(response.Deleted, response.NotDeleted);
    }

    public async Task<string> RestoreRemovedFilesAsync(IReadOnlyList<string> paths, CancellationToken ct = default)
    {
        var response = await client.RestoreRemovedFilesAsync(new RestoreRemovedFilesRequestDto(paths.ToList()), ct);
        Follow();
        return response.Error ?? LocalSettingsBackend.RestoredMessage(response.Restored);
    }

    // A device on the roster that has never pushed answers 404, which is an
    // ordinary state rather than a failure - it has not synced since the server
    // last started, or has log sharing switched off - so it comes back as null
    // for the caller to phrase.
    public async Task<IReadOnlyList<InMemoryLogEntry>?> LoadDeviceLogAsync(string fingerprint, int limit, CancellationToken ct = default)
    {
        try
        {
            return ToEntries((await client.GetDeviceLogAsync(fingerprint, limit, ct)).Entries);
        }
        catch (ServerAdminException ex) when (ex.Status == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<LogSlice> LoadLogAsync(int limit, long afterSequence, CancellationToken ct = default)
    {
        var slice = await client.GetLogAsync(limit, afterSequence, ct);
        return new LogSlice(slice.LastSequence, ToEntries(slice.Entries));
    }

    // Straight back into the shape both the app's own log buffer and the Logs
    // tab's viewer already speak, so a server's log filters, renders and reads
    // exactly like a local one.
    private static List<InMemoryLogEntry> ToEntries(List<AdminLogEntryDto> entries) =>
        entries
            .Select(e => new InMemoryLogEntry(e.Timestamp, e.Level, e.SourceContext, e.Message, e.Exception))
            .ToList();

    // Exposed so the page can poll a rescan it started without the panel needing
    // to know there is an HTTP client behind any of this.
    public Task<AdminLibraryStatusDto> GetLibraryStatusAsync(CancellationToken ct = default) =>
        client.GetLibraryStatusAsync(ct);

    public string? DataDirectory => _lastLoaded?.DataDirectory;
}
