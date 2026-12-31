# Apple TV Plan

> Development plan. Nothing here is built. For current usage and setup, see the
> [user guides](README.md).

Goal: browse a paired server's library and play it from an Apple TV, with the Siri
Remote alone and no phone involved after pairing.

Out of scope: songs stored on the Apple TV (tvOS keeps no files for an app), editing
tags or the library, server administration, Vibe Playlist creation, and video.

An iPhone can already play to an Apple TV over AirPlay. The app adds playing without
a phone, and a screen to browse on.

## Recommendation

Build it with Avalonia, as a new head and a new set of TV views over the existing view
models. Avalonia 12.1.5 ships a tvOS build that turns the remote into keys, and most of
the TV interface can be written and tested on a Mac. A TV interface in Avalonia would
also be most of an Android TV app.

The doubt is how the remote feels: Avalonia moves focus once per swipe, where tvOS
glides. Settle that first, on a real Apple TV. If it cannot be made good, keep the head
and the view models and draw the screens with UIKit from C# instead, which gets Apple's
own focus engine at the cost of sharing nothing with Android TV.

| Phase | What | Blocked by |
|---|---|---|
| 0 | Spike: boot, remote, sound | an Apple TV |
| 1 | Native libraries for tvOS | 0 |
| 2 | TV interface, run on the desktop | 0 (which toolkit) |
| 3 | `Flower.tvOS`: the head, storage, playback | 1 |
| 4 | Pairing with a remote | 2, 3 |
| 5 | Search, distribution | 4 |
| 6 | Top Shelf, Siri, several users | 5 |

## What is already there

| Piece | State on tvOS |
|---|---|
| .NET | `tvos` workload 27.0.10722 matches the pinned `ios` one and Xcode 27.0. Not installed. NativeAOT runtime packs are published for `tvos-arm64` |
| Avalonia.iOS 12.1.5 | Has `net10.0-tvos26.0`, minimum tvOS 13, Metal |
| SkiaSharp 3.119.4 | Device and Simulator |
| HarfBuzzSharp 8.3.1.3 | Device only. 8.3.1.5 adds the Simulator |
| SQLite 2.1.13 | The static library holds arm64 for the device and x86_64. Nothing found for an arm64 Simulator |
| miniaudio, `flowerbridge` | Compile and link for device and Simulator from today's sources, with no warnings. Not run |
| FFAudio.NET | No tvOS build |
| Streaming | A track with no file already streams from the paired server, which is all a TV does |
| Pairing | `PairingBackup` and the device key already live in the Keychain, and come back when `settings.json` is gone |

`KeychainSecureStore`, `AppleAudioSession`, `AppleNowPlaying`, `AppleNetworkChange`,
`BonjourMdnsBackend` and `AppleRoutePicker` should link from `Flower.iOS`, as
`Flower.MacOS` already does with `AppleNowPlaying`; none has been compiled for tvOS. The long-form audio policy and
`AVRoutePickerView` exist on tvOS, and tvOS asks no local network permission.

## What stands in the way

Found by reading Flower's and Avalonia's source and the packages. Only the two native
builds above were run.

1. **The remote moves one step at a time.** `InputHandler` raises one arrow key per
   swipe, and a held press does not repeat. Crossing 400 albums would take 400 swipes
   or presses.
2. **Back arrives as the Apps key.** Avalonia maps Menu/Back to `Key.Apps`, which also
   opens context menus. It must be taken before that, and left alone on the first
   screen, where tvOS expects it to leave the app.
3. **Play/Pause may arrive twice**: as `Key.MediaPlayPause`, and as a remote command
   through `AppleNowPlaying`. Two toggles cancel out.
4. **Nothing in Flower is laid out for focus.** The phone views expect touch, the
   desktop ones a mouse. No view sets `XYFocus`.
5. **Storage can be emptied.** tvOS promises an app 500 KB, plus the Keychain. Files go
   in Caches, which may be deleted whenever the app is not running. `AppDataDirectory`
   would pick a folder that is not Caches.
6. **`OperatingSystem.IsIOS()` is false on tvOS.** 16 checks in 11 files. The ones
   that matter: finding the native libraries and leaving the audio session alone
   (`MiniaudioSink`), the data and music folders, the device's default name, and the
   empty-library text.
7. **Typing is slow.** An invite link is far too long for an on-screen keyboard, and a
   short code works only on the server's own network, which a friend's TV is not on.
   Avalonia's text input on tvOS is also untested.
8. **An App Store reviewer has no server.** Invites work once and expire in ten
   minutes, and without one the TV app shows nothing at all.

## Design

### The head

`Flower.tvOS`, `net10.0-tvos27.0`, minimum tvOS 17, same bundle id as the iPhone app
(`com.yanos.flower`) so that the two are one App Store purchase. NativeAOT on device.
Apple TV HD and the first 4K stay on tvOS 26 and are still covered; the slowest machine
is the HD.

