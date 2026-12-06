using System.Collections.Generic;
using System.Linq;

namespace Flower.Services;

// A song whose file did not take a change, and whether that is because the file
// is damaged (TagFileSave.IsDamaged). Title is null for one unknown here.
public sealed record FailedFile(string? Title, bool Damaged);

// What Track Info says when a Save did not reach every file: how many, why
// when that is known, and which, so the user can go and sort them out.
public static class FileWriteFailure
{
    private const int NamedAtMost = 3;

    // failureVerb reads into the count: "Couldn't add the artwork to".
    // Null when nothing failed. failed may name fewer than failedCount.
    public static string? Describe(
        string failureVerb, int total, int failedCount, IReadOnlyList<FailedFile> failed, bool onServer = false)
    {
        if (failedCount == 0)
            return null;

        var where = onServer ? " on the server" : "";
        var what = total == 1 ? $"the song{where}" : $"{failedCount} of {total} songs{where}";
        return $"{failureVerb} {what}. {Remedy(failed)}".TrimEnd();
    }

    // Damaged files and the rest have different remedies, so each gets its own
    // sentence, naming the songs.
    public static string Remedy(IReadOnlyList<FailedFile> failed)
    {
        var sentences = new List<string>();
        var damaged = failed.Where(f => f.Damaged).ToList();
        if (damaged.Count > 0)
            sentences.Add(damaged.Count == 1
                ? $"{Names(damaged)} has a damaged file, which Flower leaves alone rather than risk making it worse. Use Replace File… to swap in a good copy, then try again."
                : $"{Names(damaged)} have damaged files, which Flower leaves alone rather than risk making them worse. Use Replace Files… to swap in good copies, then try again.");

        var rest = failed.Where(f => !f.Damaged).ToList();
        if (rest.Count > 0)
            sentences.Add(rest.Count == 1
                ? $"Check that the file of {Names(rest)} isn't locked or read-only, then try again."
                : $"Check that the files of {Names(rest)} aren't locked or read-only, then try again.");

        return string.Join(" ", sentences);
    }

    private static string Names(IReadOnlyList<FailedFile> files)
    {
        var names = files.Take(NamedAtMost).Select(f => $"“{f.Title ?? "Unknown song"}”").ToList();
        if (files.Count > NamedAtMost)
            names.Add($"{files.Count - NamedAtMost} more");
        return names.Count == 1 ? names[0] : $"{string.Join(", ", names.SkipLast(1))} and {names[^1]}";
    }
}
