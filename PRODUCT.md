# Product

<!-- impeccable:product-schema 1 -->

## Platform

adaptive

One Avalonia app on Windows, macOS, Linux, iOS, Android and the browser (`Flower.Web`). It keeps one Flower identity, and each OS gets its own conventions where they matter: menus (macOS context menus are `NSMenu`s), navigation, sheets, gestures, text fields (phones swap in the native field while focused) and shortcuts (`PlatformShortcuts.Primary`). Phones have their own views (`Flower/Views/Mobile/`). Every feature must work on every platform.

## Users

- **Listeners (primary for design).** Friends or family of an owner, mostly non-technical, streaming the owner's library on a phone, a desktop or in a browser, often from outside the owner's home. Their job: open a link or a pairing screen, then browse and play. They never see setup, addresses or configuration. When a screen's needs conflict, the listener wins.
- **Owners.** One technical person per server, who runs `Flower.Server` on a computer or NAS and manages a large owned collection from an administrator device: tags, artwork, playlists, play history, moving and replacing files, inviting listeners. Server setup may ask an owner for a config file or a terminal command.
- **Standalone users.** Anyone playing their own files on one device with no server and no account.

Today only the owner uses Flower; there are no outside listeners yet.

## Product Purpose

A free music player for files you already own. It plays music stored on the device, or streams it from your own Flower server to the apps or a browser, for you and a handful of people you invite. No account, subscription or hosted music service is involved. Success is a listener who gets from an invite to music playing without help, and an owner whose collection stays intact and well kept.

## Positioning

- **Local files and your own server in one app, with no account.** The same app plays what is on the device and streams from the owner's server, and downloads songs for offline listening.
- **Simple to deploy, simpler to join.** The server runs from one Docker Compose file; a listener pairs by a link or a five-character code and nothing else.
- **Focused on files you own,** in the formats collectors keep (FLAC, ALAC, Opus, APE, DSF and more), streamed as the original files without conversion.
- **Audio quality and native audio processing.** A float32 pipeline from decoder to output, gapless playback, an equalizer, hi-res and DSD, and an output stage written in C (`libflowerbridge`) with dithered requantisation to the device's format.
- **Features rarely found elsewhere:** a good album art finder (`OnlineCoverPicker`), album extras such as booklet scans (planned, `docs/EXTRAS-PLAN.md`), and an interface the user can arrange: track-list columns, album art size, where the playback controls sit, the phone's tabs and their labels, the Home shelves and their order, light or dark theme.

## Operating Context

- **Desktop:** a library window with a sidebar, a hand-rolled virtualised track list grouped by album, Home shelves (Continue Playing, Recently Played, Recently Added), the queue, search, settings, and tools for tags, artwork, file replacement, smart playlists and Vibe Playlists. Keyboard-heavy use (`Space`, `Enter`, Cmd/Ctrl+`I`, `L`, `Delete`).
- **Phones:** tabbed navigation, a Now Playing screen, and action sheets in place of menus and dialogs.
- **Browser:** a listener's player reached from an HTTPS invite, limited to the formats the browser can decode.
- **Server:** headless, run by the owner with Docker on a NAS or computer, reached on the LAN, over Tailscale, or through a reverse proxy or tunnel.
- First desktop launch on a Mac offers to import the Music.app library, play counts included.

## Capabilities and Constraints

- Domain terms are defined in `GLOSSARY.md`; user-facing labels must stay in step with `docs/GETTING-STARTED.md`.
- Listener devices keep their own playlists; an owner's administrator devices share the owner's. A removal from the library is never a file deletion unless the user asks for one.
- Optional features: Vibe Playlists and Endless Play (song analysis runs on the server), lyrics, artist pictures and popularity from online sources, update channels (Stable, Beta, Dev), crash reports (on by default, can be turned off).
- Not yet built: album extras, CarPlay and Android Auto, Apple TV, translations. The phone apps are not in the app stores yet.
- Scale is single-digit concurrent listeners on one library; no multi-tenant or large-scale concerns.

## Brand Commitments

- **Name:** Flower. The app icon is a flat off-white tulip on a rose red tile (`#D4405A`, the app's accent). The navigation icons are a separate set of outline drawings. Both are drawn in `docs/tab-icons/`.
- **Voice:** plain and factual, short sentences, no slogans; says what happened and what to do. Empty states and first-run screens may be a little warmer, never cute.
- Free and open source (Apache 2.0).

## Evidence on Hand

- User documentation: `README.md`, `docs/GETTING-STARTED.md`, `docs/SELF-HOSTING.md`, `docs/MANAGING-SONGS.md`, `docs/PRIVACY.md`.
- An incumbent visual system exists in code (`Flower/Theme.axaml`, bundled fonts in `Flower/Assets/Fonts/`) but has not been recorded in a DESIGN.md.
- Exploratory mockup images in `mockups/`.
- There are no testimonials, user counts, reviews, benchmarks or press. Do not invent any.

## Product Principles

1. **The listener needs nothing but a link.** Push complexity to the server and the owner; a listener's device never asks them to understand addresses, certificates or setup.
2. **The owner's collection is sacred.** Never lose a song, a play count or a playlist entry; prefer setting aside over deleting, and say plainly what an action will do to files.
3. **Sound is taken seriously.** Playback quality and reliability come before visual flourish.
4. **One product, at home on each platform.** The same features everywhere, each following its OS's conventions.
5. **The interface belongs to its user.** Offer arrangement where people genuinely differ (columns, controls, tabs, shelves) instead of one fixed layout.

## Accessibility & Inclusion

Commitments on every platform:

- **Full keyboard use** on the desktops: every action reachable and operable from the keyboard, with visible focus.
- **Screen readers:** VoiceOver, TalkBack, Narrator and Orca can name and operate every control. Current `AutomationProperties` coverage is thin, so this is a target as much as a rule.
- **Large text and contrast:** respect the OS text size (Dynamic Type, Android font scale) and keep text at WCAG AA contrast.
- **Reduced motion:** honour the OS reduce-motion setting for any animation.
