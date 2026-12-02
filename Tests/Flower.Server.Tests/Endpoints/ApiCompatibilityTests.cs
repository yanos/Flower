using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Flower.Models;
using Flower.Persistence;
using Flower.Server.Tests.TestSupport;
using Flower.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Flower.Server.Tests.Endpoints;

public class ApiCompatibilityTests(FlowerServerFixture server) : IClassFixture<FlowerServerFixture>
{
    private async Task<HttpContext> Post(string path, string body)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var point = key.ExportParameters(false).Q;
        using var device = new DeviceSigningKey(key, [0x04, .. point.X!, .. point.Y!]);
        var peers = server.Services.GetRequiredService<TrustedPeerStore>();
        await peers.ApproveAsync(device.Fingerprint, "Audit", device.PublicKeyBase64, isAdmin: true);
        var bytes = Encoding.UTF8.GetBytes(body);
        var (signature, timestamp, nonce) = device.Sign("POST", path, [], bytes);
        try
        {
            return await server.Server.SendAsync(c =>
            {
                c.Connection.RemoteIpAddress = IPAddress.Loopback;
                c.Request.Method = "POST";
                c.Request.Path = path;
                c.Request.ContentType = "application/json";
                c.Request.ContentLength = bytes.Length;
                c.Request.Body = new MemoryStream(bytes);
                c.Request.Headers["X-Flower-Fingerprint"] = device.Fingerprint;
                c.Request.Headers["X-Flower-Signature"] = signature;
                c.Request.Headers["X-Flower-Timestamp"] = timestamp;
                c.Request.Headers["X-Flower-Nonce"] = nonce;
            });
        }
        finally
        {
            await peers.RevokeAsync(device.Fingerprint);
        }
    }

    [Fact]
    public async Task Reporting_a_count_preserves_omitted_settings_and_position()
    {
        var song = server.Services.GetRequiredService<Library>().Find(server.Seeded[0].Id.ToKey())!;
        song.Starred = true;
        song.RememberPlaybackPosition = true;
        song.IgnoreWhenShuffling = true;
        song.VolumeAdjustment = 5;
        song.ResumePosition = TimeSpan.FromSeconds(120);
        var response = await Post("/api/flower/v1/track-state",
            $$"""{"Tracks":[{"TrackId":"{{song.Id.ToKey()}}","Count":1}],"FutureProperty":true}""");
        Assert.Equal(204, response.Response.StatusCode);
        Assert.True(song.Starred);
        Assert.True(song.RememberPlaybackPosition);
        Assert.True(song.IgnoreWhenShuffling);
        Assert.Equal(5, song.VolumeAdjustment);
        Assert.Equal(TimeSpan.FromSeconds(120), song.ResumePosition);

        response = await Post("/api/flower/v1/track-state",
            $$"""{"Tracks":[{"TrackId":"{{song.Id.ToKey()}}","Starred":false,"RememberPlaybackPosition":false,"IgnoreWhenShuffling":false,"VolumeAdjustment":0,"ResumePositionChanged":true}]}""");
        Assert.Equal(204, response.Response.StatusCode);
        Assert.False(song.Starred);
        Assert.False(song.RememberPlaybackPosition);
        Assert.False(song.IgnoreWhenShuffling);
        Assert.Equal(0, song.VolumeAdjustment);
        Assert.Null(song.ResumePosition);
    }

    [Theory]
    [InlineData("/api/flower/v1/track-state", "{")]
    [InlineData("/api/flower/v1/track-state", "{\"Tracks\":null}")]
    [InlineData("/api/flower/v1/track-state", "{\"Tracks\":[null]}")]
    [InlineData("/api/flower/v1/playlists/changes", "{")]
    [InlineData("/api/flower/v1/playlists/changes", "{\"Changes\":[null]}")]
    [InlineData("/api/flower/v1/log/report", "{")]
    [InlineData("/api/flower/v1/album-progress", "{\"Albums\":[null]}")]
    [InlineData("/api/flower/v1/plays", "{\"Plays\":[null]}")]
    public async Task Invalid_requests_return_a_problem_instead_of_an_exception(string path, string body)
    {
        var response = await Post(path, body);
        Assert.Equal(400, response.Response.StatusCode);
        Assert.StartsWith(FlowerProblem.ContentType, response.Response.ContentType);
        using var reader = new StreamReader(response.Response.Body);
        Assert.Equal(ProblemCodes.InvalidRequest, FlowerProblem.TryRead(await reader.ReadToEndAsync(TestContext.Current.CancellationToken))?.Code);
    }

    [Theory]
    [InlineData("1e300")]
    [InlineData("-1")]
    public async Task An_invalid_later_entry_cannot_partially_apply_a_report(string position)
    {
        var library = server.Services.GetRequiredService<Library>();
        var song = library.Find(server.Seeded[3].Id.ToKey())!;
        var token = library.ListeningToken;
        var count = song.RemotePlayCounts.Values.Sum();
        var response = await Post("/api/flower/v1/track-state",
            $$"""{"Tracks":[{"TrackId":"{{song.Id.ToKey()}}","Count":1},{"TrackId":"{{server.Seeded[4].Id.ToKey()}}","ResumePositionSeconds":{{position}}}]}""");
        Assert.Equal(400, response.Response.StatusCode);
        Assert.Equal(count, song.RemotePlayCounts.Values.Sum());
        Assert.Equal(token, library.ListeningToken);
    }

    [Fact]
    public async Task Track_state_answers_with_the_exact_before_and_after_tokens()
    {
        var library = server.Services.GetRequiredService<Library>();
        library.SetStarred(server.Seeded[1].Id.ToKey(), true);
        var catalog = library.ChangeToken;
        var listening = library.ListeningToken;
        var response = await Post("/api/flower/v1/track-state",
            $$"""{"Tracks":[{"TrackId":"{{server.Seeded[2].Id.ToKey()}}","Count":1}]}""");
        Assert.Equal(catalog, response.Response.Headers[TrackStateReportHeaders.PreviousLibraryToken].ToString());
        Assert.Equal(catalog, response.Response.Headers[TrackStateReportHeaders.LibraryToken].ToString());
        Assert.Equal(listening, response.Response.Headers[TrackStateReportHeaders.PreviousListeningToken].ToString());
        Assert.NotEqual(listening, response.Response.Headers[TrackStateReportHeaders.ListeningToken].ToString());
    }

    [Fact]
    public void Unedited_metadata_keeps_smart_playlist_results_after_sync()
    {
        var source = new Track { Title = "Song", Path = "/music/song.flac", Composers = "Bach", BeatsPerMinute = 120,
            Grouping = "Works", Comment = "Note", Publisher = "Publisher", InitialKey = "C", Lyrics = "Large text" };
        var wire = LibraryDtoMapper.ToTrackDto(source, "server");
        var remote = LibrarySyncMapper.ToPlaceholderTrack(wire, "server", "phone");
        var rules = SmartPlaylistRules.MatchAll(
            new SmartCondition(SmartField.Composers, SmartOperator.Is, new SmartValue.Text("Bach")),
            new SmartCondition(SmartField.BeatsPerMinute, SmartOperator.Is, new SmartValue.Number(120)));
        var context = new SmartPlaylistContext(DateTimeOffset.UtcNow);
        Assert.True(SmartPlaylistEvaluator.Matches(source, rules, context));
        Assert.True(SmartPlaylistEvaluator.Matches(remote, rules, context));
        Assert.Equal(source.Grouping, remote.Grouping);
        Assert.Equal(source.Comment, remote.Comment);
        Assert.Equal(source.Publisher, remote.Publisher);
        Assert.Null(wire.Tags!.Lyrics);
    }

    [Fact]
    public async Task Discovery_advertises_protocol_capabilities_and_the_server_build()
    {
        var (status, body) = await server.SendAsync(SyncProtocol.InfoPath);
        Assert.Equal(HttpStatusCode.OK, status);
        var info = JsonSerializer.Deserialize(body, SyncProtocolJsonContext.Default.SyncInfoResponseDto)!;
        Assert.Equal(SyncProtocol.MajorVersion, info.ProtocolMajor);
        Assert.Equal(AppVersion.Display, info.ServerVersion);
        Assert.Contains(SyncProtocol.SelectiveTrackState, info.Capabilities!);
        Assert.Contains(SyncProtocol.SelectivePlaylists, info.Capabilities!);
    }

    [Fact]
    public async Task A_name_only_playlist_patch_preserves_its_definition_and_rows()
    {
        var id = Guid.NewGuid();
        var playlist = new PlaylistSyncPlaylistDto(id, "Before", DateTimeOffset.UtcNow,
            [new PlaylistSyncTrackDto("Alpha Song", "Aurora", "Alpha Album", 100, server.Seeded[0].Id.ToKey())],
            SmartPlaylistRules.MatchAll(new SmartCondition(SmartField.Genre, SmartOperator.Is, new SmartValue.Text("Rock"))));
        var created = await Post("/api/flower/v1/playlists/changes", JsonSerializer.Serialize(
            new PlaylistChangesRequestDto([new PlaylistChangeDto(id, 0, playlist)])));
        Assert.Equal(200, created.Response.StatusCode);
        using var reader = new StreamReader(created.Response.Body);
        var answer = JsonSerializer.Deserialize<PlaylistChangesResponseDto>(await reader.ReadToEndAsync(TestContext.Current.CancellationToken))!;
        var revision = Assert.Single(answer.Answers).Revision;
        var patched = await Post("/api/flower/v1/playlists/changes",
            $$$"""{"Changes":[{"Id":"{{{id}}}","BaseRevision":{{{revision}}},"Fields":["Name"],"Playlist":{"Id":"{{{id}}}","Name":"After"}}]}""");
        Assert.Equal(200, patched.Response.StatusCode);
        var held = server.Services.GetRequiredService<Library>().Playlists.Single(p => p.Id == id);
        Assert.Equal("After", held.Name);
        Assert.True(SmartPlaylistRules.Equivalent(playlist.Rules, held.Rules));
        Assert.Single(held.Entries);
    }
}
