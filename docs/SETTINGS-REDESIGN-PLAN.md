# Settings and the server page

Built, for the desktop app and the browser. The mockups are in
`.impeccable/mocks/settings/` (open `index.html`). Left: the phone's settings
screen, which keeps its layout for now.

- Views: `Flower/Views/Settings/` (a view per section), `Flower/Views/Server/`,
  styles in `Flower/Styles/Settings.axaml`.
- View models: `SettingsPageViewModel` (sections, asking before unsaved changes
  are left) and `ServerPageViewModel` (tabs, and the listener, unpaired and
  unreachable states), over the `SettingsViewModel` there already was.
- What is playing: `NowPlayingReporter` on the device, `NowPlayingStore` on the
  server. A browser tab doesn't report.

## Why

Settings was a 480 by 560 window with seven tabs. Device and server options were
mixed, General held whatever fitted nowhere else, and most options carried small
grey text. The server's logs, devices and progress sat among settings although
nobody sets them.

## What changes

- **Settings is a page in the main window**, opened from the bottom of the
  sidebar or with Cmd/Ctrl+`,`. A list of sections sits beside one section at a
  time. `SettingsWindow` goes away.
- **The server's sidebar row opens its own page**, for watching and managing
  the server. Settings keeps only what somebody chooses.

### Settings

| Group | Sections |
|---|---|
| This computer ("This Mac" on macOS) | General, Appearance, Home, Library, Semantic audio, Privacy |
| The server, by name; administrators only | General, Network, Library, Semantic audio |

This computer's options apply as they are changed. The server's are drafted,
and Revert and Save appear once something differs. Leaving with unsaved changes
asks first.

General holds the same things in both groups: name, app data, and the version
with its updates, plus the icon on the server and diagnostics on this computer.

Back and Forward keep their place at the top of the sidebar. Each settings
section and server tab counts as a page visited.

### The server page

| Tab | Contents |
|---|---|
| Overview | The server: status, whether the internet reaches it, songs, version and update, ID, restart, unpair; semantic audio controls; addresses, grouped into names, IPv4 and IPv6 |
| Devices | Invite code and link; every paired device, what it is playing, when it was last seen; Forget |
| Removed songs | Removed and replaced files on the server and on this computer, each with Restore, Restore all and Delete files |
| Logs | The server's log and those devices share |

The header is the server's name and icon, "Settings" and "Open in browser". An
available update links to Settings, where it is installed. The mockup's line of
facts under the name, its row of four figures and its second device list were
built and then removed. The uptime went with the line.

- **A listener** sees the header, server ID, their access and Unpair, without
  tabs. This computer's removed songs appear below when there are any.
- **An unpaired server** shows a box for the invite code or link.
- **An unreachable server** keeps its page, says when it was last reached, and
  disables what needs a connection.
- **A computer with no server** keeps Removed songs in Settings, Library.

## Wording

- A description is one or two short sentences that say what the option does.
  Never "Off: …". An option whose name says enough has none.
- Headings are plain nouns: "Local network", not "At home".
- Locked options say what set them.
- The device is named for what it is: "this Mac", "this PC" on Windows, "this
  computer" on Linux, "this iPhone" or "this iPad", and "this phone" or "this
  tablet" on Android. One shared helper picks the name. The same goes for
  "Show in Finder", which is "Show in Explorer" on Windows and "Show in file
  manager" on Linux.

## Server work

- **Uptime:** the server's start time, added to an administrator response.
- **What is playing:** devices report it. The stream log is no substitute:
  songs are fetched ahead, and downloaded songs never reach the server. A
  device sends the song when it starts, pauses or stops. The server keeps the
  latest report in memory only, drops it when it goes stale, and shows it to
  administrators. A switch in Privacy, on by default, turns the reports off.
  `PRIVACY.md` and `API.md` change with it.

## Behaviour that goes

The "Enable AI Features" switches, on the device and the server. Turning off
Vibe Playlist and Endless Play has the same effect. A saved "off" must carry
over as both being off.

## Order

1. Shared controls: the option row and group, switch, segmented control and
   section list, from `DESIGN.md`.
2. Settings as a page, with this computer's sections.
3. The server's sections, also used by the browser's Server Settings page.
4. The server page: Overview, Devices, Removed songs, Logs. The browser needs
   the same page, since the logs and devices leave its settings.
5. Uptime and what is playing.
6. Remove `SettingsWindow` and the old panel; update the user guides that name
   settings.

The view models and `SettingsCapabilities` stay; each section binds to what it
binds to today. Tests cover the new behaviour on the view models: section
visibility, unsaved changes, and playback reports going stale.
