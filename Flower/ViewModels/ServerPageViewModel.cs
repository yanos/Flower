using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;

using Avalonia.Media;
using Avalonia.Threading;

using CommunityToolkit.Mvvm.Input;

using Flower.Services;

namespace Flower.ViewModels;

public enum ServerPageTab
{
    Overview,
    Devices,
    RemovedSongs,
    Logs,
}

public sealed class ServerPageTabRow(ServerPageTab tab, string name) : ViewModelBase
{
    public ServerPageTab Tab { get; } = tab;
    public string Name { get; } = name;

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

// The page of the server picked in the sidebar: how it is, who is connected,
// what was removed and its logs. What somebody chooses about it is in Settings.
//
// An administrator's device sees all of it. A listener's sees the server's
// identity, what it may do and Unpair, and a server not paired with offers a
// box for its invite.
public sealed partial class ServerPageViewModel : ViewModelBase
{
    // How often the page asks again for what changes by itself.
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(10);

    private readonly MainViewModel _main;
    private readonly TimeProvider _clock;
    private DispatcherTimer? _timer;
    private bool _pollInFlight;

    public ServerPageViewModel(MainViewModel main, TimeProvider? clock = null)
    {
        _main = main;
        _clock = clock ?? TimeProvider.System;
        Tabs =
        [
            new(ServerPageTab.Overview, "Overview") { IsSelected = true },
            new(ServerPageTab.Devices, "Devices"),
            new(ServerPageTab.RemovedSongs, "Removed songs"),
            new(ServerPageTab.Logs, "Logs"),
        ];
        main.PropertyChanged += OnMainPropertyChanged;
        main.ServerAdmin.PropertyChanged += OnServerAdminPropertyChanged;
        FollowRow();
        FollowSettings();
    }

    public MainViewModel Main => _main;

    // This device's settings, for the songs removed on it and the name others
    // see. Null in a browser.
    public SettingsViewModel? Device => _main.SettingsPage.Device;

    // ── Which server, and how it stands ───────────────────────────────────

    private SidebarItem? _row;

    public string Name => _row?.Name ?? "";
    public string IconEmoji => _row is { IsOrigin: true } ? Settings?.IconPreviewEmoji ?? "" : _row?.IconEmoji ?? "";
    public IImage? IconImage => _row is { IsOrigin: true } ? Settings?.IconPicture : _row?.IconImage;
    // A browser tab has no emoji font, and would draw an empty box.
    public bool ShowsEmoji => IconEmoji.Length > 0 && !OperatingSystem.IsBrowser();
    public bool ShowsImage => !ShowsEmoji && IconImage != null;
    public bool ShowsNoIcon => !ShowsEmoji && !ShowsImage;

    // The server a browser tab was loaded from, which it cannot unpair from.
    public bool IsOrigin => _row is { IsOrigin: true };
    public bool IsPaired => _row is { IsPairedServer: true };
    public bool IsUnpaired => _row is { IsPairedServer: false };
    public bool IsAwaitingApproval => IsPaired && !IsOrigin && !_main.IsPairedServerTrustConfirmed;
    public bool IsReachable => IsOrigin || (_row is { Device: not null } row && !row.ShowUnreachableIcon);
    public bool IsUnreachable => IsPaired && !IsReachable;
    public bool IsConnected => IsPaired && IsReachable && !IsAwaitingApproval;

    public bool IsAdministrator => IsOrigin || (IsPaired && !IsAwaitingApproval && (Settings != null || _main.AdministersPairedServer));
    public bool IsListener => IsPaired && !IsAwaitingApproval && !IsAdministrator;

    // The server's side of the page, once it has answered at least once.
    private SettingsViewModel? _settings;
    public SettingsViewModel? Settings => _settings;
    public bool ShowsTabs => IsAdministrator && Settings is { IsLoaded: true };
    public bool ShowsLoading => IsAdministrator && !ShowsTabs && IsReachable && Settings?.ErrorMessage == null;
    public string? LoadError => IsAdministrator && !ShowsTabs && IsReachable ? Settings?.ErrorMessage : null;

    // Without the tabs, what is left of the page for a paired device: the
    // server's identity and Unpair.
    public bool ShowsPairingOnly => IsPaired && !ShowsTabs;
    public bool CanUnpair => IsPaired && !IsOrigin;

    public string StatusText =>
        IsUnpaired ? "Not paired"
        : IsAwaitingApproval ? "Waiting for approval"
        : IsUnreachable ? "Can't be reached"
        : "Connected";

