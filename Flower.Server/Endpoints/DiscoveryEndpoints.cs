using System.Text.Json;

using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Options;

using Flower.Models;
using Flower.Persistence;
using Flower.Server.Configuration;
using Flower.Server.Services;
using Flower.Services;

namespace Flower.Server.Endpoints;

// The identity half of LAN discovery. mDNS (MdnsAdvertiser) only tells a client
// that something is listening at an address; this is where it learns what that
// something is, and it is what turns a bare mDNS hit into a sidebar row - a
// client discards any peer whose handshake it cannot resolve (see
// NetworkDiscoveryService.ResolveAliasAsync).
//
// The response shape (SyncInfoResponseDto, in Flower.Core) is where a client
// learns who it is talking to: the alias to show, the fingerprint and public
// key to pin and sign against, whether this server currently trusts the
// caller, the library token that tells it whether anything changed, and every
// address it can be reached on. This is the only thing on the network that
// answers it - a Flower app used to serve the same shape, back when an app
// could be a server too.
public static class DiscoveryEndpoints
{
    public static void MapDiscoveryEndpoints(this WebApplication app)
    {
        // Resolved here rather than taken as a handler parameter for the reason
        // PairingEndpoints does the same: this is a static class, so there is no
        // type to name as ILogger<T>.
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(DiscoveryEndpoints));

