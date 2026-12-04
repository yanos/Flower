using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging.Abstractions;

using Flower.Models;
using Flower.Persistence.Sql;
using Flower.Persistence;
using Flower.Services;
using Flower.Tests.TestSupport;

namespace Flower.Tests.Sync;

// LibraryDownloadService is the "mobile download button" (SYNC-PLAN.md Phase
// 3): pulls a placeholder track's real audio from whichever peer currently
// holds it. The two branches that need no I/O at all (AlreadyDownloaded,
// PeerUnavailable) are covered as pure logic; everything past that - a real
// download succeeding, a peer that's flat-out unreachable, and a peer that
// drops the connection mid-transfer (a network outage during download) -
// runs against a real local HTTP server (FakePeerHttpServer) rather than a
// mocked HttpClient, since PeerMediaClientFactory.Create always builds
// its own real HttpClient pointed at the peer's endpoint with no seam to
// substitute a fake handler.
//
// Isolated from the real developer's library.json (PlatformDataDirectory,
// same pattern as LibraryStoreTests) and from the real ~/Music folder
// (FlowerFolder.Override, since SpecialFolder.MyMusic
// doesn't respect a HOME override the way AppDataDirectory does).
public class LibraryDownloadServiceTests : IDisposable
{
    private readonly string _tempHome;
    private readonly string _downloadFolder;
    // Where a download from PeerAt's server lands: its folder under Servers/.
    private readonly string _serverFolder;

    public LibraryDownloadServiceTests()
    {
        _tempHome = Path.Combine(Path.GetTempPath(), "flower-tests-" + Guid.NewGuid());
        Directory.CreateDirectory(_tempHome);
        PlatformDataDirectory.ForThisFlow = _tempHome;

        _downloadFolder = Path.Combine(_tempHome, "Downloads");
        FlowerFolder.OverrideForThisFlow = _downloadFolder;
        _serverFolder = Path.Combine(_downloadFolder, FlowerFolder.ServersName, "Peer");
    }

    public void Dispose()
    {
        PlatformDataDirectory.ForThisFlow = null;
        FlowerFolder.OverrideForThisFlow = null;
        try { Directory.Delete(_tempHome, recursive: true); } catch { /* best effort */ }
    }

    private static Track Placeholder(string? originDeviceFingerprint = "peer-fp", string? extension = "mp3", string? path = null, string? originTrackId = "peer-track-id") => new()
    {
        Title = "Come Together",
        Artists = "The Beatles",
        Album = "Abbey Road",
        Duration = TimeSpan.FromSeconds(259),
        Path = path,
        OriginDeviceFingerprint = originDeviceFingerprint,
        OriginTrackId = originTrackId,
        OriginFileExtension = extension,
    };

    private static DiscoveredDevice PeerAt(int port) => new()
    {
        InstanceName = "peer.local",
        BaseUri = NetworkDiscoveryService.HttpOrigin(new IPEndPoint(IPAddress.Loopback, port)),
        Alias = "Peer",
    };

    private static DeviceSigningKey MakeSigningKey()
    {
        var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var q = ecdsa.ExportParameters(false).Q;
        var raw = new byte[65];
        raw[0] = 0x04;
        Buffer.BlockCopy(q.X!, 0, raw, 1, 32);
        Buffer.BlockCopy(q.Y!, 0, raw, 33, 32);
        return new DeviceSigningKey(ecdsa, raw);
    }

    private static FlowerFolder FolderFor(AppSettings settings) =>
        new(settings, () => Task.CompletedTask, NullLogger<FlowerFolder>.Instance);

    private static LibraryDownloadService MakeService(Track track, out Library library, string? pairedServer = "peer-fp")
    {
        // A real TrackRepository, because persistence is Library's own now
        // (see its ITrackStore) - the service no longer saves anything itself.
        library = new Library([track], NullLogger<Library>.Instance, new TrackRepository(FlowerDb.OpenDefault()));
        var identity = new DeviceIdentity { Fingerprint = "my-fp", Alias = "Me" };
        var signingKey = MakeSigningKey();
        var appSettings = new AppSettings { PairedServerFingerprint = pairedServer };
        return new LibraryDownloadService(library, identity, signingKey, appSettings, FolderFor(appSettings), NullLogger<LibraryDownloadService>.Instance);
    }