    public string? UnreachableText => !IsUnreachable ? null
        : LastReachedAt is { } at
            ? $"Last reached {SpokenTime.Ago(at, _clock.GetUtcNow())}. What needs a connection is off until it is back."
            : "What needs a connection is off until it is back.";

    private DateTimeOffset? _lastReachedAt;
    private DateTimeOffset? LastReachedAt =>
        _lastReachedAt is { } seen && (_main.LastSyncedAt is not { } synced || seen > synced) ? seen : _main.LastSyncedAt;

    public string? VersionText =>
        Settings?.ServerUpdate.Version ?? Settings?.Version ?? _row?.Device?.ServerVersion;

    public string? UpToDateText => ShowsLiveFacts && Settings!.ServerUpdate.IsUpToDate ? "Up to date" : null;

    // What only an answering server can vouch for.
    private bool ShowsLiveFacts => ShowsTabs && IsReachable;

    public string? SongCountText => ShowsTabs ? Settings!.SongCountText : null;

    // Leads to Settings, where it is installed.
    public string? UpdateText =>
        ShowsLiveFacts && Settings!.ServerUpdate.AvailableVersion is { } available ? $"{available} available" : null;

    // Tailscale and the allowed ranges get in either way, so shut to the
    // internet is not the same as local only.
    public string? InternetText => !ShowsLiveFacts ? null : Settings switch
    {
        { AcceptsInternet: false } => "Not open to the internet",
        { IsPubliclyReachable: true } => "Reachable from the internet",
        { IsPubliclyUnreachable: true } => "Not reachable from the internet",
        _ => "Internet access allowed",
    };

    public bool IsInternetFailing => ShowsLiveFacts && Settings is { AcceptsInternet: true, IsPubliclyUnreachable: true };

    // The key this device pinned when it paired, or a server's own, to be
    // compared with what the other side shows.
    public string? ServerId => IsOrigin ? Settings?.Fingerprint : _main.SelectedDevicePinnedFingerprint ?? Settings?.Fingerprint;

    public bool CanOpenInBrowser => IsAdministrator && !IsOrigin;
    public bool CanOpenSettings => ShowsTabs;

    // Off, with what it last showed, while the server cannot be reached.
    public bool IsServerSideEnabled => IsReachable;

    // What the last press on the page came to, where it failed.
    public string? PageError => ShowsTabs && IsReachable ? Settings?.ErrorMessage ?? Device?.ErrorMessage : null;

    public bool CanPair => IsUnpaired && _main.IsPairActionEnabled && !string.IsNullOrWhiteSpace(_main.PairingCode);

    public static string DeviceSongsTitle => $"On {ThisDevice.Name}";
    public bool ShowsDeviceSongs => Device is { HasRemovedFiles: true };

    public string UnpairTitle => $"Unpair {ThisDevice.Name}";

    // ── The tabs ──────────────────────────────────────────────────────────

    public IReadOnlyList<ServerPageTabRow> Tabs { get; }

