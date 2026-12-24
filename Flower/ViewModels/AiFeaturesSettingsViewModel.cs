using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

using Avalonia.Threading;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using Flower.SemanticAudio;
using Flower.Services;

namespace Flower.ViewModels;

// The server's semantic audio: Vibe Playlist's and Endless Play's switches and
// the clips each song is analysed from, drafted with the rest of the server's
// settings and saved by their Save; and where the analysis stands, which is
// live - polled every two seconds while something shows it - with Pause,
// Resume and Retry applied at once (docs/VIBE-PLAYLIST-PLAN.md).
//
// Songs are analysed while at least one feature is on, so turning the last of
// them off deletes hours of work. OffWarning says so before the save.
public sealed partial class AiFeaturesSettingsViewModel : ViewModelBase
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    private readonly ISettingsBackend _backend;
    private DispatcherTimer? _timer;
    private bool _pollInFlight;
    private bool _savedVibeEnabled;
    private bool _savedEndlessPlayEnabled;
    private int _savedClipsPerSong = ClipGrid.DefaultClipsPerSong;
    private VibeStatusDto? _status;

    public AiFeaturesSettingsViewModel(ISettingsBackend backend)
    {
        _backend = backend;
        Choices = ClipGrid.Settings.Select(clips => new VibeClipChoice(this, clips)).ToList();
    }

    // The clip settings offered, each with what it costs here.
    public IReadOnlyList<VibeClipChoice> Choices { get; }

    // The same choice as one of the list, for the picker.
    public VibeClipChoice? SelectedChoice
    {
        get => Choices.FirstOrDefault(c => c.ClipsPerSong == ClipsPerSong);
        set
        {
            if (value != null)
                ClipsPerSong = value.ClipsPerSong;
        }
    }

    public string AnalysedText => $"{SongsText} analysed";

    private bool _vibeEnabled;
    public bool VibeEnabled
    {
        get => _vibeEnabled;
        set
        {
            if (SetProperty(ref _vibeEnabled, value))
                OnDraftChanged();
        }
    }

    private bool _endlessPlayEnabled;
    public bool EndlessPlayEnabled
    {
        get => _endlessPlayEnabled;
        set
        {
            if (SetProperty(ref _endlessPlayEnabled, value))
                OnDraftChanged();
        }
    }

    private int _clipsPerSong = ClipGrid.DefaultClipsPerSong;
    public int ClipsPerSong
    {
        get => _clipsPerSong;
        set
        {
            if (!SetProperty(ref _clipsPerSong, value))
                return;

            foreach (var choice in Choices)
                choice.Refresh();
            OnPropertyChanged(nameof(SelectedChoice));
            OnDraftChanged();
        }
    }

    public SettingLock VibeEnabledLock { get; private set; } = SettingLock.None;
    public SettingLock EndlessPlayEnabledLock { get; private set; } = SettingLock.None;
    public SettingLock ClipsPerSongLock { get; private set; } = SettingLock.None;

    // A host older than these settings answers their status with a 404:
    // there is nothing here to switch on until it is updated.
    private bool _isUnsupported;
    public bool IsUnsupported
    {
        get => _isUnsupported;
        private set
        {
            if (!SetProperty(ref _isUnsupported, value))
                return;

            OnPropertyChanged(nameof(CanEditVibe));
            OnPropertyChanged(nameof(CanEditEndlessPlay));
        }
    }

    public bool CanEditVibe => !IsUnsupported && VibeEnabledLock.IsEditable;
    public bool CanEditEndlessPlay => !IsUnsupported && EndlessPlayEnabledLock.IsEditable;
    public bool CanEditClips => !IsUnsupported && RunsAnalysis && ClipsPerSongLock.IsEditable;

    // Whether the songs are analysed: while any feature needs it
    // (MusicLibrarySettings.RunsSemanticAudio).
    private bool SavedRunsAnalysis => _savedVibeEnabled || _savedEndlessPlayEnabled;
    private bool RunsAnalysis => VibeEnabled || EndlessPlayEnabled;

    // What saving will do that can't be undone, or will take a long time.
    public string? OffWarning
    {
        get
        {
            if (!SavedRunsAnalysis || RunsAnalysis)
                return null;

            var model = _status?.ModelBytes ?? 0;
            var songs = _status?.SongsSearchable ?? 0;
            var again = SavedCost?.Seconds is { } seconds ? $" (about {Duration(seconds)} on this server)" : "";
            return $"Saving stops the analysis and deletes the model ({Size(model)}) and the analysis of {songs:N0} songs. "
                + $"Turning a feature back on means analysing every song again{again}.";
        }
    }

    public string? OnNote
    {
        get
        {
            if (SavedRunsAnalysis || !RunsAnalysis)
                return null;

            var cost = Choices.FirstOrDefault(c => c.ClipsPerSong == ClipsPerSong)?.Cost;
            var time = cost?.Seconds is { } seconds ? $", about {Duration(seconds)}" : "";
            return $"Saving downloads the model ({Size(SemanticAudioModelManifest.Current.TotalBytes)}) and then listens to every song once{time}. "
                + "Songs can be found as soon as they have been heard.";
        }
    }

    public string? RaiseNote =>
        SavedRunsAnalysis && RunsAnalysis && ClipsPerSong != _savedClipsPerSong && Rank(ClipsPerSong) > Rank(_savedClipsPerSong)
            ? "Saving listens to the clips not already heard, in the background. Searches go on meanwhile."
            : null;

    // Live, from the host: shown whenever the songs are listened to as saved.
    public bool ShowsStatus => SavedRunsAnalysis && _status != null && State != SemanticAudioState.Off;

    public string StatusText
    {
        get
        {
            if (_status is not { } status)
                return "";

            var songs = $"{Percent(status.SongsDone, status.SongsEligible)}% ({status.SongsDone:N0} of {status.SongsEligible:N0} songs)";
            return State switch
            {
                SemanticAudioState.Downloading when status.Download is { } download =>
                    $"Downloading the model: {Percent(download.BytesDone, download.BytesTotal)}% ({Size(download.BytesDone)} of {Size(download.BytesTotal)})",
                SemanticAudioState.Downloading => "Downloading the model",
                SemanticAudioState.Preparing => "Getting ready to search",
                SemanticAudioState.Analysing =>
                    $"Analysing: {songs}" + (status.SecondsLeft is { } left ? $", about {Duration(left)} left" : ""),
                SemanticAudioState.UpToDate => $"Up to date: {status.SongsSearchable:N0} songs analysed",
                SemanticAudioState.WaitingForScan => $"Waiting for the library scan to finish: {songs}",
                SemanticAudioState.Paused => status.SongsEligible > 0 ? $"Paused: {songs}" : "Paused",
                SemanticAudioState.Failed => status.Error ?? "Stopped on an error.",
                _ => "",
            };
        }
    }

    // The same in short, for the server's page: a heading, the songs counted,
    // and how long is left.
    public string StateTitle => State switch
    {
        SemanticAudioState.Downloading => "Downloading the model",
        SemanticAudioState.Preparing => "Getting ready",
        SemanticAudioState.Analysing => "Analysing songs",
        SemanticAudioState.UpToDate => "Every song is analysed",
        SemanticAudioState.WaitingForScan => "Waiting for the library scan",
        SemanticAudioState.Paused => "Paused",
        SemanticAudioState.Failed => "Stopped on an error",
        _ => "Off",
    };

    public string StateDetail => _status switch
    {
        null => "",
        { } when State == SemanticAudioState.Off => "Turn on Vibe Playlist or Endless Play to use it.",
        { Error: { Length: > 0 } error } when State == SemanticAudioState.Failed => error,
        { Download: { } download } when State == SemanticAudioState.Downloading => $"{Size(download.BytesDone)} of {Size(download.BytesTotal)}",
        { SecondsLeft: { } left } when State == SemanticAudioState.Analysing => $"{SongsText} · about {Duration(left)} left",
        _ => SongsText,
    };

    public string SongsText => _status is { } status ? $"{status.SongsDone:N0} of {status.SongsEligible:N0} songs" : "";

    public bool IsOff => _status != null && State == SemanticAudioState.Off;

    public bool HasFailures => _status is { FailedCount: > 0 };

    public string? StorageNote => _status is { } used && used.ModelBytes + used.AnalysisBytes > 0
        ? $"Songs are analysed while either is on. Uses {Size(used.ModelBytes + used.AnalysisBytes)}."
        : "Songs are analysed while either is on.";

    public string? NowText => _status is { CurrentTitle: { Length: > 0 } title } status
        ? status.CurrentArtist is { Length: > 0 } artist ? $"Now: {title} by {artist}" : $"Now: {title}"
        : null;

    public bool ShowsProgress => ShowsStatus && State is SemanticAudioState.Downloading or SemanticAudioState.Analysing
        or SemanticAudioState.WaitingForScan or SemanticAudioState.Paused or SemanticAudioState.Preparing;

    // Pause while there is work going on or waiting to; Resume once paused.
    public bool CanPause => ShowsStatus && !_pauseInFlight && State is SemanticAudioState.Downloading or SemanticAudioState.Preparing
        or SemanticAudioState.Analysing or SemanticAudioState.WaitingForScan;

    public bool CanResume => ShowsStatus && !_pauseInFlight && State == SemanticAudioState.Paused;

    private bool _pauseInFlight;

    public bool IsProgressIndeterminate => State == SemanticAudioState.Preparing
        || State == SemanticAudioState.Downloading && _status?.Download is null;

    public double Progress => _status switch
    {
        { Download: { } download } when State == SemanticAudioState.Downloading => Percent(download.BytesDone, download.BytesTotal),
        { } status => Percent(status.SongsDone, status.SongsEligible),
        _ => 0,
    };

    public bool IsFailed => ShowsStatus && State == SemanticAudioState.Failed;

    public string? StorageText => _status is { } status && status.ModelBytes + status.AnalysisBytes > 0
        ? $"Using {Size(status.ModelBytes + status.AnalysisBytes)} (model {Size(status.ModelBytes)}, analysis {Size(status.AnalysisBytes)})"
        : null;

    public string? FailedText => _status is { FailedCount: > 0 } status
        ? status.FailedCount == 1 ? "1 song couldn't be analysed" : $"{status.FailedCount:N0} songs couldn't be analysed"
        : null;

    public IReadOnlyList<string> Failures => _status?.Failures
        .Select(f => $"{(f.Artist.Length > 0 ? $"{f.Artist} – " : "")}{f.Title}: {f.Reason}")
        .ToList() ?? [];

    // Why the status can't be shown: a host that predates these settings, or
    // a request that failed while nothing had been shown yet (a poll keeps
    // quiet about one dropped request once there is something on screen).
    private string? _statusError;
    public string? StatusError
    {
        get => _statusError;
        private set => SetProperty(ref _statusError, value);
    }

    internal VibeClipCostDto? CostOf(int clipsPerSong) => _status?.Costs.FirstOrDefault(c => c.ClipsPerSong == clipsPerSong);

    private VibeClipCostDto? SavedCost => CostOf(_savedClipsPerSong);

    private SemanticAudioState State =>
        Enum.TryParse<SemanticAudioState>(_status?.State, out var state) ? state : SemanticAudioState.Off;

    internal void Load(SettingsSnapshot snapshot)
    {
        _savedVibeEnabled = snapshot.VibeEnabled;
        _savedEndlessPlayEnabled = snapshot.EndlessPlayEnabled;
        _savedClipsPerSong = snapshot.VibeClipsPerSong;
        VibeEnabledLock = LockFor(snapshot, nameof(SettingsSnapshot.VibeEnabled));
        EndlessPlayEnabledLock = LockFor(snapshot, nameof(SettingsSnapshot.EndlessPlayEnabled));
        ClipsPerSongLock = LockFor(snapshot, nameof(SettingsSnapshot.VibeClipsPerSong));
        OnPropertyChanged(nameof(VibeEnabledLock));
        OnPropertyChanged(nameof(EndlessPlayEnabledLock));
        OnPropertyChanged(nameof(ClipsPerSongLock));

        _vibeEnabled = snapshot.VibeEnabled;
        _endlessPlayEnabled = snapshot.EndlessPlayEnabled;
        _clipsPerSong = snapshot.VibeClipsPerSong;
        OnPropertyChanged(nameof(VibeEnabled));
        OnPropertyChanged(nameof(EndlessPlayEnabled));
        OnPropertyChanged(nameof(ClipsPerSong));
        OnPropertyChanged(nameof(SelectedChoice));
        OnPropertyChanged(nameof(CanEditVibe));
        OnPropertyChanged(nameof(CanEditEndlessPlay));
        OnPropertyChanged(nameof(CanEditClips));
        foreach (var choice in Choices)
            choice.Refresh();
        OnDraftChanged();
        OnStatusChanged();
    }

    // The draft went through: what is saved is what is shown.
    internal void Saved()
    {
        _savedVibeEnabled = VibeEnabled;
        _savedEndlessPlayEnabled = EndlessPlayEnabled;
        _savedClipsPerSong = ClipsPerSong;
        OnDraftChanged();
        OnStatusChanged();
    }

    // Called by the pages that show it as they come and go, as SetLogTabActive is.
    // They say so again on every change of theirs, which must not cost a request:
    // enough of those spend the server's budget for this device.
    private bool _isActive;
    public void SetActive(bool active)
    {
        if (!_backend.Capabilities.AiFeatures || _isActive == active)
            return;

        _isActive = active;
        if (!active)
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
        _ = RefreshAsync();
    }

    private async void OnTick(object? sender, EventArgs e)
    {
        if (_pollInFlight)
            return;

        _pollInFlight = true;
        try
        {
            await RefreshAsync();
        }
        finally
        {
            _pollInFlight = false;
        }
    }

    // One poll, which is the whole of what the timer does.
    public async Task RefreshAsync(CancellationToken ct = default)
    {
        if (!_backend.Capabilities.AiFeatures)
            return;

        try
        {
            Show(await _backend.LoadVibeStatusAsync(ct));
        }
        catch (ServerAdminException ex) when (ex.Status == HttpStatusCode.NotFound)
        {
            IsUnsupported = true;
            _timer?.Stop();
            StatusError = "This server's version has no semantic audio. Update it to turn these on.";
        }
        catch (Exception ex) when (!ServerFailure.IsCancelled(ex))
        {
            StatusError = _status == null ? $"Couldn't read how far the analysis is. {ServerFailure.Describe(ex)}" : null;
        }
    }

    [RelayCommand]
    private async Task RetryAsync()
    {
        try
        {
            Show(await _backend.RetryVibeAsync());
        }
        catch (Exception ex) when (!ServerFailure.IsCancelled(ex))
        {
            StatusError = $"Couldn't retry. {ServerFailure.Describe(ex)}";
        }
    }

    [RelayCommand]
    private Task PauseAsync() => SetPausedAsync(true);

    [RelayCommand]
    private Task ResumeAsync() => SetPausedAsync(false);

    private async Task SetPausedAsync(bool paused)
    {
        _pauseInFlight = true;
        OnStatusChanged();
        try
        {
            Show(await _backend.SetVibePausedAsync(paused));
        }
        catch (Exception ex) when (!ServerFailure.IsCancelled(ex))
        {
            StatusError = $"Couldn't {(paused ? "pause" : "resume")}. {ServerFailure.Describe(ex)}";
        }
        finally
        {
            _pauseInFlight = false;
            OnStatusChanged();
        }
    }

    private void Show(VibeStatusDto status)
    {
        _status = status;
        IsUnsupported = false;
        StatusError = null;
        // Stopped by a server too old for it, which has since been updated.
        if (_isActive)
            _timer?.Start();
        foreach (var choice in Choices)
            choice.Refresh();
        OnStatusChanged();
        OnDraftChanged();
    }

    private void OnDraftChanged()
    {
        OnPropertyChanged(nameof(CanEditClips));
        OnPropertyChanged(nameof(OffWarning));
        OnPropertyChanged(nameof(OnNote));
        OnPropertyChanged(nameof(RaiseNote));
    }

    private void OnStatusChanged()
    {
        OnPropertyChanged(nameof(ShowsStatus));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(NowText));
        OnPropertyChanged(nameof(StateTitle));
        OnPropertyChanged(nameof(StateDetail));
        OnPropertyChanged(nameof(SongsText));
        OnPropertyChanged(nameof(AnalysedText));
        OnPropertyChanged(nameof(HasFailures));
        OnPropertyChanged(nameof(IsOff));
        OnPropertyChanged(nameof(StorageNote));
        OnPropertyChanged(nameof(ShowsProgress));
        OnPropertyChanged(nameof(IsProgressIndeterminate));
        OnPropertyChanged(nameof(CanPause));
        OnPropertyChanged(nameof(CanResume));
        OnPropertyChanged(nameof(Progress));
        OnPropertyChanged(nameof(IsFailed));
        OnPropertyChanged(nameof(StorageText));
        OnPropertyChanged(nameof(FailedText));
        OnPropertyChanged(nameof(Failures));
    }

    private static SettingLock LockFor(SettingsSnapshot snapshot, string setting) =>
        snapshot.Overridden.TryGetValue(setting, out var source) ? new SettingLock(source) : SettingLock.None;

    // Whole song is the most, not the least.
    private static int Rank(int clipsPerSong) => clipsPerSong == ClipGrid.WholeSong ? int.MaxValue : clipsPerSong;

    private static int Percent(long done, long total) => total > 0 ? (int)(100 * Math.Clamp(done, 0, total) / total) : 0;

    // Decimal, as Finder and the release page count.
    internal static string Size(long bytes) => bytes >= 1_000_000_000
        ? $"{bytes / 1e9:0.0} GB"
        : $"{Math.Max(bytes, 0) / 1e6:0} MB";

    internal static string Duration(double seconds) => seconds switch
    {
        < 60 => "a minute",
        < 3600 => $"{Math.Round(seconds / 60):0} min",
        < 48 * 3600 => $"{Math.Round(seconds / 3600):0} h",
        _ => $"{Math.Round(seconds / 86400):0} days",
    };
}

// One of Vibe Playlist's clip settings on offer, as a radio button with its
// cost.
public sealed partial class VibeClipChoice(AiFeaturesSettingsViewModel owner, int clipsPerSong) : ObservableObject
{
    public int ClipsPerSong { get; } = clipsPerSong;

    public string Label => ClipsPerSong == ClipGrid.WholeSong ? "Whole song" : $"{ClipsPerSong} clips";

    public bool IsSelected
    {
        get => owner.ClipsPerSong == ClipsPerSong;
        set
        {
            if (value)
                owner.ClipsPerSong = ClipsPerSong;
        }
    }

    internal VibeClipCostDto? Cost => owner.CostOf(ClipsPerSong);

    public string CostText => Cost is { } cost
        ? AiFeaturesSettingsViewModel.Size(cost.Bytes) + (cost.Seconds is { } seconds ? $" · about {AiFeaturesSettingsViewModel.Duration(seconds)}" : "")
        : "";

    internal void Refresh()
    {
        OnPropertyChanged(nameof(IsSelected));
        OnPropertyChanged(nameof(CostText));
    }
}
