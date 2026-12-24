using System;
using System.Globalization;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;

using CommunityToolkit.Mvvm.Input;

using Flower.Logging;
using Flower.Persistence;
using Flower.Services;

using Microsoft.Extensions.Logging;

namespace Flower.ViewModels;

// When a desktop installed from a release looks for a newer one, and what it
// says when there is one. Where the new version comes from and how it goes
// in are the head's (IAppUpdater); this is the part every head shares: at
// most one check a day (an hour on the dev channel), remembered across
// launches (AppSettings.LastUpdateCheck), none at all with the setting off,
// betas and dev builds only when asked for (AppSettings.UpdateChannel), and
// an update found becomes a banner across the window that asks rather than
// acts - nothing restarts on its own while someone is listening. Its Install
// button does the rest.
//
// Only exists where there is an updater (MainViewModel.Updates is null
// otherwise), so the banner and the Settings rows need no platform checks of
// their own.
public sealed class AppUpdatesViewModel : ViewModelBase
{
    // How often a running app asks whether a check is due. The check itself
    // is once a day; this is only how soon after the day is up it notices,
    // for an app left open for a week.
    private static readonly TimeSpan Poll = TimeSpan.FromHours(1);

    // Long enough that the startup rescan and the first sync have the
    // network and the disk to themselves.
    private static readonly TimeSpan FirstCheckDelay = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan CheckInterval = TimeSpan.FromDays(1);
    public static readonly TimeSpan DevCheckInterval = TimeSpan.FromHours(1);

    private readonly IAppUpdater _updater;
    private readonly AppSettings _settings;
    private readonly Func<Task> _saveSettings;
    private readonly ILogger<AppUpdatesViewModel> _logger;
    private readonly TimeProvider _clock;

    public AppUpdatesViewModel(
        IAppUpdater updater,
        AppSettings settings,
        Func<Task> saveSettings,
        ILogger<AppUpdatesViewModel> logger,
        TimeProvider? clock = null)
    {
        _updater = updater;
        _settings = settings;
        _saveSettings = saveSettings;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
        CheckNowCommand = new AsyncRelayCommand(() => CheckAsync(manual: true), () => !IsChecking && !IsInstalling);
        InstallCommand = new AsyncRelayCommand(InstallAsync, () => Available != null && !IsInstalling);
        DismissCommand = new RelayCommand(() => IsBannerDismissed = true);
        Status = DescribeLastCheck();
    }

    // Settings > General's switch. Turning it on does not check there and
    // then; the next poll does, if a day has gone by.
    public bool CheckAutomatically
    {
        get => _settings.CheckForUpdatesAutomatically;
        set
        {
            if (_settings.CheckForUpdatesAutomatically == value)
                return;
            _settings.CheckForUpdatesAutomatically = value;
            _ = _saveSettings();
            OnPropertyChanged();
        }
    }

