using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Microsoft.Extensions.Logging.Abstractions;

using Flower.Models;
using Flower.Persistence.Sql;
using Flower.Services;
using Flower.Tests.TestSupport;

namespace Flower.Tests.MusicLibrary;

// Library.RemoveTracks and LibraryRemoval on their own, against a real
// database - what "Remove from Library" leaves behind on one device,
// whichever host it is. The sync half (the server removing too) is in
// SyncScenarioTests.
public class LibraryRemovalTests : PinnedDataDirectory
{
    private static Track File(string path, string title) => new()
    {
        Path = path, Title = title, Artists = "Artist", Album = "Album", Duration = TimeSpan.FromSeconds(100),
    };

    // A music folder that ignores case, as a Mac's and a Windows machine's
    // do, stated rather than left to the platform: on Linux the platform's
    // rule respects it, and the tests that spell one file two ways are about
    // the removal being remembered, which has to hold on every OS. Both rules
    // are in PathCaseTests.
    private static readonly PathRules MusicIgnoresCase = new([("/music", true)]);

    private (Library Library, TrackRepository Repository) Open(string dbPath, List<Track>? seed = null, PathRules? rules = null)
    {
        var repository = new TrackRepository(new FlowerDb(dbPath));
        if (seed != null)
            repository.ReplaceAll(seed);
        var library = new Library(repository.LoadAll(), NullLogger<Library>.Instance, repository, null, repository, repository);
        if (rules != null)
            library.UsePathRules(rules);
        return (library, repository);
    }

    // The record of a removed song has to outlive the process, or it is only
    // good for a file that returns before the next restart - and the case it
    // exists for is a music folder that was missing when the server started.
    [Fact]
    public void A_song_that_went_missing_is_still_on_record_after_a_restart_and_comes_back_as_itself()
    {
        var dbPath = Path.Combine(DataDirectory, "flower.db");
        var added = new DateTimeOffset(2017, 2, 3, 4, 5, 6, TimeSpan.Zero);
        var original = File("/music/a.mp3", "A");
        original.DateAdded = added;
        original.PlayCount = 11;
        original.Starred = true;
        original.RemotePlayCounts["phone"] = 3;
        original.OriginDeviceFingerprint = "server";
        original.OriginTrackId = "s1";
        var (library, _) = Open(dbPath, [original]);

        library.UpdateTracks([]);
        var (restarted, repository) = Open(dbPath);

        var onRecord = Assert.Single(restarted.RemovedTracks);
        Assert.True(onRecord.OwedToOrigin);
        Assert.Equal("s1", onRecord.Track.OriginTrackId);

        restarted.UpdateTracks([File("/music/a.mp3", "A")]);

        var back = Assert.Single(repository.LoadAll());
        Assert.Equal(original.Id, back.Id);
        Assert.Equal(added, back.DateAdded);
        Assert.Equal(11, back.PlayCount);
        Assert.True(back.Starred);
        Assert.Equal(3, back.RemotePlayCounts["phone"]);
        Assert.Empty(repository.LoadRemovedTracks());
    }

    [Fact]
    public void Settling_what_was_owed_to_the_server_survives_a_restart()
    {
        var dbPath = Path.Combine(DataDirectory, "flower.db");
        var original = File("/music/a.mp3", "A");
        original.OriginDeviceFingerprint = "server";
        original.OriginTrackId = "s1";
        var (library, _) = Open(dbPath, [original]);
        library.UpdateTracks([]);

        library.SettleRemovedTracks([original.Id]);
        var (restarted, _) = Open(dbPath);

        Assert.False(Assert.Single(restarted.RemovedTracks).OwedToOrigin);
    }

    // "The server had this and dropped it" has to be remembered for as long as
    // the file is, or the next launch offers the song straight back.
    [Fact]
    public void A_copy_the_server_withdrew_is_still_marked_as_one_after_a_restart()
    {
        var dbPath = Path.Combine(DataDirectory, "flower.db");
        var (library, _) = Open(dbPath, [File("/music/a.mp3", "A")]);
        library.MergeSyncedTracks("server", [new Track
        {
            Title = "A", Artists = "Artist", Album = "Album", Duration = TimeSpan.FromSeconds(100),
            OriginDeviceFingerprint = "server", OriginTrackId = "s1",
        }]);
        library.MergeSyncedTracks("server", []);

        var (restarted, _) = Open(dbPath);

        Assert.True(Assert.Single(restarted.Tracks).WithdrawnByOrigin);
    }

