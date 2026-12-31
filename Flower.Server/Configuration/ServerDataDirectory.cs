using System.Text.Json;
using System.Text.Json.Nodes;

using Flower.Persistence;

namespace Flower.Server.Configuration;

// Where this server keeps everything it owns at runtime: flower.db, the device
// key, the trusted/denied peer files, the logs, and the operator-editable
// settings file. Resolved once, before anything touches a store, and pushed
// back into configuration so that IOptions<FlowerServerOptions>.DataDirectory
// is always the same absolute path (see Program.cs).
//
// The default used to be "./data" - relative to the *current working
// directory*, which is a real trap: `dotnet run` from the repo put it in the
// project folder, a published binary put it wherever the operator's shell
// happened to be, and a systemd unit without a WorkingDirectory put it in /.
// Same install, three different libraries, none of them where anyone would
// look. It now defaults to the per-OS user data location, the same place the
// app itself keeps its data.
//
// Deliberately a subdirectory of it rather than the directory itself: on a
// developer machine the desktop app and this server run side by side, and
// sharing AppDataDirectory.Path would mean sharing device-key.json - both
// processes would then present the *same* device fingerprint, which is the one
// thing pairing cannot survive (a client would be pairing with itself). They
// share flower.db in that arrangement too, with two writers on one library.
public static class ServerDataDirectory
{
    // Operator-editable settings, layered over the appsettings.json shipped
    // next to the binary. See Program.cs for why config lives in two places.
    public const string SettingsFileName = "flower-server.json";

    public static string Resolve(string? configured) =>
        string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(AppDataDirectory.Path, "Server")
            : Path.GetFullPath(configured);