    // Settings > General's channel. Changing it looks there and then, since
    // what the last check said, and any update it found, was about the other
    // channel. Back to a quieter one does not go back a version: a beta or
    // dev build installed stays until that channel passes it.
    public UpdateChannel Channel
    {
        get => _settings.UpdateChannel;
        set
        {
            if (_settings.UpdateChannel == value)
                return;
            _settings.UpdateChannel = value;
            _ = _saveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(ChannelNote));
            if (IsInstalling)
                return;
            Available = null;
            _recheck = IsChecking;
            _ = CheckAsync(manual: true);
        }
    }

    public string ChannelNote => Describe(Channel);

    // Also a server's settings (ServerUpdateViewModel).
    public static string Describe(UpdateChannel channel) => channel switch
    {
        UpdateChannel.Beta => "Betas come before a release, to try what is next.",
        UpdateChannel.Dev => "The latest code that passes its tests, often several builds a day. It can be broken.",
        _ => "Releases only.",
    };

    // A channel chosen while a check was in flight, which was asking about
    // the old one.
    private bool _recheck;

    // The newer release found, ready to install. Once there is one nothing
    // looks again this run, since one release behind is the most this app
    // ever needs to say - but on the dev channel, where another has usually
    // followed and the one found does not stay published.
    private AppUpdate? _available;
    public AppUpdate? Available
    {
        get => _available;
        private set
        {
            _available = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ShowsBanner));
            OnPropertyChanged(nameof(BannerText));
            ((AsyncRelayCommand)InstallCommand).NotifyCanExecuteChanged();
        }
    }

    private bool _isInstalling;
    public bool IsInstalling
    {
        get => _isInstalling;
        private set
        {
            _isInstalling = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ShowsBanner));
            OnPropertyChanged(nameof(BannerText));
            ((AsyncRelayCommand)InstallCommand).NotifyCanExecuteChanged();
            ((AsyncRelayCommand)CheckNowCommand).NotifyCanExecuteChanged();
        }
    }

    // What the banner says: the update on offer, how far installing it has
    // got, or why it failed, beside a button that tries again.
    private string? _installStatus;
    private string? InstallStatus
    {
        set
        {
            _installStatus = value;
            OnPropertyChanged(nameof(BannerText));
            if (value != null)
                Status = value;
        }
    }

    public string BannerText => _installStatus ?? Available?.Description ?? "";

    // The banner's close button lasts until the next launch. Settings still
    // says an update is there, with its button.
    private bool _isBannerDismissed;
    public bool IsBannerDismissed
    {
        get => _isBannerDismissed;
        private set
        {
            _isBannerDismissed = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ShowsBanner));
        }
    }

    public bool ShowsBanner => Available != null && (!IsBannerDismissed || IsInstalling);

    private bool _isChecking;
    public bool IsChecking
    {
        get => _isChecking;
        private set
        {
            _isChecking = value;
            OnPropertyChanged();
            ((AsyncRelayCommand)CheckNowCommand).NotifyCanExecuteChanged();
        }
    }

    // The line beside Check Now: what the last check found, or why it could
    // not tell.
    private string _status = "";
    public string Status
    {
        get => _status;
        private set
        {
            _status = value;
            OnPropertyChanged();
        }
    }

    public ICommand CheckNowCommand { get; }
    public ICommand InstallCommand { get; }
    public ICommand DismissCommand { get; }

    public bool IsDue =>
        CheckAutomatically
        && !IsInstalling
        && (Available is null || Channel == UpdateChannel.Dev)
        && (_settings.LastUpdateCheck is not { } last
            || _clock.GetUtcNow() - last >= (Channel == UpdateChannel.Dev ? DevCheckInterval : CheckInterval));

    // Runs for the life of the app, from the UI thread so what it finds lands
    // there. It is async void, so anything let out of here ends the process:
    // CheckAsync already turns a failed check into a Status line, which
    // leaves what it cannot catch itself - a handler of one of the property
    // changes it raises - and that costs this poll, never the app.
    public async void Start(CancellationToken ct = default)
    {
        try
        {
            await Task.Delay(FirstCheckDelay, _clock, ct);
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await CheckIfDueAsync(ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex, "Looking for an update failed unexpectedly");
                    CrashReporting.ReportCaught(ex, "update check");
                }
                await Task.Delay(Poll, _clock, ct);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public Task CheckIfDueAsync(CancellationToken ct = default) =>
        IsDue ? CheckAsync(manual: false, ct) : Task.CompletedTask;

    // No status code means nothing answered at all.
    private static string Reason(Exception ex) =>
        ex is HttpRequestException { StatusCode: null } || ServerFailure.IsTimeout(ex)
            ? "Check the internet connection, then try again."
            : ex.Message;

    // A failed check leaves LastUpdateCheck where it was, so the next poll
    // tries again rather than a day later. Only one asked for by hand says
    // why in Settings; an automatic one that fails offline is not news.
    private async Task CheckAsync(bool manual, CancellationToken ct = default)
    {
        if (IsChecking || IsInstalling || (Available != null && Channel != UpdateChannel.Dev))
            return;

        IsChecking = true;
        Status = "Checking for updates…";
        try
        {
            var channel = Channel;
            var update = await _updater.FindAsync(channel, ct);
            if (channel != Channel)
                return;

            _settings.LastUpdateCheck = _clock.GetUtcNow();
            _ = _saveSettings();
            if (update != null)
            {
                _logger.LogInformation("Flower {Version} is available (running {Current})", update.Version, AppVersion.Display);
                Available = update;
                InstallStatus = null;
                Status = update.Description;
            }
            else
            {
                Available = null;
                _logger.LogDebug("No newer release than {Current}", AppVersion.Display);
                Status = DescribeLastCheck();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Status = DescribeLastCheck();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Checking for updates failed");
            Status = manual ? $"Couldn't check for updates. {Reason(ex)}" : DescribeLastCheck();
        }
        finally
        {
            IsChecking = false;
            if (_recheck)
            {
                _recheck = false;
                _ = CheckAsync(manual: true, ct);
            }
        }
    }

    // Downloads, installs and restarts. A failure leaves the running Flower
    // as it was, says why, and leaves the button there to try again.
    private async Task InstallAsync()
    {
        if (Available is not { } update)
            return;

        IsInstalling = true;
        InstallStatus = $"Installing Flower {update.Version}…";
        try
        {
            update = await NewestAsync(update);
            var percent = -1;
            // Progress posts each report; one that lands after the download
            // is over must not write over what came next.
            var progress = new Progress<double>(fraction =>
            {
                var now = (int)(fraction * 100);
                if (!IsInstalling || now == percent)
                    return;
                percent = now;
                InstallStatus = now >= 100
                    ? $"Installing Flower {update.Version}. Flower will restart…"
                    : $"Downloading Flower {update.Version}… {now}%";
            });
            await update.InstallAsync(progress);

            // On its way out from here, so it goes on saying so rather than
            // offering the button again.
            InstallStatus = $"Installing Flower {update.Version}. Flower will restart…";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Installing Flower {Version} failed", update.Version);
            IsInstalling = false;
            InstallStatus = $"Couldn't install Flower {update.Version}. {Reason(ex)}";
        }
    }

    // On the dev channel, the newest build there is now rather than the one
    // found earlier. Not finding one out leaves the one in hand.
    private async Task<AppUpdate> NewestAsync(AppUpdate found)
    {
        if (Channel != UpdateChannel.Dev)
            return found;

        try
        {
            return await _updater.FindAsync(Channel) ?? found;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not look for a newer build than {Version}", found.Version);
            return found;
        }
    }

    private string DescribeLastCheck() => Available is { } update ? update.Description : _settings.LastUpdateCheck is { } last
        ? $"Flower {AppVersion.Display} is up to date. Last checked {last.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)}."
        : $"Flower {AppVersion.Display}. Not checked for updates yet.";
}
