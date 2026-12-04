using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Flower.Models;
using Flower.Persistence;

namespace Flower.Services;

// The folders this device's scan walks - every caller that used to scan, watch
// or name a file by AppSettings.LibraryPaths asks here instead.
//
// A device of its own scans its library folders and nothing else. A device
// paired to a server picks no folders (SettingsViewModel.CanManageLibrary), and
// its files come from two places instead, neither of them a folder anyone
// chose: Flower's own folder (FlowerFolder), which holds its downloads and the
// songs dropped on it, and - an administrator's Mac, when asked to - the music
// in its Music.app library. Folders it had before pairing are still scanned as
// they were. See docs/SYNC-PLAN.md, "A paired device has two sources of files,
// and no folders".
public static class DeviceLibraryFolders
{
    // Test-only: Music.app's media folder, in place of the one its
    // preferences name.
    public static string? MusicAppMediaFolderOverride
    {
        get => _mediaFolderOverride.Value;
        set => _mediaFolderOverride.Process = value;
    }

    public static string? MusicAppMediaFolderOverrideForThisFlow
    {
        get => _mediaFolderOverride.ForThisFlow;
        set => _mediaFolderOverride.ForThisFlow = value;
    }

    private static readonly FlowOverride<string> _mediaFolderOverride = new();

    public static List<string> ScanPaths(AppSettings settings)
    {
        var paths = new List<string>(settings.LibraryPaths);
        if (!IsPaired(settings))
            return paths;

        if (PairedServersFolder(settings) is { } server && !IsCovered(paths, server))
            paths.Add(server);
        if (MusicAppSource(settings) is { } musicApp)
            paths.Add(musicApp);
        return paths;
    }

    // Where the paired server's songs are kept on this device: its folder
    // under Flower's folder's Servers/. On a phone, Flower's folder as a
    // whole, which is the app's own and holds the servers' folders: iOS scans
    // its Documents folder whole, and Android's downloads are carried forward
    // rather than scanned.
    public static string? PairedServersFolder(AppSettings settings) =>
        FlowerFolder.IsAppPrivate ? FlowerFolder.UsablePath(settings) : FlowerFolder.UsableServerFolder(settings);

    // Local, when it is one of this device's library folders.
    public static string? ListedLocal(AppSettings settings)
    {
        var local = FlowerFolder.LocalPathFor(settings);
        return settings.LibraryPaths.Any(p => PathRules.For([p, local]).RootComparer.Equals(p, local)) ? local : null;
    }

    // The folders a scan walks that only ever add songs: a file gone from one
    // of them is dropped from this device and is never news for the server.
    //
    //   - Music.app's, because Music.app deletes local files of its own accord
    //     - Optimize Storage, Remove Download on a song in iCloud - and a file
    //     gone from its folder says nothing about whether the owner still wants
    //     the song. Ingest's guard against a false deletion (the folder must
    //     still be there and not empty) does not help: the folder is there and
    //     full.
    //   - The server's folder and Local, because what they hold is the
    //     server's songs, lent: downloads, and songs added here once the server
    //     has them (LibraryMirrorService.LendImports). One still waiting to go
    //     up is not on the server either, so has nothing to report.
    //
    // Taking a song off the server is something done in Flower, never inferred
    // from a file.
    public static List<string> AddOnlyRoots(AppSettings settings)
    {
        var roots = LendingRoots(settings);
        if (IsPaired(settings) && MusicAppSource(settings) is { } musicApp)
            roots.Add(musicApp);
        return roots;
    }

    // Where a song this device added is lent to the server once it has it:
    // the server's folder, Local, and another server's folder whose songs
    // were let go to this one. See LibraryMirrorService.LendImports.
    public static List<string> LendingRoots(AppSettings settings)
    {
        var roots = new List<string>();
        if (!IsPaired(settings))
            return roots;

        if (PairedServersFolder(settings) is { } server)
            roots.Add(server);
        if (ListedLocal(settings) is { } local)
            roots.Add(local);
        roots.AddRange(FlowerFolder.OtherServersFolders(settings)
            .Where(f => f.Record.SendTo.GetValueOrDefault(settings.PairedServerFingerprint!))
            .Select(f => f.Path));
        return roots;
    }