    [Fact]
    public void A_file_removed_and_kept_stays_out_of_rescans_after_a_restart()
    {
        var dbPath = Path.Combine(DataDirectory, "flower.db");
        var (library, _) = Open(dbPath, [File("/music/a.mp3", "A"), File("/music/b.mp3", "B")], MusicIgnoresCase);

        LibraryRemoval.Remove(library, [library.Tracks.Single(t => t.Title == "B")], deleteFiles: false, NullLogger.Instance);
        var (restarted, repository) = Open(dbPath, rules: MusicIgnoresCase);
        restarted.UpdateTracks([File("/music/a.mp3", "A"), File("/music/B.MP3", "B")]);

        Assert.Equal(["A"], restarted.Tracks.Select(t => t.Title));
        Assert.Equal(["A"], repository.LoadAll().Select(t => t.Title));
    }

    [Fact]
    public void Removing_a_track_takes_it_out_of_ordinary_playlists_as_an_edit_and_leaves_smart_ones_to_re_evaluate()
    {
        var a = File("/music/a.mp3", "A");
        var b = File("/music/b.mp3", "B");
        var library = new Library([a, b]);
        var ordinary = new Playlist(Guid.NewGuid(), "Mix", [a, b], DateTimeOffset.UtcNow.AddDays(-1));
        var smart = new Playlist(Guid.NewGuid(), "Smart", [a, b], DateTimeOffset.UtcNow.AddDays(-1),
            rules: SmartPlaylistRules.MatchAll());
        library.AddPlaylist(ordinary);
        library.AddPlaylist(smart);
        var smartStamp = smart.UpdatedAt;

        library.RemoveTracks([b], []);

        Assert.Equal(["A"], ordinary.Tracks.Select(t => t.Title));
        Assert.True(ordinary.UpdatedAt > DateTimeOffset.UtcNow.AddMinutes(-1));
        Assert.Equal(smartStamp, smart.UpdatedAt);
    }

    [Fact]
    public void Deleting_the_files_moves_them_to_the_trash_and_does_not_need_to_exclude_them()
    {
        var path = Path.Combine(DataDirectory, "song.mp3");
        System.IO.File.WriteAllBytes(path, [1, 2, 3]);
        var (library, repository) = Open(Path.Combine(DataDirectory, "flower.db"), [File(path, "Song")]);

        var result = LibraryRemoval.Remove(library, library.Tracks.ToList(), deleteFiles: true, NullLogger.Instance);

        Assert.Equal(1, result.FilesTrashed);
        Assert.Equal(0, result.FilesDeleted);
        Assert.False(System.IO.File.Exists(path));
        Assert.Empty(library.Tracks);
        Assert.Empty(repository.LoadExcludedPaths().Select(e => e.Path));
    }

    // A platform with no trash - a phone - deletes outright, and says so.
    [Fact]
    public void Where_there_is_no_trash_the_files_are_deleted_for_good()
    {
        var path = Path.Combine(DataDirectory, "song.mp3");
        System.IO.File.WriteAllBytes(path, [1, 2, 3]);
        var library = new Library([File(path, "Song")]);
        var previous = FileTrash.OverrideForThisFlow;
        FileTrash.OverrideForThisFlow = _ => false;
        try
        {
            var result = LibraryRemoval.Remove(library, library.Tracks.ToList(), deleteFiles: true, NullLogger.Instance);

            Assert.Equal(0, result.FilesTrashed);
            Assert.Equal(1, result.FilesDeleted);
            Assert.False(System.IO.File.Exists(path));
        }
        finally
        {
            FileTrash.OverrideForThisFlow = previous;
        }
    }

    // A file the trash refuses - a read-only mount - is left where it is,
    // reported, and kept out of scans so the removal still holds.
    [Fact]
    public void A_file_that_cannot_be_trashed_stays_out_of_the_library()
    {
        var path = Path.Combine(DataDirectory, "song.mp3");
        System.IO.File.WriteAllBytes(path, [1, 2, 3]);
        var library = new Library([File(path, "Song")]);
        var previous = FileTrash.OverrideForThisFlow;
        FileTrash.OverrideForThisFlow = _ => throw new IOException("Read-only file system");
        try
        {
            var result = LibraryRemoval.Remove(library, library.Tracks.ToList(), deleteFiles: true, NullLogger.Instance);
            library.UpdateTracks([File(path, "Song")]);

            Assert.Equal([path], result.FilesNotDeleted);
            Assert.True(System.IO.File.Exists(path));
            Assert.Empty(library.Tracks);
        }
        finally
        {
            FileTrash.OverrideForThisFlow = previous;
        }
    }

