using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging.Abstractions;

using Flower.Models;
using Flower.Persistence;
using Flower.Services;
using Flower.Tests.TestSupport;

using Xunit;

namespace Flower.Tests.MusicLibrary.Art;

// The cover change Track Info makes, against a real file: the
// picture lands in the tag, the cached bitmap is let go, and the library says
// the art changed so every view showing that cover repaints it.
public class AlbumArtEditorTests
{
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private static string NewTrackFile()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"flower-art-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        return SyntheticWav.CreateFile(directory, "track.wav", TimeSpan.FromMilliseconds(200), SyntheticWav.Ramp());
    }

    [Fact]
    public async Task Writing_a_cover_puts_it_in_the_file_and_says_the_art_changed()
    {
        var track = new Track { Title = "T", Path = NewTrackFile() };
        var library = new Library([track]);
        TrackChangedEventArgs? changed = null;
        library.TrackChanged += (_, e) => changed = e;
        var editor = new AlbumArtEditor([track], library, new AppSettings(), null, null, NullLogger.Instance);

        Assert.True(editor.CanWrite);
        var error = await editor.WriteAsync(Png, "image/png");

        Assert.Null(error);
        Assert.Equal(Png, LocalAlbumArtReader.ForFile(track.Path)!.Bytes);
        Assert.Equal(TrackChange.Artwork, changed?.Change);
        Assert.Same(track, Assert.Single(changed!.Tracks));
    }

    // The picture's size is stored on the track (Track.ArtWidth), so a smart
    // playlist of songs without one has to hear that a song now has one - and
    // that a removed one is gone.
    [Fact]
    public async Task Writing_and_removing_a_cover_measures_the_file_again()
    {
        var track = new Track { Title = "T", Path = NewTrackFile() };
        var editor = new AlbumArtEditor([track], new Library([track]), new AppSettings(), null, null, NullLogger.Instance);

        await editor.WriteAsync(SyntheticPng.Build(640, 480), "image/png");
        Assert.Equal((640, 480), (track.ArtWidth, track.ArtHeight));

        await editor.RemoveAsync();
        Assert.Equal((0, 0), (track.ArtWidth, track.ArtHeight));
    }

    [Fact]
    public async Task A_file_that_cannot_be_written_is_reported_rather_than_thrown()
    {
        var track = new Track { Title = "T", Path = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.mp3") };
        var editor = new AlbumArtEditor([track], new Library([track]), new AppSettings(), null, null, NullLogger.Instance);

        var error = await editor.WriteAsync(Png, "image/png");

        Assert.StartsWith("Couldn't add the artwork to the song.", error);
        Assert.Null(track.ArtEditedAt);
    }

    // A file TagLib takes for corrupt is named, and left as it was. Nor is it
    // dated as edited, which would send its old cover to the server as the
    // newest one.
    [Fact]
    public async Task A_damaged_file_is_named_and_only_the_songs_written_are_dated()
    {
        var damaged = new Track { Title = "Wish & Wonder", Path = DamagedM4a.CreateFile(Path.GetDirectoryName(NewTrackFile())!) };
        var sound = new Track { Title = "Free", Path = NewTrackFile() };
        var before = File.ReadAllBytes(damaged.Path);
        var library = new Library([damaged, sound]);
        TrackChangedEventArgs? changed = null;
        library.TrackChanged += (_, e) => changed = e;
        var editor = new AlbumArtEditor([damaged, sound], library, new AppSettings(), null, null, NullLogger.Instance);
        var reports = new List<int>();

        var error = await editor.WriteAsync(Png, "image/png", new InlineProgress(reports.Add));

        Assert.Contains("1 of 2 songs", error);
        Assert.Contains("damaged file", error);
        Assert.Contains("Wish & Wonder", error);
        Assert.Equal([1, 2], reports);
        Assert.Equal(before, File.ReadAllBytes(damaged.Path));
        Assert.Null(damaged.ArtEditedAt);
        Assert.NotNull(sound.ArtEditedAt);
        Assert.Same(sound, Assert.Single(changed!.Tracks));
    }

    // --- Songs of the paired server ----------------------------------------

    private sealed class FixedResolver(int port) : PeerTrackResolver
    {
        public override DiscoveredDevice? Resolve(Track track) => new()
        {
            InstanceName = "fake-server",
            BaseUri = NetworkDiscoveryService.HttpOrigin(new IPEndPoint(IPAddress.Loopback, port)),
            WeAreAdmin = true,
        };
    }

    private static List<Track> ServerAlbum(int count) =>
        [.. Enumerable.Range(0, count).Select(i => new Track
        {
            Title = $"Song {i}", Album = "Moon Pix", AlbumArtists = "Cat Power",
            OriginDeviceFingerprint = "server-fp", OriginTrackId = $"id{i}",
        })];

    private static AlbumArtEditor ServerEditor(List<Track> songs, int port) =>
        new(songs, new Library(songs), new AppSettings { PairedServerFingerprint = "server-fp" },
            new FixedResolver(port), new StaticPeerCredentials("X-Test", "1"), NullLogger.Instance);

    private static FakePeerHttpServer AnsweringServer(string lastLine) =>
        new(async context =>
        {
            context.Response.ContentType = "application/x-ndjson";
            await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(lastLine + "\n"));
            context.Response.Close();
        });

    [Fact]
    public void An_album_picked_whole_goes_by_its_album_id_until_its_name_is_owed_to_the_server()
    {
        var songs = ServerAlbum(2);
        var editor = ServerEditor(songs, 1);
        Assert.Equal([CatalogIdentity.AlbumIdFor(songs[0])], editor.ServerArtIds());

        songs[0].TagFieldsToSend = TrackTagFieldSet.Genre;
        Assert.Equal([CatalogIdentity.AlbumIdFor(songs[0])], editor.ServerArtIds());

        songs[0].TagFieldsToSend = TrackTagFieldSet.Album;
        Assert.Equal(["id0", "id1"], editor.ServerArtIds());
    }

    [Fact]
    public async Task Songs_the_server_could_not_write_are_named_and_not_dated()
    {
        using var server = AnsweringServer(
            "{\"done\":2,\"total\":2,\"written\":1,\"notWritten\":[\"id1\"],\"damaged\":[\"id1\"]}");
        var songs = ServerAlbum(2);

        var error = await ServerEditor(songs, server.Port).WriteAsync(SyntheticPng.Build(640, 480), "image/png");

        Assert.Contains("1 of 2 songs on the server", error);
        Assert.Contains("damaged file", error);
        Assert.Contains("Song 1", error);
        Assert.NotNull(songs[0].ArtEditedAt);
        Assert.Equal(640, songs[0].ArtWidth);
        Assert.Null(songs[1].ArtEditedAt);
        Assert.Equal(0, songs[1].ArtWidth);
    }

    // UF-41: an album half downloaded. The downloaded songs took the cover in
    // their files, and the rest, only on the server, kept the old one while
    // the change said it had gone through.
    [Fact]
    public async Task A_half_downloaded_album_takes_the_cover_here_and_on_the_server()
    {
        var requests = 0;
        using var server = new FakePeerHttpServer(async context =>
        {
            Interlocked.Increment(ref requests);
            context.Response.ContentType = "application/x-ndjson";
            await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("{\"done\":1,\"total\":1,\"written\":1}\n"));
            context.Response.Close();
        });
        var songs = ServerAlbum(2);
        songs[0].Path = NewTrackFile();
        songs[0].IsLocallyDownloaded = true;
        var editor = ServerEditor(songs, server.Port);
        Assert.Equal(2, editor.FileCount);

        var error = await editor.WriteAsync(Png, "image/png");

        Assert.Null(error);
        Assert.Equal(Png, LocalAlbumArtReader.ForFile(songs[0].Path)!.Bytes);
        Assert.Equal(1, requests);
        Assert.All(songs, song => Assert.NotNull(song.ArtEditedAt));
    }

    // However little the server says about which songs, a count short of the
    // total is a failure.
    [Fact]
    public async Task A_server_that_wrote_nothing_is_a_failure_even_when_it_names_no_songs()
    {
        using var server = AnsweringServer("{\"done\":2,\"total\":2,\"written\":0}");
        var songs = ServerAlbum(2);

        var error = await ServerEditor(songs, server.Port).WriteAsync(Png, "image/png");

        Assert.Contains("2 of 2 songs on the server", error);
        Assert.All(songs, song => Assert.Null(song.ArtEditedAt));
    }

    // --- Only the songs picked -------------------------------------------

    // Songs of one album, each a file in a folder of its own, so a cover file
    // in one folder could never stand in for a picture in the tag.
    private static (Library Library, List<Track> Songs) Album(int count)
    {
        var songs = Enumerable.Range(0, count)
            .Select(i => new Track { Title = $"{i}", Album = "Moon Pix", AlbumArtists = "Cat Power", Path = NewTrackFile() })
            .ToList();
        return (new Library(songs), songs);
    }

    // Songs of one album sharing one folder, as an album usually is.
    private static (Library Library, List<Track> Songs, string Folder) AlbumInOneFolder(int count)
    {
        var folder = Path.Combine(Path.GetTempPath(), $"flower-art-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        var songs = Enumerable.Range(0, count)
            .Select(i => new Track
            {
                Title = $"{i}", Album = "Moon Pix", AlbumArtists = "Cat Power",
                Path = SyntheticWav.CreateFile(folder, $"{i}.wav", TimeSpan.FromMilliseconds(200), SyntheticWav.Ramp()),
            })
            .ToList();
        return (new Library(songs), songs, folder);
    }

    [Fact]
    public async Task A_cover_goes_on_the_picked_songs_and_the_rest_of_the_album_keeps_its_own()
    {
        var (library, songs) = Album(3);
        TrackChangedEventArgs? changed = null;
        library.TrackChanged += (_, e) => changed = e;
        var editor = new AlbumArtEditor([songs[0], songs[1]], library, new AppSettings(), null, null, NullLogger.Instance);

        Assert.Equal(2, editor.FileCount);
        Assert.Null(await editor.WriteAsync(Png, "image/png"));

        Assert.Equal(Png, LocalAlbumArtReader.EmbeddedIn(songs[0].Path!)!.Bytes);
        Assert.Equal(Png, LocalAlbumArtReader.EmbeddedIn(songs[1].Path!)!.Bytes);
        Assert.Null(LocalAlbumArtReader.EmbeddedIn(songs[2].Path!));
        Assert.Equal(songs.Take(2), changed!.Tracks.OrderBy(t => t.Title));
    }

    // Track Info's "3/9 files" under the spinner: one step per picked song.
    [Fact]
    public async Task Progress_counts_each_picked_file_up_to_the_file_count()
    {
        var (library, songs) = Album(3);
        var editor = new AlbumArtEditor([songs[0], songs[2]], library, new AppSettings(), null, null, NullLogger.Instance);
        var reports = new List<int>();

        await editor.WriteAsync(Png, "image/png", new InlineProgress(reports.Add));

        Assert.Equal([1, 2], reports);
        Assert.Equal(editor.FileCount, reports[^1]);
    }

    // An album picked whole gets one cover file, still counted song by song.
    [Fact]
    public async Task Progress_counts_the_songs_a_folder_cover_reaches()
    {
        var (library, songs, _) = AlbumInOneFolder(3);
        var settings = new AppSettings { ArtworkPlacement = ArtworkPlacement.Folder };
        var editor = new AlbumArtEditor(songs, library, settings, null, null, NullLogger.Instance);
        var reports = new List<int>();

        await editor.WriteAsync(Png, "image/png", new InlineProgress(reports.Add));

        Assert.Equal([1, 2, 3], reports);
    }

    // Progress<T> posts to a context; this reports where it is called.
    private sealed class InlineProgress(Action<int> report) : IProgress<int>
    {
        public void Report(int value) => report(value);
    }

    [Fact]
    public async Task Removing_a_cover_takes_it_off_the_picked_songs_alone()
    {
        var (library, songs) = Album(2);
        foreach (var song in songs)
            AlbumArtWriter.TryWrite(song.Path!, Png, "image/png");
        var editor = new AlbumArtEditor([songs[1]], library, new AppSettings(), null, null, NullLogger.Instance);

        Assert.Null(await editor.RemoveAsync());

        Assert.NotNull(LocalAlbumArtReader.EmbeddedIn(songs[0].Path!));
        Assert.Null(LocalAlbumArtReader.EmbeddedIn(songs[1].Path!));
    }

    // A cover file in the album's folder is every song's there, so with
    // covers kept in the folder, some of an album's songs get theirs in their
    // files instead.
    [Fact]
    public async Task With_covers_kept_in_the_folder_part_of_an_album_gets_its_cover_in_its_files()
    {
        var (library, songs, folder) = AlbumInOneFolder(2);
        var settings = new AppSettings { ArtworkPlacement = ArtworkPlacement.Folder };
        var editor = new AlbumArtEditor([songs[0]], library, settings, null, null, NullLogger.Instance);

        Assert.Null(await editor.WriteAsync(Png, "image/png"));

        Assert.DoesNotContain(Directory.EnumerateFiles(folder), LocalAlbumArtReader.IsCoverFile);
        Assert.Equal(Png, LocalAlbumArtReader.EmbeddedIn(songs[0].Path!)!.Bytes);
        Assert.Null(LocalAlbumArtReader.ForFile(songs[1].Path));
    }

    [Fact]
    public async Task With_covers_kept_in_the_folder_a_whole_album_picked_gets_its_cover_there()
    {
        var (library, songs, folder) = AlbumInOneFolder(2);
        var settings = new AppSettings { ArtworkPlacement = ArtworkPlacement.Folder };
        var editor = new AlbumArtEditor(songs, library, settings, null, null, NullLogger.Instance);

        Assert.Null(await editor.WriteAsync(Png, "image/png"));

        Assert.True(File.Exists(Path.Combine(folder, "cover.png")));
        Assert.All(songs, song => Assert.Null(LocalAlbumArtReader.EmbeddedIn(song.Path!)));
    }
}
