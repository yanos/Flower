using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging.Abstractions;

using Flower.Models;
using Flower.Persistence;
using Flower.Services;
using Flower.Tests.TestSupport;

namespace Flower.Tests.MusicLibrary;

[Collection("PlatformDataDirectory")]
public sealed class SongReplacementServiceTests : PinnedDataDirectory
{
    private sealed class Resolver(DiscoveredDevice? device) : PeerTrackResolver
    {
        public override DiscoveredDevice? Resolve(Track track) => device;
    }

    private static DiscoveredDevice Server(bool admin) => new()
    {
        InstanceName = "server", BaseUri = new Uri("http://127.0.0.1:1"), Fingerprint = "server-fp", Alias = "Server", WeAreAdmin = admin,
    };

    // Records which files are reported as whole, and so go up without a wait.
    private sealed class Mirror(Library library) : LibraryMirrorService(
        library, new AppSettings(), null!, null!, NullLogger<LibraryMirrorService>.Instance)
    {
        public List<string> Whole { get; } = [];

        public override void NoteWhole(string path) => Whole.Add(path);
    }

    private Mirror _mirror = null!;

    private SongReplacementService Service(Library library, DiscoveredDevice? server = null, string? paired = null) => new(
        library, new AppSettings { LibraryPaths = [Music], PairedServerFingerprint = paired }, new Resolver(server), _mirror = new Mirror(library),
        new FakeAudioProbe(), Removal(library, server, paired), NullLogger<SongReplacementService>.Instance, NullLogger<Flower.Importer.Importer>.Instance);

    private static LibraryRemovalService Removal(Library library, DiscoveredDevice? server, string? paired) => new(
        library, new AppSettings { PairedServerFingerprint = paired }, new Resolver(server), null,
        NullLogger<LibraryRemovalService>.Instance);

    private string Music => Path.Combine(DataDirectory, "music");

    private static Track ServersSong(string? path = null) => new()
    {
        Title = "Song", Path = path, OriginTrackId = "id", OriginDeviceFingerprint = "server-fp",
    };

    [Fact]
    public void A_servers_song_is_an_administrators_to_replace_with_or_without_a_file_here()
    {
        Assert.True(Service(new Library([]), Server(admin: true), "server-fp").CanReplace(ServersSong()));
        Assert.False(Service(new Library([]), Server(admin: false), "server-fp").CanReplace(ServersSong("/music/a.mp3")));
        Assert.False(Service(new Library([]), null, "server-fp").CanReplace(ServersSong("/music/a.mp3")));
    }

    [Fact]
    public void A_song_of_this_devices_own_needs_a_file_to_replace()
    {
        var service = Service(new Library([]));

        Assert.True(service.CanReplace(new Track { Path = "/music/a.mp3" }));
        Assert.False(service.CanReplace(new Track()));
    }

    [Fact]
    public async Task A_local_song_is_replaced_here_and_the_chosen_file_is_left_where_it_was()
    {
        var importer = new Flower.Importer.Importer(NullLogger<Flower.Importer.Importer>.Instance);
        var mp3 = SyntheticMp3.Create(Music, "Artist/song.mp3", "Song", TimeSpan.FromSeconds(6));
        var library = new Library([importer.ImportFile(mp3)!]);
        library.Tracks[0].PlayCount = 3;
        var id = library.Tracks[0].Id;
        var chosen = TaggedAudioFile.Create(Path.Combine(DataDirectory, "elsewhere"), "track01.wav", "track01", duration: TimeSpan.FromSeconds(6));
        var service = Service(library);
        var file = await service.ReadAsync(chosen, "track01.wav");

        Assert.Null(await service.ReplaceAsync(library.Tracks[0], file!, keepTags: true, ct: TestContext.Current.CancellationToken));

        var track = Assert.Single(library.Tracks);
        Assert.Equal(id, track.Id);
        Assert.Equal(3, track.PlayCount);
        Assert.Equal("Song", track.Title);
        Assert.Equal(Path.Combine(Music, "Artist", "song.wav"), track.Path);
        Assert.True(File.Exists(chosen));
        Assert.Equal(["song.wav"], Directory.EnumerateFiles(Path.Combine(Music, "Artist")).Select(Path.GetFileName));
        Assert.Equal(SongReplacementService.KeepsOldFilesHere ? 1 : 0, library.ReplacedFiles.Count);
        if (!SongReplacementService.KeepsOldFilesHere)
            return;

        var (restored, error) = service.Restore([library.ReplacedFiles.Single().Path]);
        Assert.Equal((1, null), (restored, error));
        Assert.Equal(mp3, library.Tracks.Single().Path);
        Assert.Equal([Path.Combine(Music, "Artist", "song.wav"), mp3], _mirror.Whole);
    }

