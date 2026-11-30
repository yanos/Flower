# Bandcamp and Streaming Services Plan

> Development plan. Nothing here is built. For current usage and setup, see the
> [user guides](README.md).

Goal: get music the owner bought on Bandcamp into Flower with as little handling
as possible, and record which streaming services could be played from Flower at
all.

Service terms and APIs below were read in November 2026 unless marked otherwise.

## Recommendation

Import Bandcamp purchases as files. Do not stream from any service.

A purchase is a DRM-free file, lossless if asked for. Once in a library folder it
is an ordinary song: synced, shared with listeners, downloaded, edited and analysed
by code that already exists. A stream has none of that, and every service either
encrypts it, reserves it for its own player, or forbids the way we would fetch it.

| Phase | What | Blocked by |
|---|---|---|
| 1 | Drop a Bandcamp zip on the desktop window | nothing |
| 2 | Open a zip in Flower on a phone | 1 |
| 3 | Fetch new purchases from a Bandcamp collection | the decision under "Phase 3" |

Phases 1 and 2 contact nobody: the owner downloads from Bandcamp in a browser.
Bandcamp's help describes that route itself, downloading the zip to
[play in another app](https://get.bandcamp.help/en/articles/15263356-can-i-download-files-directly-to-my-device-and-listen-to-my-collection-with-another-app).
They are worth building even if phase 3 never is.

## What is already there

- **`LibraryDrop`** copies dropped songs and folders into the library under
  `<album artist>/<album>/`, compares bytes to recognise a song dropped before, and
  restores one that had been removed.
- **`MainViewModel.AddDroppedSongsAsync`** picks the destination: the first library
  folder, or Flower's own folder on a paired device.
- **Ingest** (`LibraryMirrorService`, `LibraryIngest`) uploads a new song from an
  admin device. A listener's stay on that listener's device.
- **`ISecureStore`** is the seam for a credential. Only iOS implements it.

What is missing: a zip is not importable, so `MainView.DroppedPaths` filters it out
and the drop is refused. Nothing in the client unpacks archives. There is no import
action on either phone beyond the file sharing described in
[Managing songs](MANAGING-SONGS.md#on-a-phone).

## Phase 1: zips on the desktop

Bandcamp serves an album as a zip and a single track as a bare file. The bare file
already works.

1. `DroppedPaths` accepts `.zip`. Whether it holds songs is found out by the drop,
   as it is for a folder.
2. A new class unpacks the importable entries into a fresh temporary folder, and
   `LibraryDrop` takes that folder in as if it had been dropped. The zip stays where
   it was. The temporary folder is deleted whether the drop succeeds or not.
3. A zip is untrusted input:
   - An entry's path is never used, only its file name made safe, with a number
     added when two match.
   - Entries that are not songs, sit under a hidden folder or `__MACOSX`, or are
     encrypted are skipped. A zip inside a zip is not opened.
   - A song larger than `LibraryIngest.MaxFileBytes` is refused, counted while
     unpacking rather than read from the zip's header. The whole zip is held to the
     free space on the temporary volume.
4. A damaged zip is reported in the drop's outcome, and adds nothing.

`cover.jpg` is not carried over: `LibraryDrop` copies songs only, as it does today
for a folder. Check whether Bandcamp embeds the cover in every format, and its tags
in WAV and AIFF, before deciding whether that matters.

**Tests** (`Flower.Tests/MusicLibrary/Import`): a nested album, an entry named
`../../x.flac`, duplicate names, no songs, a truncated zip, an entry whose size
exceeds what its header says, the same zip dropped twice adding nothing, and the
temporary folder gone after success and failure.

**Docs:** [Managing songs](MANAGING-SONGS.md#on-a-computer).

## Phase 2: zips on a phone

A phone has no window to drop on. Register Flower to receive a zip or a song:
a document type on iOS, a `VIEW`/`SEND` intent filter on Android. The received file
goes through phase 1's unpacking and the same `AddDroppedSongsAsync` path.

Two things to check first. `AddDroppedSongsAsync` needs a destination, and Android's
library is the phone's own media collection rather than a Flower folder. And iOS
hands over a security-scoped file that must be copied before its access ends.

A browser tab is excluded: its library is the server's and it cannot upload files.

## Phase 3: fetching from a collection

**Decide first: is it acceptable at all?** Bandcamp's
[Acceptable Use policy](https://get.bandcamp.help/hc/en-us/articles/23005947027991-Bandcamp-s-Acceptable-Use-and-Moderation-policy)
(10 June 2026) forbids collecting anything from the site "through the use of scripts,
robots, bots, spiders, scrapers, crawlers, or other automated means". Its
[terms](https://bandcamp.com/terms_of_use) let a buyer download a purchase again and
encourage keeping copies, for personal, non-commercial use, but do not exempt doing
it by script. The [official API](https://bandcamp.com/developer) is for labels and
merchandise partners, and documents no fan collection. The likely cost is the
owner's Bandcamp account, so it must at least be off by default and say so. Asking
Bandcamp for permission costs nothing and should come before any code.

**How it would work.** Existing tools
([bandcampsync](https://github.com/meeb/bandcampsync),
[bandcamp-downloader](https://github.com/easlice/bandcamp-downloader)) use the
browser's session cookie, list the collection page by page, follow each purchase's
download link and unpack the zip. They rely on undocumented pages that can change,
and neither logs in by password: bandcampsync says the login form has a CAPTCHA.
Whether either works today has not been tested.

**It runs on the owner's computer, not the server.**

- The session cookie is full access to a Bandcamp account. It never reaches the
  server, its backups or another admin.
- The files reach the server through ingest, with no new route or server setting.
- An unpaired desktop needs the same code and nothing else.
- The cost: it runs only while that computer is on, which suits something run by
  hand after buying an album. A headless NAS owner keeps using a browser.

This departs from [Online metadata](ONLINE-METADATA-PLAN.md)'s rule that the host
owning the library makes the call. That rule protects listeners' privacy and shares
one lookup among many devices; this is one person's account.

**Who can use it.** Anyone, on their own device, with their own account. An admin
device's imports go to the server and everyone paired hears them. A listener's stay
theirs. Nobody signs in to the owner's account, and no purchase list is shared.

**Spike before building,** against the owner's real account:

1. Sign in. A web view per desktop OS, or pasting a cookie? No head embeds a web
   view today. If pasting a cookie is the only way, it is an owner-only feature.
2. List a collection of several pages, and find out what a preorder, a subscription
   item, merchandise without music and a gift look like.
3. Download one album in FLAC and see how long the link and the session last.

**Rules if it is built.** Started by hand only, one download at a time, with a pause
between. Remember the sale item ids already imported, so a song the user removed is
not fetched again. Keep the cookie in `ISecureStore`, with desktop implementations
(Keychain, DPAPI, libsecret) or else in memory for the session, never in
`settings.json`. Scrub it from logs and crash reports. Add it to
[Privacy](PRIVACY.md). A change in Bandcamp's pages must fail as one clear message.

## Streaming, and why not

| Service | Full tracks in Flower's decoder? | What stops it |
|---|---|---|
| **Bandcamp** | Technically, lossy MP3 | No permission or API (below), for worse audio than the purchase |
| **SoundCloud** | Yes, AAC over HLS, through the API | Terms (below) |
| **Qobuz** | Needs issued credentials | Asking for them |
| **Tidal** | No | Its Player SDK is the only permitted player |
| **Deezer** | No | API gives 30-second extracts |
| **Spotify** | No | DRM, and its developer policy |
| **Apple Music** | No | FairPlay; MusicKit plays it |

- **Bandcamp, from the owner's own account.** Nothing read permits an app like Flower
  to do it, and nothing names it as forbidden. The part of the terms read in full (about
  two thirds; the rest only as a summary) does not mention third-party apps. The policy
  quoted under phase 3 forbids scraping, has no exception for one's own account, and
  calls a breach material. Streaming means scraping, since there is no API, so it most
  likely falls under that ban.
  - *With Bandcamp's agreement:* its own apps, and
    [Sonos](https://bandcamp.com/sonos_splash), which signs in to a fan account and plays
    the collection. No open partner programme was found, so Flower would have to ask.
  - *Without it:* [Music Assistant](https://www.music-assistant.io/music-providers/bandcamp/)
    imports owned albums with the `identity` cookie and plays 128 kbps MP3.
    [Mopidy-Bandcamp](https://pypi.org/project/Mopidy-Bandcamp/) (last released in 2021)
    uses the same cookie and tries for MP3 V0 on purchases. The
    [Volumio plugin](https://github.com/patrickkfkan/volumio-bandcamp) says it scrapes the
    site, and was being repaired for "Bandcamp changes" in June 2026.
  - No report of Bandcamp acting against one of these was found. That is tolerance at
    best, and the best quality any of them claims is MP3 V0.
- **SoundCloud.** The [API](https://developers.soundcloud.com/docs/api/guide) streams
  public tracks, and MP3 is being
  [replaced by AAC HLS](https://developers.soundcloud.com/blog/api-streaming-urls).
  Its [terms](https://developers.soundcloud.com/docs/api/terms-of-use) forbid saving
  files, allow only session caching, and forbid aggregating several uploaders into an
  on-demand service without a licence, so downloads and library entries are out.
  `SeekableHttpStream` reads one file by range, so HLS would be new work.
- **Qobuz.** The published
  [terms](https://static.qobuz.com/apps/api/QobuzAPI-TermsofUse.pdf) date from 2011.
  They allow applications for Qobuz's own users, on credentials Qobuz issues which
  may not be shared with a third party. An open-source app could not ship them, so
  each owner would have to ask. Current practice is unconfirmed. Lossless and the
  best fit of the paid services, if Qobuz says yes. Qobuz also sells DRM-free
  downloads, which phase 1 serves already if they arrive as a zip.
- **Tidal.** Full playback needs a user login that the
  [SDK](https://github.com/tidal-music/tidal-sdk-android/blob/main/player/README.md)
  does not support publicly, and developers
  [report](https://github.com/orgs/tidal-music/discussions/179) no way to get an app
  reviewed (as of October 2026). Its SDKs are for web, iOS and Android. The terms
  page could not be read.
- **Deezer.** Its [guidelines](https://developers.deezer.com/guidelines) forbid
  exposing full-track URLs and storing audio. The developer FAQ could not be read.
- **Spotify.** Its [policy](https://developer.spotify.com/policy) says not to make a
  product "integrated with streams or content from another service". New apps are
  [limited](https://developer.spotify.com/blog/2026-02-06-update-on-developer-access-and-platform-security)
  to five authorised users and a Premium developer, and
  [more](https://developer.spotify.com/documentation/web-api/concepts/quota-modes)
  needs an organisation with 250,000 monthly users. That rules out the Connect remote
  control this plan once proposed. `librespot` reimplements the client against the
  terms.
- **Apple Music.** [MusicKit](https://developer.apple.com/musickit) has Apple, Android
  and web players, but no desktop one for Windows or Linux, and gives the app no
  audio: no EQ, no gapless with our own songs, a second clock. It would need a second
  `IAudioManager` and a router between them. The Apple membership it needs exists.

**Revisit** if a service offers lossless or plain-URL playback to small open-source
apps, or if Qobuz agrees. A service with a decodable URL would fit the existing path:
`SeekableHttpStream` already feeds FFmpeg from HTTP, and the URL would be resolved at
play time and never stored in `flower.db`. A service with its own player would need
the second `IAudioManager`, which is the expensive half and not worth building for a
handful of listeners.

## Decided

- **Find Online does not search Bandcamp** (November 2026). It posted to the site's
  own search endpoint, which the same ban covers. The source was removed.

## Open questions

1. Phase 3: yes or no, and does Bandcamp answer a request for permission? Ask about
   streaming in the same message.
2. Phase 2: where does Android put an imported song?
