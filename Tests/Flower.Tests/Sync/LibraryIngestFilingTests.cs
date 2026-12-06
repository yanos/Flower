using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging.Abstractions;

using Flower.Models;
using Flower.Services;
using Flower.Tests.TestSupport;

namespace Flower.Tests.Sync;

// An upload that asks the server to file it (LibraryUploadRequestDto.
// FileByFormat): the server's song path format and the file's own tags say
// where it goes, whatever path the device predicted.
public sealed class LibraryIngestFilingTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("flower-ingest-filing").FullName;
    private readonly string _music;
    private readonly string _source;
    private readonly Library _library = new([]);
    private readonly LibraryIngest _ingest;
    private SongPathFormat _format = SongPathFormat.Default;

    public LibraryIngestFilingTests()
    {
        _music = Path.Combine(_root, "music");
        _source = Path.Combine(_root, "device");
        Directory.CreateDirectory(_music);
        _ingest = new LibraryIngest(
            _library, () => [_music], Path.Combine(_root, "staging"),
            new Flower.Importer.Importer(NullLogger<Flower.Importer.Importer>.Instance), NullLogger.Instance,
            new FakeAudioProbe(), songPathFormat: () => _format);
    }

    public void Dispose() => TempDirectory.DeleteWhenReleased(_root);

    private byte[] SongBytes(string title, string artist = "Grouper", string album = "Shade", byte seed = 1) =>
        File.ReadAllBytes(TaggedAudioFile.Create(_source, $"{Guid.NewGuid():N}.wav", title, artist, album, seed));

    private async Task<IngestResult> FileAsync(string predicted, byte[] bytes)
    {
        var request = new LibraryUploadRequestDto(
            predicted, bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)), DateTimeOffset.UtcNow,
            FileByFormat: true);
        var result = await _ingest.BeginAsync(request, TestContext.Current.CancellationToken);
        while (result is { Outcome: IngestOutcome.Accepted, Status: { UploadId: { } id, Offset: var offset } })
        {
            var piece = bytes.AsMemory((int)offset, (int)Math.Min(4096, bytes.Length - offset));
            result = await _ingest.AppendAsync(id, offset, piece, TestContext.Current.CancellationToken);
        }

        return result;
    }

    private string InMusic(params string[] parts) => Path.Combine([_music, .. parts]);

    [Fact]
    public async Task A_song_goes_where_the_servers_format_files_it_and_the_answer_says_where()
    {
        _format = new SongPathFormat("{Artist}/{Album}", "{Title}");

        var result = await FileAsync("Somewhere/Else/track01.wav", SongBytes("Heavy Water"));

        Assert.Equal(IngestOutcome.Completed, result.Outcome);
        Assert.Equal("Grouper/Shade/Heavy Water.wav", result.Status!.RelativePath);
        Assert.Equal(InMusic("Grouper", "Shade", "Heavy Water.wav"), Assert.Single(_library.Tracks).Path);
        Assert.False(Directory.Exists(InMusic("Somewhere")));
    }

    [Fact]
    public async Task Another_file_at_that_name_is_numbered_past_and_left_alone()
    {
        var theirs = SongBytes("Heavy Water", seed: 2);
        Directory.CreateDirectory(InMusic("Grouper", "Shade"));
        File.WriteAllBytes(InMusic("Grouper", "Shade", "x.wav"), theirs);

        var result = await FileAsync("x.wav", SongBytes("Heavy Water"));

        Assert.Equal(IngestOutcome.Completed, result.Outcome);
        Assert.Equal("Grouper/Shade/x 2.wav", result.Status!.RelativePath);
        Assert.Equal(theirs, File.ReadAllBytes(InMusic("Grouper", "Shade", "x.wav")));
    }

    [Fact]
    public async Task The_same_bytes_already_there_are_taken_as_that_song_rather_than_a_second_copy()
    {
        var bytes = SongBytes("Heavy Water");
        Directory.CreateDirectory(InMusic("Grouper", "Shade"));
        File.WriteAllBytes(InMusic("Grouper", "Shade", "x.wav"), bytes);

        var result = await FileAsync("Old Layout/x.wav", bytes);

        Assert.Equal(IngestOutcome.Completed, result.Outcome);
        Assert.Equal("Grouper/Shade/x.wav", result.Status!.RelativePath);
        Assert.Equal(InMusic("Grouper", "Shade", "x.wav"), Assert.Single(_library.Tracks).Path);
        Assert.Single(Directory.EnumerateFiles(_music, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task A_name_no_disk_would_take_is_made_into_one_every_device_can_hold()
    {
        _format = new SongPathFormat("{Album}", null);

        var result = await FileAsync("x.wav", SongBytes("A", album: "What's Going On?"));

        Assert.Equal("What's Going On_/x.wav", result.Status!.RelativePath);
    }
}
