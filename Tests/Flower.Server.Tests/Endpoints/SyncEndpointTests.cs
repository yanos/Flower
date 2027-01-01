using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

using Flower.Models;
using Flower.Persistence;
using Flower.Services;


using Flower.Server.Tests.TestSupport;

namespace Flower.Server.Tests.Endpoints;

// Flower's own /api/flower/v1/* sync protocol, which this server answered with
// a flat 404 until SyncEndpoints existed - a client paired fine and then failed
// its first library sync, since a Client pulls its catalog from its Server
// through GET /library, not through /rest.
public class SyncEndpointTests(FlowerServerFixture server) : IClassFixture<FlowerServerFixture>
{
    private static DeviceSigningKey NewDevice()
    {
        var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var publicKeyRaw = ecdsa.ExportParameters(false) is { Q.X: { } x, Q.Y: { } y }
            ? (byte[])[0x04, .. x, .. y]
            : throw new InvalidOperationException("no public point");
        return new DeviceSigningKey(ecdsa, publicKeyRaw);
    }

    // Signed exactly the way LibrarySyncService/PlaylistSyncService sign:
    // identity in headers, the query and the body hashed into the signature.
    private async Task<(HttpStatusCode Status, string Body, string? ETag)> SendAsync(
        DeviceSigningKey device, string method, string path, string remoteIp,
        string? body = null, string? ifNoneMatch = null, IReadOnlyList<(string Key, string Value)>? query = null)
    {
        var (status, responseBody, headers) = await SendWithHeadersAsync(
            device, method, path, remoteIp, body, ifNoneMatch, query);
        return (status, responseBody, headers.ETag.ToString() is { Length: > 0 } etag ? etag : null);
    }

    // The same request, with the whole response header set rather than just the
    // ETag - for the routes that answer with a header of their own.
    private async Task<(HttpStatusCode Status, string Body, IHeaderDictionary Headers)> SendWithHeadersAsync(
        DeviceSigningKey device, string method, string path, string remoteIp,
        string? body = null, string? ifNoneMatch = null, IReadOnlyList<(string Key, string Value)>? query = null)
    {
        var bodyBytes = body == null ? [] : Encoding.UTF8.GetBytes(body);
        var (signature, timestamp, nonce) = device.Sign(method, path, query ?? [], bodyBytes);

        var context = await server.Server.SendAsync(c =>
        {
            c.Request.Method = method;
            c.Request.Path = path;
            if (query is { Count: > 0 })
                c.Request.QueryString = QueryString.Create(query.Select(p => new KeyValuePair<string, string?>(p.Key, p.Value)));
            c.Connection.RemoteIpAddress = IPAddress.Parse(remoteIp);
            c.Request.Headers["X-Flower-Fingerprint"] = device.Fingerprint;
            c.Request.Headers["X-Flower-Alias"] = "Kitchen iPad";
            c.Request.Headers["X-Flower-Role"] = "client";
            c.Request.Headers["X-Flower-Signature"] = signature;
            c.Request.Headers["X-Flower-Timestamp"] = timestamp;
            c.Request.Headers["X-Flower-Nonce"] = nonce;
            if (ifNoneMatch != null)
                c.Request.Headers.IfNoneMatch = ifNoneMatch;
            if (body != null)
            {
                c.Request.ContentType = "application/json";
                c.Request.Body = new MemoryStream(bodyBytes);
                c.Request.ContentLength = bodyBytes.Length;
            }
        });

        using var reader = new StreamReader(context.Response.Body);
        return ((HttpStatusCode)context.Response.StatusCode,
            await reader.ReadToEndAsync(),
            context.Response.Headers);
    }

    // The same request again, reading the response as bytes. The cover-art
    // batch answers with a binary frame, and decoding that through a
    // StreamReader turns every byte the encoder does not like into U+FFFD -
    // which is a test that passes on a response nothing could have read.
    private async Task<(HttpStatusCode Status, byte[] Body, IHeaderDictionary Headers)> SendForBytesAsync(
        DeviceSigningKey device, string method, string path, string remoteIp, string? body = null,
        string? acceptEncoding = null)
    {
        var bodyBytes = body == null ? [] : Encoding.UTF8.GetBytes(body);
        var (signature, timestamp, nonce) = device.Sign(method, path, [], bodyBytes);

        var context = await server.Server.SendAsync(c =>
        {
            c.Request.Method = method;
            c.Request.Path = path;
            c.Connection.RemoteIpAddress = IPAddress.Parse(remoteIp);
            c.Request.Headers["X-Flower-Fingerprint"] = device.Fingerprint;
            c.Request.Headers["X-Flower-Alias"] = "Kitchen iPad";
            c.Request.Headers["X-Flower-Role"] = "client";
            c.Request.Headers["X-Flower-Signature"] = signature;
            c.Request.Headers["X-Flower-Timestamp"] = timestamp;
            c.Request.Headers["X-Flower-Nonce"] = nonce;
            if (acceptEncoding != null)
                c.Request.Headers.AcceptEncoding = acceptEncoding;
            if (body != null)
            {
                c.Request.ContentType = "application/json";
                c.Request.Body = new MemoryStream(bodyBytes);
                c.Request.ContentLength = bodyBytes.Length;
            }
        });

        using var buffer = new MemoryStream();
        await context.Response.Body.CopyToAsync(buffer);
        return ((HttpStatusCode)context.Response.StatusCode, buffer.ToArray(), context.Response.Headers);
    }

    private static async Task<DeviceSigningKey> TrustedDeviceAsync(TrustedPeerStore trustedPeers)
    {
        var device = NewDevice();
        await trustedPeers.ApproveAsync(device.Fingerprint, "Kitchen iPad", device.PublicKeyBase64, isAdmin: false);
        return device;
    }

    // The owner's own machine, as opposed to the listener's iPad above - the
    // distinction POST /track-state draws between reporting your own plays and
    // speaking for the library.
    private static async Task<DeviceSigningKey> AdminDeviceAsync(TrustedPeerStore trustedPeers)
    {
        var device = NewDevice();
        await trustedPeers.ApproveAsync(device.Fingerprint, "Owner's Desktop", device.PublicKeyBase64, isAdmin: true);
        return device;
    }

    [Fact]
    public async Task GET_library_returns_the_whole_catalog_in_one_response()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        using var device = await TrustedDeviceAsync(trustedPeers);

