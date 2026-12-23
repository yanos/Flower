using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging;

using Flower.Persistence;
using Flower.Services;

namespace Flower.ViewModels;

// Administering the paired server: its settings, drafted and saved on the
// Settings page and watched on the server's own, and "Open in browser" for the
// server's own page. What it needs of the shell is which server may be
// administered right now (Show), and a way to sign as this device.
public sealed class ServerAdministrationViewModel : ViewModelBase
{
    private readonly Func<HttpClient, Func<Uri>, ServerAdminClient> _clientFor;
    private readonly AppSettings _appSettings;
    private readonly AppSettingsStore? _appSettingsStore;
    private readonly ILogger _logger;
    private readonly Func<string?, IBusyScope>? _beginBusyScope;
    private readonly string? _ownFingerprint;

    // beginBusyScope is the window's status bar, where a rescan started from a
    // server's settings is followed (ServerRescanWatch).
    public ServerAdministrationViewModel(
        Func<HttpClient, Func<Uri>, ServerAdminClient> clientFor,
        AppSettings appSettings, AppSettingsStore? appSettingsStore, ILogger logger,
        Func<string?, IBusyScope>? beginBusyScope = null, string? ownFingerprint = null)
    {
        _ownFingerprint = ownFingerprint;
        _clientFor = clientFor;
        _appSettings = appSettings;
        _appSettingsStore = appSettingsStore;
        _logger = logger;
        _beginBusyScope = beginBusyScope;
    }

    // ── The server's settings ─────────────────────────────────────────────

    // Null while there is nothing to administer. Kept while the server is away,
    // with the draft in it: only another pairing takes it down.
    private SettingsViewModel? _settings;
    public SettingsViewModel? Settings
    {
        get => _settings;
        private set => SetProperty(ref _settings, value);
    }

    // One client for as long as the app runs: the settings read, save and tail
    // a log on demand.
    private HttpClient? _adminHttp;

    // Where each server was last reached. The client asks for every request, so
    // a server that moves between home and the tailnet keeps its settings.
    private readonly Dictionary<string, Uri> _addresses = new();
    private readonly Dictionary<string, SettingsViewModel> _kept = new();

    // The server to administer, by the fingerprint paired with, and where it
    // answers now, or null while it is away.
    public void Show(string? fingerprint, DiscoveredDevice? device)
    {
        if (string.IsNullOrEmpty(fingerprint))
        {
            Settings = null;
            return;
        }

        if (device != null)
            _addresses[fingerprint] = device.BaseUri;

        // Never reached this session, so there is nowhere to ask yet.
        if (!_addresses.ContainsKey(fingerprint))
        {
            Settings = null;
            return;
        }

        if (!_kept.TryGetValue(fingerprint, out var settings))
            _kept[fingerprint] = settings = Create(fingerprint, device?.Alias ?? "the server");
        Settings = settings;
    }

    // The server a browser tab was loaded from, whose client signs with the
    // tab's own key. Null once the tab may no longer administer it.
    public void ShowOrigin(Func<SettingsViewModel>? create) =>
        Settings = create == null ? null : Settings ?? create();

    private SettingsViewModel Create(string fingerprint, string name)
    {
        _adminHttp ??= PeerHttpClient.Create(TimeSpan.FromSeconds(15));
        var client = _clientFor(_adminHttp, () => _addresses[fingerprint]);
        var rescans = new ServerRescanWatch(client.GetLibraryStatusAsync, _beginBusyScope, $"Scanning {name}", logger: _logger);
        return new SettingsViewModel(
            new RemoteServerSettingsBackend(client, rescans, () => Task.FromResult(_ownFingerprint)), _appSettings, _appSettingsStore);
    }

    // ── Open in Browser ───────────────────────────────────────────────────

    // Set when minting a browser session against the server failed - most
    // usefully when this device is paired but not an administrator, which is
    // an ordinary outcome and so is said inline next to the button rather than
    // raised as a dialog. Same treatment as PairingCodeError.
    private string? _openError;
    public string? OpenError
    {
        get => _openError;
        private set => SetProperty(ref _openError, value);
    }

    // An error is about one server: the selection moving on takes it away.
    public void ForgetOpenError() => OpenError = null;

    private bool _isOpening;
    public bool IsOpening
    {
        get => _isOpening;
        private set => SetProperty(ref _isOpening, value);
    }

    // Opens the server's own settings page in the OS browser.
    //
    // A browser tab holds its own WebCrypto keypair and pairs like any other
    // device (see BrowserPeerCredentials), so what this hands over is not a
    // credential for the tab to *use* but a one-time, admin-granting pairing
    // code for it to spend on becoming a device. In the URL fragment rather than
    // the query string because a fragment is never sent to the server as part of
    // the request, so the code cannot end up in an access log on the way in.
    //
    // Opening this a second time for a tab that already paired issues a code
    // nothing needs, which the tab's redeem attempt spends harmlessly. That is
    // cheap enough not to be worth a round-trip to find out first, and it is
    // also the way back in after site data is cleared.
    public async Task OpenInBrowserAsync(DiscoveredDevice device)
    {
        OpenError = null;
        IsOpening = true;
        try
        {
            using var http = PeerHttpClient.Create(TimeSpan.FromSeconds(15));
            var client = _clientFor(http, () => device.BaseUri);

            var pairing = await client.IssuePairingCodeAsync(grantsAdmin: true);
            if (!PlatformShell.OpenUrl(pairing.BrowserUrl))
                OpenError = "Could not open a browser.";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not open the settings page for {Device}", device.BaseUri);
            OpenError = ex is ServerAdminException ? ex.Message : "Could not reach that server.";
        }
        finally
        {
            IsOpening = false;
        }
    }
}