    [Fact]
    public async Task A_file_that_is_not_a_song_is_not_read_as_one()
    {
        Directory.CreateDirectory(Music);
        var noise = Path.Combine(Music, "noise.flac");
        File.WriteAllBytes(noise, new byte[500]);
        var service = Service(new Library([]));

        Assert.Null(await service.ReadAsync(noise, "noise.flac"));
        Assert.Null(await service.ReadAsync(noise, "cover.jpg"));
    }

    private static Library LibraryOf(string path) =>
        new([new Flower.Importer.Importer(NullLogger<Flower.Importer.Importer>.Instance).ImportFile(path)!]);

    [Theory]
    [InlineData(true, "Album")]
    [InlineData(false, "Album (Deluxe)")]
    public async Task A_file_is_added_beside_the_albums_songs_and_to_their_album_if_asked(bool matchAlbum, string album)
    {
        var library = LibraryOf(SyntheticMp3.Create(Music, "Artist/song.mp3", "Song", TimeSpan.FromSeconds(6)));
        var chosen = TaggedAudioFile.Create(Path.Combine(DataDirectory, "elsewhere"), "bonus.wav", "Bonus", album: "Album (Deluxe)");
        var service = Service(library);
        var file = await service.ReadAsync(chosen, "bonus.wav");

        Assert.Null(await service.AddAsync(library.Tracks, file!, matchAlbum, ct: TestContext.Current.CancellationToken));

        var added = library.Tracks.Single(t => t.Title == "Bonus");
        Assert.Equal(album, added.Album);
        Assert.Equal(Path.Combine(Music, "Artist", "bonus.wav"), added.Path);
        Assert.Equal([added.Path!], _mirror.Whole);
        Assert.Equal(["bonus.wav", "song.mp3"], Directory.EnumerateFiles(Path.Combine(Music, "Artist")).Select(Path.GetFileName).Order());
        Assert.Equal("Album (Deluxe)", (await service.ReadAsync(chosen, "bonus.wav"))!.Tags.Album);
    }

    [Fact]
    public async Task A_file_is_not_added_over_another_of_its_name()
    {
        var library = LibraryOf(TaggedAudioFile.Create(Music, "Artist/01.wav", "Song"));
        var chosen = TaggedAudioFile.Create(Path.Combine(DataDirectory, "elsewhere"), "01.wav", "Bonus", seed: 9);
        var service = Service(library);
        var file = await service.ReadAsync(chosen, "01.wav");

        Assert.Contains("already", await service.AddAsync(library.Tracks, file!, matchAlbum: true, ct: TestContext.Current.CancellationToken));

        Assert.Equal("Song", Assert.Single(library.Tracks).Title);
        Assert.Equal(["01.wav"], Directory.EnumerateFiles(Path.Combine(Music, "Artist")).Select(Path.GetFileName));
    }

    [Fact]
    public async Task A_song_removed_on_a_computer_keeps_its_file_to_be_put_back()
    {
        var path = TaggedAudioFile.Create(Music, "Artist/song.wav", "Song");
        var library = LibraryOf(path);

        Assert.Null(await Service(library).RemoveAsync(library.Tracks[0]));

        Assert.Empty(library.Tracks);
        Assert.Equal(SongReplacementService.KeepsOldFilesHere, File.Exists(path));
        Assert.Equal(SongReplacementService.KeepsOldFilesHere, library.IsExcludedPath(path));
    }
}
