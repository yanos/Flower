using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading.Channels;

using Microsoft.AspNetCore.Hosting.Server;

using Microsoft.Extensions.Options;

using Flower.Importer;
using Flower.Models;
using Flower.Logging;
using Flower.Persistence;
using Flower.Server.Configuration;
using Flower.SemanticAudio;
using Flower.Server.Services;
using Flower.Services;


namespace Flower.Server.Endpoints;

// The admin API: issuing pairing codes, listing and revoking devices, and - for
// the browser settings page - reading and writing this server's own
// configuration, triggering a rescan and reading its log.
//
// There is no login route here, and no admin password anywhere in this project.
// Under SYNC-PLAN.md's "Passwordless by design" a device pairs by redeeming a code
// and then signs every request with its keypair, so these routes are gated by the
// same device-signature check as everything else (DeviceSignatureAuth) plus
// TrustedPeer.IsAdmin. That collapses what used to be two authentication
// mechanisms into one, and it is why AdminAuthService - bearer tokens, a login
// endpoint, a configured username and password - was deleted outright rather than
// kept as a fallback.
//
// A browser is not an exception to any of that any more. It used to be - it held
// a server-minted session token because .NET-for-WebAssembly has no asymmetric
// crypto - and that token was the last bearer credential in the project. It now
// generates a non-extractable P-256 keypair through WebCrypto, redeems a pairing
// code like any other device, and signs (see BrowserPeerCredentials, and
// docs/OPEN-INTERNET-REVIEW.md finding 7 for why a bearer token in a URL was the
// thing standing between this server and a remote transport).
public static class AdminEndpoints
{
    // Budgets are RequestGate's, charged per device once a request verifies
    // (docs/SECURITY.md step 2): the admin plane at 120 a minute,
    // sized for a person driving the settings page - which opens by fetching
    // devices, settings and the log at once - and the upload plane at 3000.
    //
    // Uploads have a budget of their own for the reason cover art and
    // playback each have one on the sync surface: a device sending an album is
    // two requests a song, back to back, and charged to the admin budget it
    // would lock the owner out of the settings page for as long as the album
    // took. Wide, because the traffic is legitimate and fast on a LAN, and
    // because what makes an upload expensive to receive is closed off before
    // the budget is even relevant: the gate reads no body for a fingerprint it
    // has no key for, and allows a known one ten failed signatures a minute
    // from any one address.
    //
    // The admin surface had no budget at all until docs/OPEN-INTERNET-REVIEW.md
    // went looking for one, and then it was keyed by source address.

    private const string UploadsRoute = "/library/uploads";
    private const string UploadsPath = "/api/admin" + UploadsRoute;
    private const string MoveRoute = "/library/move";
    private const string MovePath = "/api/admin" + MoveRoute;
    private const string TagsRoute = "/library/tags";
    private const string TagsPath = "/api/admin" + TagsRoute;
    private const string ArtworkRoute = "/library/artwork";
    private const string ArtworkPath = "/api/admin" + ArtworkRoute;
    private const string ServerIconRoute = "/server-icon";

    // What a device keeping this server's files in step with its own sends:
    // files, and - one request a song - the news that a file has moved. A
    // renamed album folder is as many of those as it has tracks, which is why
    // moves are charged here and not to the settings page's budget.
    private static bool IsUpload(PathString path) =>
        path.StartsWithSegments(UploadsPath, StringComparison.OrdinalIgnoreCase)
        || path.Equals(MovePath, StringComparison.OrdinalIgnoreCase)
        || path.Equals(TagsPath, StringComparison.OrdinalIgnoreCase)
        || path.Equals(ArtworkPath, StringComparison.OrdinalIgnoreCase);

    public static void MapAdminEndpoints(this WebApplication app)
    {
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(AdminEndpoints));

        var jsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        var authenticated = app.MapGroup("/api/admin").AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var isUpload = IsUpload(http.Request.Path);
            var services = http.RequestServices;
            var trustedPeers = services.GetRequiredService<TrustedPeerStore>();

            // Nothing is decided here from the fingerprint a request claims,
            // before its signature is checked. There used to be: an upload
            // claiming a paired device that was not an admin was refused 403
            // at once, to spare buffering its megabytes. That answer differed
            // from the one an admin's fingerprint got (a 401, once the
            // signature failed), so anyone could learn which devices
            // administer this server by naming fingerprints with a junk
            // signature - which /info is careful never to tell an unsigned
            // caller. After docs/SECURITY.md step 2 it also bought
            // little: the gate reads no body for a fingerprint it has no key
            // for, and caps failed signatures per address and fingerprint.
            // So not-admin is said only to a request that has proved who it is.
            // Signed requests may carry a body (PUT /settings does), and the
            // gate buffers it so the signature - which covers a hash of it -
            // can be checked. No handler below binds the body as a parameter,
            // which is what makes this possible at all: minimal APIs bind
            // parameters *before* endpoint filters run, so a body-bound
            // parameter would have consumed the stream before this could ever
            // see it.
            var admitted = await services.GetRequiredService<RequestGate>().AdmitAsync(
                http, isUpload ? RequestGate.Plane.Upload : RequestGate.Plane.Admin, MaxBodyBytes, logger);
            if (admitted.Outcome != RequestGate.Outcome.Admitted)
                return Problems.ForGate(admitted, http);

            var fingerprint = admitted.Fingerprint!;

            // Authenticated as *a* peer is not authorized as an admin: a paired
            // phone can sign a perfectly valid request to these routes, and must
            // still be turned away.
            // A 403 written here, not Results.Forbid(): Forbid() runs the ASP.NET
            // Core authentication stack's forbid handler, and this app registers
            // no authentication scheme at all - it authenticates by device
            // signature - so it throws rather than answering, turning every
            // "paired but not an admin" refusal into a 500.
            if (!trustedPeers.IsAdmin(fingerprint))
            {
                // Warning, and deliberately louder than a failed signature:
                // this caller *is* a paired device and its signature verified,
                // it simply is not an admin. A phone reaching for /api/admin is
                // either a bug or the most interesting thing in the log.
                logger.LogWarning(
                    "Refused {Method} {Path} for {Fingerprint} from {RemoteAddress}: "
                    + "the device is paired and verified, but is not an admin.",
                    http.Request.Method, http.Request.Path.Value, fingerprint,
                    http.Connection.RemoteIpAddress?.ToString() ?? "(unknown)");
                return Problems.NotAdmin();
            }

