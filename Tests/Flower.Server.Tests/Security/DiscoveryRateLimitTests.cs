using System.Net;
using System.Text.Json;

using Flower.Persistence;
using Flower.Server.Services;
using Flower.Server.Tests.TestSupport;
using Flower.Services;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Flower.Server.Tests.Security;

public class DiscoveryRateLimitTests(FlowerServerFixture server) : IClassFixture<FlowerServerFixture>
{
    private async Task<HttpContext> ProbeAsync(string address, string? claimed = null,
        DeviceSigningKey? signer = null, string path = SyncProtocol.InfoPath,
        (string Signature, string Timestamp, string Nonce)? proof = null)
    {
        return await server.Server.SendAsync(context =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Parse(address);
            context.Request.Method = "GET";
            context.Request.Path = path;
            if (claimed != null)
                context.Request.Headers[SignedIdentity.FingerprintHeader] = claimed;
            if (signer == null)
                return;

            var (signature, timestamp, nonce) = proof ?? signer.Sign("GET", path, [], []);
            context.Request.Headers[SignedIdentity.FingerprintHeader] = claimed ?? signer.Fingerprint;
            context.Request.Headers[SignedIdentity.PublicKeyHeader] = signer.PublicKeyBase64;
            context.Request.Headers[SignedIdentity.SignatureHeader] = signature;
            context.Request.Headers[SignedIdentity.TimestampHeader] = timestamp;
            context.Request.Headers[SignedIdentity.NonceHeader] = nonce;
        }, TestContext.Current.CancellationToken);
    }

    private async Task<DeviceSigningKey> PairAsync()
    {
        var key = SyncEndpointTestsKeys.NewDevice();
        await server.Services.GetRequiredService<TrustedPeerStore>()
            .ApproveAsync(key.Fingerprint, "Discovery budget test", key.PublicKeyBase64);
        return key;
    }

    private static async Task AssertPublicAsync(HttpContext context)
    {
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        using var document = await JsonDocument.ParseAsync(context.Response.Body,
            cancellationToken: TestContext.Current.CancellationToken);
        foreach (var name in new[] { "trustsCaller", "addresses", "callerIsAdmin", "listeningToken", "playlistsToken" })
            Assert.True(!document.RootElement.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null,
                $"An unverified request received {name}.");
    }

    [Theory]
    [InlineData(false, "10.0.13.1", "10.0.13.2")]
    [InlineData(true, "10.0.13.3", "10.0.13.4")]
    public async Task Known_and_unknown_fingerprints_have_the_same_unverified_allowance(
        bool sendSignature, string knownAddress, string unknownAddress)
    {
        using var paired = await PairAsync();
        using var unknown = SyncEndpointTestsKeys.NewDevice();
        using var impostor = SyncEndpointTestsKeys.NewDevice();
        var signer = sendSignature ? impostor : null;

        // Crossing the old ten-failure threshold must not reveal that the
        // first claim names a paired device. Both get the anonymous allowance.
        for (var i = 0; i < 120; i++)
        {
            await AssertPublicAsync(await ProbeAsync(knownAddress, paired.Fingerprint, signer));
            await AssertPublicAsync(await ProbeAsync(unknownAddress, unknown.Fingerprint, signer));
        }

        foreach (var (address, claim) in new[] { (knownAddress, paired.Fingerprint), (unknownAddress, unknown.Fingerprint) })
        {
            var refused = await ProbeAsync(address, claim, signer);
            Assert.Equal(StatusCodes.Status429TooManyRequests, refused.Response.StatusCode);
            Assert.Equal("60", refused.Response.Headers.RetryAfter.ToString());
            using var reader = new StreamReader(refused.Response.Body);
            Assert.Equal(ProblemCodes.RateLimited,
                FlowerProblem.TryRead(await reader.ReadToEndAsync(TestContext.Current.CancellationToken))?.Code);
        }
    }

    [Fact]
    public async Task Forged_claims_cannot_spend_a_real_devices_budget_at_the_same_address()
    {
        using var victim = await PairAsync();
        using var other = await PairAsync();
        using var impostor = SyncEndpointTestsKeys.NewDevice();
        const string address = "10.0.13.5";

        for (var i = 0; i < 120; i++)
            await AssertPublicAsync(await ProbeAsync(address, victim.Fingerprint, impostor));

        Assert.Equal(StatusCodes.Status429TooManyRequests,
            (await ProbeAsync(address, victim.Fingerprint, impostor)).Response.StatusCode);
        Assert.Equal(StatusCodes.Status429TooManyRequests, (await ProbeAsync(address)).Response.StatusCode);
        Assert.Equal(StatusCodes.Status200OK, (await ProbeAsync(address, signer: victim)).Response.StatusCode);
        Assert.Equal(StatusCodes.Status200OK, (await ProbeAsync(address, signer: other)).Response.StatusCode);
        // Discovery's forged claims must not poison the signed routes' failure budget.
        Assert.Equal(StatusCodes.Status200OK,
            (await ProbeAsync(address, signer: victim, path: "/api/flower/v1/playlists")).Response.StatusCode);
    }

    [Fact]
    public async Task A_failed_signature_budget_on_a_signed_route_does_not_block_verified_discovery()
    {
        using var victim = await PairAsync();
        using var impostor = SyncEndpointTestsKeys.NewDevice();
        const string address = "10.0.13.6";

        for (var i = 0; i < 10; i++)
            Assert.Equal(StatusCodes.Status401Unauthorized,
                (await ProbeAsync(address, victim.Fingerprint, impostor, "/api/flower/v1/playlists")).Response.StatusCode);
        Assert.Equal(StatusCodes.Status429TooManyRequests,
            (await ProbeAsync(address, victim.Fingerprint, impostor, "/api/flower/v1/playlists")).Response.StatusCode);
        Assert.Equal(StatusCodes.Status200OK, (await ProbeAsync(address, signer: victim)).Response.StatusCode);
    }

    [Fact]
    public async Task Verified_discovery_keeps_its_own_per_device_limit()
    {
        using var busy = await PairAsync();
        using var quiet = await PairAsync();
        const string address = "10.0.13.7";

        for (var i = 0; i < 240; i++)
            Assert.Equal(StatusCodes.Status200OK, (await ProbeAsync(address, signer: busy)).Response.StatusCode);
        Assert.Equal(StatusCodes.Status429TooManyRequests, (await ProbeAsync(address, signer: busy)).Response.StatusCode);
        Assert.Equal(StatusCodes.Status200OK, (await ProbeAsync(address, signer: quiet)).Response.StatusCode);
        await AssertPublicAsync(await ProbeAsync(address));
    }

    [Theory]
    [InlineData(false, "10.0.13.8")]
    [InlineData(true, "10.0.13.9")]
    public async Task Stale_or_replayed_signatures_use_the_anonymous_allowance(bool replay, string address)
    {
        using var paired = await PairAsync();
        var proof = paired.Sign("GET", SyncProtocol.InfoPath, [], []);
        if (replay)
            Assert.Equal(StatusCodes.Status200OK, (await ProbeAsync(address, signer: paired, proof: proof)).Response.StatusCode);
        else
            proof.Timestamp = DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeSeconds().ToString();

        for (var i = 0; i < 120; i++)
            await AssertPublicAsync(await ProbeAsync(address, signer: paired, proof: proof));
        Assert.Equal(StatusCodes.Status429TooManyRequests,
            (await ProbeAsync(address, signer: paired, proof: proof)).Response.StatusCode);
        Assert.Equal(StatusCodes.Status200OK, (await ProbeAsync(address, signer: paired)).Response.StatusCode);
    }
}
