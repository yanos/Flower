using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging;

using Flower.Logging;
using Flower.Models;
using Flower.Persistence;

namespace Flower.Services;

// A file chosen to replace a song's, as it was read here. Plays is how much of
// it decodes, or null on a device that cannot say.
public sealed record ReplacementFile(string Path, string Name, Track Tags, AudioQuality Quality, TimeSpan? Plays)
{
    public bool LooksCutShort => Plays is { } plays && plays < Tags.Duration - TimeSpan.FromSeconds(2);
}

// "Replace File…": a better file for a song, or for each song of an album,
// chosen by hand. Whose song it is decides where that happens, as it does for
// Remove from Library (LibraryRemovalService): one the paired server serves is
// replaced there, by an administrator, whether or not this device has a file
// of it; one that is only this device's is replaced here.
public class SongReplacementService(
    Library library,
    AppSettings appSettings,
    PeerTrackResolver resolver,
    LibraryMirrorService mirror,
    IAudioProbe probe,
    LibraryRemovalService removal,
    ILogger<SongReplacementService> logger,
    ILogger<Flower.Importer.Importer> importLogger)
{
    private readonly Flower.Importer.Importer _importer = new(importLogger);

    public bool IsOnPairedServer(Track track) => SyncRolePolicy.IsServersSong(track, appSettings.PairedServerFingerprint);

    public bool CanReplace(Track track) =>
        IsOnPairedServer(track) ? resolver.Resolve(track) is { WeAreAdmin: true } : track.Path != null;

    public IReadOnlyList<Track> Replaceable(IEnumerable<Track> tracks) => tracks.Where(CanReplace).ToList();

    // Null for a file that is not a song.
    public virtual Task<ReplacementFile?> ReadAsync(string path, string name) => Task.Run(() =>
        !Flower.Importer.Importer.IsImportable(name) || _importer.ReadAs(path, name) is not { } tags
            ? null
            : new ReplacementFile(path, name, tags, AudioQuality.Of(tags, Path.GetExtension(name)), probe.Decode(path)?.Length));

    // Null once the song has its new file, otherwise the sentence to show. The
    // chosen file itself is left where it is.
    public virtual async Task<string?> ReplaceAsync(
        Track track, ReplacementFile file, bool keepTags, Action<double>? progress = null, CancellationToken ct = default)
    {
        var current = library.Tracks.FirstOrDefault(t => t.Id == track.Id) ?? track;
        try
        {
            if (IsOnPairedServer(current))
            {
                if (resolver.Resolve(current) is not { WeAreAdmin: true } device)
                    return "Your server isn't reachable right now.";

                await mirror.ReplaceOnServerAsync(device, current, file.Path, keepTags, progress, ct);
                return null;
            }

            return await Task.Run(() => ReplaceHere(current, file, keepTags), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not replace the file of {TrackId}", current.Id.ToKey());
            return Sentence(ex);
        }
    }

    private static string Sentence(Exception ex) => ex switch
    {
        ServerAdminException { IsAuthFailure: true } => "Your server refused: only an administrator can change its files.",
        ServerAdminException admin => admin.Message,
        HttpRequestException or TaskCanceledException => "Your server isn't reachable right now.",
        UnauthorizedAccessException => "Flower can't write to this album's folder.",
        _ => "That file couldn't be read.",
    };

    // A chosen file as one more song of the album these are: beside them,
    // wherever they are. Null once it is in the library, as for ReplaceAsync.
    // matchAlbum gives it their album tags, without which a file that calls
    // the album something else is an album of its own.
    public virtual async Task<string?> AddAsync(
        IReadOnlyList<Track> album, ReplacementFile file, bool matchAlbum, Action<double>? progress = null, CancellationToken ct = default)
    {
        var songs = album.Select(a => library.Tracks.FirstOrDefault(t => t.Id == a.Id) ?? a).ToList();
        var work = Directory.CreateTempSubdirectory("flower-add").FullName;
        try
        {
            var copy = Path.Combine(work, "song" + Path.GetExtension(file.Name).ToLowerInvariant());
            await Task.Run(() =>
            {
                File.Copy(file.Path, copy);
                if (matchAlbum)
                    MatchAlbum(songs, copy);
            }, ct);

            if (songs.FirstOrDefault(t => IsOnPairedServer(t) && t.OriginRelativePath != null) is { } servers)
            {
                if (resolver.Resolve(servers) is not { WeAreAdmin: true } device)
                    return "Your server isn't reachable right now.";

                var at = servers.OriginRelativePath!.LastIndexOf('/');
                await mirror.AddToServerAsync(device, servers.OriginRelativePath[..(at + 1)] + file.Name, copy, progress, ct);
                return null;
            }

            return await Task.Run(() => AddHere(songs, file.Name, copy), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not add a chosen file to an album");
            return Sentence(ex);
        }
        finally
        {
            TryDelete(() => Directory.Delete(work, recursive: true), work);
        }
    }

    private string? AddHere(IReadOnlyList<Track> songs, string name, string copy)
    {
        if (songs.FirstOrDefault(t => t.Path != null)?.Path is not { } beside)
            return "That album has no folder here.";

        var target = Path.Combine(Path.GetDirectoryName(beside)!, name);
        if (File.Exists(target) && !library.IsExcludedPath(target))
            return $"There is already a file called {name} in the album's folder.";

        // Under a name nothing scans until all of it is there.
        var arriving = TagFileSave.TemporaryPathBeside(target);
        try
        {
            File.Copy(copy, arriving);
            // Removed from the library and only waiting to be cleaned up.
            if (File.Exists(target))
                LibraryRemoval.TrashOrDelete(target);
            File.Move(arriving, target);
        }
        finally
        {
            TryDelete(() => File.Delete(arriving), arriving);
        }

        if (_importer.ImportFile(target) is not { } track)
        {
            TryDelete(() => File.Delete(target), target);
            return "That file couldn't be read.";
        }

        mirror.NoteWhole(target);
        library.RestoreExcludedPaths([target]);
        var added = library.AddScannedTrack(track);
        AlbumArtLoader.Invalidate(added);
        return null;
    }

    // File to file where one of the songs has a file here, since a Track shows
    // several album artists as one name.
    private static void MatchAlbum(IReadOnlyList<Track> songs, string copy)
    {
        if (songs.FirstOrDefault(t => File.Exists(t.Path))?.Path is { } path)
        {
            using var from = TagLib.File.Create(path);
            TagFileSave.Edit(copy, file => TagCarry.CopyAlbum(from, file));
        }
        else
        {
            TrackTags.WriteToFile(copy, TrackTags.Of(songs[0]),
                TrackTagFieldSet.Album | TrackTagFieldSet.AlbumArtists | TrackTagFieldSet.AlbumSort | TrackTagFieldSet.IsCompilation);
        }
    }

    // A song the new album has not got. Its file goes the way a replaced one's
    // does: kept under Removed Songs where there is one to put it back from.
    public virtual async Task<string?> RemoveAsync(Track track) =>
        (await removal.RemoveAsync([track], deleteFiles: !IsOnPairedServer(track) && !KeepsOldFilesHere)).Error;

    private string? ReplaceHere(Track track, ReplacementFile file, bool keepTags)
    {
        if (track.Path is not { } path)
            return "That song has no file here.";

        // The replacement moves its file, and this one is the person's own.
        var copy = TagFileSave.TemporaryPathBeside(path);
        try
        {
            File.Copy(file.Path, copy);
            var result = Replacer().Replace(
                track, copy, Path.GetExtension(file.Name),
                // A phone has nowhere to put an old file back from.
                new ReplacementOptions(Confirmed: true, KeepTags: keepTags, KeepOld: KeepsOldFilesHere));
            if (!result.Succeeded)
                return result.Error;

            mirror.NoteWhole(result.Track!.Path!);
            AlbumArtLoader.Invalidate(result.Track!);
            return null;
        }
        finally
        {
            TryDelete(() => File.Delete(copy), copy);
        }
    }

    private void TryDelete(Action delete, string path)
    {
        try
        {
            delete();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not delete {Path}", LogPath.Short(path));
        }
    }

    // Which of these are files set aside by a replacement here, put back.
    public (int Restored, string? Error) Restore(IReadOnlyList<string> paths)
    {
        var replacer = Replacer();
        var restored = 0;
        string? error = null;
        foreach (var path in paths.Where(p => library.FindReplacedFile(p) != null))
        {
            var result = replacer.Restore(path);
            if (!result.Succeeded)
            {
                error = result.Error;
                continue;
            }

            restored++;
            if (result.Track is { } track)
            {
                mirror.NoteWhole(track.Path!);
                AlbumArtLoader.Invalidate(track);
            }
        }

        return (restored, error);
    }

    private SongFileReplacer Replacer() =>
        new(library, _importer, probe, () => DeviceLibraryFolders.ScanPaths(appSettings), logger);

    // Where Removed Songs is, to put one back from or delete it.
    public static bool KeepsOldFilesHere => FileTrash.IsSupported;
}
