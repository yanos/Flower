using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Avalonia.Threading;

using Microsoft.Extensions.Logging;

using Flower.Logging;
using Flower.Models;
using Flower.Persistence;
using Flower.Services;

namespace Flower.ViewModels;

// What PeerSyncCoordinator needs from whoever owns the sidebar. Deliberately
// small: the coordinator drives sync, pairing and trust entirely on its own,
// and only needs someone to tell it which peers are currently listed (the same
// question the sidebar already answers) and to relay its state changes onward.
public interface IPeerSyncHost
{
    // Every currently-listed, fingerprint-resolved peer. Read fresh on each
    // resync rather than cached, since discovery adds and removes rows
    // continuously. Kept as a host question rather than read straight off
    // NetworkDiscoveryService.KnownDevices so this stays exactly the set the
    // user can actually see - a peer removed as a duplicate row is gone from
    // here but still known to discovery.
    IReadOnlyList<DiscoveredDevice> ListedPeers { get; }
}

// The P2P sync coordinator: when to sync, with whom, the pairing/trust
// handshake around it, and resolving a placeholder track back to the peer that
// holds it. Extracted from MainViewModel, where it was roughly 900 of that
// class's 2,700 lines and lived there only because the device sidebar rows did
// - see docs/ARCHITECTURE-REVIEW.md Tier 4.2.
//
// Raises PropertyChanged for the handful of values MainViewModel re-surfaces
// to XAML (IsSyncing, the paired-server pointer, reachability, force-sync
// state); MainViewModel forwards those onto its own bindable properties.
public sealed class PeerSyncCoordinator : ViewModelBase, IDisposable
{
    private readonly IPeerSyncHost _host;
    private readonly AppSettings _appSettings;
    private readonly AppSettingsStore? _appSettingsStore;
    private readonly DeviceIdentityStore? _deviceIdentityStore;
    private readonly PlaylistSyncService? _playlistSyncService;
    private readonly Library? _library;
    private readonly LibrarySyncService? _librarySyncService;
    private readonly LibraryDownloadService? _libraryDownloadService;

    // The half of sync that moves this device's own files towards the server,
    // for a device the server made an admin - see LibraryMirrorService.
    private readonly LibraryMirrorService? _libraryMirrorService;
    private readonly PeerPairingService? _peerPairingService;
    private readonly PeerTrackResolver? _peerTrackResolver;

    // Where a successfully-paired server's own public key is recorded, so
    // PeerHttpClient can pin its TLS certificate against it - see
    // PairWithServer. This device never approves anything else into it: it
    // does not serve, so nothing else ever asks.
    private readonly TrustedPeerStore? _trustedPeerStore;
    private readonly NetworkDiscoveryService? _networkDiscovery;
    private readonly PairedServerReachability? _reachability;
    private readonly DeviceIdentity? _deviceIdentity;
    private readonly DeviceSigningKey? _signingKey;
    private readonly ILogger _logger;

    private readonly DispatcherTimer _logPushTimer;

    public PeerSyncCoordinator(
        IPeerSyncHost host,
        AppSettings appSettings,
        AppSettingsStore? appSettingsStore,
        DeviceIdentityStore? deviceIdentityStore,
        ILogger<PeerSyncCoordinator> logger,
        NetworkDiscoveryService? networkDiscovery = null,
        PairedServerReachability? reachability = null,
        PlaylistSyncService? playlistSyncService = null,
        LibrarySyncService? librarySyncService = null,
        LibraryDownloadService? libraryDownloadService = null,
        PeerPairingService? peerPairingService = null,
        PeerTrackResolver? peerTrackResolver = null,
        TrustedPeerStore? trustedPeerStore = null,
        DeviceIdentity? deviceIdentity = null,
        DeviceSigningKey? signingKey = null,
        Library? library = null,
        LibraryMirrorService? libraryMirrorService = null)
    {
        _host                   = host;
        _appSettings            = appSettings;
        _appSettingsStore       = appSettingsStore;
        _deviceIdentityStore    = deviceIdentityStore;
        _logger                 = logger;
        _networkDiscovery       = networkDiscovery;
        _reachability           = reachability;
        _playlistSyncService    = playlistSyncService;
        _librarySyncService     = librarySyncService;
        _libraryDownloadService = libraryDownloadService;
        _libraryMirrorService   = libraryMirrorService;
        _peerPairingService     = peerPairingService;
        _peerTrackResolver      = peerTrackResolver;
        _trustedPeerStore       = trustedPeerStore;
        _deviceIdentity         = deviceIdentity;
        _signingKey             = signingKey;
        _library                = library;

        // A plain periodic tick that offers the paired Server whatever this
        // device has logged since the last successful push, entirely
        // independent of ScheduleContentSync's debounce. Only the log lines:
        // the catalog and playlists do not move because a line was logged, and
        // pulling them on this tick's cadence is what put a client permanently
        // over the server's bulk rate limit - see PushPendingLogsAsync.
        //
        // A debounce cannot work here: NetworkDiscoveryService's own routine
        // ~5s polling chatter (and, previously, this sync path's own
        // completion logging) fires at essentially the same cadence as
        // ContentSyncCooldown, so a timer that resets on every log line
        // would perpetually restart itself and never actually go quiet long
        // enough to fire at all - confirmed in practice as "still no new log
        // appearing after 5s" when this was first wired straight into
        // ScheduleContentSync. A periodic tick fires on a fixed wall-clock
        // schedule no matter how much log activity happens in between, which
        // is what actually delivers "new lines within roughly 5s" reliably.
        //
        // This used to be armed by an InMemoryLogStore.EntryAdded subscription
        // setting a "something was logged" flag, which the tick then required.
        // That flag was a proxy for "the server is missing something", and a
        // bad one in both directions. Discovery deliberately drops its own
        // repeating chatter to Trace once it settles (see HandleUnreachable,
        // and "info updated" firing only when something changed), so an idle
        // device emits nothing at Debug+, never re-arms, and stops pushing
        // outright - which is why a phone delivered exactly one snapshot per
        // launch while a desktop playing music (whose decode watchdog logs a
        // Warning about once a second) pushed every five seconds forever. In
        // the other direction the flag was consumed before the attempt, so
        // activity accumulated while no peer was listed was dropped rather
        // than deferred. LibrarySyncService now owns the real answer as a
        // per-peer high-water mark over the buffer, so this tick can simply
        // ask every time and cost nothing when there is nothing to send.
        _logPushTimer = new DispatcherTimer { Interval = ContentSyncCooldown };
        _logPushTimer.Tick += (_, _) => LogPushTick();
        _logPushTimer.Start();

        // What the tick's track-state push has to look at, kept up to date as
        // it happens rather than worked out by walking the library every tick -
        // see LibrarySyncService.MarkTrackStateChanged.
        if (library != null && librarySyncService != null)
        {
            _subscriptions.Add<EventHandler<TrackChangedEventArgs>>((_, e) => OnTrackChanged(e),
                h => library.TrackChanged += h, h => library.TrackChanged -= h);
            _subscriptions.Add<EventHandler>((_, _) => librarySyncService.MarkAllTrackStateChanged(),
                h => library.LibraryChanged += h, h => library.LibraryChanged -= h);
        }

        if (libraryMirrorService != null)
        {
            _subscriptions.Add<Action>(() => Dispatcher.UIThread.Post(() => OnPropertyChanged(nameof(UnwrittenWarning))),
                h => libraryMirrorService.UnwrittenChanged += h, h => libraryMirrorService.UnwrittenChanged -= h);
        }
    }

    // Edits and files from this device that the paired server could not write
    // into its music folder - see LibraryMirrorService.Unwritten and
    // LibraryWriteWarning.
    // Only the paired server's: a server this device has since left is not one
    // it can do anything about.
    public string? UnwrittenWarning =>
        string.Join("\n", new[]
        {
            _libraryMirrorService?.Unwritten is { } unwritten && unwritten.ServerFingerprint == PairedServerFingerprint
                ? LibraryWriteWarning.ForUnwritten(unwritten)
                : null,
            PairedServerFingerprint is { Length: > 0 } && _libraryMirrorService is { } mirror
                ? LibraryWriteWarning.ForCutShort(mirror.CutShortTitles)
                : null,
            PairedServerFingerprint is { Length: > 0 } && _libraryMirrorService is { } refusing
                ? LibraryWriteWarning.ForRefused(refusing.RefusedFiles)
                : null,
        }.Where(text => text != null)) is { Length: > 0 } warning ? warning : null;

    // ── Sync tracking ─────────────────────────────────────────────────────

    // Non-zero while at least one PlaylistSyncService/LibrarySyncService call
    // is in flight (see RunTrackedSync) - both services' merges fire
    // Library.LibraryChanged/PlaylistsUpdated unconditionally, even when
    // nothing actually changed (e.g. every song a peer reports already exists
    // locally). Without this guard, the debounced resync below
    // (ScheduleContentSync) would treat a sync's own merge as "a local change
    // just happened" and schedule another sync, which would merge again and
    // reschedule again, forever - two devices perpetually re-triggering each
    // other.
    private int _activeSyncCount;

