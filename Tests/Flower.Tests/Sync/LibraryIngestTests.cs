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

// The server's half of an upload - see LibraryIngest. A real library, a real
// music folder and real tagged files: what is under test is where a file ends
// up, what the library says about it afterwards, and everything this will not
// write.
public sealed class LibraryIngestTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("flower-ingest").FullName;
    private readonly string _music;
    private readonly string _source;
    private readonly Library _library = new([]);
    private readonly LibraryIngest _ingest;
    private readonly FakeAudioProbe _probe = new();

    public LibraryIngestTests()
    {
        _music = Path.Combine(_root, "music");
        _source = Path.Combine(_root, "device");
        Directory.CreateDirectory(_music);
        _ingest = new LibraryIngest(
            _library, () => [_music], Path.Combine(_root, "staging"),
            new Flower.Importer.Importer(NullLogger<Flower.Importer.Importer>.Instance), NullLogger.Instance,
            _probe, MoveOntoADiskThatMayBeFull);
    }

    // Set, and the copy from the staging volume to the music folder gets
    // halfway and runs out of space, leaving what it wrote.
    private bool _diskFull;

    private void MoveOntoADiskThatMayBeFull(string from, string to)
    {
        if (!_diskFull)
        {
            File.Move(from, to);
            return;
        }

        var bytes = File.ReadAllBytes(from);
        File.WriteAllBytes(to, bytes[..(bytes.Length / 2)]);
        // As the system's own copy fails.
        throw new IOException("No space left on device", OperatingSystem.IsWindows() ? unchecked((int)0x80070070) : 28);
    }

    public void Dispose() => TempDirectory.DeleteWhenReleased(_root);

    private static string Sha256Of(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static LibraryUploadRequestDto RequestFor(string relativePath, byte[] bytes, DateTimeOffset? dateAdded = null) =>
        new(relativePath, bytes.Length, Sha256Of(bytes), dateAdded ?? DateTimeOffset.UtcNow);

    private byte[] SongBytes(string title, byte seed = 1) =>
        File.ReadAllBytes(TaggedAudioFile.Create(_source, $"{Guid.NewGuid():N}.wav", title, seed: seed));

    // The whole exchange, the way a device runs it: begin, then pieces from
    // wherever the server says it has got to.
    private async Task<IngestResult> UploadAsync(string relativePath, byte[] bytes, int chunk = 4096, DateTimeOffset? dateAdded = null)
    {
        var result = await _ingest.BeginAsync(RequestFor(relativePath, bytes, dateAdded), TestContext.Current.CancellationToken);
        while (result is { Outcome: IngestOutcome.Accepted, Status: { UploadId: { } id, Offset: var offset } })
        {
            var piece = bytes.AsMemory((int)offset, (int)Math.Min(chunk, bytes.Length - offset));
            result = await _ingest.AppendAsync(id, offset, piece, TestContext.Current.CancellationToken);
        }

        return result;
    }

    [Fact]
    public async Task An_uploaded_file_lands_at_the_same_path_below_the_music_folder_and_is_in_the_library()
    {
        var bytes = SongBytes("Fabienk");

        var result = await UploadAsync("Angine de Poitrine/Vol.II/01 Fabienk.wav", bytes);

        Assert.Equal(IngestOutcome.Completed, result.Outcome);
        var landed = Path.Combine(_music, "Angine de Poitrine", "Vol.II", "01 Fabienk.wav");
        Assert.Equal(bytes, File.ReadAllBytes(landed));
        var track = Assert.Single(_library.Tracks);
        Assert.Equal("Fabienk", track.Title);
        Assert.Equal(landed, track.Path);
        Assert.Equal(track.Id.ToKey(), result.Status!.TrackId);
        Assert.Null(result.Status.UploadId);
        Assert.Equal(_library.ChangeToken, result.Status.LibraryToken);
    }

    [Fact]
    public async Task The_song_is_dated_by_the_device_it_came_from()
    {
        var since = new DateTimeOffset(2018, 6, 1, 0, 0, 0, TimeSpan.Zero);

        var result = await UploadAsync("a.wav", SongBytes("A"), dateAdded: since);

        Assert.Equal(since, _library.Tracks.Single().DateAdded);
        Assert.Equal(since, result.Status!.DateAdded);
    }

    // Nothing is in the music folder until all of it is: a scan that runs in
    // the middle of an upload finds no half-file to import.
    [Fact]
    public async Task Nothing_appears_in_the_music_folder_until_the_last_piece_arrives()
    {
        var bytes = SongBytes("A");
        var begun = await _ingest.BeginAsync(RequestFor("a.wav", bytes), TestContext.Current.CancellationToken);

        var partway = await _ingest.AppendAsync(begun.Status!.UploadId!, 0, bytes.AsMemory(0, 1000), TestContext.Current.CancellationToken);

        Assert.Equal(IngestOutcome.Accepted, partway.Outcome);
        Assert.Equal(1000, partway.Status!.Offset);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_music));
        Assert.Empty(_library.Tracks);
    }

    // The phone went to sleep. Beginning again is told where the server got
    // to, and only the rest is sent.
    [Fact]
    public async Task An_interrupted_upload_resumes_from_where_the_server_got_to()
    {
        var bytes = SongBytes("A");
        var begun = await _ingest.BeginAsync(RequestFor("a.wav", bytes), TestContext.Current.CancellationToken);
        await _ingest.AppendAsync(begun.Status!.UploadId!, 0, bytes.AsMemory(0, 1000), TestContext.Current.CancellationToken);

        var resumed = await _ingest.BeginAsync(RequestFor("a.wav", bytes), TestContext.Current.CancellationToken);
        Assert.Equal(1000, resumed.Status!.Offset);

        var finished = await _ingest.AppendAsync(resumed.Status.UploadId!, 1000, bytes.AsMemory(1000), TestContext.Current.CancellationToken);
        Assert.Equal(IngestOutcome.Completed, finished.Outcome);
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(_music, "a.wav")));
    }

    // A retry of a piece that did land: nothing is written twice, and the
    // answer says where to carry on.
    [Fact]
    public async Task A_piece_sent_at_the_wrong_offset_is_not_written_and_the_answer_says_where_to_carry_on()
    {
        var bytes = SongBytes("A");
        var begun = await _ingest.BeginAsync(RequestFor("a.wav", bytes), TestContext.Current.CancellationToken);
        var id = begun.Status!.UploadId!;
        await _ingest.AppendAsync(id, 0, bytes.AsMemory(0, 1000), TestContext.Current.CancellationToken);

        var again = await _ingest.AppendAsync(id, 0, bytes.AsMemory(0, 1000), TestContext.Current.CancellationToken);

        Assert.Equal(IngestOutcome.Accepted, again.Outcome);
        Assert.Equal(1000, again.Status!.Offset);
    }

    [Fact]
    public async Task A_file_that_arrives_different_from_what_was_promised_is_discarded()
    {
        var bytes = SongBytes("A");
        var begun = await _ingest.BeginAsync(RequestFor("a.wav", bytes), TestContext.Current.CancellationToken);
        var tampered = (byte[])bytes.Clone();
        tampered[^1] ^= 0xFF;

        var result = await _ingest.AppendAsync(begun.Status!.UploadId!, 0, tampered, TestContext.Current.CancellationToken);

        Assert.Equal(IngestOutcome.Corrupt, result.Outcome);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_music));
        Assert.Empty(_library.Tracks);

        // And the next attempt starts clean rather than on the bad bytes.
        var retry = await _ingest.BeginAsync(RequestFor("a.wav", bytes), TestContext.Current.CancellationToken);
        Assert.Equal(0, retry.Status!.Offset);
    }

    // Which of two different files is right is not something a sync can know.
    [Fact]
    public async Task A_name_that_is_taken_by_a_different_file_is_refused_and_nothing_is_overwritten()
    {
        var first = SongBytes("A", seed: 1);
        await UploadAsync("a.wav", first);

        var result = await UploadAsync("a.wav", SongBytes("A", seed: 2));

        Assert.Equal(IngestOutcome.Conflict, result.Outcome);
        Assert.Equal(first, File.ReadAllBytes(Path.Combine(_music, "a.wav")));
        Assert.Single(_library.Tracks);
    }

    // The same bytes under the same name got here some other way. Taking the
    // file in is what the upload was for, and sending it again is not.
    [Fact]
    public async Task A_file_the_server_already_holds_byte_for_byte_is_taken_in_without_being_sent()
    {
        var bytes = SongBytes("A");
        File.WriteAllBytes(Path.Combine(_music, "a.wav"), bytes);

        var result = await _ingest.BeginAsync(RequestFor("a.wav", bytes), TestContext.Current.CancellationToken);

        Assert.Equal(IngestOutcome.Completed, result.Outcome);
        Assert.Equal("A", _library.Tracks.Single().Title);
    }

    // Removed from the library and kept on disk means kept out of every scan.
    // An owner's device offering it again is the owner putting it back.
    [Fact]
    public async Task Uploading_a_song_that_was_removed_and_kept_on_disk_puts_it_back_as_the_song_it_was()
    {
        var bytes = SongBytes("A");
        await UploadAsync("a.wav", bytes);
        var original = _library.Tracks.Single();
        original.PlayCount = 9;
        _library.RemoveTracks([original], excludePaths: [original.Path!]);
        Assert.Single(_library.ExcludedPaths);

        var result = await _ingest.BeginAsync(RequestFor("a.wav", bytes), TestContext.Current.CancellationToken);

        Assert.Equal(IngestOutcome.Completed, result.Outcome);
        Assert.Empty(_library.ExcludedPaths);
        Assert.Equal(original.Id, _library.Tracks.Single().Id);
        Assert.Equal(9, _library.Tracks.Single().PlayCount);
    }

    [Fact]
    public async Task Uploading_a_song_whose_file_was_deleted_restores_what_the_library_knew_about_it()
    {
        var bytes = SongBytes("A");
        await UploadAsync("a.wav", bytes, dateAdded: new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var original = _library.Tracks.Single();
        original.Starred = true;
        _library.RemoveTracks([original], excludePaths: []);
        File.Delete(original.Path!);

        var result = await UploadAsync("somewhere else/a.wav", bytes);

        Assert.Equal(IngestOutcome.Completed, result.Outcome);
        var back = _library.Tracks.Single();
        Assert.Equal(original.Id, back.Id);
        Assert.True(back.Starred);
        Assert.Equal(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero), back.DateAdded);
    }

    // ── A new version of a song already here ─────────────────────────────

    [Fact]
    public async Task A_new_version_of_a_song_replaces_its_file_and_keeps_everything_known_about_it()
    {
        await UploadAsync("album/song.wav", SongBytes("Teh Song"));
        var original = _library.Tracks.Single();
        original.PlayCount = 4;
        original.Starred = true;
        var corrected = SongBytes("The Song");

        var result = await UploadReplacementAsync(original.Id.ToKey(), "wherever/the/device/keeps/it.wav", corrected);

        Assert.Equal(IngestOutcome.Completed, result.Outcome);
        var song = _library.Tracks.Single();
        Assert.Equal(original.Id, song.Id);
        Assert.Equal("The Song", song.Title);
        Assert.Equal(4, song.PlayCount);
        Assert.True(song.Starred);

        // Where the server kept the song, not where the device does - and
        // nothing left lying beside it.
        Assert.Equal(corrected, File.ReadAllBytes(Path.Combine(_music, "album", "song.wav")));
        Assert.Equal(["song.wav"], Directory.EnumerateFiles(Path.Combine(_music, "album")).Select(Path.GetFileName));
    }

    [Fact]
    public async Task A_new_version_identical_to_what_the_server_has_is_not_sent()
    {
        var bytes = SongBytes("A");
        await UploadAsync("kept/a.wav", bytes);
        var id = _library.Tracks.Single().Id.ToKey();

        var result = await _ingest.BeginAsync(
            RequestFor("elsewhere/a.wav", bytes) with { ReplacesTrackId = id }, TestContext.Current.CancellationToken);

        Assert.Equal(IngestOutcome.Completed, result.Outcome);
        Assert.Equal(id, result.Status!.TrackId);
        Assert.Equal("kept/a.wav", result.Status.RelativePath);
    }

    // The importer cannot read the new one: the library keeps the copy it could.
    [Fact]
    public async Task A_new_version_the_importer_cannot_read_leaves_the_old_one_in_place()
    {
        var good = SongBytes("A");
        await UploadAsync("a.wav", good);
        var id = _library.Tracks.Single().Id.ToKey();
        var noise = new byte[5000];
        Random.Shared.NextBytes(noise);

        var result = await UploadReplacementAsync(id, "a.wav", noise);

        Assert.Equal(IngestOutcome.Invalid, result.Outcome);
        Assert.Equal(good, File.ReadAllBytes(Path.Combine(_music, "a.wav")));
        Assert.Equal(["a.wav"], Directory.EnumerateFiles(_music).Select(Path.GetFileName));
    }

    [Fact]
    public async Task A_new_version_of_a_song_this_server_no_longer_has_is_refused()
    {
        var result = await _ingest.BeginAsync(
            RequestFor("a.wav", SongBytes("A")) with { ReplacesTrackId = Guid.NewGuid().ToString("N") },
            TestContext.Current.CancellationToken);

        Assert.Equal(IngestOutcome.Invalid, result.Outcome);
    }

    private async Task<IngestResult> UploadReplacementAsync(string trackId, string relativePath, byte[] bytes)
    {
        var result = await _ingest.BeginAsync(
            RequestFor(relativePath, bytes) with { ReplacesTrackId = trackId }, TestContext.Current.CancellationToken);
        while (result is { Outcome: IngestOutcome.Accepted, Status: { UploadId: { } id, Offset: var offset } })
        {
            var piece = bytes.AsMemory((int)offset, (int)Math.Min(4096, bytes.Length - offset));
            result = await _ingest.AppendAsync(id, offset, piece, TestContext.Current.CancellationToken);
        }

        return result;
    }

    // ── A file that was set aside ────────────────────────────────────────

    // Removed from the library and waiting to be cleaned up is not the same
    // as being kept. A different file wanting the name gets it.
    [Fact]
    public async Task A_removed_file_that_was_set_aside_gives_way_to_a_different_one_uploaded_in_its_place()
    {
        await UploadAsync("a.wav", SongBytes("A", seed: 1));
        var original = _library.Tracks.Single();
        _library.RemoveTracks([original], excludePaths: [original.Path!]);
        var different = SongBytes("A", seed: 2);

        var result = await UploadAsync("a.wav", different);

        Assert.Equal(IngestOutcome.Completed, result.Outcome);
        Assert.Equal(different, File.ReadAllBytes(Path.Combine(_music, "a.wav")));
        Assert.Empty(_library.ExcludedPaths);
        Assert.Single(_library.Tracks);
    }

    // ── A move ───────────────────────────────────────────────────────────

    [Fact]
    public async Task A_move_puts_the_file_at_its_new_path_and_changes_nothing_else_about_the_song()
    {
        await UploadAsync("Artist/Old/01 Song.wav", SongBytes("Song"));
        await UploadAsync("Artist/Other/keep.wav", SongBytes("Keep"));
        var song = _library.Tracks.Single(t => t.Title == "Song");
        song.PlayCount = 3;

        var result = await _ingest.MoveAsync(
            new LibraryMoveRequestDto(song.Id.ToKey(), "Artist/New/1 Song.wav"), TestContext.Current.CancellationToken);

        Assert.Equal(IngestOutcome.Completed, result.Outcome);
        Assert.Equal("Artist/New/1 Song.wav", result.Moved!.RelativePath);
        var moved = _library.Find(song.Id.ToKey())!;
        Assert.Equal(Path.Combine(_music, "Artist", "New", "1 Song.wav"), moved.Path);
        Assert.Equal(3, moved.PlayCount);
        Assert.True(File.Exists(moved.Path));

        // The folder it emptied goes; its neighbour, and the artist, stay.
        Assert.False(Directory.Exists(Path.Combine(_music, "Artist", "Old")));
        Assert.True(Directory.Exists(Path.Combine(_music, "Artist", "Other")));
        Assert.Empty(_library.RemovedTracks);
    }

    [Fact]
    public async Task A_move_onto_another_songs_file_is_refused()
    {
        await UploadAsync("a.wav", SongBytes("A", seed: 1));
        await UploadAsync("b.wav", SongBytes("B", seed: 2));
        var a = _library.Tracks.Single(t => t.Title == "A");

        var result = await _ingest.MoveAsync(new LibraryMoveRequestDto(a.Id.ToKey(), "b.wav"), TestContext.Current.CancellationToken);

        Assert.Equal(IngestOutcome.Conflict, result.Outcome);
        Assert.True(File.Exists(Path.Combine(_music, "a.wav")));
        Assert.Equal(Path.Combine(_music, "a.wav"), a.Path);
    }

    [Theory]
    [InlineData("../escaped.wav")]
    [InlineData(".hidden/a.wav")]
    [InlineData("a.mp3")]
    public async Task A_move_is_held_to_the_same_rules_about_paths_as_an_upload_and_cannot_change_the_file_type(string relativePath)
    {
        await UploadAsync("a.wav", SongBytes("A"));
        var a = _library.Tracks.Single();

        var result = await _ingest.MoveAsync(new LibraryMoveRequestDto(a.Id.ToKey(), relativePath), TestContext.Current.CancellationToken);

        Assert.Equal(IngestOutcome.Invalid, result.Outcome);
        Assert.True(File.Exists(Path.Combine(_music, "a.wav")));
    }

    [Fact]
    public async Task A_move_of_a_song_this_server_does_not_have_says_so()
    {
        var result = await _ingest.MoveAsync(
            new LibraryMoveRequestDto(Guid.NewGuid().ToString("N"), "a.wav"), TestContext.Current.CancellationToken);

        Assert.Equal(IngestOutcome.UnknownUpload, result.Outcome);
    }

    // ── Cleaning up ──────────────────────────────────────────────────────

    // Only what is on the list, whatever is asked for.
    [Fact]
    public async Task Deleting_removed_files_touches_only_files_that_were_removed()
    {
        await UploadAsync("album/gone.wav", SongBytes("Gone", seed: 1));
        await UploadAsync("album/kept.wav", SongBytes("Kept", seed: 2));
        var gone = _library.Tracks.Single(t => t.Title == "Gone");
        var kept = _library.Tracks.Single(t => t.Title == "Kept");
        _library.RemoveTracks([gone], excludePaths: [gone.Path!]);

        var (deleted, notDeleted) = LibraryRemoval.DeleteRemovedFiles(
            _library, [gone.Path!, kept.Path!, Path.Combine(_root, "device", "anything.wav")], [_music], NullLogger.Instance);

        Assert.Equal((1, 0), (deleted, notDeleted));
        Assert.False(File.Exists(gone.Path));
        Assert.True(File.Exists(kept.Path));
        Assert.Empty(_library.ExcludedPaths);
        Assert.Single(_library.Tracks);

        // Deleted, and still on record: put back one day, it is itself again.
        Assert.Contains(_library.RemovedTracks, r => r.Track.Id == gone.Id);
    }

    // Held to the bar the server's own scan holds a file to, no higher: what
    // its importer cannot read does not stay in the folder.
    [Fact]
    public async Task A_file_the_importer_cannot_read_is_refused_and_taken_back_out()
    {
        var noise = new byte[5000];
        Random.Shared.NextBytes(noise);

        var result = await UploadAsync("noise.flac", noise);

        Assert.Equal(IngestOutcome.Invalid, result.Outcome);
        Assert.False(File.Exists(Path.Combine(_music, "noise.flac")));
        Assert.Empty(_library.Tracks);
    }

    // The one place a path arrives from the wire.
    [Theory]
    [InlineData("../outside.wav")]
    [InlineData("album/../../outside.wav")]
    [InlineData("/etc/passwd.wav")]
    [InlineData("album//song.wav")]
    [InlineData("./song.wav")]
    [InlineData(".hidden/song.wav")]
    [InlineData("album/.Trash-1000/song.wav")]
    [InlineData("album/song.exe")]
    [InlineData("album/song")]
    [InlineData("")]
    public async Task A_path_that_leaves_the_folder_hides_in_it_or_is_not_music_is_refused(string relativePath)
    {
        var result = await _ingest.BeginAsync(
            new LibraryUploadRequestDto(relativePath, 10, new string('a', 64), DateTimeOffset.UtcNow),
            TestContext.Current.CancellationToken);

        Assert.Equal(IngestOutcome.Invalid, result.Outcome);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_music));
        Assert.False(Directory.Exists(Path.Combine(_root, "staging")));
    }

    [Theory]
    [InlineData("R.E.M./Out of Time/02 Losing My Religion.flac")]
    [InlineData("Artist/Album (Deluxe) [2019]/1-01 Song, Pt. 2.m4a")]
    [InlineData("just a file.mp3")]
    [InlineData("album/.38 Special.mp3")]
    public void An_ordinary_music_path_resolves_inside_the_folder(string relativePath)
    {
        var refusal = LibraryIngest.ResolveTarget(relativePath, [_music], out var target);

        Assert.Null(refusal);
        Assert.StartsWith(Path.GetFullPath(_music) + Path.DirectorySeparatorChar, target);
        Assert.EndsWith(Path.GetFileName(relativePath), target);
    }

    [Fact]
    public async Task A_server_with_no_music_folder_says_so_rather_than_inventing_one()
    {
        var ingest = new LibraryIngest(
            _library, () => [Path.Combine(_root, "not-there")], Path.Combine(_root, "staging"),
            new Flower.Importer.Importer(NullLogger<Flower.Importer.Importer>.Instance), NullLogger.Instance, new FakeAudioProbe());

        var result = await ingest.BeginAsync(RequestFor("a.wav", SongBytes("A")), TestContext.Current.CancellationToken);

        Assert.Equal(IngestOutcome.CannotWrite, result.Outcome);
    }

    // A server that restarted in the middle forgot the upload, not the bytes.
    [Fact]
    public async Task A_piece_for_an_upload_this_server_does_not_know_is_told_to_begin_again()
    {
        var result = await _ingest.AppendAsync(new string('a', 64) + "-10", 0, new byte[10], TestContext.Current.CancellationToken);

        Assert.Equal(IngestOutcome.UnknownUpload, result.Outcome);
    }

    [Fact]
    public async Task A_new_version_that_is_not_the_format_it_is_named_as_is_refused_and_the_song_is_left_alone()
    {
        var good = SongBytes("A");
        await UploadAsync("a.wav", good);
        var id = _library.Tracks.Single().Id.ToKey();

        var result = await UploadReplacementAsync(id, "a.flac", SongBytes("A", seed: 2));

        Assert.Equal(IngestOutcome.Invalid, result.Outcome);
        Assert.Equal(good, File.ReadAllBytes(Path.Combine(_music, "a.wav")));
        Assert.Equal(["a.wav"], Directory.EnumerateFiles(_music).Select(Path.GetFileName));
    }

    // ── A music folder that runs out of space ────────────────────────────

    [Fact]
    public async Task A_replacement_that_runs_out_of_space_leaves_the_song_as_it_was_and_can_be_retried()
    {
        var good = SongBytes("A");
        await UploadAsync("a.wav", good);
        var id = _library.Tracks.Single().Id.ToKey();
        var newer = SongBytes("A", seed: 2);

        _diskFull = true;
        var refused = await UploadReplacementAsync(id, "a.wav", newer);

        Assert.Equal(IngestOutcome.CannotWrite, refused.Outcome);
        Assert.Equal(good, File.ReadAllBytes(Path.Combine(_music, "a.wav")));
        Assert.Equal(["a.wav"], Directory.EnumerateFiles(_music).Select(Path.GetFileName));

        _diskFull = false;
        var retried = await UploadReplacementAsync(id, "a.wav", newer);

        Assert.Equal(IngestOutcome.Completed, retried.Outcome);
        Assert.Equal(newer, File.ReadAllBytes(Path.Combine(_music, "a.wav")));
        Assert.Equal(["a.wav"], Directory.EnumerateFiles(_music).Select(Path.GetFileName));
    }

    [Fact]
    public async Task A_new_upload_that_runs_out_of_space_leaves_nothing_behind_to_read_as_a_conflict()
    {
        var bytes = SongBytes("A");

        _diskFull = true;
        var refused = await UploadAsync("a.wav", bytes);

        Assert.Equal(IngestOutcome.CannotWrite, refused.Outcome);
        Assert.Empty(Directory.EnumerateFiles(_music));

        _diskFull = false;
        var retried = await UploadAsync("a.wav", bytes);

        Assert.Equal(IngestOutcome.Completed, retried.Outcome);
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(_music, "a.wav")));
    }

    // ── What becomes of the file a new version replaces ──────────────────

    private static readonly TimeSpan Ten = TimeSpan.FromSeconds(10);

    private byte[] LongSong(byte seed = 1, TimeSpan? duration = null, string title = "A") =>
        File.ReadAllBytes(TaggedAudioFile.Create(_source, $"{Guid.NewGuid():N}.wav", title, seed: seed, duration: duration ?? Ten));

    private byte[] Mp3(int bitrate = 128, TimeSpan? duration = null, string title = "A") =>
        File.ReadAllBytes(SyntheticMp3.Create(_source, $"{Guid.NewGuid():N}.mp3", title, duration ?? Ten, bitrate));

    private async Task<string> HeldAsync(string relativePath, byte[] bytes)
    {
        var result = await UploadAsync(relativePath, bytes);
        Assert.Equal(IngestOutcome.Completed, result.Outcome);
        return result.Status!.TrackId!;
    }

    private async Task<IngestResult> UploadAsync(LibraryUploadRequestDto request, byte[] bytes)
    {
        var result = await _ingest.BeginAsync(request, TestContext.Current.CancellationToken);
        while (result is { Outcome: IngestOutcome.Accepted, Status: { UploadId: { } id, Offset: var offset } })
            result = await _ingest.AppendAsync(id, offset, bytes.AsMemory((int)offset, (int)Math.Min(1 << 20, bytes.Length - offset)), TestContext.Current.CancellationToken);
        return result;
    }

    // UF-26. Half a WAV says it is as long as ever: only decoding it tells.
    [Fact]
    public async Task A_version_that_has_been_cut_short_is_refused_and_the_good_file_stays()
    {
        var good = LongSong();
        var id = await HeldAsync("a.wav", good);
        var damaged = LongSong(seed: 2)[..(good.Length / 2)];

        var result = await UploadReplacementAsync(id, "a.wav", damaged);

        Assert.Equal(IngestOutcome.CutShort, result.Outcome);
        Assert.Equal(good, File.ReadAllBytes(Path.Combine(_music, "a.wav")));
        Assert.Empty(_library.ReplacedFiles);
        Assert.Equal(["a.wav"], Directory.EnumerateFileSystemEntries(_music).Select(Path.GetFileName));
    }

    // An MP3 cut short says how long it now is, so it is held against the old.
    [Fact]
    public async Task A_version_much_shorter_than_the_one_it_replaces_is_refused()
    {
        var id = await HeldAsync("a.mp3", Mp3(duration: TimeSpan.FromSeconds(60)));

        var result = await UploadReplacementAsync(id, "a.mp3", Mp3(duration: TimeSpan.FromSeconds(30)));

        Assert.Equal(IngestOutcome.CutShort, result.Outcome);
    }

    [Fact]
    public async Task A_shorter_version_somebody_chose_is_taken_and_the_old_one_kept()
    {
        var old = LongSong();
        var id = await HeldAsync("a.wav", old);
        var chosen = LongSong(seed: 2, duration: TimeSpan.FromSeconds(4));

        var result = await UploadAsync(RequestFor("a.wav", chosen) with { ReplacesTrackId = id, Confirmed = true }, chosen);

        Assert.Equal(IngestOutcome.Completed, result.Outcome);
        Assert.Equal(chosen, File.ReadAllBytes(Path.Combine(_music, "a.wav")));
        Assert.Equal(old, File.ReadAllBytes(Assert.Single(_library.ReplacedFiles).Path));
    }

    [Fact]
    public async Task The_old_file_of_a_new_recording_is_set_aside_where_no_scan_finds_it()
    {
        var old = LongSong();
        var id = await HeldAsync("Artist/Album/a.wav", old);

        await UploadReplacementAsync(id, "a.wav", LongSong(seed: 2));

        var kept = Assert.Single(_library.ReplacedFiles);
        Assert.Equal(old, File.ReadAllBytes(kept.Path));
        Assert.Equal(id, kept.TrackId.ToKey());
        Assert.Equal(["a.wav"], Flower.Importer.Importer.ScannableFiles(_music, _music).Select(Path.GetFileName));
    }

    [Fact]
    public async Task A_retagged_file_leaves_no_old_one_behind()
    {
        var id = await HeldAsync("a.wav", LongSong(title: "Teh Song"));

        var result = await UploadReplacementAsync(id, "a.wav", LongSong(title: "The Song"));

        Assert.Equal(IngestOutcome.Completed, result.Outcome);
        Assert.Equal("The Song", _library.Tracks.Single().Title);
        Assert.Empty(_library.ReplacedFiles);
        Assert.Equal(["a.wav"], Directory.EnumerateFileSystemEntries(_music).Select(Path.GetFileName));
    }

    [Fact]
    public async Task A_server_that_cannot_decode_keeps_every_old_file()
    {
        _probe.CanDecode = false;
        var id = await HeldAsync("a.wav", LongSong(title: "Teh Song"));

        await UploadReplacementAsync(id, "a.wav", LongSong(title: "The Song"));

        Assert.Single(_library.ReplacedFiles);
    }

    // ── A better file, of another kind ───────────────────────────────────

    [Fact]
    public async Task A_lossless_file_takes_an_mp3s_place_under_its_name_and_the_song_is_the_same_song()
    {
        var old = Mp3();
        var id = await HeldAsync("Artist/a.mp3", old);
        _library.Tracks.Single().PlayCount = 7;
        var better = LongSong();

        var result = await UploadReplacementAsync(id, "somewhere/else.wav", better);

        Assert.Equal(IngestOutcome.Completed, result.Outcome);
        Assert.Equal("Artist/a.wav", result.Status!.RelativePath);
        var track = Assert.Single(_library.Tracks);
        Assert.Equal(id, track.Id.ToKey());
        Assert.Equal(7, track.PlayCount);
        Assert.NotNull(track.FileReplacedAt);
        Assert.Equal(better, File.ReadAllBytes(Path.Combine(_music, "Artist", "a.wav")));
        Assert.False(File.Exists(Path.Combine(_music, "Artist", "a.mp3")));
        Assert.Equal(old, File.ReadAllBytes(Assert.Single(_library.ReplacedFiles).Path));
    }

    [Fact]
    public async Task A_replacement_whose_new_name_is_taken_is_a_conflict_and_touches_neither_file()
    {
        var mp3 = Mp3();
        var wav = LongSong(title: "Another Song");
        var id = await HeldAsync("a.mp3", mp3);
        await HeldAsync("a.wav", wav);

        var result = await UploadReplacementAsync(id, "a.wav", LongSong(seed: 2));

        Assert.Equal(IngestOutcome.Conflict, result.Outcome);
        Assert.Equal(mp3, File.ReadAllBytes(Path.Combine(_music, "a.mp3")));
        Assert.Equal(wav, File.ReadAllBytes(Path.Combine(_music, "a.wav")));
    }

    // Before a byte is sent: converting a library to something smaller must
    // not upload the whole of it to be told no.
    [Fact]
    public async Task A_lesser_version_nobody_chose_is_refused_before_it_is_sent()
    {
        var id = await HeldAsync("a.wav", LongSong());
        var mp3 = Mp3();

        var result = await _ingest.BeginAsync(
            RequestFor("a.mp3", mp3) with { ReplacesTrackId = id, Quality = new AudioQuality("MP3", false, 0, 44100, 128) },
            TestContext.Current.CancellationToken);

        Assert.Equal(IngestOutcome.LesserVersion, result.Outcome);
    }

    [Fact]
    public async Task A_lesser_version_that_did_not_say_so_is_refused_once_it_is_read()
    {
        var old = Mp3(bitrate: 320);
        var id = await HeldAsync("a.mp3", old);

        var result = await UploadReplacementAsync(id, "a.mp3", Mp3(bitrate: 128));

        Assert.Equal(IngestOutcome.LesserVersion, result.Outcome);
        Assert.Equal(old, File.ReadAllBytes(Path.Combine(_music, "a.mp3")));
    }

    [Fact]
    public async Task A_chosen_file_can_take_the_songs_tags_rather_than_bring_its_own()
    {
        var id = await HeldAsync("a.mp3", Mp3(title: "The Song"));
        var untagged = LongSong(title: "track01");

        var result = await UploadAsync(
            RequestFor("track01.wav", untagged) with { ReplacesTrackId = id, Confirmed = true, KeepTags = true }, untagged);

        Assert.Equal(IngestOutcome.Completed, result.Outcome);
        Assert.Null(result.Status!.TagEdits);
        using var file = TagLib.File.Create(Path.Combine(_music, "a.wav"));
        Assert.Equal("The Song", file.Tag.Title);
        Assert.Equal("Album", file.Tag.Album);
        Assert.Equal("The Song", _library.Tracks.Single().Title);
    }

    // ── Putting one back ─────────────────────────────────────────────────

    [Fact]
    public async Task Restoring_a_replaced_file_makes_it_the_songs_again_and_sets_the_other_aside()
    {
        var mp3 = Mp3();
        var wav = LongSong();
        var id = await HeldAsync("a.mp3", mp3);
        await UploadReplacementAsync(id, "a.wav", wav);
        var replacedAt = _library.Tracks.Single().FileReplacedAt;

        var result = await _ingest.RestoreReplacedAsync(_library.ReplacedFiles.Single().Path, TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded);
        var track = Assert.Single(_library.Tracks);
        Assert.Equal(id, track.Id.ToKey());
        Assert.Equal(Path.Combine(_music, "a.mp3"), track.Path);
        Assert.Equal(mp3, File.ReadAllBytes(track.Path!));
        Assert.True(track.FileReplacedAt > replacedAt);
        Assert.Equal(wav, File.ReadAllBytes(Assert.Single(_library.ReplacedFiles).Path));
    }

    [Fact]
    public async Task A_replaced_file_whose_song_has_gone_goes_back_where_it_was()
    {
        var old = LongSong();
        var id = await HeldAsync("a.wav", old);
        await UploadReplacementAsync(id, "a.wav", LongSong(seed: 2));
        LibraryRemoval.Remove(_library, _library.Tracks, deleteFiles: false, NullLogger.Instance);
        File.Delete(Path.Combine(_music, "a.wav"));

        var result = await _ingest.RestoreReplacedAsync(_library.ReplacedFiles.Single().Path, TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded);
        Assert.Equal(old, File.ReadAllBytes(Path.Combine(_music, "a.wav")));
        Assert.False(_library.IsExcludedPath(Path.Combine(_music, "a.wav")));
        Assert.Empty(_library.ReplacedFiles);
    }

    [Fact]
    public async Task Deleting_files_for_good_takes_the_replaced_ones_and_never_the_songs_own()
    {
        var id = await HeldAsync("a.wav", LongSong());
        await UploadReplacementAsync(id, "a.wav", LongSong(seed: 2));
        var aside = _library.ReplacedFiles.Single().Path;

        var (deleted, _) = LibraryRemoval.DeleteRemovedFiles(
            _library, [aside, Path.Combine(_music, "a.wav")], [_music], NullLogger.Instance);

        Assert.Equal(1, deleted);
        Assert.Empty(_library.ReplacedFiles);
        Assert.Equal(["a.wav"], Directory.EnumerateFileSystemEntries(_music).Select(Path.GetFileName));
    }
}
