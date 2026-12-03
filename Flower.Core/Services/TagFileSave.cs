using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

using Microsoft.Extensions.Logging;

using Flower.Logging;

namespace Flower.Services;

// Every tag write in Flower goes through here: tags, covers, the compilation
// flag, on a device and on the server alike.
//
// The edit is made to a copy, which then replaces the song by a rename, never
// to the song in place. TagLib opens a file to save it with FileShare.None,
// which .NET turns into an exclusive flock on macOS, Linux and the phones, and
// anything already reading the song holds a shared one. The server holds one
// for the whole time it is sending the song, which on a phone on cellular is
// minutes (the phone pulls it as it plays), so every edit of the song a
// listener was playing failed with "being used by another process": 67 of
// them on one server in a week, all for that reason. A rename needs no lock on
// the file it replaces. Whoever was reading it carries on with the old file
// until they close it, and the next open gets the new one. A stream reopened
// mid-song lands at a different byte by then, which SeekableHttpStream
// handles (Realign).
//
// The copy is a hidden .tmp beside the song (a rename has to stay on one
// file system), so it is nothing a scan, the folder watcher or an upload
// would ever take for a song (Importer.IsImportable). One left behind by a
// crash is deleted by the next walk of the folders that finds it a day old
// (Importer.ScannableFiles).
//
// Not on Windows, where a file another process has open without
// FileShare.Delete cannot be replaced: there a held song fails the save as it
// always did, and the copy is removed.
public static class TagFileSave
{
    private const string LeftoverPrefix = ".flower-save-";
    private const string LeftoverExtension = ".tmp";

    // Far longer than any save takes, even of a large FLAC on a slow share.
    internal static readonly TimeSpan LeftoverAge = TimeSpan.FromDays(1);

    // The copies this process is working on right now, which no sweep may
    // take however old the clock says they are.
    private static readonly ConcurrentDictionary<string, byte> InProgress = new(StringComparer.Ordinal);

    // Two saves of one song at once would each copy the original and the
    // second rename would undo the first's edit. In place, the lock refused
    // the second; here they take turns. A replacement of the file takes the
    // same turn (Hold), or a save would put the old audio back (UF-46).
    //
    // One lock for each file, never shared: a holder may go on to take
    // another (a pulled song's download), and locks shared by hash once let
    // two holders of unrelated files wait on each other for ever. An entry
    // lives while anyone holds or waits for it.
    private static readonly Dictionary<string, PathLock> Locks = new(StringComparer.Ordinal);

    private sealed class PathLock
    {
        public int Users;
    }

    // Holds these files against a save through here, and against another
    // holder, until disposed: whoever changes a song's file other than by
    // Edit (SongFileReplacer). Re-entrant, so a holder may still call Edit.
    // Several files are taken in one order, so two holders of the same ones
    // cannot each wait on the other.
    public static IDisposable Hold(params string[] paths)
    {
        var targets = paths.Select(Resolve).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        foreach (var target in targets)
            Enter(target);
        return new Held(targets);
    }

    private sealed class Held(string[] targets) : IDisposable
    {
        private bool _released;

        public void Dispose()
        {
            if (_released)
                return;
            _released = true;
            foreach (var target in targets.Reverse())
                Exit(target);
        }
    }

    private static void Enter(string target)
    {
        PathLock entry;
        lock (Locks)
        {
            if (!Locks.TryGetValue(target, out entry!))
                Locks[target] = entry = new PathLock();
            entry.Users++;
        }

        Monitor.Enter(entry);
    }

    private static void Exit(string target)
    {
        lock (Locks)
        {
            var entry = Locks[target];
            Monitor.Exit(entry);
            if (--entry.Users == 0)
                Locks.Remove(target);
        }
    }

    // The file a link points at is the one to change; replacing the link
    // itself would turn it into a copy.
    // A path with nothing there yet (a replacement's new name) is itself.
    private static string Resolve(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? path : path;
    }

    // Opens the song as TagLib would, lets edit change the tag, and saves the
    // result over the song. edit returns false when there turned out to be
    // nothing to change, and the song is left as it was. Throws whatever the
    // copy, TagLib or the rename throws; the song is untouched when it does.
    // namedAs is the song's name, for a file that is not yet under it.
    public static T Edit<T>(string path, Func<TagLib.File, (bool Changed, T Result)> edit, string? namedAs = null)
    {
        var target = Resolve(path);
        var folder = Path.GetDirectoryName(target) ?? ".";
        var copy = Path.Combine(folder, LeftoverPrefix + Guid.NewGuid().ToString("N") + LeftoverExtension);

        using (Hold(target))
        {
            InProgress[copy] = 0;
            try
            {
                File.Copy(target, copy);
                // A copy may keep the original's date, which would make it look
                // a day old to a sweep running in another process.
                File.SetLastWriteTimeUtc(copy, DateTime.UtcNow);

                (bool Changed, T Result) outcome;
                // The type comes from the song's name, not the copy's, which
                // is the point of the copy's name.
                using (var tagFile = TagLib.File.Create(
                           new TagLib.File.LocalFileAbstraction(copy), MimeTypeOf(namedAs ?? target), TagLib.ReadStyle.Average))
                {
                    outcome = edit(tagFile);
                    if (outcome.Changed)
                        tagFile.Save();
                }

                if (outcome.Changed)
                {
                    DurableFile.Flush(copy);
                    Replace(target, copy);
                }
                return outcome.Result;
            }
            finally
            {
                TryDelete(copy);
                InProgress.TryRemove(copy, out _);
            }
        }
    }

