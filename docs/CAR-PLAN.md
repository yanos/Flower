# CarPlay and Android Auto Plan

> Development plan. Nothing here is built. For current usage and setup, see the
> [user guides](README.md).

Goal: browse and play a Flower library from a car's screen, on an iPhone through
CarPlay and on an Android phone through Android Auto, including with the phone
locked and Flower not already running.

Out of scope: Android Automotive OS (an app installed in the car itself, where
Flower would need its own pairing screen), CarPlay Dashboard and widgets, lyrics
(Apple forbids them on the CarPlay screen), and editing anything from the car.

## Recommendation

Build the shared half and Android first. Android needs nobody's permission, and
most of its work (background playback, a media session, audio focus) is missing
from the phone app anyway. CarPlay's code is the smaller part, but it cannot run
until Apple grants an entitlement, so ask for that at the start.

| Phase | What | Blocked by |
|---|---|---|
| 0 | CarPlay entitlement request, Android binding spike | nothing |
| 1 | Shared: commands, car library | nothing |
| 2 | Android: starting without a screen, background playback | 0 (spike), 1 |
| 3 | Android Auto browsing and voice | 2 |
| 4 | CarPlay | 0 (entitlement), 1 |
| 5 | Siri, CarPlay search, extras | 3, 4 |

## What is already there

- **iOS:** `AppleNowPlaying` publishes the song and takes play, pause, next and
  previous. Background audio is declared. `KeychainSecureStore` uses
  `AfterFirstUnlockThisDeviceOnly`, and no file asks for a stricter protection
  class, so the key and the library should be readable with the phone locked.
- **iOS scenes:** Avalonia 12.1.5 already runs on the scene life cycle, and its
  scene delegate ignores any scene that is not a phone window.
  `Bootstrap` runs from `didFinishLaunching`, before any scene connects, so a
  launch from the car alone already starts the library and the player.
- **Android:** no media session, no foreground service, no audio focus.
- **Shared:** `HomeShelves` (pure), `LibrarySnapshot`, `TrackAvailability` and
  `AlphabetIndex` hold most of what the car's lists need.

## What stands in the way

Found by reading the code; none has been run in a car.

