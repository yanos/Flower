using System;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using CommunityToolkit.Mvvm.Input;

using Flower.Services;

namespace Flower.ViewModels;

// A server's version on its settings page: the channel it takes updates from,
// installing one, and restarting it. Everything here applies at once rather
// than on Save.
//
// Installing and restarting both end with the server going away and coming
// back, so both are followed by polling until a different run of it answers
// (ServerUpdateDto.InstanceId).
//
// The paired server's, on an administrator's app, is also the notice across
// a desktop's page and atop a phone's Home (MainViewModel.PairedServerUpdate),
// kept current by CheckQuietlyAsync.
public sealed partial class ServerUpdateViewModel(ISettingsBackend backend, TimeProvider? clock = null) : ViewModelBase
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    // How long a server may be silent before this says so. Starting on a
    // large library over a slow disk takes a while.
    internal static readonly TimeSpan ComeBackTimeout = TimeSpan.FromMinutes(3);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    private ServerUpdateDto? _status;

    // Replaced whatever the server says while it is being waited for.
    private string? _message;

    public bool IsOffered => backend.Capabilities.ServerUpdates && !_isUnsupported;

    // A server from before this, which answers 404.
    private bool _isUnsupported;

    private bool _isChecking;

    // Installing or restarting: from the press until the new run answers.
    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            _isBusy = value;
            Changed();
        }
    }

    public string? Version => _status?.Version;

    // The version offered, while one is.
    public string? AvailableVersion => _status?.Available;

    // Only once a check has said so.
    public bool IsUpToDate => _status is { Available: null, Error: null, CheckedAt: not null } && !_isChecking;

    public bool HasUpdate => _status?.Available != null;

    public bool CanInstall => _status is { Available: not null, CanInstall: true } && !IsBusy;

    public bool ShowsInstall => _status is { Available: not null, CanInstall: true };

    public bool CanCheck => _status != null && !_isChecking && !IsBusy;

    public bool CanRestart => _status is { CanRestart: true } && !IsBusy;

    public bool CanChangeChannel => _status is { ChannelOverriddenBy: null } && !IsBusy && !_isChecking;

    public string? ChannelLockMessage => _status?.ChannelOverriddenBy is { } source ? $"Set by {source}." : null;

    // As the server last said it, or the one it is being asked for.
    private UpdateChannel? _asking;
    public UpdateChannel Channel
    {
        get => _asking is { } asking ? asking : Enum.TryParse<UpdateChannel>(_status?.Channel, out var channel) ? channel : UpdateChannel.Stable;
        set
        {
            if (_status != null && value != Channel)
                _ = SetChannelAsync(value);
        }
    }

    // The phone's radio buttons, one tap each.
    public bool IsStable
    {
        get => Channel == UpdateChannel.Stable;
        set => PickIfTicked(value, UpdateChannel.Stable);
    }

    public bool IsBeta
    {
        get => Channel == UpdateChannel.Beta;
        set => PickIfTicked(value, UpdateChannel.Beta);
    }

    public bool IsDev
    {
        get => Channel == UpdateChannel.Dev;
        set => PickIfTicked(value, UpdateChannel.Dev);
    }

    private void PickIfTicked(bool ticked, UpdateChannel channel)
    {
        if (ticked)
            Channel = channel;
    }

    public string ChannelNote => AppUpdatesViewModel.Describe(Channel);

    // Two presses, as Delete Files: it cuts off whoever is listening, and a
    // dialog has nowhere to be in a browser tab.
    private bool _restartArmed;
    public string RestartLabel => _restartArmed ? "Restart now?" : "Restart…";

    public string StatusText => _message ?? Describe(_status);

    // The notice: an update this server can install, until its close button,
    // which lasts until another version is offered or the app restarts. Once
    // installing starts it stays, to say how that ended.
    private string? _dismissedVersion;
    private bool _noticeHeld;

    public bool ShowsNotice =>
        IsOffered && (_noticeHeld || (ShowsInstall && _status!.Available != _dismissedVersion));

    public string NoticeText =>
        _message ?? (_status is { State: ServerUpdateStates.Idle, Error: null, Available: { } available }
            ? $"Your server can update to Flower {available}. Installing it restarts the server, which stops playback for everyone listening."
            : StatusText);

    [RelayCommand]
    private void DismissNotice()
    {
        _dismissedVersion = _status?.Available;
        _noticeHeld = false;
        Changed();
    }

    private string Describe(ServerUpdateDto? status)
    {
        if (status is null)
            return "";

        var available = status.Available;
        return status.State switch
        {
            ServerUpdateStates.Downloading => status.Progress is { } progress
                ? $"Downloading Flower {available}… {(int)(progress * 100)}%"
                : "Downloading…",
            ServerUpdateStates.Installing => $"Installing Flower {available}…",
            ServerUpdateStates.Restarting => $"Restarting into Flower {available}…",
            _ when _isChecking => "Checking for updates…",
            _ when status.Error is { } error => error,
            _ when available != null && status.CannotInstallReason is { } reason => $"Flower {available} is available. {reason}",
            _ when available != null => $"Flower {available} is available. Installing it restarts the server.",
            _ when status.CheckedAt is { } at =>
                $"Flower {status.Version} is up to date. Last checked {at.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)}.",
            _ => $"Flower {status.Version}.",
        };
    }

    // Told on every load of the page. Not awaited by it: this waits on GitHub,
    // and the rest of the page does not.
    public async Task LoadAsync(CancellationToken ct = default)
    {
        if (!IsOffered || IsBusy)
            return;

        _message = null;
        Disarm();
        try
        {
            await AskAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Say($"Couldn't ask the server about updates: {ex.Message}");
        }
    }

    // The notice's own look, now and then: what LoadAsync does, without
    // wiping what the page says or saying why the server could not be asked.
    // False when it could not.
    public async Task<bool> CheckQuietlyAsync(CancellationToken ct = default)
    {
        if (!IsOffered || IsBusy || _isChecking)
            return false;

        try
        {
            await AskAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    private async Task AskAsync(CancellationToken ct)
    {
        try
        {
            Show(await backend.LoadServerUpdateAsync(ct));
            if (_status!.State is ServerUpdateStates.Downloading or ServerUpdateStates.Installing or ServerUpdateStates.Restarting)
            {
                // Another administrator's, or this one's before it left the page.
                await FollowAsync(_status.InstanceId, _status.Version);
                return;
            }

            await CheckAsync(force: false, ct);
        }
        catch (ServerAdminException ex) when (ex.Status == HttpStatusCode.NotFound)
        {
            _isUnsupported = true;
            Changed();
        }
    }

    [RelayCommand]
    private async Task CheckNowAsync()
    {
        _message = null;
        try
        {
            await CheckAsync(force: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Say($"Couldn't ask the server about updates: {ex.Message}");
        }
    }

    private async Task CheckAsync(bool force, CancellationToken ct = default)
    {
        _isChecking = true;
        Changed();
        try
        {
            Show(await backend.CheckServerUpdateAsync(force, ct));
        }
        finally
        {
            _isChecking = false;
            Changed();
        }
    }

    private async Task SetChannelAsync(UpdateChannel channel)
    {
        _message = null;
        _asking = channel;
        _isChecking = true;
        Changed();
        try
        {
            Show(await backend.SetServerUpdateChannelAsync(channel));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Say($"Couldn't change the update channel: {ex.Message}");
        }
        finally
        {
            _asking = null;
            _isChecking = false;
            Changed();
        }
    }

    [RelayCommand]
    private Task InstallAsync()
    {
        if (!CanInstall)
            return Task.CompletedTask;

        _noticeHeld = true;
        return RunAsync("install the update", () => backend.InstallServerUpdateAsync());
    }

    [RelayCommand]
    private Task RestartAsync()
    {
        if (!CanRestart)
            return Task.CompletedTask;

        if (!_restartArmed)
        {
            _restartArmed = true;
            OnPropertyChanged(nameof(RestartLabel));
            return Task.CompletedTask;
        }

        return RunAsync("restart the server", () => backend.RestartServerAsync(), "Restarting the server…");
    }

    private async Task RunAsync(string what, Func<Task<ServerUpdateDto>> start, string? message = null)
    {
        Disarm();
        IsBusy = true;
        Say(message);
        try
        {
            var before = await start();
            Show(before);
            await FollowAsync(before.InstanceId, before.Version);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Say($"Couldn't {what}: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    // Until another run of the server answers, or this one says it failed.
    private async Task FollowAsync(string instanceId, string version)
    {
        IsBusy = true;
        try
        {
            // Since it was last known to be getting on with it.
            var since = _clock.GetUtcNow();
            while (true)
            {
                await Task.Delay(PollInterval, _clock);
                try
                {
                    var status = await backend.LoadServerUpdateAsync();
                    Show(status);

                    if (status.InstanceId != instanceId)
                    {
                        Say(Back(version, status));
                        return;
                    }

                    if (status.State == ServerUpdateStates.Failed)
                    {
                        Say(null);
                        return;
                    }

                    if (status.State is ServerUpdateStates.Downloading or ServerUpdateStates.Installing)
                    {
                        Say(null);
                        since = _clock.GetUtcNow();
                    }
                    else if (_clock.GetUtcNow() - since >= ComeBackTimeout)
                    {
                        Say("The server has not restarted. Check it where it runs.");
                        return;
                    }
                }
                catch (Exception ex) when (IsAway(ex))
                {
                    Say("Waiting for the server to come back…");
                    if (_clock.GetUtcNow() - since >= ComeBackTimeout)
                    {
                        Say("The server has not come back. Check it where it runs.");
                        return;
                    }
                }
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static string Back(string before, ServerUpdateDto status)
    {
        if (status.Version == before)
            return status.Error ?? $"The server restarted. Flower {status.Version}.";

        // This page is the server's own, from before.
        var reload = OperatingSystem.IsBrowser() ? " Reload this page to use it." : "";
        return $"The server now runs Flower {status.Version}.{reload}";
    }

    // Closed, refusing, a proxy with nothing behind it, or not up enough yet
    // to say who anyone is: what a restart looks like from here. Anything the
    // server itself refuses is an answer.
    private static bool IsAway(Exception ex) =>
        ex is HttpRequestException or OperationCanceledException or System.IO.IOException
        || (ex is ServerAdminException { Code: null } refused && !refused.IsAuthFailure);

    private void Disarm()
    {
        _restartArmed = false;
        OnPropertyChanged(nameof(RestartLabel));
    }

    private void Say(string? message)
    {
        _message = message;
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(NoticeText));
    }

    private void Show(ServerUpdateDto status)
    {
        _status = status;
        Changed();
    }

    private void Changed()
    {
        OnPropertyChanged(nameof(IsOffered));
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(HasUpdate));
        OnPropertyChanged(nameof(Version));
        OnPropertyChanged(nameof(AvailableVersion));
        OnPropertyChanged(nameof(IsUpToDate));
        OnPropertyChanged(nameof(CanInstall));
        OnPropertyChanged(nameof(ShowsInstall));
        OnPropertyChanged(nameof(CanCheck));
        OnPropertyChanged(nameof(CanRestart));
        OnPropertyChanged(nameof(CanChangeChannel));
        OnPropertyChanged(nameof(ChannelLockMessage));
        OnPropertyChanged(nameof(Channel));
        OnPropertyChanged(nameof(IsStable));
        OnPropertyChanged(nameof(IsBeta));
        OnPropertyChanged(nameof(IsDev));
        OnPropertyChanged(nameof(ChannelNote));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(ShowsNotice));
        OnPropertyChanged(nameof(NoticeText));
    }
}
