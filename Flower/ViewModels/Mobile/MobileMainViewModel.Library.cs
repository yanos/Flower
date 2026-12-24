using System;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Windows.Input;

using Avalonia.Threading;

using CommunityToolkit.Mvvm.Input;

namespace Flower.ViewModels.Mobile;

// Where the phone's music comes from, said on the screens themselves: how to
// get some on a phone with none, and why a server's songs are dimmed.
public partial class MobileMainViewModel
{
    private bool IsLibraryEmpty => Main.Library.Tracks.Count == 0;
    private bool IsPaired => !string.IsNullOrEmpty(Main.PairedServerFingerprint);
    private string ServerName => Main.PairedServerAlias is { Length: > 0 } alias ? alias : "your server";

    // Home says this for itself only once there are songs: before that every
    // screen says the same thing.
    public bool ShowsHomeEmptyState => Main.Home.ShowsNothingYet && !IsLibraryEmpty;

    /// <summary>
    /// The two ways to get music, in place of an empty screen's message, on a
    /// phone with no songs and no server.
    /// </summary>
    public bool ShowsWaysToAddMusic =>
        IsContentEmpty && IsLibraryEmpty && !IsPaired && ActiveScreenFilter == null
        && !IsShowingQueue && !IsShowingSearchPrompt && !IsShowingSearchResults;

    public bool ShowsEmptyMessage => IsContentEmpty && !ShowsWaysToAddMusic;

    public ICommand ShowAddingFilesCommand => _showAddingFiles ??= new RelayCommand(() => ShowsAddingFiles = !ShowsAddingFiles);
    private ICommand? _showAddingFiles;

    private bool _showsAddingFiles;
    public bool ShowsAddingFiles
    {
        get => _showsAddingFiles;
        private set => SetProperty(ref _showsAddingFiles, value);
    }

    public string AddingFilesInstructions =>
        OperatingSystem.IsAndroid()
            ? "Allow music access for Flower in Android's Settings, then copy songs into this phone's Music folder."
            : "Connect this phone to a computer, select it in Finder or iTunes, open Files, and drag your music onto Flower.";

    private string EmptyLibraryMessage =>
        !IsPaired ? AddingFilesInstructions
        : Main.IsPairedServerReachable ? $"The songs on {ServerName} show up here once they have synced."
        : $"Can't reach {ServerName}. Its songs show up here once it answers.";

    // ── A server that does not answer ─────────────────────────────────────

    // Long enough for a launch or a change of network to find it again.
    public static readonly TimeSpan UnreachableGrace = TimeSpan.FromSeconds(6);

    private readonly TimeProvider _clock;
    private ITimer? _unreachableTimer;

    private bool _showsServerUnreachable;

    /// <summary>The note under a screen's title while the server is away.</summary>
    public bool ShowsServerUnreachable
    {
        get => _showsServerUnreachable;
        private set
        {
            if (SetProperty(ref _showsServerUnreachable, value))
                OnPropertyChanged(nameof(ServerUnreachableMessage));
        }
    }

    public string ServerUnreachableTitle => $"Can't reach {ServerName}";

    public string ServerUnreachableMessage =>
        Main.Library.Tracks.Any(t => t.Path != null)
            ? "Downloaded songs still play. Trying again."
            : "Its songs play again once it answers. Trying again.";

    private void RefreshServerNotice()
    {
        // An empty screen says it in its own message.
        if (!Main.ShowPairedServerUnreachableWarning || IsLibraryEmpty)
        {
            _unreachableTimer?.Dispose();
            _unreachableTimer = null;
            ShowsServerUnreachable = false;
            return;
        }

        OnPropertyChanged(nameof(ServerUnreachableTitle));
        OnPropertyChanged(nameof(ServerUnreachableMessage));
        _unreachableTimer ??= _clock.CreateTimer(
            _ => Dispatcher.UIThread.Post(() =>
            {
                // The server may have answered since the timer fired.
                if (_unreachableTimer != null)
                    ShowsServerUnreachable = true;
            }),
            null, UnreachableGrace, Timeout.InfiniteTimeSpan);
    }

    private void OnMainChangedForLibrary(string? property)
    {
        if (property is not (nameof(MainViewModel.PairedServerFingerprint) or nameof(MainViewModel.PairedServerAlias)
            or nameof(MainViewModel.IsPairedServerReachable)))
            return;
        RefreshServerNotice();
        RaiseEmptyStateChanged();
    }

    private void OnHomeChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(HomeViewModel.ShowsNothingYet))
            RaiseEmptyStateChanged();
    }
}