`AppBuilder` wiring follows `AppDelegate`, without haptics or the native text field
overlay. Sentry stays managed-only, as on iOS; whether MetricKit can report native
crashes on tvOS is to be checked. Nothing on the TV scans, watches, mirrors, downloads
or writes files.

### The interface

`TvMainView` and `Views/Tv/`, over `TvMainViewModel`, in the shared library. A
`FormFactor` chosen at startup replaces today's "single view means phone". The desktop
head takes `--tv`, so the interface runs on a Mac with arrow keys, Return, Escape and
Space standing in for the remote. tvOS lays out in 1920×1080 points, with 60 points kept
clear at the top and bottom and 80 at the sides.

| Screen | Contents |
|---|---|
| Home | Continue Playing, Recently Played, Recently Added, as rows |
| Albums, Artists, Playlists | Grids, with a letter strip on one side |
| Album, artist, playlist | Play and Shuffle first, then the songs |
| Now Playing | Cover, progress, transport, queue, lyrics if there are any |
| Search | System keyboard, results as rows |
| Settings | Server, pairing, sound output, equalizer, about |

- **Navigation** is a stack in `TvMainViewModel`: tabs along the top, Back pops, and
  each level remembers what had focus. All of it is unit tested without a window.
- **Playing** goes to `PlaylistControlViewModel` with an explicit queue, never through
  `MainViewModel`'s selection. This is blocker 6 of `CAR-PLAN.md`; whichever is built
  first makes one class for both.
- **Long lists.** `RemoteRepeat` turns a held direction into repeated moves that speed
  up, and the letter strip jumps. A plain class driven by key events and a clock, so it
  is unit tested.
- **Hold Select** opens the song's menu: Play Next, Add to Queue, Favourite, Go to Album.
- **Play/Pause** is taken from the remote command or the key, not both. Play and Pause
  are already separate commands (`NowPlayingCommand`).
- **No `BackdropBlur`.** A 4K screen is 8.3 million pixels, and the HD's chip is from 2014.

### Storage

`PlatformDataDirectory` points at Caches. On launch, with the Keychain pairing and no
library, the app says it is loading the library and syncs, with no questions asked.

