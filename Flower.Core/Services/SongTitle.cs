using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Flower.Services;

// A title taken apart for comparing with another spelling of it. No word in
// any language is known here: what an edition adds to a title ("(Remastered)",
// " - 2011年リマスター") is told by where it stands, by its being on one side
// only, and by how many of the other titles have it too (WithoutShared).
public sealed class SongTitle
{
    // Two titles at least this alike are taken for one.
    public const double Alike = 0.8;

    // Alike in nothing but a few letters: two different titles.
    public const double Unlike = 0.4;

    private const string Opening = "([{<【〔〈《";
    private const string Closing = ")]}>】〕〉》";

    private readonly string[] _words;
    private readonly string[] _core;
    private readonly string[][] _groups;

    private SongTitle(string[] words, string[] core, string[][] groups)
    {
        _words = words;
        _core = core;
        _groups = groups;
    }

    public bool IsEmpty => _words.Length == 0;

    public static SongTitle Of(string? text)
    {
        // Compatibility forms turn a full-width bracket or letter into the plain one.
        var plain = (text ?? "").Normalize(NormalizationForm.FormKD);
        var core = new StringBuilder();
        var group = new StringBuilder();
        var groups = new List<string[]>();
        var depth = 0;
        foreach (var c in plain)
        {
            if (Opening.Contains(c))
            {
                depth++;
                (depth == 1 ? core : group).Append(' ');
            }
            else if (Closing.Contains(c))
            {
                if (depth > 0 && --depth == 0)
                {
                    groups.Add(Words(group.ToString()));
                    group.Clear();
                }
                group.Append(depth > 0 ? " " : "");
            }
            else
            {
                (depth > 0 ? group : core).Append(c);
            }
        }

        // A bracket that never closes is a title cut off in it.
        groups.Add(Words(group.ToString()));
        var all = Words(plain);
        var outside = Words(core.ToString());
        groups.RemoveAll(g => g.Length == 0);
        return outside.Length == 0
            ? new SongTitle(all, all, [])
            : new SongTitle(all, outside, [.. groups]);
    }

    // But for case, accents and punctuation.
    public static bool SameLetters(string? a, string? b) => Of(a)._words.AsSpan().SequenceEqual(Of(b)._words);

    // From 0, nothing in common, to 1, the same letters.
    public static double Similarity(SongTitle a, SongTitle b)
    {
        if (a.IsEmpty || b.IsEmpty)
            return 0;

        var whole = Ratio(a._words, b._words);
        if (whole == 1)
            return 1;

        // The brackets both have are part of the title; those one has are
        // something added. Each side having its own makes them two takes, or
        // two parts, of one song; so does each its own number.
        var ownToA = a._groups.Where(g => !b._groups.Any(h => Ratio(g, h) >= Alike)).ToList();
        var ownToB = b._groups.Where(g => !a._groups.Any(h => Ratio(g, h) >= Alike)).ToList();
        var core = Math.Max(Ratio(a._core, b._core), AsStartOf(a._core, b._core));
        if (NumbersDiffer(a._words, b._words) || ownToA.Count > 0 && ownToB.Count > 0)
            core -= 0.25;
        else if (ownToA.Count + ownToB.Count > 0)
            core = Less(core, 0.05);
        return Math.Max(whole, core);
    }

    // These titles without the words that at least half of them start or end
    // with, or have in brackets, and none of the others do: the edition, or
    // the artist, put in every title of one of the two.
    public static IReadOnlyList<SongTitle> WithoutShared(IReadOnlyList<SongTitle> titles, IReadOnlyList<SongTitle> others)
    {
        var head = Shared(titles, others, (words, count) => words[..count]);
        var tail = Shared(titles, others, (words, count) => words[^count..]);
        var theirs = others.SelectMany(o => o._groups).Select(Text).ToHashSet();
        var groups = titles
            .SelectMany(t => t._groups.Select(Text).Distinct())
            .GroupBy(g => g)
            .Where(g => g.Count() >= Least(titles) && !theirs.Contains(g.Key))
            .Select(g => g.Key)
            .ToHashSet();
        return titles.Select(t => t.Without(head, tail, groups)).ToList();
    }

    private static int Least(IReadOnlyList<SongTitle> titles) => Math.Max(2, (titles.Count + 1) / 2);

    private static string Text(string[] words) => string.Join(' ', words);

