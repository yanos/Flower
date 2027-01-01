# Privacy

Flower doesn't require an account or a hosted music service. Your music stays on your devices and, if you run one, your Flower server.

Some features connect to external services. Release builds also send crash reports and sampled performance timings to the developer by default; you can disable reporting. The connections are listed below.

## External connections

| Feature | Connects to | When |
|---|---|---|
| Crash and performance reporting | Developer's Sentry account | On by default in release builds; can be disabled |
| Device diagnostics | Your own Flower server | On by default when paired; can be disabled |
| Song playing now | Your own Flower server | On by default when paired; can be disabled |
| Artist photos | Deezer | Automatically, when looking up artist images |
| Online artwork search | Apple iTunes Search, MusicBrainz / Cover Art Archive, Deezer | Only when you select **Find online** |
| Pasted artwork link | The site the link names | Only when you select **Paste** with an image's web link copied |
| Update checks | GitHub | On by default on desktop; can be disabled |
| Server update checks | GitHub | About once an hour while an administrator's app is connected, and when an administrator checks for or installs an update |
| AI model download | GitHub | Only if Vibe Playlist or Endless Play is turned on for the server |
| Public IP lookup | Cloudflare, or ipify if that fails | When public access is on, or an administrator opens Settings or the server's page |


## Crash reports and performance timings

Flower sends diagnostic reports to the developer's [Sentry](https://sentry.io) account. Reports may cover handled errors as well as crashes. **The browser player doesn't send these reports.**

### Turn reporting off

To stop sending crash reports and sampled performance timings:

- **Desktop:** **Settings → Privacy → Send crash reports**.
- **Phone:** **Settings → Privacy → Send anonymous crash reports**.
- **Server:** set `"SendCrashReports": false` inside the `Flower` object in
  `flower-server.json`, then restart the server.

The app switch takes effect immediately. On first launch of a release, a
notice explains that reporting is on and offers a **Turn Off** button.

### What is included

| Data | Details |
|---|---|
| Error | Exception type, cleaned message, method names, source file names and line numbers |
| Build | Flower version, app or server, and loaded library names and versions |
| System | Operating system and version, .NET runtime, processor architecture and time zone |
| Frequency | How often the same problem occurred on this installation |
| Install ID | A random number used to count affected installations |
| Performance | Startup timing for about 1 in 100 launches; server request timing for about 1 in 100 requests, by route without query strings |
| Native crash | Fault type, faulting address, and library / function names or offsets |

The random install ID does not include device or account identifiers. Turning
reporting off deletes it; turning reporting back on creates a new ID.
Repeated errors are reported at most once an hour per installation, with a
count of repeats included in the next report.

### What is removed

Before sending, Flower removes or replaces:

- **File paths, quoted names and web addresses.** Paths become `<path>` with
  the extension retained; quoted text becomes `'…'`; addresses become `<url>`.
- **Personal and device details:** account, user and email names; device,
  computer and server names; permanent device identifiers; device boot time.
- **Server request contents:** query strings, headers, cookies and bodies.

Flower doesn't attach logs, your library, playlists, settings, listening
history or paired-device details. Sentry is configured not to store IP
addresses or derive location from them, and applies additional scrubbing
on arrival.

For example, a message about `/Music/Artist/Song.flac` contains
`<path>.flac` after cleaning.

### Which builds send reports

Only release versions in Release builds send reports. Debug builds, tests,
betas and untagged source builds don't report. A later release also skips a
saved crash identified as coming from a pre-release.

If a crash ended too abruptly to record its version, a later release may send
it marked as an unknown version, together with the version that found it.

<details>
<summary>Native crash collection by platform</summary>

| Platform | Source and timing |
|---|---|
| macOS | Selected fields from the OS crash report; excludes the Mac model, crash-reporter ID and app folder |
| Windows | The OS crash event, with paths removed |
| Linux | .NET's crash report, with paths removed |
| iOS | Apple's MetricKit diagnostics, sometimes delivered up to a day later; fault and library names with stack offsets |
| Android | Sentry's Android SDK, under the same removal rules |

On desktop, a helper can send the report shortly after a crash. If the network
is unavailable, it can be sent at the next launch.

</details>

## Diagnostic logs sent to your server

A paired device sends logs to its Flower server when **Share logs with the server** (phone:
**Send diagnostic logs to server**) is on. The owner can use them to diagnose connection and playback
problems. These logs do **not** go to Flower's developer or accompany crash reports.

Logs can include song and file names, full paths, errors and network addresses.
At startup and when networks change, they record IP addresses and routers, so
the owner can see which networks the device used and when.
Flower replaces stream-ticket values in logged URLs with `<redacted>`,
including URLs in exceptions. A reverse proxy's access logs are configured
separately.

Turn the switch off in Settings, Privacy to stop future uploads. The server retains
uploaded logs for up to seven days, capped at 128 MB per device.

## The song playing, sent to your server

A paired device tells its server the title and artist of a song when it starts,
pauses or stops, and once a minute while it plays. The server's administrators
see it beside the device in the server's device list. Listeners don't.

The server keeps only the latest report, in memory. It drops one that is not
repeated for three minutes, or 30 minutes for a paused song. Play counts are
separate and don't depend on this.

Turn off **Share what is playing** in Settings (on a computer, **Privacy**) to
stop it. The browser player doesn't report.

## Reporting an issue on GitHub

**Report an Issue** opens a draft in your browser. It includes the Flower
version and operating system; after a crash it also includes the error and
stack, with your home directory replaced by `~`.

**Nothing is posted until you submit it.** Review the draft first:
GitHub issues are public. A log file isn't attached automatically. If you add
one, review it for song names, folders and network addresses.

## Artwork, updates and other connections

### Artist pictures and cover searches

For artist pictures, Flower sends the artist's name to Deezer. If the name is
ambiguous, it can also send a few song titles to find the right artist. The
server makes requests for its songs; a device makes requests for local songs.
There is currently no setting to disable artist lookups.

**Find online** sends the album and artist, title and artist, or your edited
search words to Apple's iTunes Search, MusicBrainz / Cover Art Archive and
Deezer. Apple and Deezer are also sent the album name on its own.
Apple also receives your device's country, to search that country's store.
This happens only when you start an artwork search.

**Paste** with a web link copied downloads the image from that site, which sees
your IP address.

### Updates

Desktop release installations check GitHub's release list once a day, or
once an hour on the Dev channel.
**Settings → General → Check automatically** disables automatic
checks. **Channel** changes which build is offered, not the
information sent.

A server checks when an administrator's app asks it to: when the app connects,
about once an hour while it stays open, and when an administrator presses
**Check now** or changes the update channel. It downloads an update only when
one presses **Install**.

### Vibe Playlists and Endless Play

Turning on either feature on the server downloads the model from GitHub. Music analysis
and playlist prompts are processed on your Flower server; songs and prompts
aren't sent to a third-party AI provider. Paired devices send prompts to that server and
don't download the model themselves. Turning both off
deletes the model and stored analysis.

### Public address lookup

When **Allow connections from the internet** is on, or an administrator opens
Settings or the server's page, the server asks Cloudflare, or ipify if that
fails, for its public IP address, at most every 15 minutes.
Flower uses the result to show and advertise its public address.
