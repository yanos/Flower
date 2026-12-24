using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Avalonia.Threading;

using Flower.Persistence;
using Flower.Services;

namespace Flower.ViewModels;

/// <summary>A server found on this network, on the page for a library with no music.</summary>
public sealed record NearbyServer(string Fingerprint, string Name)
{
    public string PairLabel => $"Pair with {Name}";
}

/// <summary>
/// The desktop's Home, Songs, Albums and Artists while the library is empty:
/// the two ways to get music, or, on a paired device, why there is none yet.
/// The phone's is AddMusicView.
/// </summary>
public sealed class FirstMusicViewModel : ViewModelBase
{
    private readonly MainViewModel _main;
    private readonly AppSettings _settings;
    private int _scans;
    private bool _hasScanned;
    private bool _followsBusyStatus;

    public FirstMusicViewModel(MainViewModel main, AppSettings settings)
    {
        _main = main;
        _settings = settings;
        // The view model that owns this one, so there is nothing to detach.
        _main.PropertyChanged += OnMainChanged;
    }

    // Not in a browser, whose library is a server's and arrives by itself.
    public bool IsShown =>
        !_main.HostsOriginServer && _main.Library.Tracks.Count == 0
        && (_main.IsShowingHome || _main.IsShowingAlbumGrid || _main.IsShowingArtistPage
            || _main.SelectedSidebarItem?.Kind == SidebarItemKind.Songs);

    private bool IsPaired => !string.IsNullOrEmpty(_main.PairedServerFingerprint);

    // ── Looking through the folders ───────────────────────────────────────

    // Nothing is said about a scan until it has gone on for a moment
    // (DelayedBusyStatus), and nothing is offered before the first one ends:
    // it may be about to find the music.
    public bool ShowsScanning => !IsPaired && _scans > 0 && _main.BusyStatus.IsShown;
    public string? ScanProgress => _followsBusyStatus ? _main.BusyStatus.Text : null;

    /// <summary>Held while the library folders are scanned. From any thread.</summary>
    public IDisposable BeginScan()
    {
        OnUiThread(() =>
        {
            _scans++;
            if (!_followsBusyStatus && IsShown)
            {
                _followsBusyStatus = true;
                _main.BusyStatus.PropertyChanged += (_, _) => Refresh();
            }
            Refresh();
        });
        return new Scan(this);
    }

    private void EndScan() => OnUiThread(() =>
    {
        _scans--;
        _hasScanned = true;
        Refresh();
    });

    private static void OnUiThread(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
            action();
        else
            Dispatcher.UIThread.Post(action);
    }

