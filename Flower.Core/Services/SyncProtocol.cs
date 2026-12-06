using System.Collections.Generic;

namespace Flower.Services;

// The three facts both ends of LAN discovery have to agree on, in the one place
// neither end owns privately. Before this they lived in the Flower app project,
// which Flower.Server cannot reference (it is the Avalonia one), so a server
// that wanted to be discoverable had no way to advertise the name the client
// browses for or answer the handshake the client makes - which is exactly why
// it never appeared in the sidebar.
public static class SyncProtocol
{
    // What NetworkDiscoveryService browses for and every discoverable Flower
    // server advertises itself as, and the client browses for.
    public const string ServiceType = "_flowersync._tcp";

    public const int HttpPort = 4533;
    public const int HttpsPort = 4534;

    // LocalSend's identity handshake, which this protocol borrows wholesale.
    // A peer is not usable until this resolves - see ResolveAliasAsync.
    public const string InfoPath = "/api/localsend/v2/info";

    public const int MajorVersion = 1;
    public const string SelectiveTrackState = "track-state.selective.v1";
    public const string VerifiedEcho = "sync.echo-transition.v1";
    public const string CatalogMetadata = "catalog.metadata.v1";
    public const string DurablePlayEvents = "plays.durable.v1";
    public const string SelectivePlaylists = "playlists.selective.v1";

    public static IReadOnlyList<string> Capabilities { get; } =
        [SelectiveTrackState, VerifiedEcho, CatalogMetadata, DurablePlayEvents, SelectivePlaylists,
         "listening.delta.v1", "playlists.revisions.v1", "cover-art.batch.v1", "album-progress.v1", "stream-tickets.v1"];
}

// Wire shape for the InfoPath response - camelCase field names come from the
// serializer context's naming policy shared by both ends.
//
// TrustsCaller is null rather than false when the caller did not identify
// itself, so a plain unauthenticated probe cannot be misread as a rejection.
// False goes only to a caller that proved it holds the key for the fingerprint
// it claimed (self-signed, as at pairing), and null to everyone else: fingerprints
// are public, and a "no" for an unknown one beside a null for a known one told
// anybody which devices were paired here.
//
// Addresses is how a client keeps hold of a server it can no longer discover.
// mDNS is link-local, so a client off the home network cannot see the server at
// all - and before this, reachability *was* discovery, which made a paired
// server simply vanish the moment its client left the house. The server reports
// every address it believes it can be reached on (see LocalAddresses), the
// client remembers them for the server it paired with, and probes them in rank
// order later. Empty on a peer that could not enumerate its interfaces, which
// reads as "discover me the old way".
//
// Each entry is a full origin - "http://192.168.1.40:4533",
// "https://music.example.com" - not a bare host:port. The scheme has to travel
// with the address because only the server knows whether it is behind TLS, and
// a client that assumed http could never reach one that is.
// CallerIsAdmin follows TrustsCaller's shape and its reasoning: null when the
// caller did not prove who it is, so an anonymous probe never reads as a
// refusal. It is what lets a client decide whether to offer its holder the
// server's administrator-only controls at all - handing out pairing codes,
// most of it - instead of showing a button whose only outcome is the server's
// own 403. Never a permission in itself: the server re-checks
// TrustedPeer.IsAdmin on every admin route regardless of what a client
// believes about itself.
//
// ImportsMusicAppPlays says whether this server reads play counts from a
// Music.app library of its own. An administrator's device brings its Music.app
// plays to the server only when the server does not, or the same plays would
// be counted twice: once in the server's own figures, once as the device's
// tally (see SyncRolePolicy.MayImportPlayCountsFromMusicApp). Administrators
// only, null for everyone else: it describes the machine the server runs on.
//
// IconEmoji and IconToken are the server's icon (ServerIcon): the emoji for
// anyone, like the alias beside it, and the token naming its picture only for
// a verified caller, since only a paired device can fetch the picture. Null
// when the server has none of either.
//
// VibePlaylists is whether this server makes Vibe Playlists
// (docs/VIBE-PLAYLIST-PLAN.md, "The wire"): "off", "analysing" with
// VibePercent of the library heard so far, or "ready". A paired device offers
// New Vibe Playlist… only when it is not "off", and its own settings say which.
// EndlessPlay is whether it carries a queue on once it runs out
// (MusicLibrarySettings.EndlessPlayEnabled), which a device's own switch
// needs. Verified callers only.
//
// SongPathFormat is where this server files a song added to its library, for
// a paired device to file its own drops the same way (MusicLibrarySettings.
// ImportFolderFormat). Verified callers only.
//
// ListeningToken is the server's Library.ListeningToken, which moves on plays
// where LibraryToken does not, for an owner's device to follow through GET
// /listening. Administrators only, like the route: see ListeningChangesDto.
public sealed record SyncInfoResponseDto(
    string Alias, string Version, string? DeviceModel, string DeviceType,
    string Fingerprint, string PublicKey, bool Download, bool? TrustsCaller,
    string LibraryToken, List<string>? Addresses = null, bool? CallerIsAdmin = null,
    string? PlaylistsToken = null, bool? ImportsMusicAppPlays = null,
    string? IconEmoji = null, string? IconToken = null,
    string? VibePlaylists = null, int? VibePercent = null, bool? EndlessPlay = null,
    string? ListeningToken = null,
    int? ProtocolMajor = null, string? ServerVersion = null, List<string>? Capabilities = null,
    SongPathFormatDto? SongPathFormat = null);

// A song path format on the wire (SongPathFormat): FileNameFormat is null when
// a song keeps its own file name.
public sealed record SongPathFormatDto(string FolderFormat, string? FileNameFormat);
