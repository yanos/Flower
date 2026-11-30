using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging.Abstractions;

using Flower.Importer;
using Flower.Models;
using Flower.Persistence;
using Flower.Services;
using Flower.Tests.TestSupport;

namespace Flower.Tests.Sync.Scenarios;

// An owner's device and its server keeping the same files: songs added on the
// device go up, songs deleted from it are removed there, and Date Added is the
// oldest either of them knows. Played end to end, the way SyncScenarioTests
// plays the metadata half - a real client Library scanning a real folder of
// real tagged files, syncing through LibrarySyncService and
// LibraryMirrorService against a SimulatedFlowerServer that takes the files in
// with the server's own LibraryIngest.
//
// Each device here has a music folder on disk, and "a scan" is the real
// Importer over it, because the thing under test is what a scan finding or not
// finding a file comes to mean two machines away.
public class LibraryMirrorScenarioTests : PinnedDataDirectory
{
    private static readonly DateTimeOffset Years = new(2016, 5, 1, 0, 0, 0, TimeSpan.Zero);

    private sealed class Device : IDisposable
    {
        private readonly string _dataDirectory = Directory.CreateTempSubdirectory("flower-mirror-device").FullName;
        private readonly Importer.Importer _importer = new(NullLogger<Importer.Importer>.Instance);

        public string MusicFolder { get; }
        public DeviceSigningKey Key { get; } = TestSigningKey.Create();
        public AppSettings Settings { get; }
        public Library Library { get; } = new([]);
        public LibrarySyncService LibrarySync { get; }

        // One for the life of the device, like the app's: what it has been
        // refused is remembered between syncs.
        private LibraryMirrorService? _mirror;

        // Flower's own folder, and a Music.app media folder - for a device
        // that, paired, picks no library folders (DeviceLibraryFolders).
        public string FlowerFolderPath { get; }
        public string MediaFolder { get; }

        // pairedSources is a device with no library folders: what it holds
        // comes from Flower's folder and, when switched on, Music.app's.
        public Device(bool pairedSources = false)
        {
            MusicFolder = Path.Combine(_dataDirectory, "Music");
            Directory.CreateDirectory(MusicFolder);
            FlowerFolderPath = Path.Combine(_dataDirectory, "Flower");
            MediaFolder = Path.Combine(_dataDirectory, "Media.localized");
            Directory.CreateDirectory(Path.Combine(MediaFolder, "Music"));
            Settings = new AppSettings { LibraryPaths = pairedSources ? [] : [MusicFolder] };
            LibrarySync = new LibrarySyncService(
                Library, Identity, Key, Settings,
                new ServerStarBaselineStore(NullLogger<ServerStarBaselineStore>.Instance),
                TestLogArchive.InTempDirectory(),
                NullLogger<LibrarySyncService>.Instance,
                NullLogger<RemoteLibraryImporter>.Instance,
            NullLogger<Flower.Importer.Importer>.Instance) { Probe = new FakeAudioProbe() };
        }

        private DeviceIdentity Identity => new() { Fingerprint = Key.Fingerprint, Alias = "Desktop" };

        public string PathOf(string relativePath) =>
            Path.Combine(MusicFolder, relativePath.Replace('/', Path.DirectorySeparatorChar));

        public void AddFile(string relativePath, string title, byte seed = 1) =>
            TaggedAudioFile.Create(MusicFolder, relativePath, title, seed: seed);