1. **CarPlay needs an entitlement Apple grants.**
   `com.apple.developer.carplay-audio` is assigned to a developer account on request
   and enabled on the App ID in the developer portal. The owner has the paid
   membership that needs, and device builds already sign with it: the installed
   profile for `com.yanos.flower` lasts a year, where a free Personal Team's lasts a
   week. (`scripts/register-ios-device.sh`'s comment still says Personal Team.) Apple
   states no review time.
2. **Android cannot start without an activity.** `App` defers `Bootstrap` to
   `MainViewFactory`, which only an activity calls, so a car that starts the
   service gets a process with no library and no player.
3. **Android bootstraps once per activity.** `Bootstrap` calls
   `Ioc.Default.ConfigureServices`, which throws the second time. Once a service
   keeps the process alive, reopening the app after Back makes a second activity
   in the same process.
4. **A scan without permission looks like an empty library.**
   `AndroidMediaStoreImporter` returns an empty list when access is refused, and
   the startup rescan passes that to `UpdateTracks`. A start with no activity
   cannot ask, so it must not scan at all.
5. **Play and Pause are one toggle.** `AppleNowPlaying` answers both with
   `PlayPause`, so a Play sent while playing pauses. Cars send Play on connecting.
   Windows and Linux already guard against this; Apple does not.
6. **The queue follows the screen.** `MainViewModel.SetPlayQueue` and `PlayTrack`
   read `_selectedSidebarItem`, and `PlaylistControlViewModel.PlayOrPause()` prefers
   `SelectedTrack`. The car must not depend on what the phone was showing.
7. **iOS activates its audio session at launch.** `PrepareForOutput` does it with
   `MixWithOthers`, to read the real sample rate. Apple's guide says activating
   too early stops the car's FM radio. Whether a mixable session does is unknown,
   and needs a car or head unit to find out.

## Design

### One car library, two thin adapters

`CarLibrary` in `Flower/Services/Car/`: node id in, children out. No view, no
Avalonia types, tested in `Flower.Tests`. The heads only translate its nodes into
`CPListItem`s or `MediaItem`s.

```
CarNode(Id, Title, Subtitle, ArtTrackId, Kind: Folder | Song | Action,
        Style: List | Grid, Progress, IsPlayable)

CarLibrary.Roots()                 -> the four tabs
CarLibrary.Children(id, limit)     -> a folder's nodes
CarLibrary.Search(query)           -> nodes, best first
CarLibrary.Resolve(id)             -> what to play: entries, start index,
                                      start position, source playlist
CarLibrary.Changed                 -> ids whose children are out of date
```

Ids are strings that outlive the process (`album:<id>`, `playlist:<guid>/<entryId>`),
since Android hands back ids it was given before a restart.

### Four tabs

Both systems allow four for audio.

| Tab | Contents |
|---|---|
| Home | Continue Playing, Recently Played, Recently Added |
| Playlists | smart and Vibe Playlists included; folders open once, deeper ones flattened |
| Albums | by letter |
| Artists | by letter, then the artist's albums |

- **Depth.** CarPlay allows five templates, counting the root. Artists → letter →
  artist → album → Now Playing is exactly five. If the tab bar turns out to count
  as one, the artist opens as one list of songs grouped by album.
- **Length.** Some cars show only 12 rows and CarPlay drops what does not fit;
  Android Auto does not page. The adapter passes the limit. Albums and Artists
  group by `AlphabetIndex` letters, merged into ranges (A–C) to fit it. Playlists
  and albums start with Play and Shuffle, so a list cut short still plays whole.
- **Offline.** A song neither on the phone nor reachable on the server is shown
  disabled, through `TrackAvailability.IsPlayable`. An album is, when all its songs are.
- **Signed out or empty.** A single row says so, without telling the driver to
  pick up the phone, which Apple forbids.

### Playing from the car

`CarPlayback` takes `Resolve`'s answer to `PlaylistControlViewModel.SetCurrentPlaylist`
and `Play` directly, passing the playlist as `source` so the queue follows its
edits, `PlayVibe` for a Vibe Playlist and `PlayQueueFrom` for Continue Playing. It
goes nowhere near `MainViewModel`'s selection.

### Commands

`NowPlayingCommand` gains Play, Pause, Seek, Shuffle and Repeat, and the seam
publishes shuffle, repeat and the queue. Play and Pause act only when they change
something. This also closes `MEDIA-KEYS-PLAN.md` "What is left" 3 (seeking from
the OS).

## Phases

### Phase 0: entitlement and spike

1. **Owner:** request the CarPlay audio entitlement at developer.apple.com/carplay,
   for the App ID `com.yanos.flower`. Once granted, device builds need a profile that
   includes it; Apple's guide has that made by hand in the portal, so
   `register-ios-device.sh`, which has Xcode make one, may need to change.
2. **Media3 spike**, half a day. `Xamarin.AndroidX.Media3.Session` 1.11.1 targets
   `net10.0-android36.0` and wants the Lifecycle 2.11.0.1 the project already pins.
   Prove that a `SimpleBasePlayer` and a `MediaLibrarySession.Callback` can be
   subclassed from C#, that it dexes beside Avalonia, and that a hard-coded tree
   appears in the Desktop Head Unit. If not, use `MediaBrowserServiceCompat` and
   `MediaSessionCompat` from `Xamarin.AndroidX.Media`, which Media3 depends on anyway.

Done when the request is sent and one of the two Android APIs is chosen.

### Phase 1: shared

`CarLibrary`, `CarPlayback` and the new commands, with blockers 5 and 6. Unit tests:
grouping at 12 rows, depth, ids surviving a rebuild, offline songs, a playlist that
holds a song twice, Play while playing, and playing from the car while the phone
shows something else.

Useful on its own: it fixes Play and Pause on iOS and adds lock screen seeking.

### Phase 2: Android in the background

Also `STORE-DEPLOYMENT-PLAN.md` Phase 4 and `MEDIA-KEYS-PLAN.md`'s Android item.

1. **Split `Bootstrap`** into a part that runs once (services, library, queue,
   discovery) and one that makes a view. The service or the activity, whichever
   comes first, runs the first part. Fixes blockers 2 and 3.
2. **`AndroidMediaStoreImporter`** takes a `Context`, and an activity only to ask
   for permission. With neither, the startup rescan is put off until an activity
   exists. Fixes blocker 4.
3. **`FlowerMediaService`**, a `MediaLibraryService` with
   `foregroundServiceType="mediaPlayback"`, plus `FOREGROUND_SERVICE` and
   `FOREGROUND_SERVICE_MEDIA_PLAYBACK`. Its player is a `SimpleBasePlayer` over
   `PlaylistControlViewModel` and `IAudioManager`, on the main looper, which is
   Avalonia's UI thread. `AndroidNowPlaying` implements the seam.
4. **Audio focus and becoming noisy** through `IPlatformAudioSession`, whose events
   already say what is needed (interrupted, ended, device lost). Pause for a call,
   duck for navigation, pause when the car disconnects.
5. **Playback resumption** from `queue.json`, through `MediaButtonReceiver`.

Verify on a real phone: an hour with the screen off, a call, a navigation prompt,
Bluetooth buttons, swiping the app away, reopening it after Back.

### Phase 3: Android Auto

1. `automotive_app_desc.xml` with `<uses name="media"/>`, its manifest entry and the
   attribution icon.
2. The browse callbacks over `CarLibrary`, with grid and list styles, group titles
   and Continue Playing's completion percentage.
3. **Voice.** Google requires it (VC-1). An empty query plays Continue Playing, or
   the last queue. A search queues the album or artist around the match.
4. **Artwork** through a read-only `ContentProvider` that serves thumbnails by
   track id, never by path.
5. **Callers.** The service is exported, so it answers only the system, Android
   Auto, Gemini and Assistant, checked by signature. Otherwise any installed app
   could list the library.
6. Never start playing unasked (MA-1), and answer within Google's limits: 2 seconds
   for a button, 10 for content. A server that does not answer must not hold up a list.

Test with the Desktop Head Unit and the Media Controller Test app, then a car. In a
real car the app must come from a trusted source, such as Play's internal testing;
for a sideloaded media app there is Android Auto's "Unknown sources" developer
option. Listeners will get the Android app from the Play Store, so this ships with or
after `STORE-DEPLOYMENT-PLAN.md` Phase 5, and no listener needs that option.

### Phase 4: CarPlay

1. **Scene.** Declare `CPTemplateApplicationSceneSessionRoleApplication` in
   `Info.plist`. Avalonia's `GetConfiguration` gives every scene its own delegate
   and is not virtual, so `AppDelegate` re-exports the selector: `CarPlaySceneDelegate`
   for the CarPlay role, the base otherwise. The window scene must keep a null name,
   or Avalonia ignores it. Leave `UIApplicationSupportsMultipleScenes` off: Apple's
   audio sample does, and Avalonia has one view to give.
2. **`CarPlayController`**: the tab bar, lists over `CarLibrary`,
   `CPNowPlayingTemplate` with shuffle, repeat and Playing Next. Artwork at
   `MaximumImageSize`, filled in as it arrives.
3. **Entitlement in its own file**, used only with `-p:FlowerCarPlay=true`. In
   `Entitlements.plist` it would break signing for everyone without the grant, and
   every head must build from a clean clone.
4. **Audio session** (blocker 7). If launching does stop the radio, read the sample
   rate without activating, or put off opening the device until the first play.
5. Check that the trimmed NativeAOT build keeps the scene delegate, which is found
   by name.

Test with CarPlay Simulator (Xcode 27's Device Hub, with an iPhone on USB), which
needs a profile with the entitlement, then a car. Cases: launched from the car with
the phone locked; opened on the phone afterwards; unplugged while playing; FM radio
playing when Flower opens; server unreachable.

### Phase 5: later

- Siri (`INPlayMediaIntent`).
- A search screen on CarPlay: audio apps get `CPSearchTemplate` from iOS 27 only.
- Endless Play and "play more like this" as Now Playing buttons.

## Documentation to change when this ships

`GETTING-STARTED.md` (using Flower in a car), `PRIVACY.md` (song names and artwork
go to the car and, for voice, to Google or Apple), `SECURITY.md` (the exported
Android service), `STORE-DEPLOYMENT-PLAN.md` and `MEDIA-KEYS-PLAN.md`.

## Testing without a car

A car is only available now and then, so everything that can be settled at a desk is:
the Desktop Head Unit and Media Controller Test for Android, CarPlay Simulator with an
iPhone on USB for CarPlay. What is left is one list to run in a single sitting, on a
build already checked in both simulators:

1. FM radio playing when Flower is opened, and when a song is started (blocker 7).
2. Phone locked, Flower not running, opened from the car.
3. Steering-wheel buttons, and what the car sends on connecting.
4. A call and a navigation prompt while playing.
5. Unplugged, or engine off, while playing: it pauses and stays paused.
6. Driving out of Wi-Fi range with a streamed song.
7. How many rows the car's lists show.
8. The assistant button: "play <album> on Flower", and "play music on Flower".

## Open questions

1. Does Apple grant the entitlement to an app not yet on the App Store? Its guide
   does not say. If not, CarPlay waits for `STORE-DEPLOYMENT-PLAN.md` Phase 5.
2. Does the CarPlay tab bar count towards the depth of five? CarPlay Simulator answers it.

## Sources

- Apple, [CarPlay Developer Guide](https://developer.apple.com/download/files/CarPlay-Developer-Guide.pdf), October 2026: templates, limits, entitlement, audio, scenes
- Google, [Car app quality](https://developer.android.com/docs/quality-guidelines/car-app-quality), [Content hierarchy](https://developer.android.com/training/cars/media/create-media-browser/content-hierarchy), [Content styles](https://developer.android.com/training/cars/media/create-media-browser/content-styles), [Voice actions](https://developer.android.com/training/cars/media/voice-actions), [Testing](https://developer.android.com/training/cars/testing)
- Media3, [Background playback](https://developer.android.com/media/media3/session/background-playback), [Serving content](https://developer.android.com/media/media3/session/serve-content)
- Avalonia 12.1.5 source: `AvaloniaAppDelegate`, `AvaloniaSceneDelegate`, `AvaloniaMainActivity`