    public static void Edit(string path, Action<TagLib.File> edit, string? namedAs = null) =>
        Edit(path, file =>
        {
            edit(file);
            return (true, 0);
        }, namedAs);

    // Whether TagLib takes the song for corrupt and so refuses every save of
    // it ("File not writeable", whatever its permissions): stray bytes after
    // the audio of an m4a, most often. Nothing here repairs one.
    public static bool IsDamaged(string path)
    {
        try
        {
            using var tagFile = TagLib.File.Create(path);
            return tagFile.PossiblyCorrupt;
        }
        catch (TagLib.CorruptFileException)
        {
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // A hidden name beside this file for a whole file on its way to replacing
    // it, which no scan or watcher takes for a song, and which the same sweep
    // clears up if a crash leaves it behind.
    public static string TemporaryPathBeside(string path) =>
        Path.Combine(Path.GetDirectoryName(path) ?? ".", LeftoverPrefix + Guid.NewGuid().ToString("N") + LeftoverExtension);

    // Copies a song in under such a name and renames it once all of it is
    // there, so nothing ever finds half of it under its own. Throws when
    // target exists, like the plain copy it stands in for.
    public static void CopyWhole(string source, string target, Action<string, string>? copyFile = null)
    {
        var arriving = TemporaryPathBeside(target);
        InProgress[arriving] = 0;
        try
        {
            (copyFile ?? File.Copy)(source, arriving);
            DurableFile.Flush(arriving);
            File.Move(arriving, target);
        }
        finally
        {
            TryDelete(arriving);
            InProgress.TryRemove(arriving, out _);
        }
    }

    // Keeps a file under such a name from any sweep in this process until
    // disposed, however old its date: one whose contents keep theirs.
    internal static IDisposable Working(string path)
    {
        InProgress[path] = 0;
        return new Finished(path);
    }

    private sealed class Finished(string path) : IDisposable
    {
        public void Dispose() => InProgress.TryRemove(path, out _);
    }

    // Whether this is the copy of a save, by its name.
    public static bool IsLeftover(string path)
    {
        var name = Path.GetFileName(path);
        return name.StartsWith(LeftoverPrefix, StringComparison.Ordinal)
               && name.EndsWith(LeftoverExtension, StringComparison.Ordinal);
    }

    // Deletes the file if it is the copy of a save that never finished: named
    // as one, a day old, and not one this process is working on. True when it
    // is a save's copy at all, deleted or not, so a walk can pass over it.
    public static bool ClearIfLeftover(string path, ILogger? logger = null)
    {
        if (!IsLeftover(path))
            return false;

        try
        {
            if (!InProgress.ContainsKey(path) && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > LeftoverAge)
            {
                File.Delete(path);
                logger?.LogInformation("Deleted {Path}, left behind by a tag save that never finished", LogPath.Short(path));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger?.LogWarning(ex, "Could not delete {Path}, left behind by a tag save", LogPath.Short(path));
        }

        return true;
    }

    // What TagLib.File.Create(path) would have chosen for the song.
    internal static string MimeTypeOf(string path) =>
        "taglib/" + Path.GetExtension(path).TrimStart('.').ToLowerInvariant();

    // Windows refuses to replace a file another process has open without
    // FileShare.Delete with access denied, not the sharing violation an
    // in-place save met. It is reported as that violation, which is what it
    // is and what TrackTagEdits waits out; a song that is itself read-only
    // stays access denied.
    private static void Replace(string target, string copy)
    {
        try
        {
            File.Move(copy, target, overwrite: true);
        }
        catch (UnauthorizedAccessException ex) when (OperatingSystem.IsWindows()
                                                     && (File.GetAttributes(target) & FileAttributes.ReadOnly) == 0)
        {
            const int sharingViolation = unchecked((int)0x80070020);
            throw new IOException($"{LogPath.Short(target)} is open in another process ({ex.Message})", sharingViolation);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            // The copy takes the song's attributes, and Windows will not
            // delete a read-only file, which is just the song a save fails on.
            if (OperatingSystem.IsWindows() && File.Exists(path))
                File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left for a sweep.
        }
    }
}