        // Deliberately ungated: a peer has to
        // learn our fingerprint and public key here before either side can
        // evaluate trust at all. LanGuard still fronts it, so this is reachable
        // from the local network and not the open internet.
        //
        // Two halves, though, and only the first is for strangers. The rest -
        // TrustsCaller and the address list - is answered only to a caller whose
        // signature actually verifies against a key this server has on file.
        //
        // The claimed X-Flower-Fingerprint header is not enough to earn that and
        // never was: a fingerprint is public (it is in this very response, and
        // in every pairing invite), so gating on one only asks the caller to
        // repeat something it read. That was tolerable while LanGuard meant this
        // route could not be reached from outside the LAN at all; it stops being
        // tolerable the moment a remote transport is switched on, and the
        // address list - which now includes this server's tailnet address - is
        // the thing it would hand over. See docs/OPEN-INTERNET-REVIEW.md.
        //
        // TrustsCaller is the useful part for an already-paired client: it polls
        // this every ~5s, so a device this server has revoked finds out on its
        // own timetable rather than at its next failed sync. Null when the
        // caller did not prove who it is, so an anonymous probe reads as
        // "unknown", never as a rejection.
        app.MapGet(SyncProtocol.InfoPath, async (
            HttpContext context, IOptionsMonitor<FlowerServerOptions> optionsMonitor,
            DeviceSigningKey signingKey, TrustedPeerStore trustedPeers, Library library,
            NonceReplayGuard replayGuard, IServer boundServer, PublicReachability publicReachability,
            MdnsAdvertiser advertiser, RequestGate gate, ServerIconStore icons, SemanticAudioService vibe,
            PlaylistRevisions playlistRevisions) =>
        {
            // Monitor, not IOptions, for the same reason Program.cs's LanGuard
            // gate uses one: both settings this reads - the alias and
            // AdvertisedHost - are editable from the admin API, and IOptions
            // binds once for the life of the process. Bound once, the settings
            // page would show an operator the value they just saved while this
            // route kept handing clients the old one, with nothing to say which
            // was true but a restart. AdvertisedHost is the one that makes it
            // more than cosmetic: it is how a client learns where to find this
            // server after leaving the LAN (see docs/REMOTE-ACCESS.md), so
            // a stale one is a phone that cannot get home.
            //
            // Read once per request rather than per use, so the two fields
            // below cannot come from different edits of the same file.
            var options = optionsMonitor.CurrentValue;
            // Budgeted like everything else since docs/SECURITY.md
            // step 2, which found this route answering without limit. It
            // answers strangers rather than refusing them, so the halves are
            // asked separately (see RequestGate): a caller that did not try to
            // sign - a stranger, or a client before it has a key - is one
            // address's anonymous budget, and a signed one is checked like any
            // other and then charged to its own device.
            var now = DateTimeOffset.UtcNow;
            var claimed = DeviceSignatureAuth.GetIdentityValue(context.Request, SignedIdentity.FingerprintHeader);
            var signed = !string.IsNullOrEmpty(claimed)
                && trustedPeers.GetPublicKey(claimed) != null
                && !string.IsNullOrEmpty(DeviceSignatureAuth.GetIdentityValue(context.Request, SignedIdentity.SignatureHeader));

            if (!signed && !gate.AdmitAnonymousInfo(context, now))
                return RateLimitResponse.TooManyRequests(context);
            if (signed && !gate.FailuresAllow(context, claimed!, now))
                return RateLimitResponse.TooManyRequests(context);

            // GET, so the signed body is always empty.
            var caller = DeviceSignatureAuth.AuthenticateTrustedPeer(
                context.Request, [], trustedPeers, replayGuard);
            var callerIsTrusted = caller.Failure == PeerAuthFailure.None;

            if (signed && caller.Failure == PeerAuthFailure.BadSignature)
                gate.NoteFailure(context, claimed!, now);
            if (callerIsTrusted && !gate.ChargeDevice(RequestGate.Plane.Info, caller.Fingerprint!, now))
                return RateLimitResponse.TooManyRequests(context);
            // Whether the caller said anything about itself at all, kept apart
            // from whether it proved it: AuthenticateTrustedPeer answers both
            // with NotTrusted, but a probe that claimed no identity has not been
            // rejected and must not be told it was.
            var callerClaimedIdentity = !string.IsNullOrEmpty(
                DeviceSignatureAuth.GetIdentityValue(context.Request, SignedIdentity.FingerprintHeader));

            // The one thing this handshake learns about the caller rather than
            // about itself. Every signed request carries the sender's current
            // alias, but this is the only route every paired device calls on a
            // timer, so it is where a rename lands: without it the alias is
            // whatever the device was called the day it redeemed its pairing
            // code, and the operator's Devices list and log picker keep showing
            // that name for good.
            //
            // Verified callers only, and not merely because it is tidy. The
            // alias header is unauthenticated text on its own - honouring one
            // from an anonymous probe would let anything that can reach this
            // port relabel somebody else's phone in this server's own logs,
            // which is a way to make an audit trail lie.
            //
            // Cleaned first (DeviceAlias), so the log line below names what was
            // stored rather than whatever text the device sent.
            if (callerIsTrusted &&
                DeviceAlias.Clean(DeviceSignatureAuth.GetIdentityValue(context.Request, SignedIdentity.AliasHeader)) is { } claimedAlias &&
                await trustedPeers.RenameAsync(caller.Fingerprint!, claimedAlias) is { } previousAlias)
            {
                // Information, on the same footing as PairingEndpoints' line
                // for the pairing itself: a device changing names is precisely
                // what makes a months-old log line confusing later, so the
                // change needs a record joining the two names - which is why
                // RenameAsync hands back the one it replaced. Reporting the
                // write at all is also what keeps this to one line per rename
                // rather than one per poll.
                logger.LogInformation(
                    "{PreviousAlias} ({Fingerprint}) is now called {Alias}.",
                    previousAlias, caller.Fingerprint, claimedAlias);
            }

            var (vibeState, vibePercent) = callerIsTrusted ? vibe.Report.DescribeForInfo(vibe.RunsVibePlaylists) : (null, null);

            // The name this server actually announced, not the configured
            // one: they differ when another server already had it, and a
            // client labels the row it found by what this says.
            var response = new SyncInfoResponseDto(
                advertiser.Name,
                "2.0",
                null,
                "server",
                signingKey.Fingerprint,
                signingKey.PublicKeyBase64,
                Download: false,
                // Only NotTrusted is a statement about the caller. A signature
                // that merely failed to verify says nothing about whether this
                // server trusts them, so it must not be reported as "no" - see
                // PeerAuthFailure.
                !callerClaimedIdentity ? null : caller.Failure switch
                {
                    PeerAuthFailure.None => true,
                    // No key on file for the fingerprint claimed - never
                    // approved, or approved and since revoked. The durable
                    // statement, and the one a revoked device needs to hear -
                    // so it is told only to a caller that holds the key the
                    // fingerprint is the hash of, which a revoked device still
                    // does. Anyone else claiming a fingerprint gets null here
                    // and null below, so the two cannot be told apart, and
                    // "is this device paired here?" has no answer for a
                    // caller who is not that device.
                    PeerAuthFailure.NotTrusted =>
                        DeviceSignatureAuth.VerifySelfSigned(context.Request, [], replayGuard) != null
                            ? false
                            : null,
                    // A key *is* on file; this one request just didn't verify.
                    // Says nothing about the pairing, so it reads as unknown.
                    _ => null,
                },
                library.ChangeToken,
                // Every address this server thinks it can be reached on,
                // including its tailnet one - the whole point being that a
                // client which paired here on the LAN keeps working after it
                // leaves. See LocalAddresses and REMOTE-ACCESS.md.
                //
                // Verified peers only. This is the one field in the handshake
                // that describes the server's own network position rather than
                // its identity, and it is only ever of use to a peer that has
                // paired - which is exactly the peer that can sign for it.
                callerIsTrusted
                    ? ReachableOrigins(boundServer, options, publicReachability.OriginFor(options), logger)
                    : null,
                // Whether this caller is one of this server's administrators,
                // on the same terms as TrustsCaller above: only a caller whose
                // signature verified gets an answer, and everyone else gets
                // null rather than a "no" they did not earn. A client uses it
                // to decide whether to show the administrator-only controls -
                // see MainViewModel.CanInviteDeviceToPairedServer. It grants
                // nothing: AdminEndpoints checks the same store itself on
                // every request.
                callerIsTrusted ? trustedPeers.IsAdmin(caller.Fingerprint!) : null,
                // What tells a client that stayed open that a playlist changed
                // on another device - one of its own listener's, since those
                // are the only ones it syncs (see Listeners). Library's own
                // PlaylistsToken counts every listener's edits, so a guest
                // renaming its own playlist would send every owner device off
                // to re-sync theirs. Verified callers only, like the address
                // list: nobody else has playlists here to watch.
                callerIsTrusted
                    ? playlistRevisions.TokenFor(Listeners.For(caller.Fingerprint!, trustedPeers.IsAdmin(caller.Fingerprint!)))
                    : null,
                // Whether this server counts Music.app's plays itself, so an
                // administrator's Mac does not count them a second time - see
                // SyncInfoResponseDto. Administrators only: nobody else's
                // device imports anything.
                callerIsTrusted && trustedPeers.IsAdmin(caller.Fingerprint!)
                    ? ImportsMusicAppPlays(options)
                    : null,
                // The icon (ServerIcon): the emoji for anyone, as the alias
                // is, and the picture's token only for a caller who could
                // fetch the picture it names.
                options.IconEmoji.Length > 0 ? options.IconEmoji : null,
                callerIsTrusted ? icons.Current?.Token : null,
                // Whether this server makes Vibe Playlists, for a paired
                // device to offer them or not - see SyncInfoResponseDto.
                vibeState,
                vibePercent,
                // And whether it carries a queue on once it runs out, for a
                // paired device's own Endless Play switch to say so.
                callerIsTrusted ? vibe.RunsEndlessPlay : null,
                // What moves on a play, for an owner's device to follow
                // through GET /listening - see SyncInfoResponseDto.
                // Administrators only: nobody else may read that route.
                callerIsTrusted && trustedPeers.IsAdmin(caller.Fingerprint!)
                    ? library.ListeningToken
                    : null,
                ProtocolMajor: SyncProtocol.MajorVersion,
                ServerVersion: AppVersion.Display,
                Capabilities: [.. SyncProtocol.Capabilities],
                // Where a song added to this library is filed, for a paired
                // device to file its own drops the same way. Verified callers
                // only, like the rest of the library's business.
                SongPathFormat: callerIsTrusted ? SongPathFormat.From(options).ToDto() : null);

            // Signed, over the bytes sent, whenever the caller signed its
            // request: trustsCaller: false is how a revoked device finds out,
            // and a client unpairs on it only when this server's key - the one
            // pinned at pairing - says so. See ServerResponseSignature.
            return Problems.Signed(context, StatusCodes.Status200OK, "application/json",
                JsonSerializer.Serialize(response, SyncProtocolJsonContext.Default.SyncInfoResponseDto));
        });
    }

    // Every origin this server can be reached on, https first.
    //
    // Both schemes, because both listeners are real and they serve different
    // callers: the plain one is what a browser tab on a LAN address and an old
    // bookmark use, the TLS one is what a paired Flower client should prefer. Listing both and letting the client choose is what makes moving
    // to TLS cost the operator nothing - see FlowerServerOptions.HttpsPort.
    //
    // Ordered rather than merely collected: the client breaks a tie between two
    // origins for the same peer on the same network by scheme, but only after
    // ranking by whether they answered at all, so a certificate this client
    // cannot validate degrades to the plain origin instead of to nothing. See
    // NetworkDiscoveryService.KnownDevices.
    // Internal rather than private: the settings page shows the same list back
    // to an operator (AdminEndpoints.Describe), and "where can this server be
    // reached" having two answers - one told to clients, one shown on the page
    // that configures it - is the drift worth not having.
    //
    // publicOrigin is PublicReachability.OriginFor's answer: the address the
    // internet reaches this server at, when the operator has opened the door
    // and not said where it is themselves. Last, because every address above it
    // is cheaper to reach from anywhere it works at all.
    // logger is where "this machine's interfaces could not be read" is said -
    // the one reason this list could come back empty that nothing else in the
    // log would explain (see LocalAddresses).
    internal static List<string> ReachableOrigins(
        IServer boundServer, FlowerServerOptions options, string? publicOrigin, ILogger? logger = null)
    {
        var bound = boundServer.Features.Get<IServerAddressesFeature>()?.Addresses ?? [];
        var origins = new List<string>();

        if (MdnsAdvertiser.AdvertisablePort(bound, Uri.UriSchemeHttps) is { } httpsPort)
            origins.AddRange(LocalAddresses.Reachable(httpsPort, advertisedHost: null, Uri.UriSchemeHttps, logger));

        // AdvertisedHost travels with the plain listener only. It describes
        // whatever terminates in front of this server - a reverse proxy, a
        // remapped container port - and nothing here knows whether that front
        // end speaks TLS on the https port too. An operator whose proxy does
        // says so by writing the scheme into AdvertisedHost itself, which
        // LocalAddresses honours over the one passed here.
        origins.AddRange(LocalAddresses.Reachable(
            MdnsAdvertiser.AdvertisablePort(bound, Uri.UriSchemeHttp) ?? SyncProtocol.HttpPort,
            options.AdvertisedHost, logger: logger));

        if (publicOrigin != null && !origins.Contains(publicOrigin, StringComparer.OrdinalIgnoreCase))
            origins.Add(publicOrigin);

        return origins;
    }

    // Whether this server's own scan reads play counts from a Music.app
    // library (LibraryImportService.ApplyITunesImports): both switches on, and
    // a library there to read. The switches first, so a server that never
    // imports - one in a container, a Linux box - never looks for one.
    public static bool ImportsMusicAppPlays(FlowerServerOptions options) =>
        options is { IntegrateWithITunes: true, SyncPlayCountFromITunes: true }
        && Flower.Importer.Importer.TryResolveAppleMusicFolder() != null;
}
