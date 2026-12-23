using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;

using Flower.Persistence;

using Microsoft.Extensions.Logging;

namespace Flower.Services;

// Raised for any non-success response, so callers can surface the server's own
// message instead of a bare status code - "A device cannot revoke itself." is
// worth showing verbatim.
//
// inner carries the underlying parse failure when there was one - see
// ServerAdminClient.ReadJsonAsync. It is there to be logged, not shown: the
// message is what a reader can act on, and the JsonException under it says
// nothing they could.
public sealed class ServerAdminException(HttpStatusCode status, string message, Exception? inner = null, string? code = null)
    : Exception(message, inner)
{
    public HttpStatusCode Status { get; } = status;

    // The refusal's ProblemCodes entry, when the server sent a problem
    // document; null for anything else - a proxy's error page, an empty body.
    // What to act on when a status is shared by more than one reason: a 503
    // is a scan, a music folder it cannot write, or a proxy whose server is
    // down, and only the code tells them apart.
    public string? Code { get; } = code;

    // The two the UI treats specially: not paired at all, versus paired but not
    // an admin. Both are ordinary outcomes of clicking the button, not faults.
    public bool IsAuthFailure => Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;
}

// Typed client for a Flower server's admin API.
//
// Authentication is left to the caller through authorize, but there is only one
// way to authenticate now: an IPeerCredentials signature. The browser used to be
// the exception, presenting a server-minted session token because
// .NET-for-WebAssembly cannot sign - it now signs through WebCrypto like every
// other head (see BrowserPeerCredentials), which is why ForSession and the
// bearer path it fed are gone. The delegate stays because tests still supply
// their own, and because the admin surface has no business knowing how a caller
// proved itself.
public sealed class ServerAdminClient(
    HttpClient http,
    Func<Uri> baseAddress,
    Func<HttpRequestMessage, byte[], Task> authorize,
    Func<string?>? explainUnauthorized = null,
    ILogger? logger = null)
{
    // Web defaults for the naming policy (the server answers camelCase), but with
    // the source-generated resolver supplying the metadata: Flower.Web is trimmed,
    // and a trimmed build has reflection-based serialization disabled entirely, so
    // resolving these types by reflection throws there rather than merely being
    // slower. See FlowerJsonContext.
    private static readonly JsonSerializerOptions Json =
        new(JsonSerializerDefaults.Web) { TypeInfoResolver = FlowerJsonContext.Default };

    // Every serializer call below goes through a JsonTypeInfo rather than through
    // the options directly. The options-shaped overloads are marked
    // RequiresUnreferencedCode whatever resolver they are handed - the trimmer
    // cannot see that this one is source-generated - so on the browser head they
    // are a warning the whole way up. Resolving the metadata out of Json first
    // says the same thing in a shape the trimmer can check, and resolving it out
    // of *Json* specifically rather than off FlowerJsonContext.Default is what
    // keeps the wire camelCase: that policy is one of the Web defaults on these
    // options, and the context itself serves PascalCase local files too.
    private static JsonTypeInfo<T> TypeInfo<T>() => (JsonTypeInfo<T>)Json.GetTypeInfo(typeof(T));

    public ServerAdminClient(
        HttpClient http,
        Uri baseAddress,
        Func<HttpRequestMessage, byte[], Task> authorize,
        Func<string?>? explainUnauthorized = null,
        ILogger? logger = null) : this(http, () => baseAddress, authorize, explainUnauthorized, logger)
    {
    }

    // Asked for each request: a server moves between addresses (home, tailnet)
    // under a client that a page keeps.
    public Uri BaseAddress => baseAddress();

    public Task<ServerSettingsDto> GetSettingsAsync(CancellationToken ct = default) =>
        SendAsync<ServerSettingsDto>(HttpMethod.Get, "/api/admin/settings", null, ct);

    public Task<ServerSettingsDto> UpdateSettingsAsync(ServerSettingsUpdateDto update, CancellationToken ct = default) =>
        SendAsync<ServerSettingsDto>(HttpMethod.Put, "/api/admin/settings", update, ct);

    public Task<List<AdminDeviceDto>> GetDevicesAsync(CancellationToken ct = default) =>
        SendAsync<List<AdminDeviceDto>>(HttpMethod.Get, "/api/admin/devices", null, ct);

    public Task ForgetDeviceAsync(string fingerprint, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Delete, $"/api/admin/devices/{Uri.EscapeDataString(fingerprint)}", null, ct);

    public Task<AdminPairingCodeDto> IssuePairingCodeAsync(bool grantsAdmin, CancellationToken ct = default) =>
        SendAsync<AdminPairingCodeDto>(
            HttpMethod.Post, $"/api/admin/pairing-codes?grantsAdmin={(grantsAdmin ? "true" : "false")}", null, ct);

    public Task<VibeStatusDto> GetVibeStatusAsync(CancellationToken ct = default) =>
        SendAsync<VibeStatusDto>(HttpMethod.Get, "/api/admin/vibe/status", null, ct);

    public Task<VibeStatusDto> RetryVibeAsync(CancellationToken ct = default) =>
        SendAsync<VibeStatusDto>(HttpMethod.Post, "/api/admin/vibe/retry", null, ct);

    public Task<VibeStatusDto> SetVibePausedAsync(bool paused, CancellationToken ct = default) =>
        SendAsync<VibeStatusDto>(HttpMethod.Post, paused ? "/api/admin/vibe/pause" : "/api/admin/vibe/resume", null, ct);

    public Task<ServerUpdateDto> GetUpdateAsync(CancellationToken ct = default) =>
        SendAsync<ServerUpdateDto>(HttpMethod.Get, "/api/admin/update", null, ct);

    public Task<ServerUpdateDto> CheckUpdateAsync(bool force, CancellationToken ct = default) =>
        SendAsync<ServerUpdateDto>(HttpMethod.Post, $"/api/admin/update/check?force={(force ? "true" : "false")}", null, ct);

    public Task<ServerUpdateDto> SetUpdateChannelAsync(string channel, CancellationToken ct = default) =>
        SendAsync<ServerUpdateDto>(HttpMethod.Post, $"/api/admin/update/channel?channel={Uri.EscapeDataString(channel)}", null, ct);

    public Task<ServerUpdateDto> InstallUpdateAsync(CancellationToken ct = default) =>
        SendAsync<ServerUpdateDto>(HttpMethod.Post, "/api/admin/update/install", null, ct);

    public Task<ServerUpdateDto> RestartServerAsync(CancellationToken ct = default) =>
        SendAsync<ServerUpdateDto>(HttpMethod.Post, "/api/admin/restart", null, ct);

    public Task<AdminLibraryStatusDto> GetLibraryStatusAsync(CancellationToken ct = default) =>
        SendAsync<AdminLibraryStatusDto>(HttpMethod.Get, "/api/admin/library", null, ct);

    public Task<AdminLibraryStatusDto> RescanAsync(CancellationToken ct = default) =>
        SendAsync<AdminLibraryStatusDto>(HttpMethod.Post, "/api/admin/library/rescan", null, ct);

    // "Remove from Library" on the server's own library - see AdminEndpoints'
    // POST /library/remove.
    public Task<LibraryRemovalResponseDto> RemoveFromLibraryAsync(
        LibraryRemovalRequestDto request, CancellationToken ct = default) =>
        SendAsync<LibraryRemovalResponseDto>(HttpMethod.Post, "/api/admin/library/remove", request, ct);

    // The two halves of handing the server a file - see LibraryIngest for the
    // server's side of each and LibraryMirrorService for what drives them.
    public Task<LibraryUploadStatusDto> BeginUploadAsync(
        LibraryUploadRequestDto request, CancellationToken ct = default) =>
        SendAsync<LibraryUploadStatusDto>(HttpMethod.Post, "/api/admin/library/uploads", request, ct);

    public async Task<LibraryUploadStatusDto> UploadChunkAsync(
        string uploadId, long offset, byte[] chunk, CancellationToken ct = default)
    {
        var path = $"/api/admin/library/uploads/{Uri.EscapeDataString(uploadId)}?offset={offset}";
        var response = await SendAsync(HttpMethod.Put, path, chunk, "application/octet-stream", ct);
        return await ReadJsonAsync<LibraryUploadStatusDto>(response, "PUT", path, ct);
    }

    public Task<List<RemovedFileDto>> GetRemovedFilesAsync(CancellationToken ct = default) =>
        SendAsync<List<RemovedFileDto>>(HttpMethod.Get, "/api/admin/library/removed", null, ct);

    public Task<RestoreRemovedFilesResponseDto> RestoreRemovedFilesAsync(
        RestoreRemovedFilesRequestDto request, CancellationToken ct = default) =>
        SendAsync<RestoreRemovedFilesResponseDto>(HttpMethod.Post, "/api/admin/library/removed/restore", request, ct);

    public Task<DeleteRemovedFilesResponseDto> DeleteRemovedFilesAsync(
        DeleteRemovedFilesRequestDto request, CancellationToken ct = default) =>
        SendAsync<DeleteRemovedFilesResponseDto>(HttpMethod.Post, "/api/admin/library/removed/delete", request, ct);

    // An owner's device moved one of its own files; the server's copy follows.
    public Task<LibraryMoveResponseDto> MoveInLibraryAsync(
        LibraryMoveRequestDto request, CancellationToken ct = default) =>
        SendAsync<LibraryMoveResponseDto>(HttpMethod.Post, "/api/admin/library/move", request, ct);

    // Artwork changed on this device, for the songs it was changed on - the
    // picture as the body, or none at all for a removal.
    public async Task<LibraryArtEditResponseDto> SetArtworkAsync(
        IReadOnlyList<string> trackIds, DateTimeOffset editedAt, byte[] bytes, string mimeType,
        ArtworkPlacement placement = ArtworkPlacement.Files, CancellationToken ct = default)
    {
        var path = ArtworkPath(trackIds, editedAt, placement);
        var response = await SendAsync(HttpMethod.Put, path, bytes, mimeType, ct);
        return await ReadJsonAsync<LibraryArtEditResponseDto>(response, "PUT", path, ct);
    }

    public async Task<LibraryArtEditResponseDto> RemoveArtworkAsync(
        IReadOnlyList<string> trackIds, DateTimeOffset editedAt,
        ArtworkPlacement placement = ArtworkPlacement.Files, CancellationToken ct = default)
    {
        var path = ArtworkPath(trackIds, editedAt, placement);
        var response = await SendAsync(HttpMethod.Delete, path, [], null, ct);
        return await ReadJsonAsync<LibraryArtEditResponseDto>(response, "DELETE", path, ct);
    }

    private static string ArtworkPath(IReadOnlyList<string> trackIds, DateTimeOffset editedAt, ArtworkPlacement placement) =>
        $"/api/admin/library/artwork?ids={Uri.EscapeDataString(string.Join(',', trackIds))}"
        + $"&editedAt={Uri.EscapeDataString(editedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture))}"
        + PlacementQuery(placement);

    // Where the server is to keep a cover (AdminEndpoints.PlacementOf):
    // nothing for the songs' files, which is what a server that predates the
    // choice does anyway.
    private static string PlacementQuery(ArtworkPlacement placement) =>
        placement == ArtworkPlacement.Folder ? "&to=folder" : "";

    // Tags edited on this device, for the server to write into its files.
    public Task<LibraryTagEditsResponseDto> EditTagsAsync(
        LibraryTagEditsRequestDto request, CancellationToken ct = default) =>
        SendAsync<LibraryTagEditsResponseDto>(HttpMethod.Post, "/api/admin/library/tags", request, ct);

    public Task<AdminLogSliceDto> GetLogAsync(int limit, long after, CancellationToken ct = default) =>
        SendAsync<AdminLogSliceDto>(HttpMethod.Get, $"/api/admin/logs?limit={limit}&after={after}", null, ct);

    // A paired device's own log, as last pushed to the server - the counterpart
    // to GetLogAsync above, which is the server's own. Throws
    // ServerAdminException with NotFound when that device has not pushed
    // anything yet, which the Logs tab shows as "no snapshot yet" rather than
    // as a failure.
    public Task<AdminDeviceLogDto> GetDeviceLogAsync(string fingerprint, int limit, CancellationToken ct = default) =>
        SendAsync<AdminDeviceLogDto>(
            HttpMethod.Get, $"/api/admin/devices/{Uri.EscapeDataString(fingerprint)}/logs?limit={limit}", null, ct);

    // Replaces the album art behind these ids - album ids and song ids, as
    // GET /api/flower/v1/cover-art reads them - by embedding the picture in the
    // server's own files. One request whatever the number of songs, so the
    // image travels once, and as itself rather than inside JSON: the
    // signature covers a hash of the exact bytes on the wire. progress hears
    // how many songs are done as the server streams it.
    public Task<CoverArtWriteDto> SetCoverArtAsync(
        IReadOnlyList<string> ids, byte[] bytes, string mimeType, ArtworkPlacement placement = ArtworkPlacement.Files,
        IProgress<int>? progress = null, CancellationToken ct = default) =>
        ChangeCoverArtAsync(HttpMethod.Put, ids, bytes, mimeType, placement, progress, ct);

    public Task<CoverArtWriteDto> RemoveCoverArtAsync(
        IReadOnlyList<string> ids, ArtworkPlacement placement = ArtworkPlacement.Files,
        IProgress<int>? progress = null, CancellationToken ct = default) =>
        ChangeCoverArtAsync(HttpMethod.Delete, ids, [], null, placement, progress, ct);

    // How long a cover change may go without a line before it is given up
    // on: one song's whole-file rewrite on a slow disk, with room to spare.
    private static readonly TimeSpan CoverArtLineTimeout = TimeSpan.FromMinutes(2);

    private async Task<CoverArtWriteDto> ChangeCoverArtAsync(
        HttpMethod method, IReadOnlyList<string> ids, byte[] bytes, string? mimeType, ArtworkPlacement placement,
        IProgress<int>? progress, CancellationToken ct)
    {
        const string path = "/api/admin/cover-art";
        using var response = await SendAsync(
            method, $"{path}?ids={Uri.EscapeDataString(string.Join(',', ids))}{PlacementQuery(placement)}",
            bytes, mimeType, ct, HttpCompletionOption.ResponseHeadersRead);

        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (mediaType is null || !string.Equals(mediaType, "application/x-ndjson", StringComparison.OrdinalIgnoreCase))
            throw new ServerAdminException(response.StatusCode, NotTheApi(method.Method, path, response.StatusCode, mediaType ?? "no content type"));

        using var reader = new System.IO.StreamReader(await response.Content.ReadAsStreamAsync(ct));
        while (true)
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
            idle.CancelAfter(CoverArtLineTimeout);
            if (await reader.ReadLineAsync(idle.Token) is not { } line)
                break;
            if (line.Length == 0)
                continue;

            CoverArtWriteDto? dto;
            try
            {
                dto = JsonSerializer.Deserialize(line, TypeInfo<CoverArtWriteDto>());
            }
            catch (JsonException ex)
            {
                throw new ServerAdminException(response.StatusCode, NotTheApi(method.Method, path, response.StatusCode, mediaType), ex);
            }

            if (dto?.Written is not null)
                return dto;
            if (dto != null)
                progress?.Report(dto.Done);
        }

        throw new ServerAdminException(response.StatusCode, "The server stopped before saying whether the artwork was changed.");
    }

    // The picture the server shows as (ServerIcon). Read from the sync
    // surface, where every paired device reads it - it is not an admin's
    // secret - and written through the admin one.
    public async Task<byte[]?> GetServerIconAsync(CancellationToken ct = default)
    {
        try
        {
            var response = await SendAsync(HttpMethod.Get, ServerIcon.ImagePath, [], null, ct);
            return await response.Content.ReadAsByteArrayAsync(ct);
        }
        catch (ServerAdminException ex) when (ex.Status == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public Task SetServerIconAsync(byte[] png, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Put, ServerIcon.AdminImagePath, png, "image/png", ct);

    public Task RemoveServerIconAsync(CancellationToken ct = default) =>
        SendAsync(HttpMethod.Delete, ServerIcon.AdminImagePath, [], null, ct);

    private async Task<T> SendAsync<T>(HttpMethod method, string pathAndQuery, object? body, CancellationToken ct)
    {
        var response = await SendAsync(method, pathAndQuery, body, ct);
        return await ReadJsonAsync<T>(response, method.Method, pathAndQuery, ct);
    }

    // A 2xx is not on its own a promise that this was the admin API answering.
    //
    // ReadProblemAsync below has always allowed for a *failure* body that is
    // not JSON - "a proxy's HTML error page" is the case it names - and a
    // success body deserves the same doubt for the same reason: a reverse proxy,
    // a tunnel, a captive portal or a single-page fallback that forgot to
    // exclude /api can all answer 200 with HTML, and a client that hands that
    // straight to the deserializer reports it as a JSON syntax error. On the
    // browser head that error does not even have its text: Flower.Web is
    // trimmed, which strips the resource strings, so the reader gets the bare
    // resource key - "ExpectedStartOfValueNotFound, <" - about a request nothing
    // names. So say what was asked for and what came back instead, and keep the
    // parse error as the cause.
    private async Task<T> ReadJsonAsync<T>(
        HttpResponseMessage response, string method, string path, CancellationToken ct)
    {
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (mediaType != null && !mediaType.EndsWith("/json", StringComparison.OrdinalIgnoreCase)
                              && !mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase))
        {
            throw new ServerAdminException(response.StatusCode, NotTheApi(method, path, response.StatusCode, mediaType));
        }

        try
        {
            return await response.Content.ReadFromJsonAsync(TypeInfo<T>(), ct)
                   ?? throw new ServerAdminException(response.StatusCode, "The server returned an empty response.");
        }
        catch (JsonException ex)
        {
            // A body that claimed to be JSON and was not - the same story as
            // above, from a server that got its Content-Type right and its body
            // wrong. The parse error is kept as the inner exception; it is the
            // sentence above it that a reader can act on.
            throw new ServerAdminException(
                response.StatusCode, NotTheApi(method, path, response.StatusCode, mediaType ?? "no content type"), ex);
        }
    }

    private static string NotTheApi(string method, string path, HttpStatusCode status, string mediaType) =>
        $"{method} {path} was answered with {mediaType} ({(int)status}), not this server's API. "
        + "Something between this device and the server answered instead of the server itself - "
        + "a proxy, a tunnel, or a captive portal.";

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, string pathAndQuery, object? body, CancellationToken ct)
    {
        // Serialized up front rather than left to HttpContent: the signature
        // covers a hash of the exact bytes sent, so the authorizer has to see
        // them before the request goes out.
        var payload = body == null ? [] : JsonSerializer.SerializeToUtf8Bytes(body, Json.GetTypeInfo(body.GetType()));
        return SendAsync(method, pathAndQuery, payload, body == null ? null : "application/json", ct);
    }

    // contentType null means "send no body at all", which is not the same as an
    // empty one: the admin gate only buffers and hashes a body when there is a
    // Content-Length to read.
    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string pathAndQuery, byte[] payload, string? contentType, CancellationToken ct,
        HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead)
    {
        var request = new HttpRequestMessage(method, new Uri(BaseAddress, pathAndQuery));
        if (contentType != null)
            request.Content = new ByteArrayContent(payload) { Headers = { ContentType = new(contentType) } };

        await authorize(request, payload);

        var response = await http.SendAsync(request, completion, ct);
        if (!response.IsSuccessStatusCode)
        {
            var problem = await ReadProblemAsync(response, ct);
            throw new ServerAdminException(response.StatusCode, DescribeFailure(response, problem), code: problem?.Code);
        }

        return response;
    }

    // The admin API answers a refusal with a problem document (FlowerProblem):
    // its detail is the server's own sentence when it wrote one, and its code
    // says which of the authentication failures this was - "not paired" and
    // "your clock is out" want different next moves, and the status alone
    // used to make them the same 401. Falls back gracefully when the body is
    // something else entirely (a proxy's HTML error page).
    private async Task<FlowerProblemDto?> ReadProblemAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            return FlowerProblem.TryRead(await response.Content.ReadAsStringAsync(ct));
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            // Fall through to the status-only description below - but say so
            // first. What the caller ends up showing the user is a guess made
            // from the status code, and the server's actual explanation was
            // right here and got dropped; without this line there is no way to
            // tell "the server said nothing" from "the server said something
            // and we could not read it".
            logger?.LogDebug(ex, "Could not read the error body of a {Status} from the server; describing it by status code alone.",
                (int)response.StatusCode);
            return null;
        }
    }

    private string DescribeFailure(HttpResponseMessage response, FlowerProblemDto? problem)
    {
        if (problem?.Detail is { Length: > 0 } detail)
            return detail;

        return problem?.Code switch
        {
            // A caller that already knows why it could not authenticate gets to
            // say so, because "not paired" is a guess made from the server's
            // side and is sometimes simply wrong: a browser tab in an insecure
            // context never held a key to be paired *with*, and telling its user
            // to pair again sends them round a loop that cannot terminate. See
            // BrowserPeerCredentials and WebUiHosting.BrowserOriginFor.
            ProblemCodes.DeviceUnknown =>
                explainUnauthorized?.Invoke() ?? "This device is not paired with that server.",
            ProblemCodes.NotAdmin => "This device is paired, but is not an administrator of that server.",
            ProblemCodes.ClockSkew => "This device's clock is too far from the server's. It has been corrected; try again.",
            ProblemCodes.SignatureInvalid or ProblemCodes.NonceReused =>
                "The server did not accept this request's signature. Try again.",
            { } => problem.Title,
            null => response.StatusCode switch
            {
                HttpStatusCode.Unauthorized =>
                    explainUnauthorized?.Invoke() ?? "This device is not paired with that server.",
                HttpStatusCode.Forbidden => "This device is paired, but is not an administrator of that server.",
                _ => $"The server refused the request ({(int)response.StatusCode} {response.ReasonPhrase}).",
            },
        };
    }

    // The identity block, the canonical form and the query parsing all live in
    // IPeerCredentials now - this used to be a fifth hand-rolled copy of them.
    public static Func<HttpRequestMessage, byte[], Task> SignWith(IPeerCredentials credentials) =>
        (request, body) => request.AddPeerCredentialsAsync(credentials, body);
}