    private static string[]? Shared(
        IReadOnlyList<SongTitle> titles, IReadOnlyList<SongTitle> others, Func<string[], int, string[]> part)
    {
        for (var count = 8; count > 0; count--)
        {
            var most = titles
                .Where(t => t._core.Length > count)
                .GroupBy(t => Text(part(t._core, count)))
                .OrderByDescending(g => g.Count())
                .FirstOrDefault();
            if (most == null || most.Count() < Least(titles))
                continue;
            if (others.Any(o => o._core.Length >= count && Text(part(o._core, count)) == most.Key))
                continue;
            return part(most.First()._core, count);
        }

        return null;
    }

    private SongTitle Without(string[]? head, string[]? tail, HashSet<string> groups)
    {
        var core = _core;
        if (head != null && core.Length > head.Length && core.AsSpan(0, head.Length).SequenceEqual(head))
            core = core[head.Length..];
        if (tail != null && core.Length > tail.Length && core.AsSpan(core.Length - tail.Length).SequenceEqual(tail))
            core = core[..^tail.Length];

        var left = _groups.Where(g => !groups.Contains(Text(g))).ToArray();
        return core.Length == _core.Length && left.Length == _groups.Length
            ? this
            : new SongTitle([.. core, .. left.SelectMany(g => g)], core, left);
    }

    // The longer title starting with the shorter and then drifting off. The
    // more there is after it, the less the two are one title ("One", "One More
    // Time"), but never less than alike: what it is paired on besides decides.
    private static double AsStartOf(string[] a, string[] b)
    {
        var (shorter, longer) = string.Concat(a).Length <= string.Concat(b).Length ? (a, b) : (b, a);
        var best = 0.0;
        // Whole words, and one more or fewer than the shorter for a space that
        // came or went.
        for (var count = Math.Max(1, shorter.Length - 1); count <= Math.Min(longer.Length - 1, shorter.Length + 1); count++)
        {
            var start = Ratio(shorter, longer[..count]);
            if (start < Alike)
                continue;
            var rest = (double)longer[count..].Sum(w => w.Length) / longer.Sum(w => w.Length);
            best = Math.Max(best, Less(start, 0.2 * rest));
        }

        return best;
    }

    // Behind a closer pair, but no less alike for it.
    public static double Less(double similarity, double by) =>
        similarity >= Alike ? Math.Max(Alike, similarity - by) : similarity - by;

    // How much of two texts is the same, by the letters to change to make one
    // the other. Numbers are not spelling: "Part 1" is a letter from "Part 2".
    private static double Ratio(string[] a, string[] b)
    {
        var (x, y) = (Text(a), Text(b));
        if (x == y)
            return 1;

        var length = Math.Max(x.Length, y.Length);
        var ratio = length == 0 ? 0 : 1 - (double)Edits(x, y) / length;
        return NumbersDiffer(a, b) ? ratio / 2 : ratio;
    }

    private static bool NumbersDiffer(string[] a, string[] b)
    {
        var mine = a.Where(IsNumber).ToList();
        var theirs = b.Where(IsNumber).ToList();
        return mine.Except(theirs).Any() && theirs.Except(mine).Any();
    }

    // Levenshtein, with two letters swapped counted as one typo.
    private static int Edits(string a, string b)
    {
        var before = new int[b.Length + 1];
        var last = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var row = new int[b.Length + 1];
            row[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                row[j] = Math.Min(Math.Min(row[j - 1], last[j]) + 1, last[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
                if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1])
                    row[j] = Math.Min(row[j], before[j - 2] + 1);
            }

            (before, last) = (last, row);
        }

        return last[b.Length];
    }

    private static string[] Words(string text)
    {
        var letters = new StringBuilder();
        foreach (var c in text)
        {
            if (char.IsLetterOrDigit(c) || CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.SpacingCombiningMark or UnicodeCategory.Surrogate)
                letters.Append(char.ToLowerInvariant(c));
            else if (char.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark && c is not ('\'' or '’' or '‘' or '`'))
                letters.Append(' ');
        }

        var words = letters.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // A title that is all punctuation is its punctuation.
        return words.Length == 0 && !string.IsNullOrWhiteSpace(text)
            ? [string.Concat(text.Where(c => !char.IsWhiteSpace(c)))]
            : words.Select(w => Roman.GetValueOrDefault(w, w.TrimStart('0') is { Length: > 0 } digits && IsNumber(w) ? digits : w)).ToArray();
    }

    private static bool IsNumber(string word) => word.All(char.IsAsciiDigit);

    private static readonly Dictionary<string, string> Roman =
        "i ii iii iv v vi vii viii ix x xi xii xiii xiv xv xvi xvii xviii xix xx"
            .Split(' ').Select((numeral, i) => (numeral, number: (i + 1).ToString(CultureInfo.InvariantCulture)))
            .ToDictionary(p => p.numeral, p => p.number);
}