- **Purged in part.** If `flower.db` is missing, the other state files go too, so that
  no file describes a database that is gone. Playlists and what was last agreed about
  them share `flower.db`, so they cannot separate and read as deletions. A star baseline
  without its library is harmless (songs that come back take the server's stars), and
  is dropped anyway. One test for each of these.
- **Kept outside Caches:** the pairing and device key (Keychain, today), and the handful
  of settings a TV has, plus the current queue, in `NSUserDefaults`. On the owner's Mac
  `settings.json` is 8 KB and `queue.json` 21 KB. The queue is cut to stay under 100 KB.
- **Lost in a purge:** plays and playlist edits not yet sent, which needs the server to
  have been unreachable until the app was closed.

### Pairing

Three ways in, none needing a change to the server:

1. **Same network.** The TV lists the servers it finds and asks for the five characters.
2. **Away.** The TV asks for the invite link. With the field open, the remote in an
   iPhone's Control Center, or the keyboard notification on a nearby iPhone, types into
   it, so the listener pastes the link their server's owner sent.
3. **A server address and a code**, typed, as the fallback. It cannot check which server
   answers unless the address is https with a public certificate, so the TV says so.

The field is a UIKit `UITextField` in its own view controller, not Avalonia's.

A TV belongs to whoever's invite it used: its plays, playlists and Continue Playing are
theirs, for everyone in the room. An owner who wants their own playlists there needs an
administrator invite; the TV has no screen that edits or removes anything on the server.

If pasting turns out to be awkward, the next step is the TV showing a code that a paired
phone approves, which needs new server routes and is not planned here.

## Phases

### Phase 0: spike

A throwaway app on a real Apple TV, in a scratch folder. Install the `tvos` workload and
a tvOS Simulator runtime first; neither is on the Mac.

1. Avalonia boots under NativeAOT, draws a grid of 500 covers at 4K, and text renders.
2. Focus moves with XY navigation by swipe, click and edge press; held directions repeat
   through a first `RemoteRepeat`. **This is the decision:** reaching the 300th album
   takes under ten seconds, and nobody handed the remote asks what is wrong with it.
3. Back leaves from the first screen and not from the second. How Play/Pause arrives.
4. Sound: miniaudio plays a tone, and goes on after pressing the TV button and through
   the screen saver. Apple lists background audio for tvOS; forum posts disagree.
5. SQLite opens. If the Simulator cannot link it, use the system's SQLite on tvOS, or
   the Simulator under Rosetta.
6. Pasting a 200-character link from an iPhone into a `UITextField`.
7. Frame times while scrolling, with `FrameMeter`, on the oldest Apple TV to be supported.

If 2 fails, the interface is UIKit from C#. Phases 1, 3 and 4 stand; Phase 2 is written
against UIKit in the head, over the same `TvMainViewModel`.

### Phase 1: native libraries

1. `native/miniaudio/tvos/build.sh`, from the iOS script, into `Flower.tvOS/Frameworks/`,
   with its `flowerbridge-source.sha256` added to the CI check.
2. `FFAudio.NET.tvOS` in `../FFAudio.NET`: the iOS scripts against `appletvos` and
   `appletvsimulator`, a package, and a release.
3. HarfBuzzSharp 8.3.1.5 for the tvOS Simulator, if the spike finds it compatible.

### Phase 2: the interface

`FormFactor`, `--tv`, `TvMainViewModel`, the screens, `RemoteRepeat`. Each screen is
rendered at 1920×1080 and checked, focus included: a focused tile must be obvious from
across a room.

### Phase 3: the head

1. `Flower.tvOS`, with the linked Apple files and the fixed `IsIOS()` checks.
2. Storage, as above.
3. `scripts/deploy-tvos-device.sh`, and `register-ios-device.sh` extended to tvOS
   profiles, which are separate from iOS ones even for the same bundle id.
4. CI: a NativeAOT build of the head, among the jobs the publish jobs need. The decoding
   checks run on the tvOS Simulator only if the spike finds it reliable; `dotnet/macios`
   has open reports of tvOS 27 Simulator hangs on CI.

### Phase 4: pairing

As above, and the empty states: not paired, server unreachable, removed by the owner.

### Phase 5: search and distribution

1. Search with the system's keyboard and dictation.
2. App icon in layers and a Top Shelf image, both required by the store.
3. TestFlight first. Internal testers need no review, which covers the owner's house.
4. Friends need external TestFlight or the App Store, and so a review: a public demo
   server with music free to share, and an invite that outlives the review. The
   invite (`StandingInviteCode`) and the server's Compose file are built for the
   iPhone app's review; running the server is left (`APP-REVIEW.md`).

### Phase 6: later

- Top Shelf with Continue Playing. An app extension, with its own small data file shared
  through an app group.
- Siri ("play ... on Flower").
- tvOS users: `runs-as-current-user` gives each their own storage and Keychain, so each
  would pair once.
- Android TV, from the same views.

## Testing without an Apple TV

Navigation, `RemoteRepeat`, storage and pairing are view-model and plain-class tests in
`Flower.Tests`. Layout and focus are checked with `--tv`. Only these need the hardware:
the feel of swiping, sound in the background and on HDMI or a HomePod, frame rate, the
iPhone keyboard, and what a purge really deletes.

## Documentation to change when this ships

`GETTING-STARTED.md` (the TV, and pairing it), `BUILDING.md`, `PRIVACY.md` if crash
reporting differs, `STORE-DEPLOYMENT-PLAN.md`, `MEDIA-KEYS-PLAN.md`, `Tests/README.md`,
`native/miniaudio/README.md`, and `CLAUDE.md`'s list of platforms.

## Open questions

1. Is there an Apple TV to test on, and which model? Xcode on this Mac knows of none.
2. Should it reach the App Store, or is TestFlight for the owner's house enough? The
   second drops Phase 5's demo server.
3. Is one listener per TV acceptable for a first version?

## Sources

- Avalonia 12.1.5 source: `InputHandler`, `AvaloniaView`, `AvaloniaSceneDelegate`
- NuGet: `Avalonia.iOS`, `SkiaSharp.NativeAssets.tvOS`, `HarfBuzzSharp.NativeAssets.tvOS`, `SQLitePCLRaw.lib.e_sqlite3.tvos`, `Microsoft.tvOS.Sdk.net10.0_27.0`
- Apple: [local storage](https://developer.apple.com/library/archive/documentation/General/Conceptual/AppleTV_PG/index.html), [Remotes](https://developer.apple.com/design/human-interface-guidelines/remotes), [background modes](https://developer.apple.com/documentation/xcode/configuring-background-execution-modes), [local network privacy, TN3179](https://developer.apple.com/documentation/technotes/tn3179-understanding-local-network-privacy), [users](https://developer.apple.com/documentation/tvservices/mapping-apple-tv-users-to-app-profiles), [review guidelines](https://developer.apple.com/app-store/review/guidelines/) 2.1 and 2.4.3
- [Models that run tvOS 27](https://www.macrumors.com/2026/09/14/tvos-27-drops-support-for-two-apple-tv-models/); [tvOS Simulator on CI](https://github.com/dotnet/macios/issues/26913)