    [Fact]
    public async Task DownloadAsync_returns_AlreadyDownloaded_for_a_track_that_already_has_a_local_path()
    {
        var track = Placeholder(path: "/music/already-here.mp3");
        var service = MakeService(track, out _);

        var result = await service.DownloadAsync(track, PeerAt(1));

        Assert.Equal(TrackDownloadResult.AlreadyDownloaded, result);
    }

    [Fact]
    public async Task DownloadAsync_returns_PeerUnavailable_when_no_peer_is_given()
    {
        var track = Placeholder();
        var service = MakeService(track, out _);

        var result = await service.DownloadAsync(track, peer: null);

        Assert.Equal(TrackDownloadResult.PeerUnavailable, result);
    }

    [Fact]
    public async Task DownloadAsync_succeeds_against_a_real_peer_and_persists_the_local_path()
    {
        var audioBytes = SyntheticWav.Build(TimeSpan.FromSeconds(1), SyntheticWav.Marker(1));
        using var server = new FakePeerHttpServer(async ctx =>
        {
            ctx.Response.ContentType = "audio/x-wav";
            ctx.Response.ContentLength64 = audioBytes.Length;
            await ctx.Response.OutputStream.WriteAsync(audioBytes);
            ctx.Response.OutputStream.Close();
        });
        var track = Placeholder(extension: "wav");
        var service = MakeService(track, out var library);

        var result = await service.DownloadAsync(track, PeerAt(server.Port));

        Assert.Equal(TrackDownloadResult.Downloaded, result);
        Assert.NotNull(track.Path);
        Assert.StartsWith(_serverFolder, track.Path);
        Assert.EndsWith(".wav", track.Path);
        Assert.Equal(audioBytes, await File.ReadAllBytesAsync(track.Path!, TestContext.Current.CancellationToken));

        var reloaded = await new LibraryStore(NullLogger<LibraryStore>.Instance).LoadAsync();
        Assert.Contains(reloaded, t => t.Path == track.Path);
        Assert.Same(track, Assert.Single(library.Tracks));
    }

    // A downloaded file lands outside every configured library folder, so no
    // folder scan will ever visit it - if the download itself does not read the
    // audio properties off the bytes it just wrote, nothing ever will, and Track
    // Info's Technical tab stays on whatever the origin happened to send.
    [Fact]
    public async Task DownloadAsync_reads_the_audio_properties_off_the_file_it_wrote()
    {
        var audioBytes = SyntheticWav.Build(TimeSpan.FromSeconds(1), SyntheticWav.Marker(1));
        using var server = new FakePeerHttpServer(async ctx =>
        {
            ctx.Response.ContentType = "audio/x-wav";
            ctx.Response.ContentLength64 = audioBytes.Length;
            await ctx.Response.OutputStream.WriteAsync(audioBytes);
            ctx.Response.OutputStream.Close();
        });
        var track = Placeholder(extension: "wav");
        var service = MakeService(track, out _);

        var result = await service.DownloadAsync(track, PeerAt(server.Port));

        Assert.Equal(TrackDownloadResult.Downloaded, result);
        Assert.Equal(48000, track.SampleRate);
        Assert.Equal(2, track.Channels);
        Assert.Equal(16, track.BitsPerSample);
        Assert.NotNull(track.Codec);
        // Not re-read on purpose - it is part of Track.SyncKey, and the value
        // the origin sent is the one every subsequent merge matches against.
        Assert.Equal(TimeSpan.FromSeconds(259), track.Duration);
    }

