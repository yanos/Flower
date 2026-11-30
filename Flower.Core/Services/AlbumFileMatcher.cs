using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using Flower.Models;

namespace Flower.Services;

// What a pair was judged on. NumberAgrees is null when one of the two has no
// track number; Numbers is false when the album's numbers were not gone by.
public sealed record PairScore(double Score, double? Title, bool? NumberAgrees, bool Numbers, TimeSpan? Longer)
{
    // The most a pair can score: one title, one number, one length.
    private const double Most = 9;

    public int Percent => (int)Math.Round(100 * Math.Clamp(Score / Most, 0, 1));
    public bool IsEnough => Score >= AlbumFileMatcher.Enough;

    public static int EnoughPercent => (int)Math.Round(100 * AlbumFileMatcher.Enough / Most);

    public override string ToString()
    {
        var title = Title is { } alike ? $"title {alike:P0}" : "no title";
        var number = NumberAgrees switch
        {
            null => "no number",
            true => "same number",
            false => "other number",
        };
        var length = Longer is { } apart ? $"{apart.TotalSeconds:+0.0;-0.0;0.0} s" : "no length";
        return $"{Percent}% ({title}, {number}{(Numbers || NumberAgrees == null ? "" : ", ignored")}, {length})";
    }
}

// Which of the files chosen for an album is which of its songs: by title
// (SongTitle), track number and length, the whole album at once so that one
// song does not take the file that is plainly another's. A guess the person
// confirms, so a doubtful pair is left for them to make.
public sealed partial class AlbumFileMatcher
{
    // The least a pair is made on: an alike title, or a track number and a length.
    internal const double Enough = 3;

    private readonly IReadOnlyList<Track> _songs;
    private readonly IReadOnlyList<Track> _files;
    private readonly FileName[] _names;
    private readonly double[,] _titles;
    private readonly bool _numbersAgree;

    // files are read off the files themselves; Path is the name each had.
    public AlbumFileMatcher(IReadOnlyList<Track> songs, IReadOnlyList<Track> files)
    {
        _songs = songs;
        _files = files;
        _names = FileName.ReadAll(files);

        var ofSongs = songs.Select(s => SongTitle.Of(s.Title)).ToList();
        var ofFiles = files.Select((f, i) => SongTitle.Of(IsTagged(f) ? f.Title : _names[i].Title)).ToList();
        var barerSongs = SongTitle.WithoutShared(ofSongs, ofFiles);
        var barerFiles = SongTitle.WithoutShared(ofFiles, ofSongs);
        // A file is named, not titled, with its artist or an unseen number in front.
        var asWritten = files.Select((_, i) => SongTitle.Of(_names[i].WithNumber)).ToList();

        _titles = new double[songs.Count, files.Count];
        for (var s = 0; s < songs.Count; s++)
        {
            for (var f = 0; f < files.Count; f++)
            {
                var alike = Math.Max(
                    SongTitle.Similarity(ofSongs[s], ofFiles[f]),
                    SongTitle.Less(SongTitle.Similarity(barerSongs[s], barerFiles[f]), 0.02));
                if (!IsTagged(files[f]))
                    alike = Math.Max(alike, SongTitle.Less(SongTitle.Similarity(ofSongs[s], asWritten[f]), 0.02));
                _titles[s, f] = alike;
            }
        }

        _numbersAgree = NumbersAgree();
    }

    // The index in files for each song, or null.
    public IReadOnlyList<int?> Match()
    {
        var matches = new int?[_songs.Count];
        if (_songs.Count == 1 && _files.Count == 1)
        {
            matches[0] = 0;
            return matches;
        }

        var scores = new double[_songs.Count, _files.Count];
        for (var s = 0; s < _songs.Count; s++)
        {
            for (var f = 0; f < _files.Count; f++)
            {
                var score = Score(s, f);
                // Squared, so that one plain pair outweighs two doubtful ones.
                scores[s, f] = score < Enough ? 0 : score * score - Apart(s, f).TotalSeconds / 1000;
            }
        }

        var pairs = Assignment.Best(scores);
        for (var s = 0; s < _songs.Count; s++)
        {
            if (pairs[s] is { } f && scores[s, f] > 0)
                matches[s] = f;
        }

        return matches;
    }

    // Whether this file's title is the song's, or it has none to say.
    public bool TitlesAgree(int song, int file) =>
        !IsTagged(_files[file]) || string.IsNullOrWhiteSpace(_songs[song].Title) || _titles[song, file] >= SongTitle.Alike;

