using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

using Flower.Models;
using Flower.Services;

namespace Flower.Tests.TestSupport;

// A Flower.Server's sync surface over a real socket, backed by a real Library
// and answering through the same code the server's SyncEndpoints does -
// LibraryDtoMapper for the catalog, PlaylistRevisions for playlists and their
// revisions, Library.MergeReportedTrackState for track state. What
// it leaves out is the trust boundary (no signature is checked), which
// Flower.Server.Tests covers against the real host; what it adds is the one
// thing that host cannot give a client test, which is a port LibrarySyncService
// and PlaylistSyncService can actually dial.
//
// Everything a scenario might want to do to the server between two syncs -
// retag, delete, rescan, edit a playlist - is done to Library directly. A
// playlist edited there is given a revision, as the real server's would be.
public sealed class SimulatedFlowerServer : IDisposable
{
    public const string LibraryPath = "/api/flower/v1/library";
    public const string ListeningPath = "/api/flower/v1/listening";
    public const string PlaylistsPath = "/api/flower/v1/playlists";
    public const string ChangesPath = PlaylistChangesClient.Path;
    public const string TrackStatePath = "/api/flower/v1/track-state";
    public const string RemoveFromLibraryPath = "/api/admin/library/remove";
    public const string UploadsPath = "/api/admin/library/uploads";
    public const string MovePath = "/api/admin/library/move";
    public const string TagsPath = "/api/admin/library/tags";
    public const string ArtworkPath = "/api/admin/library/artwork";
    public const string CoverArtPath = "/api/flower/v1/cover-art";
    public const string DownloadPath = "/api/flower/v1/download";

    // The admin surface answers camelCase (AdminEndpoints' own options).
    private static readonly JsonSerializerOptions AdminJson = new(JsonSerializerDefaults.Web);

    // False makes the server unreachable for admin calls - a 503, the way a
    // proxy in front of a server that is down answers.
    public bool AdminReachable { get; set; } = true;