    // Whether one of our own syncs is currently merging - MainViewModel's
    // Library.LibraryChanged/PlaylistsUpdated handlers consult this to tell a
    // sync's own merge apart from a genuine local change.
    public bool IsMergingOwnSync => _activeSyncCount > 0;

    // Drives the "syncing" spinner next to the paired server's name (desktop's
    // ServerPickerView, mobile's SettingsView) and its sidebar device row.
    // Only notifies on the 0-to-1/1-to-0 edges, not every increment/decrement,
    // since a playlist sync and a library sync run concurrently per peer and
    // the spinner should stay up for the whole overlapping span, not flicker
    // between them.
    public bool IsSyncing => _activeSyncCount > 0 || _uploadsInFlight > 0;

    // Rounds of LibraryMirrorService.UploadPendingAsync in flight. Its own
    // count rather than part of _activeSyncCount, because the two mean
    // different things to everything that reads them: a merge takes a moment
    // and its LibraryChanged is this device's own echo, while an upload can
    // take an afternoon, and a rescan that lands in the middle of one is a
    // real change that must still schedule a sync (IsMergingOwnSync). Both
    // keep the spinner up.
    private int _uploadsInFlight;

    // Tells the server about files that have gone from this device, ahead of
    // the pull that follows - see LibraryMirrorService.ReportVanishedAsync on
    // why that order. Never allowed to fail the sync it precedes.
    private async Task ReportVanishedTracks(DiscoveredDevice device)
    {
        if (_libraryMirrorService == null)
            return;

        try
        {
            await _libraryMirrorService.ReportVanishedAsync(device);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not report deleted songs to {Alias}", device.Alias);
        }
    }

    // Starts uploading whatever this device has that the server lacks, once a
    // sync has said what the server has. Not awaited by the sync that starts
    // it: a round is as long as the files are large, and "Sync Now" should
    // answer when the catalog is merged, not when the last album has gone up.
    private void StartUploads(DiscoveredDevice device, LibrarySyncResult result)
    {
        if (_libraryMirrorService == null || !result.Success || !device.WeAreAdmin)
            return;

        _ = UploadPendingAsync(device);
    }

    // Sends the server the tags edited on this device since it last had them.
    // Awaited as part of the sync, unlike the uploads: it is one small
    // request, and "I edited a title and pressed Sync Now" should mean the
    // title has gone by the time the button says so. Not held up by an upload
    // round either - an album going up for an hour does not make a retitle
    // wait an hour.
    private async Task PushTagEdits(DiscoveredDevice device, LibrarySyncResult result)
    {
        if (_libraryMirrorService == null || !result.Success || !device.WeAreAdmin)
            return;

        try
        {
            await _libraryMirrorService.PushTagEditsAsync(device);
            await _libraryMirrorService.PushArtEditsAsync(device);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not send edited tags and artwork to {Alias}", device.Alias);
        }
    }

    private async Task UploadPendingAsync(DiscoveredDevice device)
    {
        if (Interlocked.Increment(ref _uploadsInFlight) == 1)
            Dispatcher.UIThread.Post(NotifyIsSyncingChanged);
        try
        {
            var summary = await _libraryMirrorService!.UploadPendingAsync(device);

            // What the server made of them - its album ids, a Date Added it
            // had on record from before - and this device's plays of them,
            // which had nowhere to be reported until the songs had ids there.
            // One pull for the whole round, tracked like any other so its
            // merge is not mistaken for a local change.
            if (summary.Uploaded > 0)
                RunTrackedSync(() => _librarySyncService?.SyncWithAsync(device) ?? Task.CompletedTask);

            if (summary.TryAgainIn is { } wait)
                UploadAgainAsync(device, wait).Forget(_logger, "Uploading again");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Uploading to {Alias} stopped unexpectedly", device.Alias);
        }
        finally
        {
            if (Interlocked.Decrement(ref _uploadsInFlight) == 0)
                Dispatcher.UIThread.Post(NotifyIsSyncingChanged);
        }
    }

    private readonly CancellationTokenSource _disposed = new();
    private int _uploadAgainPending;

    // The round that sends files the last one left out for still arriving. One
    // at a time, however many rounds ask for it: it asks again itself if they
    // are not ready.
    private async Task UploadAgainAsync(DiscoveredDevice device, TimeSpan wait)
    {
        if (Interlocked.CompareExchange(ref _uploadAgainPending, 1, 0) != 0)
            return;

        try
        {
            await Task.Delay(wait, _disposed.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            Interlocked.Exchange(ref _uploadAgainPending, 0);
        }

        // The server may have a new address since.
        await UploadPendingAsync(_reachability?.PairedServerDevice is { } now && now.Fingerprint == device.Fingerprint ? now : device);
    }

    private void RunTrackedSync(Func<Task> syncCall)
    {
        // TriggerSyncIfReady/DebouncedContentSyncAsync can both run this from a
        // background thread (mDNS callback, debounce timer) - see CLAUDE.md's
        // Binding Notes on marshalling UI updates.
        if (Interlocked.Increment(ref _activeSyncCount) == 1)
            Dispatcher.UIThread.Post(NotifyIsSyncingChanged);
        _ = RunTrackedSyncAsync(syncCall);
    }

    // Several syncs that should look like one.
    //
    // Counted up for all of them before any is started, which is the whole
    // difference from calling RunTrackedSync in a row. Awaiting an
    // already-completed task continues inline, so starting the first sync can
    // run it to completion - and take the count back to zero - before the
    // second one has been counted at all. That is two notifications instead of
    // none in the middle, i.e. the spinner blinking off between a playlist
    // sync and the library sync that was supposed to be part of the same
    // gesture, which is exactly what IsSyncing's own remarks promise does not
    // happen. It showed up as a CI-only test failure (four IsSyncing edges
    // where two were expected) because a sync against a refused connection is
    // about the only one that ever finishes that fast.
    private void RunTrackedSyncs(params Func<Task>[] syncCalls)
    {
        if (syncCalls.Length == 0)
            return;

        if (Interlocked.Add(ref _activeSyncCount, syncCalls.Length) == syncCalls.Length)
            Dispatcher.UIThread.Post(NotifyIsSyncingChanged);

        foreach (var syncCall in syncCalls)
            _ = RunTrackedSyncAsync(syncCall);
    }

    private async Task RunTrackedSyncAsync(Func<Task> syncCall)
    {
        try
        {
            await syncCall();
        }
        finally
        {
            if (Interlocked.Decrement(ref _activeSyncCount) == 0)
                Dispatcher.UIThread.Post(NotifyIsSyncingChanged);
        }
    }

    private void NotifyIsSyncingChanged() => OnPropertyChanged(nameof(IsSyncing));

    // ── Content sync debounce ─────────────────────────────────────────────

    private CancellationTokenSource? _contentSyncCts;

    // "A few seconds" per the user request - long enough that a burst of rapid
    // local edits (e.g. reordering a playlist track-by-track, or a rescan
    // finding many files) settles into one sync instead of one per edit, short
    // enough that a peer notices a real change reasonably promptly.
    // Not const/readonly so MainViewModelSyncTriggerTests can shorten it.
    // Waiting out the real 5s in a test is not just slow: those tests pump the
    // shared headless Dispatcher, and occupying it for seconds at a time
    // destabilizes every other [AvaloniaFact] in the suite.
    internal static TimeSpan ContentSyncCooldown = TimeSpan.FromSeconds(5);

    // Fingerprints of devices already sync'd (or currently syncing) this app
    // session, so DeviceDiscovered re-firing for the same peer (e.g. once with
    // the mDNS-name fallback alias, again once /info resolves) doesn't start a
    // second, overlapping sync session. Cleared per-device on DeviceLost so a
    // peer that drops off and comes back later gets a fresh sync. Concurrent
    // dictionary because discovery events aren't guaranteed to arrive on one
    // fixed thread.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _syncedDeviceFingerprints = new();

    public void ForgetSyncedDevice(string fingerprint) => _syncedDeviceFingerprints.TryRemove(fingerprint, out _);

    // Called whenever a genuine local change happens to this device's library
    // or playlists: a rescan or download completing (Library.LibraryChanged, TrackChanged),
    // or a playlist being created/renamed/deleted/reordered/added-to (called
    // directly at each of those call sites - unlike LibraryChanged,
    // Library.PlaylistsUpdated only fires for a *sync's own* ReplacePlaylists
    // call, never for these ordinary local actions, per its own doc comment,
    // so there is no single event to hook for playlists the way there is for
    // tracks). Debounced: every call restarts the cooldown rather than
    // queuing another, so only the last change in a burst actually triggers
    // a sync. New log activity does NOT go through this path - see
    // _logPushTimer in the constructor for why a debounce cannot work for that.
    public void ScheduleContentSync()
    {
        _contentSyncCts?.Cancel();
        _contentSyncCts = new CancellationTokenSource();
        _ = DebouncedContentSyncAsync(_contentSyncCts.Token);
    }

    private async Task DebouncedContentSyncAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(ContentSyncCooldown, token);
        }
        catch (OperationCanceledException)
        {
            return; // A newer change restarted the cooldown - that call's own delay will fire instead.
        }