    // Written once, when the directory is first created, purely so an operator
    // who goes looking finds a file with the knobs in it rather than an empty
    // folder. Everything in it is underscore-prefixed except the section
    // itself: a real key here would silently outrank the same key in
    // appsettings.json, so a seeded "LibraryPaths": [] would blank out a path
    // the operator had configured there.
    public static void SeedSettingsFile(string dataDirectory)
    {
        var path = Path.Combine(dataDirectory, SettingsFileName);
        if (File.Exists(path))
            return;

        File.WriteAllText(path, """
        {
          "_": "Settings for this Flower server. Anything under 'Flower' here overrides the appsettings.json shipped next to the binary, and survives redeploying it; environment variables (Flower__Alias=...) and command-line switches still win over this file. DataDirectory is the one setting that cannot go here - it is what locates this file - so set that one via appsettings.json or Flower__DataDirectory.",
          "Flower": {
            "_LibraryPaths": ["Folders to scan for music, e.g. /music or /srv/media/library."],
            "_Alias": "The name this server shows up as in a Flower client's sidebar. Defaults to the machine name.",
            "_IconEmoji": "An emoji to show beside that name instead of the generic server icon. A picture can be set instead from the settings page.",
            "_AdvertisedHost": "The origin to give paired devices and pairing invites, scheme and port included (https://music.example.com:4534), when the address a device should dial isn't one this server can see for itself: a DNS name, a reverse proxy, a remapped port. Leave it empty with AllowPublicAccess on and the server looks up its own public IP instead, and follows it when it changes.",
            "_AdvertiseOnLan": "false to stop announcing this server over mDNS - for tailnet/reverse-proxy-only deployments.",
            "_TrustTailscaleRange": "false to take 100.64.0.0/10 - the Tailscale range, which is also carrier-grade NAT - off the built-in allow-list, on a server nobody reaches over a tailnet. On by default.",
            "_LibraryListingMinutes": "How often to list the library folders for songs added or removed behind the server's back, in minutes - 5 by default, 0 to turn it off. Changes on a local disk are noticed at once anyway; this is for a network share, which does not report what other machines do to it.",
            "_IntegrateWithITunes": "false to make this server ignore a local iTunes/Music.app library entirely. On by default: Music.app's own media folder is added to LibraryPaths on the first scan that finds it, and the two switches below then import play counts and Date Added from it.",
            "_SyncPlayCountFromITunes": "false to stop importing per-track play counts and last-played dates from Music.app on each rescan.",
            "_SyncDateAddedFromITunes": "false to stop importing per-track Date Added values from Music.app on each rescan.",
            "_ImportFolderFormat": "Where a song added from a paired device is filed below the music folder, built from its tags: {Album Artist}/{Album} by default. Text in [ ] is left out when a tag in it is empty. Paired devices file their own copies the same way. Songs already in the library stay where they are.",
            "_RenameImportsFromTags": "true to also name an added song's file from its tags, by ImportFileNameFormat. Off by default: it keeps its own name.",
            "_ImportFileNameFormat": "The file name for RenameImportsFromTags, without the extension: [{Disc}-][{Track} ]{Title} by default.",
            "_HttpsPort": "The port for this server's TLS listener, alongside the plain one - 4534 by default, 0 to turn it off. Needs no configuration: the certificate is minted from this server's own device key, which every paired Flower client already holds, so it validates without a certificate authority. A browser cannot do that and keeps using the plain port; set CertificatePath for it.",
            "_CertificatePath": "A real certificate to serve instead of the self-signed one, as a PEM file - from 'tailscale cert', Let's Encrypt, or a domain you own. Only a browser tab needs it; paired Flower clients validate the self-signed one against the device key they already hold. Must be set together with CertificateKeyPath.",
            "_CertificateKeyPath": "The private key for CertificatePath, as a PEM file.",
            "_AllowPublicAccess": "true only if this server is deliberately reachable from the internet, through a tunnel or a mapped port - it turns the LAN allow-list off entirely, leaving each paired device's signature as the only thing gating access. Set TrustedProxies alongside it whenever a proxy is what makes the server reachable. Applies immediately and is warned about at every start; it is also the settings page's 'Allow connections from the internet'.",
            "_StandingInviteCode": "For a public demo server only: a pairing code that never expires and that any number of devices can use, as listeners. At least 20 letters and digits. Empty by default. Read once at startup.",
            "_SendCrashReports": "false to stop this server sending its crashes to Flower's developer. On by default. A report carries the exception's type and the methods on its stack - no names of people, songs, folders or servers, no addresses - and only release versions send. docs/PRIVACY.md has the whole list. Read at startup.",
            "_UpdateChannel": "Which builds the settings page offers to update this server with: Stable (the default), Beta, or Dev for the latest code that passes its tests. The settings page sets it.",
            "_InAppUpdates": "false to not let an administrator update this server from the app. An update installed that way is then not run either.",
            "_AllowedCidrs": ["Extra networks allowed to reach this server, e.g. 10.8.0.0/24. Private, loopback and Tailscale addresses are already allowed."],
            "_TrustedProxies": ["Networks whose X-Forwarded-For this server believes, e.g. 127.0.0.1/32. Empty by default, so no forwarded header is trusted from anyone. Set it to the proxy in front of this server (127.0.0.1/32 for 'tailscale serve'), or every client behind that proxy is seen as one address and shares one rate-limit bucket. Read once at startup."],
            "_VibeEnabled": "true to offer Vibe Playlists - playlists made from a description - on every device paired to this server. Off by default: this or EndlessPlayEnabled downloads a 330 MB model and listens to every song, hours of CPU. Turning both off deletes the model and everything it worked out.",
            "_EndlessPlayEnabled": "true to offer Endless Play - a queue that runs out carried on with songs like the last few played. Off by default; each device still chooses for itself.",
            "_VibeClipsPerSong": "How many 10-second clips of each song semantic audio listens to, spread over it - 6 by default, 0 for the whole song.",
            "_SemanticAudioPaused": "true to pause semantic audio's listening, kept across restarts. The settings page's Pause button sets it.",
            "_WebUiPath": "Override for where the browser UI lives. Empty looks next to the binary (where the build puts it), then here. Set, it is the only place looked at."
          }
        }

        """);
    }

    // AiFeaturesEnabled was a switch over both semantic audio features; now
    // each has only its own. A saved off carries over as both being off, and a
    // saved on keeps what the features' own switches said, Vibe Playlists
    // having been on unless turned off.
    public static void CarryOverAiFeaturesSwitch(string dataDirectory)
    {
        var path = Path.Combine(dataDirectory, SettingsFileName);
        if (!File.Exists(path))
            return;

        JsonObject? root;
        try
        {
            root = JsonNode.Parse(File.ReadAllText(path),
                documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject;
        }
        catch (JsonException)
        {
            // The configuration system reads the same file next, and says so.
            return;
        }

        if (root?[FlowerServerOptions.SectionName] is not JsonObject section
            || section[RetiredAiFeaturesSwitch] is not JsonValue retired
            || !retired.TryGetValue(out bool on))
        {
            return;
        }

        section.Remove(RetiredAiFeaturesSwitch);
        if (!on)
        {
            section[nameof(FlowerServerOptions.VibeEnabled)] = false;
            section[nameof(FlowerServerOptions.EndlessPlayEnabled)] = false;
        }
        else if (section[nameof(FlowerServerOptions.VibeEnabled)] is null)
        {
            section[nameof(FlowerServerOptions.VibeEnabled)] = true;
        }

        var temporary = path + ".tmp";
        File.WriteAllText(temporary, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temporary, path, overwrite: true);
    }

    public const string RetiredAiFeaturesSwitch = "AiFeaturesEnabled";
}