    // Settings' Restore: off the list, and the next scan brings the song back -
    // across a restart, since the list is in the database.
    [Fact]
    public void A_restored_file_comes_back_with_the_next_scan_and_stays_restored_after_a_restart()
    {
        var dbPath = Path.Combine(DataDirectory, "flower.db");
        var (library, _) = Open(dbPath, [File("/music/a.mp3", "A"), File("/music/b.mp3", "B")], MusicIgnoresCase);
        LibraryRemoval.Remove(library, [library.Tracks.Single(t => t.Title == "B")], deleteFiles: false, NullLogger.Instance);
        Assert.Equal(["/music/b.mp3"], library.ExcludedPaths.Select(e => e.Path));

        Assert.Equal(1, library.RestoreExcludedPaths(["/music/B.MP3"]));
        var (restarted, repository) = Open(dbPath, rules: MusicIgnoresCase);
        restarted.UpdateTracks([File("/music/a.mp3", "A"), File("/music/b.mp3", "B")]);

        Assert.Empty(restarted.ExcludedPaths);
        Assert.Empty(repository.LoadExcludedPaths());
        Assert.Equal(["A", "B"], restarted.Tracks.Select(t => t.Title).Order());
    }

    // UF-59: Restore brought the song back with its id, but removal had
    // deleted its playlist rows and nothing kept them.
    [Fact]
    public void A_restored_song_is_back_in_its_playlists_where_it_stood_as_the_same_entries()
    {
        var a = File("/music/a.mp3", "A");
        var b = File("/music/b.mp3", "B");
        var c = File("/music/c.mp3", "C");
        var library = new Library([a, b, c]);
        var mix = new Playlist(Guid.NewGuid(), "Mix", [a, b, c, b], DateTimeOffset.UtcNow.AddDays(-1));
        library.AddPlaylist(mix);
        var before = mix.Entries.Select(e => e.EntryId).ToList();

        LibraryRemoval.Remove(library, [b], deleteFiles: false, NullLogger.Instance);
        Assert.Equal(["A", "C"], mix.Tracks.Select(t => t.Title));
        library.RestoreExcludedPaths(["/music/b.mp3"]);
        library.UpdateTracks([File("/music/a.mp3", "A"), File("/music/b.mp3", "B"), File("/music/c.mp3", "C")]);

        Assert.Equal(["A", "B", "C", "B"], mix.Tracks.Select(t => t.Title));
        Assert.Equal(before, mix.Entries.Select(e => e.EntryId));
        Assert.All(mix.Tracks, t => Assert.Contains(t, library.Tracks));
    }

    [Fact]
    public void Where_a_removed_song_stood_in_playlists_is_still_on_record_after_a_restart()
    {
        var dbPath = Path.Combine(DataDirectory, "flower.db");
        var (library, _) = Open(dbPath, [File("/music/a.mp3", "A"), File("/music/b.mp3", "B")]);
        var mix = new Playlist(Guid.NewGuid(), "Mix", [.. library.Tracks], DateTimeOffset.UtcNow.AddDays(-1));
        library.AddPlaylist(mix);
        var entry = mix.Entries[1];

        library.RemoveTracks([entry.Track!], ["/music/b.mp3"]);
        var (_, repository) = Open(dbPath);

        var place = Assert.Single(Assert.Single(repository.LoadRemovedTracks()).PlaylistPlaces!);
        Assert.Equal(new PlaylistPlace(mix.Id, entry.EntryId, 1), place);
    }

    // UF-60: exclusions were by path alone, so a new rip saved where a
    // removed song was kept on disk was left out of every scan.
    [Fact]
    public void A_different_file_saved_at_a_removed_songs_path_is_found_by_the_next_scan()
    {
        var music = Path.Combine(DataDirectory, "music");
        var path = TaggedAudioFile.Create(music, "song.wav", "Old Rip", seed: 1);
        var importer = new Flower.Importer.Importer(NullLogger<Flower.Importer.Importer>.Instance);
        var (library, repository) = Open(Path.Combine(DataDirectory, "flower.db"));
        library.UpdateTracks(importer.Import([music]));
        LibraryRemoval.Remove(library, [library.Tracks.Single()], deleteFiles: false, NullLogger.Instance);
        library.UpdateTracks(importer.Import([music]));
        Assert.Empty(library.Tracks);

        System.IO.File.Delete(path);
        TaggedAudioFile.Create(music, "song.wav", "New Rip", seed: 2);
        library.UpdateTracks(importer.Import([music]));

        Assert.Equal(["New Rip"], library.Tracks.Select(t => t.Title));
        Assert.Empty(library.ExcludedPaths);
        Assert.Empty(repository.LoadExcludedPaths());
        Assert.False(library.IsExcludedPath(path));
    }

