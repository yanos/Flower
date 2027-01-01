using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging.Abstractions;

using Flower.Models;
using Flower.Persistence.Sql;
using Flower.Services;
using Flower.Tests.TestSupport;

namespace Flower.Tests.MusicLibrary;

// SongFileReplacer against real files and a real database: what a
// replacement leaves on disk and on record when something else happens to
// the song at the same time, or the process stops halfway.
[Collection("PlatformDataDirectory")]
public sealed class SongFileReplacerTests : PinnedDataDirectory
{
    private readonly Importer.Importer _importer = new(NullLogger<Importer.Importer>.Instance);

    private string Music => Path.Combine(DataDirectory, "music");

    private Library Open()
    {
        var db = new FlowerDb(Path.Combine(DataDirectory, "flower.db"));
        SqliteMigrations.Apply(db);
        var tracks = new TrackRepository(db);
        return new Library(tracks.LoadAll(), NullLogger<Library>.Instance, tracks, null, tracks, tracks, tracks);
    }

    private void Scan(Library library) => library.UpdateTracks(_importer.Import([Music]));

    private SongFileReplacer Replacer(Library library) =>
        new(library, _importer, new FakeAudioProbe(), () => [Music], NullLogger.Instance);

    private static string AudioOf(string path) => new FakeAudioProbe().Decode(path)!.SampleHash;

    // UF-46: a tag save that has copied the old file, and a replacement that
    // lands before the save renames its copy into place. The save must not put
    // the old audio back over the new.
    [Fact]
    public async Task A_tag_save_under_way_does_not_undo_a_replacement()
    {
        var path = TaggedAudioFile.Create(Music, "song.wav", "Song", seed: 1);
        var incoming = TaggedAudioFile.Create(DataDirectory, "incoming.wav", "Song", seed: 9);
        var newAudio = AudioOf(incoming);
        var library = Open();
        Scan(library);

        Task<ReplacementResult>? replacing = null;
        TagFileSave.Edit(path, file =>
        {
            replacing = Task.Run(() => Replacer(library).Replace(
                library.Tracks.Single(), incoming, ".wav", new ReplacementOptions(Confirmed: true)));
            // Long enough for a replacement that does not wait to be done.
            replacing.Wait(TimeSpan.FromMilliseconds(500));
            file.Tag.Title = "Edited";
        });

        Assert.True((await replacing!).Succeeded);
        Assert.Equal(newAudio, AudioOf(path));
        Assert.NotNull(Open().Tracks.Single().FileReplacedAt);
    }

    // UF-58: Restore with the drive away found no file, reported success and
    // dropped the record, leaving the old file with nothing to restore it from.
    [Fact]
    public void Restoring_a_replaced_file_whose_drive_is_away_says_so_and_keeps_it_on_record()
    {
        var path = TaggedAudioFile.Create(Music, "song.wav", "Song", seed: 1);
        var oldAudio = AudioOf(path);
        var incoming = TaggedAudioFile.Create(DataDirectory, "incoming.wav", "Song", seed: 9);
        var library = Open();
        Scan(library);
        Assert.True(Replacer(library).Replace(library.Tracks.Single(), incoming, ".wav", new ReplacementOptions(Confirmed: true)).Succeeded);
        var setAside = library.ReplacedFiles.Single().Path;

        Directory.Move(Music, Music + "-away");
        var whileAway = Replacer(library).Restore(setAside);
        Directory.Move(Music + "-away", Music);

        Assert.False(whileAway.Succeeded);
        Assert.Contains("can't be reached", whileAway.Error);
        Assert.Equal(setAside, library.ReplacedFiles.Single().Path);
        Assert.True(Replacer(library).Restore(setAside).Succeeded);
        Assert.Equal(oldAudio, AudioOf(path));
    }

    [Fact]
    public void Restoring_a_replaced_file_deleted_by_hand_forgets_it()
    {
        var path = TaggedAudioFile.Create(Music, "song.wav", "Song", seed: 1);
        var incoming = TaggedAudioFile.Create(DataDirectory, "incoming.wav", "Song", seed: 9);
        var library = Open();
        Scan(library);
        Replacer(library).Replace(library.Tracks.Single(), incoming, ".wav", new ReplacementOptions(Confirmed: true));
        var setAside = library.ReplacedFiles.Single().Path;

        File.Delete(setAside);

        Assert.True(Replacer(library).Restore(setAside).Succeeded);
        Assert.Empty(library.ReplacedFiles);
    }

    // UF-48: a replacement stopped at any point - the app killed, the phone
    // out of battery - must leave the song a whole file at its path. So the
    // path is never seen empty, from first rename to last.
    [Fact]
    public async Task The_songs_path_never_stands_empty_during_a_replacement()
    {
        var path = TaggedAudioFile.Create(Music, "song.wav", "Song", seed: 1);
        var library = Open();
        Scan(library);
        var replacer = Replacer(library);

        var stop = false;
        var missing = 0;
        var watcher = Task.Run(() =>
        {
            while (!Volatile.Read(ref stop))
            {
                if (!File.Exists(path))
                    Interlocked.Increment(ref missing);
            }
        }, TestContext.Current.CancellationToken);
        for (var i = 0; i < 300; i++)
        {
            var incoming = TaggedAudioFile.Create(DataDirectory, $"incoming-{i}.wav", "Song", seed: (byte)(i % 2 == 0 ? 9 : 1));
            var result = replacer.Replace(library.Tracks.Single(), incoming, ".wav",
                new ReplacementOptions(Confirmed: true, KeepOld: false));
            Assert.True(result.Succeeded, result.Exception?.ToString() ?? result.Error);
        }
        Volatile.Write(ref stop, true);
        await watcher;

        Assert.Equal(0, missing);
    }

    // UF-62: stopped between the swap and setting the old file aside, a
    // replacement left the old file hidden beside the song, on no list. So
    // at every moment, any file kept beside the songs is one on record.
    [Fact]
    public async Task An_old_file_kept_by_a_replacement_is_on_record_from_the_moment_it_is_set_aside()
    {
        var path = TaggedAudioFile.Create(Music, "song.wav", "Song", seed: 1);
        var library = Open();
        Scan(library);
        var replacer = Replacer(library);
        var records = new TrackRepository(new FlowerDb(Path.Combine(DataDirectory, "flower.db")));

        var stop = false;
        var unrecorded = 0;
        var watcher = Task.Run(() =>
        {
            while (!Volatile.Read(ref stop))
            {
                var kept = Directory.EnumerateFiles(Music, "*", SearchOption.AllDirectories)
                    .Where(f => f != path && !TagFileSave.IsLeftover(f)).ToList();
                if (kept.Count == 0)
                    continue;
                var recorded = records.LoadReplacedFiles().Select(r => r.Path).ToHashSet();
                if (kept.Any(f => !recorded.Contains(f)))
                    Interlocked.Increment(ref unrecorded);
            }
        }, TestContext.Current.CancellationToken);
        for (var i = 0; i < 40; i++)
        {
            var incoming = TaggedAudioFile.Create(DataDirectory, $"incoming-{i}.wav", "Song", seed: (byte)(i % 2 == 0 ? 9 : 1));
            Assert.True(replacer.Replace(library.Tracks.Single(), incoming, ".wav",
                new ReplacementOptions(Confirmed: true, KeepTags: true, KeepOld: true)).Succeeded);
        }
        Volatile.Write(ref stop, true);
        await watcher;

        Assert.Equal(0, unrecorded);
        Assert.Equal(40, library.ReplacedFiles.Count);
        Assert.All(library.ReplacedFiles, f => Assert.True(File.Exists(f.Path), f.Path));
    }
}