    // For the window to show, matched or not.
    public PairScore Explain(int song, int file)
    {
        var (a, b) = (_songs[song], _files[file]);
        var hasTitles = !string.IsNullOrWhiteSpace(a.Title) && (IsTagged(b) || _names[file].WithNumber.Length > 0);
        return new PairScore(
            Score(song, file),
            hasTitles ? _titles[song, file] : null,
            a.TrackNumber == 0 || NumberOf(file).Track == 0 ? null : SameNumber(song, file),
            _numbersAgree,
            a.Duration <= TimeSpan.Zero || b.Duration <= TimeSpan.Zero ? null : b.Duration - a.Duration);
    }

    // The file closest to a song, and the song closest to a file.
    public int? ClosestFile(int song) => Closest(_files.Count, f => Score(song, f));

    public int? ClosestSong(int file) => Closest(_songs.Count, s => Score(s, file));

    private static int? Closest(int count, Func<int, double> score) =>
        count == 0 ? null : Enumerable.Range(0, count).MaxBy(score);

    private double Score(int s, int f)
    {
        var (song, file) = (_songs[s], _files[f]);
        var score = _titles[s, f] switch
        {
            >= SongTitle.Alike => 5 * _titles[s, f],
            < SongTitle.Unlike when IsTagged(file) && !string.IsNullOrWhiteSpace(song.Title) => -1,
            _ => 0,
        };
        if (_numbersAgree && SameNumber(s, f))
            score += 2;

        if (song.Duration <= TimeSpan.Zero || file.Duration <= TimeSpan.Zero)
            return score;

        return score + Apart(s, f).TotalSeconds switch
        {
            <= 3 => 2,
            <= 10 => 1,
            // A live take or an edit of the same title.
            > 30 => -3,
            _ => 0,
        };
    }

    // Whether the titles that plainly match also sit at the same numbers.
    // They don't in an edition with a song added, or with its discs numbered
    // otherwise, where a number says nothing of the rest either.
    private bool NumbersAgree()
    {
        var (same, other) = (0, 0);
        for (var s = 0; s < _songs.Count; s++)
        {
            var alike = Enumerable.Range(0, _files.Count).Where(f => _titles[s, f] >= 0.9).ToList();
            if (alike is not [var only] || _songs[s].TrackNumber == 0 || NumberOf(only).Track == 0)
                continue;
            if (SameNumber(s, only))
                same++;
            else
                other++;
        }

        return other < 2 || same >= other;
    }

    private bool SameNumber(int s, int f)
    {
        var (disc, number) = NumberOf(f);
        return number != 0 && number == _songs[s].TrackNumber
            && Math.Max(disc, 1) == Math.Max(_songs[s].DiscNumber, 1);
    }

    private (uint Disc, uint Track) NumberOf(int f) =>
        _files[f].TrackNumber != 0
            ? (_files[f].DiscNumber, _files[f].TrackNumber)
            : (_files[f].DiscNumber != 0 ? _files[f].DiscNumber : _names[f].Disc, _names[f].Track);

    private TimeSpan Apart(int s, int f) => (_songs[s].Duration - _files[f].Duration).Duration();

    private static bool IsTagged(Track file) => !string.IsNullOrWhiteSpace(file.Title);

    // What a file's name says: "01 - Debaser.flac", "1-04 Debaser.mp3",
    // "Pixies - Doolittle - 01 - Debaser.flac".
    private sealed partial record FileName(uint Disc, uint Track, string Title, string WithNumber)
    {
        public static FileName[] ReadAll(IReadOnlyList<Track> files)
        {
            var stems = files.Select(f => Path.GetFileNameWithoutExtension(f.Path ?? "").Replace('_', ' ').Trim()).ToList();
            var shared = SharedStart(stems);
            return stems.Select(s => Read(s[shared..])).ToArray();
        }

        private static FileName Read(string name)
        {
            var match = Numbered().Match(name);
            if (!match.Success)
                return new FileName(0, 0, name, name);

            _ = uint.TryParse(match.Groups["disc"].Value, out var disc);
            return new FileName(disc, uint.Parse(match.Groups["track"].Value), match.Groups["title"].Value, name);
        }

        // Up to the last whole word every name starts with, and not into the
        // number that tells them apart.
        private static int SharedStart(List<string> names)
        {
            if (names.Count < 2)
                return 0;

            var shared = names.Min(n => n.Length);
            foreach (var name in names)
            {
                while (!name.AsSpan(0, shared).Equals(names[0].AsSpan(0, shared), StringComparison.OrdinalIgnoreCase))
                    shared--;
            }

            while (shared > 0 && char.IsLetterOrDigit(names[0][shared - 1]))
                shared--;
            return shared;
        }

        // Three digits at most: a longer number is a year, or the title.
        [GeneratedRegex(@"^\s*((?<disc>[0-9]{1,2})[-.])?(?<track>[0-9]{1,3})(?![0-9])[\s\-.]*(?<title>.*)$")]
        private static partial Regex Numbered();
    }
}