        RunPendingDeviceSyncs();
    }

    // Shared by the debounced path above (genuine library/playlist changes)
    // and _logPushTimer's independent periodic tick (new log activity) -
    // both ultimately just need "sync with whichever peer this Client is
    // paired to, right now."
    private void RunPendingDeviceSyncs()
    {
        var devices = PendingSyncDevices();
        if (devices.Count == 0)
            return;

        foreach (var device in devices)
        {
            if (IsCoolingOff(device.Fingerprint))
                continue;
            RunTrackedSyncs(
                () => SyncPlaylistsAsync(device),
                () => SyncLibraryAndConfirmTrust(device));
        }

        // Logged after RunTrackedSync has already incremented _activeSyncCount
        // for every device above (that increment is synchronous - see
        // RunTrackedSync), not before, so this line itself does not get
        // treated as new log activity by _logPushTimer while _activeSyncCount
        // is still 0 - logging it earlier caused every completed sync to
        // immediately re-schedule another one, forever, from its own message.
        _logger.LogInformation("Content sync running with {Count} known device(s): {Devices}",
            devices.Count, string.Join(", ", devices.Select(d => d.Alias)));
    }

    // Every currently-known, fingerprint-resolved peer this device should
    // bulk-sync with per SyncRolePolicy - not gated by
    // _syncedDeviceFingerprints (that dedup is specifically for "don't
    // double-sync from DeviceDiscovered re-firing at first contact" - see
    // TriggerSyncIfReady - and is orthogonal to resyncing on a later change).
    // Collapses to at most one device - the paired server - since that is the
    // only peer this device is allowed to dial at all.
    private List<DiscoveredDevice> PendingSyncDevices()
    {
        var pairedServerFingerprint = _appSettings.PairedServerFingerprint;
        return _host.ListedPeers
            .Where(d => d.Fingerprint.Length > 0 &&
                        SyncRolePolicy.MayRequestFrom(pairedServerFingerprint, d.Fingerprint))
            .ToList();
    }

    // Set for the duration of one tick's push, so a slow or hanging POST
    // doesn't have a second one stacked on top of it five seconds later. Only
    // ever touched from the timer's Tick and the continuation below, both on
    // the UI thread, so a plain bool is enough - and unlike _activeSyncCount
    // this deliberately does not drive IsSyncing: a log push is background
    // chatter, and blinking the spinner next to the server's name every five
    // seconds would read as the app perpetually syncing.
    private bool _logPushInFlight;

    // One firing of _logPushTimer. Internal rather than inline in the Tick
    // handler so a test can drive it directly: parking the headless dispatcher
    // long enough to let a real DispatcherTimer fire holds up every other
    // [AvaloniaFact] queued behind it - see MainViewModelSyncTriggerTests'
    // PumpUntil on why that is avoided throughout this suite.
    internal void LogPushTick()
    {
        if (_activeSyncCount != 0 || _librarySyncService == null)
            return;

        // Discovery emits only changes. Retry from this independent timer so
        // a failed fetch recovers even when /info keeps the same token.
        foreach (var device in PendingSyncDevices())
        {
            if (_syncRetries.Keys.Any(k => k.Fingerprint == device.Fingerprint))
                TriggerSyncIfReady(device);
        }
        if (_activeSyncCount != 0 || _logPushInFlight)
            return;

        // Runs whether or not there is anywhere to push to: draining the memory
        // ring onto disk is the half that must not depend on a server being
        // listed, since lines logged while nothing was reachable are exactly
        // the ones someone will later go looking for.
        _logPushInFlight = true;
        _ = PushPendingLogsAsync(PendingSyncDevices());
    }

    private async Task PushPendingLogsAsync(List<DiscoveredDevice> devices)
    {
        var allSucceeded = true;
        try
        {
            await _librarySyncService!.ArchiveOwnLogsAsync();
            foreach (var device in devices)
            {
                // On this tick rather than only on a catalog sync, because a
                // play does not move the catalog: its TrackChanged
                // deliberately does not schedule one (see Library's own
                // comment), so counts pushed only from SyncWithAsync would sit
                // here until something else happened to change the library.
                // Costs nothing when nothing changed - the push looks only at
                // tracks marked since the last one, sends no request when none
                // of them is news, and the
                // owner-state half stays silent entirely until a catalog pull
                // has told it what the server already holds.
                allSucceeded &= await _librarySyncService!.PushTrackStateAsync(device);
                allSucceeded &= await _librarySyncService!.PushLogsOnlyAsync(device);
            }
        }
        catch (Exception ex)
        {
            // LibrarySyncService normally converts transport failures to a
            // false result. Keep the fire-and-forget coordinator safe if an
            // unexpected implementation failure escapes that boundary.
            allSucceeded = false;
            _logger.LogDebug(ex, "Unexpected failure while pushing logs to the paired server");
        }
        finally
        {
            // A failed push stays pending on its own: LibrarySyncService only
            // advances a peer's watermark on a 2xx, so the next timer tick
            // re-offers the same lines - including after a remembered remote
            // address becomes reachable again.
            if (!allSucceeded)
                _logger.LogTrace("Log push did not fully succeed; the next tick will retry the same lines");
            _logPushInFlight = false;
        }
    }

    // A play, a star, an option or a resume position this device made is marked
    // for the next push. A resume position also pushes straight away: it is
    // recorded as playback stops - a pause, a track change, the app going to
    // the background - which is exactly when a listener is likely to pick the
    // track up on another device, and a phone locked a second later may not
    // run the next tick. Raised on whatever thread recorded it; the push starts
    // on the UI thread, where the peer list lives.
    private void OnTrackChanged(TrackChangedEventArgs e)
    {
        if (e.Source != ChangeSource.Local || (e.Change & TrackChange.TrackState) == 0)
            return;

        _librarySyncService!.MarkTrackStateChanged(e.Tracks);
        if (e.Change.HasFlag(TrackChange.ResumePosition))
            Dispatcher.UIThread.Post(() => _ = PushTrackStateNowAsync());
    }

    // Pushes whatever track state is pending to the paired server now rather
    // than on the next tick. The work goes to the thread pool, so a caller that
    // has to block on it - the desktop window closing, see App.axaml.cs - is
    // not waiting on continuations queued behind itself. Call on the UI thread,
    // which PendingSyncDevices reads from.
    public Task PushTrackStateNowAsync()
    {
        if (_librarySyncService is not { } sync)
            return Task.CompletedTask;

        var devices = PendingSyncDevices();
        if (devices.Count == 0)
            return Task.CompletedTask;

        return Task.Run(async () =>
        {
            foreach (var device in devices)
                await sync.PushTrackStateAsync(device);
        });
    }

    // ── Pairing and trust ─────────────────────────────────────────────────

    // Raised whenever the paired-server pointer or its trust state changes, so
    // MainViewModel can re-raise its own dependent properties and re-sync the
    // pinned sidebar row.
    public event EventHandler? PairingChanged;

    private void NotifyPairingChanged() => PairingChanged?.Invoke(this, EventArgs.Empty);

    public string? PairedServerFingerprint => _appSettings.PairedServerFingerprint;
    public string? PairedServerAlias       => _appSettings.PairedServerAlias;

    // True once the currently-paired server has actually approved this device
    // (see AppSettings.PairedServerTrustConfirmed).
    public bool IsPairedServerTrustConfirmed =>
        !string.IsNullOrEmpty(PairedServerFingerprint) && _appSettings.PairedServerTrustConfirmed;

    // The fingerprint of the key actually pinned for the paired server, derived
    // from the stored key rather than read from any label beside it.
    //
    // Deliberately not DiscoveredDevice.Fingerprint, which is what the thing
    // answering right now *claims* to be - showing that would confirm nothing,
    // since an impostor announces whatever it likes. This is the value every
    // later TLS handshake is measured against (PeerHttpClient.IsPinnedServerKey),
    // so it is the one worth putting in front of a user: someone who paired
    // with a bare code can read it off the server's own screen afterwards and
    // find out whether they pinned the right machine. SSH's model - verify
    // late rather than not at all. A device paired with a flower:// invite
    // checked this before it pinned anything (see PairingEntry) and needs no
    // second look.
    public string? PairedServerPinnedFingerprint
    {
        get
        {
            if (_trustedPeerStore == null || _appSettings.PairedServerFingerprint is not { Length: > 0 } paired)
                return null;
            return _trustedPeerStore.GetPublicKey(paired) is { Length: > 0 } key
                ? PairingEntry.FingerprintOf(key)
                : null;
        }
    }

    // Paired but not yet confirmed - the code was redeemed and the first sync
    // that proves the server really did accept it has not landed yet.
    public bool IsPairedServerAwaitingApproval =>
        !string.IsNullOrEmpty(PairedServerFingerprint) && !IsPairedServerTrustConfirmed;

    // Every currently-discovered server - the pool ServerPickerView (and
    // mobile's SettingsView) picks a pairing from. Everything discovery finds
    // is one now, so this is simply what it knows about. Unrelated to trust:
    // an untrusted server still appears here, it just will not sync until a
    // code has been redeemed against it.
    //
    // One entry per server that has said who it is. KnownDevices already
    // dedupes by fingerprint, but it deliberately keeps entries that have
    // none - an address that has never answered /info - since it cannot prove
    // those are duplicates of anything. For a *picker* that is the wrong
    // trade: an unidentified address is not a server anyone can pair with
    // (pairing pins a fingerprint), so each one only ever appeared as an
    // extra dead row labelled with a raw URL. Filtered here rather than in
    // either view, so both heads agree on what "an available server" is.
    public IEnumerable<DiscoveredDevice> AvailableServers =>
        _networkDiscovery?.KnownDevices.Where(d => !string.IsNullOrEmpty(d.Fingerprint))
        ?? Enumerable.Empty<DiscoveredDevice>();

    // What this device calls itself to the server (shown in its Devices list,
    // and against this device's log snapshots there) - see DeviceIdentity.Alias
    // for why this has to be user-editable rather than read from the OS. The
    // same DeviceIdentity instance is shared with NetworkDiscoveryService/
    // PlaylistSyncService/LibrarySyncService/LibraryDownloadService (see
    // App.axaml.cs), so mutating it here takes effect immediately - no restart
    // needed for a rename to reach the server's next answer.
    public string DeviceAlias
    {
        get => _deviceIdentity?.Alias ?? "";
        set
        {
            var trimmed = value.Trim();
            if (_deviceIdentity == null || string.IsNullOrEmpty(trimmed) || _deviceIdentity.Alias == trimmed)
                return;
            _logger.LogInformation("Device renamed: {Old} -> {New}", _deviceIdentity.Alias, trimmed);
            _deviceIdentity.Alias = trimmed;
            _ = (_deviceIdentityStore?.SaveAsync(_deviceIdentity) ?? Task.CompletedTask);
        }
    }

    // Manual pairing (see decision: this device picks its one server
    // explicitly, no automatic first-found pairing and no popup offering it
    // the moment a server is seen - the user has to go looking, via the
    // sidebar's device-detail Pair button or ServerPickerView) - called from
    // either of those.
    //
    // pairingCode is the whole of the authorization: a server is headless, so
    // there is nobody in front of it to tap Allow, and an admin issues a
    // one-time code instead (SYNC-PLAN.md, "Passwordless by design").
    //
    // It is also allowed to be a whole flower:// invite rather than a bare
    // code, and that is the case worth having: an invite names the server's
    // fingerprint, which is the only thing in this flow that did not arrive
    // over the connection being authenticated. See PairingEntry.
    public void PairWithServer(DiscoveredDevice device, string pairingCode)
    {
        var entry = PairingEntry.Parse(pairingCode);

        // Before anything is recorded, and before the code is spent. A
        // mismatch here means the thing answering at this address is not the
        // server the invite came from, and the two things that must not happen
        // in that case are handing it a live pairing code and leaving this
        // device half-paired to it.
        if (entry.RejectionFor(device.PublicKey) is { } mismatch)
        {
            _logger.LogWarning(
                "Refused to pair with {Alias} at {EndPoint}: it identifies itself as {Served}, but the invite named {Expected}",
                device.Alias, device.BaseUri, device.Fingerprint, entry.ExpectedFingerprint);
            PairingCodeRejected?.Invoke(this, mismatch);
            return;
        }

        _appSettings.PairedServerFingerprint = device.Fingerprint;
        _appSettings.PairedServerAlias = device.Alias;
        _appSettings.PairedServerIconEmoji = "";
        _appSettings.PairedServerIconToken = "";
        _appSettings.PairedServerTrustConfirmed = false; // a fresh request - see ConfirmServerTrust
        _ = (_appSettingsStore?.SaveAsync(_appSettings) ?? Task.CompletedTask);

        NotifyPairingChanged();
        // device is necessarily still live right now (it came from
        // AvailableServers, itself sourced from KnownDevices), so
        // Recompute() picks it up immediately rather than waiting for the
        // next DeviceDiscovered re-fire to notice.
        _reachability?.Recompute();

        // The server doesn't trust us yet, so a bulk sync attempt right now
        // would just get a flat 403 - a sync request is never itself treated
        // as a pairing attempt. Redeem the code first, and only start syncing
        // once that comes back accepted.
        RunTrackedSync(() => RedeemPairingCodeThenSyncAsync(device, entry));
    }

    // The code the admin issued *is* the approval, so there is no waiting
    // state at all - the redeem either comes back trusted or the code was
    // wrong, and the difference is known within one round trip. See
    // PeerPairingService.RedeemPairingCodeAsync.
    private async Task RedeemPairingCodeThenSyncAsync(DiscoveredDevice device, PairingEntry entry)
    {
        var rejection = await (_peerPairingService?.RedeemPairingCodeAsync(device, entry.Code)
                               ?? Task.FromResult<string?>("Pairing is not available on this device."));

        if (_appSettings.PairedServerFingerprint != device.Fingerprint)
            return;

        if (rejection != null)
        {
            // Roll the pairing straight back rather than leaving the UI in
            // "Waiting for server..." - nothing is coming. A bad code is a
            // retry, not a state to sit in.
            _logger.LogWarning(
                "Pairing code for {Alias} ({Fingerprint}) was rejected: {Reason}",
                device.Alias, device.Fingerprint, rejection);
            Dispatcher.UIThread.Post(UnpairServer);
            PairingCodeRejected?.Invoke(this, rejection);
            return;
        }

        // Record the server on this side too, which is what lets
        // PeerHttpClient pin its TLS certificate from here on instead of
        // falling back to ordinary chain validation a self-signed server
        // cannot pass - see DiscoveredDevice.PublicKey and PeerHttpClient.
        // IsPinnedServerKey. Skipped, rather than guessed at, if /info has
        // not produced a key yet: pinning nothing is a refusal, and pinning
        // the wrong thing is worse.
        //
        // Re-checked against the invite rather than trusted from the check in
        // PairWithServer: /info is polled continuously, so the key here is not
        // necessarily the one that passed a moment ago, and a pin recorded now
        // is what every later connection is measured against.
        if (entry.RejectionFor(device.PublicKey) is { } changed)
        {
            _logger.LogWarning(
                "{Alias} changed its identity key between the invite check and the redeem; not pinning it", device.Alias);
            Dispatcher.UIThread.Post(UnpairServer);
            PairingCodeRejected?.Invoke(this, changed);
            return;
        }

        // The fingerprint and the key both came from /info, so this catches no
        // attacker - it catches a server whose two identity fields disagree,
        // which would otherwise be recorded as a TrustedPeer whose pin and
        // whose signature checks are about different identities.
        if (device.PublicKey.Length > 0
            && PairingEntry.FingerprintOf(device.PublicKey) is { } derived
            && !string.Equals(derived, device.Fingerprint, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning(
                "{Alias} announced fingerprint {Announced} but a key deriving to {Derived}; not pinning it",
                device.Alias, device.Fingerprint, derived);
            Dispatcher.UIThread.Post(UnpairServer);
            PairingCodeRejected?.Invoke(this, "That server's identity is inconsistent, so it was not paired.");
            return;
        }

        if (_trustedPeerStore != null && device.PublicKey.Length > 0)
            await _trustedPeerStore.ApproveAsync(device.Fingerprint, device.Alias, device.PublicKey);

        ConfirmServerTrust(device.Fingerprint);
        _syncedDeviceFingerprints.TryAdd(device.Fingerprint, 0);
        await SyncPlaylistsAsync(device);
        await SyncLibraryAndConfirmTrust(device);
    }

    // Raised when a redeem came back rejected, so the view can say so instead
    // of the pairing simply appearing not to have happened. Deliberately an
    // event and not a piece of state: the message is about one attempt, and
    // the next keystroke in the code box should clear it. Carries the reason
    // as a finished, showable sentence - see PeerPairingService.
    // DescribeRejectionAsync for who phrases what.
    public event EventHandler<string>? PairingCodeRejected;

    // Marks the paired server as having actually approved this device - see
    // AppSettings.PairedServerTrustConfirmed's own doc comment. Called directly
    // once the code redeem comes back accepted, and again (a cheap no-op by then) after any later bulk sync attempt that
    // reaches the server and gets past its trust gate (a 403 surfaces as
    // LibrarySyncResult.Success == false, so a true here really does mean
    // approved, not just reachable) - belt-and-suspenders in case trust was
    // somehow confirmed one way but not the other. Ignores a result for anyone
    // other than the currently-paired fingerprint (e.g. a stale in-flight sync
    // completing just after an Unpair/re-pair to someone else).
    private void ConfirmServerTrust(string? fingerprint)
    {
        if (_appSettings.PairedServerTrustConfirmed)
            return;
        if (string.IsNullOrEmpty(fingerprint) || fingerprint != _appSettings.PairedServerFingerprint)
            return;
        _appSettings.PairedServerTrustConfirmed = true;
        _ = (_appSettingsStore?.SaveAsync(_appSettings) ?? Task.CompletedTask);
        Dispatcher.UIThread.Post(NotifyPairingChanged);
    }

    // "Last synced" for the Devices screen, stamped wherever a bulk sync with
    // the paired server actually came back successful - the forced one and the
    // discovery-driven one alike, since a user asking how fresh their library is
    // does not care which of the two fetched it. Same guard as
    // ConfirmServerTrust: a stale in-flight sync landing after an unpair must
    // not stamp a server this device is no longer paired to.
    private void RecordSyncedNow(string? fingerprint)
    {
        if (string.IsNullOrEmpty(fingerprint) || fingerprint != _appSettings.PairedServerFingerprint)
            return;

        _appSettings.PairedServerLastSyncedAt = DateTimeOffset.Now;
        _ = (_appSettingsStore?.SaveAsync(_appSettings) ?? Task.CompletedTask);
        Dispatcher.UIThread.Post(() => OnPropertyChanged(nameof(LastSyncedAt)));
    }

    // Null until this device has ever completed one with its current pairing.
    public DateTimeOffset? LastSyncedAt => _appSettings.PairedServerLastSyncedAt;

    // Wraps LibrarySyncService.SyncWithAsync with the ConfirmServerTrust hook
    // above - used anywhere a bulk sync is kicked off via RunTrackedSync
    // (TriggerSyncIfReady, RunPendingDeviceSyncs), which otherwise discards
    // the LibrarySyncResult. ForceSyncNow already awaits its own result
    // directly and calls ConfirmServerTrust itself instead of going through
    // this.
    private async Task SyncLibraryAndConfirmTrust(DiscoveredDevice device)
    {
        await ReportVanishedTracks(device);

        var result = await (_librarySyncService?.SyncWithAsync(device) ?? Task.FromResult(new LibrarySyncResult(false, 0, 0)));
        if (result.Success)
        {
            ConfirmServerTrust(device.Fingerprint);
            RecordSyncedNow(device.Fingerprint);
        }

        NoteThrottling(device, result);
        await ResyncPlaylistsIfTracksArrived(device, result);
        await PushTagEdits(device, result);
        StartUploads(device, result);
    }

    // The playlist sync and the catalog pull start together, so the playlist
    // one routinely resolves the server's entries against a library that does
    // not have them yet - on first contact, against an empty one - and keeps
    // what it could match. Once the pull has brought those songs in, another
    // pass picks the whole copies up (PlaylistSyncPlanner's superset rule);
    // without one, nothing asks again until some playlist next changes.
    private async Task ResyncPlaylistsIfTracksArrived(DiscoveredDevice device, LibrarySyncResult result)
    {
        if (!result.Success || result.AddedCount <= 0 || _playlistSyncService == null)
            return;

        await SyncPlaylistsAsync(device);
    }

    // How long to leave a peer alone after it says 429. One second longer than
    // the server's own window (SyncEndpoints.BulkLimiter is sixty requests a
    // minute) so that a retry lands after the budget has actually rolled over
    // rather than on the last moment of the window that refused it.
    private static readonly TimeSpan ThrottleCoolOff = TimeSpan.FromSeconds(61);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _throttledUntil = new();

    private sealed record SyncRetry(int Failures, DateTimeOffset NotBefore);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string Fingerprint, string Surface), SyncRetry> _syncRetries = new();
    internal Func<DateTimeOffset> RetryNow { get; set; } = () => DateTimeOffset.UtcNow;

    private void NoteSyncResult(DiscoveredDevice device, string surface, bool success)
    {
        var key = (device.Fingerprint, surface);
        if (success)
        {
            _syncRetries.TryRemove(key, out _);
            return;
        }

        _syncRetries.AddOrUpdate(key,
            _ => new SyncRetry(1, RetryNow() + TimeSpan.FromSeconds(5)),
            (_, previous) => new SyncRetry(previous.Failures + 1,
                RetryNow() + TimeSpan.FromSeconds(Math.Min(60, 5 * Math.Pow(2, Math.Min(4, previous.Failures))))));
        ForgetSyncedDevice(device.Fingerprint);
    }

    private bool RetryIsDue(string fingerprint) => !_syncRetries.Any(e =>
        e.Key.Fingerprint == fingerprint && RetryNow() < e.Value.NotBefore);

    private async Task SyncPlaylistsAsync(DiscoveredDevice device)
    {
        var result = _playlistSyncService == null ? new PlaylistSyncResult(true) : await _playlistSyncService.SyncWithAsync(device);
        NoteSyncResult(device, "playlists", result.Success);
        if (result.Throttled)
            _throttledUntil[device.Fingerprint] = RetryNow() + ThrottleCoolOff;
    }

    // A 429 is the one failure that is made worse by trying again, and this
    // client was doing exactly that: the log of a single launch shows two full
    // sync sessions five seconds apart and a third from the Sync Now button,
    // each spending budget it did not have and each refused. A sync session is
    // several bulk requests, so a client that restarts a few times - a phone
    // being backgrounded, or an afternoon of debugging - can hold itself out of
    // its own server indefinitely without a single thing being wrong.
    //
    // Only automatic syncs are held off. See ForceSyncNowAsync, where the
    // user's own button says what it is waiting for instead of spending a
    // request to be told again.
    private void NoteThrottling(DiscoveredDevice device, LibrarySyncResult result)
    {
        if (string.IsNullOrEmpty(device.Fingerprint))
            return;

        NoteSyncResult(device, "library", result.Success);

        if (result.Failure == SyncFailure.Throttled)
        {
            _throttledUntil[device.Fingerprint] = RetryNow() + ThrottleCoolOff;
            _logger.LogInformation(
                "{Alias} ({Fingerprint}) is rate limiting this device; not syncing automatically for {CoolOff}",
                device.Alias, device.Fingerprint, ThrottleCoolOff);
        }
        // A successful catalog request does not cancel a cool-off caused by
        // a concurrent playlist request. The timestamp expires on its own.
    }

    private bool IsCoolingOff(string? fingerprint) =>
        !string.IsNullOrEmpty(fingerprint)
        && _throttledUntil.TryGetValue(fingerprint, out var until)
        && RetryNow() < until;

    // ServerPickerView's "Unpair" action - must be called before pairing
    // with a different server (switching requires an explicit unpair-first
    // step, not a direct one-click switch).
    public void UnpairServer()
    {
        // Before the pointer is cleared, because clearing it is what makes the
        // fingerprint unrecoverable. Everything that server was the only source
        // of goes with the pairing: a placeholder is a promise it would serve
        // the file on request, and that promise is void the moment this runs.
        // Leaving them behind is how a client ended up sitting on a library of
        // 86 rows that could not be played and could not be got rid of - every
        // click logging "no currently paired, reachable origin device", every
        // relaunch carrying the same rows forward through a rescan that found
        // nothing (see Library.RemoveTracksFromOrigin, and the carry-forward
        // predicate in UpdateTracks that now refuses to keep them either).
        //
        // The fingerprint is cleared first, so a sync still under way cannot
        // merge that server's catalog back in once they are gone
        // (Library.MergeSyncedTracks asks IsOriginPaired).
        var origin = DeviceLibraryFolders.ForgetPairedServer(_appSettings, _library);

        // Drops the TLS pin along with the pairing - see PairWithServer for
        // why it was recorded. A certificate this device would have accepted
        // on the strength of a pairing should stop being acceptable the moment
        // the pairing does.
        if (origin != null && _trustedPeerStore != null)
            _ = _trustedPeerStore.RevokeAsync(origin);

        // Before the save below, so one write covers both this and the fields
        // cleared underneath it. The addresses are that server's account of
        // itself, kept only because we were paired with it - see
        // PairedServerReachability.ForgetReportedAddresses for what leaving
        // them behind costs.
        _reachability?.ForgetReportedAddresses();

        _appSettings.PairedServerAlias = null;
        _appSettings.PairedServerIconEmoji = "";
        _appSettings.PairedServerIconToken = "";
        _appSettings.PairedServerTrustConfirmed = false;
        _appSettings.PairedServerGrantsAdmin = false;
        _appSettings.PairedServerImportsMusicAppPlays = false;
        _appSettings.PairedServerVibePlaylists = null;
        _appSettings.PairedServerVibePercent = null;
        _appSettings.PairedServerEndlessPlay = null;
        _appSettings.PairedServerSongPathFormat = null;
        _appSettings.PairedServerSongPathFormatSince = null;
        _appSettings.SongsAwaitingServerPath = [];
        _appSettings.PairedServerLastSyncedAt = null;
        _ = (_appSettingsStore?.SaveAsync(_appSettings) ?? Task.CompletedTask);
        NotifyPairingChanged();
        _reachability?.Recompute();
    }


    // A paired Server no longer trusting us surfaces here every time this
    // device is in any kind of contact with it - not just while actively
    // syncing. Called on every DeviceDiscovered fire (fresh discovery, or a
    // changed /info field on an already-known peer - see
    // NetworkDiscoveryService.ResolveAliasAsync). This is what actually
    // catches a revoke that happened while this device wasn't reachable: the
    // next time the two are back in mDNS contact, the very first /info resolve
    // already carries the current answer, no separate "were we there for the
    // revoke" step required. PlaylistSyncService/LibrarySyncService's
    // PeerTrustRejected covers the same outcome slightly earlier if an actual
    // sync attempt happens to land first.
    public void HandlePeerTrustChanged(DiscoveredDevice device)
    {
        if (device.Fingerprint != PairedServerFingerprint)
            return;

        if (!device.TrustsUs)
        {
            HandleTrustRevoked(device.Alias, device.Fingerprint);
            return;
        }

        // The same answer carries whether this device administers the server,
        // which is remembered for the times the server is not there to ask -
        // see AppSettings.PairedServerGrantsAdmin.
        // And, for an administrator, whether the server counts Music.app's
        // plays itself - see AppSettings.PairedServerImportsMusicAppPlays.
        if (_appSettings.PairedServerGrantsAdmin != device.WeAreAdmin
            || _appSettings.PairedServerImportsMusicAppPlays != device.ServerImportsMusicAppPlays
            || (device.ServerVibePlaylists != null
                && (_appSettings.PairedServerVibePlaylists != device.ServerVibePlaylists
                    || _appSettings.PairedServerVibePercent != device.ServerVibePercent))
            || (device.ServerEndlessPlay != null && _appSettings.PairedServerEndlessPlay != device.ServerEndlessPlay)
            || (device.ServerSongPathFormat != null && _appSettings.PairedServerSongPathFormat != device.ServerSongPathFormat))
        {
            var adminChanged = _appSettings.PairedServerGrantsAdmin != device.WeAreAdmin;
            var vibesChanged = device.ServerVibePlaylists != null && _appSettings.PairedServerVibePlaylists != device.ServerVibePlaylists;
            _appSettings.PairedServerGrantsAdmin = device.WeAreAdmin;
            _appSettings.PairedServerImportsMusicAppPlays = device.ServerImportsMusicAppPlays;
            // And whether it makes Vibe Playlists, which only a server that
            // has heard of them says (AppSettings.PairedServerVibePlaylists).
            if (device.ServerVibePlaylists != null)
            {
                _appSettings.PairedServerVibePlaylists = device.ServerVibePlaylists;
                _appSettings.PairedServerVibePercent = device.ServerVibePercent;
            }
            if (device.ServerEndlessPlay != null)
                _appSettings.PairedServerEndlessPlay = device.ServerEndlessPlay;
            // And where it files added songs, which files this device's drops
            // too (MainViewModel.ImportPathFormat).
            if (device.ServerSongPathFormat is { } format && _appSettings.PairedServerSongPathFormat != format)
            {
                _logger.LogInformation("{Server} files added songs by {Format}, until now {Previous}",
                    device.Alias, SongPathFormat.From(format),
                    _appSettings.PairedServerSongPathFormat is { } previous ? SongPathFormat.From(previous).ToString() : "never said");
                _appSettings.PairedServerSongPathFormat = format;
                _appSettings.PairedServerSongPathFormatSince = DateTimeOffset.UtcNow;
            }
            _ = (_appSettingsStore?.SaveAsync(_appSettings) ?? Task.CompletedTask);

            // Being made an administrator, or no longer being one, changes
            // what this device takes in from Music.app (DeviceLibraryFolders).
            // The server starting or stopping Vibe Playlists changes whether
            // a phone's Playlists tab offers to make one (CanMakeVibePlaylists).
            if (adminChanged || vibesChanged)
                Dispatcher.UIThread.Post(NotifyPairingChanged);
        }
    }

    // The 403 counterpart to HandlePeerTrustChanged above - wired to
    // PlaylistSyncService/LibrarySyncService.PeerTrustRejected. Same handler,
    // same effect whether the revoke is noticed from a refused request or from
    // the /info poll.
    public void HandleTrustRevoked(string alias, string fingerprint)
    {
        if (fingerprint != PairedServerFingerprint)
            return;
        _logger.LogWarning("Paired server {Alias} ({Fingerprint}) no longer trusts us - clearing stale local pairing",
            alias, fingerprint);
        Dispatcher.UIThread.Post(UnpairServer);
    }

    // ── Reachability and forced sync ──────────────────────────────────────

    // Whether the Client's paired Server (if any) is currently reachable -
    // a thin pass-through to PairedServerReachability, the single source of
    // truth for this (see that class's own doc comment).
    public bool IsPairedServerReachable => _reachability?.IsReachable ?? false;

    // How the paired server is being reached, for the settings screens to show.
    // Null when it is not reached at all (the existing "Server not reachable"
    // text covers that) and empty for the ordinary case of being at home,
    // where naming the obvious would just be noise. Worth surfacing at all
    // because a fallback from the LAN to a possibly-relayed tailnet path is
    // silent, and "why has this got slow" otherwise has no answer anywhere in
    // the app. The address itself is named too, since "a remote address" on
    // its own leaves the obvious next question - which one? - unanswered. See
    // PairedServerReachability.Route.
    public string? PairedServerRouteDescription => _reachability switch
    {
        { Route: ServerRoute.Tailnet, PairedServerDevice: { } device } =>
            $"Connected over your tailnet: {device.BaseUri.Authority}",
        { Route: ServerRoute.Remote, PairedServerDevice: { } device } =>
            $"Connected over a remote address: {device.BaseUri.Authority}",
        _ => null,
    };

    // Addresses the user typed for a server they cannot discover - the
    // bootstrap case, and only that: a server paired with on the LAN reports
    // its own addresses and needs none of this. See
    // docs/REMOTE-ACCESS.md.
    public IEnumerable<string> ManualServerAddresses => _appSettings.ManualServerAddresses;

    // Returns the server if the address answered, and otherwise why it did
    // not. A caller shows the failure rather than leaving a row that will never
    // resolve - the overwhelmingly likely cause is a typo, and finding that out
    // at pairing time is far better than at the coffee shop. The device itself,
    // not just a bool, because the settings screen pairs with it in the same
    // gesture that added it (see ServerPickerView's Pair button) and would
    // otherwise have to go looking for what it just created.
    //
    // The text may also be a whole flower:// pairing link, pasted where an
    // address goes because that is where a person with a link and no address
    // will put it. That used to be dialled as an address, failed to parse, and
    // said "nothing answered at flower://pair?...". See AddServerFromInviteAsync.
    public async Task<ManualServerResult> AddManualServerAsync(string address)
    {
        var trimmed = address.Trim();
        if (trimmed.Length == 0 || _networkDiscovery == null)
            return new ManualServerResult(null, null);

        if (PairingInvite.TryParse(trimmed) is { } invite)
            return await AddServerFromInviteAsync(invite);

        // A link cut short is no address, so nothing is dialled or saved.
        if (trimmed.StartsWith(PairingInvite.Scheme + ":", StringComparison.OrdinalIgnoreCase))
            return new ManualServerResult(null, NetworkDiscoveryService.ExplainUnresolvable(trimmed));

        if (!_appSettings.ManualServerAddresses.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
        {
            _appSettings.ManualServerAddresses.Add(trimmed);
            _ = (_appSettingsStore?.SaveAsync(_appSettings) ?? Task.CompletedTask);
        }

        var device = await _networkDiscovery.AddRememberedAsync(trimmed);
        _reachability?.Recompute();
        NotifyPairingChanged();
        return device switch
        {
            { IsResponding: true } => new ManualServerResult(device, null),
            null => new ManualServerResult(null, NetworkDiscoveryService.ExplainUnresolvable(trimmed), IsSaved: true),
            _ => new ManualServerResult(null, device.LastFailure, IsSaved: true),
        };
    }

    // Every address the invite names, tried at once, keeping the one that
    // answers as the server the invite came from - the fingerprint decides,
    // not the address. The invite lists the address the admin's browser used
    // first and the server's public one after it, so at home the LAN wins and
    // away from home the public one does, with the user choosing neither.
    //
    // The invite's key is accepted for TLS before anything is dialled: a
    // device that has never paired has no pin for a self-signed certificate,
    // so without this the public https address - the only one that works away
    // from home - is refused on its certificate. See
    // PeerHttpClient.AcceptInvitedServerKey.
    //
    // Only the address that worked is kept. The rest are forgotten, since a
    // remembered address is never pruned and an invite can name addresses
    // that answer nowhere (a container's own, a LAN this device is not on);
    // once paired, the server reports its addresses itself.
    private async Task<ManualServerResult> AddServerFromInviteAsync(PairingInvite invite)
    {
        PeerHttpClient.AcceptInvitedServerKey(invite.Fingerprint);

        var attempts = invite.Hosts
            .Select(host => (Host: host, Device: _networkDiscovery!.AddRememberedAsync(host)))
            .ToList();
        await Task.WhenAll(attempts.Select(attempt => attempt.Device));

        var answered = attempts.FirstOrDefault(attempt =>
            attempt.Device.Result is { IsResponding: true } device
            && string.Equals(device.Fingerprint, invite.Fingerprint, StringComparison.OrdinalIgnoreCase));

        foreach (var attempt in attempts)
        {
            if (attempt.Host != answered.Host && !_appSettings.ManualServerAddresses.Contains(attempt.Host, StringComparer.OrdinalIgnoreCase))
                _networkDiscovery!.RemoveRemembered(attempt.Host);
        }

        if (answered.Host is { } kept && !_appSettings.ManualServerAddresses.Contains(kept, StringComparer.OrdinalIgnoreCase))
        {
            _appSettings.ManualServerAddresses.Add(kept);
            _ = (_appSettingsStore?.SaveAsync(_appSettings) ?? Task.CompletedTask);
        }

        _reachability?.Recompute();
        NotifyPairingChanged();

        if (answered.Host != null)
            return new ManualServerResult(answered.Device.Result, null, invite);

        // Something answered, just not as this server: the link is for another
        // one, or the address now belongs to something else.
        if (attempts.Any(attempt => attempt.Device.Result is { IsResponding: true }))
            return new ManualServerResult(null,
                "A server answered at that link's address, but it is not the one the link came from. Ask for a new link.",
                invite);

        var reasons = attempts
            .Select(attempt => attempt.Device.Result?.LastFailure is { } failure
                ? failure
                : $"{attempt.Host}: {NetworkDiscoveryService.ExplainUnresolvable(attempt.Host)}")
            .Distinct();
        _logger.LogInformation("No address in a pairing link answered as {Fingerprint}: {Reasons}",
            invite.Fingerprint, string.Join(" | ", reasons));

        // The address that matters most is named: the last one is the public
        // origin when there is one, i.e. the one that should have worked from
        // wherever this device is, and the LAN address before it failing is
        // no news away from home.
        var last = attempts[^1];
        return new ManualServerResult(null,
            last.Device.Result?.LastFailure ?? NetworkDiscoveryService.ExplainUnresolvable(last.Host),
            invite);
    }

    public void RemoveManualServer(string address)
    {
        if (!_appSettings.ManualServerAddresses.Remove(address))
            return;

        _ = (_appSettingsStore?.SaveAsync(_appSettings) ?? Task.CompletedTask);
        _networkDiscovery?.RemoveRemembered(address);
        _reachability?.Recompute();
        NotifyPairingChanged();
    }

    // "Sync Now" action (desktop's ServerPickerView, mobile's SettingsView) -
    // bypasses both _syncedDeviceFingerprints (the once-per-session dedup
    // TriggerSyncIfReady normally applies) and ScheduleContentSync's 5s
    // debounce, so the user can immediately retry a sync that appears stuck
    // or never completed (e.g. LibrarySyncService's own request timing out on
    // a large library) without waiting for the next discovery event or
    // relaunching the app. Requires the paired Server to be currently
    // discovered - same condition as IsPairedServerReachable.
    public bool CanForceSync => IsPairedServerReachable;

    // Set once ForceSyncNow's own awaited calls settle - unlike the automatic
    // trigger paths (TriggerSyncIfReady/DebouncedContentSyncAsync, which fire
    // RunTrackedSync and move on), this is a direct user action, so it's
    // worth reporting something more useful than silence: whether the peer
    // was actually reachable, and how many tracks changed, distinguishing
    // "reached the server but already up to date" from "couldn't reach it at
    // all" - both merge zero new tracks otherwise indistinguishably. Shown
    // next to the "Sync Now" button (desktop ServerPickerView, mobile
    // SettingsView).
    private string? _lastForceSyncResult;
    public string? LastForceSyncResult
    {
        get => _lastForceSyncResult;
        private set { _lastForceSyncResult = value; OnPropertyChanged(); }
    }

    // Bound directly to a command, so it has to be callable without an await -
    // hence the shim here over ForceSyncNowAsync, the awaitable body a test can
    // drive. Not `async void`: a throw on that path is unobserved by
    // TaskScheduler.UnobservedTaskException and tears the process down. Forget()
    // observes the fault and logs it instead.
    public void ForceSyncNow() => ForceSyncNowAsync().Forget(_logger, "Forced sync");

    public async Task ForceSyncNowAsync()
    {
        var pairedFingerprint = PairedServerFingerprint;
        if (string.IsNullOrEmpty(pairedFingerprint))
            return;
        var device = _reachability?.PairedServerDevice;
        if (device == null)
        {
            _logger.LogWarning("Force sync requested but paired server ({Fingerprint}) is not currently discovered", pairedFingerprint);
            LastForceSyncResult = "Server not currently found on the network";
            return;
        }

        // The button still answers while the cool-off runs, it just answers
        // without spending a request that is certain to be refused - and a
        // refused one costs the same budget as a useful one, so pressing it
        // repeatedly is how a minute's wait becomes several.
        if (IsCoolingOff(pairedFingerprint))
        {
            _logger.LogInformation("Force sync requested with {Alias} ({Fingerprint}) while it is rate limiting this device; not sending",
                device.Alias, device.Fingerprint);
            LastForceSyncResult = ForceSyncResultMessage.DescribeFailure(SyncFailure.Throttled);
            return;
        }

        _logger.LogInformation("Force sync requested with {Alias} ({Fingerprint})", device.Alias, device.Fingerprint);
        LastForceSyncResult = null;

        if (Interlocked.Increment(ref _activeSyncCount) == 1)
            NotifyIsSyncingChanged();
        try
        {
            await ReportVanishedTracks(device);

            var playlistTask = SyncPlaylistsAsync(device);
            var libraryTask = _librarySyncService?.SyncWithAsync(device) ?? Task.FromResult(new LibrarySyncResult(false, 0, 0));
            await Task.WhenAll(playlistTask, libraryTask);

            var libraryResult = await libraryTask;
            if (libraryResult.Success)
            {
                ConfirmServerTrust(device.Fingerprint);
                RecordSyncedNow(device.Fingerprint);
            }
            NoteThrottling(device, libraryResult);
            await ResyncPlaylistsIfTracksArrived(device, libraryResult);
            await PushTagEdits(device, libraryResult);
            StartUploads(device, libraryResult);

            LastForceSyncResult = ForceSyncResultMessage.Format(libraryResult);
            _logger.LogInformation("Force sync result: {Result}", LastForceSyncResult);
        }
        finally
        {
            if (Interlocked.Decrement(ref _activeSyncCount) == 0)
                NotifyIsSyncingChanged();
        }
    }

    // ── Discovery-driven sync triggers ────────────────────────────────────

    // The last Library.ChangeToken observed on each peer's /info answer (see
    // DiscoveredDevice.LibraryToken). Purely a change detector - the value
    // itself means nothing to this device.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _observedPeerLibraryTokens = new();

    // Closes ARCHITECTURE-REVIEW Tier 1.4's correctness gap: a change made on
    // the Server was never noticed while both apps stayed running, because
    // sync fired only on first mDNS contact (TriggerSyncIfReady) or a
    // debounced *local* change (ScheduleContentSync). The ~5s /info poll this
    // device already runs now carries the server's library token, so a
    // server-side edit shows up as that token changing and syncs promptly -
    // no new endpoint, no long-lived connection to keep alive on mobile.
    //
    // Runs *before* TriggerSyncIfReady in the DeviceDiscovered handler, so the
    // first observation of a peer can be told apart from a later change: that
    // first one is TriggerSyncIfReady's initial sync to make, not this one's.
    //
    // A redundant trigger was assumed to be cheap - LibrarySyncService sends
    // the token back as If-None-Match, so an unchanged catalog costs one 304 -
    // and for one whole class of trigger that assumption was wrong, because the
    // catalog had genuinely changed. This device reports what it plays; the
    // server records that against the track; the token moves; the poll below
    // sees a change and pulls all 16,116 tracks back to learn a play count it
    // is the one that reported. Then it plays the next track and does it again.
    // A phone's logs for one day of listening carry 396 of those against a
    // normal day's 34, and that is real CPU, allocation and radio time spent
    // alongside decoding, on the device least able to spare any of it.
    //
    // So a token this device's own reporting produced is not news. Every other
    // reason a token moves still is - the owner editing something, a rescan,
    // another listener's plays - and still syncs. See TrackStateReportHeaders
    // for the server half.
    //
    // Two tokens are watched, and they ask for different things. The catalog's
    // moving is a catalog pull. The listening token (Library.ListeningToken)
    // moves on every play anybody makes, which used to move the catalog's and
    // cost every other device the whole catalog for it - so on its own it is
    // only a GET /listening for the songs that moved (October C1.1). A catalog
    // pull brings the listening too, so when both move the pull is all.
    public void TriggerSyncIfPeerCatalogChanged(DiscoveredDevice device)
    {
        if (string.IsNullOrEmpty(device.Fingerprint))
            return;
        if (!SyncRolePolicy.MayRequestFrom(_appSettings.PairedServerFingerprint, device.Fingerprint))
            return;

        var catalogMoved = IsNewsFromPeer(
            _observedPeerLibraryTokens, device, device.LibraryToken, "library",
            (fingerprint, token) => _librarySyncService?.CausedPeerLibraryToken(fingerprint, token) == true);
        var listeningMoved = IsNewsFromPeer(
            _observedPeerListeningTokens, device, device.ListeningToken, "listening",
            (fingerprint, token) => _librarySyncService?.CausedPeerListeningToken(fingerprint, token) == true);
        if (!catalogMoved && !listeningMoved)
            return;

        // A failed request remains pending independently of this observed
        // token. The retry timer follows it after the rate-limit cool-off,
        // even when discovery has no further change to announce.
        if (IsCoolingOff(device.Fingerprint))
        {
            _logger.LogDebug(
                "{Alias} ({Fingerprint}) reports a changed library, but it is rate limiting this device; waiting",
                device.Alias, device.Fingerprint);
            return;
        }

        if (catalogMoved)
        {
            _logger.LogInformation("{Alias} ({Fingerprint}) reports a changed library ({Token}), syncing",
                device.Alias, device.Fingerprint, device.LibraryToken);
            RunTrackedSync(() => SyncLibraryAndConfirmTrust(device));
        }
        else
        {
            _logger.LogDebug("{Alias} ({Fingerprint}) reports new plays ({Token}), fetching them",
                device.Alias, device.Fingerprint, device.ListeningToken);
            RunTrackedSync(() => SyncListening(device));
        }
    }

    // The last Library.ListeningToken observed on each peer's /info answer.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _observedPeerListeningTokens = new();

    // Whether this /info answer's value of one token is a change worth acting
    // on: not the first sighting (that is TriggerSyncIfReady's initial sync to
    // make), not the same value again, and not this device's own echo.
    //
    // Recorded before any of those return, deliberately: the echo is then the
    // token to compare the *next* one against, so a real change that lands
    // after it still reads as a change.
    private bool IsNewsFromPeer(
        System.Collections.Concurrent.ConcurrentDictionary<string, string> observed, DiscoveredDevice device,
        string token, string what, Func<string, string, bool> causedHere)
    {
        if (string.IsNullOrEmpty(token))
            return false;

        var isFirstObservation = !observed.TryGetValue(device.Fingerprint, out var previousToken);
        observed[device.Fingerprint] = token;
        if (isFirstObservation || previousToken == token)
            return false;

        if (causedHere(device.Fingerprint, token))
        {
            _logger.LogDebug(
                "{Alias} ({Fingerprint}) reports a changed {What} token ({Previous} -> {Current}), but it is this device's own report coming back; not syncing",
                device.Alias, device.Fingerprint, what, previousToken, token);
            return false;
        }

        return true;
    }

    // Following the server's plays, and the catalog pull instead when that
    // will not do (LibrarySyncResult.CatalogNeeded).
    private async Task SyncListening(DiscoveredDevice device)
    {
        var result = await (_librarySyncService?.SyncListeningAsync(device) ?? Task.FromResult(new LibrarySyncResult(false, 0, 0)));
        if (result.CatalogNeeded)
        {
            await SyncLibraryAndConfirmTrust(device);
            return;
        }

        NoteThrottling(device, result);
    }

    // The last Library.PlaylistsToken observed on each peer's /info answer.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _observedPeerPlaylistsTokens = new();

    // TriggerSyncIfPeerCatalogChanged's twin for playlists. A playlist created,
    // renamed or deleted on another device reaches the server through that
    // device's /apply, and nothing told this one: the catalog trigger above
    // syncs tracks only, and the server's catalog token does not move for a
    // playlist anyway. So a phone left open kept the playlists it had at
    // launch until it made an edit of its own.
    //
    // This device's own /apply moves the token too, and that echo is left to
    // cost one playlist exchange rather than suppressed the way the catalog's
    // is: it is two small requests, and the second push is a no-op on the
    // server (Library.ReplacePlaylists skips an unchanged set without
    // announcing it), so the token does not move again and the exchange ends
    // there.
    public void TriggerSyncIfPeerPlaylistsChanged(DiscoveredDevice device)
    {
        if (string.IsNullOrEmpty(device.Fingerprint) || string.IsNullOrEmpty(device.PlaylistsToken))
            return;
        if (!SyncRolePolicy.MayRequestFrom(_appSettings.PairedServerFingerprint, device.Fingerprint))
            return;

        var isFirstObservation = !_observedPeerPlaylistsTokens.TryGetValue(device.Fingerprint, out var previousToken);
        _observedPeerPlaylistsTokens[device.Fingerprint] = device.PlaylistsToken;
        if (isFirstObservation || previousToken == device.PlaylistsToken)
            return;

        if (IsCoolingOff(device.Fingerprint))
        {
            _logger.LogDebug(
                "{Alias} ({Fingerprint}) reports changed playlists, but it is rate limiting this device; waiting",
                device.Alias, device.Fingerprint);
            return;
        }

        _logger.LogInformation("{Alias} ({Fingerprint}) reports changed playlists ({Previous} -> {Current}), syncing",
            device.Alias, device.Fingerprint, previousToken, device.PlaylistsToken);
        RunTrackedSync(() => SyncPlaylistsAsync(device));
    }

    // Runs a playlist sync session (Phase 2) and a library sync session
    // (Phase 3 - see LibrarySyncService) with a newly (re-)discovered device
    // once each. DeviceDiscovered fires more than once per peer (mDNS fallback
    // alias, then the resolved /info alias+fingerprint), so this only fires
    // once the fingerprint is known and only the first time per session. Both
    // share this one dedup gate/trigger even though library sync itself has no
    // initiator election (see LibrarySyncService) - there's still only one
    // "first contact" per peer per session worth reacting to.
    public void TriggerSyncIfReady(DiscoveredDevice device)
    {
        if (string.IsNullOrEmpty(device.Fingerprint))
            return;
        // This device only ever bulk-syncs with its one paired server - see
        // SyncRolePolicy.
        if (!SyncRolePolicy.MayRequestFrom(_appSettings.PairedServerFingerprint, device.Fingerprint))
            return;
        if (IsCoolingOff(device.Fingerprint) || !RetryIsDue(device.Fingerprint))
            return;
        if (!_syncedDeviceFingerprints.TryAdd(device.Fingerprint, 0))
            return;

        _logger.LogInformation("Starting initial or pending sync with {Alias} ({Fingerprint})",
            device.Alias, device.Fingerprint);
        RunTrackedSyncs(
            () => SyncPlaylistsAsync(device),
            () => SyncLibraryAndConfirmTrust(device));
    }

    // ── Peer track resolution ─────────────────────────────────────────────

    // Shared by DownloadTrackAsync and GetStreamUrl - delegates the actual
    // resolution (and the "only the currently paired server" gating that goes
    // with it) to PeerTrackResolver, the one place that logic lives - see that
    // class's own doc comment. This wrapper only adds the warning log, since a
    // user-initiated download/stream attempt failing is worth reporting,
    // unlike AlbumArtLoader's own (much more frequent, per-row) calls into the
    // same resolver.
    private DiscoveredDevice? ResolvePeerForTrack(Track track)
    {
        var device = _peerTrackResolver?.Resolve(track);
        if (device == null)
            _logger.LogWarning("Cannot resolve a peer for {Title}: no currently paired, reachable origin device", track.Title);
        return device;
    }

    // Downloads one placeholder track's audio from whichever peer currently
    // holds it - see LibraryDownloadService, SYNC-PLAN.md Phase 3's mobile
    // download button.
    public Task<TrackDownloadResult> DownloadTrackAsync(Track track) =>
        _libraryDownloadService?.DownloadAsync(track, ResolvePeerForTrack(track)) ?? Task.FromResult(TrackDownloadResult.Failed);

    // Counterpart to DownloadTrackAsync - see LibraryDownloadService.DeleteLocalFiles.
    // How many could not be deleted: all of them, with no service to do it.
    public int DeleteLocalFiles(IReadOnlyList<Track> tracks) =>
        _libraryDownloadService?.DeleteLocalFiles(tracks) ?? tracks.Count;

    private readonly SubscriptionBag _subscriptions = new();

    // Stops the log-push timer and detaches from the process-wide log store.
    // Owned by MainViewModel, which disposes this alongside its own
    // subscriptions - see docs/ARCHITECTURE-REVIEW.md Tier 2.3.
    public void Dispose()
    {
        _logPushTimer.Stop();
        _subscriptions.Dispose();
        _contentSyncCts?.Cancel();
        _disposed.Cancel();
    }
}

// What adding a server by address or by pairing link came to: the server when
// one answered, why not when none did, and the invite when the text was one -
// which carries the code too, so the caller can pair in the same gesture
// without asking for it again. IsSaved: the address did not answer, and is kept
// to be tried again.
public sealed record ManualServerResult(
    DiscoveredDevice? Server, string? Failure, PairingInvite? Invite = null, bool IsSaved = false)
{
    // One sentence for why, and one for what became of the address.
    public string StatusText(string address)
    {
        var why = Failure ?? $"Nothing answered at {address}.";
        return IsSaved ? $"{why} The address is saved, in case the server is only switched off." : why;
    }
}