        try
        {
            var (status, body, etag) = await SendAsync(device, "GET", "/api/flower/v1/library", "10.0.2.1");

            Assert.Equal(HttpStatusCode.OK, status);
            Assert.NotNull(etag);
            // PascalCase with nulls omitted - whatever the client's
            // FlowerJsonContext reads, which is the actual contract here.
            var manifest = JsonSerializer.Deserialize<LibrarySyncManifestDto>(body)!;
            Assert.Equal(server.Services.GetRequiredService<DeviceSigningKey>().Fingerprint, manifest.DeviceFingerprint);
            Assert.Equal(server.Seeded.Length, manifest.Songs.Count);
            // The fields LibrarySyncMapper.ToPlaceholderTrack actually reads -
            // a manifest that round-trips structurally but arrives with empty
            // titles would merge in a library of blank rows.
            Assert.All(manifest.Songs, song => Assert.False(string.IsNullOrEmpty(song.Title)));
        }
        finally
        {
            await trustedPeers.RevokeAsync(device.Fingerprint);
        }
    }

    [Fact]
    public async Task GET_library_is_gzipped_for_a_caller_that_accepts_it_and_plain_otherwise()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        using var device = await TrustedDeviceAsync(trustedPeers);

        try
        {
            var (_, plain, plainHeaders) = await SendForBytesAsync(device, "GET", "/api/flower/v1/library", "10.0.2.4");
            var (status, gzipped, gzippedHeaders) = await SendForBytesAsync(
                device, "GET", "/api/flower/v1/library", "10.0.2.4", acceptEncoding: "gzip, deflate");

            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Empty(plainHeaders.ContentEncoding.ToString());
            Assert.Equal("gzip", gzippedHeaders.ContentEncoding.ToString());
            using var decompressed = new MemoryStream();
            await using (var gzip = new GZipStream(new MemoryStream(gzipped), CompressionMode.Decompress))
                await gzip.CopyToAsync(decompressed, TestContext.Current.CancellationToken);
            Assert.Equal(plain, decompressed.ToArray());
        }
        finally
        {
            await trustedPeers.RevokeAsync(device.Fingerprint);
        }
    }

    [Fact]
    public async Task GET_library_answers_304_for_the_token_the_caller_already_holds()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        using var device = await TrustedDeviceAsync(trustedPeers);

        try
        {
            var (_, _, etag) = await SendAsync(device, "GET", "/api/flower/v1/library", "10.0.2.2");
            var (status, body, _) = await SendAsync(
                device, "GET", "/api/flower/v1/library", "10.0.2.2", ifNoneMatch: etag);

            Assert.Equal(HttpStatusCode.NotModified, status);
            Assert.Empty(body);
        }
        finally
        {
            await trustedPeers.RevokeAsync(device.Fingerprint);
        }
    }

    [Fact]
    public async Task An_untrusted_device_is_refused_as_unknown_rather_than_given_the_catalog()
    {
        using var device = NewDevice();

        var (status, body, _) = await SendAsync(device, "GET", "/api/flower/v1/library", "10.0.2.3");

        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.Equal(ProblemCodes.DeviceUnknown, FlowerProblem.TryRead(body)?.Code);
    }

    // The split between a stale signature and an unknown device, from the
    // endpoint's side. A trusted peer whose signature has simply gone stale - a
    // laptop that suspended with the request in flight and delivered it many
    // minutes later - must not be answered like a revoked one: a client reads
    // device-unknown off a sync route as "this server has revoked me" and
    // unpairs itself, which is how a real pairing was lost when the two were
    // told apart by status alone. It is clock-skew, with the server's time so
    // the client can correct its own (see SignatureClock).
    [Fact]
    public async Task A_trusted_device_whose_signature_went_stale_is_told_its_clock_is_out()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var publicKeyRaw = ecdsa.ExportParameters(false) is { Q.X: { } x, Q.Y: { } y }
            ? (byte[])[0x04, .. x, .. y]
            : throw new InvalidOperationException("no public point");
        var fingerprint = SignedRequestCanonicalizer.ComputeFingerprint(publicKeyRaw);
        await trustedPeers.ApproveAsync(fingerprint, "Sleepy Laptop", Convert.ToBase64String(publicKeyRaw), isAdmin: false);

        try
        {
            // Signed correctly, just seventeen minutes ago.
            const string path = "/api/flower/v1/library";
            var timestamp = DateTimeOffset.UtcNow.AddMinutes(-17).ToUnixTimeSeconds().ToString();
            var nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            var signature = Convert.ToBase64String(ecdsa.SignData(
                SignedRequestCanonicalizer.Build("GET", path, [], [], timestamp, nonce),
                HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

            var context = await server.Server.SendAsync(c =>
            {
                c.Request.Method = "GET";
                c.Request.Path = path;
                c.Connection.RemoteIpAddress = IPAddress.Parse("10.0.2.4");
                c.Request.Headers["X-Flower-Fingerprint"] = fingerprint;
                c.Request.Headers["X-Flower-Signature"] = signature;
                c.Request.Headers["X-Flower-Timestamp"] = timestamp;
                c.Request.Headers["X-Flower-Nonce"] = nonce;
            }, TestContext.Current.CancellationToken);

            Assert.Equal(HttpStatusCode.Unauthorized, (HttpStatusCode)context.Response.StatusCode);
            using var reader = new StreamReader(context.Response.Body);
            var problem = FlowerProblem.TryRead(await reader.ReadToEndAsync(TestContext.Current.CancellationToken));
            Assert.Equal(ProblemCodes.ClockSkew, problem?.Code);
            Assert.True((problem!.ServerTime!.Value - DateTimeOffset.UtcNow).Duration() < TimeSpan.FromMinutes(1));
        }
        finally
        {
            await trustedPeers.RevokeAsync(fingerprint);
        }
    }

    private async Task<PlaylistChangesResponseDto> ChangeAsync(
        DeviceSigningKey device, string remoteIp, params PlaylistChangeDto[] changes)
    {
        var (status, body, _) = await SendAsync(device, "POST", "/api/flower/v1/playlists/changes", remoteIp,
            body: JsonSerializer.Serialize(new PlaylistChangesRequestDto([.. changes])));
        Assert.Equal(HttpStatusCode.OK, status);
        return JsonSerializer.Deserialize<PlaylistChangesResponseDto>(body)!;
    }

    private async Task<PlaylistSyncManifestDto> PlaylistsAsync(DeviceSigningKey device, string remoteIp)
    {
        var (status, body, _) = await SendAsync(device, "GET", "/api/flower/v1/playlists", remoteIp);
        Assert.Equal(HttpStatusCode.OK, status);
        return JsonSerializer.Deserialize<PlaylistSyncManifestDto>(body)!;
    }

    private static PlaylistChangeDto Write(PlaylistSyncPlaylistDto playlist, long baseRevision) =>
        new(playlist.Id, baseRevision, playlist);

    private PlaylistSyncTrackDto SeededRow(int index = 0)
    {
        // Named by the tag/duration triple PlaylistSyncMapper resolves by - a
        // track the server does not have would be held without a song, which
        // would make a test pass for the wrong reason.
        var track = server.Seeded[index];
        return new PlaylistSyncTrackDto(track.Title, track.Artists, track.Album, Track.RoundedSeconds(track.Duration), EntryId: Guid.NewGuid());
    }

    [Fact]
    public async Task A_new_playlist_is_given_a_revision_that_the_server_then_serves()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        var library = server.Services.GetRequiredService<Library>();
        using var device = await TrustedDeviceAsync(trustedPeers);

        try
        {
            var row = SeededRow();
            var made = new PlaylistSyncPlaylistDto(Guid.NewGuid(), "From the phone", DateTimeOffset.UtcNow, [row]);

            var answer = Assert.Single((await ChangeAsync(device, "10.0.2.4", Write(made, 0))).Answers);

            Assert.Equal(PlaylistChangeOutcome.Applied, answer.Outcome);
            Assert.True(answer.Revision > 0);
            var served = Assert.Single((await PlaylistsAsync(device, "10.0.2.4")).Playlists);
            Assert.Equal("From the phone", served.Name);
            Assert.Equal(row.Title, Assert.Single(served.Tracks).Title);
            Assert.Equal(answer.Revision, served.Revision);
        }
        finally
        {
            library.ReplacePlaylists([]);
            await trustedPeers.RevokeAsync(device.Fingerprint);
        }
    }

    // UF-18, UF-20: a row the server has no song for is held and served back,
    // under its own id, rather than dropped from everybody's copy.
    [Fact]
    public async Task A_row_the_server_has_no_song_for_survives_a_change()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        var library = server.Services.GetRequiredService<Library>();
        using var device = await TrustedDeviceAsync(trustedPeers);

        try
        {
            var here = SeededRow();
            var elsewhere = new PlaylistSyncTrackDto("Only On The Phone", "Nobody", "Nothing", 123, "phone-only", Guid.NewGuid());
            await ChangeAsync(device, "10.0.2.4",
                Write(new PlaylistSyncPlaylistDto(Guid.NewGuid(), "From the phone", DateTimeOffset.UtcNow, [here, elsewhere]), 0));

            var rows = Assert.Single((await PlaylistsAsync(device, "10.0.2.4")).Playlists).Tracks;
            Assert.Equal([here.EntryId!.Value, elsewhere.EntryId!.Value], rows.Select(r => r.EntryId!.Value));
            Assert.Equal("Only On The Phone", rows[1].Title);
        }
        finally
        {
            library.ReplacePlaylists([]);
            await trustedPeers.RevokeAsync(device.Fingerprint);
        }
    }

    // UF-19: a write based on a version the server has moved on from is
    // refused, with what the server holds now, and changes nothing.
    [Fact]
    public async Task A_change_based_on_an_old_revision_is_stale_and_changes_nothing()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        var library = server.Services.GetRequiredService<Library>();
        using var device = await TrustedDeviceAsync(trustedPeers);

        try
        {
            var id = Guid.NewGuid();
            var first = Assert.Single((await ChangeAsync(device, "10.0.2.4",
                Write(new PlaylistSyncPlaylistDto(id, "Mix", DateTimeOffset.UtcNow, [SeededRow(0)]), 0))).Answers);
            var second = Assert.Single((await ChangeAsync(device, "10.0.2.4",
                Write(new PlaylistSyncPlaylistDto(id, "Tablet's edit", DateTimeOffset.UtcNow, [SeededRow(0)]), first.Revision))).Answers);

            var late = Assert.Single((await ChangeAsync(device, "10.0.2.4",
                Write(new PlaylistSyncPlaylistDto(id, "Phone's edit", DateTimeOffset.UtcNow.AddYears(1), [SeededRow(1)]), first.Revision))).Answers);

            Assert.Equal(PlaylistChangeOutcome.Applied, second.Outcome);
            Assert.True(second.Revision > first.Revision);
            Assert.Equal(PlaylistChangeOutcome.Stale, late.Outcome);
            Assert.Equal("Tablet's edit", late.Current!.Name);
            Assert.Equal(second.Revision, late.Current.Revision);
            Assert.Contains(first.Revision, late.Current.History!);
            Assert.Equal("Tablet's edit", Assert.Single((await PlaylistsAsync(device, "10.0.2.4")).Playlists).Name);
        }
        finally
        {
            library.ReplacePlaylists([]);
            await trustedPeers.RevokeAsync(device.Fingerprint);
        }
    }

    // A session sends all its changes at once, and one being stale does not
    // hold the others back.
    [Fact]
    public async Task Each_change_in_a_request_succeeds_or_fails_on_its_own()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        var library = server.Services.GetRequiredService<Library>();
        using var device = await TrustedDeviceAsync(trustedPeers);

        try
        {
            var existing = new PlaylistSyncPlaylistDto(Guid.NewGuid(), "Held", DateTimeOffset.UtcNow, []);
            await ChangeAsync(device, "10.0.2.4", Write(existing, 0));
            var fresh = new PlaylistSyncPlaylistDto(Guid.NewGuid(), "Fresh", DateTimeOffset.UtcNow, []);

            var answers = (await ChangeAsync(device, "10.0.2.4",
                Write(existing with { Name = "Written over nothing" }, 0), Write(fresh, 0))).Answers;

            Assert.Equal(PlaylistChangeOutcome.Stale, answers.Single(a => a.Id == existing.Id).Outcome);
            Assert.Equal(PlaylistChangeOutcome.Applied, answers.Single(a => a.Id == fresh.Id).Outcome);
            Assert.Equal(["Fresh", "Held"], (await PlaylistsAsync(device, "10.0.2.4")).Playlists.Select(p => p.Name).Order());
        }
        finally
        {
            library.ReplacePlaylists([]);
            await trustedPeers.RevokeAsync(device.Fingerprint);
        }
    }

    // Timestamps decide nothing now, so a change with the same UpdatedAt as the
    // copy it replaces - two devices' clocks, or one edit made right after
    // another - is still a change, written and given a revision of its own.
    [Fact]
    public async Task A_change_at_the_same_UpdatedAt_is_still_written()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        var library = server.Services.GetRequiredService<Library>();
        using var device = await TrustedDeviceAsync(trustedPeers);

        try
        {
            var playlist = new PlaylistSyncPlaylistDto(Guid.NewGuid(), "Mix", DateTimeOffset.UtcNow, [SeededRow()]);
            var first = Assert.Single((await ChangeAsync(device, "10.0.2.4", Write(playlist, 0))).Answers);

            var renamed = Assert.Single((await ChangeAsync(device, "10.0.2.4",
                Write(playlist with { Name = "Renamed", ParentId = Guid.NewGuid() }, first.Revision))).Answers);

            Assert.Equal(PlaylistChangeOutcome.Applied, renamed.Outcome);
            Assert.True(renamed.Revision > first.Revision);
            Assert.Equal("Renamed", Assert.Single((await PlaylistsAsync(device, "10.0.2.4")).Playlists).Name);
        }
        finally
        {
            library.ReplacePlaylists([]);
            await trustedPeers.RevokeAsync(device.Fingerprint);
        }
    }

    // A device whose answer was lost sends the same thing again, which is no
    // new version.
    [Fact]
    public async Task The_same_content_sent_again_is_applied_at_the_revision_it_already_has()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        var library = server.Services.GetRequiredService<Library>();
        using var device = await TrustedDeviceAsync(trustedPeers);

        try
        {
            var playlist = new PlaylistSyncPlaylistDto(Guid.NewGuid(), "Mix", DateTimeOffset.UtcNow, [SeededRow()]);
            var first = Assert.Single((await ChangeAsync(device, "10.0.2.4", Write(playlist, 0))).Answers);

            var again = Assert.Single((await ChangeAsync(device, "10.0.2.4", Write(playlist, first.Revision))).Answers);

            Assert.Equal(PlaylistChangeOutcome.Applied, again.Outcome);
            Assert.Equal(first.Revision, again.Revision);
        }
        finally
        {
            library.ReplacePlaylists([]);
            await trustedPeers.RevokeAsync(device.Fingerprint);
        }
    }

    // UF-6, UF-21: a deletion is a version like any other - served with its
    // revision and history, and written over only by a change based on it.
    [Fact]
    public async Task A_deletion_is_served_at_its_revision_until_a_change_based_on_it_brings_the_playlist_back()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        var library = server.Services.GetRequiredService<Library>();
        using var device = await TrustedDeviceAsync(trustedPeers);
        var playlist = new PlaylistSyncPlaylistDto(Guid.NewGuid(), "Doomed", DateTimeOffset.UtcNow, []);

        try
        {
            var made = Assert.Single((await ChangeAsync(device, "10.0.2.4", Write(playlist, 0))).Answers);
            Assert.Null((await PlaylistsAsync(device, "10.0.2.4")).Deleted);

            var deleted = Assert.Single((await ChangeAsync(device, "10.0.2.4",
                new PlaylistChangeDto(playlist.Id, made.Revision, Delete: true))).Answers);
            var afterDelete = await PlaylistsAsync(device, "10.0.2.4");
            Assert.Empty(afterDelete.Playlists);
            var deletion = Assert.Single(afterDelete.Deleted!);
            Assert.Equal((playlist.Id, deleted.Revision), (deletion.Id, deletion.Revision));
            Assert.Contains(made.Revision, deletion.History!);

            var overTheOldVersion = Assert.Single((await ChangeAsync(device, "10.0.2.4", Write(playlist, made.Revision))).Answers);
            Assert.Equal(PlaylistChangeOutcome.Stale, overTheOldVersion.Outcome);
            Assert.Equal(deleted.Revision, overTheOldVersion.CurrentDeletion!.Revision);

            var back = Assert.Single((await ChangeAsync(device, "10.0.2.4", Write(playlist, deleted.Revision))).Answers);
            Assert.Equal(PlaylistChangeOutcome.Applied, back.Outcome);
            var afterBack = await PlaylistsAsync(device, "10.0.2.4");
            Assert.Single(afterBack.Playlists);
            Assert.Null(afterBack.Deleted);
        }
        finally
        {
            library.ReplacePlaylists([]);
            await trustedPeers.RevokeAsync(device.Fingerprint);
        }
    }

    // docs/SECURITY.md step 1: playlists belong to a listener. The
    // owner's devices share one set; a guest's phone has its own, and can
    // neither see the owner's nor change them - not by writing one of their
    // ids over any revision, and not by deleting one.
    [Fact]
    public async Task A_guest_device_can_neither_read_nor_change_the_owners_playlists()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        var library = server.Services.GetRequiredService<Library>();
        using var owner = await AdminDeviceAsync(trustedPeers);
        using var guest = await TrustedDeviceAsync(trustedPeers);
        var ownersId = Guid.NewGuid();
        var anotherOfTheOwners = Guid.NewGuid();

        try
        {
            var made = (await ChangeAsync(owner, "10.0.2.20",
                Write(new PlaylistSyncPlaylistDto(ownersId, "The owner's", DateTimeOffset.UtcNow, [SeededRow()]), 0),
                Write(new PlaylistSyncPlaylistDto(anotherOfTheOwners, "Also the owner's", DateTimeOffset.UtcNow, [SeededRow()]), 0))).Answers;
            var revision = made.Single(a => a.Id == ownersId).Revision;

            // Not visible to the guest at all.
            Assert.Empty((await PlaylistsAsync(guest, "10.0.2.21")).Playlists);

            // A write naming the owner's id at its real revision, and a delete
            // of the other - both refused, both said so.
            var answers = (await ChangeAsync(guest, "10.0.2.21",
                Write(new PlaylistSyncPlaylistDto(ownersId, "Renamed by a guest", DateTimeOffset.UtcNow.AddYears(50), []), revision),
                new PlaylistChangeDto(anotherOfTheOwners, made.Single(a => a.Id == anotherOfTheOwners).Revision, Delete: true))).Answers;
            Assert.All(answers, a => Assert.Equal(PlaylistChangeOutcome.Refused, a.Outcome));

            // Recorded as deleted for the guest, over the version it claimed,
            // so the guest's copy goes the ordinary way.
            var guestsDeletion = (await PlaylistsAsync(guest, "10.0.2.21")).Deleted!.Single(d => d.Id == ownersId);
            Assert.Contains(revision, guestsDeletion.History!);

            // And the owner's devices still see both, untouched.
            var served = (await PlaylistsAsync(owner, "10.0.2.20")).Playlists;
            Assert.Equal("The owner's", served.Single(p => p.Id == ownersId).Name);
            Assert.Single(served.Single(p => p.Id == ownersId).Tracks);
            Assert.Contains(served, p => p.Id == anotherOfTheOwners);
        }
        finally
        {
            library.ReplacePlaylists([]);
            await trustedPeers.RevokeAsync(owner.Fingerprint);
            await trustedPeers.RevokeAsync(guest.Fingerprint);
        }
    }

    // The other half: a guest does get a set of its own, kept under its
    // fingerprint, which the owner's devices do not see in theirs.
    [Fact]
    public async Task A_guest_devices_own_playlists_are_kept_apart_from_the_owners()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        var library = server.Services.GetRequiredService<Library>();
        using var owner = await AdminDeviceAsync(trustedPeers);
        using var guest = await TrustedDeviceAsync(trustedPeers);

        try
        {
            var guests = new PlaylistSyncPlaylistDto(Guid.NewGuid(), "The guest's", DateTimeOffset.UtcNow, []);
            await ChangeAsync(guest, "10.0.2.22", Write(guests, 0));

            Assert.Equal(guest.Fingerprint, Assert.Single(library.Playlists).Listener);
            Assert.Equal("The guest's", Assert.Single((await PlaylistsAsync(guest, "10.0.2.22")).Playlists).Name);
            Assert.DoesNotContain((await PlaylistsAsync(owner, "10.0.2.23")).Playlists, p => p.Id == guests.Id);
        }
        finally
        {
            library.ReplacePlaylists([]);
            await trustedPeers.RevokeAsync(owner.Fingerprint);
            await trustedPeers.RevokeAsync(guest.Fingerprint);
        }
    }

    // The server serializes this manifest reflection-based (SyncEndpoints'
    // own JsonOptions) while the client reads it through a source-generated
    // context, and SmartValue is a polymorphic hierarchy - so "the rules
    // survived the wire" is worth asserting against a real request rather than
    // against a round trip inside one serializer.
    [Fact]
    public async Task A_smart_playlists_rules_are_served_and_come_back_through_a_change()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        var library = server.Services.GetRequiredService<Library>();
        using var device = await TrustedDeviceAsync(trustedPeers);

        var rules = new SmartPlaylistRules(
            MatchMode.Any,
            [
                new SmartCondition(SmartField.Genre, SmartOperator.Contains, new SmartValue.Text("Jazz")),
                new SmartCondition(SmartField.DateAdded, SmartOperator.InTheLast, new SmartValue.Relative(30, RelativeUnit.Days)),
            ],
            new SmartLimit(25, LimitUnit.Items, LimitSelector.MostRecentlyAdded),
            // Frozen, so the server's own recomputation pass does not empty it
            // against a library that has no Jazz in it.
            LiveUpdating: false);

        try
        {
            var answer = Assert.Single((await ChangeAsync(device, "10.0.2.4",
                Write(new PlaylistSyncPlaylistDto(Guid.NewGuid(), "Recent Jazz", DateTimeOffset.UtcNow, [], rules), 0))).Answers);
            Assert.Equal(PlaylistChangeOutcome.Applied, answer.Outcome);

            // Stored as a smart playlist on this side, not flattened to the
            // (empty) track list it arrived with.
            Assert.True(Assert.Single(library.Playlists).IsSmart);
            Assert.True(SmartPlaylistRules.Equivalent(rules, Assert.Single((await PlaylistsAsync(device, "10.0.2.4")).Playlists).Rules));
        }
        finally
        {
            library.ReplacePlaylists([]);
            await trustedPeers.RevokeAsync(device.Fingerprint);
        }
    }

    // The return leg. A play reported here is stored on this server and has to
    // come back out, or a device counts a play and then never sees it again.
    // An owner's device gets it from GET /listening at the token its catalog
    // carries, not from the catalog: a play keeps the owner's catalog as built.
    // The catalog is fetched first so a cached one is what this test sees,
    // whatever ran before it.
    [Fact]
    public async Task An_owners_play_comes_back_under_this_servers_own_fingerprint()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        var library = server.Services.GetRequiredService<Library>();
        using var device = await AdminDeviceAsync(trustedPeers);
        var track = library.Tracks.First(t => t.Title == "Second Song");
        var countBefore = track.PlayCount;

        try
        {
            var (_, catalog, _) = await SendAsync(device, "GET", "/api/flower/v1/library", "10.0.2.8");
            var since = JsonSerializer.Deserialize<LibrarySyncManifestDto>(catalog)!.ListeningToken!;

            var report = new PlayReportDto(
            [
                new PlayEventDto(Guid.NewGuid().ToString("N"), track.Id.ToKey(), DateTimeOffset.UtcNow),
            ]);
            var (reported, _, _) = await SendAsync(device, "POST", "/api/flower/v1/plays", "10.0.2.8",
                body: JsonSerializer.Serialize(report));
            Assert.Equal(HttpStatusCode.NoContent, reported);

            var (_, body, _) = await SendAsync(device, "GET", "/api/flower/v1/listening", "10.0.2.8", query: Since(since));
            var song = SongIn(body, track);

            // Under this server's own fingerprint - a client files it as this
            // device's tally, not as its own. See Track.RemotePlayCounts.
            var fingerprint = server.Services.GetRequiredService<DeviceSigningKey>().Fingerprint;
            Assert.Equal(countBefore + 1, song.PlayCounts![fingerprint]);
            Assert.NotNull(song.LastPlayed);
        }
        finally
        {
            track.PlayCount = countBefore;
            track.LastPlayedAt = null;
            await trustedPeers.RevokeAsync(device.Fingerprint);
        }
    }

    // A guest's device is served the songs and its own plays - not which other
    // device played what, nor the owner's own listening. The owner's devices
    // still get all of it, which is what they merge.
    [Fact]
    public async Task A_guest_device_is_served_its_own_plays_and_nobody_elses()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        var library = server.Services.GetRequiredService<Library>();
        using var guest = await TrustedDeviceAsync(trustedPeers);
        using var owner = await AdminDeviceAsync(trustedPeers);
        var track = library.Tracks.First(t => t.Title == "Second Song");
        var serverFingerprint = server.Services.GetRequiredService<DeviceSigningKey>().Fingerprint;
        var (importedPlays, importedSkips) = (track.ImportedPlayCount, track.ImportedSkipCount);

        try
        {
            track.LastPlayedAt = DateTimeOffset.UtcNow;
            track.ResumePosition = TimeSpan.FromSeconds(42);
            track.ImportedPlayCount = 8;
            track.ImportedSkipCount = 2;
            track.RemoteSkipCounts["someone-elses-phone"] = 1;
            library.RecordPlayFor(track.Id.ToKey(), guest.Fingerprint);
            library.RecordPlayFor(track.Id.ToKey(), "someone-elses-phone");
            library.RecordPlayFor(track.Id.ToKey(), "someone-elses-phone");
            // As Music.app's import announces its counts: the catalog moves, so
            // neither fetch is served a body cached before them.
            library.NotifyLibraryChanged();

            var (_, guestBody, _) = await SendAsync(guest, "GET", "/api/flower/v1/library", "10.0.2.40");
            var guestCatalog = JsonSerializer.Deserialize<LibrarySyncManifestDto>(guestBody)!;
            var asGuest = guestCatalog.Songs.Single(s => s.Id == track.Id.ToKey());

            Assert.Equal(new Dictionary<string, int> { [guest.Fingerprint] = 1 }, asGuest.PlayCounts);
            Assert.False(asGuest.SkipCounts?.ContainsKey("someone-elses-phone") ?? false);
            Assert.Null(asGuest.LastPlayed);
            Assert.Null(asGuest.ResumePositionSeconds);
            Assert.Null(asGuest.ImportedPlayCount);
            Assert.Null(asGuest.ImportedSkipCount);
            Assert.Null(guestCatalog.ListeningToken);

            var (_, ownerBody, _) = await SendAsync(owner, "GET", "/api/flower/v1/library", "10.0.2.41");
            var ownerCatalog = JsonSerializer.Deserialize<LibrarySyncManifestDto>(ownerBody)!;
            var asOwner = ownerCatalog.Songs.Single(s => s.Id == track.Id.ToKey());

            Assert.Equal(8, asOwner.ImportedPlayCount);
            Assert.Equal(2, asOwner.ImportedSkipCount);
            Assert.Equal(1, asOwner.SkipCounts!["someone-elses-phone"]);
            Assert.NotNull(ownerCatalog.ListeningToken);
            Assert.Equal(2, asOwner.PlayCounts!["someone-elses-phone"]);
            Assert.Equal(1, asOwner.PlayCounts[guest.Fingerprint]);
            Assert.True(asOwner.PlayCounts.ContainsKey(serverFingerprint));
            Assert.NotNull(asOwner.LastPlayed);
            Assert.Equal(42, asOwner.ResumePositionSeconds);
        }
        finally
        {
            track.RemotePlayCounts.Remove(guest.Fingerprint);
            track.RemotePlayCounts.Remove("someone-elses-phone");
            track.RemoteSkipCounts.Remove("someone-elses-phone");
            track.ImportedPlayCount = importedPlays;
            track.ImportedSkipCount = importedSkips;
            track.LastPlayedAt = null;
            track.ResumePosition = null;
            library.NotifyLibraryChanged();
            await trustedPeers.RevokeAsync(guest.Fingerprint);
            await trustedPeers.RevokeAsync(owner.Fingerprint);
        }
    }

    // One reported play moves the count and History together, as playing it
    // here would. See IPlayReporter.
    [Fact]
    public async Task A_reported_play_counts_and_stamps_the_track_it_names()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        var library = server.Services.GetRequiredService<Library>();
        using var device = await AdminDeviceAsync(trustedPeers);
        var track = library.Tracks.First(t => t.Title == "Love Song");
        var countBefore = track.PlayCount;

        try
        {
            var report = new PlayReportDto(
            [
                new PlayEventDto(Guid.NewGuid().ToString("N"), track.Id.ToKey(), DateTimeOffset.UtcNow),
            ]);

            var (status, _, _) = await SendAsync(
                device, "POST", "/api/flower/v1/plays", "10.0.2.5",
                body: JsonSerializer.Serialize(report));

            Assert.Equal(HttpStatusCode.NoContent, status);
            Assert.Equal(countBefore + 1, track.PlayCount);
            Assert.NotNull(track.LastPlayedAt);
        }
        finally
        {
            track.PlayCount = countBefore;
            track.LastPlayedAt = null;
            await trustedPeers.RevokeAsync(device.Fingerprint);
        }
    }

    // A reported skip moves the skip count and nothing a play moves.
    [Fact]
    public async Task A_reported_skip_counts_a_skip_and_not_a_play()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        var library = server.Services.GetRequiredService<Library>();
        using var device = await AdminDeviceAsync(trustedPeers);
        var track = library.Tracks.First(t => t.Title == "Love Song");
        var (playsBefore, skipsBefore, playedBefore) = (track.PlayCount, track.SkipCount, track.LastPlayedAt);

        try
        {
            var report = new PlayReportDto(
            [
                new PlayEventDto(Guid.NewGuid().ToString("N"), track.Id.ToKey(), DateTimeOffset.UtcNow, Skipped: true),
            ]);

            var (status, _, _) = await SendAsync(
                device, "POST", "/api/flower/v1/plays", "10.0.2.5",
                body: JsonSerializer.Serialize(report));

            Assert.Equal(HttpStatusCode.NoContent, status);
            Assert.Equal(skipsBefore + 1, track.SkipCount);
            Assert.Equal(playsBefore, track.PlayCount);
            Assert.Equal(playedBefore, track.LastPlayedAt);
        }
        finally
        {
            track.SkipCount = skipsBefore;
            await trustedPeers.RevokeAsync(device.Fingerprint);
        }
    }

    // What makes the reporter's retry safe: a batch the server applied but
    // whose response never came back is re-sent verbatim, and an increment
    // applied twice is simply wrong. The event id is what stops it.
    [Fact]
    public async Task The_same_play_event_sent_twice_is_only_counted_once()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        var library = server.Services.GetRequiredService<Library>();
        using var device = await AdminDeviceAsync(trustedPeers);
        var track = library.Tracks.First(t => t.Title == "Alpha Song");
        var countBefore = track.PlayCount;

        try
        {
            var body = JsonSerializer.Serialize(new PlayReportDto(
            [
                new PlayEventDto("event-sent-twice", track.Id.ToKey(), DateTimeOffset.UtcNow),
            ]));

            await SendAsync(device, "POST", "/api/flower/v1/plays", "10.0.2.6", body: body);
            await SendAsync(device, "POST", "/api/flower/v1/plays", "10.0.2.6", body: body);

            Assert.Equal(countBefore + 1, track.PlayCount);
        }
        finally
        {
            track.PlayCount = countBefore;
            track.LastPlayedAt = null;
            await trustedPeers.RevokeAsync(device.Fingerprint);
        }
    }

    // A guest's tab, as against the owner's: its plays are its own, filed
    // under its fingerprint the way a guest phone's /track-state count is,
    // and nothing it reports moves this library's own count or History.
    [Fact]
    public async Task A_guest_devices_plays_are_filed_under_it_and_move_nothing_else()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        var library = server.Services.GetRequiredService<Library>();
        using var guest = await TrustedDeviceAsync(trustedPeers);
        var track = library.Tracks.First(t => t.Title == "Second Song");
        var countBefore = track.PlayCount;
        var lastPlayedBefore = track.LastPlayedAt;

        try
        {
            var report = new PlayReportDto(
            [
                new PlayEventDto(Guid.NewGuid().ToString("N"), track.Id.ToKey(), DateTimeOffset.UtcNow),
            ]);

            var (status, _, _) = await SendAsync(
                guest, "POST", "/api/flower/v1/plays", "10.0.2.24",
                body: JsonSerializer.Serialize(report));

            Assert.Equal(HttpStatusCode.NoContent, status);
            Assert.Equal(1, track.RemotePlayCounts[guest.Fingerprint]);
            Assert.Equal(countBefore, track.PlayCount);
            Assert.Equal(lastPlayedBefore, track.LastPlayedAt);
        }
        finally
        {
            track.RemotePlayCounts.Remove(guest.Fingerprint);
            await trustedPeers.RevokeAsync(guest.Fingerprint);
        }
    }

    // Every event becomes an id this server remembers for hours, so a report
    // is bounded - and so is the body that carries it, before it is read.
    [Fact]
    public async Task A_play_report_past_its_limits_is_refused()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        var library = server.Services.GetRequiredService<Library>();
        using var device = await AdminDeviceAsync(trustedPeers);
        var trackId = library.Tracks.First().Id.ToKey();

        try
        {
            var tooMany = new PlayReportDto(Enumerable.Range(0, PlayReportDto.MaxEvents + 1)
                .Select(_ => new PlayEventDto(Guid.NewGuid().ToString("N"), trackId, DateTimeOffset.UtcNow))
                .ToList());
            var (manyStatus, _, _) = await SendAsync(device, "POST", "/api/flower/v1/plays", "10.0.2.25",
                body: JsonSerializer.Serialize(tooMany));
            Assert.Equal(HttpStatusCode.BadRequest, manyStatus);

            var longId = new PlayReportDto([new PlayEventDto(new string('x', PlayReportDto.MaxIdLength + 1), trackId, DateTimeOffset.UtcNow)]);
            var (longStatus, _, _) = await SendAsync(device, "POST", "/api/flower/v1/plays", "10.0.2.25",
                body: JsonSerializer.Serialize(longId));
            Assert.Equal(HttpStatusCode.BadRequest, longStatus);

            var (bigStatus, _, _) = await SendAsync(device, "POST", "/api/flower/v1/plays", "10.0.2.25",
                body: "\"" + new string('x', 300 * 1024) + "\"");
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, bigStatus);
        }
        finally
        {
            await trustedPeers.RevokeAsync(device.Fingerprint);
        }
    }

    // A tab whose library is stale, or one pointed at a different server's
    // track. Nothing to count it against, and nothing to fail over either -
    // the rest of the batch still lands.
    [Fact]
    public async Task A_play_of_a_track_this_server_does_not_have_is_ignored()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        var library = server.Services.GetRequiredService<Library>();
        using var device = await AdminDeviceAsync(trustedPeers);
        var track = library.Tracks.First(t => t.Title == "Beta Song");
        var countBefore = track.PlayCount;

        try
        {
            var report = new PlayReportDto(
            [
                new PlayEventDto(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToKey(), DateTimeOffset.UtcNow),
                new PlayEventDto(Guid.NewGuid().ToString("N"), track.Id.ToKey(), DateTimeOffset.UtcNow),
            ]);

            var (status, _, _) = await SendAsync(
                device, "POST", "/api/flower/v1/plays", "10.0.2.7",
                body: JsonSerializer.Serialize(report));

            Assert.Equal(HttpStatusCode.NoContent, status);
            Assert.Equal(countBefore + 1, track.PlayCount);
        }
        finally
        {
            track.PlayCount = countBefore;
            track.LastPlayedAt = null;
            await trustedPeers.RevokeAsync(device.Fingerprint);
        }
    }

    // The reason POST /track-state exists at all: the server never pulls from
    // a client, so a track played on the owner's own desktop - paired to their
    // server, admin or not - was a play the server could never hear about. It
    // stayed on the desktop and was invisible to every other listener.
    // The reporter has to be able to recognise the token its own report
    // produced, or the /info poll reads it as a catalog change and pulls all of
    // it back to learn what it just said. See TrackStateReportHeaders.
    //
    // A play moves the listening token alone (Library.ListeningToken), so that
    // is the one that moves here, and the catalog's comes back as it was.
    [Fact]
    public async Task Reporting_track_state_answers_with_the_resulting_tokens()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        var library = server.Services.GetRequiredService<Library>();
        using var device = await TrustedDeviceAsync(trustedPeers);
        var track = library.Tracks.First(t => t.Title == "Second Song");
        var catalogBefore = library.ChangeToken;
        var listeningBefore = library.ListeningToken;

        try
        {
            var (status, _, headers) = await SendWithHeadersAsync(
                device, "POST", "/api/flower/v1/track-state", "10.0.3.1",
                body: JsonSerializer.Serialize(
                    new TrackStateReportDto([new TrackStateDto(track.Id.ToKey(), 11)])));

            Assert.Equal(HttpStatusCode.NoContent, status);
            var echoedListening = headers[TrackStateReportHeaders.ListeningToken].ToString();

            // Read after the merge, so it is the token the report itself
            // produced rather than the one that was current on arrival.
            Assert.NotEqual(listeningBefore, echoedListening);
            Assert.Equal(library.ListeningToken, echoedListening);
            Assert.Equal(catalogBefore, headers[TrackStateReportHeaders.LibraryToken].ToString());
        }
        finally
        {
            track.RemotePlayCounts.Remove(device.Fingerprint);
            await trustedPeers.RevokeAsync(device.Fingerprint);
        }
    }

    // ── GET /listening ────────────────────────────────────────────────────
    //
    // One listener's play used to move the catalog's token, so every other
    // device pulled the whole catalog to learn one count (October C1.1). Now
    // the catalog stays a 304 and an owner's device asks for the plays alone.

    private static IReadOnlyList<(string Key, string Value)> Since(string token) => [("since", token)];

    // One song out of an answer counted from a catalog's token. A cached
    // catalog may predate other tests' plays, so theirs can be in it too.
    private static TrackListeningDto SongIn(string listeningBody, Track track) =>
        Assert.Single(JsonSerializer.Deserialize<ListeningChangesDto>(listeningBody)!.Songs, s => s.Id == track.Id.ToKey());

    [Fact]
    public async Task A_play_leaves_the_catalog_unchanged_and_GET_listening_names_the_song()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        var library = server.Services.GetRequiredService<Library>();
        using var owner = await AdminDeviceAsync(trustedPeers);
        using var phone = await TrustedDeviceAsync(trustedPeers);
        var track = library.Tracks.First(t => t.Title == "Second Song");

        try
        {
            var (_, _, etag) = await SendAsync(owner, "GET", "/api/flower/v1/library", "10.0.4.1");
            // Not the catalog's own token: a cached catalog may predate other
            // tests' plays, and this answer should name this one alone.
            var since = library.ListeningToken;

            await SendAsync(phone, "POST", "/api/flower/v1/track-state", "10.0.4.2",
                body: JsonSerializer.Serialize(new TrackStateReportDto([new TrackStateDto(track.Id.ToKey(), 4)])));

            var (catalogStatus, _, _) = await SendAsync(owner, "GET", "/api/flower/v1/library", "10.0.4.1", ifNoneMatch: etag);
            Assert.Equal(HttpStatusCode.NotModified, catalogStatus);

            var (status, body, _) = await SendAsync(owner, "GET", "/api/flower/v1/listening", "10.0.4.1", query: Since(since));
            Assert.Equal(HttpStatusCode.OK, status);
            var changes = JsonSerializer.Deserialize<ListeningChangesDto>(body)!;
            var song = Assert.Single(changes.Songs);
            Assert.Equal(track.Id.ToKey(), song.Id);
            Assert.Equal(4, song.PlayCounts![phone.Fingerprint]);
            Assert.Equal(library.ListeningToken, changes.Token);

            // And from where that answer left it, nothing more.
            var (_, again, _) = await SendAsync(owner, "GET", "/api/flower/v1/listening", "10.0.4.1", query: Since(changes.Token));
            Assert.Empty(JsonSerializer.Deserialize<ListeningChangesDto>(again)!.Songs);
        }
        finally
        {
            track.RemotePlayCounts.Remove(phone.Fingerprint);
            await trustedPeers.RevokeAsync(owner.Fingerprint);
            await trustedPeers.RevokeAsync(phone.Fingerprint);
        }
    }

    // Building the catalog takes seconds on a NAS, so a play keeps the owner's:
    // it is served as built, with the listening token it was built at, and
    // the play reaches the device through GET /listening from that token.
    [Fact]
    public async Task A_play_keeps_the_owners_catalog_and_its_token_still_catches_up()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        var library = server.Services.GetRequiredService<Library>();
        using var owner = await AdminDeviceAsync(trustedPeers);
        using var phone = await TrustedDeviceAsync(trustedPeers);
        var track = library.Tracks.First(t => t.Title == "Second Song");

        try
        {
            var (_, before, _) = await SendAsync(owner, "GET", "/api/flower/v1/library", "10.0.4.5");

            await SendAsync(phone, "POST", "/api/flower/v1/track-state", "10.0.4.6",
                body: JsonSerializer.Serialize(new TrackStateReportDto([new TrackStateDto(track.Id.ToKey(), 3)])));

            var (status, after, _) = await SendAsync(owner, "GET", "/api/flower/v1/library", "10.0.4.5");
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal(before, after);

            var since = JsonSerializer.Deserialize<LibrarySyncManifestDto>(after)!.ListeningToken!;
            var (_, body, _) = await SendAsync(owner, "GET", "/api/flower/v1/listening", "10.0.4.5", query: Since(since));
            var song = SongIn(body, track);
            Assert.Equal(3, song.PlayCounts![phone.Fingerprint]);
        }
        finally
        {
            track.RemotePlayCounts.Remove(phone.Fingerprint);
            await trustedPeers.RevokeAsync(owner.Fingerprint);
            await trustedPeers.RevokeAsync(phone.Fingerprint);
        }
    }

    // A guest cannot follow the listening, so its own play still reaches it
    // in the catalog.
    [Fact]
    public async Task A_guests_own_play_is_in_the_next_catalog_it_reads()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        var library = server.Services.GetRequiredService<Library>();
        using var guest = await TrustedDeviceAsync(trustedPeers);
        var track = library.Tracks.First(t => t.Title == "Second Song");

        try
        {
            await SendAsync(guest, "GET", "/api/flower/v1/library", "10.0.4.7");

            await SendAsync(guest, "POST", "/api/flower/v1/track-state", "10.0.4.7",
                body: JsonSerializer.Serialize(new TrackStateReportDto([new TrackStateDto(track.Id.ToKey(), 5)])));

            var (_, body, _) = await SendAsync(guest, "GET", "/api/flower/v1/library", "10.0.4.7");
            var song = JsonSerializer.Deserialize<LibrarySyncManifestDto>(body)!.Songs.Single(s => s.Id == track.Id.ToKey());
            Assert.Equal(5, song.PlayCounts![guest.Fingerprint]);
        }
        finally
        {
            track.RemotePlayCounts.Remove(guest.Fingerprint);
            await trustedPeers.RevokeAsync(guest.Fingerprint);
        }
    }

    // A guest's catalog carries nobody's listening but its own; which songs
    // somebody else just played is not its to follow.
    [Fact]
    public async Task A_guest_device_may_not_follow_the_libraries_listening()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        var library = server.Services.GetRequiredService<Library>();
        using var guest = await TrustedDeviceAsync(trustedPeers);

        try
        {
            var (status, body, _) = await SendAsync(
                guest, "GET", "/api/flower/v1/listening", "10.0.4.3", query: Since(library.ListeningToken));
            Assert.Equal(HttpStatusCode.Forbidden, status);
            Assert.Contains(ProblemCodes.NotAdmin, body);

            var (_, catalogBody, _) = await SendAsync(guest, "GET", "/api/flower/v1/library", "10.0.4.3");
            Assert.Null(JsonSerializer.Deserialize<LibrarySyncManifestDto>(catalogBody)!.ListeningToken);
        }
        finally
        {
            await trustedPeers.RevokeAsync(guest.Fingerprint);
        }
    }

    // A token from before a restart, or anything else this server cannot
    // count from: the device reads the catalog instead.
    [Fact]
    public async Task A_listening_token_the_server_cannot_count_from_is_a_conflict()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        using var owner = await AdminDeviceAsync(trustedPeers);

        try
        {
            var (status, _, _) = await SendAsync(
                owner, "GET", "/api/flower/v1/listening", "10.0.4.4", query: Since("0badc0de-1"));
            Assert.Equal(HttpStatusCode.Conflict, status);
        }
        finally
        {
            await trustedPeers.RevokeAsync(owner.Fingerprint);
        }
    }

    [Fact]
    public async Task A_paired_devices_play_count_reaches_the_server_under_that_devices_fingerprint()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        var library = server.Services.GetRequiredService<Library>();
        using var device = await TrustedDeviceAsync(trustedPeers);
        var track = library.Tracks.First(t => t.Title == "Second Song");
        var ownCountBefore = track.PlayCount;
        var totalBefore = track.TotalPlayCount;

        try
        {
            var report = new TrackStateReportDto([new TrackStateDto(track.Id.ToKey(), 7)]);

            var (status, _, _) = await SendAsync(
                device, "POST", "/api/flower/v1/track-state", "10.0.3.1",
                body: JsonSerializer.Serialize(report));

            Assert.Equal(HttpStatusCode.NoContent, status);
            Assert.Equal(7, track.RemotePlayCounts[device.Fingerprint]);
            Assert.Equal(totalBefore + 7, track.TotalPlayCount);

            // Attributed, not absorbed: the server's own tally is untouched, so
            // the same report arriving again cannot inflate it - which is what
            // lets the client re-state its total instead of sending increments
            // with ids to deduplicate. See TrackStateReportDto.
            Assert.Equal(ownCountBefore, track.PlayCount);
        }
        finally
        {
            track.RemotePlayCounts.Remove(device.Fingerprint);
            await trustedPeers.RevokeAsync(device.Fingerprint);
        }
    }

    // And having reached the server, it has to leave it again - otherwise the
    // count is stored where only that one device can see it, which is where it
    // already was.
    [Fact]
    public async Task A_reported_play_count_is_served_back_in_the_catalog()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        var library = server.Services.GetRequiredService<Library>();
        using var device = await TrustedDeviceAsync(trustedPeers);
        var track = library.Tracks.First(t => t.Title == "Love Song");

        try
        {
            await SendAsync(
                device, "POST", "/api/flower/v1/track-state", "10.0.3.2",
                body: JsonSerializer.Serialize(
                    new TrackStateReportDto([new TrackStateDto(track.Id.ToKey(), 4)])));

            var (_, body, _) = await SendAsync(device, "GET", "/api/flower/v1/library", "10.0.3.2");
            var manifest = JsonSerializer.Deserialize<LibrarySyncManifestDto>(body)!;
            var song = manifest.Songs.Single(s => s.Id == track.Id.ToKey());

            Assert.Equal(4, song.PlayCounts![device.Fingerprint]);
        }
        finally
        {
            track.RemotePlayCounts.Remove(device.Fingerprint);
            await trustedPeers.RevokeAsync(device.Fingerprint);
        }
    }

    // What makes re-sending safe, and what the client relies on instead of a
    // durable record of what it has already pushed: a total only ever grows,
    // so applying an older one changes nothing. See Track.RemotePlayCounts.
    [Fact]
    public async Task A_reported_play_count_lower_than_the_one_already_stored_is_ignored()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        var library = server.Services.GetRequiredService<Library>();
        using var device = await TrustedDeviceAsync(trustedPeers);
        var track = library.Tracks.First(t => t.Title == "Alpha Song");

        try
        {
            var id = track.Id.ToKey();
            await SendAsync(device, "POST", "/api/flower/v1/track-state", "10.0.3.3",
                body: JsonSerializer.Serialize(new TrackStateReportDto([new TrackStateDto(id, 9)])));
            await SendAsync(device, "POST", "/api/flower/v1/track-state", "10.0.3.3",
                body: JsonSerializer.Serialize(new TrackStateReportDto([new TrackStateDto(id, 2)])));

            Assert.Equal(9, track.RemotePlayCounts[device.Fingerprint]);
        }
        finally
        {
            track.RemotePlayCounts.Remove(device.Fingerprint);
            await trustedPeers.RevokeAsync(device.Fingerprint);
        }
    }

    // Two devices listening to the same shared library, which is the whole
    // deployment model - neither one overwrites the other, and the track's
    // total is what everybody has played of it.
    [Fact]
    public async Task Two_devices_reporting_the_same_track_are_counted_separately()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        var library = server.Services.GetRequiredService<Library>();
        using var phone = await TrustedDeviceAsync(trustedPeers);
        using var laptop = await TrustedDeviceAsync(trustedPeers);
        var track = library.Tracks.First(t => t.Title == "Beta Song");
        var totalBefore = track.TotalPlayCount;

        try
        {
            var id = track.Id.ToKey();
            await SendAsync(phone, "POST", "/api/flower/v1/track-state", "10.0.3.4",
                body: JsonSerializer.Serialize(new TrackStateReportDto([new TrackStateDto(id, 3)])));
            await SendAsync(laptop, "POST", "/api/flower/v1/track-state", "10.0.3.5",
                body: JsonSerializer.Serialize(new TrackStateReportDto([new TrackStateDto(id, 5)])));

            Assert.Equal(3, track.RemotePlayCounts[phone.Fingerprint]);
            Assert.Equal(5, track.RemotePlayCounts[laptop.Fingerprint]);
            Assert.Equal(totalBefore + 8, track.TotalPlayCount);
        }
        finally
        {
            track.RemotePlayCounts.Remove(phone.Fingerprint);
            track.RemotePlayCounts.Remove(laptop.Fingerprint);
            await trustedPeers.RevokeAsync(phone.Fingerprint);
            await trustedPeers.RevokeAsync(laptop.Fingerprint);
        }
    }

    // A client whose catalog is stale, or one pointed at a different server -
    // the same tolerance the event route has, and for the same reason.
    [Fact]
    public async Task A_reported_count_for_a_track_this_server_does_not_have_is_ignored()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        var library = server.Services.GetRequiredService<Library>();
        using var device = await TrustedDeviceAsync(trustedPeers);
        var track = library.Tracks.First(t => t.Title == "Second Song");

        try
        {
            var (status, _, _) = await SendAsync(
                device, "POST", "/api/flower/v1/track-state", "10.0.3.6",
                body: JsonSerializer.Serialize(new TrackStateReportDto(
                [
                    new TrackStateDto(Guid.NewGuid().ToKey(), 12),
                    new TrackStateDto(track.Id.ToKey(), 6),
                ])));

            Assert.Equal(HttpStatusCode.NoContent, status);
            Assert.Equal(6, track.RemotePlayCounts[device.Fingerprint]);
        }
        finally
        {
            track.RemotePlayCounts.Remove(device.Fingerprint);
            await trustedPeers.RevokeAsync(device.Fingerprint);
        }
    }

    // The other half of "all of it syncs back", and the half a play count
    // cannot stand in for: a star, a last-played and the per-track playback
    // options are single-valued fields on the library's own copy, so they land
    // on the track itself rather than under the reporter's fingerprint.
    [Fact]
    public async Task An_admins_star_and_last_played_reach_the_server_itself()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        var library = server.Services.GetRequiredService<Library>();
        using var device = await AdminDeviceAsync(trustedPeers);
        var track = library.Tracks.First(t => t.Title == "Second Song");
        var playedAt = DateTimeOffset.UtcNow;

        try
        {
            var (status, _, _) = await SendAsync(
                device, "POST", "/api/flower/v1/track-state", "10.0.4.1",
                body: JsonSerializer.Serialize(new TrackStateReportDto(
                [
                    new TrackStateDto(
                        track.Id.ToKey(), Count: 2,
                        LastPlayedAt: playedAt, Starred: true,
                        RememberPlaybackPosition: true, ResumePositionSeconds: 91.5,
                        IgnoreWhenShuffling: true, VolumeAdjustment: -3),
                ])));

            Assert.Equal(HttpStatusCode.NoContent, status);
            Assert.True(track.Starred);
            Assert.Equal(playedAt, track.LastPlayedAt);
            Assert.True(track.RememberPlaybackPosition);
            Assert.Equal(TimeSpan.FromSeconds(91.5), track.ResumePosition);
            Assert.True(track.IgnoreWhenShuffling);
            Assert.Equal(-3, track.VolumeAdjustment);

            // Still attributed, not absorbed - the admin half changes nothing
            // about how the count travels.
            Assert.Equal(2, track.RemotePlayCounts[device.Fingerprint]);
        }
        finally
        {
            track.Starred = false;
            track.LastPlayedAt = null;
            track.RememberPlaybackPosition = false;
            track.ResumePosition = null;
            track.IgnoreWhenShuffling = false;
            track.VolumeAdjustment = 0;
            track.RemotePlayCounts.Remove(device.Fingerprint);
            await trustedPeers.RevokeAsync(device.Fingerprint);
        }
    }

    // A housemate's phone is a full peer of this route and its plays are
    // welcome. What it may not do is restar, re-time or reconfigure the
    // owner's copy of the track for everyone else - and it finds out by being
    // ignored rather than refused, because the count in the same body is
    // perfectly legitimate.
    [Fact]
    public async Task A_non_admins_star_is_dropped_while_its_play_count_still_lands()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        var library = server.Services.GetRequiredService<Library>();
        using var device = await TrustedDeviceAsync(trustedPeers);
        var track = library.Tracks.First(t => t.Title == "Second Song");

        try
        {
            var (status, _, _) = await SendAsync(
                device, "POST", "/api/flower/v1/track-state", "10.0.4.2",
                body: JsonSerializer.Serialize(new TrackStateReportDto(
                [
                    new TrackStateDto(
                        track.Id.ToKey(), Count: 5,
                        LastPlayedAt: DateTimeOffset.UtcNow, Starred: true,
                        VolumeAdjustment: -10),
                ])));

            Assert.Equal(HttpStatusCode.NoContent, status);
            Assert.Equal(5, track.RemotePlayCounts[device.Fingerprint]);
            Assert.False(track.Starred);
            Assert.Null(track.LastPlayedAt);
            Assert.Equal(0, track.VolumeAdjustment);
        }
        finally
        {
            track.RemotePlayCounts.Remove(device.Fingerprint);
            await trustedPeers.RevokeAsync(device.Fingerprint);
        }
    }

    // LastPlayedAt is a high-water mark of "when was this last put on,
    // anywhere", so a device reporting an older session is not news - and the
    // resume position rides with it, exactly as it does in the pulling
    // direction (see Library.MergePlaybackOptions).
    [Fact]
    public async Task An_older_session_does_not_walk_back_last_played_or_the_resume_position_riding_with_it()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        var library = server.Services.GetRequiredService<Library>();
        using var device = await AdminDeviceAsync(trustedPeers);
        var track = library.Tracks.First(t => t.Title == "Second Song");
        var newer = DateTimeOffset.UtcNow;
        track.LastPlayedAt = newer;
        track.ResumePosition = TimeSpan.FromSeconds(120);

        try
        {
            var (status, _, _) = await SendAsync(
                device, "POST", "/api/flower/v1/track-state", "10.0.4.3",
                body: JsonSerializer.Serialize(new TrackStateReportDto(
                [
                    new TrackStateDto(
                        track.Id.ToKey(), Count: 0,
                        LastPlayedAt: newer.AddHours(-2), ResumePositionSeconds: 4),
                ])));

            Assert.Equal(HttpStatusCode.NoContent, status);
            Assert.Equal(newer, track.LastPlayedAt);
            Assert.Equal(TimeSpan.FromSeconds(120), track.ResumePosition);
        }
        finally
        {
            track.LastPlayedAt = null;
            track.ResumePosition = null;
            await trustedPeers.RevokeAsync(device.Fingerprint);
        }
    }

    // The same session reported again - a pause, the app going away - moves
    // the position on without moving the listen.
    [Fact]
    public async Task A_later_report_from_the_same_session_moves_the_resume_position_on()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        var library = server.Services.GetRequiredService<Library>();
        using var device = await AdminDeviceAsync(trustedPeers);
        var track = library.Tracks.First(t => t.Title == "Second Song");
        var listenedAt = DateTimeOffset.UtcNow;
        track.LastPlayedAt = listenedAt;
        track.ResumePosition = TimeSpan.FromSeconds(120);

        try
        {
            var (status, _, _) = await SendAsync(
                device, "POST", "/api/flower/v1/track-state", "10.0.4.3",
                body: JsonSerializer.Serialize(new TrackStateReportDto(
                [
                    new TrackStateDto(
                        track.Id.ToKey(), Count: 0,
                        LastPlayedAt: listenedAt, ResumePositionSeconds: 754),
                ])));

            Assert.Equal(HttpStatusCode.NoContent, status);
            Assert.Equal(listenedAt, track.LastPlayedAt);
            Assert.Equal(TimeSpan.FromSeconds(754), track.ResumePosition);
        }
        finally
        {
            track.LastPlayedAt = null;
            track.ResumePosition = null;
            await trustedPeers.RevokeAsync(device.Fingerprint);
        }
    }

    // RememberPlaybackPosition, IgnoreWhenShuffling and VolumeAdjustment are
    // settings an owner edits in the track info window, not state a sitting
    // leaves behind. They used to ride with LastPlayedAt, which made them
    // unreachable from any device that was not also the one to have played the
    // track most recently: the report was refused, the next catalog pull
    // re-seeded the client baseline, and the same refused report went out
    // again for as long as the pairing lasted.
    [Fact]
    public async Task An_admin_can_change_the_track_settings_without_having_played_it()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        var library = server.Services.GetRequiredService<Library>();
        using var device = await AdminDeviceAsync(trustedPeers);
        var track = library.Tracks.First(t => t.Title == "Second Song");
        var playedHere = DateTimeOffset.UtcNow;
        track.LastPlayedAt = playedHere;

        try
        {
            var (status, _, _) = await SendAsync(
                device, "POST", "/api/flower/v1/track-state", "10.0.4.5",
                body: JsonSerializer.Serialize(new TrackStateReportDto(
                [
                    new TrackStateDto(
                        track.Id.ToKey(), Count: 0, LastPlayedAt: null,
                        RememberPlaybackPosition: true, IgnoreWhenShuffling: true,
                        VolumeAdjustment: -6),
                ])));

            Assert.Equal(HttpStatusCode.NoContent, status);
            Assert.True(track.RememberPlaybackPosition);
            Assert.True(track.IgnoreWhenShuffling);
            Assert.Equal(-6, track.VolumeAdjustment);

            // The listening half is untouched by a report that says nothing
            // about listening - the settings travel on their own, not by
            // quietly claiming a session that never happened.
            Assert.Equal(playedHere, track.LastPlayedAt);
        }
        finally
        {
            track.LastPlayedAt = null;
            track.RememberPlaybackPosition = false;
            track.IgnoreWhenShuffling = false;
            track.VolumeAdjustment = 0;
            await trustedPeers.RevokeAsync(device.Fingerprint);
        }
    }

    // A star has no timestamp to order by, so it is taken as stated rather
    // than compared. What keeps that from being a clobber is on the
    // client, which only speaks up when its answer differs from the one this
    // server last served it.
    [Fact]
    public async Task An_admin_can_unstar_a_track_the_server_holds_as_starred()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        var library = server.Services.GetRequiredService<Library>();
        using var device = await AdminDeviceAsync(trustedPeers);
        var track = library.Tracks.First(t => t.Title == "Second Song");
        track.Starred = true;

        try
        {
            var (status, _, _) = await SendAsync(
                device, "POST", "/api/flower/v1/track-state", "10.0.4.4",
                body: JsonSerializer.Serialize(new TrackStateReportDto(
                    [new TrackStateDto(track.Id.ToKey(), Count: 0, Starred: false)])));

            Assert.Equal(HttpStatusCode.NoContent, status);
            Assert.False(track.Starred);
        }
        finally
        {
            track.Starred = false;
            await trustedPeers.RevokeAsync(device.Fingerprint);
        }
    }

    // The whole point of the feature: the owner of the server can read why a
    // listener's phone is misbehaving without asking them to find a log file.
    [Fact]
    public async Task POST_log_report_stores_the_snapshot_against_the_pushing_device()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        var logs = server.Services.GetRequiredService<ClientLogStore>();
        using var device = await TrustedDeviceAsync(trustedPeers);

        try
        {
            var report = new LogReportDto(device.Fingerprint, "Kitchen iPad", DateTimeOffset.UtcNow,
                [new LogEntryDto(DateTimeOffset.UtcNow, "Warning", "Flower.Something", "it went wrong", null)]);

            var (status, body, _) = await SendAsync(
                device, "POST", "/api/flower/v1/log/report", "10.0.2.8",
                body: JsonSerializer.Serialize(report));

            Assert.Equal(HttpStatusCode.OK, status);
            // The reply is the watermark the pushing device resumes from - see
            // LogWatermarkDto.
            var ack = JsonSerializer.Deserialize<LogWatermarkDto>(body);
            Assert.Equal(report.Entries[0].Timestamp, ack!.LastEntryTimestamp);
            Assert.Equal(ClientLogStore.EventId(report.Entries[0]), ack.LastEventId);
            var stored = logs.Get(device.Fingerprint);
            Assert.NotNull(stored);
            Assert.Equal("Kitchen iPad", stored!.Alias);
            Assert.Equal("it went wrong", Assert.Single(stored.Entries).Message);
        }
        finally
        {
            await trustedPeers.RevokeAsync(device.Fingerprint);
        }
    }

    // What a client asks before its first push of a session: it has no reliable
    // memory of what it already delivered, so it is told rather than guessing -
    // and an unknown device is told "nothing", meaning send the lot.
    [Fact]
    public async Task GET_log_watermark_reports_the_newest_line_the_server_holds()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        using var device = await TrustedDeviceAsync(trustedPeers);

        try
        {
            var (emptyStatus, emptyBody, _) = await SendAsync(
                device, "GET", "/api/flower/v1/log/watermark", "10.0.2.11");

            Assert.Equal(HttpStatusCode.OK, emptyStatus);
            Assert.Null(JsonSerializer.Deserialize<LogWatermarkDto>(emptyBody)!.LastEntryTimestamp);

            var newest = new LogEntryDto(DateTimeOffset.UtcNow, "Warning", "Flower.Something", "second", null);
            var report = new LogReportDto(device.Fingerprint, "Kitchen iPad", DateTimeOffset.UtcNow,
                [new LogEntryDto(DateTimeOffset.UtcNow.AddMinutes(-5), "Information", null, "first", null), newest]);
            await SendAsync(device, "POST", "/api/flower/v1/log/report", "10.0.2.11",
                body: JsonSerializer.Serialize(report));

            var (status, body, _) = await SendAsync(
                device, "GET", "/api/flower/v1/log/watermark", "10.0.2.11");

            Assert.Equal(HttpStatusCode.OK, status);
            var watermark = JsonSerializer.Deserialize<LogWatermarkDto>(body);
            Assert.Equal(newest.Timestamp, watermark!.LastEntryTimestamp);
            Assert.Equal(ClientLogStore.EventId(newest), watermark.LastEventId);
        }
        finally
        {
            await trustedPeers.RevokeAsync(device.Fingerprint);
        }
    }

    // The body is attacker-controlled on a route any trusted device can call.
    // Believing its claimed fingerprint would let one paired device overwrite
    // another's log with whatever it liked - so the snapshot is filed under the
    // fingerprint the signature actually proved.
    [Fact]
    public async Task A_log_report_is_filed_under_the_signed_identity_not_the_body_claim()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        var logs = server.Services.GetRequiredService<ClientLogStore>();
        using var device = await TrustedDeviceAsync(trustedPeers);

        try
        {
            var report = new LogReportDto("somebody-elses-fingerprint", "Not Me", DateTimeOffset.UtcNow,
                [new LogEntryDto(DateTimeOffset.UtcNow, "Information", null, "planted", null)]);

            var (status, _, _) = await SendAsync(
                device, "POST", "/api/flower/v1/log/report", "10.0.2.9",
                body: JsonSerializer.Serialize(report));

            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Null(logs.Get("somebody-elses-fingerprint"));
            Assert.Equal("planted", Assert.Single(logs.Get(device.Fingerprint)!.Entries).Message);
        }
        finally
        {
            await trustedPeers.RevokeAsync(device.Fingerprint);
        }
    }

    // An untrusted caller is refused before the body is even looked at - the
    // same gate every other route in this group sits behind.
    [Fact]
    public async Task An_untrusted_device_cannot_push_a_log_snapshot()
    {
        using var stranger = NewDevice();
        var report = new LogReportDto(stranger.Fingerprint, "Stranger", DateTimeOffset.UtcNow, []);

        var (status, _, _) = await SendAsync(
            stranger, "POST", "/api/flower/v1/log/report", "10.0.2.10",
            body: JsonSerializer.Serialize(report));

        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.Null(server.Services.GetRequiredService<ClientLogStore>().Get(stranger.Fingerprint));
    }

    // Cover art shares this group's gate but must not share its budget. It used
    // to: one request per album tile against a 20-per-60s bulk limit meant a
    // browser head painting an album grid spent the whole allowance on
    // pictures, and the 429 landed on GET /library - the sync itself, starved
    // by the art decorating it.
    [Fact]
    public async Task Fetching_more_cover_art_than_the_bulk_budget_does_not_throttle_the_library()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        using var device = await TrustedDeviceAsync(trustedPeers);

        try
        {
            // Comfortably past the bulk limit of 20, which is roughly one
            // screenful of album tiles.
            for (var i = 0; i < 40; i++)
            {
                var (artStatus, _, _) = await SendAsync(device, "GET", "/api/flower/v1/cover-art", "10.0.2.11");
                Assert.NotEqual(HttpStatusCode.TooManyRequests, artStatus);
            }

            var (status, _, _) = await SendAsync(device, "GET", "/api/flower/v1/library", "10.0.2.11");

            Assert.Equal(HttpStatusCode.OK, status);
        }
        finally
        {
            await trustedPeers.RevokeAsync(device.Fingerprint);
        }
    }

    // A paired device says which artist, and the server decides which of
    // Deezer's people of that name it is - from the albums it holds by them.
    // An artist it holds nothing by is refused before anything is asked of
    // the internet, so no device can use the server to look up whatever
    // name it likes. The fixture library is empty, so every artist is one.
    [Fact]
    public async Task GET_artist_image_refuses_an_artist_the_library_has_no_songs_by()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        using var device = await TrustedDeviceAsync(trustedPeers);

        try
        {
            const string path = "/api/flower/v1/artist-image";
            var (signature, timestamp, nonce) = device.Sign("GET", path, [("artist", "Radiohead")], []);
            var context = await server.Server.SendAsync(c =>
            {
                c.Request.Method = "GET";
                c.Request.Path = path;
                c.Request.QueryString = new QueryString("?artist=Radiohead");
                c.Connection.RemoteIpAddress = IPAddress.Parse("10.0.2.13");
                c.Request.Headers["X-Flower-Fingerprint"] = device.Fingerprint;
                c.Request.Headers["X-Flower-Alias"] = "Kitchen iPad";
                c.Request.Headers["X-Flower-Role"] = "client";
                c.Request.Headers["X-Flower-Signature"] = signature;
                c.Request.Headers["X-Flower-Timestamp"] = timestamp;
                c.Request.Headers["X-Flower-Nonce"] = nonce;
            }, TestContext.Current.CancellationToken);

            Assert.Equal(StatusCodes.Status404NotFound, context.Response.StatusCode);
        }
        finally
        {
            await trustedPeers.RevokeAsync(device.Fingerprint);
        }
    }

    // The route that exists so art stops competing with playback at all. One
    // request per tile is what a grid naturally does and what no per-source
    // budget can absorb: 1400 albums is 1400 requests during one cold scroll.
    // Asking for a screenful at a time is the fix that removes the burst
    // rather than raising the ceiling until it stops hurting.
    [Fact]
    public async Task POST_cover_art_batch_answers_every_id_it_was_asked_about()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        using var device = await TrustedDeviceAsync(trustedPeers);

        try
        {
            var (status, body, _) = await SendForBytesAsync(
                device, "POST", "/api/flower/v1/cover-art/batch", "10.0.2.12",
                body: """{"Ids":["al-one","al-two","al-three"]}""");

            Assert.Equal(HttpStatusCode.OK, status);

            var art = CoverArtBatch.Read(body);
            Assert.NotNull(art);

            // The fixture library is empty, so every album is a zero-length
            // entry - which is the point being pinned: "no picture" is an
            // answer that comes back, not an id quietly dropped. A client
            // tells the two apart, and asks again only for what is missing.
            Assert.Equal(3, art.Count);
            foreach (var id in new[] { "al-one", "al-two", "al-three" })
            {
                Assert.True(art.ContainsKey(id));
                Assert.Empty(art[id]);
            }
        }
        finally
        {
            await trustedPeers.RevokeAsync(device.Fingerprint);
        }
    }

    // The id list is a list of file reads, so its length is not the caller's
    // to choose. A batch is a way to ask for less traffic, not a way to ask
    // for one request's worth of unbounded work.
    [Fact]
    public async Task POST_cover_art_batch_refuses_a_list_longer_than_the_cap()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        using var device = await TrustedDeviceAsync(trustedPeers);

        try
        {
            var ids = string.Join(",", Enumerable.Range(0, CoverArtBatch.MaxIds + 1).Select(i => $"\"al-{i}\""));
            var (status, _, _) = await SendForBytesAsync(
                device, "POST", "/api/flower/v1/cover-art/batch", "10.0.2.13",
                body: $$"""{"Ids":[{{ids}}]}""");

            Assert.Equal(HttpStatusCode.BadRequest, status);
        }
        finally
        {
            await trustedPeers.RevokeAsync(device.Fingerprint);
        }
    }

    [Fact]
    public async Task POST_cover_art_batch_refuses_a_body_that_is_not_a_batch()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        using var device = await TrustedDeviceAsync(trustedPeers);

        try
        {
            foreach (var body in new[] { "{}", """{"Ids":[]}""", "not json at all" })
            {
                var (status, _, _) = await SendForBytesAsync(
                    device, "POST", "/api/flower/v1/cover-art/batch", "10.0.2.14", body: body);

                Assert.Equal(HttpStatusCode.BadRequest, status);
            }
        }
        finally
        {
            await trustedPeers.RevokeAsync(device.Fingerprint);
        }
    }

    // The batch shares ArtLimiter with the single-id route, deliberately: it
    // is the route that exists so art stops competing with the sync, and
    // putting it back on the bulk budget would undo exactly that.
    [Fact]
    public async Task POST_cover_art_batch_does_not_spend_the_bulk_budget()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        using var device = await TrustedDeviceAsync(trustedPeers);

        try
        {
            for (var i = 0; i < 40; i++)
            {
                var (artStatus, _, _) = await SendForBytesAsync(
                    device, "POST", "/api/flower/v1/cover-art/batch", "10.0.2.15",
                    body: """{"Ids":["al-one"]}""");
                Assert.NotEqual(HttpStatusCode.TooManyRequests, artStatus);
            }

            var (status, _, _) = await SendAsync(device, "GET", "/api/flower/v1/library", "10.0.2.15");

            Assert.Equal(HttpStatusCode.OK, status);
        }
        finally
        {
            await trustedPeers.RevokeAsync(device.Fingerprint);
        }
    }

    // ── Continue Playing (POST /album-progress) ───────────────────────────

    private static string AlbumExchange(params AlbumProgressDto[] albums) =>
        JsonSerializer.Serialize(new AlbumProgressExchangeDto([.. albums]));

    private static List<AlbumProgressDto> Albums(string body) =>
        JsonSerializer.Deserialize<AlbumProgressExchangeDto>(body, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!.Albums;

    // The owner's phone and desktop are the pair this exists to join: an
    // album put down on one is where the other finds it.
    [Fact]
    public async Task The_owners_devices_share_one_continue_playing_shelf()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        using var phone = await AdminDeviceAsync(trustedPeers);
        using var desktop = await AdminDeviceAsync(trustedPeers);
        var album = "al-" + Guid.NewGuid().ToString("N")[..16];

        try
        {
            var (sent, _, _) = await SendAsync(phone, "POST", "/api/flower/v1/album-progress", "10.0.4.1",
                body: AlbumExchange(new AlbumProgressDto(album, "track-7", 95, DateTimeOffset.UtcNow)));
            Assert.Equal(HttpStatusCode.OK, sent);

            var (status, body, _) = await SendAsync(desktop, "POST", "/api/flower/v1/album-progress", "10.0.4.2",
                body: AlbumExchange());

            Assert.Equal(HttpStatusCode.OK, status);
            var entry = Albums(body).Single(a => a.AlbumId == album);
            Assert.Equal("track-7", entry.TrackId);
            Assert.Equal(95, entry.PositionSeconds);
        }
        finally
        {
            await trustedPeers.RevokeAsync(phone.Fingerprint);
            await trustedPeers.RevokeAsync(desktop.Fingerprint);
        }
    }

    // Flower has devices, not accounts, so "whose shelf" follows the line the
    // rest of the protocol draws: a listener's phone neither sees the owner's
    // cassette nor moves it.
    [Fact]
    public async Task A_listeners_shelf_is_their_own()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        using var owner = await AdminDeviceAsync(trustedPeers);
        using var listener = await TrustedDeviceAsync(trustedPeers);
        var ownersAlbum = "al-" + Guid.NewGuid().ToString("N")[..16];
        var listenersAlbum = "al-" + Guid.NewGuid().ToString("N")[..16];

        try
        {
            await SendAsync(owner, "POST", "/api/flower/v1/album-progress", "10.0.4.3",
                body: AlbumExchange(new AlbumProgressDto(ownersAlbum, "t1", 10, DateTimeOffset.UtcNow)));

            var (_, listenerBody, _) = await SendAsync(listener, "POST", "/api/flower/v1/album-progress", "10.0.4.4",
                body: AlbumExchange(new AlbumProgressDto(listenersAlbum, "t2", 20, DateTimeOffset.UtcNow)));
            var (_, ownerBody, _) = await SendAsync(owner, "POST", "/api/flower/v1/album-progress", "10.0.4.3",
                body: AlbumExchange());

            Assert.DoesNotContain(Albums(listenerBody), a => a.AlbumId == ownersAlbum);
            Assert.Contains(Albums(listenerBody), a => a.AlbumId == listenersAlbum);
            Assert.DoesNotContain(Albums(ownerBody), a => a.AlbumId == listenersAlbum);
        }
        finally
        {
            await trustedPeers.RevokeAsync(owner.Fingerprint);
            await trustedPeers.RevokeAsync(listener.Fingerprint);
        }
    }

    // Last write wins per album, removals included: a device that finished the
    // album takes it off everywhere, and one still holding an older place
    // cannot put it back.
    [Fact]
    public async Task A_newer_removal_beats_an_older_place_on_the_shelf()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        using var device = await AdminDeviceAsync(trustedPeers);
        var album = "al-" + Guid.NewGuid().ToString("N")[..16];
        var now = DateTimeOffset.UtcNow;

        try
        {
            await SendAsync(device, "POST", "/api/flower/v1/album-progress", "10.0.4.5",
                body: AlbumExchange(new AlbumProgressDto(album, null, 0, now)));

            var (_, body, _) = await SendAsync(device, "POST", "/api/flower/v1/album-progress", "10.0.4.5",
                body: AlbumExchange(new AlbumProgressDto(album, "t3", 50, now.AddMinutes(-5))));

            Assert.True(Albums(body).Single(a => a.AlbumId == album).IsRemoval);
        }
        finally
        {
            await trustedPeers.RevokeAsync(device.Fingerprint);
        }
    }

    [Fact]
    public async Task A_malformed_shelf_is_refused()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        using var device = await TrustedDeviceAsync(trustedPeers);

        try
        {
            var (badJson, _, _) = await SendAsync(device, "POST", "/api/flower/v1/album-progress", "10.0.4.6",
                body: "{ not json");
            var (negative, _, _) = await SendAsync(device, "POST", "/api/flower/v1/album-progress", "10.0.4.6",
                body: AlbumExchange(new AlbumProgressDto("al-x", "t", -1, DateTimeOffset.UtcNow)));

            Assert.Equal(HttpStatusCode.BadRequest, badJson);
            Assert.Equal(HttpStatusCode.BadRequest, negative);
        }
        finally
        {
            await trustedPeers.RevokeAsync(device.Fingerprint);
        }
    }

    [Fact]
    public async Task An_unsigned_shelf_exchange_is_refused()
    {
        var context = await server.Server.SendAsync(c =>
        {
            c.Request.Method = "POST";
            c.Request.Path = "/api/flower/v1/album-progress";
            c.Connection.RemoteIpAddress = IPAddress.Parse("10.0.4.7");
            c.Request.ContentType = "application/json";
            c.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(AlbumExchange()));
        }, TestContext.Current.CancellationToken);

        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
    }

    // Vibe Playlists' two routes (docs/VIBE-PLAYLIST-PLAN.md, "The wire"):
    // open to every paired device, admin or not, and refused with a code the
    // editor can say something about. The fixture has them off.
    [Fact]
    public async Task A_vibe_preview_while_the_owner_has_them_off_says_so()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        using var device = await TrustedDeviceAsync(trustedPeers);
        try
        {
            var (status, body, _) = await SendAsync(device, "POST", VibeRoutes.Preview, "10.0.2.42",
                body: """{"Prompt":"music for a rainy day"}""");

            Assert.Equal(HttpStatusCode.Conflict, status);
            Assert.Equal(ProblemCodes.VibeOff, FlowerProblem.TryRead(body)?.Code);
        }
        finally
        {
            await trustedPeers.RevokeAsync(device.Fingerprint);
        }
    }

    [Fact]
    public async Task A_vibe_preview_needs_a_sentence()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        using var device = await TrustedDeviceAsync(trustedPeers);
        try
        {
            var (status, _, _) = await SendAsync(device, "POST", VibeRoutes.Preview, "10.0.2.43", body: """{"Prompt":"  "}""");

            Assert.Equal(HttpStatusCode.BadRequest, status);
        }
        finally
        {
            await trustedPeers.RevokeAsync(device.Fingerprint);
        }
    }

    // Endless Play's route: refused with its own code while the owner has it
    // off, which the fixture does, and only with songs to go on from.
    [Fact]
    public async Task Endless_play_while_the_owner_has_it_off_says_so()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        using var device = await TrustedDeviceAsync(trustedPeers);
        try
        {
            var (status, body, _) = await SendAsync(device, "POST", VibeRoutes.Endless, "10.0.2.45",
                body: $$"""{"Seeds":["{{Guid.NewGuid()}}"]}""");
            var (empty, _, _) = await SendAsync(device, "POST", VibeRoutes.Endless, "10.0.2.45", body: """{"Seeds":[]}""");

            Assert.Equal(HttpStatusCode.Conflict, status);
            Assert.Equal(ProblemCodes.EndlessPlayOff, FlowerProblem.TryRead(body)?.Code);
            Assert.Equal(HttpStatusCode.BadRequest, empty);
        }
        finally
        {
            await trustedPeers.RevokeAsync(device.Fingerprint);
        }
    }

    // A listener's playlists are its own (Listeners): a guest naming the
    // owner's Vibe Playlist is told there is no such playlist.
    [Fact]
    public async Task Only_a_vibe_playlists_own_listener_can_extend_it()
    {
        var trustedPeers = server.Services.GetRequiredService<TrustedPeerStore>();
        var library = server.Services.GetRequiredService<Library>();
        using var guest = await TrustedDeviceAsync(trustedPeers);
        var owners = new Playlist("Rainy", []) { VibePrompt = "music for a rainy day" };
        library.AddPlaylist(owners);
        try
        {
            var (status, body, _) = await SendAsync(guest, "POST", VibeRoutes.Extend(owners.Id), "10.0.2.44", body: "{}");

            Assert.Equal(HttpStatusCode.NotFound, status);
            Assert.Equal(ProblemCodes.NotFound, FlowerProblem.TryRead(body)?.Code);
        }
        finally
        {
            library.RemovePlaylist(owners);
            await trustedPeers.RevokeAsync(guest.Fingerprint);
        }
    }
}