        public void MoveFile(string from, string to)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PathOf(to))!);
            File.Move(PathOf(from), PathOf(to));
        }

        // Rewrites the file's title the way Track Info does: into the file.
        public void Retitle(string relativePath, string title)
        {
            using var file = TagLib.File.Create(PathOf(relativePath));
            file.Tag.Title = title;
            file.Save();
        }

        // A title changed in Track Info, as either head's Save does it: into
        // the file if this device has one, onto the track, and announced.
        public void EditTitle(string title, string newTitle)
        {
            var track = Single(title);
            if (track.Path is { } path)
            {
                using var file = TagLib.File.Create(path);
                file.Tag.Title = newTitle;
                file.Save();
            }

            track.Title = newTitle;
            Library.NotifyTagsEdited([track], TrackTagFieldSet.Title);
        }

        // A cover changed in Track Info, as AlbumArtEditor does it for a song
        // with a file here: into the file, and announced.
        public void SetArt(string title, byte[] picture)
        {
            var track = Single(title);
            Assert.True(AlbumArtWriter.TryWrite(track.Path!, picture, "image/png"));
            Library.NotifyTrackChanged(track, TrackChange.Artwork);
        }

        // The same, saved in the album's folder instead (ArtworkPlacement).
        public void SetArtInFolder(string title, byte[] picture)
        {
            var results = AlbumArtWriter.Apply(
                Library, [Single(title)], new LocalAlbumArt(picture, "image/png"), ArtworkPlacement.Folder);
            Assert.All(results, r => Assert.True(r.Written));
            Library.NotifyTracksChanged([.. results.Select(r => r.Track)], TrackChange.Artwork);
        }

        public byte[]? ArtIn(string relativePath) => LocalAlbumArtReader.EmbeddedIn(PathOf(relativePath))?.Bytes;

        public string TitleInFile(string relativePath)
        {
            using var file = TagLib.File.Create(PathOf(relativePath));
            return file.Tag.Title;
        }

        public string MusicAppPathOf(string relativePath) =>
            Path.Combine(MediaFolder, "Music", relativePath.Replace('/', Path.DirectorySeparatorChar));

        public string FlowerPathOf(string relativePath) =>
            Path.Combine(FlowerFolderPath, relativePath.Replace('/', Path.DirectorySeparatorChar));

        // A song arriving in Music.app: under its media folder's Music.
        public void AddToMusicApp(string relativePath, string title, byte seed = 1) =>
            TaggedAudioFile.Create(Path.Combine(MediaFolder, "Music"), relativePath, title, seed: seed);

        // Paired to this server before its first scan, the way a device that
        // has been paired for a while scans: from its paired sources.
        public void PairWith(SimulatedFlowerServer server, bool addSongsFromMusicApp = false)
        {
            Settings.PairedServerFingerprint = server.Fingerprint;
            Settings.PairedServerGrantsAdmin = server.CallerIsAdmin;
            Settings.AddSongsFromMusicApp = addSongsFromMusicApp;
        }

        // Songs dropped on the window, as MainViewModel.AddDroppedSongsAsync
        // does it on a paired device: copied into Flower's folder, and read in.
        public async Task DropAsync(params string[] paths)
        {
            UseOwnFolders();
            var folder = await new FlowerFolder(Settings, () => Task.CompletedTask, NullLogger<FlowerFolder>.Instance).ClaimAsync();
            var result = await new LibraryDrop([folder!], NullLogger.Instance).PrepareAsync(paths);
            foreach (var file in result.Files)
                Library.AddScannedTrack(_importer.ImportFile(file)!);
        }

        // What the app does at launch and whenever its folders change.
        public void Scan()
        {
            UseOwnFolders();
            Library.UpdateTracks(_importer.Import(DeviceLibraryFolders.ScanPaths(Settings)));
        }

        // Both are per test, like PlatformDataDirectory.ForThisFlow, and each
        // device points them at its own before it does anything.
        private void UseOwnFolders()
        {
            FlowerFolder.OverrideForThisFlow = FlowerFolderPath;
            DeviceLibraryFolders.MusicAppMediaFolderOverrideForThisFlow = MediaFolder;
        }

        public Track Single(string title) => Library.Tracks.Single(t => t.Title == title);

        // What this device would tell its owner the server could not write.
        public UnwrittenChanges? Unwritten => _mirror?.Unwritten;

        public IReadOnlyList<string> CutShortTitles => _mirror?.CutShortTitles ?? [];

        // One sync, in the order PeerSyncCoordinator runs it: what has gone,
        // then the pull, then what the server lacks - and a second pull if
        // anything went up.
        //
        // away reaches the same server as a device not on its network would:
        // at an address it was told rather than one it found, and a public one.
        public async Task<LibraryUploadSummary> SyncAsync(SimulatedFlowerServer server, bool away = false)
        {
            PlatformDataDirectory.ForThisFlow = _dataDirectory;
            UseOwnFolders();
            Settings.PairedServerFingerprint = server.Fingerprint;
            _mirror ??= new LibraryMirrorService(
                Library, Settings, LibrarySync, new SignedDeviceCredentials(Identity, Key),
                NullLogger<LibraryMirrorService>.Instance);

            var device = !away
                ? server.Device
                : new DiscoveredDevice
                {
                    InstanceName = "server",
                    BaseUri = server.Device.BaseUri,
                    Fingerprint = server.Fingerprint,
                    WeAreAdmin = server.CallerIsAdmin,
                    Alias = "Server",
                    IsRemembered = true,
                    Ip = System.Net.IPAddress.Parse("203.0.113.7"),
                };

            await _mirror.ReportVanishedAsync(device);
            await PullAsync(device);
            await _mirror.PushTagEditsAsync(device);
            await _mirror.PushArtEditsAsync(device);
            var summary = await _mirror.UploadPendingAsync(device);
            if (summary.Uploaded > 0)
                await PullAsync(device);
            return summary;
        }

        public Task ReplaceAsync(SimulatedFlowerServer server, string title, string file, bool keepTags) =>
            _mirror!.ReplaceOnServerAsync(server.Device, Single(title), file, keepTags);

        public Task AddAsync(SimulatedFlowerServer server, string relativePath, string file) =>
            _mirror!.AddToServerAsync(server.Device, relativePath, file);

        private async Task PullAsync(DiscoveredDevice device)
        {
            var result = await LibrarySync.SyncWithAsync(device);
            Assert.True(result.Success, $"library sync failed: {result.Failure}");
        }

        public void Dispose()
        {
            FlowerFolder.OverrideForThisFlow = null;
            DeviceLibraryFolders.MusicAppMediaFolderOverrideForThisFlow = null;
            Key.Dispose();
            TempDirectory.DeleteWhenReleased(_dataDirectory);
        }
    }

    private Device NewDevice(bool pairedSources = false) => Own(new Device(pairedSources));

    private SimulatedFlowerServer NewServer(bool callerIsAdmin = true) =>
        Own(new SimulatedFlowerServer([], musicFolder: Path.Combine(DataDirectory, $"server-music-{Guid.NewGuid():N}"))
        {
            CallerIsAdmin = callerIsAdmin,
        });

    // A song the server already holds as a file of its own, as its scan
    // would have found it.
    private static Track ServerFile(SimulatedFlowerServer server, string relativePath, string title, byte seed = 1)
    {
        var path = TaggedAudioFile.Create(server.MusicFolder!, relativePath, title, seed: seed);
        var track = new Importer.Importer(NullLogger<Importer.Importer>.Instance).ImportFile(path)!;
        return server.Library.AddScannedTrack(track);
    }

    private static string ServerPath(SimulatedFlowerServer server, string relativePath) =>
        Path.Combine(server.MusicFolder!, relativePath.Replace('/', Path.DirectorySeparatorChar));

    private static int UploadsBegun(SimulatedFlowerServer server)
    {
        lock (server.Requests)
            return server.Requests.Count(r => r == $"POST {SimulatedFlowerServer.UploadsPath}");
    }

    // ── New songs ────────────────────────────────────────────────────────

    [Fact]
    public async Task A_new_song_on_an_owners_device_is_uploaded_to_the_same_place_on_the_server()
    {
        var server = NewServer();
        var desktop = NewDevice();
        desktop.AddFile("Angine de Poitrine/Vol.II/01 Fabienk.wav", "Fabienk");
        desktop.Scan();
        desktop.Single("Fabienk").DateAdded = Years;

        var summary = await desktop.SyncAsync(server);

        Assert.Equal(1, summary.Uploaded);
        Assert.Equal(
            File.ReadAllBytes(desktop.PathOf("Angine de Poitrine/Vol.II/01 Fabienk.wav")),
            File.ReadAllBytes(ServerPath(server, "Angine de Poitrine/Vol.II/01 Fabienk.wav")));

        var onServer = server.Library.Tracks.Single();
        Assert.Equal("Fabienk", onServer.Title);
        Assert.Equal(Years, onServer.DateAdded);

        // One song on the device, not a file and a placeholder of it; and it
        // now knows the server's name for it.
        var mine = desktop.Library.Tracks.Single();
        Assert.NotNull(mine.Path);
        Assert.Equal(onServer.Id.ToKey(), mine.OriginTrackId);
        Assert.Equal("Angine de Poitrine/Vol.II/01 Fabienk.wav", mine.OriginRelativePath);
    }

    [Fact]
    public async Task A_second_sync_uploads_nothing()
    {
        var server = NewServer();
        var desktop = NewDevice();
        desktop.AddFile("a.wav", "A");
        desktop.AddFile("b/b.wav", "B");
        desktop.Scan();
        await desktop.SyncAsync(server);
        var begun = UploadsBegun(server);

        var summary = await desktop.SyncAsync(server);

        Assert.Equal(0, summary.Uploaded);
        Assert.Equal(begun, UploadsBegun(server));
        Assert.Equal(2, server.Library.Tracks.Count);
    }

    // Another device that pairs afterwards gets it like any other server song.
    [Fact]
    public async Task An_uploaded_song_reaches_every_other_device_as_a_song_of_the_servers()
    {
        var server = NewServer();
        var desktop = NewDevice();
        desktop.AddFile("a.wav", "A");
        desktop.Scan();
        await desktop.SyncAsync(server);

        var phone = NewDevice();
        await phone.SyncAsync(server);

        var placeholder = phone.Single("A");
        Assert.Null(placeholder.Path);
        Assert.Equal(server.Library.Tracks.Single().Id.ToKey(), placeholder.OriginTrackId);
    }

    // Handing a server files is an owner's act.
    [Fact]
    public async Task A_listeners_files_stay_on_the_listeners_device()
    {
        var server = NewServer(callerIsAdmin: false);
        var phone = NewDevice();
        phone.AddFile("mine.wav", "Mine");
        phone.Scan();

        var summary = await phone.SyncAsync(server);

        Assert.Equal(0, summary.Uploaded);
        Assert.Equal(0, UploadsBegun(server));
        Assert.Empty(server.Library.Tracks);
        Assert.NotNull(phone.Single("Mine").Path);
    }

    // The same album copied to both machines by hand, long before any of this.
    [Fact]
    public async Task A_song_the_server_already_has_is_recognised_rather_than_uploaded()
    {
        var server = NewServer();
        ServerFile(server, "filed/differently/A.wav", "A");
        var desktop = NewDevice();
        desktop.AddFile("a.wav", "A");
        desktop.Scan();

        var summary = await desktop.SyncAsync(server);

        Assert.Equal(0, summary.Uploaded);
        Assert.Equal(0, UploadsBegun(server));
        Assert.Single(server.Library.Tracks);
        Assert.False(File.Exists(ServerPath(server, "a.wav")));
    }

    // A file a rescan finds is compared with the server's catalog before it is
    // offered, even when the catalog itself has not changed since the last pull.
    [Fact]
    public async Task A_file_found_by_a_later_scan_is_matched_against_the_server_before_it_is_offered()
    {
        var server = NewServer();
        ServerFile(server, "filed/differently/A.wav", "A");
        var desktop = NewDevice();
        await desktop.SyncAsync(server);

        desktop.AddFile("a.wav", "A");
        desktop.Scan();
        var summary = await desktop.SyncAsync(server);

        Assert.Equal(0, summary.Uploaded);
        Assert.Equal(0, UploadsBegun(server));
        Assert.NotNull(desktop.Library.Tracks.Single().Path);
    }

    // A download is the server's song, lent. When the server's song goes, so
    // does the copy - it is not kept as a file of the phone's own, and it is
    // certainly not handed back.
    [Fact]
    public async Task A_downloaded_copy_of_a_song_the_server_removed_is_deleted_rather_than_offered_back()
    {
        var server = NewServer();
        var theirs = ServerFile(server, "a.wav", "A");
        var phone = NewDevice();
        await phone.SyncAsync(server);
        phone.AddFile("downloads/a.wav", "A");
        var downloaded = phone.Single("A");
        downloaded.Path = phone.PathOf("downloads/a.wav");
        downloaded.IsLocallyDownloaded = true;

        server.Library.RemoveTracks([theirs], excludePaths: [theirs.Path!]);
        var summary = await phone.SyncAsync(server);

        Assert.Equal(0, summary.Uploaded);
        Assert.Empty(server.Library.Tracks);
        Assert.Empty(phone.Library.Tracks);
        Assert.False(File.Exists(phone.PathOf("downloads/a.wav")));
        Assert.Empty(phone.Library.ExcludedPaths);
    }

    // The same on a listener's phone: whose song it was is not in doubt.
    [Fact]
    public async Task A_listeners_downloaded_copy_goes_too_but_a_file_it_imported_itself_stays()
    {
        var server = NewServer(callerIsAdmin: false);
        var lent = ServerFile(server, "lent.wav", "Lent");
        var shared = ServerFile(server, "shared.wav", "Shared");
        var phone = NewDevice();
        phone.AddFile("shared.wav", "Shared");
        phone.Scan();
        await phone.SyncAsync(server);
        phone.AddFile("downloads/lent.wav", "Lent");
        var downloaded = phone.Single("Lent");
        downloaded.Path = phone.PathOf("downloads/lent.wav");
        downloaded.IsLocallyDownloaded = true;

        server.Library.RemoveTracks([lent, shared], excludePaths: []);
        await phone.SyncAsync(server);

        Assert.Equal(["Shared"], phone.Library.Tracks.Select(t => t.Title));
        Assert.NotNull(phone.Single("Shared").Path);
        Assert.False(File.Exists(phone.PathOf("downloads/lent.wav")));
    }

    // Which of the two files is right is not something a sync can know, so
    // neither is touched - and the device stops asking.
    [Fact]
    public async Task A_name_the_server_has_taken_for_a_different_file_is_left_alone_and_not_asked_about_twice()
    {
        var server = NewServer();
        ServerFile(server, "a.wav", "Something Else", seed: 2);
        var theirBytes = File.ReadAllBytes(ServerPath(server, "a.wav"));
        var desktop = NewDevice();
        desktop.AddFile("a.wav", "A");
        desktop.Scan();

        var first = await desktop.SyncAsync(server);
        var second = await desktop.SyncAsync(server);

        Assert.Equal(1, first.Refused);
        Assert.Equal(0, second.Refused);
        Assert.Equal(1, UploadsBegun(server));
        Assert.Equal(theirBytes, File.ReadAllBytes(ServerPath(server, "a.wav")));
        Assert.Equal(["Something Else"], server.Library.Tracks.Select(t => t.Title));
    }

    // ── Deleted songs ────────────────────────────────────────────────────

    [Fact]
    public async Task A_song_deleted_from_an_owners_disk_leaves_the_servers_library_and_its_file_is_kept()
    {
        var server = NewServer();
        var desktop = NewDevice();
        desktop.AddFile("keep.wav", "Keep");
        desktop.AddFile("album/drop.wav", "Drop");
        desktop.Scan();
        await desktop.SyncAsync(server);

        File.Delete(desktop.PathOf("album/drop.wav"));
        desktop.Scan();
        await desktop.SyncAsync(server);

        Assert.Equal(["Keep"], server.Library.Tracks.Select(t => t.Title));

        // Out of the library the server serves, and nothing more: the file is
        // where it was, set aside from scans, for its owner to delete or
        // restore from Removed Songs.
        Assert.True(File.Exists(ServerPath(server, "album/drop.wav")));
        Assert.Equal([ServerPath(server, "album/drop.wav")], server.Library.ExcludedPaths.Select(e => e.Path));

        // Gone from the device as well, not back as a placeholder; and on
        // record at both ends for the day it returns.
        Assert.Equal(["Keep"], desktop.Library.Tracks.Select(t => t.Title));
        Assert.Contains(server.Library.RemovedTracks, r => r.Track.Title == "Drop" && r.Deliberate);
        Assert.Contains(desktop.Library.RemovedTracks, r => r.Track.Title == "Drop" && !r.OwedToOrigin);
    }

    // The clean-up, when the owner says so: the files that are no longer in
    // the library are deleted for good, and the folders that empties go too.
    [Fact]
    public async Task Cleaning_up_the_server_deletes_the_files_of_removed_songs_for_good()
    {
        var server = NewServer();
        var desktop = NewDevice();
        desktop.AddFile("keep.wav", "Keep");
        desktop.AddFile("album/drop.wav", "Drop");
        desktop.Scan();
        await desktop.SyncAsync(server);
        File.Delete(desktop.PathOf("album/drop.wav"));
        desktop.Scan();
        await desktop.SyncAsync(server);

        var (deleted, notDeleted) = LibraryRemoval.DeleteRemovedFiles(
            server.Library, server.Library.ExcludedPaths.Select(e => e.Path).ToList(), [server.MusicFolder!],
            NullLogger.Instance);

        Assert.Equal((1, 0), (deleted, notDeleted));
        Assert.False(File.Exists(ServerPath(server, "album/drop.wav")));
        Assert.False(Directory.Exists(ServerPath(server, "album")));
        Assert.True(File.Exists(ServerPath(server, "keep.wav")));
        Assert.Empty(server.Library.ExcludedPaths);
    }

    [Fact]
    public async Task A_deleted_song_put_back_later_returns_as_the_song_it_was()
    {
        var server = NewServer();
        var desktop = NewDevice();
        desktop.AddFile("song.wav", "Song");
        desktop.AddFile("other.wav", "Other");
        desktop.Scan();
        desktop.Single("Song").DateAdded = Years;
        await desktop.SyncAsync(server);

        var id = server.Library.Tracks.Single(t => t.Title == "Song").Id;
        server.Library.SetStarred(id.ToKey(), starred: true);
        server.Library.MergeReportedTrackState("phone", [new TrackStateDto(id.ToKey(), 12)], callerIsAdmin: false);

        File.Delete(desktop.PathOf("song.wav"));
        desktop.Scan();
        await desktop.SyncAsync(server);
        Assert.Equal(["Other"], server.Library.Tracks.Select(t => t.Title));

        desktop.AddFile("song.wav", "Song");
        desktop.Scan();
        await desktop.SyncAsync(server);

        var back = server.Library.Tracks.Single(t => t.Title == "Song");
        Assert.Equal(id, back.Id);
        Assert.True(back.Starred);
        Assert.Equal(12, back.RemotePlayCounts["phone"]);
        Assert.Equal(Years, back.DateAdded);
        Assert.Empty(server.Library.RemovedTracks);

        // And on the device that put it back.
        var mine = desktop.Single("Song");
        Assert.NotNull(mine.Path);
        Assert.Equal(Years, mine.DateAdded);
        Assert.True(mine.Starred);
        Assert.Equal(id.ToKey(), mine.OriginTrackId);
    }

    // The drive the music lives on is not plugged in. Nothing was deleted.
    [Fact]
    public async Task A_music_folder_that_is_not_there_deletes_nothing_from_the_server()
    {
        var server = NewServer();
        var desktop = NewDevice();
        desktop.AddFile("album/song.wav", "Song");
        desktop.Scan();
        await desktop.SyncAsync(server);
        var id = desktop.Single("Song").Id;
        var bytes = File.ReadAllBytes(desktop.PathOf("album/song.wav"));

        Directory.Delete(desktop.MusicFolder, recursive: true);
        desktop.Scan();
        await desktop.SyncAsync(server);

        Assert.Single(server.Library.Tracks);
        Assert.True(File.Exists(ServerPath(server, "album/song.wav")));

        // Still in the device's library, as the server's copy - under the id
        // it always had, so the playlists holding it are none the wiser.
        var placeholder = desktop.Library.Tracks.Single();
        Assert.Null(placeholder.Path);
        Assert.Equal(id, placeholder.Id);

        // Plugged back in: the same song again, and nothing goes up twice.
        var begun = UploadsBegun(server);
        Directory.CreateDirectory(Path.GetDirectoryName(desktop.PathOf("album/song.wav"))!);
        File.WriteAllBytes(desktop.PathOf("album/song.wav"), bytes);
        desktop.Scan();
        var summary = await desktop.SyncAsync(server);

        Assert.Equal(0, summary.Uploaded);
        Assert.Equal(begun, UploadsBegun(server));
        Assert.Equal(id, desktop.Library.Tracks.Single().Id);
        Assert.NotNull(desktop.Library.Tracks.Single().Path);
        Assert.Single(server.Library.Tracks);
    }

    // An empty mount point is what a share that failed to mount leaves behind.
    [Fact]
    public async Task A_music_folder_that_is_there_but_empty_deletes_nothing_from_the_server()
    {
        var server = NewServer();
        var desktop = NewDevice();
        desktop.AddFile("song.wav", "Song");
        desktop.Scan();
        await desktop.SyncAsync(server);

        File.Delete(desktop.PathOf("song.wav"));
        desktop.Scan();
        await desktop.SyncAsync(server);

        Assert.Single(server.Library.Tracks);
        Assert.True(File.Exists(ServerPath(server, "song.wav")));
    }

    // The music folder is there and full, but a drive linked into it is
    // unplugged: the link is left pointing at nothing.
    [Fact]
    public async Task A_drive_linked_into_the_music_folder_and_unplugged_deletes_nothing_from_the_server()
    {
        var server = NewServer();
        var desktop = NewDevice();
        var drive = Directory.CreateTempSubdirectory("flower-mirror-drive").FullName;
        TaggedAudioFile.Create(drive, "album/song.wav", "Song");
        Directory.CreateSymbolicLink(desktop.PathOf("External"), drive);
        desktop.AddFile("keep.wav", "Keep");
        desktop.Scan();
        await desktop.SyncAsync(server);
        Assert.Equal(2, server.Library.Tracks.Count);

        Directory.Delete(drive, recursive: true);
        desktop.Scan();
        await desktop.SyncAsync(server);

        Assert.Equal(2, server.Library.Tracks.Count);
        Assert.True(File.Exists(ServerPath(server, "External/album/song.wav")));
        Assert.Null(desktop.Single("Song").Path);
    }

    // A share mounted inside the music folder that did not mount: its mount
    // point is there and empty, and the folders that were on it are not.
    [Fact]
    public async Task A_share_inside_the_music_folder_that_did_not_mount_deletes_nothing_from_the_server()
    {
        var server = NewServer();
        var desktop = NewDevice();
        desktop.AddFile("NAS/album/song.wav", "Song");
        desktop.AddFile("keep.wav", "Keep");
        desktop.Scan();
        await desktop.SyncAsync(server);

        Directory.Delete(desktop.PathOf("NAS/album"), recursive: true);
        desktop.Scan();
        await desktop.SyncAsync(server);

        Assert.Equal(2, server.Library.Tracks.Count);
        Assert.True(File.Exists(ServerPath(server, "NAS/album/song.wav")));
    }

    // "rm *" in an album's folder: the folder is left there, empty, and
    // every song that was in it is gone.
    [Fact]
    public async Task Every_song_deleted_from_its_folder_leaves_the_servers_library()
    {
        var server = NewServer();
        var desktop = NewDevice();
        desktop.AddFile("keep.wav", "Keep");
        desktop.AddFile("album/a.wav", "A");
        desktop.AddFile("album/b.wav", "B", seed: 2);
        desktop.Scan();
        await desktop.SyncAsync(server);

        foreach (var file in Directory.GetFiles(desktop.PathOf("album")))
            File.Delete(file);
        desktop.Scan();
        await desktop.SyncAsync(server);

        Assert.Equal(["Keep"], server.Library.Tracks.Select(t => t.Title));
    }

    // An album thrown away whole, folder and all: the artist's folder above
    // it is what says so.
    [Fact]
    public async Task An_album_folder_thrown_away_whole_leaves_the_servers_library()
    {
        var server = NewServer();
        var desktop = NewDevice();
        desktop.AddFile("artist/one/a.wav", "A");
        desktop.AddFile("artist/two/b.wav", "B");
        desktop.Scan();
        await desktop.SyncAsync(server);

        Directory.Delete(desktop.PathOf("artist/two"), recursive: true);
        desktop.Scan();
        await desktop.SyncAsync(server);

        Assert.Equal(["A"], server.Library.Tracks.Select(t => t.Title));
        Assert.True(File.Exists(ServerPath(server, "artist/two/b.wav")));
    }

    // The files are where they were; the device has only been told to stop
    // looking at them.
    [Fact]
    public async Task A_folder_taken_out_of_the_settings_deletes_nothing_from_the_server()
    {
        var server = NewServer();
        var desktop = NewDevice();
        desktop.AddFile("keep/a.wav", "A");
        desktop.Scan();
        await desktop.SyncAsync(server);

        desktop.Settings.LibraryPaths = [];
        desktop.Scan();
        await desktop.SyncAsync(server);

        Assert.Single(server.Library.Tracks);
        Assert.True(File.Exists(ServerPath(server, "keep/a.wav")));
        Assert.DoesNotContain(desktop.Library.RemovedTracks, r => r.OwedToOrigin);
    }

    // The song a listener lost track of is not the owner's to lose.
    [Fact]
    public async Task A_listener_deleting_its_own_copy_removes_nothing_from_the_server()
    {
        var server = NewServer(callerIsAdmin: false);
        ServerFile(server, "a.wav", "A");
        var phone = NewDevice();
        phone.AddFile("a.wav", "A");
        phone.AddFile("other.wav", "Other");
        phone.Scan();
        await phone.SyncAsync(server);

        File.Delete(phone.PathOf("a.wav"));
        phone.Scan();
        await phone.SyncAsync(server);

        Assert.Single(server.Library.Tracks);
        Assert.DoesNotContain(phone.Library.RemovedTracks, r => r.OwedToOrigin);
    }

    // Two of the owner's machines each hold the album. Deleting a song on one
    // removes it everywhere: from the server's library, and from the other
    // machine's - whose own file is set aside rather than deleted, and is
    // certainly not uploaded back.
    [Fact]
    public async Task A_song_deleted_on_one_of_the_owners_devices_leaves_every_library()
    {
        var server = NewServer();
        var desktop = NewDevice();
        var laptop = NewDevice();
        foreach (var device in new[] { desktop, laptop })
        {
            device.AddFile("song.wav", "Song");
            device.AddFile("other.wav", "Other");
            device.Scan();
        }
        await desktop.SyncAsync(server);
        await laptop.SyncAsync(server);
        Assert.Equal(2, server.Library.Tracks.Count);

        File.Delete(desktop.PathOf("song.wav"));
        desktop.Scan();
        await desktop.SyncAsync(server);
        var summary = await laptop.SyncAsync(server);

        Assert.Equal(0, summary.Uploaded);
        Assert.Equal(["Other"], server.Library.Tracks.Select(t => t.Title));
        Assert.Equal(["Other"], laptop.Library.Tracks.Select(t => t.Title));

        // Still on the laptop's disk, out of its library and its scans, until
        // it is cleaned up there.
        Assert.True(File.Exists(laptop.PathOf("song.wav")));
        Assert.Equal([laptop.PathOf("song.wav")], laptop.Library.ExcludedPaths.Select(e => e.Path));
        laptop.Scan();
        Assert.Equal(["Other"], laptop.Library.Tracks.Select(t => t.Title));
    }

    // And when it is put back on the first, it comes back on the second too:
    // the file that was set aside there is wanted again.
    [Fact]
    public async Task A_song_put_back_returns_on_the_other_devices_that_had_set_their_copies_aside()
    {
        var server = NewServer();
        var desktop = NewDevice();
        var laptop = NewDevice();
        foreach (var device in new[] { desktop, laptop })
        {
            device.AddFile("song.wav", "Song");
            device.AddFile("other.wav", "Other");
            device.Scan();
        }
        await desktop.SyncAsync(server);
        await laptop.SyncAsync(server);
        var laptopsId = laptop.Single("Song").Id;
        File.Delete(desktop.PathOf("song.wav"));
        desktop.Scan();
        await desktop.SyncAsync(server);
        await laptop.SyncAsync(server);

        desktop.AddFile("song.wav", "Song");
        desktop.Scan();
        await desktop.SyncAsync(server);
        await laptop.SyncAsync(server);

        // Back in the laptop's library at once, as the server's song under the
        // id it had there - and off the set-aside list, so the next scan finds
        // the laptop's own file and it is a local song again.
        Assert.Equal(laptopsId, laptop.Single("Song").Id);
        Assert.Empty(laptop.Library.ExcludedPaths);
        laptop.Scan();
        Assert.Equal(laptop.PathOf("song.wav"), laptop.Single("Song").Path);
        Assert.Equal(laptopsId, laptop.Single("Song").Id);
        Assert.Equal(2, laptop.Library.Tracks.Count);
    }

    // A server that has merely lost a song - its disk, not its owner's
    // decision - names nothing as removed, and no device drops a file over it.
    [Fact]
    public async Task A_song_that_simply_went_missing_on_the_server_costs_no_device_its_own_copy()
    {
        var server = NewServer();
        var desktop = NewDevice();
        desktop.AddFile("song.wav", "Song");
        desktop.Scan();
        await desktop.SyncAsync(server);

        server.Library.UpdateTracks([]);
        var summary = await desktop.SyncAsync(server);

        var mine = desktop.Single("Song");
        Assert.NotNull(mine.Path);
        Assert.True(mine.WithdrawnByOrigin);
        Assert.Empty(desktop.Library.ExcludedPaths);
        Assert.Equal(0, summary.Uploaded);
    }

    // The file that was set aside on the server is in the way of a different
    // rip of the same song. It was waiting to be cleaned up, not being kept.
    [Fact]
    public async Task A_different_file_uploaded_where_a_removed_one_was_set_aside_takes_its_place()
    {
        var server = NewServer();
        var desktop = NewDevice();
        desktop.AddFile("song.wav", "Song", seed: 1);
        desktop.AddFile("other.wav", "Other");
        desktop.Scan();
        await desktop.SyncAsync(server);
        File.Delete(desktop.PathOf("song.wav"));
        desktop.Scan();
        await desktop.SyncAsync(server);

        desktop.AddFile("song.wav", "Song", seed: 2);
        desktop.Scan();
        var summary = await desktop.SyncAsync(server);

        Assert.Equal(1, summary.Uploaded);
        Assert.Equal(File.ReadAllBytes(desktop.PathOf("song.wav")), File.ReadAllBytes(ServerPath(server, "song.wav")));
        Assert.Empty(server.Library.ExcludedPaths);
        Assert.Equal(2, server.Library.Tracks.Count);
    }

    // ── Moved and edited files ───────────────────────────────────────────

    [Fact]
    public async Task A_file_moved_on_an_owners_device_is_moved_on_the_server_and_stays_the_same_song()
    {
        var server = NewServer();
        var desktop = NewDevice();
        desktop.AddFile("Artist/Old Album/01 Song.wav", "Song");
        desktop.Scan();
        await desktop.SyncAsync(server);
        var id = server.Library.Tracks.Single().Id;
        var begun = UploadsBegun(server);

        desktop.MoveFile("Artist/Old Album/01 Song.wav", "Artist/New Album/1 - Song.wav");
        desktop.Scan();
        var summary = await desktop.SyncAsync(server);

        Assert.Equal(1, summary.Moved);
        Assert.Equal(0, summary.Uploaded);
        Assert.Equal(begun, UploadsBegun(server));

        var onServer = server.Library.Tracks.Single();
        Assert.Equal(id, onServer.Id);
        Assert.Equal(ServerPath(server, "Artist/New Album/1 - Song.wav"), onServer.Path);
        Assert.True(File.Exists(ServerPath(server, "Artist/New Album/1 - Song.wav")));
        Assert.False(Directory.Exists(ServerPath(server, "Artist/Old Album")));
        Assert.Empty(server.Library.RemovedTracks);

        var mine = desktop.Library.Tracks.Single();
        Assert.Null(mine.MovedFromPath);
        Assert.Equal("Artist/New Album/1 - Song.wav", mine.OriginRelativePath);

        // Said once.
        var second = await desktop.SyncAsync(server);
        Assert.Equal(0, second.Moved);
    }

    // Two machines that were each handed the same album long ago may file it
    // differently, and neither layout is news. Pairing does not reorganise a
    // server's folders.
    [Fact]
    public async Task A_layout_that_merely_differs_from_the_servers_moves_nothing()
    {
        var server = NewServer();
        ServerFile(server, "filed/differently/A.wav", "A");
        var desktop = NewDevice();
        desktop.AddFile("a.wav", "A");
        desktop.Scan();

        var summary = await desktop.SyncAsync(server);

        Assert.Equal(0, summary.Moved);
        Assert.True(File.Exists(ServerPath(server, "filed/differently/A.wav")));
    }

    // Tags live in the file, so sending the file is how an edit travels.
    [Fact]
    public async Task A_tag_edit_on_an_owners_device_reaches_the_server_and_every_other_device()
    {
        var server = NewServer();
        var desktop = NewDevice();
        desktop.AddFile("song.wav", "Teh Song");
        desktop.Scan();
        await desktop.SyncAsync(server);
        var id = server.Library.Tracks.Single().Id;
        server.Library.SetStarred(id.ToKey(), starred: true);
        var phone = NewDevice();
        server.CallerIsAdmin = false;
        await phone.SyncAsync(server);
        server.CallerIsAdmin = true;

        desktop.Retitle("song.wav", "The Song");
        desktop.Scan();
        var summary = await desktop.SyncAsync(server);

        Assert.Equal(1, summary.Uploaded);
        var onServer = server.Library.Tracks.Single();
        Assert.Equal("The Song", onServer.Title);
        Assert.Equal(id, onServer.Id);
        Assert.True(onServer.Starred);
        Assert.Equal(File.ReadAllBytes(desktop.PathOf("song.wav")), File.ReadAllBytes(ServerPath(server, "song.wav")));
        Assert.Equal(["song.wav"], Directory.EnumerateFiles(server.MusicFolder!).Select(Path.GetFileName));

        server.CallerIsAdmin = false;
        await phone.SyncAsync(server);
        Assert.Equal(["The Song"], phone.Library.Tracks.Select(t => t.Title));

        // And only once.
        server.CallerIsAdmin = true;
        var second = await desktop.SyncAsync(server);
        Assert.Equal(0, second.Uploaded);
    }

    // The same edit, made outside Flower, and a second machine of the owner's
    // that has its own copy of the file: the tags are written into that copy
    // too, and writing them does not make it a file to send back.
    [Fact]
    public async Task A_file_retagged_outside_flower_retags_the_owners_other_copies_without_an_echo()
    {
        var server = NewServer();
        var desktop = NewDevice();
        var laptop = NewDevice();
        foreach (var device in new[] { desktop, laptop })
        {
            device.AddFile("song.wav", "Teh Song");
            device.Scan();
        }
        await desktop.SyncAsync(server);
        await laptop.SyncAsync(server);

        desktop.Retitle("song.wav", "The Song");
        desktop.Scan();
        await desktop.SyncAsync(server);
        var begun = UploadsBegun(server);

        var first = await laptop.SyncAsync(server);
        var second = await laptop.SyncAsync(server);
        var third = await desktop.SyncAsync(server);

        Assert.Equal("The Song", laptop.TitleInFile("song.wav"));
        Assert.Equal(["The Song"], laptop.Library.Tracks.Select(t => t.Title));
        Assert.Equal(0, first.Uploaded + second.Uploaded + third.Uploaded);
        Assert.Equal(begun, UploadsBegun(server));
    }

    // The phone has no file for the song at all - it streams it - and the edit
    // is made in its Track Info. It reaches the server's file, and from there
    // every other device: the desktop's own copy of the file, a listener's
    // download, a listener's placeholder.
    [Fact]
    public async Task A_tag_edited_on_a_phone_reaches_the_server_and_from_there_every_other_device()
    {
        var server = NewServer();
        var desktop = NewDevice();
        desktop.AddFile("album/song.wav", "Teh Song");
        desktop.Scan();
        await desktop.SyncAsync(server);
        var id = server.Library.Tracks.Single().Id;

        var phone = NewDevice();
        await phone.SyncAsync(server);
        var guest = NewDevice();
        var guestWithDownload = NewDevice();
        server.CallerIsAdmin = false;
        await guest.SyncAsync(server);
        await guestWithDownload.SyncAsync(server);
        guestWithDownload.AddFile("downloads/song.wav", "Teh Song");
        guestWithDownload.Single("Teh Song").Path = guestWithDownload.PathOf("downloads/song.wav");
        guestWithDownload.Single("Teh Song").IsLocallyDownloaded = true;
        server.CallerIsAdmin = true;

        Assert.Null(phone.Single("Teh Song").Path);
        phone.EditTitle("Teh Song", "The Song");
        await phone.SyncAsync(server);

        // The server: its library, and the file a scan would read.
        var onServer = server.Library.Tracks.Single();
        Assert.Equal("The Song", onServer.Title);
        Assert.Equal(id, onServer.Id);
        using (var file = TagLib.File.Create(ServerPath(server, "album/song.wav")))
            Assert.Equal("The Song", file.Tag.Title);

        // The owner's desktop, which has its own copy of the file.
        var summary = await desktop.SyncAsync(server);
        Assert.Equal("The Song", desktop.Library.Tracks.Single().Title);
        Assert.Equal("The Song", desktop.TitleInFile("album/song.wav"));
        Assert.Equal(0, summary.Uploaded);

        // A rescan there reads the same thing back, and it is the same song.
        var desktopsId = desktop.Library.Tracks.Single().Id;
        desktop.Scan();
        Assert.Equal("The Song", desktop.Library.Tracks.Single().Title);
        Assert.Equal(desktopsId, desktop.Library.Tracks.Single().Id);

        // Listeners: a placeholder, and a copy one of them downloaded.
        server.CallerIsAdmin = false;
        await guest.SyncAsync(server);
        await guestWithDownload.SyncAsync(server);
        Assert.Equal(["The Song"], guest.Library.Tracks.Select(t => t.Title));
        Assert.Equal(["The Song"], guestWithDownload.Library.Tracks.Select(t => t.Title));
        Assert.Equal("The Song", guestWithDownload.TitleInFile("downloads/song.wav"));

        // And then it is over: nobody sends anybody anything again.
        server.CallerIsAdmin = true;
        lock (server.Requests)
            server.Requests.Clear();
        await desktop.SyncAsync(server);
        await phone.SyncAsync(server);
        await desktop.SyncAsync(server);
        lock (server.Requests)
        {
            Assert.DoesNotContain(server.Requests, r => r.StartsWith("POST /api/admin") || r.StartsWith("PUT /api/admin"));
        }
    }

    // Edited on a copy the phone had downloaded: written into that file, and
    // sent up as values - the file itself is the server's, lent, and is not.
    [Fact]
    public async Task A_tag_edited_on_a_downloaded_copy_reaches_the_server_without_the_file_being_sent()
    {
        var server = NewServer();
        ServerFile(server, "song.wav", "Teh Song");
        var phone = NewDevice();
        await phone.SyncAsync(server);
        phone.AddFile("downloads/song.wav", "Teh Song");
        phone.Single("Teh Song").Path = phone.PathOf("downloads/song.wav");
        phone.Single("Teh Song").IsLocallyDownloaded = true;

        phone.EditTitle("Teh Song", "The Song");
        var summary = await phone.SyncAsync(server, away: true);

        Assert.Equal(0, summary.Uploaded);
        Assert.Equal(0, UploadsBegun(server));
        Assert.Equal("The Song", server.Library.Tracks.Single().Title);
        using var file = TagLib.File.Create(ServerPath(server, "song.wav"));
        Assert.Equal("The Song", file.Tag.Title);
    }

    // A server whose music folder is mounted read-only takes the edit and
    // cannot write it. The device says so, keeps the edit rather than taking
    // the server's old tags back, and sends it at every sync until it lands.
    [Fact]
    public async Task An_edit_the_server_could_not_write_is_reported_and_sent_again_until_it_can()
    {
        var server = NewServer();
        ServerFile(server, "song.wav", "Teh Song");
        var phone = NewDevice();
        await phone.SyncAsync(server);
        var serverFile = ServerPath(server, "song.wav");
        File.SetAttributes(serverFile, FileAttributes.ReadOnly);

        phone.EditTitle("Teh Song", "The Song");
        await phone.SyncAsync(server);

        Assert.Equal("Teh Song", server.Library.Tracks.Single().Title);
        Assert.Equal(new UnwrittenChanges(server.Fingerprint, server.Device.Alias, EditedSongs: 1, WaitingFiles: 0), phone.Unwritten);

        await phone.SyncAsync(server);
        Assert.Equal(1, phone.Unwritten?.EditedSongs);
        Assert.Equal(["The Song"], phone.Library.Tracks.Select(t => t.Title));

        File.SetAttributes(serverFile, FileAttributes.Normal);
        await phone.SyncAsync(server);

        Assert.Null(phone.Unwritten);
        Assert.Equal("The Song", server.Library.Tracks.Single().Title);
    }

    // The same for files: a server with nowhere to put them answers
    // cannot-write. The device says how many are waiting, and once the server
    // has a music folder again they go up and the warning goes with them.
    [Fact]
    public async Task Files_a_server_has_nowhere_to_put_are_reported_and_go_up_once_it_can()
    {
        var server = NewServer();
        var desktop = NewDevice();
        desktop.AddFile("a.wav", "A", seed: 1);
        desktop.AddFile("b.wav", "B", seed: 2);
        desktop.Scan();
        Directory.Delete(server.MusicFolder!);

        var summary = await desktop.SyncAsync(server);

        Assert.Equal(0, summary.Uploaded);
        Assert.Equal(new UnwrittenChanges(server.Fingerprint, server.Device.Alias, EditedSongs: 0, WaitingFiles: 2), desktop.Unwritten);

        Directory.CreateDirectory(server.MusicFolder!);
        summary = await desktop.SyncAsync(server);

        Assert.Equal(2, summary.Uploaded);
        Assert.Null(desktop.Unwritten);
    }

    // A 503 that is not the server saying so - a proxy answering for a server
    // that is down - stops the round the same way, and is not a music folder
    // anyone needs to fix.
    [Fact]
    public async Task A_bare_503_is_not_taken_for_a_server_that_cannot_write()
    {
        var server = NewServer();
        var desktop = NewDevice();
        desktop.AddFile("a.wav", "A");
        desktop.Scan();
        server.AdminReachable = false;

        var summary = await desktop.SyncAsync(server);

        Assert.Equal(0, summary.Uploaded);
        Assert.Equal(1, summary.Remaining);
        Assert.Null(desktop.Unwritten);
    }

    // Two of the owner's devices edit the same song. The later edit is the
    // one everybody ends up with, whichever of them syncs first.
    [Fact]
    public async Task The_newest_of_two_edits_wins_everywhere()
    {
        var server = NewServer();
        ServerFile(server, "song.wav", "Song");
        var phone = NewDevice();
        var tablet = NewDevice();
        await phone.SyncAsync(server);
        await tablet.SyncAsync(server);

        phone.EditTitle("Song", "Phone's Title");
        await Task.Delay(20, TestContext.Current.CancellationToken);
        tablet.EditTitle("Song", "Tablet's Title");

        // The later edit arrives first; the earlier one must not overwrite it.
        await tablet.SyncAsync(server);
        await phone.SyncAsync(server);
        await phone.SyncAsync(server);

        Assert.Equal("Tablet's Title", server.Library.Tracks.Single().Title);
        Assert.Equal(["Tablet's Title"], tablet.Library.Tracks.Select(t => t.Title));
        Assert.Equal(["Tablet's Title"], phone.Library.Tracks.Select(t => t.Title));
    }

    // Editing the server's songs is an owner's act. A guest's edit of one
    // goes nowhere and does not stick; an owner's reaches the guest like
    // anyone else - into a file of the guest's own, if that is the copy it has.
    [Fact]
    public async Task A_listener_gets_an_owners_edits_and_a_listeners_edit_of_a_server_song_does_not_travel()
    {
        var server = NewServer();
        ServerFile(server, "shared.wav", "Shared");
        ServerFile(server, "theirs.wav", "Theirs");
        var owner = NewDevice();
        await owner.SyncAsync(server);
        var guest = NewDevice();
        guest.AddFile("shared.wav", "Shared");
        guest.AddFile("only-mine.wav", "Only Mine");
        guest.Scan();
        server.CallerIsAdmin = false;
        await guest.SyncAsync(server);

        // The app does not offer this edit (SyncRolePolicy.MayEditSong); made
        // anyway, it is local, and the next thing the server says replaces it.
        guest.EditTitle("Theirs", "Mine Now");
        // A song that is only the guest's is the guest's to edit, and stays so.
        guest.EditTitle("Only Mine", "Still Only Mine");
        await guest.SyncAsync(server);
        server.CallerIsAdmin = true;
        owner.EditTitle("Shared", "Shared (Remastered)");
        owner.EditTitle("Theirs", "Theirs (Live)");
        await owner.SyncAsync(server);
        server.CallerIsAdmin = false;
        await guest.SyncAsync(server);

        Assert.Equal(["Shared (Remastered)", "Theirs (Live)"], server.Library.Tracks.Select(t => t.Title).Order());
        Assert.Equal(
            ["Shared (Remastered)", "Still Only Mine", "Theirs (Live)"],
            guest.Library.Tracks.Select(t => t.Title).Order());
        Assert.Equal("Shared (Remastered)", guest.TitleInFile("shared.wav"));
        Assert.Equal("Still Only Mine", guest.TitleInFile("only-mine.wav"));
        Assert.Equal(0, UploadsBegun(server));
    }

    // ── Sideways: what one device changes, the others' copies follow ─────

    // The desktop renames an album folder. The server's file moves, and then
    // so does every other device's copy that sat in the same place: the
    // laptop's own file, the phone's download.
    [Fact]
    public async Task A_move_reaches_the_other_devices_copies_that_were_filed_the_same_way()
    {
        var server = NewServer();
        var desktop = NewDevice();
        var laptop = NewDevice();
        foreach (var device in new[] { desktop, laptop })
        {
            device.AddFile("Artist/Old Album/01 Song.wav", "Song");
            device.AddFile("Artist/Other/keep.wav", "Keep");
            device.Scan();
        }
        await desktop.SyncAsync(server);
        await laptop.SyncAsync(server);
        var phone = NewDevice();
        server.CallerIsAdmin = false;
        await phone.SyncAsync(server);
        phone.AddFile("Artist/Old Album/01 Song.wav", "Song");
        phone.Single("Song").Path = phone.PathOf("Artist/Old Album/01 Song.wav");
        phone.Single("Song").IsLocallyDownloaded = true;
        server.CallerIsAdmin = true;
        var laptopsId = laptop.Single("Song").Id;

        desktop.MoveFile("Artist/Old Album/01 Song.wav", "Artist/New Album/1 - Song.wav");
        desktop.Scan();
        await desktop.SyncAsync(server);
        var summary = await laptop.SyncAsync(server);
        server.CallerIsAdmin = false;
        await phone.SyncAsync(server);
        server.CallerIsAdmin = true;

        Assert.True(File.Exists(laptop.PathOf("Artist/New Album/1 - Song.wav")));
        Assert.False(Directory.Exists(laptop.PathOf("Artist/Old Album")));
        Assert.Equal(laptop.PathOf("Artist/New Album/1 - Song.wav"), laptop.Single("Song").Path);
        Assert.Equal(laptopsId, laptop.Single("Song").Id);
        Assert.True(File.Exists(phone.PathOf("Artist/New Album/1 - Song.wav")));
        Assert.Equal(phone.PathOf("Artist/New Album/1 - Song.wav"), phone.Single("Song").Path);

        // Following a move is not making one: the laptop tells the server
        // nothing, and its next scan finds the same song where it now is.
        Assert.Equal(0, summary.Moved + summary.Uploaded);
        laptop.Scan();
        var again = await laptop.SyncAsync(server);
        Assert.Equal(0, again.Moved + again.Uploaded);
        Assert.Equal(laptopsId, laptop.Single("Song").Id);
        Assert.Equal(2, laptop.Library.Tracks.Count);
        Assert.Equal(2, server.Library.Tracks.Count);
    }

    // A copy this device has always filed somewhere else stays where its
    // owner put it: "the same move" means nothing from a different start.
    [Fact]
    public async Task A_move_does_not_touch_a_copy_that_was_filed_differently()
    {
        var server = NewServer();
        var desktop = NewDevice();
        desktop.AddFile("Artist/Album/song.wav", "Song");
        desktop.Scan();
        await desktop.SyncAsync(server);
        var laptop = NewDevice();
        laptop.AddFile("my own way/song.wav", "Song");
        laptop.Scan();
        await laptop.SyncAsync(server);

        desktop.MoveFile("Artist/Album/song.wav", "Artist/Renamed/song.wav");
        desktop.Scan();
        await desktop.SyncAsync(server);
        await laptop.SyncAsync(server);

        Assert.True(File.Exists(laptop.PathOf("my own way/song.wav")));
        Assert.Equal(laptop.PathOf("my own way/song.wav"), laptop.Single("Song").Path);
    }

    // A cover changed on the desktop: into the server's file, and from there
    // into the laptop's own copy and a guest's download - and seen by a device
    // that only streams the song.
    [Fact]
    public async Task New_artwork_reaches_the_server_and_every_other_devices_copy()
    {
        var before = SyntheticPng.Build(4, 4, red: 0x10);
        var after = SyntheticPng.Build(8, 6, red: 0xF0);
        var server = NewServer();
        var desktop = NewDevice();
        var laptop = NewDevice();
        foreach (var device in new[] { desktop, laptop })
        {
            device.AddFile("song.wav", "Song");
            Assert.True(AlbumArtWriter.TryWrite(device.PathOf("song.wav"), before, "image/png"));
            device.Scan();
        }
        await desktop.SyncAsync(server);
        await laptop.SyncAsync(server);
        var guest = NewDevice();
        server.CallerIsAdmin = false;
        await guest.SyncAsync(server);
        guest.AddFile("downloads/song.wav", "Song");
        guest.Single("Song").Path = guest.PathOf("downloads/song.wav");
        guest.Single("Song").IsLocallyDownloaded = true;
        server.CallerIsAdmin = true;
        var id = server.Library.Tracks.Single().Id;

        desktop.SetArt("Song", after);
        await desktop.SyncAsync(server);

        Assert.Equal(after, LocalAlbumArtReader.EmbeddedIn(ServerPath(server, "song.wav"))?.Bytes);
        Assert.Equal(id, server.Library.Tracks.Single().Id);
        Assert.NotNull(server.Library.Tracks.Single().ArtEditedAt);

        var begun = UploadsBegun(server);
        var first = await laptop.SyncAsync(server);
        server.CallerIsAdmin = false;
        await guest.SyncAsync(server);
        server.CallerIsAdmin = true;

        Assert.Equal(after, laptop.ArtIn("song.wav"));
        Assert.Equal(after, guest.ArtIn("downloads/song.wav"));

        // And each copy knows how big the new one is, which is what a smart
        // playlist of songs with small covers asks (Track.ArtWidth).
        foreach (var track in new[] { server.Library.Tracks.Single(), laptop.Single("Song"), guest.Single("Song") })
            Assert.Equal((8, 6), (track.ArtWidth, track.ArtHeight));

        // Receiving a picture is not changing one: nothing comes back up.
        var second = await laptop.SyncAsync(server);
        var third = await desktop.SyncAsync(server);
        Assert.Equal(0, first.Uploaded + second.Uploaded + third.Uploaded);
        Assert.Equal(begun, UploadsBegun(server));
        lock (server.Requests)
        {
            Assert.Single(server.Requests, r => r == $"PUT {SimulatedFlowerServer.ArtworkPath}");
        }
    }

    // A cover saved in the album's folder goes into the server's folder of
    // that album the same way. Read from the song's own file, as the push
    // used to read it, it was no picture at all - and was sent as a removal.
    [Fact]
    public async Task Artwork_saved_in_the_albums_folder_is_kept_in_the_servers_folder_too()
    {
        var before = SyntheticPng.Build(4, 4, red: 0x10);
        var after = SyntheticPng.Build(8, 6, red: 0xF0);
        var server = NewServer();
        var desktop = NewDevice();
        desktop.AddFile("album/song.wav", "Song");
        Assert.True(AlbumArtWriter.TryWrite(desktop.PathOf("album/song.wav"), before, "image/png"));
        desktop.Scan();
        await desktop.SyncAsync(server);

        desktop.SetArtInFolder("Song", after);
        await desktop.SyncAsync(server);

        var serverSong = ServerPath(server, "album/song.wav");
        Assert.Null(LocalAlbumArtReader.EmbeddedIn(serverSong));
        Assert.Equal(after, File.ReadAllBytes(ServerPath(server, "album/cover.png")));
        Assert.Equal((8, 6), (server.Library.Tracks.Single().ArtWidth, server.Library.Tracks.Single().ArtHeight));
    }

    // A song re-ripped on the desktop: a different file under the same name.
    // It replaces the server's, and then every other copy there is - the
    // laptop's own, a guest's download - so that a song is the same file
    // wherever it is.
    [Fact]
    public async Task A_new_version_of_a_file_replaces_every_copy_of_it()
    {
        var server = NewServer();
        var desktop = NewDevice();
        var laptop = NewDevice();
        foreach (var device in new[] { desktop, laptop })
        {
            device.AddFile("song.wav", "Song", seed: 1);
            device.Scan();
        }
        await desktop.SyncAsync(server);
        await laptop.SyncAsync(server);
        var guest = NewDevice();
        server.CallerIsAdmin = false;
        await guest.SyncAsync(server);
        guest.AddFile("downloads/song.wav", "Song", seed: 1);
        guest.Single("Song").Path = guest.PathOf("downloads/song.wav");
        guest.Single("Song").IsLocallyDownloaded = true;
        server.CallerIsAdmin = true;
        var id = server.Library.Tracks.Single().Id;
        var laptopsId = laptop.Single("Song").Id;
        laptop.Single("Song").PlayCount = 6;

        desktop.AddFile("song.wav", "Song", seed: 2);
        var rerip = File.ReadAllBytes(desktop.PathOf("song.wav"));
        desktop.Scan();
        var sent = await desktop.SyncAsync(server);

        Assert.Equal(1, sent.Uploaded);
        Assert.Equal(rerip, File.ReadAllBytes(ServerPath(server, "song.wav")));
        Assert.Equal(id, server.Library.Tracks.Single().Id);

        var begun = UploadsBegun(server);
        var first = await laptop.SyncAsync(server);
        server.CallerIsAdmin = false;
        await guest.SyncAsync(server);
        server.CallerIsAdmin = true;

        Assert.Equal(rerip, File.ReadAllBytes(laptop.PathOf("song.wav")));
        Assert.Equal(rerip, File.ReadAllBytes(guest.PathOf("downloads/song.wav")));

        // The same song on the laptop, with everything it knew about it.
        Assert.Equal(laptopsId, laptop.Single("Song").Id);
        Assert.Equal(6, laptop.Single("Song").PlayCount);
        Assert.True(guest.Single("Song").IsLocallyDownloaded);

        // Being handed a file is not changing one: nothing goes back up, and
        // nobody fetches it twice.
        var second = await laptop.SyncAsync(server);
        var third = await desktop.SyncAsync(server);
        Assert.Equal(0, first.Uploaded + second.Uploaded + third.Uploaded);
        Assert.Equal(begun, UploadsBegun(server));
        lock (server.Requests)
        {
            Assert.Equal(2, server.Requests.Count(r => r == $"GET {SimulatedFlowerServer.DownloadPath}"));
        }
    }

    // A file is megabytes. Away from the server's network it waits, like an
    // upload does - and is fetched by the first sync that finds the device
    // home, even though the catalog has not changed since.
    [Fact]
    public async Task A_new_version_waits_for_the_servers_network_and_is_fetched_once_home()
    {
        var server = NewServer();
        var desktop = NewDevice();
        desktop.AddFile("song.wav", "Song", seed: 1);
        desktop.Scan();
        await desktop.SyncAsync(server);
        var phone = NewDevice();
        await phone.SyncAsync(server);
        phone.AddFile("downloads/song.wav", "Song", seed: 1);
        phone.Single("Song").Path = phone.PathOf("downloads/song.wav");
        phone.Single("Song").IsLocallyDownloaded = true;
        var old = File.ReadAllBytes(phone.PathOf("downloads/song.wav"));

        desktop.AddFile("song.wav", "Song", seed: 2);
        desktop.Scan();
        await desktop.SyncAsync(server);
        await phone.SyncAsync(server, away: true);

        Assert.Equal(old, File.ReadAllBytes(phone.PathOf("downloads/song.wav")));

        await phone.SyncAsync(server);

        Assert.Equal(File.ReadAllBytes(desktop.PathOf("song.wav")), File.ReadAllBytes(phone.PathOf("downloads/song.wav")));
    }

    // A corrected title is a corrected title. It does not make the whole file
    // a new version for every device to download.
    [Fact]
    public async Task An_edit_made_in_flower_does_not_send_the_file_or_make_anyone_fetch_it()
    {
        var server = NewServer();
        var desktop = NewDevice();
        var laptop = NewDevice();
        foreach (var device in new[] { desktop, laptop })
        {
            device.AddFile("song.wav", "Teh Song");
            device.Scan();
        }
        await desktop.SyncAsync(server);
        await laptop.SyncAsync(server);
        var begun = UploadsBegun(server);

        desktop.EditTitle("Teh Song", "The Song");
        var summary = await desktop.SyncAsync(server);
        await laptop.SyncAsync(server);

        Assert.Equal(0, summary.Uploaded);
        Assert.Equal(begun, UploadsBegun(server));
        Assert.Null(server.Library.Tracks.Single().FileReplacedAt);
        Assert.Equal("The Song", laptop.TitleInFile("song.wav"));
        lock (server.Requests)
        {
            Assert.DoesNotContain(server.Requests, r => r == $"GET {SimulatedFlowerServer.DownloadPath}");
        }
    }

    // On a phone, of a copy it downloaded: the picture goes up as a picture,
    // from anywhere, and the file - the server's, lent - does not.
    [Fact]
    public async Task Artwork_changed_on_a_phones_downloaded_copy_reaches_the_server_and_the_desktop()
    {
        var after = SyntheticPng.Build(4, 4, red: 0xF0);
        var server = NewServer();
        var desktop = NewDevice();
        desktop.AddFile("song.wav", "Song");
        desktop.Scan();
        await desktop.SyncAsync(server);
        var phone = NewDevice();
        await phone.SyncAsync(server);
        phone.AddFile("downloads/song.wav", "Song");
        phone.Single("Song").Path = phone.PathOf("downloads/song.wav");
        phone.Single("Song").IsLocallyDownloaded = true;

        phone.SetArt("Song", after);
        var summary = await phone.SyncAsync(server, away: true);
        await desktop.SyncAsync(server);

        Assert.Equal(0, summary.Uploaded);
        Assert.Equal(after, LocalAlbumArtReader.EmbeddedIn(ServerPath(server, "song.wav"))?.Bytes);
        Assert.Equal(after, desktop.ArtIn("song.wav"));
    }

    // A song both ends held before they ever met is not re-sent on the
    // strength of when its file was last written.
    [Fact]
    public async Task A_song_both_already_had_is_not_sent_just_for_being_older_or_newer()
    {
        var server = NewServer();
        ServerFile(server, "a.wav", "A", seed: 1);
        var theirs = File.ReadAllBytes(ServerPath(server, "a.wav"));
        var desktop = NewDevice();
        desktop.AddFile("a.wav", "A", seed: 2);
        desktop.Scan();

        var first = await desktop.SyncAsync(server);
        var second = await desktop.SyncAsync(server);

        Assert.Equal(0, first.Uploaded + second.Uploaded);
        Assert.Equal(theirs, File.ReadAllBytes(ServerPath(server, "a.wav")));
    }

    // ── Away from home ───────────────────────────────────────────────────

    // An album is a lot of somebody's data plan. The files wait for home
    // unless the user has said otherwise; nothing is lost by waiting.
    [Fact]
    public async Task Files_wait_for_the_servers_own_network_unless_uploading_away_from_home_is_on()
    {
        var server = NewServer();
        var phone = NewDevice();
        phone.AddFile("a.wav", "A");
        phone.Scan();

        var away = await phone.SyncAsync(server, away: true);

        Assert.Equal(0, away.Uploaded);
        Assert.Equal(1, away.Remaining);
        Assert.Equal(0, UploadsBegun(server));
        Assert.Empty(server.Library.Tracks);

        phone.Settings.UploadWhenAwayFromHome = true;
        var allowed = await phone.SyncAsync(server, away: true);

        Assert.Equal(1, allowed.Uploaded);
        Assert.Single(server.Library.Tracks);
    }

    [Fact]
    public async Task Files_that_waited_go_up_once_the_device_is_home()
    {
        var server = NewServer();
        var phone = NewDevice();
        phone.AddFile("a.wav", "A");
        phone.Scan();
        await phone.SyncAsync(server, away: true);

        var home = await phone.SyncAsync(server);

        Assert.Equal(1, home.Uploaded);
    }

    // That a song went, or moved, is a few hundred bytes and goes over anything.
    [Fact]
    public async Task A_deletion_and_a_move_are_told_from_anywhere()
    {
        var server = NewServer();
        var desktop = NewDevice();
        desktop.AddFile("drop.wav", "Drop");
        desktop.AddFile("old/move.wav", "Move");
        desktop.AddFile("keep.wav", "Keep");
        desktop.Scan();
        await desktop.SyncAsync(server);

        File.Delete(desktop.PathOf("drop.wav"));
        desktop.MoveFile("old/move.wav", "new/move.wav");
        desktop.Scan();
        var summary = await desktop.SyncAsync(server, away: true);

        Assert.Equal(1, summary.Moved);
        Assert.Equal(["Keep", "Move"], server.Library.Tracks.Select(t => t.Title).Order());
        Assert.True(File.Exists(ServerPath(server, "new/move.wav")));
    }

    // ── Date Added ───────────────────────────────────────────────────────

    [Fact]
    public async Task An_owners_older_date_added_reaches_the_server_and_from_there_every_device()
    {
        var server = NewServer();
        var theirs = ServerFile(server, "a.wav", "A");
        var scanned = theirs.DateAdded;
        var desktop = NewDevice();
        desktop.AddFile("a.wav", "A");
        desktop.Scan();
        desktop.Single("A").DateAdded = Years;

        await desktop.SyncAsync(server);

        Assert.Equal(Years, theirs.DateAdded);
        Assert.Equal(Years, desktop.Single("A").DateAdded);
        Assert.True(Years < scanned);

        var phone = NewDevice();
        server.CallerIsAdmin = false;
        await phone.SyncAsync(server);
        Assert.Equal(Years, phone.Single("A").DateAdded);
    }

    [Fact]
    public async Task The_servers_older_date_added_reaches_an_owners_device()
    {
        var server = NewServer();
        var theirs = ServerFile(server, "a.wav", "A");
        theirs.DateAdded = Years;
        var desktop = NewDevice();
        desktop.AddFile("a.wav", "A");
        desktop.Scan();

        await desktop.SyncAsync(server);

        Assert.Equal(Years, desktop.Single("A").DateAdded);
        Assert.Equal(Years, theirs.DateAdded);
    }

    // A listener's copy mirrors the library it is a guest in.
    [Fact]
    public async Task A_listeners_older_date_added_changes_nothing_on_the_server()
    {
        var server = NewServer(callerIsAdmin: false);
        var theirs = ServerFile(server, "a.wav", "A");
        var scanned = theirs.DateAdded;
        var phone = NewDevice();
        phone.AddFile("a.wav", "A");
        phone.Scan();
        phone.Single("A").DateAdded = Years;

        await phone.SyncAsync(server);

        Assert.Equal(scanned, theirs.DateAdded);
        Assert.Equal(scanned, phone.Single("A").DateAdded);
    }

    // ── A paired device's own sources: Music.app, and Flower's folder ─────
    //
    // See docs/SYNC-PLAN.md, "A paired device has two sources of files, and no
    // folders".

    [Fact]
    public async Task A_new_song_in_MusicApp_goes_up_to_the_server_from_an_admin_device_that_takes_them_in()
    {
        var server = NewServer();
        var mac = NewDevice(pairedSources: true);
        mac.PairWith(server, addSongsFromMusicApp: true);
        mac.AddToMusicApp("Beirut/The Rip Tide/01 A Candle's Fire.wav", "A Candle's Fire");
        mac.Scan();

        var summary = await mac.SyncAsync(server);

        Assert.Equal(1, summary.Uploaded);
        Assert.True(File.Exists(ServerPath(server, "Beirut/The Rip Tide/01 A Candle's Fire.wav")));
        Assert.Equal(["A Candle's Fire"], server.Library.Tracks.Select(t => t.Title));
    }

    [Fact]
    public void MusicApps_songs_are_not_taken_in_with_the_switch_off()
    {
        var server = NewServer();
        var mac = NewDevice(pairedSources: true);
        mac.PairWith(server, addSongsFromMusicApp: false);
        mac.AddToMusicApp("a.wav", "A");

        mac.Scan();

        Assert.Empty(mac.Library.Tracks);
    }

    // Music.app deletes files of its own accord - Optimize Storage, Remove
    // Download - so a file gone from its folder takes the song off this device
    // and nowhere else. The device streams it from then on.
    [Fact]
    public async Task A_file_gone_from_MusicApp_drops_it_from_this_device_and_leaves_the_server_alone()
    {
        var server = NewServer();
        var mac = NewDevice(pairedSources: true);
        mac.PairWith(server, addSongsFromMusicApp: true);
        mac.AddToMusicApp("keep.wav", "Keep");
        mac.AddToMusicApp("album/gone.wav", "Gone");
        mac.Scan();
        await mac.SyncAsync(server);
        Assert.Equal(2, server.Library.Tracks.Count);

        File.Delete(mac.MusicAppPathOf("album/gone.wav"));
        mac.Scan();
        await mac.SyncAsync(server);

        Assert.Equal(["Gone", "Keep"], server.Library.Tracks.Select(t => t.Title).Order());
        Assert.True(File.Exists(ServerPath(server, "album/gone.wav")));
        Assert.Empty(server.Library.RemovedTracks);

        var gone = mac.Single("Gone");
        Assert.Null(gone.Path);
        Assert.Equal(server.Library.Tracks.Single(t => t.Title == "Gone").Id.ToKey(), gone.OriginTrackId);
    }

    [Fact]
    public async Task Only_the_music_in_MusicApps_media_folder_is_taken_in()
    {
        var server = NewServer();
        var mac = NewDevice(pairedSources: true);
        mac.PairWith(server, addSongsFromMusicApp: true);
        mac.AddToMusicApp("Artist/Album/song.wav", "Song");
        // Music.app moves these into Music as it takes them in; sent from
        // here they would go up twice.
        TaggedAudioFile.Create(Path.Combine(mac.MediaFolder, "Automatically Add to Music.localized"), "pending.wav", "Pending");
        TaggedAudioFile.Create(Path.Combine(mac.MediaFolder, "Podcasts"), "Show/episode.wav", "Episode");
        File.WriteAllBytes(mac.MusicAppPathOf("Artist/Album/protected.m4p"), [0, 0, 0, 0x20, (byte)'f', (byte)'t', (byte)'y', (byte)'p']);

        mac.Scan();
        await mac.SyncAsync(server);

        Assert.Equal(["Song"], mac.Library.Tracks.Select(t => t.Title));
        Assert.Equal(["Song"], server.Library.Tracks.Select(t => t.Title));
    }

    [Fact]
    public async Task A_song_dropped_on_a_paired_device_goes_to_Flowers_folder_up_to_the_server_and_then_is_a_download()
    {
        var server = NewServer();
        var mac = NewDevice(pairedSources: true);
        mac.PairWith(server);
        var outside = TaggedAudioFile.Create(DataDirectory, "Desktop/new.wav", "New", artist: "Grouper", album: "Shade");

        await mac.DropAsync(outside);
        Assert.Equal(mac.FlowerPathOf("Grouper/Shade/new.wav"), mac.Single("New").Path);
        Assert.False(mac.Single("New").IsLocallyDownloaded);

        var summary = await mac.SyncAsync(server);

        Assert.Equal(1, summary.Uploaded);
        Assert.True(File.Exists(ServerPath(server, "Grouper/Shade/new.wav")));
        // The server's song now, lent to this device.
        Assert.True(mac.Single("New").IsLocallyDownloaded);

        // So deleting it frees the space and takes the song from nobody.
        File.Delete(mac.FlowerPathOf("Grouper/Shade/new.wav"));
        mac.Scan();
        await mac.SyncAsync(server);

        Assert.Equal(["New"], server.Library.Tracks.Select(t => t.Title));
        Assert.Empty(server.Library.RemovedTracks);
    }

    // The server already had it: nothing goes up, and the copy is lent all the
    // same - or deleting it would take the server's song away.
    [Fact]
    public async Task A_dropped_song_the_server_already_has_is_lent_without_being_uploaded()
    {
        var server = NewServer();
        ServerFile(server, "Grouper/Shade/new.wav", "New");
        var mac = NewDevice(pairedSources: true);
        mac.PairWith(server);
        var outside = TaggedAudioFile.Create(DataDirectory, "Desktop/new.wav", "New");

        await mac.DropAsync(outside);
        var begun = UploadsBegun(server);
        await mac.SyncAsync(server);

        Assert.Equal(begun, UploadsBegun(server));
        var mine = mac.Single("New");
        Assert.NotNull(mine.Path);
        Assert.True(mine.IsLocallyDownloaded);
    }

    // A guest uploads nothing, so what it drops stays its own and goes nowhere.
    [Fact]
    public async Task A_guests_dropped_song_stays_on_the_guest()
    {
        var server = NewServer(callerIsAdmin: false);
        var phone = NewDevice(pairedSources: true);
        phone.PairWith(server);
        var outside = TaggedAudioFile.Create(DataDirectory, "Desktop/mine.wav", "Mine");

        await phone.DropAsync(outside);
        var summary = await phone.SyncAsync(server);

        Assert.Equal(0, summary.Uploaded);
        Assert.Equal(0, UploadsBegun(server));
        Assert.Empty(server.Library.Tracks);
        var mine = phone.Single("Mine");
        Assert.NotNull(mine.Path);
        Assert.False(mine.IsLocallyDownloaded);
    }

    // ── An edit carries only what was edited ─────────────────────────────

    private static void WriteExtraTags(string path, string comment)
    {
        using var file = TagLib.File.Create(path);
        file.Tag.Comment = comment;
        file.Tag.Lyrics = "La la la";
        file.Tag.Genres = ["Rock", "Jazz"];
        file.Save();
    }

    // The catalog leaves these out for a song nobody has edited, so a phone
    // that only streams it holds blanks, which must not reach any file.
    [Fact]
    public async Task Retitling_a_streamed_song_leaves_its_other_tags_in_every_file()
    {
        var server = NewServer();
        var desktop = NewDevice();
        desktop.AddFile("song.wav", "Teh Song");
        WriteExtraTags(desktop.PathOf("song.wav"), "A note");
        desktop.Scan();
        await desktop.SyncAsync(server);
        var phone = NewDevice();
        await phone.SyncAsync(server);
        Assert.Null(phone.Single("Teh Song").Path);

        phone.EditTitle("Teh Song", "The Song");
        await phone.SyncAsync(server);
        await desktop.SyncAsync(server);

        foreach (var path in new[] { ServerPath(server, "song.wav"), desktop.PathOf("song.wav") })
        {
            using var file = TagLib.File.Create(path);
            Assert.Equal("The Song", file.Tag.Title);
            Assert.Equal("A note", file.Tag.Comment);
            Assert.Equal("La la la", file.Tag.Lyrics);
            Assert.Equal(["Rock", "Jazz"], file.Tag.Genres);
        }
    }

    // Tags nobody edited are each file's own, even where the server's differ.
    [Fact]
    public async Task A_device_takes_the_edited_tag_and_keeps_the_rest_of_its_own_file()
    {
        var server = NewServer();
        var desktop = NewDevice();
        var laptop = NewDevice();
        desktop.AddFile("song.wav", "Teh Song");
        WriteExtraTags(desktop.PathOf("song.wav"), "The desktop's");
        laptop.AddFile("song.wav", "Teh Song");
        WriteExtraTags(laptop.PathOf("song.wav"), "The laptop's");
        desktop.Scan();
        laptop.Scan();
        await desktop.SyncAsync(server);
        await laptop.SyncAsync(server);

        desktop.EditTitle("Teh Song", "The Song");
        await desktop.SyncAsync(server);
        await laptop.SyncAsync(server);

        Assert.Equal("The Song", laptop.Single("The Song").Title);
        Assert.Equal("The laptop's", laptop.Single("The Song").Comment);
        using var file = TagLib.File.Create(laptop.PathOf("song.wav"));
        Assert.Equal("The Song", file.Tag.Title);
        Assert.Equal("The laptop's", file.Tag.Comment);
    }

    // ── Whose file a new version may replace ─────────────────────────────

    // Matched to the server's song only by its tags: it is this listener's
    // own rip, and possibly the only copy of it.
    [Fact]
    public async Task A_new_version_does_not_replace_a_listeners_own_file()
    {
        var server = NewServer();
        var desktop = NewDevice();
        desktop.AddFile("song.wav", "Song", seed: 1);
        desktop.Scan();
        await desktop.SyncAsync(server);
        var guest = NewDevice();
        guest.AddFile("my rip.wav", "Song", seed: 9);
        guest.Scan();
        server.CallerIsAdmin = false;
        await guest.SyncAsync(server);
        var own = File.ReadAllBytes(guest.PathOf("my rip.wav"));
        server.CallerIsAdmin = true;

        desktop.AddFile("song.wav", "Song", seed: 2);
        desktop.Scan();
        await desktop.SyncAsync(server);
        server.CallerIsAdmin = false;
        await guest.SyncAsync(server);

        Assert.Equal(own, File.ReadAllBytes(guest.PathOf("my rip.wav")));
    }

    // ── A better file, of another kind ───────────────────────────────────

    private static readonly TimeSpan Length = TimeSpan.FromSeconds(6);

    // A server and an owner's desktop holding the same MP3, and another device
    // that downloaded it.
    private async Task<(SimulatedFlowerServer Server, Device Desktop, Device Phone)> WithMp3Async()
    {
        var server = NewServer();
        var desktop = NewDevice();
        SyntheticMp3.Create(desktop.MusicFolder, "Artist/song.mp3", "Song", Length);
        desktop.Scan();
        await desktop.SyncAsync(server);

        var phone = NewDevice();
        await phone.SyncAsync(server);
        var copy = phone.PathOf("Artist/song.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
        File.Copy(desktop.PathOf("Artist/song.mp3"), copy);
        phone.Single("Song").Path = copy;
        phone.Single("Song").IsLocallyDownloaded = true;
        return (server, desktop, phone);
    }

    private static void SwapForWav(Device device, TimeSpan duration, byte seed = 1)
    {
        File.Delete(device.PathOf("Artist/song.mp3"));
        TaggedAudioFile.Create(device.MusicFolder, "Artist/song.wav", "Song", seed: seed, duration: duration);
        device.Scan();
    }

    // Not the same second: an MP3's length and a lossless file's of one master
    // often round differently.
    [Theory]
    [InlineData(0)]
    [InlineData(1400)]
    public async Task A_better_file_put_in_place_of_a_worse_one_reaches_the_server_and_every_copy(int milliseconds)
    {
        var (server, desktop, phone) = await WithMp3Async();
        var id = server.Library.Tracks.Single().Id;
        server.Library.Tracks.Single().PlayCount = 5;

        SwapForWav(desktop, Length + TimeSpan.FromMilliseconds(milliseconds));
        await desktop.SyncAsync(server);
        await phone.SyncAsync(server);

        var wav = File.ReadAllBytes(desktop.PathOf("Artist/song.wav"));
        var onServer = Assert.Single(server.Library.Tracks);
        Assert.Equal(id, onServer.Id);
        Assert.Equal(5, onServer.PlayCount);
        Assert.Equal(ServerPath(server, "Artist/song.wav"), onServer.Path);
        Assert.Equal(wav, File.ReadAllBytes(onServer.Path!));
        Assert.Single(server.Library.ReplacedFiles);
        Assert.Empty(server.Library.RemovedTracks);

        Assert.Equal(id.ToKey(), Assert.Single(desktop.Library.Tracks).OriginTrackId);
        var copy = Assert.Single(phone.Library.Tracks);
        Assert.Equal(phone.PathOf("Artist/song.wav"), copy.Path);
        Assert.True(copy.IsLocallyDownloaded);
        Assert.Equal(wav, File.ReadAllBytes(copy.Path!));
        Assert.False(File.Exists(phone.PathOf("Artist/song.mp3")));
        // A download's old version is the server's to keep.
        Assert.Empty(phone.Library.ReplacedFiles);

        var begun = UploadsBegun(server);
        await desktop.SyncAsync(server);
        Assert.Equal(begun, UploadsBegun(server));
    }

    [Fact]
    public async Task A_second_version_kept_beside_the_first_is_a_song_of_its_own()
    {
        var (server, desktop, _) = await WithMp3Async();

        TaggedAudioFile.Create(desktop.MusicFolder, "Artist/song.wav", "Song", duration: Length + TimeSpan.FromSeconds(1));
        desktop.Scan();
        await desktop.SyncAsync(server);

        Assert.Equal(2, server.Library.Tracks.Count);
        Assert.Empty(server.Library.ReplacedFiles);
    }

    [Fact]
    public async Task An_edit_of_another_length_in_a_files_place_is_a_song_of_its_own()
    {
        var (_, desktop, _) = await WithMp3Async();
        var id = desktop.Single("Song").Id;

        SwapForWav(desktop, Length + TimeSpan.FromSeconds(20));

        Assert.NotEqual(id, desktop.Library.Tracks.Single().Id);
    }

    // An owner converting their own music to save space must not cost the
    // server its good files, or be asked about it at every sync.
    [Fact]
    public async Task A_worse_file_put_in_place_of_a_better_one_stays_on_the_device()
    {
        var server = NewServer();
        var desktop = NewDevice();
        TaggedAudioFile.Create(desktop.MusicFolder, "song.wav", "Song", duration: Length);
        desktop.Scan();
        await desktop.SyncAsync(server);
        var good = File.ReadAllBytes(ServerPath(server, "song.wav"));

        File.Delete(desktop.PathOf("song.wav"));
        SyntheticMp3.Create(desktop.MusicFolder, "song.mp3", "Song", Length);
        desktop.Scan();
        await desktop.SyncAsync(server);

        Assert.Equal(good, File.ReadAllBytes(server.Library.Tracks.Single().Path!));
        Assert.Equal(desktop.PathOf("song.mp3"), desktop.Single("Song").Path);

        var begun = UploadsBegun(server);
        desktop.Scan();
        await desktop.SyncAsync(server);
        Assert.Equal(begun, UploadsBegun(server));
        Assert.True(File.Exists(desktop.PathOf("song.mp3")));
    }

    // UF-26, end to end.
    [Fact]
    public async Task A_file_damaged_on_one_device_never_reaches_the_server_until_it_is_repaired()
    {
        var server = NewServer();
        var desktop = NewDevice();
        TaggedAudioFile.Create(desktop.MusicFolder, "song.wav", "Song", duration: Length);
        desktop.Scan();
        await desktop.SyncAsync(server);
        var good = File.ReadAllBytes(ServerPath(server, "song.wav"));

        File.WriteAllBytes(desktop.PathOf("song.wav"), good[..(good.Length / 2)]);
        desktop.Scan();
        await desktop.SyncAsync(server);

        Assert.Equal(good, File.ReadAllBytes(ServerPath(server, "song.wav")));
        // Half a WAV has lost its tags, which are at its end.
        Assert.Equal(["song"], desktop.CutShortTitles);

        TaggedAudioFile.Create(desktop.MusicFolder, "song.wav", "Song", seed: 2, duration: Length);
        desktop.Scan();
        await desktop.SyncAsync(server);

        Assert.Equal(File.ReadAllBytes(desktop.PathOf("song.wav")), File.ReadAllBytes(ServerPath(server, "song.wav")));
        Assert.Empty(desktop.CutShortTitles);
    }

    // The owner's other computer, with a file of its own: kept in step, and
    // what it had is set aside rather than lost.
    [Fact]
    public async Task An_owners_own_copy_follows_and_its_old_file_is_kept()
    {
        var (server, desktop, _) = await WithMp3Async();
        var laptop = NewDevice();
        SyntheticMp3.Create(laptop.MusicFolder, "Artist/song.mp3", "Song", Length);
        laptop.Scan();
        await laptop.SyncAsync(server);
        var old = File.ReadAllBytes(laptop.PathOf("Artist/song.mp3"));

        SwapForWav(desktop, Length);
        await desktop.SyncAsync(server);
        await laptop.SyncAsync(server);

        Assert.Equal(laptop.PathOf("Artist/song.wav"), laptop.Library.Tracks.Single().Path);
        Assert.Equal(old, File.ReadAllBytes(Assert.Single(laptop.Library.ReplacedFiles).Path));

        // Having been handed it is not having changed it.
        var begun = UploadsBegun(server);
        laptop.Scan();
        await laptop.SyncAsync(server);
        Assert.Equal(begun, UploadsBegun(server));
        Assert.Single(laptop.Library.Tracks);
    }

    [Fact]
    public async Task A_replacement_undone_on_the_server_reaches_every_copy()
    {
        var (server, desktop, phone) = await WithMp3Async();
        var mp3 = File.ReadAllBytes(desktop.PathOf("Artist/song.mp3"));
        SwapForWav(desktop, Length);
        await desktop.SyncAsync(server);
        await phone.SyncAsync(server);

        Assert.True((await server.RestoreReplacedAsync(server.Library.ReplacedFiles.Single().Path)).Succeeded);
        await phone.SyncAsync(server);

        Assert.Equal(phone.PathOf("Artist/song.mp3"), phone.Library.Tracks.Single().Path);
        Assert.Equal(mp3, File.ReadAllBytes(phone.PathOf("Artist/song.mp3")));
    }

    // A copy whose new name is somebody else's file keeps the version it has.
    [Fact]
    public async Task A_new_version_never_lands_on_a_file_the_library_does_not_know()
    {
        var (server, desktop, phone) = await WithMp3Async();
        File.WriteAllText(phone.PathOf("Artist/song.wav"), "somebody else's");

        SwapForWav(desktop, Length);
        await desktop.SyncAsync(server);
        await phone.SyncAsync(server);

        Assert.Equal("somebody else's", File.ReadAllText(phone.PathOf("Artist/song.wav")));
        Assert.Equal(phone.PathOf("Artist/song.mp3"), phone.Library.Tracks.Single().Path);
        Assert.True(File.Exists(phone.PathOf("Artist/song.mp3")));
    }

    // A download replaced by hand in Flower's folder is this device's file
    // until the server has it, and the server's song again after.
    [Fact]
    public async Task A_lent_song_replaced_by_hand_goes_up_and_is_lent_again()
    {
        var server = NewServer();
        var desktop = NewDevice(pairedSources: true);
        desktop.PairWith(server);
        await desktop.DropAsync(SyntheticMp3.Create(Path.Combine(DataDirectory, "dropped"), "song.mp3", "Song", Length));
        await desktop.SyncAsync(server);
        Assert.True(desktop.Single("Song").IsLocallyDownloaded);
        var mp3 = desktop.Single("Song").Path!;
        desktop.Library.UsePathRules(PathRules.For([desktop.FlowerFolderPath]));

        File.Delete(mp3);
        var wav = TaggedAudioFile.Create(Path.GetDirectoryName(mp3)!, "song.wav", "Song", duration: Length);
        desktop.Scan();
        await desktop.SyncAsync(server);

        Assert.Equal(File.ReadAllBytes(wav), File.ReadAllBytes(server.Library.Tracks.Single().Path!));
        Assert.True(Assert.Single(desktop.Library.Tracks).IsLocallyDownloaded);
    }

    // Replace File… over a song this device only streams.
    [Fact]
    public async Task A_file_added_to_a_streamed_album_becomes_a_song_of_the_servers()
    {
        var server = NewServer();
        var laptop = NewDevice();
        ServerFile(server, "Artist/Album/song.wav", "Song");
        await laptop.SyncAsync(server);
        var chosen = TaggedAudioFile.Create(Path.Combine(DataDirectory, "chosen"), "bonus.wav", "Bonus", seed: 5);

        await laptop.AddAsync(server, "Artist/Album/bonus.wav", chosen);
        await laptop.SyncAsync(server);

        Assert.True(File.Exists(ServerPath(server, "Artist/Album/bonus.wav")));
        Assert.Null(laptop.Single("Bonus").Path);
        Assert.Equal(2, server.Library.Tracks.Count);

        // Asked again, as after a lost answer, it is the same song.
        await laptop.AddAsync(server, "Artist/Album/bonus.wav", chosen);
        Assert.Equal(2, server.Library.Tracks.Count);
    }

    [Fact]
    public async Task A_file_chosen_for_a_streamed_song_becomes_the_servers_and_every_copys()
    {
        var (server, _, phone) = await WithMp3Async();
        var laptop = NewDevice();
        await laptop.SyncAsync(server);
        Assert.Null(laptop.Single("Song").Path);
        var chosen = TaggedAudioFile.Create(Path.Combine(DataDirectory, "chosen"), "track 1.wav", "track 1", duration: Length);

        await laptop.ReplaceAsync(server, "Song", chosen, keepTags: true);
        await laptop.SyncAsync(server);
        await phone.SyncAsync(server);

        Assert.Equal(ServerPath(server, "Artist/song.wav"), server.Library.Tracks.Single().Path);
        Assert.Equal("Song", server.Library.Tracks.Single().Title);
        Assert.Null(laptop.Single("Song").Path);
        Assert.Equal("wav", laptop.Single("Song").OriginFileExtension);
        Assert.Equal(phone.PathOf("Artist/song.wav"), phone.Single("Song").Path);
        Assert.True(File.Exists(chosen));
    }

    // Found by the server's own scan: somebody put the better file on the NAS.
    [Fact]
    public async Task A_file_replaced_on_the_servers_own_disk_reaches_every_copy()
    {
        var (server, _, phone) = await WithMp3Async();
        File.Delete(ServerPath(server, "Artist/song.mp3"));
        var wav = TaggedAudioFile.Create(server.MusicFolder!, "Artist/song.wav", "Song", duration: Length);
        server.Library.UpdateTracks(new Importer.Importer(NullLogger<Importer.Importer>.Instance).Import([server.MusicFolder!]));

        await phone.SyncAsync(server);

        Assert.Equal(File.ReadAllBytes(wav), File.ReadAllBytes(phone.PathOf("Artist/song.wav")));
    }

    [Fact]
    public async Task A_new_version_this_device_cannot_read_leaves_its_copy_in_place()
    {
        var server = NewServer();
        var desktop = NewDevice();
        desktop.AddFile("song.wav", "Song", seed: 1);
        desktop.Scan();
        await desktop.SyncAsync(server);
        var phone = NewDevice();
        await phone.SyncAsync(server);
        phone.AddFile("downloads/song.wav", "Song", seed: 1);
        phone.Single("Song").Path = phone.PathOf("downloads/song.wav");
        phone.Single("Song").IsLocallyDownloaded = true;
        var before = File.ReadAllBytes(phone.PathOf("downloads/song.wav"));

        desktop.AddFile("song.wav", "Song", seed: 2);
        desktop.Scan();
        await desktop.SyncAsync(server);
        var noise = new byte[5000];
        Random.Shared.NextBytes(noise);
        File.WriteAllBytes(ServerPath(server, "song.wav"), noise);
        await phone.SyncAsync(server);

        Assert.Equal(before, File.ReadAllBytes(phone.PathOf("downloads/song.wav")));
        Assert.Equal(["song.wav"], Directory.EnumerateFiles(phone.PathOf("downloads")).Select(Path.GetFileName));
    }
}