    [Fact]
    public void Restoring_a_path_that_is_not_on_the_list_does_nothing()
    {
        var library = new Library([File("/music/a.mp3", "A")]);

        Assert.Equal(0, library.RestoreExcludedPaths(["/music/a.mp3"]));
    }

    [Fact]
    public void The_list_is_newest_removal_first()
    {
        var library = new Library([File("/music/a.mp3", "A"), File("/music/b.mp3", "B")]);
        library.RemoveTracks([library.Tracks[0]], ["/music/a.mp3"]);
        System.Threading.Thread.Sleep(5);
        library.RemoveTracks([library.Tracks[0]], ["/music/b.mp3"]);

        Assert.Equal(["/music/b.mp3", "/music/a.mp3"], library.ExcludedPaths.Select(e => e.Path));
    }

    // UF-51: a removed song's file gone, and another one at its path since -
    // a better rip of the album - is not the file that was removed, so Delete
    // Files leaves it, after a restart too.
    [Fact]
    public void Deleting_removed_files_leaves_a_different_file_now_at_the_same_path()
    {
        var dbPath = Path.Combine(DataDirectory, "flower.db");
        var music = Path.Combine(DataDirectory, "music");
        var path = TaggedAudioFile.Create(music, "song.wav", "Old rip", seed: 1);
        var (library, _) = Open(dbPath, [File(path, "Old rip")]);
        LibraryRemoval.Remove(library, library.Tracks, deleteFiles: false, NullLogger.Instance);

        System.IO.File.Delete(path);
        TaggedAudioFile.Create(music, "song.wav", "New rip", seed: 9);
        var newRip = System.IO.File.ReadAllBytes(path);
        var (restarted, _) = Open(dbPath);
        var (deleted, notDeleted) = LibraryRemoval.DeleteRemovedFiles(restarted, [path], [music], NullLogger.Instance);

        Assert.Equal((0, 1), (deleted, notDeleted));
        Assert.Equal(newRip, System.IO.File.ReadAllBytes(path));
    }

    // UF-61: a song removed before removals recorded the file has no stamp to
    // compare. Scans take the file at its path for the removed one, and so
    // does Delete Files, rather than leave it undeletable from Flower.
    [Fact]
    public void Deleting_removed_files_deletes_one_removed_before_files_were_recorded()
    {
        var dbPath = Path.Combine(DataDirectory, "flower.db");
        var music = Path.Combine(DataDirectory, "music");
        var path = TaggedAudioFile.Create(music, "song.wav", "Song");
        var (_, repository) = Open(dbPath);
        repository.AddExcludedPaths([new ExcludedPath(path, DateTimeOffset.UtcNow.AddYears(-1))]);

        var (restarted, _) = Open(dbPath);
        var (deleted, notDeleted) = LibraryRemoval.DeleteRemovedFiles(restarted, [path], [music], NullLogger.Instance);

        Assert.Equal((1, 0), (deleted, notDeleted));
        Assert.False(System.IO.File.Exists(path));
        Assert.Empty(restarted.ExcludedPaths);
    }

    // The file that was removed is still the one deleted.
    [Fact]
    public void Deleting_removed_files_deletes_the_removed_file_after_a_restart()
    {
        var dbPath = Path.Combine(DataDirectory, "flower.db");
        var music = Path.Combine(DataDirectory, "music");
        var path = TaggedAudioFile.Create(music, "song.wav", "Song");
        var (library, _) = Open(dbPath, [File(path, "Song")]);
        LibraryRemoval.Remove(library, library.Tracks, deleteFiles: false, NullLogger.Instance);

        var (restarted, _) = Open(dbPath);
        var (deleted, notDeleted) = LibraryRemoval.DeleteRemovedFiles(restarted, [path], [music], NullLogger.Instance);

        Assert.Equal((1, 0), (deleted, notDeleted));
        Assert.False(System.IO.File.Exists(path));
        Assert.Empty(restarted.ExcludedPaths);
    }
}