    // SyncEndpoints' own options: PascalCase, nulls omitted, read case-insensitively.
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
    };

    private readonly FakePeerHttpServer _http;

    public Library Library { get; }
    public string Fingerprint { get; }

    // The server's playlist revisions, deletions included.
    public PlaylistRevisions PlaylistRevisions { get; }
    private readonly InMemoryPlaylistRevisionStore _revisionStore = new();

    // How far this server's clock has moved past the real one - by an hour at
    // every Restore. A restore takes far longer than a millisecond, and the
    // revision clock relies on that: a scenario restoring in the same
    // millisecond as its last writes would be handed back numbers already
    // issued for other versions.
    private long _clockAhead;

    // Whether the device dialling in is one the server made an admin - what
    // TrustedPeerStore.IsAdmin answers on the real host.
    public bool CallerIsAdmin { get; set; } = true;

    // Runs once after GET /playlists captures its answer, before any bytes
    // reach the client - the window in which another client's push can land
    // between this client's read and its write. Closing the response after
    // the hook is too late: Content-Length lets the client proceed earlier.
    public Action? AfterNextPlaylistsGet { get; set; }

    public List<string> Requests { get; } = new();
    public int PlaylistChangesCount { get; private set; }

    // True makes POST /playlists/changes fail with a 500, taking nothing - the
    // way a server a release behind answers a playlist it cannot read.
    public bool FailsPlaylistChanges { get; set; }

    // True makes the next POST /playlists/changes take every change and then
    // answer 500, as if the answer were lost on the way back.
    public bool LosesNextChangesAnswer { get; set; }

    // Runs as the next download is asked for, before it is answered.
    public Action? BeforeNextDownload { get; set; }

    // Runs once the next catalog is read, before it is sent: the window in
    // which a device unpairs with the answer on its way.
    public Action? AfterNextLibraryGet { get; set; }

    // Rewrites each song of the catalogs it sends, as a hostile or broken
    // server would.
    public Func<TrackDto, TrackDto>? RewriteSongs { get; set; }

    // True makes every cover a 404, as from a server that cannot read its files.
    public bool CannotReadCovers { get; set; }

    // Runs as the next POST /playlists/changes arrives, and is awaited before
    // the change is applied - the window in which another device's change,
    // or its whole sync, lands first.
    public Func<Task>? BeforeNextChanges { get; set; }

    // Where this server keeps its music, when a test gives it somewhere - the
    // folder an upload lands in (LibraryIngest) and the one RelativePath is
    // relative to. Null leaves the server with paths that name no real file,
    // which is all most scenarios need.
    public string? MusicFolder { get; }

    private readonly LibraryIngest? _ingest;

    // Where an upload asking to be filed by format goes (LibraryIngest).
    public SongPathFormat SongPathFormat { get; set; } = SongPathFormat.Default;

    // What POST /library/removed/restore does for a replaced file.
    public Task<ReplacementResult> RestoreReplacedAsync(string path) => _ingest!.RestoreReplacedAsync(path);

    public SimulatedFlowerServer(IEnumerable<Track> tracks, string fingerprint = "server-fp", string? musicFolder = null)
    {
        Library = new Library(tracks.ToList()) { DatesChangedFiles = true };
        PlaylistRevisions = new PlaylistRevisions(
            Library, _revisionStore, () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + _clockAhead);
        PlaylistRevisions.Start();
        Fingerprint = fingerprint;
        MusicFolder = musicFolder;
        if (musicFolder != null)
        {
            Directory.CreateDirectory(musicFolder);
            _ingest = new LibraryIngest(
                Library, () => [musicFolder], musicFolder + "-staging",
                new Flower.Importer.Importer(Microsoft.Extensions.Logging.Abstractions.NullLogger<Flower.Importer.Importer>.Instance),
                Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, new FakeAudioProbe(),
                songPathFormat: () => SongPathFormat);
        }

        _http = new FakePeerHttpServer(HandleAsync);
    }

    // AdminEndpoints.ToResult: the outcome as the status a device acts on, and
    // a refusal as the same problem document.
    private static async Task WriteIngestResultAsync(HttpListenerContext context, IngestResult result)
    {
        byte[] bytes;
        if (result.Outcome is IngestOutcome.Accepted or IngestOutcome.Completed)
        {
            context.Response.StatusCode = 200;
            context.Response.ContentType = "application/json";
            bytes = result.Moved != null
                ? JsonSerializer.SerializeToUtf8Bytes(result.Moved, AdminJson)
                : JsonSerializer.SerializeToUtf8Bytes(result.Status, AdminJson);
        }
        else
        {
            var (status, code) = IngestResult.Refusal(result.Outcome);
            context.Response.StatusCode = status;
            context.Response.ContentType = FlowerProblem.ContentType;
            bytes = System.Text.Encoding.UTF8.GetBytes(FlowerProblem.Serialize(FlowerProblem.Create(status, code, result.Error)));
        }

        context.Response.ContentLength64 = bytes.Length;
        await context.Response.OutputStream.WriteAsync(bytes);
    }

    // Whose playlists a request reads and writes, by the rule SyncEndpoints
    // applies - from the caller's fingerprint and CallerIsAdmin, since this
    // server checks no signature.
    private string ListenerOf(HttpListenerContext context) =>
        Listeners.For(context.Request.Headers["X-Flower-Fingerprint"] ?? "", CallerIsAdmin);

    // The admin filter's two refusals, for the upload routes. True when the
    // request may go on.
    private bool AdmitsAdmin(HttpListenerContext context)
    {
        if (!AdminReachable || _ingest == null)
        {
            context.Response.StatusCode = 503;
            return false;
        }
        if (!CallerIsAdmin)
        {
            context.Response.StatusCode = 403;
            return false;
        }

        return true;
    }

    // The playlists and their revisions as they stand, for Restore to put
    // back - a backup of the server's flower.db, in effect.
    public ServerBackup TakeBackup() => new(
        Library.Playlists.Select(PlaylistSyncMapper.ToDto).ToList(),
        Library.Playlists.ToDictionary(p => p.Id, p => p.Listener),
        _revisionStore.Load());

    // The server restored from that backup: everything since is gone, with
    // no record of anyone deleting it.
    public void Restore(ServerBackup backup)
    {
        var index = new PlaylistTrackIndex(Library.Tracks);
        _revisionStore.Replace(backup.Revisions);
        Library.ResetPlaylists(backup.Playlists
            .Select(dto => PlaylistSyncMapper.ToPlaylist(dto, index, listener: backup.Listeners[dto.Id]))
            .ToList());
        _clockAhead += 3_600_000;
        PlaylistRevisions.Start();
    }

    public sealed record ServerBackup(
        List<PlaylistSyncPlaylistDto> Playlists,
        Dictionary<Guid, string> Listeners,
        Dictionary<(string Listener, Guid Id), List<PlaylistRevision>> Revisions);

    public DiscoveredDevice Device => new()
    {
        InstanceName = "server",
        BaseUri = NetworkDiscoveryService.HttpOrigin(new IPEndPoint(IPAddress.Loopback, _http.Port)),
        Fingerprint = Fingerprint,
        WeAreAdmin = CallerIsAdmin,
        Alias = "Server",
        ProtocolMajor = SyncProtocol.MajorVersion,
        Capabilities = SyncProtocol.Capabilities,
        // What /info would say right now: DiscoveryEndpoints tells it to an
        // owner's device only.
        LibraryToken = Library.ChangeToken,
        ListeningToken = CallerIsAdmin ? Library.ListeningToken : "",
    };

    private async Task HandleAsync(HttpListenerContext context)
    {
        var path = context.Request.Url?.AbsolutePath ?? "";
        var method = context.Request.HttpMethod;
        lock (Requests)
            Requests.Add($"{method} {path}");

        try
        {
            switch (method, path)
            {
                case ("GET", LibraryPath):
                    await ServeLibraryAsync(context);
                    return;
                case ("GET", ListeningPath):
                    await ServeListeningAsync(context);
                    return;
                case ("GET", PlaylistsPath):
                    var manifest = PlaylistRevisions.ManifestFor(ListenerOf(context), Fingerprint);
                    var after = AfterNextPlaylistsGet;
                    AfterNextPlaylistsGet = null;
                    after?.Invoke();
                    await WriteJsonAsync(context, manifest);
                    return;
                case ("POST", ChangesPath):
                {
                    if (FailsPlaylistChanges)
                    {
                        context.Response.StatusCode = 500;
                        return;
                    }
                    var before = BeforeNextChanges;
                    BeforeNextChanges = null;
                    if (before != null)
                        await before();
                    var request = await ReadJsonAsync<PlaylistChangesRequestDto>(context);
                    var answer = PlaylistRevisions.ApplyChanges(request!, ListenerOf(context));
                    PlaylistChangesCount++;
                    if (LosesNextChangesAnswer)
                    {
                        LosesNextChangesAnswer = false;
                        context.Response.StatusCode = 500;
                        return;
                    }
                    await WriteJsonAsync(context, answer);
                    return;
                }
                case ("POST", TrackStatePath):
                {
                    var report = await ReadJsonAsync<TrackStateReportDto>(context);
                    var fingerprint = context.Request.Headers["X-Flower-Fingerprint"] ?? "";
                    var merged = Library.MergeReportedTrackStateWithTokens(fingerprint, report!.Tracks, CallerIsAdmin);
                    context.Response.Headers[TrackStateReportHeaders.LibraryToken] = merged.LibraryToken;
                    context.Response.Headers[TrackStateReportHeaders.ListeningToken] = merged.ListeningToken;
                    context.Response.Headers[TrackStateReportHeaders.PreviousLibraryToken] = merged.PreviousLibraryToken;
                    context.Response.Headers[TrackStateReportHeaders.PreviousListeningToken] = merged.PreviousListeningToken;
                    context.Response.StatusCode = 204;
                    return;
                }
                case ("POST", RemoveFromLibraryPath):
                {
                    if (!AdminReachable)
                    {
                        context.Response.StatusCode = 503;
                        return;
                    }
                    if (!CallerIsAdmin)
                    {
                        context.Response.StatusCode = 403;
                        return;
                    }

                    using var reader = new StreamReader(context.Request.InputStream);
                    var request = JsonSerializer.Deserialize<LibraryRemovalRequestDto>(await reader.ReadToEndAsync(), AdminJson)!;
                    var tracks = request.TrackIds.Select(Library.Find).OfType<Track>().ToList();
                    var result = LibraryRemoval.Remove(Library, tracks, request.DeleteFiles,
                        Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(
                        new LibraryRemovalResponseDto(result.Removed, result.FilesTrashed, result.FilesDeleted, result.FilesNotDeleted.Count), AdminJson);
                    context.Response.ContentType = "application/json";
                    context.Response.ContentLength64 = bytes.Length;
                    await context.Response.OutputStream.WriteAsync(bytes);
                    return;
                }
                case ("POST", UploadsPath):
                {
                    if (!AdmitsAdmin(context))
                        return;

                    using var reader = new StreamReader(context.Request.InputStream);
                    var request = JsonSerializer.Deserialize<LibraryUploadRequestDto>(await reader.ReadToEndAsync(), AdminJson)!;
                    await WriteIngestResultAsync(context, await _ingest!.BeginAsync(request));
                    return;
                }
                case ("POST", MovePath):
                {
                    if (!AdmitsAdmin(context))
                        return;

                    using var reader = new StreamReader(context.Request.InputStream);
                    var request = JsonSerializer.Deserialize<LibraryMoveRequestDto>(await reader.ReadToEndAsync(), AdminJson)!;
                    await WriteIngestResultAsync(context, await _ingest!.MoveAsync(request));
                    return;
                }
                case ("PUT" or "DELETE", ArtworkPath):
                {
                    if (!AdmitsAdmin(context))
                        return;

                    using var body = new MemoryStream();
                    await context.Request.InputStream.CopyToAsync(body);
                    var ids = context.Request.QueryString["ids"]!.Split(',').ToList();
                    var at = DateTimeOffset.Parse(context.Request.QueryString["editedAt"]!,
                        System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind);
                    var art = method == "PUT"
                        ? new LocalAlbumArt(body.ToArray(), LocalAlbumArtReader.MimeTypeForBytes(body.ToArray()) ?? "image/png")
                        : null;
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(
                        TrackArtwork.ApplyEdit(Library, ids, at, art, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
                            context.Request.QueryString["to"] == "folder" ? ArtworkPlacement.Folder : ArtworkPlacement.Files), AdminJson);
                    context.Response.ContentType = "application/json";
                    context.Response.ContentLength64 = bytes.Length;
                    await context.Response.OutputStream.WriteAsync(bytes);
                    return;
                }
                // MediaEndpoints.GetCoverArt, for a song id: the picture in
                // that song's file, or 404.
                case ("GET", CoverArtPath):
                {
                    var art = !CannotReadCovers && Library.Find(context.Request.QueryString["id"]) is { Path: { } file }
                        ? LocalAlbumArtReader.ForFile(file)
                        : null;
                    if (art == null)
                    {
                        context.Response.StatusCode = 404;
                        return;
                    }

                    context.Response.ContentType = art.MimeType;
                    context.Response.ContentLength64 = art.Bytes.Length;
                    await context.Response.OutputStream.WriteAsync(art.Bytes);
                    return;
                }
                // MediaEndpoints.Download: the song's file, whole.
                case ("GET", DownloadPath):
                {
                    var beforeDownload = BeforeNextDownload;
                    BeforeNextDownload = null;
                    beforeDownload?.Invoke();
                    if (Library.Find(context.Request.QueryString["id"]) is not { Path: { } file } || !File.Exists(file))
                    {
                        context.Response.StatusCode = 404;
                        return;
                    }

                    var bytes = await File.ReadAllBytesAsync(file);
                    context.Response.ContentType = "application/octet-stream";
                    context.Response.ContentLength64 = bytes.Length;
                    await context.Response.OutputStream.WriteAsync(bytes);
                    return;
                }
                case ("POST", TagsPath):
                {
                    if (!AdmitsAdmin(context))
                        return;

                    using var reader = new StreamReader(context.Request.InputStream);
                    var request = JsonSerializer.Deserialize<LibraryTagEditsRequestDto>(await reader.ReadToEndAsync(), AdminJson)!;
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(
                        TrackTags.ApplyEdits(Library, request.Edits, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance), AdminJson);
                    context.Response.ContentType = "application/json";
                    context.Response.ContentLength64 = bytes.Length;
                    await context.Response.OutputStream.WriteAsync(bytes);
                    return;
                }
                case ("PUT", _) when path.StartsWith(UploadsPath + "/", StringComparison.Ordinal):
                {
                    if (!AdmitsAdmin(context))
                        return;

                    using var body = new MemoryStream();
                    await context.Request.InputStream.CopyToAsync(body);
                    var uploadId = Uri.UnescapeDataString(path[(UploadsPath.Length + 1)..]);
                    var offset = long.Parse(context.Request.QueryString["offset"]!);
                    await WriteIngestResultAsync(context, await _ingest!.AppendAsync(uploadId, offset, body.ToArray()));
                    return;
                }
                default:
                    context.Response.StatusCode = 404;
                    return;
            }
        }
        finally
        {
            context.Response.Close();
        }
    }

    // SyncEndpoints.GetLibrary: only tracks with a file here, the token as the ETag.
    private async Task ServeLibraryAsync(HttpListenerContext context)
    {
        var token = Library.ChangeToken;
        context.Response.Headers["ETag"] = token;
        if (context.Request.Headers["If-None-Match"] == token)
        {
            context.Response.StatusCode = 304;
            return;
        }

        var listening = Library.ListeningToken;

        var paths = MusicFolder == null ? null : PathRules.For([MusicFolder]);
        var songs = Library.Snapshot.Albums
            .SelectMany(album => album.Tracks.Select(track => (Track: track, Album: album)))
            .Where(song => song.Track.Path != null)
            .Select(song => LibraryDtoMapper.ToTrackDto(song.Track, Fingerprint, paths, song.Album))
            .Select(song => CallerIsAdmin ? song : LibraryDtoMapper.ForGuest(song, context.Request.Headers["X-Flower-Fingerprint"] ?? ""))
            .Select(song => RewriteSongs?.Invoke(song) ?? song)
            .ToList();
        var removed = Library.RemovedTracks.Where(r => r.Deliberate).Select(r => r.Track.Id.ToKey()).ToList();
        var afterGet = AfterNextLibraryGet;
        AfterNextLibraryGet = null;
        afterGet?.Invoke();
        await WriteJsonAsync(context, new LibrarySyncManifestDto(Fingerprint, songs, removed, CallerIsAdmin ? listening : null));
    }

    // SyncEndpoints.GetListening: owners only, 409 for a token it cannot count from.
    private async Task ServeListeningAsync(HttpListenerContext context)
    {
        if (!CallerIsAdmin)
        {
            context.Response.StatusCode = 403;
            return;
        }
        if (Library.ListeningSince(context.Request.QueryString["since"]) is not { } since)
        {
            context.Response.StatusCode = 409;
            return;
        }

        var songs = since.Moved
            .Where(track => track.Path != null)
            .Select(track => LibraryDtoMapper.ToListeningDto(track, Fingerprint))
            .ToList();
        await WriteJsonAsync(context, new ListeningChangesDto(since.Token, songs));
    }

    private static async Task WriteJsonAsync<T>(HttpListenerContext context, T value)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, JsonOptions));
        context.Response.ContentType = "application/json";
        context.Response.ContentLength64 = bytes.Length;
        await context.Response.OutputStream.WriteAsync(bytes);
    }

    private static async Task<T?> ReadJsonAsync<T>(HttpListenerContext context)
    {
        using var reader = new StreamReader(context.Request.InputStream);
        return JsonSerializer.Deserialize<T>(await reader.ReadToEndAsync(), JsonOptions);
    }

    public void Dispose() => _http.Dispose();
}