            http.Items[AdminFingerprintKey] = fingerprint;
            return await next(context);
        });

        // grantsAdmin is set by the issuer, never claimed by the redeemer -
        // see PairingCodeService. This is the "add another admin device" path
        // as well as the ordinary "add a device" one.
        authenticated.MapPost("/pairing-codes", async (
            HttpContext context, PairingCodeService pairing, DeviceSigningKey signingKey,
            IOptionsMonitor<FlowerServerOptions> options, IServer boundServer, PublicAddressProbe publicAddress,
            PublicReachability publicReachability, bool grantsAdmin = false) =>
        {
            var (code, expiresAt) = pairing.GenerateCode(grantsAdmin);
            // Looked up before the invite is built, because the public origin
            // is made from it and it is what lets a link handed to somebody
            // away from home work there. Cached, so this dials out at most
            // once per CacheFor however many codes are issued - and only when
            // public access is on, since otherwise there is no public origin
            // to put in the link (PublicReachability.OriginFor).
            if (options.CurrentValue.AllowPublicAccess)
                await publicAddress.GetAsync(context.RequestAborted);
            var invite = BuildInvite(context, signingKey, options.CurrentValue, boundServer, publicReachability, code);
            // Two renderings of one code, because the two things that redeem it
            // cannot read the same thing. A Flower app scans or types the
            // flower:// invite; a browser tab needs a link it can be opened at,
            // and redeems the code from the fragment on first load (see
            // BrowserPeerCredentials). Both consume the same single-use code, so
            // whichever gets there first is the device that pairs.
            var browserUrl = WebUiHosting.BuildBrowserPairingUrl(
                WebUiHosting.BrowserOriginFor(context.Request), code);

            // Audited because of what it can become: whoever redeems this gets
            // the library, and with grantsAdmin, this server's settings. The
            // code itself is never logged - it is a live credential until it is
            // redeemed or expires, which is exactly why Program.cs prints its
            // startup code to the console instead of through the logger.
            logger.LogInformation(
                "{Fingerprint} issued a pairing code (admin: {GrantsAdmin}) expiring at {ExpiresAt}.",
                context.Items[AdminFingerprintKey], grantsAdmin, expiresAt);

            return Results.Json(
                new AdminPairingCodeDto(code, expiresAt, grantsAdmin, invite.ToString(), browserUrl), jsonOptions);
        });

        authenticated.MapGet("/devices", (TrustedPeerStore store, ClientLogStore logs, NowPlayingStore nowPlaying) =>
        {
            var devices = store.Load()
                .Select(p => new AdminDeviceDto(
                    p.Fingerprint, p.Alias, p.ApprovedAt, p.IsAdmin, p.LastSeenAt, logs.Has(p.Fingerprint),
                    nowPlaying.Get(p.Fingerprint)))
                .ToList();
            return Results.Json(devices, jsonOptions);
        });

        authenticated.MapDelete("/devices/{fingerprint}", async (
            string fingerprint, HttpContext context, TrustedPeerStore store,
            StreamTicketService tickets, NowPlayingStore nowPlaying) =>
        {
            // Revoking the key this very request was signed with would lock the
            // caller out mid-session, and is far more likely a misclick on the
            // wrong row than a deliberate act. Removing another admin is still
            // allowed.
            if (string.Equals(context.Items[AdminFingerprintKey] as string, fingerprint, StringComparison.Ordinal))
                return Problems.BadRequest("A device cannot revoke itself.");

            await store.RevokeAsync(fingerprint);
            // Otherwise "revoke this device" would leave its already-minted
            // stream URLs playable for the rest of their lifetime.
            tickets.RevokeFor(fingerprint);
            nowPlaying.Forget(fingerprint);

            // The counterpart to the pairing line above: access granted and
            // access taken away should both be recoverable from the log, not
            // just inferable from a device having gone quiet.
            logger.LogInformation(
                "{Admin} revoked device {Fingerprint} and its outstanding stream tickets.",
                context.Items[AdminFingerprintKey], fingerprint);

            return Results.NoContent();
        });

        authenticated.MapGet("/settings", async (
            HttpContext context, IOptionsMonitor<FlowerServerOptions> options, IServer boundServer,
            PublicAddressProbe publicAddress, PublicReachability publicReachability, DeviceSigningKey signingKey,
            MdnsAdvertiser advertiser, IConfiguration configuration, ServerIconStore icons) =>
            Results.Json(
                await DescribeAsync(options.CurrentValue, boundServer, publicAddress, publicReachability, advertiser, configuration, signingKey, icons, context.RequestAborted),
                jsonOptions));

        // Read from the raw (buffered, rewound) stream rather than a bound
        // parameter - see the filter above for why no route here may bind a body.
        authenticated.MapPut("/settings", async (
            HttpContext context, IOptionsMonitor<FlowerServerOptions> options, IConfiguration configuration,
            LibraryRescanCoordinator rescans, IServer boundServer, PublicAddressProbe publicAddress,
            PublicReachability publicReachability, DeviceSigningKey signingKey, MdnsAdvertiser advertiser,
            ServerIconStore icons, SemanticAudioService vibe) =>
        {
            ServerSettingsUpdateDto? update;
            try
            {
                update = await JsonSerializer.DeserializeAsync<ServerSettingsUpdateDto>(
                    context.Request.Body, jsonOptions, context.RequestAborted);
            }
            catch (JsonException ex)
            {
                return Problems.BadRequest(ex.Message);
            }

            if (update == null)
                return Problems.BadRequest("A settings body is required.");
            if (update.VibeClipsPerSong is { } requestedClips && !ClipGrid.Settings.Contains(requestedClips))
                return Problems.BadRequest($"Clips per song is one of {string.Join(", ", ClipGrid.Settings)} (0 for the whole song).");
            if (update.AllowedCidrs is { } requestedCidrs && LanGuard.UnreadableCidrs(Normalize(requestedCidrs)).FirstOrDefault() is { } unreadable)
                return Problems.BadRequest($"\"{unreadable}\" is not a network. Write an address and a prefix length, like 10.8.0.0/24.");

            var before = options.CurrentValue;
            var values = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);

            // A setting something above flower-server.json sets is left alone:
            // the write would be outranked the moment it landed, and the page
            // greys the field out for that reason (SettingsOverrides).
            var locked = SettingsOverrides.Describe(configuration);
            bool Editable(string option) => !locked.ContainsKey(option);

            // Applied over a copy rather than re-read afterwards. Re-reading looks
            // more honest but is not: flower-server.json is watched with
            // reloadOnChange, and that watcher is debounced, so CurrentValue right
            // after the write is still the *old* value more often than not - the
            // page would show the change reverting and then quietly reappearing.
            var after = new FlowerServerOptions
            {
                DataDirectory = before.DataDirectory,
                WebUiPath = before.WebUiPath,
                Alias = before.Alias,
                IconEmoji = before.IconEmoji,
                AdvertisedHost = before.AdvertisedHost,
                AdvertiseOnLan = before.AdvertiseOnLan,
                TrustTailscaleRange = before.TrustTailscaleRange,
                AllowPublicAccess = before.AllowPublicAccess,
                AllowedCidrs = [.. before.AllowedCidrs],
                LibraryPaths = [.. before.LibraryPaths],
                IntegrateWithITunes = before.IntegrateWithITunes,
                SyncPlayCountFromITunes = before.SyncPlayCountFromITunes,
                SyncDateAddedFromITunes = before.SyncDateAddedFromITunes,
                AiFeaturesEnabled = before.AiFeaturesEnabled,
                VibeEnabled = before.VibeEnabled,
                VibeClipsPerSong = before.VibeClipsPerSong,
                EndlessPlayEnabled = before.EndlessPlayEnabled,
                SemanticAudioPaused = before.SemanticAudioPaused,
                ImportFolderFormat = before.ImportFolderFormat,
                RenameImportsFromTags = before.RenameImportsFromTags,
                ImportFileNameFormat = before.ImportFileNameFormat,
            };

            // Compared against the *resolved* name, not the configured one: an
            // unset Alias reads as the machine name everywhere it is used, and
            // that is what the page was shown (see Describe). Comparing against
            // the raw empty string would make simply opening the settings page
            // and pressing OK write the machine name into flower-server.json and
            // announce a restart to apply a change nobody made.
            if (update.Alias is { } alias && alias.Trim() != MdnsAdvertiser.InstanceName(before) && Editable(nameof(FlowerServerOptions.Alias)))
            {
                after.Alias = alias.Trim();
                values[nameof(FlowerServerOptions.Alias)] = JsonValue.Create(after.Alias);
            }
            // One emoji or a picture, never both: an emoji chosen replaces the
            // picture, as a picture chosen replaces the emoji (/server-icon).
            var removePicture = false;
            if (update.IconEmoji is { } iconEmoji && ServerIcon.CleanEmoji(iconEmoji) != before.IconEmoji && Editable(nameof(FlowerServerOptions.IconEmoji)))
            {
                after.IconEmoji = ServerIcon.CleanEmoji(iconEmoji);
                values[nameof(FlowerServerOptions.IconEmoji)] = JsonValue.Create(after.IconEmoji);
                removePicture = after.IconEmoji.Length > 0;
            }
            if (update.AdvertisedHost is { } advertisedHost && advertisedHost.Trim() != before.AdvertisedHost && Editable(nameof(FlowerServerOptions.AdvertisedHost)))
            {
                after.AdvertisedHost = advertisedHost.Trim();
                values[nameof(FlowerServerOptions.AdvertisedHost)] = JsonValue.Create(after.AdvertisedHost);
            }
            if (update.AdvertiseOnLan is { } advertiseOnLan && advertiseOnLan != before.AdvertiseOnLan && Editable(nameof(FlowerServerOptions.AdvertiseOnLan)))
            {
                after.AdvertiseOnLan = advertiseOnLan;
                values[nameof(FlowerServerOptions.AdvertiseOnLan)] = JsonValue.Create(advertiseOnLan);
            }
            if (update.TrustTailscaleRange is { } trustTailscale && trustTailscale != before.TrustTailscaleRange && Editable(nameof(FlowerServerOptions.TrustTailscaleRange)))
            {
                after.TrustTailscaleRange = trustTailscale;
                values[nameof(FlowerServerOptions.TrustTailscaleRange)] = JsonValue.Create(trustTailscale);
            }
            // No restart entry: the gate in Program.cs reads this per request
            // through IOptionsMonitor, so it is shut - or opened - by the time
            // this response is written.
            if (update.AllowPublicAccess is { } allowPublic && allowPublic != before.AllowPublicAccess && Editable(nameof(FlowerServerOptions.AllowPublicAccess)))
            {
                after.AllowPublicAccess = allowPublic;
                values[nameof(FlowerServerOptions.AllowPublicAccess)] = JsonValue.Create(allowPublic);
            }
            if (update.AllowedCidrs is { } allowedCidrs && !Same(allowedCidrs, before.AllowedCidrs) && Editable(nameof(FlowerServerOptions.AllowedCidrs)))
            {
                after.AllowedCidrs = Normalize(allowedCidrs);
                values[nameof(FlowerServerOptions.AllowedCidrs)] = ToJsonArray(after.AllowedCidrs);
            }
            if (update.LibraryPaths is { } libraryPaths && !Same(libraryPaths, before.LibraryPaths) && Editable(nameof(FlowerServerOptions.LibraryPaths)))
            {
                after.LibraryPaths = Normalize(libraryPaths);
                values[nameof(FlowerServerOptions.LibraryPaths)] = ToJsonArray(after.LibraryPaths);
            }

            if (update.IntegrateWithITunes is { } integrate && integrate != before.IntegrateWithITunes && Editable(nameof(FlowerServerOptions.IntegrateWithITunes)))
            {
                after.IntegrateWithITunes = integrate;
                values[nameof(FlowerServerOptions.IntegrateWithITunes)] = JsonValue.Create(integrate);
            }
            if (update.SyncPlayCountFromITunes is { } syncPlayCount && syncPlayCount != before.SyncPlayCountFromITunes && Editable(nameof(FlowerServerOptions.SyncPlayCountFromITunes)))
            {
                after.SyncPlayCountFromITunes = syncPlayCount;
                values[nameof(FlowerServerOptions.SyncPlayCountFromITunes)] = JsonValue.Create(syncPlayCount);
            }
            if (update.SyncDateAddedFromITunes is { } syncDateAdded && syncDateAdded != before.SyncDateAddedFromITunes && Editable(nameof(FlowerServerOptions.SyncDateAddedFromITunes)))
            {
                after.SyncDateAddedFromITunes = syncDateAdded;
                values[nameof(FlowerServerOptions.SyncDateAddedFromITunes)] = JsonValue.Create(syncDateAdded);
            }

            // Applied to the engine below, at once: a feature turned on (its
            // switch and the master) starts the download, the last one off
            // stops the job and deletes the model and every analysis, and a
            // new clip setting rebuilds the index.
            if (update.AiFeaturesEnabled is { } aiFeatures && aiFeatures != before.AiFeaturesEnabled && Editable(nameof(FlowerServerOptions.AiFeaturesEnabled)))
            {
                after.AiFeaturesEnabled = aiFeatures;
                values[nameof(FlowerServerOptions.AiFeaturesEnabled)] = JsonValue.Create(aiFeatures);
            }
            if (update.VibeEnabled is { } vibeEnabled && vibeEnabled != before.VibeEnabled && Editable(nameof(FlowerServerOptions.VibeEnabled)))
            {
                after.VibeEnabled = vibeEnabled;
                values[nameof(FlowerServerOptions.VibeEnabled)] = JsonValue.Create(vibeEnabled);
            }
            if (update.EndlessPlayEnabled is { } endless && endless != before.EndlessPlayEnabled && Editable(nameof(FlowerServerOptions.EndlessPlayEnabled)))
            {
                after.EndlessPlayEnabled = endless;
                values[nameof(FlowerServerOptions.EndlessPlayEnabled)] = JsonValue.Create(endless);
            }
            if (update.VibeClipsPerSong is { } vibeClips && vibeClips != before.VibeClipsPerSong && Editable(nameof(FlowerServerOptions.VibeClipsPerSong)))
            {
                after.VibeClipsPerSong = vibeClips;
                values[nameof(FlowerServerOptions.VibeClipsPerSong)] = JsonValue.Create(vibeClips);
            }
            if (update.ImportFolderFormat is { } folderFormat && folderFormat != before.ImportFolderFormat && Editable(nameof(FlowerServerOptions.ImportFolderFormat)))
            {
                after.ImportFolderFormat = folderFormat;
                values[nameof(FlowerServerOptions.ImportFolderFormat)] = JsonValue.Create(folderFormat);
            }
            if (update.RenameImportsFromTags is { } rename && rename != before.RenameImportsFromTags && Editable(nameof(FlowerServerOptions.RenameImportsFromTags)))
            {
                after.RenameImportsFromTags = rename;
                values[nameof(FlowerServerOptions.RenameImportsFromTags)] = JsonValue.Create(rename);
            }
            if (update.ImportFileNameFormat is { } fileNameFormat && fileNameFormat != before.ImportFileNameFormat && Editable(nameof(FlowerServerOptions.ImportFileNameFormat)))
            {
                after.ImportFileNameFormat = fileNameFormat;
                values[nameof(FlowerServerOptions.ImportFileNameFormat)] = JsonValue.Create(fileNameFormat);
            }

            if (values.Count > 0)
            {
                await ServerSettingsWriter.WriteAsync(before.DataDirectory, values, context.RequestAborted);

                // Reloaded here rather than left to the file watcher: that watcher
                // is debounced, and the very next thing to happen is a rescan that
                // has to see these values - the folder that was just added, the
                // iTunes switch that was just turned on. Without this the scan
                // reads the previous configuration and appears to have ignored the
                // change, which is exactly what the page just promised it did.
                (configuration as IConfigurationRoot)?.Reload();
                if (removePicture)
                    icons.Remove();
                vibe.Apply(after);

                logger.LogInformation(
                    "{Fingerprint} updated server settings: {Keys}",
                    context.Items[AdminFingerprintKey], string.Join(", ", values.Keys));
                if (SongPathFormat.From(after) is var format && format != SongPathFormat.From(before))
                {
                    logger.LogInformation(
                        "{Fingerprint} changed where added songs are filed from {Before} to {After}",
                        context.Items[AdminFingerprintKey], SongPathFormat.From(before), format);
                }
            }

            // Turning an iTunes switch on has no visible effect until something
            // scans - and unlike a library folder, which the page follows with its
            // own rescan call, nothing else here would ever trigger one. Started
            // from this side rather than asked of the caller because the caller
            // cannot tell that these three settings need it: TryStart is a no-op
            // while a scan is already running, so the page's own rescan after a
            // folder change does not turn into two.
            if (after.IntegrateWithITunes &&
                (values.ContainsKey(nameof(FlowerServerOptions.IntegrateWithITunes)) ||
                 values.ContainsKey(nameof(FlowerServerOptions.SyncPlayCountFromITunes)) ||
                 values.ContainsKey(nameof(FlowerServerOptions.SyncDateAddedFromITunes))))
            {
                rescans.TryStart();
            }

            return Results.Json(
                await DescribeAsync(after, boundServer, publicAddress, publicReachability, advertiser, configuration, signingKey, icons, context.RequestAborted),
                jsonOptions);
        });

        // The picture this server shows as (ServerIcon), in place of an
        // emoji: the image is the body, sniffed rather than trusted for the
        // reason the cover-art write below gives. Clears the emoji, since a
        // server has one icon or the other.
        authenticated.MapPut(ServerIconRoute, async (
            HttpContext context, IOptionsMonitor<FlowerServerOptions> options, IConfiguration configuration,
            ServerIconStore icons) =>
        {
            var bytes = RequestGate.BodyOf(context);
            if (bytes.Length == 0)
                return Problems.BadRequest("An image body is required.");
            if (bytes.Length > ServerIcon.MaxImageBytes)
                return Problems.Of(StatusCodes.Status413PayloadTooLarge, ProblemCodes.TooLarge,
                    $"A server icon can be at most {ServerIcon.MaxImageBytes / 1024} KB.");
            if (LocalAlbumArtReader.MimeTypeForBytes(bytes) is not { } mimeType)
                return Problems.BadRequest("That body is not an image Flower can read.");

            await icons.SetAsync(bytes, mimeType, context.RequestAborted);
            if (options.CurrentValue.IconEmoji.Length > 0
                && !SettingsOverrides.Describe(configuration).ContainsKey(nameof(FlowerServerOptions.IconEmoji)))
            {
                await ServerSettingsWriter.WriteAsync(options.CurrentValue.DataDirectory,
                    new Dictionary<string, JsonNode?> { [nameof(FlowerServerOptions.IconEmoji)] = JsonValue.Create("") },
                    context.RequestAborted);
                (configuration as IConfigurationRoot)?.Reload();
            }

            logger.LogInformation("{Fingerprint} set the server's icon to a picture.", context.Items[AdminFingerprintKey]);
            return Results.NoContent();
        });

        authenticated.MapDelete(ServerIconRoute, (HttpContext context, ServerIconStore icons) =>
        {
            icons.Remove();
            logger.LogInformation("{Fingerprint} removed the server's icon picture.", context.Items[AdminFingerprintKey]);
            return Results.NoContent();
        });

        // Where Vibe Playlists stand, for the settings page to poll while it
        // shows them (docs/VIBE-PLAYLIST-PLAN.md, "The settings page").
        authenticated.MapGet("/vibe/status", (SemanticAudioService vibe) =>
            Results.Json(vibe.Report.Describe(), jsonOptions));

        // After an error, start again from where it stopped. Answers with the
        // status, so the page shows the retry taking without another poll.
        authenticated.MapPost("/vibe/retry", (HttpContext context, SemanticAudioService vibe) =>
        {
            vibe.Engine.Retry();
            logger.LogInformation("{Fingerprint} retried Vibe Playlists' analysis.", context.Items[AdminFingerprintKey]);
            return Results.Json(vibe.Report.Describe(), jsonOptions);
        });

        // The owner's pause on the listening, and lifting it: applied at once
        // like Retry rather than drafted for Save, and written to
        // flower-server.json so a paused server stays paused across a restart
        // (MusicLibrarySettings.SemanticAudioPaused). Answers with the status.
        // Refused when something above that file sets it, which the engine
        // would be told again on the next reload.
        async Task<IResult> SetPausedAsync(
            HttpContext context, IOptionsMonitor<FlowerServerOptions> options, IConfiguration configuration,
            SemanticAudioService vibe, bool paused)
        {
            if (SettingsOverrides.Describe(configuration).TryGetValue(nameof(FlowerServerOptions.SemanticAudioPaused), out var source))
                return Problems.Of(StatusCodes.Status409Conflict, ProblemCodes.Conflict, $"{source} sets whether the analysis is paused.");

            var before = options.CurrentValue;
            if (before.SemanticAudioPaused != paused)
            {
                await ServerSettingsWriter.WriteAsync(before.DataDirectory,
                    new Dictionary<string, JsonNode?> { [nameof(FlowerServerOptions.SemanticAudioPaused)] = JsonValue.Create(paused) },
                    context.RequestAborted);
                (configuration as IConfigurationRoot)?.Reload();
            }

            // Told directly too, for the same debounce the settings PUT
            // works around.
            vibe.Engine.SetPaused(paused);
            logger.LogInformation("{Fingerprint} {Action} the AI features' analysis.",
                context.Items[AdminFingerprintKey], paused ? "paused" : "resumed");
            return Results.Json(vibe.Report.Describe(), jsonOptions);
        }

        authenticated.MapPost("/vibe/pause",
            (HttpContext context, IOptionsMonitor<FlowerServerOptions> options, IConfiguration configuration, SemanticAudioService vibe) =>
                SetPausedAsync(context, options, configuration, vibe, paused: true));
        authenticated.MapPost("/vibe/resume",
            (HttpContext context, IOptionsMonitor<FlowerServerOptions> options, IConfiguration configuration, SemanticAudioService vibe) =>
                SetPausedAsync(context, options, configuration, vibe, paused: false));

        // This server's own version: what its channel offers, installing it,
        // and restarting. Only /update/check and /update/install reach GitHub,
        // so a page can poll /update.
        static IResult UpdateStatus(ServerUpdates updates, IConfiguration configuration, JsonSerializerOptions json) =>
            Results.Json(updates.Describe(
                SettingsOverrides.OverriddenBy(configuration, nameof(FlowerServerOptions.UpdateChannel))), json);

        authenticated.MapGet("/update", (ServerUpdates updates, IConfiguration configuration) =>
            UpdateStatus(updates, configuration, jsonOptions));

        authenticated.MapPost("/update/check", async (
            HttpContext context, ServerUpdates updates, IConfiguration configuration, bool? force) =>
        {
            await updates.CheckAsync(force == true, context.RequestAborted);
            return UpdateStatus(updates, configuration, jsonOptions);
        });

        // Applied at once, like a pause: it changes what is on offer, not
        // what is running.
        authenticated.MapPost("/update/channel", async (
            HttpContext context, ServerUpdates updates, IOptionsMonitor<FlowerServerOptions> options,
            IConfiguration configuration, string? channel) =>
        {
            if (!Enum.GetNames<UpdateChannel>().Contains(channel))
                return Problems.BadRequest($"The update channel is one of {string.Join(", ", Enum.GetNames<UpdateChannel>())}.");
            if (SettingsOverrides.OverriddenBy(configuration, nameof(FlowerServerOptions.UpdateChannel)) is { } overriddenBy)
                return Problems.Of(StatusCodes.Status409Conflict, ProblemCodes.Conflict, $"{overriddenBy} sets the update channel.");

            await ServerSettingsWriter.WriteAsync(options.CurrentValue.DataDirectory,
                new Dictionary<string, JsonNode?> { [nameof(FlowerServerOptions.UpdateChannel)] = JsonValue.Create(channel) },
                context.RequestAborted);
            (configuration as IConfigurationRoot)?.Reload();
            logger.LogInformation("{Fingerprint} set the update channel to {Channel}.", context.Items[AdminFingerprintKey], channel);

            await updates.CheckAsync(force: true, context.RequestAborted);
            return UpdateStatus(updates, configuration, jsonOptions);
        });

        // Answered as soon as it has started; GET /update follows it.
        authenticated.MapPost("/update/install", (HttpContext context, ServerUpdates updates, IConfiguration configuration) =>
        {
            if (!updates.TryStartInstall())
            {
                var status = updates.Describe(null);
                return Problems.Of(StatusCodes.Status409Conflict, ProblemCodes.Conflict,
                    status.CannotInstallReason ?? "An update is already being installed.");
            }

            logger.LogInformation("{Fingerprint} started a server update.", context.Items[AdminFingerprintKey]);
            return UpdateStatus(updates, configuration, jsonOptions);
        });

        authenticated.MapPost("/restart", (
            HttpContext context, ServerUpdates updates, ServerRestart restart, IConfiguration configuration) =>
        {
            if (!restart.CanRestart)
                return Problems.Of(StatusCodes.Status409Conflict, ProblemCodes.Conflict, "This server cannot restart itself.");
            if (updates.IsInstalling)
                return Problems.Of(StatusCodes.Status409Conflict, ProblemCodes.Conflict, "An update is being installed; the server restarts when it is done.");

            logger.LogInformation("{Fingerprint} restarted the server.", context.Items[AdminFingerprintKey]);
            restart.Request();
            return UpdateStatus(updates, configuration, jsonOptions);
        });

        authenticated.MapGet("/library", (LibraryRescanCoordinator rescans, LibraryWriteAccess writeAccess) =>
            Results.Json(DescribeLibrary(rescans, writeAccess), jsonOptions));

        // Answered as soon as the scan is *started*, not when it finishes - a
        // full scan of a NAS share outlasts any sensible request timeout. The
        // page polls GET /library above for the rest.
        authenticated.MapPost("/library/rescan", (LibraryRescanCoordinator rescans, LibraryWriteAccess writeAccess) =>
        {
            rescans.TryStart();
            return Results.Json(DescribeLibrary(rescans, writeAccess), jsonOptions);
        });

        // "Remove from Library" from an admin device - see LibraryRemoval, which
        // the device runs on its own copy of the same songs once this answers.
        //
        // An owner's act for the same reason the cover-art write below is one,
        // and more so: with DeleteFiles it deletes files from this machine's
        // disk. What bounds that is what can be named - a catalog id, resolved
        // against this library - so the only files a caller can reach are ones
        // this server already serves; no path ever arrives from the wire.
        authenticated.MapPost("/library/remove", async (HttpContext context, Library library) =>
        {
            LibraryRemovalRequestDto? request;
            try
            {
                request = await JsonSerializer.DeserializeAsync<LibraryRemovalRequestDto>(
                    context.Request.Body, jsonOptions, context.RequestAborted);
            }
            catch (JsonException)
            {
                request = null;
            }

            if (request?.TrackIds is not { Count: > 0 } ids)
                return Problems.BadRequest("Name at least one track to remove.");

            var tracks = ids
                .Select(library.Find)
                .OfType<Track>()
                .DistinctBy(t => t.Id)
                .ToList();
            var result = LibraryRemoval.Remove(library, tracks, request.DeleteFiles, logger);

            logger.LogInformation(
                "{Fingerprint} removed {Removed} of {Asked} track(s) from the library ({Trashed} file(s) to the trash, {Deleted} deleted, {NotDeleted} left where they were)",
                context.Items[AdminFingerprintKey], result.Removed, ids.Count, result.FilesTrashed, result.FilesDeleted, result.FilesNotDeleted.Count);

            return Results.Json(
                new LibraryRemovalResponseDto(result.Removed, result.FilesTrashed, result.FilesDeleted, result.FilesNotDeleted.Count), jsonOptions);
        });

        // A file from an owner's device, taken into this library - see
        // LibraryIngest, which is the whole of what happens and why the file
        // arrives in pieces. These two routes only translate: a body into a
        // call, and an outcome into a status the device can act on.
        //
        // The first names the file and learns where to start from; each PUT
        // after it carries the next piece, and the one that completes the file
        // answers with the song.
        //
        // Not while a scan is running. A device uploads what the catalog does
        // not list, and a server part-way through its first scan lists almost
        // nothing - of a folder that may well already hold every one of those
        // songs. Taking files then would fill the library with second copies
        // of music the scan was about to find. The device stops, and the
        // catalog token moving when the scan ends is what starts it again.
        authenticated.MapPost(UploadsRoute, async (HttpContext context, LibraryIngest ingest, LibraryRescanCoordinator rescans) =>
        {
            if (rescans.IsRunning)
                return ScanInProgress(jsonOptions);

            LibraryUploadRequestDto? request;
            try
            {
                request = await JsonSerializer.DeserializeAsync<LibraryUploadRequestDto>(
                    context.Request.Body, jsonOptions, context.RequestAborted);
            }
            catch (JsonException)
            {
                request = null;
            }

            if (request == null)
                return Problems.BadRequest("Name the file to upload.");

            var result = await ingest.BeginAsync(request, context.RequestAborted);
            LogUpload(logger, context, request.RelativePath, result);
            return ToResult(result, jsonOptions);
        });

        authenticated.MapPut(UploadsRoute + "/{uploadId}", async (
            string uploadId, long? offset, HttpContext context, LibraryIngest ingest, LibraryRescanCoordinator rescans) =>
        {
            if (rescans.IsRunning)
                return ScanInProgress(jsonOptions);

            // Optional in the signature and required here: a parameter the
            // framework requires is bound - and refused - before the endpoint
            // filter runs, so a stranger leaving it out was answered on its
            // merits before anyone had asked who it was.
            if (offset is not { } from)
                return Problems.BadRequest("Say where this piece starts, as offset.");

            // The gate refuses a body that does not state its length (411),
            // and an empty one is no piece of a file.
            if (context.Request.ContentLength is not > 0)
                return Problems.BadRequest("A piece of the file is required, with its length.");

            // Already in memory - the filter read it to check the signature -
            // and already bounded by MaxBodyBytes there.
            var result = await ingest.AppendAsync(
                uploadId, from, RequestGate.BodyOf(context), context.RequestAborted);
            LogUpload(logger, context, uploadId, result);
            return ToResult(result, jsonOptions);
        });

        // An owner's device moved or renamed one of its own files; this
        // server's copy follows - see LibraryIngest.MoveAsync. Kept from
        // running during a scan for the reason an upload is: the scan would
        // find one file missing and another new, and settle it differently.
        authenticated.MapPost(MoveRoute, async (HttpContext context, LibraryIngest ingest, LibraryRescanCoordinator rescans) =>
        {
            if (rescans.IsRunning)
                return ScanInProgress(jsonOptions);

            LibraryMoveRequestDto? request;
            try
            {
                request = await JsonSerializer.DeserializeAsync<LibraryMoveRequestDto>(
                    context.Request.Body, jsonOptions, context.RequestAborted);
            }
            catch (JsonException)
            {
                request = null;
            }

            if (request is not { TrackId.Length: > 0, RelativePath.Length: > 0 })
                return Problems.BadRequest("Name the song and where its file has moved to.");

            var result = await ingest.MoveAsync(request, context.RequestAborted);
            if (result.Outcome != IngestOutcome.Completed)
            {
                logger.LogInformation("Refused a move from {Fingerprint} ({TrackId}): {Outcome} - {Error}",
                    context.Items[AdminFingerprintKey], request.TrackId, result.Outcome, result.Error);
            }

            return ToResult(result, jsonOptions);
        });

        // Tags edited on an owner's device - in Track Info, on a desktop or a
        // phone, of a song it has a file for or one it only streams - written
        // into this server's files, and from here served to every device (see
        // TrackTags.ApplyEdits, and Track.TagEdits for how they then
        // travel). Not during a scan, which is busy reading the very tags
        // this writes and would publish whichever it happened to read.
        authenticated.MapPost(TagsRoute, async (HttpContext context, Library library, LibraryRescanCoordinator rescans) =>
        {
            if (rescans.IsRunning)
                return ScanInProgress(jsonOptions);

            LibraryTagEditsRequestDto? request;
            try
            {
                request = await JsonSerializer.DeserializeAsync<LibraryTagEditsRequestDto>(
                    context.Request.Body, jsonOptions, context.RequestAborted);
            }
            catch (JsonException)
            {
                request = null;
            }

            if (request?.Edits is not { Count: > 0 } edits || edits.Any(e => e?.Tags == null || string.IsNullOrEmpty(e.TrackId)))
                return Problems.BadRequest("Name at least one song and its tags.");

            var response = TrackTags.ApplyEdits(library, edits, logger);

            logger.LogInformation(
                "{Fingerprint} edited the tags of {Applied} of {Sent} song(s) ({NotWritten} could not be written)",
                context.Items[AdminFingerprintKey], response.Applied, edits.Count, response.NotWritten.Count);
            return Results.Json(response, jsonOptions);
        });

        // Artwork changed on an owner's device, for the songs it changed it on
        // (TrackArtwork.ApplyEdit). The picture is the body; which songs and
        // when are in the query, which the signature covers like the body.
        // DELETE is the same statement about no picture at all.
        authenticated.MapPut(ArtworkRoute, async (
            HttpContext context, Library library, LibraryRescanCoordinator rescans, string? ids, string? editedAt, string? to) =>
        {
            if (rescans.IsRunning)
                return ScanInProgress(jsonOptions);
            if (ParseArtworkEdit(ids, editedAt) is not { } edit)
                return Problems.BadRequest("Name the songs and when the artwork was changed.");

            var bytes = RequestGate.BodyOf(context);

            // Sniffed rather than trusted, as the album route below does and
            // for its reason: the type ends up inside the tag.
            if (LocalAlbumArtReader.MimeTypeForBytes(bytes) is not { } mimeType)
                return Problems.BadRequest("That body is not an image Flower can read.");

            var response = TrackArtwork.ApplyEdit(library, edit.Ids, edit.At, new LocalAlbumArt(bytes, mimeType), logger, PlacementOf(to));
            logger.LogInformation("{Fingerprint} changed the artwork of {Applied} of {Sent} song(s)",
                context.Items[AdminFingerprintKey], response.Applied, edit.Ids.Count);
            return Results.Json(response, jsonOptions);
        });

        authenticated.MapDelete(ArtworkRoute, (
            HttpContext context, Library library, LibraryRescanCoordinator rescans, string? ids, string? editedAt, string? to) =>
        {
            if (rescans.IsRunning)
                return ScanInProgress(jsonOptions);
            if (ParseArtworkEdit(ids, editedAt) is not { } edit)
                return Problems.BadRequest("Name the songs and when the artwork was removed.");

            var response = TrackArtwork.ApplyEdit(library, edit.Ids, edit.At, art: null, logger, PlacementOf(to));
            logger.LogInformation("{Fingerprint} removed the artwork of {Applied} of {Sent} song(s)",
                context.Items[AdminFingerprintKey], response.Applied, edit.Ids.Count);
            return Results.Json(response, jsonOptions);
        });

        // The other half of Remove from Library: the files removed and kept,
        // and the way back for them. Restore touches no file - it only takes
        // paths off the list the scans consult - so the paths it is handed need
        // no checking beyond that: one that is not on the list does nothing.
        authenticated.MapGet("/library/removed", (Library library) =>
            Results.Json(
                library.ExcludedPaths
                    .Select(e => new RemovedFileDto(e.Path, e.ExcludedAt, File.Exists(e.Path)))
                    .Concat(library.ReplacedFiles
                        .Select(f => new RemovedFileDto(f.Path, f.ReplacedAt, File.Exists(f.Path), f.Title, f.Quality)))
                    .ToList(),
                jsonOptions));

        authenticated.MapPost("/library/removed/restore", async (
            HttpContext context, Library library, LibraryIngest ingest, LibraryRescanCoordinator rescans) =>
        {
            RestoreRemovedFilesRequestDto? request;
            try
            {
                request = await JsonSerializer.DeserializeAsync<RestoreRemovedFilesRequestDto>(
                    context.Request.Body, jsonOptions, context.RequestAborted);
            }
            catch (JsonException)
            {
                request = null;
            }

            if (request?.Paths is not { Count: > 0 } paths)
                return Problems.BadRequest("Name at least one file to restore.");

            // A replaced file is swapped back in, which a scan must not be
            // reading the song's old one for; like every other file change here.
            var replaced = paths.Where(p => library.FindReplacedFile(p) != null).ToList();
            if (replaced.Count > 0 && rescans.IsRunning)
                return ScanInProgress(jsonOptions);

            var putBack = 0;
            string? error = null;
            foreach (var path in replaced)
            {
                var result = await ingest.RestoreReplacedAsync(path, context.RequestAborted);
                if (result.Succeeded)
                    putBack++;
                else
                    error = result.Error;
            }

            var restored = library.RestoreExcludedPaths(paths) + putBack;

            // A restored file is back in the library the moment a scan finds
            // it, and nothing else would scan until the next startup.
            if (restored > 0)
                rescans.TryStart();

            logger.LogInformation("{Fingerprint} restored {Restored} removed file(s) to the library",
                context.Items[AdminFingerprintKey], restored);
            return Results.Json(new RestoreRemovedFilesResponseDto(restored, error), jsonOptions);
        });

        // And the way out that frees the space: the files named are deleted
        // for good. A removal never does this by itself - not one made here
        // with the files kept, and not one that arrived from a device whose
        // own copy was deleted - so this is the one place the owner says
        // "those, permanently". Only paths on the list are touched (see
        // LibraryRemoval.DeleteRemovedFiles), so nothing arrives from the wire
        // that can reach a file an admin had not already removed.
        authenticated.MapPost("/library/removed/delete", async (
            HttpContext context, Library library, IOptionsMonitor<FlowerServerOptions> options) =>
        {
            DeleteRemovedFilesRequestDto? request;
            try
            {
                request = await JsonSerializer.DeserializeAsync<DeleteRemovedFilesRequestDto>(
                    context.Request.Body, jsonOptions, context.RequestAborted);
            }
            catch (JsonException)
            {
                request = null;
            }

            if (request?.Paths is not { Count: > 0 } paths)
                return Problems.BadRequest("Name at least one file to delete.");

            var (deleted, notDeleted) = LibraryRemoval.DeleteRemovedFiles(
                library, paths, options.CurrentValue.LibraryPaths, logger);

            logger.LogInformation("{Fingerprint} permanently deleted {Deleted} removed file(s) ({NotDeleted} could not be deleted)",
                context.Items[AdminFingerprintKey], deleted, notDeleted);
            return Results.Json(new DeleteRemovedFilesResponseDto(deleted, notDeleted), jsonOptions);
        });

        // Album art, written into the server's own files.
        //
        // This is the admin surface's one *content* write, and it is on the admin
        // surface because it is an owner's act, not a listener's: a whole-file
        // rewrite does not belong behind the credential a player browses with.
        // TrustedPeer.IsAdmin is the right gate for it.
        //
        // Addressed by the ids the cover-art read takes - album ids and song
        // ids - and it writes into exactly the files that read would
        // have consulted (MediaEndpoints.CoverArtCandidates). That symmetry
        // is the whole point: art is addressed per album on the way out (see
        // LibraryDtoMapper's CoverArt field), so writing it into one track of an
        // album would leave the album still serving whichever other file the
        // read path happened to reach first, and look to the caller like the
        // change had been silently dropped.
        //
        // One request for every album and song a change covers, so the image
        // travels once: ids lists them, album ids for albums picked whole and
        // song ids for the rest. ?to=folder applies to the album ids alone,
        // since a folder cover reaches every song beside it.
        authenticated.MapPut("/cover-art", async (HttpContext context, Library library, string? ids, string? to) =>
        {
            if (CoverArtIds(ids) is not { } parsed)
                return Problems.BadRequest("Name at least one album or song.");

            var contentType = context.Request.ContentType?.Split(';')[0].Trim();

            var bytes = RequestGate.BodyOf(context);
            if (bytes.Length == 0)
                return Problems.BadRequest("An image body is required.");

            // Sniffed rather than trusted, and the request is refused when the
            // two disagree with each other about nothing recognisable: the MIME
            // type ends up inside the tag, where every later reader believes it,
            // so an "image/jpeg" header over a zip file would poison the file
            // rather than fail here.
            var sniffed = LocalAlbumArtReader.MimeTypeForBytes(bytes);
            if (sniffed == null)
                return Problems.BadRequest("That body is not an image Flower can read.");

            var mimeType = sniffed;
            if (contentType != null && !string.Equals(contentType, sniffed, StringComparison.OrdinalIgnoreCase))
                logger.LogDebug("Cover art arrived as {Declared} but is really {Actual}; using the latter.",
                    contentType, sniffed);

            return await WriteCoverArtAsync(context, parsed, library, logger, jsonOptions, new LocalAlbumArt(bytes, mimeType), PlacementOf(to));
        });

        // Removing art is a write like any other, and it is deliberately not a
        // PUT with an empty body: "replace this with nothing" and "there is
        // nothing here to send" are too easy to confuse when a request is
        // truncated in flight.
        authenticated.MapDelete("/cover-art", async (HttpContext context, Library library, string? ids, string? to) =>
            CoverArtIds(ids) is not { } parsed
                ? Problems.BadRequest("Name at least one album or song.")
                : await WriteCoverArtAsync(context, parsed, library, logger, jsonOptions, art: null, PlacementOf(to)));

        // One paired device's rolling seven-day log, assembled from the
        // snapshots pushed at the end of its syncs (see SyncEndpoints'
        // /log/report and ClientLogStore). The whole
        // reason this exists: the owner of the server is the one who ends up
        // diagnosing a listener's phone, and the listener cannot be talked
        // through finding a log file.
        //
        // 404 rather than an empty list for a device that has not pushed yet -
        // "nothing has arrived from this device" and "this device logged
        // nothing" are different answers, and only the first one is worth
        // telling the reader to wait about.
        authenticated.MapGet("/devices/{fingerprint}/logs", (string fingerprint, int? limit, ClientLogStore logs) =>
        {
            if (logs.Get(fingerprint) is not { } snapshot)
                return Problems.NotFound();

            var take = Math.Clamp(limit ?? 500, 1, snapshot.Entries.Count == 0 ? 1 : snapshot.Entries.Count);
            var lines = snapshot.Entries
                .Skip(Math.Max(0, snapshot.Entries.Count - take))
                .Select(e => new AdminLogEntryDto(e.Timestamp, e.Level, e.SourceContext, e.Message, e.Exception))
                .ToList();
            return Results.Json(new AdminDeviceLogDto(snapshot.Fingerprint, snapshot.Alias, snapshot.ReceivedAt, lines), jsonOptions);
        });

        // This server's own log, from this host's in-memory buffer (Program.cs
        // builds it and its sink with AppLogging.Build), so a
        // headless box can be diagnosed from a browser instead of by SSHing in to
        // tail a file.
        // after is the caller's cursor: omit it (or pass BeforeFirstSequence) for
        // the whole buffer, hand back the LastSequence of the previous response
        // to get only what has been logged since.
        authenticated.MapGet("/logs", (int? limit, long? after, InMemoryLogStore logStore) =>
        {
            var slice = logStore.SnapshotAfter(after ?? InMemoryLogStore.BeforeFirstSequence);
            var take = Math.Max(1, limit ?? 500);
            var lines = slice.Entries
                .Skip(Math.Max(0, slice.Entries.Count - take))
                .Select(e => new AdminLogEntryDto(e.Timestamp, e.Level, e.SourceContext, e.Message, e.Exception))
                .ToList();
            return Results.Json(new AdminLogSliceDto(slice.LastSequence, lines), jsonOptions);
        });
    }

    // Applies one art write to every file behind an id, and reports how many it
    // landed on. A partial success is still a 200 with a smaller count rather
    // than an error: the files that took the new picture really do have it, and
    // telling the caller "failed" would invite it to retry a write that has
    // already half happened.
    // Null for a request that names no song or no moment.
    private static (List<string> Ids, DateTimeOffset At)? ParseArtworkEdit(string? ids, string? editedAt)
    {
        var parsed = (ids ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        if (parsed.Count == 0
            || !DateTimeOffset.TryParse(editedAt, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out var at))
        {
            return null;
        }

        return (parsed, at);
    }

    // ?to=folder puts the cover in the album's folder (ArtworkPlacement);
    // anything else, or nothing, in the songs' files.
    private static ArtworkPlacement PlacementOf(string? to) =>
        string.Equals(to, "folder", StringComparison.OrdinalIgnoreCase) ? ArtworkPlacement.Folder : ArtworkPlacement.Files;

    private static List<string>? CoverArtIds(string? ids) =>
        (ids ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList() is { Count: > 0 } parsed
            ? parsed
            : null;

    // Writes into every file the matching read would have consulted
    // (MediaEndpoints.CoverArtCandidates), and answers application/x-ndjson:
    // a CoverArtWriteDto line as each song is done, then one with Written.
    // Streamed because a whole album is a whole-file rewrite of every song,
    // and the device counts them under its spinner meanwhile.
    private static async Task<IResult> WriteCoverArtAsync(
        HttpContext context, List<string> ids, Library library, ILogger logger, JsonSerializerOptions jsonOptions,
        LocalAlbumArt? art, ArtworkPlacement placement)
    {
        var albums = ids.Where(id => id.StartsWith("al-", StringComparison.Ordinal))
            .SelectMany(id => MediaEndpoints.CoverArtCandidates(id, library))
            .Distinct()
            .ToList();
        var inAlbums = albums.ToHashSet();
        var songs = ids.Where(id => !id.StartsWith("al-", StringComparison.Ordinal))
            .SelectMany(id => MediaEndpoints.CoverArtCandidates(id, library))
            .Where(song => !inAlbums.Contains(song))
            .Distinct()
            .ToList();
        var picked = albums.Concat(songs).ToHashSet();
        if (picked.Count == 0)
            return Problems.NotFound("No track on this server has those ids.");

        var total = picked.Count;
        var response = context.Response;
        response.ContentType = "application/x-ndjson";
        response.Headers.CacheControl = "no-cache";

        // A device gone mid-write stops hearing about it; the files are still
        // written and dated.
        async Task LineAsync(CoverArtWriteDto line)
        {
            try
            {
                await response.Body.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(line, jsonOptions));
                await response.Body.WriteAsync("\n"u8.ToArray());
                await response.Body.FlushAsync();
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
            {
                logger.LogDebug(ex, "The device stopped listening to a cover change's progress.");
            }
        }

        // The writer runs off the request's thread and hands each song over;
        // the request writes the lines, since a response is written async.
        var progress = Channel.CreateUnbounded<int>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        var writing = Task.Run(() =>
        {
            try
            {
                var done = 0;
                void Done(Track song)
                {
                    if (picked.Contains(song))
                        progress.Writer.TryWrite(Math.Min(++done, total));
                }

                return AlbumArtWriter.Apply(library, albums, art, placement, logger, Done)
                    .Concat(AlbumArtWriter.Apply(library, songs, art, ArtworkPlacement.Files, logger, Done))
                    .ToList();
            }
            finally
            {
                progress.Writer.Complete();
            }
        });

        await LineAsync(new CoverArtWriteDto(0, total));
        await foreach (var done in progress.Reader.ReadAllAsync())
            await LineAsync(new CoverArtWriteDto(done, total));
        var results = await writing;

        var now = DateTimeOffset.UtcNow;
        var repainted = results
            .Where(r => r.Written)
            .Select(r => (r.Track, now, ArtworkDimensions.OfFile(r.Track.Path!)))
            .ToList();

        // Dated, so every device holding its own copy of one of these files
        // fetches the new picture into it (Track.ArtEditedAt).
        library.ApplySyncedArt(repainted);

        // Songs, not files: with ArtworkPlacement.Folder one cover file is every
        // song's, and AlbumArtWriter.Apply has already logged that write.
        var written = results.Count(r => r.Written && picked.Contains(r.Track));
        logger.LogInformation("Album art for {Ids} changed on {Written} of {Total} song(s).",
            string.Join(',', ids), written, total);
        var failed = results.Where(r => !r.Written && picked.Contains(r.Track)).Select(r => r.Track).Distinct().ToList();
        await LineAsync(new CoverArtWriteDto(total, total, written,
            [.. failed.Select(t => t.Id.ToKey())],
            [.. failed.Where(t => TagFileSave.IsDamaged(t.Path!)).Select(t => t.Id.ToKey())]));
        return Results.Empty;
    }

    // Each refusal as the status that says what to do about it: 400 and 409
    // are about this file and final, 503 is about this server and worth
    // stopping the whole batch for, 404 means begin again, and 422 means send
    // it again.
    private static IResult ToResult(IngestResult result, JsonSerializerOptions jsonOptions) => result.Outcome switch
    {
        IngestOutcome.Accepted or IngestOutcome.Completed when result.Moved != null => Results.Json(result.Moved, jsonOptions),
        IngestOutcome.Accepted or IngestOutcome.Completed => Results.Json(result.Status, jsonOptions),
        _ => Refused(result),
    };

    private static IResult Refused(IngestResult result)
    {
        var (status, code) = IngestResult.Refusal(result.Outcome);
        return Problems.Of(status, code, result.Error);
    }

    // Its own code rather than unavailable: this one passes by itself, and a
    // device waits for the library token to move rather than for an operator.
    private static IResult ScanInProgress(JsonSerializerOptions jsonOptions) =>
        Problems.Of(StatusCodes.Status503ServiceUnavailable, ProblemCodes.Scanning,
            "This server is scanning its library; uploads wait until it has finished.");

    // A song arriving is worth a line; a piece of one is not. Refusals are
    // logged whichever step they happen at, since a refusal is the end of
    // that file's upload.
    private static void LogUpload(ILogger logger, HttpContext context, string what, IngestResult result)
    {
        if (result.Outcome == IngestOutcome.Completed)
        {
            logger.LogInformation("{Fingerprint} uploaded {TrackId} to the library",
                context.Items[AdminFingerprintKey], result.Status?.TrackId);
        }
        else if (result.Outcome != IngestOutcome.Accepted)
        {
            logger.LogInformation("Refused an upload from {Fingerprint} ({What}): {Outcome} - {Error}",
                context.Items[AdminFingerprintKey], what, result.Outcome, result.Error);
        }
    }

    internal const string AdminFingerprintKey = "Flower.AdminFingerprint";

    // Matches the process-wide Kestrel ceiling (see Program.cs). Nothing here is
    // remotely near it - a settings body is a few hundred bytes - but a signed
    // route has to buffer whatever arrives before it can verify it, so it needs a
    // stated limit rather than an implicit one.
    private const long MaxBodyBytes = 20 * 1024 * 1024;

    private static List<string> Normalize(IReadOnlyList<string> values) =>
        values.Select(v => v.Trim()).Where(v => v.Length > 0).ToList();

    private static bool Same(IReadOnlyList<string> updated, IReadOnlyList<string> current) =>
        Normalize(updated).SequenceEqual(current, StringComparer.Ordinal);

    private static JsonArray ToJsonArray(IReadOnlyList<string> values)
    {
        var array = new JsonArray();
        foreach (var value in values)
            array.Add(JsonValue.Create(value));
        return array;
    }

    private static AdminLibraryStatusDto DescribeLibrary(LibraryRescanCoordinator rescans, LibraryWriteAccess writeAccess) =>
        rescans.Progress is { } progress
            ? new(rescans.IsRunning, rescans.TrackCount, rescans.LastCompletedAt, rescans.LastError, writeAccess.UnwritableFolders.ToList(),
                progress.Done, progress.Total)
            : new(rescans.IsRunning, rescans.TrackCount, rescans.LastCompletedAt, rescans.LastError, writeAccess.UnwritableFolders.ToList(),
                null, null);

    // The operator-editable half of FlowerServerOptions, as the shared wire
    // shape - DataDirectory, Version, Addresses and the public address ride
    // along read-only, and
    // WebUiPath deliberately does not appear at all: it is part of how the
    // server was deployed, not something the page served from it should move
    // out from under itself.
    //
    // The alias is reported resolved rather than as configured. Unset, it means
    // the machine name - that is what mDNS announces and what every client's
    // sidebar shows - and a settings page that answers "what is this server
    // called" with an empty box is wrong about a name that plainly exists.
    //
    // The reachability check runs first because it is what looks the public
    // address up, and the address list below includes the origin built from it
    // - so a page that has just opened the door shows the address it opened it
    // at, in both places, on the same response.
    private static async Task<ServerSettingsDto> DescribeAsync(
        FlowerServerOptions options, IServer boundServer, PublicAddressProbe publicAddress,
        PublicReachability publicReachability, MdnsAdvertiser advertiser, IConfiguration configuration,
        DeviceSigningKey signingKey, ServerIconStore icons, CancellationToken ct)
    {

        var reachability = await publicReachability.CheckAsync(options, ct);

        return new(MdnsAdvertiser.InstanceName(options),
            options.AdvertisedHost,
            options.AdvertiseOnLan,
            options.TrustTailscaleRange,
            options.AllowedCidrs.ToList(),
            options.LibraryPaths.ToList(),
            PathRules.For(options.LibraryPaths).ToDto(),
            options.IntegrateWithITunes,
            options.SyncPlayCountFromITunes,
            options.SyncDateAddedFromITunes,
            Flower.Importer.Importer.TryResolveAppleMusicFolder(),
            ITunesIntegration.DescribeSource(),
            options.DataDirectory,
            AppVersion.Display,
            options.AllowPublicAccess,
            DiscoveryEndpoints.ReachableOrigins(boundServer, options, publicReachability.OriginFor(options)),
            await publicAddress.GetAsync(ct),
            Fingerprint: signingKey.Fingerprint,
            Overridden: SettingsOverrides.Describe(configuration),
            AdvertisedAs: advertiser.ClaimedInsteadOf == MdnsAdvertiser.InstanceName(options) ? advertiser.Name : null,
            PublicOrigin: reachability?.Origin,
            PublicReachability: reachability?.Status.ToString(),
            IconEmoji: options.IconEmoji,
            IconToken: icons.Current?.Token,
            AiFeaturesEnabled: options.AiFeaturesEnabled,
            VibeEnabled: options.VibeEnabled,
            VibeClipsPerSong: options.VibeClipsPerSong,
            EndlessPlayEnabled: options.EndlessPlayEnabled,
            ImportFolderFormat: options.ImportFolderFormat,
            RenameImportsFromTags: options.RenameImportsFromTags,
            ImportFileNameFormat: options.ImportFileNameFormat);
    }

    // Every address this server is known by, the one the admin's own browser
    // reached it on first: on a box with a LAN address, a tailnet address and
    // a container-internal address, that is the one known to actually work
    // from somewhere. After it come the addresses /info reports to a paired
    // device - the public origin among them when public access is on - so a
    // link handed to somebody who is not on this network has something to dial
    // there too. That was the failure: the request's host alone is a LAN
    // address whenever the admin is at home, and the link did nothing anywhere
    // else. The client tries them all and keeps the one that answers as this
    // server (the fingerprint decides, not the address).
    //
    // AdvertisedHost replaces the request's host rather than joining it, for
    // the reverse-proxy case, where the request's host is the proxy's idea of
    // it; ReachableOrigins carries it. A loopback host is left out for the
    // same reason - nobody else can dial this machine's localhost.
    private static PairingInvite BuildInvite(
        HttpContext context, DeviceSigningKey signingKey, FlowerServerOptions options,
        IServer boundServer, PublicReachability publicReachability, string code)
    {
        var hosts = new List<string>();
        if (string.IsNullOrWhiteSpace(options.AdvertisedHost) && !IsLoopbackHost(context.Request.Host.Host))
            hosts.Add($"{context.Request.Scheme}://{context.Request.Host.Value}");

        foreach (var origin in DiscoveryEndpoints.ReachableOrigins(boundServer, options, publicReachability.OriginFor(options)))
        {
            if (!hosts.Contains(origin, StringComparer.OrdinalIgnoreCase))
                hosts.Add(origin);
        }

        // Nothing to say beyond the request's own host is still an invite: it
        // is the address the admin is looking at the server through.
        if (hosts.Count == 0)
            hosts.Add($"{context.Request.Scheme}://{context.Request.Host.Value ?? "localhost"}");

        return new PairingInvite(hosts, code, signingKey.Fingerprint);
    }

    private static bool IsLoopbackHost(string host) =>
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
        || (System.Net.IPAddress.TryParse(host.Trim('[', ']'), out var address) && System.Net.IPAddress.IsLoopback(address));
}