    // UF-49: a captive portal or a proxy answers 200 with a page. It is not
    // saved as the song, which stays to be downloaded once the network is.
    [Fact]
    public async Task A_page_answered_in_place_of_the_song_is_not_kept_and_the_next_download_gets_the_song()
    {
        var page = Encoding.UTF8.GetBytes("<html><body>Sign in to the hotel Wi-Fi</body></html>");
        var audio = SyntheticWav.Build(TimeSpan.FromSeconds(1), SyntheticWav.Marker(1));
        var portal = true;
        using var server = new FakePeerHttpServer(async ctx =>
        {
            var body = portal ? page : audio;
            ctx.Response.ContentType = portal ? "text/html" : "audio/x-wav";
            ctx.Response.ContentLength64 = body.Length;
            await ctx.Response.OutputStream.WriteAsync(body);
            ctx.Response.OutputStream.Close();
        });
        var track = Placeholder(extension: "wav");
        var service = MakeService(track, out _);

        var first = await service.DownloadAsync(track, PeerAt(server.Port));

        Assert.Equal(TrackDownloadResult.Failed, first);
        Assert.Null(track.Path);
        // Only the folders' own markers (FlowerFolder) are left.
        Assert.Equal([".flower"], Directory.EnumerateFiles(_serverFolder, "*", SearchOption.AllDirectories).Select(Path.GetFileName));

        portal = false;
        Assert.Equal(TrackDownloadResult.Downloaded, await service.DownloadAsync(track, PeerAt(server.Port)));
        Assert.Equal(audio, await File.ReadAllBytesAsync(track.Path!, TestContext.Current.CancellationToken));
    }

    private FakePeerHttpServer ServingAudio(byte[] audioBytes) => new(async ctx =>
    {
        ctx.Response.ContentType = "audio/x-wav";
        ctx.Response.ContentLength64 = audioBytes.Length;
        await ctx.Response.OutputStream.WriteAsync(audioBytes);
        ctx.Response.OutputStream.Close();
    });

    // The saved file used to be named after this device's own Track.Id, flat in
    // one folder - see ResolveDestination. What the origin calls the file is far
    // more use, and it is the one thing a downloaded library needs to be
    // readable outside Flower.
    [Fact]
    public async Task DownloadAsync_mirrors_the_origin_relative_path_under_the_download_folder()
    {
        using var server = ServingAudio(SyntheticWav.Build(TimeSpan.FromSeconds(1), SyntheticWav.Marker(1)));
        var track = Placeholder(extension: "wav");
        track.OriginRelativePath = "Angine de Poitrine/Vol.II/01 Fabienk.wav";
        var service = MakeService(track, out _);

        var result = await service.DownloadAsync(track, PeerAt(server.Port));

        Assert.Equal(TrackDownloadResult.Downloaded, result);
        Assert.Equal(
            Path.Combine(_serverFolder, "Angine de Poitrine", "Vol.II", "01 Fabienk.wav"),
            track.Path);
        Assert.True(File.Exists(track.Path));
    }

    // A third-party OpenSubsonic server sends no relative path at all, and that
    // has to keep working - it is what every download did before this existed.
    [Fact]
    public async Task DownloadAsync_falls_back_to_the_track_id_when_the_origin_sent_no_relative_path()
    {
        using var server = ServingAudio(SyntheticWav.Build(TimeSpan.FromSeconds(1), SyntheticWav.Marker(1)));
        var track = Placeholder(extension: "wav");
        var service = MakeService(track, out _);

        var result = await service.DownloadAsync(track, PeerAt(server.Port));

        Assert.Equal(TrackDownloadResult.Downloaded, result);
        Assert.Equal(Path.Combine(_serverFolder, $"{track.Id:N}.wav"), track.Path);
    }

