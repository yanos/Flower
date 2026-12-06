using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using CommunityToolkit.Mvvm.Input;

using Microsoft.Extensions.Logging;

using Flower.Models;
using Flower.Services;

namespace Flower.ViewModels;

// One thing a song's row can be set to: a chosen file, the one it has, or, for
// a song the new album has not got, none.
public sealed record ReplacementChoice(ReplacementFile? File, bool Removes = false)
{
    public override string ToString() => File?.Name ?? (Removes ? "Remove from library" : "Keep the current file");
}

// A file from the picker: where it came from, which says whether it was
// chosen already, and how to reach it here (a phone copies it first).
public sealed record PickedFile(string Source, string Name, Func<Task<string?>> LocalPathAsync)
{
    public static PickedFile At(string path, string name) => new(path, name, () => Task.FromResult<string?>(path));
}

// Whether a file's title is the song's, seen among the rest of the album.
internal enum TitleMatch { Same, Alike, Different }

public sealed class ReplaceFileRow : ViewModelBase
{
    internal ReplaceFileRow(
        Track track, ObservableCollection<ReplacementChoice> choices, string removalNote, Action<ReplaceFileRow> chosen)
    {
        Track = track;
        Choices = choices;
        _removalNote = removalNote;
        _chosen = chosen;
        _choice = choices[0];
    }

    private readonly string _removalNote;
    private readonly Action<ReplaceFileRow> _chosen;

    public Track Track { get; }
    public ObservableCollection<ReplacementChoice> Choices { get; }

    public string Title => Track.TrackNumber > 0
        ? $"{Track.TrackNumber}. {Track.Title ?? "Untitled"}"
        : Track.Title ?? "Untitled";

    public string CurrentText => Describe(AudioQuality.Of(Track), Track.Duration);

    private ReplacementChoice _choice;
    public ReplacementChoice Choice
    {
        get => _choice;
        set
        {
            // A ComboBox says null as its items change under it.
            if (value == null || !SetProperty(ref _choice, value))
                return;
            Error = null;
            // Until the matcher has looked at the pair (SetTitleMatch).
            _titleMatch = TitleMatch.Same;
            RaiseChanged();
            _chosen(this);
        }
    }

    private TitleMatch _titleMatch;

    // How well its file, or the closest of those chosen, matches.
    private string? _matchText;
    public string? MatchText
    {
        get => _matchText;
        internal set => SetProperty(ref _matchText, value);
    }

    internal void SetTitleMatch(TitleMatch match)
    {
        if (_titleMatch == match)
            return;
        _titleMatch = match;
        RaiseChanged();
    }

    private void RaiseChanged()
    {
        OnPropertyChanged(nameof(NewText));
        OnPropertyChanged(nameof(Warning));
        OnPropertyChanged(nameof(HasWarning));
        OnPropertyChanged(nameof(TitleNote));
        OnPropertyChanged(nameof(HasTitleNote));
        OnPropertyChanged(nameof(IsReplacing));
    }

    public ReplacementFile? File => Choice.File;
    public bool IsReplacing => File != null;
    public bool IsRemoving => Choice.Removes;
    public bool IsChanging => IsReplacing || IsRemoving;
    public string DoneText => IsRemoving ? "Removed" : "Replaced";
    public string NewText => File is { } file ? Describe(file.Quality, file.Tags.Duration) : "";

    // Said, not refused: the owner may know something Flower does not.
    public string? Warning
    {
        get
        {
            if (IsRemoving)
                return _removalNote;
            if (File is not { } file)
                return null;

            var warnings = new List<string>();
            if (_titleMatch == TitleMatch.Different)
                warnings.Add($"The file's title is “{file.Tags.Title}”.");
            if (file.LooksCutShort)
                warnings.Add($"This file looks damaged: {DurationText.Compact(file.Plays!.Value)} of {DurationText.Compact(file.Tags.Duration)} plays.");
            var apart = file.Tags.Duration - Track.Duration;
            if (Track.Duration > TimeSpan.Zero && apart.Duration() > TimeSpan.FromSeconds(5))
                warnings.Add($"It is {DurationText.Compact(apart.Duration())} {(apart > TimeSpan.Zero ? "longer" : "shorter")}, so it may be a different version.");
            if (file.Quality.IsWorseThan(AudioQuality.Of(Track)))
                warnings.Add("It is lower quality than the current file.");
            return warnings.Count == 0 ? null : string.Join(" ", warnings);
        }
    }

