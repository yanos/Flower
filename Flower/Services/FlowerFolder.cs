using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging;

using Flower.Logging;
using Flower.Models;
using Flower.Persistence;

namespace Flower.Services;

// Flower's own folder on this device: where a download lands, and - on a device
// paired to a server - where a song dropped on the window is copied. ~/Music/Flower
// on a desktop; on the phones, the app-private folders downloads already went to.
// See docs/SYNC-PLAN.md, "A paired device has two sources of files, and no
// folders".
//
// Flower adds to this folder, moves files within it and deletes downloads from
// it, so on a desktop it has to be Flower's and nobody else's. A marker file says
// so (MarkerName), written when Flower creates the folder or finds it empty. A
// folder by that name that already holds something and has no marker is
// somebody else's: it is not written to until whoever is at the keyboard has
// said whether Flower may take it over (AskToTakeOver), and a no puts Flower's
// folder beside it under another name, remembered in AppSettings.FlowerFolderPath.
// The phones' folders are inside the app's own container, where nothing else
// can have put anything, and are never asked about.
public sealed class FlowerFolder(AppSettings settings, Func<Task> saveSettings, ILogger<FlowerFolder> logger)
{
    public const string MarkerName = ".flower";

    // Test-only, checked first: SpecialFolder.MyMusic resolves through native
    // APIs that ignore a HOME override on macOS, so without this a test of a
    // download would write into the real developer's ~/Music. Marked like
    // any desktop folder, so the takeover rules are testable through it.
    // A test running beside others sets OverrideForThisFlow, which wins.
    public static string? Override
    {
        get => _override.Value;
        set => _override.Process = value;
    }

    public static string? OverrideForThisFlow
    {
        get => _override.ForThisFlow;
        set => _override.ForThisFlow = value;
    }

    private static readonly FlowOverride<string> _override = new();

    // Asks whether a folder that is somebody else's may become Flower's, and
    // says yes or no. Set by a head that can ask (the desktop's main window);
    // with nothing to ask, the folder is left alone.
    public Func<string, Task<bool>>? AskToTakeOver { get; set; }

    private readonly SemaphoreSlim _claiming = new(1, 1);

    // A phone's folder, inside the app's own container.
    public static bool IsAppPrivate => Override == null && (OperatingSystem.IsIOS() || OperatingSystem.IsAndroid());

    // Where the folder is, whether or not it exists yet, or is Flower's. One
    // chosen by a no to the takeover question first: only a desktop ever has
    // one, and Override stands in for the default, not for that answer.
    public static string PathFor(AppSettings settings)
    {
        if (settings.FlowerFolderPath is { Length: > 0 } chosen)
            return chosen;
        if (Override != null)
            return Override;
        if (OperatingSystem.IsIOS())
            return Environment.GetFolderPath(Environment.SpecialFolder.Personal);
        // App-private storage, where MediaStore - a read-only index Flower
        // cannot insert into - does not look.
        if (OperatingSystem.IsAndroid() && PlatformDataDirectory.Current is { } androidRoot)
            return Path.Combine(androidRoot, "Downloads");

        return DefaultDesktopPath;
    }