    // The relative path is untrusted input from a peer, and it is being turned
    // into a filesystem path. A traversing one must not be able to write
    // anywhere but under the download folder - not by rejecting the download,
    // just by not honouring the escape.
    [Fact]
    public async Task DownloadAsync_refuses_to_let_a_relative_path_escape_the_download_folder()
    {
        using var server = ServingAudio(SyntheticWav.Build(TimeSpan.FromSeconds(1), SyntheticWav.Marker(1)));
        var track = Placeholder(extension: "wav");
        track.OriginRelativePath = "../../../../../../etc/flower-owned.wav";
        var service = MakeService(track, out _);

        var result = await service.DownloadAsync(track, PeerAt(server.Port));

        Assert.Equal(TrackDownloadResult.Downloaded, result);
        Assert.Equal(Path.Combine(_serverFolder, "etc", "flower-owned.wav"), track.Path);
    }

    // Two tracks landing on one path would leave one of them playing the
    // other's audio. Distinct files on the origin, so this takes two origins or
    // a sanitize collision - rare enough to be worth being loud about in a test
    // rather than discovering in a library.
    [Fact]
    public async Task DownloadAsync_does_not_overwrite_another_tracks_file_on_a_relative_path_collision()
    {
        using var server = ServingAudio(SyntheticWav.Build(TimeSpan.FromSeconds(1), SyntheticWav.Marker(1)));
        var taken = Path.Combine(_serverFolder, "Artist", "Album", "01 Song.wav");
        var occupant = Placeholder(path: taken);
        var track = Placeholder(extension: "wav");
        track.OriginRelativePath = "Artist/Album/01 Song.wav";

        var library = new Library([occupant, track], NullLogger<Library>.Instance, new TrackRepository(FlowerDb.OpenDefault()));
        var service = new LibraryDownloadService(
            library, new DeviceIdentity { Fingerprint = "my-fp", Alias = "Me" }, MakeSigningKey(),
            new AppSettings(), FolderFor(new AppSettings()), NullLogger<LibraryDownloadService>.Instance);

        var result = await service.DownloadAsync(track, PeerAt(server.Port));

        Assert.Equal(TrackDownloadResult.Downloaded, result);
        Assert.Equal(Path.Combine(_serverFolder, $"{track.Id:N}.wav"), track.Path);
        Assert.Equal(taken, occupant.Path);
    }

    // The same, for a file the library does not know at all: the folder holds
    // songs dropped on the window and whatever was put there by hand, and
    // the library not knowing a file does not make it nobody's.
    [Fact]
    public async Task DownloadAsync_does_not_overwrite_a_file_the_library_does_not_know()
    {
        using var server = ServingAudio(SyntheticWav.Build(TimeSpan.FromSeconds(1), SyntheticWav.Marker(1)));
        var taken = Path.Combine(_serverFolder, "Artist", "Album", "01 Song.wav");
        Directory.CreateDirectory(Path.GetDirectoryName(taken)!);
        File.WriteAllText(Path.Combine(_downloadFolder, FlowerFolder.MarkerName), "");
        File.WriteAllText(Path.Combine(_serverFolder, FlowerFolder.MarkerName), "server: peer-fp\n");
        File.WriteAllText(taken, "not this download");
        var track = Placeholder(extension: "wav");
        track.OriginRelativePath = "Artist/Album/01 Song.wav";
        var service = MakeService(track, out _);

        var result = await service.DownloadAsync(track, PeerAt(server.Port));

        Assert.Equal(TrackDownloadResult.Downloaded, result);
        Assert.Equal(Path.Combine(_serverFolder, $"{track.Id:N}.wav"), track.Path);
        Assert.Equal("not this download", File.ReadAllText(taken));
    }

    [Fact]
    public async Task DownloadAsync_returns_Failed_when_the_peer_is_unreachable()
    {
        var unboundPort = FakePeerHttpServer.GetUnboundPort();
        var track = Placeholder();
        var service = MakeService(track, out _);

        var result = await service.DownloadAsync(track, PeerAt(unboundPort));

        Assert.Equal(TrackDownloadResult.Failed, result);
        Assert.Null(track.Path);
    }