    // Other servers' folders whose songs are not to go up to the server this
    // device is paired with: not asked about yet, or asked and refused. One
    // server's songs are never copied onto another without a yes.
    public static List<(ServerFolderRecord Record, string Path)> HeldBackServerFolders(AppSettings settings) =>
        IsPaired(settings)
            ? FlowerFolder.OtherServersFolders(settings)
                .Where(f => !f.Record.SendTo.GetValueOrDefault(settings.PairedServerFingerprint!))
                .ToList()
            : [];

    // What unpairing does to the library and its folders: the pairing is
    // cleared first, so a sync still under way cannot merge that server's
    // catalog back in; its placeholders go (Library.RemoveTracksFromOrigin);
    // its folder stays, as a library folder, so the songs downloaded from it
    // stay in the library and play from their files; and every lent song in
    // a folder still scanned - that one, Local, iOS's Documents - is this
    // device's own again, since nothing stands behind it now. A phone's folder
    // needs adding to nothing: iOS scans its Documents folder whole, and
    // Android's downloads are carried forward rather than scanned. Returns the
    // fingerprint that was paired. See docs/SYNC-PLAN.md, "Unpairing keeps
    // the server's folder".
    public static string? ForgetPairedServer(AppSettings settings, Library? library)
    {
        var origin = settings.PairedServerFingerprint;
        var serverFolder = FlowerFolder.IsAppPrivate ? null : FlowerFolder.UsableServerFolder(settings);
        settings.PairedServerFingerprint = null;
        if (serverFolder != null && !IsCovered(settings.LibraryPaths, serverFolder))
            settings.LibraryPaths.Add(serverFolder);

        if (origin != null && library != null)
        {
            library.RemoveTracksFromOrigin(origin);
            library.OwnFiles(Importer.Importer.ScanRoots(ScanPaths(settings)));
        }
        return origin;
    }

    // The music in this Mac's Music.app library, when this device takes it in
    // (AppSettings.AddSongsFromMusicApp, SyncRolePolicy.MayAddSongsFromMusicApp).
    //
    // <media folder>/Music, not the media folder itself, which also holds
    // "Automatically Add to Music.localized" - whose files Music.app moves on
    // as it takes them in, so sending them would send every song twice - and
    // Podcasts, Movies, TV Shows and whatever else Music.app keeps beside the
    // music. Protected .m4p files are outside the importer's extensions anyway.
    //
    // Not when a library folder from before pairing already covers it: that
    // folder is scanned anyway, and one file under two roots has two relative
    // paths.
    public static string? MusicAppSource(AppSettings settings)
    {
        if (!settings.AddSongsFromMusicApp || !SyncRolePolicy.MayAddSongsFromMusicApp(settings))
            return null;
        if ((MusicAppMediaFolderOverride ?? Importer.Importer.TryResolveAppleMusicFolder()) is not { } media)
            return null;

        var music = Path.Combine(media, "Music");
        if (!Directory.Exists(music) || IsCovered(settings.LibraryPaths, music))
            return null;
        return music;
    }

    // Under one of these, or one of them.
    public static bool IsUnderAny(IEnumerable<string> roots, string path) =>
        roots.Any(root => LibraryFolderWatcher.IsUnder(root, path));

    private static bool IsCovered(IEnumerable<string> paths, string folder) =>
        paths.Any(p => !string.IsNullOrWhiteSpace(p) && LibraryFolderWatcher.IsUnder(p, folder));

    private static bool IsPaired(AppSettings settings) =>
        !string.IsNullOrEmpty(settings.PairedServerFingerprint) && !OperatingSystem.IsBrowser();
}