    private ServerPageTab _tab;
    public ServerPageTab Tab
    {
        get => _tab;
        set
        {
            if (_tab == value)
                return;
            _tab = value;
            foreach (var row in Tabs)
                row.IsSelected = row.Tab == value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsOverview));
            OnPropertyChanged(nameof(IsDevices));
            OnPropertyChanged(nameof(IsRemovedSongs));
            OnPropertyChanged(nameof(IsLogs));
            FollowActivity();
        }
    }

    public bool IsOverview => ShowsTabs && Tab == ServerPageTab.Overview;
    public bool IsDevices => ShowsTabs && Tab == ServerPageTab.Devices;
    public bool IsRemovedSongs => ShowsTabs && Tab == ServerPageTab.RemovedSongs;
    public bool IsLogs => ShowsTabs && Tab == ServerPageTab.Logs;

    [RelayCommand]
    private void Select(ServerPageTabRow row) => Tab = row.Tab;

    [RelayCommand]
    private void ShowRemovedSongs() => Tab = ServerPageTab.RemovedSongs;

    [RelayCommand]
    private void ShowDevices() => Tab = ServerPageTab.Devices;

    [RelayCommand]
    private void OpenSettings() => _main.ShowSettings(SettingsSection.ServerGeneral);

    [RelayCommand]
    private void OpenSemanticAudioSettings() => _main.ShowSettings(SettingsSection.ServerSemanticAudio);

    // ── Coming and going ──────────────────────────────────────────────────

    private bool _isActive;
    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive == value)
                return;
            _isActive = value;
            if (value)
            {
                FollowRow();
                _ = Settings?.LoadAsync();
                _ = Device?.RefreshRemovedFilesAsync();
            }
            FollowActivity();
        }
    }

    private void FollowActivity()
    {
        var live = _isActive && ShowsTabs && IsReachable;
        Settings?.SetLogTabActive(live && Tab == ServerPageTab.Logs);
        Settings?.AiFeatures.SetActive(live && Tab == ServerPageTab.Overview);

        if (!live)
        {
            _timer?.Stop();
            return;
        }

        if (_timer == null)
        {
            _timer = new DispatcherTimer { Interval = PollInterval };
            _timer.Tick += OnTick;
        }
        _timer.Start();
    }

    private async void OnTick(object? sender, EventArgs e)
    {
        if (_pollInFlight || Settings is not { } settings)
            return;

        _pollInFlight = true;
        try
        {
            await settings.RefreshLiveAsync();
        }
        finally
        {
            _pollInFlight = false;
        }
    }

    private void OnMainPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.PairingCode):
            case nameof(MainViewModel.IsPairActionEnabled):
                OnPropertyChanged(nameof(CanPair));
                break;
            case nameof(MainViewModel.SelectedSidebarItem):
                FollowRow();
                break;
            case nameof(MainViewModel.SelectedDevice):
            case nameof(MainViewModel.IsPairedServerTrustConfirmed):
            case nameof(MainViewModel.AdministersPairedServer):
            case nameof(MainViewModel.PairedServerFingerprint):
            case nameof(MainViewModel.LastSyncedAt):
                Refresh();
                break;
        }
    }

    private void FollowRow()
    {
        if (_main.SelectedSidebarItem is not { Kind: SidebarItemKind.Device } row || ReferenceEquals(row, _row))
            return;

        if (_row != null)
            _row.PropertyChanged -= OnRowPropertyChanged;
        _row = row;
        row.PropertyChanged += OnRowPropertyChanged;
        _lastReachedAt = null;
        _wasReachable = IsReachable;
        Refresh();
    }

    private bool _wasReachable;

    private void OnRowPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_wasReachable != IsReachable)
        {
            if (_wasReachable)
                _lastReachedAt = _clock.GetUtcNow();
            _wasReachable = IsReachable;

            // Back again: what the page shows may be hours old.
            if (_wasReachable && _isActive)
                _ = Settings?.LoadAsync();
        }
        Refresh();
    }

    private void OnServerAdminPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ServerAdministrationViewModel.Settings))
            FollowSettings();
    }

    private void FollowSettings()
    {
        var settings = _main.ServerAdmin.Settings;
        if (ReferenceEquals(settings, _settings))
            return;

        if (_settings != null)
        {
            _settings.PropertyChanged -= OnSettingsPropertyChanged;
            _settings.ServerUpdate.PropertyChanged -= OnUpdatePropertyChanged;
            _settings.SetLogTabActive(false);
            _settings.AiFeatures.SetActive(false);
        }
        _settings = settings;
        if (settings != null)
        {
            settings.PropertyChanged += OnSettingsPropertyChanged;
            settings.ServerUpdate.PropertyChanged += OnUpdatePropertyChanged;
            if (_isActive)
                _ = settings.LoadAsync();
        }

        OnPropertyChanged(nameof(Settings));
        Refresh();
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SettingsViewModel.IsLoaded) or nameof(SettingsViewModel.ErrorMessage)
            or nameof(SettingsViewModel.PublicOrigin) or nameof(SettingsViewModel.AcceptsInternet)
            or nameof(SettingsViewModel.IsPubliclyReachable) or nameof(SettingsViewModel.SongCountText)
            or nameof(SettingsViewModel.Fingerprint) or nameof(SettingsViewModel.IconPicture))
        {
            Refresh();
        }
    }

    private void OnUpdatePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null or "" or nameof(ServerUpdateViewModel.Version)
            or nameof(ServerUpdateViewModel.AvailableVersion) or nameof(ServerUpdateViewModel.IsUpToDate))
        {
            OnPropertyChanged(nameof(VersionText));
            OnPropertyChanged(nameof(UpdateText));
            OnPropertyChanged(nameof(UpToDateText));
        }
    }

    // Everything here is worked out from the row, the pairing and the server's
    // settings, and any of them can change most of it.
    private void Refresh()
    {
        OnPropertyChanged(string.Empty);
        FollowActivity();
    }
}
