using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

using Microsoft.Extensions.Logging;

using Flower.Logging;
using Flower.Models;

namespace Flower.Services;

public enum ReplacementRefusal
{
    None,

    // The new file plays for much less long than the one it would replace, or
    // than it says it does: damaged, most likely.
    CutShort,

    // The new file is of lesser quality (AudioQuality).
    LesserVersion,

    // A different file already has the name the new one would get.
    NameTaken,

    // Not a song this can read.
    Unreadable,

    CannotWrite,
}

// Confirmed is somebody having chosen this file for this song: it may be
// shorter or worse. KeepTags carries the song's tags and cover over into the
// new file. KeepOld sets the old file aside when the audio differs. The dates
// and stamp are for a device applying its server's new version, which the
// server has already dated.
public sealed record ReplacementOptions(
    bool Confirmed = false,
    bool KeepTags = false,
    bool KeepOld = true,
    DateTimeOffset? ReplacedAt = null,
    Func<string, string?>? FileStamp = null,
    bool DatesAreGiven = false,
    TagEdits? TagEdits = null,
    DateTimeOffset? ArtEditedAt = null);

public sealed record ReplacementResult(
    ReplacementRefusal Refusal,
    string? Error = null,
    Track? Track = null,
    TagEdits? TagEdits = null,
    DateTimeOffset? ArtEditedAt = null,
    DateTimeOffset? ReplacedAt = null,
    Exception? Exception = null)
{
    public bool Succeeded => Refusal == ReplacementRefusal.None;
}