    private sealed class Scan(FirstMusicViewModel owner) : IDisposable
    {
        private int _ended;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _ended, 1) == 0)
                owner.EndScan();
        }
    }

    // ── Paired, with nothing here yet ─────────────────────────────────────

    public bool ShowsServerWait => IsPaired;
    public string ServerWaitMessage => _main.EmptyServerLibraryMessage;
    public void ShowServer() => _main.ShowPairedServer();

    // ── The two ways ──────────────────────────────────────────────────────

    public bool ShowsWays => !IsPaired && _hasScanned && !ShowsScanning;

    /// <summary>What came of the folders already chosen, when they hold no songs.</summary>
    public string? NoSongsMessage
    {
        get
        {
            if (_scans > 0)
                return null;

            // Local is Flower's own, and starts out empty.
            var local = DeviceLibraryFolders.ListedLocal(_settings);
            var chosen = _settings.LibraryPaths
                .Where(p => local == null || !PathRules.For([p, local]).RootComparer.Equals(p, local))
                .ToList();
            return chosen.Count switch
            {
                0 => null,
                1 => $"No songs found in {chosen[0]}.",
                _ => $"No songs found in the {chosen.Count} folders you chose.",
            };
        }
    }

    public bool ShowsDropHint => _main.AcceptsDroppedSongs && DeviceLibraryFolders.ListedLocal(_settings) != null;

    public async Task AddFolderAsync(string path)
    {
        var folders = _settings.LibraryPaths;
        if (!folders.Contains(path, PathRules.For(folders.Append(path)).RootComparer))
            await _main.SaveLibraryPathsAsync([.. folders, path]);
        await _main.RescanLibraryAsync();
    }

    // ── Pairing ───────────────────────────────────────────────────────────

    private IReadOnlyList<NearbyServer> _nearbyServers = [];
    public IReadOnlyList<NearbyServer> NearbyServers
    {
        get => _nearbyServers;
        private set
        {
            // Discovery repeats itself every few seconds: the same servers
            // keep their rows, and the keyboard focus in them.
            if (!_nearbyServers.SequenceEqual(value))
                SetProperty(ref _nearbyServers, value);
        }
    }

    private string _invite = "";
    public string Invite
    {
        get => _invite;
        set
        {
            if (!SetProperty(ref _invite, value ?? ""))
                return;
            PairingStatus = null;
            OnPropertyChanged(nameof(CanPair));
        }
    }

    private string? _pairingStatus;
    public string? PairingStatus
    {
        get => _pairingStatus;
        private set => SetProperty(ref _pairingStatus, value);
    }

    private bool _isPairing;
    public bool IsPairing
    {
        get => _isPairing;
        private set
        {
            if (SetProperty(ref _isPairing, value))
                OnPropertyChanged(nameof(CanPair));
        }
    }

    public bool CanPair => !IsPairing && !string.IsNullOrWhiteSpace(Invite);

    /// <summary>
    /// Pairs with whatever was typed: an invite link (openInvite asks and
    /// pairs), a code for the one server nearby, or a server's address.
    /// </summary>
    public async Task PairAsync(Func<PairingInvite, Task> openInvite)
    {
        if (!CanPair)
            return;

        var text = Invite.Trim();
        IsPairing = true;
        PairingStatus = null;
        try
        {
            if (PairingInvite.TryParse(text) is { } invite)
            {
                PairingStatus = "Looking for the server…";
                await openInvite(invite);
                PairingStatus = null;
            }
            else if (IsBrowserInvite(text))
            {
                PairingStatus = "That invite is for a web browser. Open it in one, or ask for a flower:// link to pair this app.";
            }
            else if (IsCode(text))
            {
                PairWithCode(text);
            }
            else
            {
                await FindServerAsync(text);
            }
        }
        finally
        {
            IsPairing = false;
        }
    }

    /// <summary>Opens a nearby server's page, which has the box for its code.</summary>
    public void PairWith(NearbyServer server) => _main.ShowServerPage(server.Fingerprint, "");

    private void PairWithCode(string code)
    {
        if (NearbyServers is [var only])
            _main.ShowServerPage(only.Fingerprint, code);
        else
            PairingStatus = NearbyServers.Count == 0
                ? "No server found on this network. Connect to the server's network to use a code, or ask for an invite link instead."
                : "Choose the server this code is for, then enter the code there.";
    }

    private async Task FindServerAsync(string address)
    {
        PairingStatus = "Looking for the server…";
        var result = await _main.AddManualServerAsync(address);
        if (result.Server is not { } server)
            PairingStatus = result.StatusText(address);
        else
            PairingStatus = _main.ShowServerPage(server.Fingerprint, "") ? null : $"Found {server.Alias}. Choose it below to enter its code.";
    }

    private static bool IsBrowserInvite(string text) =>
        Uri.TryCreate(text, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
        && uri.Fragment.Length > 1;

    // Five letters and digits; "nas.local" and "10.0.0.5" are addresses.
    private static bool IsCode(string text) => text.Length == 5 && text.All(char.IsAsciiLetterOrDigit);

    // ── Keeping up ────────────────────────────────────────────────────────

    private void OnMainChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.PageTitle) or nameof(MainViewModel.PairedServerFingerprint)
            or nameof(MainViewModel.PairedServerAlias) or nameof(MainViewModel.IsPairedServerReachable)
            or nameof(MainViewModel.AvailableServers))
            Refresh();
    }

    public void Refresh()
    {
        if (IsShown)
        {
            NearbyServers = _main.AvailableServers
                .Select(d => new NearbyServer(d.Fingerprint, string.IsNullOrWhiteSpace(d.Alias) ? d.Origin : d.Alias))
                .ToList();
        }
        OnPropertyChanged(nameof(IsShown));
        OnPropertyChanged(nameof(ShowsScanning));
        OnPropertyChanged(nameof(ScanProgress));
        OnPropertyChanged(nameof(ShowsServerWait));
        OnPropertyChanged(nameof(ServerWaitMessage));
        OnPropertyChanged(nameof(ShowsWays));
        OnPropertyChanged(nameof(NoSongsMessage));
        OnPropertyChanged(nameof(ShowsDropHint));
    }
}
