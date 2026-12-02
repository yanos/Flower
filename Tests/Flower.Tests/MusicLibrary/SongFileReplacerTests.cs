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
        });
        for (var i = 0; i < 300; i++)
        {
            var incoming = TaggedAudioFile.Create(DataDirectory, $"incoming-{i}.wav", "Song", seed: (byte)(i % 2 == 0 ? 9 : 1));
            Assert.True(replacer.Replace(library.Tracks.Single(), incoming, ".wav",
                new ReplacementOptions(Confirmed: true, KeepOld: false)).Succeeded);
        }
        Volatile.Write(ref stop, true);
        await watcher;

        Assert.Equal(0, missing);
    }
}