// A song's file swapped for another of the same song, wherever that happens:
// on the server for an upload, on a device for a song of its own or a new
// version from its server. The song keeps its id, plays, star and playlists.
//
// The new file takes the old one's name with its own extension. The old one
// goes straight to where it is kept (Library.ReplacedFiles) if its audio is
// different; if the two differ in tags and artwork alone, it is kept under a
// hidden name until the new one has been read back as a song, then deleted.
//
// Each holds the song's file (TagFileSave.Hold) from first look to last
// rename, so a tag save, or another replacement, takes its turn before or
// after, never halfway through.
public sealed class SongFileReplacer(
    Library library, Importer.Importer importer, IAudioProbe probe, Func<IReadOnlyList<string>> libraryRoots, ILogger logger,
    Action<string, string>? moveAcrossVolumes = null)
{
    // Hidden, so a scan passes it by (Importer.IsUnderHiddenFolder), and on
    // the music's own volume, so setting a file aside is a rename.
    public const string AsideFolder = ".flower-replaced";

    // Decoders disagree with containers by a frame or two.
    private static readonly TimeSpan LengthSlack = TimeSpan.FromSeconds(2);

    private readonly Action<string, string> _moveAcrossVolumes = moveAcrossVolumes ?? ((from, to) => File.Move(from, to));

    // newFile is moved into place. On a refusal it is still where it was, and
    // the song still has its old file.
    public ReplacementResult Replace(Track track, string newFile, string extension, ReplacementOptions options)
    {
        if (library.Tracks.FirstOrDefault(t => t.Id == track.Id) is not { Path: { } oldPath } current)
            return Refuse(ReplacementRefusal.Unreadable, "That song has no file here to replace.");

        extension = "." + extension.TrimStart('.').ToLowerInvariant();
        var sameKind = string.Equals(Path.GetExtension(oldPath), extension, StringComparison.OrdinalIgnoreCase);
        var target = sameKind ? oldPath : Path.ChangeExtension(oldPath, extension);
        var name = Path.GetFileName(target);
        using var held = TagFileSave.Hold(oldPath, target);
        if (library.Tracks.FirstOrDefault(t => t.Id == track.Id)?.Path != oldPath)
            return Refuse(ReplacementRefusal.CannotWrite, $"{name} changed while it was being replaced; try again.");

        if (!Importer.Importer.IsImportable(target) || importer.ReadAs(newFile, target) is not { } incoming)
            return Refuse(ReplacementRefusal.Unreadable, $"The new version of {name} is not an audio file that can be read.");

        if (!sameKind && IsTaken(target, current))
            return Refuse(ReplacementRefusal.NameTaken, $"There is already a different file called {name}.");

        var hadOld = File.Exists(oldPath);
        var sameAudio = false;
        // Decoding is the slow part, and asked for only where it decides something.
        if (hadOld && (options.KeepOld || !options.Confirmed))
        {
            var before = probe.Decode(oldPath);
            var after = probe.Decode(newFile);
            sameAudio = before != null && after != null && before.Length > TimeSpan.Zero && before.SampleHash == after.SampleHash;
            if (!sameAudio && !options.Confirmed)
            {
                if (before != null && after != null && IsCutShort(before.Length, after.Length, incoming.Duration))
                {
                    return Refuse(ReplacementRefusal.CutShort,
                        $"The new version of {name} looks cut short: {Clock(after.Length)} of it plays, against {Clock(before.Length)} of the file it would replace.");
                }

                var (better, worse) = (AudioQuality.Of(current), AudioQuality.Of(incoming, extension));
                if (worse.IsWorseThan(better))
                {
                    return Refuse(ReplacementRefusal.LesserVersion,
                        $"The new version of {name} is {worse}, and the file it would replace is {better}.");
                }
            }
        }

        // Read while the old file still has a name TagLib can make sense of.
        var oldArt = hadOld ? LocalAlbumArtReader.EmbeddedIn(oldPath) : null;
        var drawnArt = hadOld ? LocalAlbumArtReader.ForFile(oldPath) : null;
        // An old file to be kept goes straight to where it is kept, and is on
        // record before it gets there; one that is not is named as a save's
        // copy, which a walk of the folders clears. So a replacement stopped
        // at any point leaves no old file that nothing lists (UF-62).
        var keep = hadOld && options.KeepOld && !sameAudio;
        var holding = keep ? KeepingPathFor(oldPath) : TagFileSave.TemporaryPathBeside(oldPath);
        var record = keep
            ? new ReplacedFile(holding, current.Id, oldPath, current.Title ?? Path.GetFileNameWithoutExtension(oldPath),
                AudioQuality.Of(current).ToString(), DateTimeOffset.UtcNow)
            : null;
        using var working = keep ? null : TagFileSave.Working(holding);
        if (record != null)
            library.RememberReplacedFile(record);
        string? beside = null;
        var inPlace = false;

        void PutBack()
        {
            // The same single step back, for the same reason.
            if (inPlace && sameKind && File.Exists(target) && File.Exists(holding))
            {
                SwapIn(holding, target, newFile);
            }
            else
            {
                if (inPlace && File.Exists(target))
                    File.Move(target, newFile, overwrite: true);
                else if (beside != null && File.Exists(beside))
                    File.Move(beside, newFile, overwrite: true);
                if (File.Exists(holding))
                    File.Move(holding, oldPath, overwrite: true);
            }

            if (record != null)
                Forget(record);
        }

        Track? scanned;
        try
        {
            beside = MoveBeside(newFile, target);

            // The song's path never stands empty, so a process stopped at any
            // point leaves a whole file there, old or new (UF-48).
            if (sameKind && hadOld)
            {
                SwapIn(beside, target, holding);
                inPlace = true;
            }
            else
            {
                // Removed from the library and only waiting to be cleaned up.
                if (!sameKind && File.Exists(target))
                    LibraryRemoval.TrashOrDelete(target);
                File.Move(beside, target);
                inPlace = true;

                // Stopped before this, both files are there: a song twice
                // over, which a scan shows, rather than one lost.
                if (hadOld)
                    File.Move(oldPath, holding);
            }

            if (options.KeepTags)
                CarryTags(current, hadOld ? holding : null, oldPath, target, oldArt == null && drawnArt != null);
            scanned = importer.ImportFile(target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            PutBack();
            logger.LogWarning(ex, "Could not replace {Path} with its new version", LogPath.Short(oldPath));
            return Refuse(ReplacementRefusal.CannotWrite, $"{name} could not be written.") with { Exception = ex };
        }
        catch (Exception ex)
        {
            // TagLib throws more than its own types on a damaged file.
            PutBack();
            logger.LogWarning(ex, "Could not carry the tags of {Path} into its new version", LogPath.Short(oldPath));
            return Refuse(ReplacementRefusal.Unreadable, $"The new version of {name} can't hold the song's tags; it may be damaged.");
        }

        if (scanned == null)
        {
            PutBack();
            return Refuse(ReplacementRefusal.Unreadable, $"The new version of {name} is not an audio file that can be read.");
        }

        if (hadOld && !keep)
            TryDelete(holding);

        var replacedAt = options.ReplacedAt ?? DateTimeOffset.UtcNow;
        var (tagEdits, repaintedAt) = (options.TagEdits, options.ArtEditedAt);
        if (!options.DatesAreGiven)
        {
            // New tags are an edit, made wherever the file came from, and dated
            // now so that every other device takes them (Track.TagEdits). A
            // new version with the same tags is not one. The picture likewise.
            var fields = TrackTags.Differences(TrackTags.Of(current), TrackTags.Of(scanned));
            tagEdits = fields != TrackTagFieldSet.None ? TagEdits.Of(fields, replacedAt) : null;
            repaintedAt = hadOld && !TrackArtwork.Same(oldArt, LocalAlbumArtReader.EmbeddedIn(target)) ? replacedAt : null;
        }

        library.RestoreExcludedPaths([target]);
        var replaced = library.AddScannedTrack(
            scanned, tagEdits: tagEdits, artEditedAt: repaintedAt, fileReplacedAt: replacedAt,
            fileStamp: options.FileStamp?.Invoke(target), replacing: current);
        logger.LogInformation("Replaced the file of {TrackId} with {Quality}, in place of {OldQuality}",
            replaced.Id.ToKey(), AudioQuality.Of(replaced), AudioQuality.Of(current));
        return new ReplacementResult(ReplacementRefusal.None, null, replaced, tagEdits, repaintedAt, replacedAt);
    }

    // A file set aside by a replacement, put back as its song's file; the one
    // it was replaced with is set aside in turn. A song no longer in the
    // library gets its file back where it was, for a scan to find.
    public ReplacementResult Restore(string path)
    {
        if (library.FindReplacedFile(path) is not { } record)
            return Refuse(ReplacementRefusal.Unreadable, "That file isn't one that was replaced.");

        if (!File.Exists(record.Path))
        {
            // Deleted by hand since: nothing is left to put back. A drive that
            // is away is not that, and its file is still on it (UF-58).
            if (RootOf(record.Path) is not { } root || !LibraryFolders.WasDeleted(record.Path, root))
            {
                return Refuse(ReplacementRefusal.CannotWrite,
                    $"{Path.GetFileName(record.OriginalPath)} can't be reached. Connect the drive it is on, then try again.");
            }

            library.ForgetReplacedFiles([record.Path]);
            return new ReplacementResult(ReplacementRefusal.None);
        }

        if (library.Tracks.FirstOrDefault(t => t.Id == record.TrackId) is { Path: not null } track)
        {
            // Unconditionally: the file chosen is the point, better or worse.
            var result = Replace(track, record.Path, Path.GetExtension(record.OriginalPath), new ReplacementOptions(Confirmed: true));
            if (result.Succeeded)
                Forget(record);
            return result;
        }

        using var held = TagFileSave.Hold(record.OriginalPath);
        try
        {
            if (File.Exists(record.OriginalPath))
                return Refuse(ReplacementRefusal.NameTaken, $"There is already a different file called {Path.GetFileName(record.OriginalPath)}.");

            Directory.CreateDirectory(Path.GetDirectoryName(record.OriginalPath)!);
            File.Move(record.Path, record.OriginalPath);
            library.RestoreExcludedPaths([record.OriginalPath]);
            Forget(record);
            return new ReplacementResult(ReplacementRefusal.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not put back {Path}", LogPath.Short(record.OriginalPath));
            return Refuse(ReplacementRefusal.CannotWrite, $"{Path.GetFileName(record.OriginalPath)} could not be put back.");
        }
    }

    private void Forget(ReplacedFile record)
    {
        library.ForgetReplacedFiles([record.Path]);
        LibraryFolders.RemoveEmptyFolders(Path.GetDirectoryName(record.Path), RootOf(record.Path));
    }

    // Cut short: a file that plays for less than it says, and less than the
    // one it replaces; or far less than that one, whatever it says. The
    // container is not asked alone, because a VBR MP3 with no length header
    // has its length guessed.
    internal static bool IsCutShort(TimeSpan before, TimeSpan after, TimeSpan declared)
    {
        if (before <= TimeSpan.Zero || after >= before - LengthSlack)
            return after <= TimeSpan.Zero && before > TimeSpan.Zero;
        return after < declared - LengthSlack || after < before * 0.9;
    }

    // Hidden beside where it is going, so that what follows is a rename: this
    // is the step that copies, and the one a full disk fails. Nothing at the
    // song's own path has been touched when it does, and what it leaves is
    // cleared away; the rename that follows cannot run out of space.
    internal string MoveBeside(string file, string target)
    {
        var beside = TagFileSave.TemporaryPathBeside(target);
        try
        {
            _moveAcrossVolumes(file, beside);

            // A move keeps the file's date, and one days old would look like
            // a leftover to a sweep (TagFileSave.ClearIfLeftover).
            File.SetLastWriteTimeUtc(beside, DateTime.UtcNow);
            DurableFile.Flush(beside);
            return beside;
        }
        catch
        {
            TryDelete(beside);
            throw;
        }
    }

    private bool IsTaken(string target, Track current) =>
        File.Exists(target) && !library.IsExcludedPath(target)
        || library.Tracks.Any(t => t.Id != current.Id && library.PathRules.Equals(t.Path, target));

    // The song's tags and pictures, into its new file: from the old one, or
    // from what the library knows when that is missing or cannot be read.
    private static void CarryTags(Track track, string? old, string oldName, string target, bool dropPictures)
    {
        TagLib.File? from = null;
        try
        {
            if (old != null)
            {
                from = TagLib.File.Create(
                    new TagLib.File.LocalFileAbstraction(old), TagFileSave.MimeTypeOf(oldName), TagLib.ReadStyle.None);
            }
        }
        catch (Exception)
        {
            // TagLib throws more than its own types on a damaged file.
        }

        using (from)
        {
            if (from == null)
                TrackTags.WriteToFile(target, TrackTags.Of(track));
            else
                TagFileSave.Edit(target, file => TagCarry.Copy(from, file, dropPictures));
        }
    }

    // Where a replaced file is kept: the hidden folder at its library
    // folder's top, or beside the song under a hidden name where that folder
    // cannot be made. No scan sees either.
    private string KeepingPathFor(string oldPath)
    {
        try
        {
            var aside = AsidePathFor(oldPath);
            Directory.CreateDirectory(Path.GetDirectoryName(aside)!);
            return aside;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var beside = Path.Combine(Path.GetDirectoryName(oldPath)!, $".flower-replaced-{Guid.NewGuid():N}");
            logger.LogWarning(ex, "Could not make a folder to keep the old file of {Path} in; it is kept at {Beside}",
                LogPath.Short(oldPath), LogPath.Short(beside));
            return beside;
        }
    }

    private string AsidePathFor(string oldPath)
    {
        var root = RootOf(oldPath) ?? Path.GetDirectoryName(oldPath)!;
        var wanted = Path.Combine(root, AsideFolder, Path.GetRelativePath(root, oldPath));
        var folder = Path.GetDirectoryName(wanted)!;
        var stem = Path.GetFileNameWithoutExtension(wanted);
        var extension = Path.GetExtension(wanted);
        var candidate = wanted;
        for (var n = 2; File.Exists(candidate); n++)
            candidate = Path.Combine(folder, $"{stem} {n}{extension}");
        return candidate;
    }

    private string? RootOf(string path) => PathRules.For(libraryRoots()).RootOf(path);

    private static string Clock(TimeSpan length) =>
        length.TotalHours >= 1 ? length.ToString(@"h\:mm\:ss") : length.ToString(@"m\:ss");

    private void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not delete {Path}", LogPath.Short(path));
        }
    }

    private static ReplacementResult Refuse(ReplacementRefusal refusal, string error) => new(refusal, error);

    // Links target's file to holding (copies it, where links are not to be
    // had), then renames incoming over target in one step. File.Replace does
    // just that on Unix, but on Windows it is ReplaceFileW, which moves the
    // old file away before the new one arrives, leaving the path empty.
    private static void SwapIn(string incoming, string target, string holding)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.Replace(incoming, target, holding, ignoreMetadataErrors: true);
            return;
        }

        try
        {
            if (!CreateHardLink(holding, target, IntPtr.Zero))
                File.Copy(target, holding);
            File.Move(incoming, target, overwrite: true);
        }
        catch
        {
            // Nothing half-made at holding for PutBack to take for the song.
            try
            {
                File.Delete(holding);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            throw;
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string newLink, string existing, IntPtr securityAttributes);
}