    // Simulates a network outage partway through the download: the peer
    // accepts the connection and starts responding, but the connection drops
    // before the declared Content-Length is fully sent - Response.Abort()
    // resets the connection outright rather than closing it cleanly, which
    // is what a real dropped Wi-Fi connection or a killed peer process looks
    // like at the socket level.
    [Fact]
    public async Task DownloadAsync_returns_Failed_when_the_connection_drops_mid_transfer()
    {
        var fullPayload = new byte[64 * 1024];
        Random.Shared.NextBytes(fullPayload);
        using var server = new FakePeerHttpServer(async ctx =>
        {
            ctx.Response.ContentLength64 = fullPayload.Length;
            await ctx.Response.OutputStream.WriteAsync(fullPayload.AsMemory(0, fullPayload.Length / 4));
            await ctx.Response.OutputStream.FlushAsync();
            ctx.Response.Abort();
        });
        var track = Placeholder();
        var service = MakeService(track, out _);

        var result = await service.DownloadAsync(track, PeerAt(server.Port));

        Assert.Equal(TrackDownloadResult.Failed, result);
        Assert.Null(track.Path);
    }

    [Fact]
    public async Task DeleteLocalFiles_reverts_a_downloaded_track_to_a_placeholder_and_removes_the_file()
    {
        var filePath = Path.Combine(_downloadFolder, "local.mp3");
        Directory.CreateDirectory(_downloadFolder);
        await File.WriteAllTextAsync(filePath, "audio", TestContext.Current.CancellationToken);
        var track = Placeholder(path: filePath);
        var service = MakeService(track, out _);

        service.DeleteLocalFiles([track]);

        Assert.Null(track.Path);
        Assert.False(File.Exists(filePath));
    }

    [Fact]
    public void DeleteLocalFiles_still_reverts_to_a_placeholder_if_the_file_is_already_gone()
    {
        var missingPath = Path.Combine(_downloadFolder, "already-gone.mp3");
        var track = Placeholder(path: missingPath);
        var service = MakeService(track, out _);

        service.DeleteLocalFiles([track]);

        Assert.Null(track.Path);
    }

    // UF-5 and UF-11: with no server behind it the file is the only copy. It
    // goes to the trash rather than being destroyed, and the song goes with
    // it rather than staying as a row with nothing to play.
    [Theory]
    [InlineData(null)]
    [InlineData("a-different-server")]
    public async Task Deleting_the_only_copy_trashes_it_and_the_song_leaves_the_library(string? pairedServer)
    {
        var filePath = Path.Combine(_tempHome, "only-copy.mp3");
        await File.WriteAllTextAsync(filePath, "only copy", TestContext.Current.CancellationToken);
        var track = Placeholder(path: filePath);
        track.IsLocallyDownloaded = true;
        var trashedBefore = Directory.GetFiles(AssemblySetup.TestTrash).ToHashSet();
        var service = MakeService(track, out var library, pairedServer);

        Assert.Equal(0, service.DeleteLocalFiles([track]));

        Assert.False(File.Exists(filePath));
        Assert.Contains(Directory.GetFiles(AssemblySetup.TestTrash).Except(trashedBefore),
            trashed => File.ReadAllText(trashed) == "only copy");
        Assert.Empty(library.Tracks);
        Assert.Contains(library.RemovedTracks, removed => removed.Track.Id == track.Id);
    }

    [Fact]
    public void A_file_that_cannot_be_deleted_leaves_the_song_as_it_was()
    {
        // A directory where the file should be: File.Delete refuses it.
        var notAFile = Path.Combine(_tempHome, "held.mp3");
        Directory.CreateDirectory(notAFile);
        var track = Placeholder(path: notAFile);
        track.IsLocallyDownloaded = true;
        var service = MakeService(track, out var library);

        Assert.Equal(1, service.DeleteLocalFiles([track]));

        Assert.Equal(notAFile, track.Path);
        Assert.True(track.IsLocallyDownloaded);
        Assert.Single(library.Tracks);
    }
}