    private static string DefaultDesktopPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "Flower");

    // The folder, when it is Flower's already - without creating it or asking
    // anything. What a scan walks: a folder Flower has not claimed has nothing
    // of Flower's in it.
    public static string? UsablePath(AppSettings settings)
    {
        var path = PathFor(settings);
        if (IsAppPrivate)
            return Directory.Exists(path) ? path : null;
        return StateOf(path) == FolderState.Flowers ? path : null;
    }

    internal enum FolderState { Flowers, Free, SomebodyElses }

    // Free is absent, or there and empty - .DS_Store and its kind aside,
    // which Finder leaves in any folder it has shown.
    internal static FolderState StateOf(string path)
    {
        try
        {
            if (File.Exists(Path.Combine(path, MarkerName)))
                return FolderState.Flowers;
            if (!Directory.Exists(path))
                return FolderState.Free;
            return Directory.EnumerateFileSystemEntries(path).Any(e => !IsHouseKeeping(e))
                ? FolderState.SomebodyElses
                : FolderState.Free;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return FolderState.SomebodyElses;
        }
    }

    private static bool IsHouseKeeping(string entry) =>
        Path.GetFileName(entry) is ".DS_Store" or ".localized" or "desktop.ini" or "Thumbs.db";

    // The folder, made Flower's if it is not yet: created and marked when it is
    // free, and asked about when it is somebody else's. Null when it cannot be
    // had - the question has nobody to ask, or the folder cannot be written.
    public async Task<string?> ClaimAsync()
    {
        await _claiming.WaitAsync();
        try
        {
            var path = PathFor(settings);
            if (IsAppPrivate)
            {
                Directory.CreateDirectory(path);
                return path;
            }

            switch (StateOf(path))
            {
                case FolderState.Flowers:
                    return path;
                case FolderState.Free:
                    return Mark(path);
            }

            if (AskToTakeOver is not { } ask)
            {
                logger.LogWarning("{Folder} already holds files Flower did not put there; leaving it alone until asked", path);
                return null;
            }

            if (await ask(path))
            {
                logger.LogInformation("Taking over {Folder} as Flower's folder, as asked", path);
                return Mark(path);
            }

            var elsewhere = FreeSibling(path);
            if (Mark(elsewhere) is not { } marked)
                return null;

            settings.FlowerFolderPath = marked;
            await saveSettings();
            logger.LogInformation("{Folder} is somebody else's; Flower's folder is {Elsewhere} instead", path, marked);
            return marked;
        }
        finally
        {
            _claiming.Release();
        }
    }

    // "Flower 2", "Flower 3"... beside it - the first that nothing is using,
    // or that is already Flower's from an earlier answer.
    private static string FreeSibling(string path)
    {
        var parent = Path.GetDirectoryName(path)!;
        var name = Path.GetFileName(path);
        for (var n = 2; ; n++)
        {
            var candidate = Path.Combine(parent, $"{name} {n}");
            if (StateOf(candidate) != FolderState.SomebodyElses)
                return candidate;
        }
    }

    private string? Mark(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            var marker = Path.Combine(path, MarkerName);
            File.WriteAllText(marker,
                "This folder is Flower's: it keeps the songs Flower downloads, and the songs added to it, here.\n");
            // A leading dot hides it everywhere else.
            if (OperatingSystem.IsWindows())
                File.SetAttributes(marker, FileAttributes.Hidden);
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not make {Folder} Flower's folder", path);
            return null;
        }
    }

    // ── Local and the servers' folders ───────────────────────────────────────
    //
    //   <Flower's folder>/Local/            a device's own songs, a library folder
    //   <Flower's folder>/Servers/<name>/   one server's downloads and imports
    //
    // A server's folder is named after the server when this device first pairs
    // with it, and never renamed. What says which server it is: the fingerprint
    // in its own marker, and AppSettings.ServerFolders. Flower never moves a
    // song from one of these folders to another. See docs/SYNC-PLAN.md,
    // "Flower's folder: Local and one folder per server".

    public const string LocalName = "Local";
    public const string ServersName = "Servers";
    private const string ServerLine = "server: ";

    // Where Local is, whether or not it exists yet.
    public static string LocalPathFor(AppSettings settings) => Path.Combine(PathFor(settings), LocalName);

    // Where a server's folder is, by the record kept of it; null for a server
    // this device has never had a folder for.
    public static string? ServerFolderPathFor(AppSettings settings, string? fingerprint) =>
        RecordFor(settings, fingerprint) is { } record ? Path.Combine(PathFor(settings), ServersName, record.Name) : null;

    // The paired server's folder, when it is there and marked as that
    // server's - without creating anything. What a scan walks.
    public static string? UsableServerFolder(AppSettings settings) =>
        ServerFolderPathFor(settings, settings.PairedServerFingerprint) is { } path
        && FingerprintIn(path) == settings.PairedServerFingerprint
            ? path
            : null;

    // The folders of servers this device is not paired with now, that are
    // still there: what it kept from them.
    public static IEnumerable<(ServerFolderRecord Record, string Path)> OtherServersFolders(AppSettings settings) =>
        settings.ServerFolders
            .Where(r => r.Fingerprint != settings.PairedServerFingerprint)
            .Select(r => (Record: r, Path: Path.Combine(PathFor(settings), ServersName, r.Name)))
            .Where(f => FingerprintIn(f.Path) == f.Record.Fingerprint);

    private static ServerFolderRecord? RecordFor(AppSettings settings, string? fingerprint) =>
        string.IsNullOrEmpty(fingerprint) ? null : settings.ServerFolders.FirstOrDefault(r => r.Fingerprint == fingerprint);

    // The server a folder's marker names, or null for a folder that is not a
    // server's (or not there).
    internal static string? FingerprintIn(string folder)
    {
        try
        {
            var marker = Path.Combine(folder, MarkerName);
            if (!File.Exists(marker))
                return null;
            return File.ReadLines(marker)
                .FirstOrDefault(line => line.StartsWith(ServerLine, StringComparison.Ordinal))?[ServerLine.Length..].Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // A server's folder - the paired server's unless another is named - made
    // if it is not there yet: found again by its marker when the record of it
    // was lost, or created under the server's name, numbered when another
    // server already has that name. Null with no server, or when Flower's
    // folder cannot be had.
    public async Task<string?> ClaimServerFolderAsync(string? fingerprint = null, string? alias = null)
    {
        if (fingerprint is not { Length: > 0 })
        {
            fingerprint = settings.PairedServerFingerprint;
            alias = settings.PairedServerAlias;
        }
        if (fingerprint is not { Length: > 0 })
            return null;
        if (await ClaimAsync() is not { } root)
            return null;

        await _claiming.WaitAsync();
        try
        {
            var servers = Path.Combine(root, ServersName);
            if (RecordFor(settings, fingerprint) is { } record)
            {
                var recorded = Path.Combine(servers, record.Name);
                if (FingerprintIn(recorded) == fingerprint)
                    return recorded;
                if (StateOf(recorded) == FolderState.Free)
                    return MarkServer(recorded, fingerprint);
                settings.ServerFolders.Remove(record);
            }

            var path = FindServerFolder(servers, fingerprint) ?? FreeServerName(servers, alias);
            if (FingerprintIn(path) != fingerprint && MarkServer(path, fingerprint) == null)
                return null;

            settings.ServerFolders.Add(new ServerFolderRecord { Fingerprint = fingerprint, Name = Path.GetFileName(path) });
            await saveSettings();
            logger.LogInformation("{Folder} is where this device keeps {Server}'s songs", path, alias);
            return path;
        }
        finally
        {
            _claiming.Release();
        }
    }

    private static string? FindServerFolder(string servers, string fingerprint)
    {
        try
        {
            return Directory.Exists(servers)
                ? Directory.EnumerateDirectories(servers).FirstOrDefault(d => FingerprintIn(d) == fingerprint)
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // The server's name as a folder name, numbered past any folder already
    // there: another server's, or anything else.
    private static string FreeServerName(string servers, string? alias)
    {
        var name = SongPathFormat.Segment(alias, "Server");
        var candidate = Path.Combine(servers, name);
        for (var n = 2; StateOf(candidate) != FolderState.Free; n++)
            candidate = Path.Combine(servers, $"{name} {n}");
        return candidate;
    }

    private string? MarkServer(string path, string fingerprint)
    {
        try
        {
            Directory.CreateDirectory(path);
            var marker = Path.Combine(path, MarkerName);
            File.WriteAllText(marker,
                "This folder is Flower's: it keeps the songs of one server, downloaded or added on this device.\n"
                + ServerLine + fingerprint + "\n");
            if (OperatingSystem.IsWindows())
                File.SetAttributes(marker, FileAttributes.Hidden);
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not make {Folder} a server's folder", path);
            return null;
        }
    }

    // Local, made Flower's along with Flower's folder: where an unpaired
    // device copies songs it is given. Null when Flower's folder cannot be
    // had. A Flower's folder that moved beside somebody else's moves Local
    // with it, in the library folders too.
    public async Task<string?> ClaimLocalAsync()
    {
        var was = LocalPathFor(settings);
        if (await ClaimAsync() is not { } root)
            return null;

        var local = Path.Combine(root, LocalName);
        try
        {
            Directory.CreateDirectory(local);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not make {Folder}", local);
            return null;
        }

        var listed = settings.LibraryPaths.FindIndex(p => PathRules.For([p, was]).RootComparer.Equals(p, was));
        if (listed >= 0 && settings.LibraryPaths[listed] != local)
        {
            settings.LibraryPaths[listed] = local;
            await saveSettings();
        }
        return local;
    }

    // Once, after this layout arrived: the songs at the top of Flower's
    // folder, from when it held one server's songs loose, moved into the
    // paired server's folder at the same relative paths. Only files the
    // library knows - on a phone only downloads, since iOS's Documents folder
    // also holds the person's own files - and nothing already in Local or
    // Servers. Run before the startup scan; one cut short is finished by the
    // next launch, which finds what is left.
    public async Task MoveIntoServerFolderAsync(Library library)
    {
        if (string.IsNullOrEmpty(settings.PairedServerFingerprint) || UsablePath(settings) is not { } root)
            return;
        if (!LooseSongs(library, root).Any())
            return;
        if (await ClaimServerFolderAsync() is not { } folder)
            return;

        var moved = MoveLooseSongs(library, root, folder, logger);
        if (moved > 0)
            logger.LogInformation("Moved {Count} song(s) from the top of {Root} into {Folder}", moved, root, folder);
    }

    private static IEnumerable<Track> LooseSongs(Library library, string root) =>
        library.Tracks.Where(t => t.Path is { } path
                                  && (t.IsLocallyDownloaded || !IsAppPrivate)
                                  && LibraryFolderWatcher.IsUnder(root, path)
                                  && !LibraryFolderWatcher.IsUnder(Path.Combine(root, ServersName), path)
                                  && !LibraryFolderWatcher.IsUnder(Path.Combine(root, LocalName), path));

    // A file already where one is going is not overwritten: the same bytes
    // are the same song, which then keeps that file; other bytes take a
    // numbered name. A file the library knows as another song stays put.
    internal static int MoveLooseSongs(Library library, string root, string folder, ILogger logger)
    {
        var moved = 0;
        foreach (var track in LooseSongs(library, root).ToList())
        {
            var path = track.Path!;
            try
            {
                if (!File.Exists(path))
                    continue;

                var target = Path.Combine(folder, Path.GetRelativePath(root, path));
                var directory = Path.GetDirectoryName(target)!;
                var name = Path.GetFileNameWithoutExtension(target);
                var extension = Path.GetExtension(target);
                var same = false;
                for (var n = 2; File.Exists(target); n++)
                {
                    if (LibraryDrop.SameBytes(target, path))
                    {
                        same = true;
                        break;
                    }
                    target = Path.Combine(directory, $"{name} {n}{extension}");
                }

                if (same && library.Tracks.Any(t => t.Id != track.Id && t.Path == target))
                    continue;

                Directory.CreateDirectory(directory);
                if (same)
                    File.Delete(path);
                else
                    File.Move(path, target);
                library.MoveTrack(track, target);
                LibraryFolders.RemoveEmptyFolders(Path.GetDirectoryName(path), root);
                moved++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Could not move {Path} into its server's folder", LogPath.Short(path));
            }
        }

        return moved;
    }

    // Downloads that went straight into ~/Music, from before this folder
    // existed, moved into it at the same relative paths. Once: afterwards there
    // are none left outside it. Only files the library knows as downloads, so
    // nothing else in ~/Music - Music.app's library above all - is touched.
    // Desktop only; the phones' downloads were always where they still are.
    public async Task MoveOldDownloadsAsync(Library library)
    {
        if (IsAppPrivate || Override != null)
            return;

        var music = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);
        if (string.IsNullOrEmpty(music) || !HasDownloadsOutside(library, music, PathFor(settings)))
            return;

        if (await ClaimAsync() is not { } folder)
            return;

        var moved = MoveDownloads(library, music, folder, logger);
        if (moved > 0)
            logger.LogInformation("Moved {Count} downloaded song(s) from {Music} into {Folder}", moved, music, folder);
    }

    private static IEnumerable<Track> DownloadsOutside(Library library, string from, string folder) =>
        library.Tracks.Where(t => t is { IsLocallyDownloaded: true, Path: { } path }
                                  && LibraryFolderWatcher.IsUnder(from, path)
                                  && !LibraryFolderWatcher.IsUnder(folder, path));

    private static bool HasDownloadsOutside(Library library, string from, string folder) =>
        DownloadsOutside(library, from, folder).Any();

    // Each file to the same place below folder that it had below from. A name
    // already taken there is left where it is: whatever holds it is not this
    // download, and is not overwritten.
    internal static int MoveDownloads(Library library, string from, string folder, ILogger logger)
    {
        var moved = 0;
        foreach (var track in DownloadsOutside(library, from, folder).ToList())
        {
            var path = track.Path!;
            var target = Path.Combine(folder, Path.GetRelativePath(from, path));
            try
            {
                if (!File.Exists(path) || File.Exists(target))
                    continue;

                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Move(path, target);
                library.MoveTrack(track, target);
                LibraryFolders.RemoveEmptyFolders(Path.GetDirectoryName(path), from);
                moved++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Could not move downloaded {Path} into Flower's folder", LogPath.Short(path));
            }
        }

        return moved;
    }
}