    public bool HasWarning => Warning != null;

    // The title the file has, where it is the song's spelt another way.
    public string? TitleNote => File != null && _titleMatch == TitleMatch.Alike ? $"Titled “{File.Tags.Title}”" : null;

    public bool HasTitleNote => TitleNote != null;

    private string? _error;
    public string? Error
    {
        get => _error;
        internal set
        {
            if (SetProperty(ref _error, value))
                OnPropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => _error != null;

    private bool _isDone;
    public bool IsDone
    {
        get => _isDone;
        internal set
        {
            if (SetProperty(ref _isDone, value))
            {
                OnPropertyChanged(nameof(IsWaiting));
                OnPropertyChanged(nameof(DoneText));
            }
        }
    }

    public bool IsWaiting => !IsDone;

    internal static string Describe(AudioQuality quality, TimeSpan length) => $"{quality} · {DurationText.Compact(length)}";
}

// A chosen file that is no song's, which is left out unless it is added.
public sealed class ExtraFileRow : ViewModelBase
{
    private readonly Action _changed;

    internal ExtraFileRow(ReplacementFile file, bool canAdd, Action changed)
    {
        File = file;
        CanAdd = canAdd;
        _changed = changed;
    }

    public ReplacementFile File { get; }
    public bool CanAdd { get; }

    public string Title => string.IsNullOrWhiteSpace(File.Tags.Title) ? File.Name
        : File.Tags.TrackNumber > 0 ? $"{File.Tags.TrackNumber}. {File.Tags.Title}"
        : File.Tags.Title;

    public string Text => ReplaceFileRow.Describe(File.Quality, File.Tags.Duration);

    private string? _matchText;
    public string? MatchText
    {
        get => _matchText;
        internal set => SetProperty(ref _matchText, value);
    }

    public string? Warning => File.LooksCutShort
        ? $"This file looks damaged: {DurationText.Compact(File.Plays!.Value)} of {DurationText.Compact(File.Tags.Duration)} plays."
        : null;

    public bool HasWarning => Warning != null;

    private bool _adds;
    public bool Adds
    {
        get => _adds;
        set
        {
            if (!CanAdd || !SetProperty(ref _adds, value))
                return;
            Error = null;
            _changed();
        }
    }

    private string? _error;
    public string? Error
    {
        get => _error;
        internal set
        {
            if (SetProperty(ref _error, value))
                OnPropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => _error != null;

    private bool _isDone;
    public bool IsDone
    {
        get => _isDone;
        internal set
        {
            if (SetProperty(ref _isDone, value))
                OnPropertyChanged(nameof(CanChoose));
        }
    }

    public bool CanChoose => CanAdd && !IsDone;
}

// Replace File… for a song and Replace Album Files… for an album, on both
// heads: files are chosen, matched to the songs (AlbumFileMatcher), shown
// against what they would replace, and sent once confirmed. An album may gain
// the files left over and lose the songs left without one, if asked to.
public sealed class ReplaceFilesViewModel : ViewModelBase
{
    private readonly SongReplacementService _service;
    private readonly ILogger _logger;
    private readonly List<ReplacementFile> _files = [];
    private readonly Dictionary<string, ReplacementFile> _bySource = [];
    private ReplacementFile? _lastPicked;
    private readonly ObservableCollection<ReplacementChoice> _choices = [new ReplacementChoice((ReplacementFile?)null)];
    private readonly bool _isOneAlbum;
    private readonly CancellationTokenSource _closing = new();
    private bool _matching;

    public ReplaceFilesViewModel(SongReplacementService service, IReadOnlyList<Track> tracks, ILogger logger)
    {
        _service = service;
        _logger = logger;
        var replaceable = service.Replaceable(tracks);
        if (replaceable.Count > 1)
            _choices.Add(new ReplacementChoice(null, Removes: true));
        Rows = [.. replaceable.Select(t => new ReplaceFileRow(t, _choices, RemovalNote(t), OnChosen))];
        _isOneAlbum = !IsSingle && Rows.Select(row => (row.Track.Album, row.Track.AlbumArtists ?? "")).Distinct().Count() == 1
            && !string.IsNullOrWhiteSpace(Rows[0].Track.Album);
        ReplaceCommand = new AsyncRelayCommand(ReplaceAsync, () => CanReplace);
    }

    public IReadOnlyList<ReplaceFileRow> Rows { get; }
    public bool IsSingle => Rows.Count == 1;

    // The files chosen that no song is set to.
    public ObservableCollection<ExtraFileRow> Extras { get; } = [];
    public bool HasExtras => Extras.Count > 0;

    public string ExtrasHint => _isOneAlbum
        ? "They are left out unless you give one to a song above or add it to the album as a new song."
        : "They are left out unless you give one to a song above.";

    private string RemovalNote(Track track)
    {
        var onServer = _service.IsOnPairedServer(track);
        var text = onServer
            ? "This song is removed from the library and playlists for everyone who listens to your server."
            : "This song is removed from your library and playlists.";
        return text + (onServer || SongReplacementService.KeepsOldFilesHere
            ? " You can put it back from Removed Songs."
            : " Its file is deleted.");
    }

    // Raised once every replacement asked for has been made.
    public event EventHandler? Finished;

    public string Title => IsSingle ? $"Replace the file of “{Rows[0].Track.Title ?? "Untitled"}”"
        : Rows.Select(r => r.Track.Album).Distinct().ToList() is [{ Length: > 0 } album] ? $"Replace the files of “{album}”"
        : $"Replace the files of {Rows.Count} songs";

    public string ChooseLabel => IsSingle ? "Choose File…" : "Choose Files…";

    // What becomes of the old files and who gets the new ones, which is what
    // the person is agreeing to.
    public string Explanation
    {
        get
        {
            var one = IsSingle;
            var kept = one ? "its plays, star and playlists" : "their plays, stars and playlists";
            var text = $"{(one ? "The song keeps" : "The songs keep")} {kept}.";
            var onServer = Rows.Any(r => _service.IsOnPairedServer(r.Track));
            if (onServer)
                text += $" Everyone who listens to your server gets the new {(one ? "file" : "files")}.";
            if (onServer || SongReplacementService.KeepsOldFilesHere)
            {
                text += $" The old {(one ? "file is" : "files are")} kept in "
                    + $"{(onServer ? "the server's settings" : "Settings → Library")}, under Removed Songs, until you delete {(one ? "it" : "them")}.";
            }
            else
            {
                text += $" The old {(one ? "file is" : "files are")} deleted.";
            }

            return text;
        }
    }

    // On: the tags here are the ones somebody has looked after.
    private bool _keepTags = true;
    public bool KeepTags
    {
        get => _keepTags;
        set => SetProperty(ref _keepTags, value);
    }

    public string KeepTagsLabel => IsSingle ? "Keep the song's tags and cover" : "Keep the songs' tags and covers";

    public string KeepTagsHint => IsSingle
        ? "Off: the tags and cover in the new file are used as they are."
        : "Off: the tags and covers in the new files are used as they are."
            + (PendingExtras.Any() ? " On, an added song also takes this album's name and album artist." : "");

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!SetProperty(ref _isBusy, value))
                return;
            OnPropertyChanged(nameof(IsIdle));
            ReplaceCommand.NotifyCanExecuteChanged();
        }
    }

    public bool IsIdle => !IsBusy;

    // Reading what was just chosen, which covers the whole view.
    private bool _isReading;
    public bool IsReading
    {
        get => _isReading;
        private set => SetProperty(ref _isReading, value);
    }

    // How many changes failed and how many chosen files are warned about, so
    // a long album's marked rows are not missed.
    public string? ErrorSummary
    {
        get
        {
            var failed = Rows.Count(r => r.HasError) + Extras.Count(e => e.HasError);
            return failed switch
            {
                0 => null,
                1 => "1 change could not be made.",
                _ => $"{failed} changes could not be made.",
            };
        }
    }

    public bool HasErrorSummary => ErrorSummary != null;

    public string? WarningSummary
    {
        get
        {
            var warned = Rows.Count(r => r.IsReplacing && !r.IsDone && r.HasWarning)
                + Extras.Count(e => !e.IsDone && e.HasWarning);
            return warned switch
            {
                0 => null,
                1 => IsSingle ? "The file has a warning." : "1 file has a warning.",
                _ => $"{warned} files have a warning.",
            };
        }
    }

    public bool HasWarningSummary => WarningSummary != null;

    private string? _status;
    public string? Status
    {
        get => _status;
        private set => SetProperty(ref _status, value);
    }

    private IEnumerable<ReplaceFileRow> Pending => Rows.Where(r => r.IsChanging && !r.IsDone);
    private IEnumerable<ExtraFileRow> PendingExtras => Extras.Where(e => e.Adds && !e.IsDone);

    public bool CanReplace => IsIdle && (Pending.Any() || PendingExtras.Any());

    public string ReplaceLabel
    {
        get
        {
            var replaced = Pending.Count(r => r.IsReplacing);
            var removed = Pending.Count(r => r.IsRemoving);
            var added = PendingExtras.Count();
            if (removed + added == 0)
            {
                return replaced switch
                {
                    0 => "Replace",
                    1 => IsSingle ? "Replace" : "Replace 1 File",
                    _ => $"Replace {replaced} Files",
                };
            }

            return string.Join(", ", new[] { ("Replace", replaced), ("Add", added), ("Remove", removed) }
                .Where(p => p.Item2 > 0).Select(p => $"{p.Item1} {p.Item2}"));
        }
    }

    public IAsyncRelayCommand ReplaceCommand { get; }

    // Where a head with no path to a picked file copies it, until Close.
    private string? _temporary;
    public string TemporaryFolder => _temporary ??= Directory.CreateTempSubdirectory("flower-replace").FullName;

    // The files picked; one picked before is not read or listed again.
    public async Task AddFilesAsync(IReadOnlyList<PickedFile> picked)
    {
        if (IsBusy || picked.Count == 0)
            return;

        IsBusy = true;
        IsReading = true;
        var unreadable = 0;
        var again = 0;
        try
        {
            for (var i = 0; i < picked.Count; i++)
            {
                if (_closing.IsCancellationRequested)
                    return;
                if (_bySource.TryGetValue(picked[i].Source, out var known))
                {
                    again++;
                    _lastPicked = known;
                    continue;
                }

                Status = picked.Count == 1 ? "Reading the file…" : $"Reading file {i + 1} of {picked.Count}…";
                if (await ReadAsync(picked[i]) is not { } file)
                {
                    unreadable++;
                    continue;
                }

                _files.Add(file);
                _bySource[picked[i].Source] = file;
                _lastPicked = file;
                _choices.Add(new ReplacementChoice(file));
            }

            Match();
            var notes = new List<string>();
            if (unreadable > 0)
                notes.Add(unreadable == 1 ? "1 file isn't a song Flower can read." : $"{unreadable} files aren't songs Flower can read.");
            // A single song simply takes the file again.
            if (again > 0 && !IsSingle)
                notes.Add(again == 1 ? "1 file was already chosen." : $"{again} files were already chosen.");
            Status = notes.Count == 0 ? null : string.Join(" ", notes);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the files chosen to replace songs");
            Status = "Those files couldn't be read.";
        }
        finally
        {
            IsReading = false;
            IsBusy = false;
            RaiseReplaceChanged();
        }
    }

    private async Task<ReplacementFile?> ReadAsync(PickedFile picked)
    {
        try
        {
            return await picked.LocalPathAsync() is { } path ? await _service.ReadAsync(path, picked.Name) : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read the chosen file {Name}", picked.Name);
            return null;
        }
    }

    // Pairs the files nothing has been set to with the songs still keeping
    // theirs; what was set by hand stays.
    private void Match()
    {
        _matching = true;
        try
        {
            if (IsSingle)
            {
                if (_lastPicked is { } file)
                    Rows[0].Choice = _choices.First(c => ReferenceEquals(c.File, file));
            }
            else
            {
                var chosen = Rows.Select(r => r.File).ToHashSet();
                var files = _files.Where(f => !chosen.Contains(f)).ToList();
                var rows = Rows.Where(r => !r.IsChanging && !r.IsDone).ToList();
                var matches = MatcherOf(rows, files).Match();
                for (var i = 0; i < rows.Count; i++)
                {
                    if (matches[i] is { } at)
                        rows[i].Choice = _choices.First(c => ReferenceEquals(c.File, files[at]));
                }
            }

            OnPairsChanged();
        }
        finally
        {
            _matching = false;
        }
    }

    private static AlbumFileMatcher MatcherOf(IReadOnlyList<ReplaceFileRow> rows, IReadOnlyList<ReplacementFile> files) => new(
        rows.Select(r => r.Track).ToList(),
        files.Select(f => { var tags = f.Tags.Clone(); tags.Path = f.Name; return tags; }).ToList());

    // Every pair's titles compared again, since what the titles of an edition
    // share takes all of them to see, and the files left over listed.
    private void OnPairsChanged()
    {
        var matcher = MatcherOf(Rows, _files);
        for (var i = 0; i < Rows.Count; i++)
        {
            if (Rows[i].File is not { } file)
            {
                Rows[i].MatchText = matcher.ClosestFile(i) is { } closest
                    ? $"Closest file: {_files[closest].Name}, {Describe(matcher.Explain(i, closest))}"
                    : null;
                continue;
            }

            Rows[i].MatchText = $"Match {Describe(matcher.Explain(i, _files.IndexOf(file)))}";
            Rows[i].SetTitleMatch(
                !matcher.TitlesAgree(i, _files.IndexOf(file)) ? TitleMatch.Different
                : string.IsNullOrWhiteSpace(file.Tags.Title) || SongTitle.SameLetters(file.Tags.Title, Rows[i].Track.Title) ? TitleMatch.Same
                : TitleMatch.Alike);
        }

        if (!IsSingle)
        {
            var used = Rows.Select(r => r.File).ToHashSet();
            foreach (var taken in Extras.Where(e => used.Contains(e.File)).ToList())
                Extras.Remove(taken);
            foreach (var file in _files.Where(f => !used.Contains(f) && Extras.All(e => e.File != f)))
            {
                // In the order they were chosen.
                var at = Extras.Count(e => _files.IndexOf(e.File) < _files.IndexOf(file));
                Extras.Insert(at, new ExtraFileRow(file, _isOneAlbum, RaiseReplaceChanged));
            }

            foreach (var extra in Extras)
            {
                var file = _files.IndexOf(extra.File);
                extra.MatchText = matcher.ClosestSong(file) is { } song
                    ? $"Closest song: {Rows[song].Title}, {Describe(matcher.Explain(song, file))}"
                    : null;
            }

            OnPropertyChanged(nameof(HasExtras));
        }

        RaiseReplaceChanged();
    }

    private static string Describe(PairScore score) =>
        score.IsEnough ? score.ToString() : $"{score}, needs {PairScore.EnoughPercent}%";

    // One file is one song's: the row that had it goes back to its own.
    private void OnChosen(ReplaceFileRow row)
    {
        if (_matching)
            return;

        _matching = true;
        try
        {
            if (row.File is { } file)
            {
                foreach (var other in Rows.Where(r => r != row && r.File == file))
                    other.Choice = _choices[0];
            }

            OnPairsChanged();
        }
        finally
        {
            _matching = false;
        }
    }

    private void RaiseReplaceChanged()
    {
        OnPropertyChanged(nameof(CanReplace));
        OnPropertyChanged(nameof(ReplaceLabel));
        OnPropertyChanged(nameof(KeepTagsHint));
        OnPropertyChanged(nameof(ErrorSummary));
        OnPropertyChanged(nameof(HasErrorSummary));
        OnPropertyChanged(nameof(WarningSummary));
        OnPropertyChanged(nameof(HasWarningSummary));
        ReplaceCommand.NotifyCanExecuteChanged();
    }

    private object? _sending;

    // Replacements, then what is added, then what is removed: the album is
    // never without a song whose new file has not arrived.
    private async Task ReplaceAsync()
    {
        IsBusy = true;
        try
        {
            var replacing = Pending.Where(r => r.IsReplacing).ToList();
            var adding = PendingExtras.ToList();
            var removing = Pending.Where(r => r.IsRemoving).ToList();
            var album = Rows.Select(r => r.Track).ToList();

            for (var i = 0; i < replacing.Count; i++)
            {
                var row = replacing[i];
                row.Error = await SendAsync(row,
                    replacing.Count == 1 ? "Replacing the file…" : $"Replacing {i + 1} of {replacing.Count}…",
                    progress => _service.ReplaceAsync(row.Track, row.File!, KeepTags, progress, _closing.Token));
                row.IsDone = row.Error == null;
            }

            for (var i = 0; i < adding.Count; i++)
            {
                var extra = adding[i];
                extra.Error = await SendAsync(extra,
                    adding.Count == 1 ? "Adding the new song…" : $"Adding {i + 1} of {adding.Count}…",
                    progress => _service.AddAsync(album, extra.File, KeepTags, progress, _closing.Token));
                extra.IsDone = extra.Error == null;
            }

            foreach (var row in removing)
            {
                _closing.Token.ThrowIfCancellationRequested();
                Status = removing.Count == 1 ? "Removing the song…" : $"Removing {removing.Count} songs…";
                row.Error = await _service.RemoveAsync(row.Track);
                row.IsDone = row.Error == null;
            }

            // ErrorSummary says what failed.
            Status = null;
            if (!replacing.Concat(removing).Any(r => r.HasError) && !adding.Any(e => e.HasError))
                Finished?.Invoke(this, EventArgs.Empty);
        }
        catch (OperationCanceledException)
        {
            // Closed part-way: what was replaced stays replaced.
        }
        finally
        {
            _sending = null;
            IsBusy = false;
            RaiseReplaceChanged();
            if (_closing.IsCancellationRequested)
                DeleteTemporary();
        }
    }

    private async Task<string?> SendAsync(object what, string status, Func<Action<double>, Task<string?>> send)
    {
        Status = status;
        // A report can land after what it is about is done.
        IProgress<double> progress = new Progress<double>(sent =>
        {
            if (ReferenceEquals(_sending, what))
                Status = $"{status} {sent:P0}";
        });
        _sending = what;
        var error = await send(progress.Report);
        _sending = null;
        return error;
    }

    // The window or sheet has gone. A file part-way to the server is dropped.
    public void Close()
    {
        _closing.Cancel();
        if (!IsBusy)
            DeleteTemporary();
    }

    private void DeleteTemporary()
    {
        if (_temporary == null)
            return;

        try
        {
            Directory.Delete(_temporary, recursive: true);
            _temporary = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not delete {Folder}", _temporary);
        }
    }
}
