# Updates: the dev channel, Install, and updating the server from an app

Built; what is left is at the end.

## Channels

`UpdateChannel` (Stable, Beta, Dev) is shared by the desktops
(`AppSettings.UpdateChannel`) and the server (`FlowerServerOptions.UpdateChannel`),
and `ReleaseFeed` picks the build for both. Stable and Beta read tagged
releases. Dev also reads the `dev` release.

Every green push to `master` publishes there (`dev` job,
`scripts/publish-dev-build.py`) and moves the `dev` image tag. It is one fixed
release whose tag never moves:

- A moving tag makes every `git fetch` clash; a tag per build fills the
  repository with tags that `git describe` and release notes then find.
- The version is in each file's name. The files go up before the feeds that
  name them and the last three builds are kept, so nobody reads half a build.
- MinVer ignores the tag, and its versions for `master` only go up:
  `0.12.0-beta.7.3` is after `beta.7` and before `beta.8`. Except when a
  release tag is moved onto a later commit: a build made while it sat lower is
  `0.12.0-beta.9.2`, above the release of the same code. A build of master's
  head drops every build ranked above it, and so does the tag's release when
  master's head is the tag.

A superseded `master` run is cancelled, so a burst of pushes publishes its last
one. Nothing ever moves to a lower version: leaving Dev waits for the quieter
channel to pass it.

## Install

`AppUpdate.InstallAsync` downloads, installs and restarts; the banner's button is
Install everywhere. Windows and Linux are Velopack, which has the update
downloaded already. The Mac replaces its own bundle (`MacBundleInstaller`): the
dmg is held to GitHub's SHA-256, its app copied beside the old one and its seal
and identifier checked, and a script swaps the two once Flower has quit. Where
it cannot (a quarantined copy macOS runs from a hidden place, a folder this
account may not change) it says so before downloading.

## The server

`ServerUpdates` downloads a package of the same publish the image is made from
(`scripts/package-server.sh`) into `<data>/updates`, checks it, copies the
database, and restarts into it.

**Not through Docker.** Replacing a container needs the Docker socket, which is
root on the machine, held by the process that answers the internet. A sidecar
holding it would need setting up on every server. This way needs neither, and no
change to anyone's compose file.

- **Restart is `execv`** (`ServerProcess`): same process id, so the container
  never stops. Windows, where there is no such call, runs a child.
- **The image is what a container starts.** Its first act is to ask
  `InstalledUpdate` whether a newer build was installed, and hand over. An image
  that has caught up deletes the installed one; an older image does not win.
- **A build that cannot start is dropped** after three tries, the database
  going back to the copy. One that ran 15 seconds counts as working; it is
  dropped only after ten tries and keeps its database.
- **A crash has to end the container** for any of that to happen. .NET's abort
  does not end process 1, so the server hung instead (`--init` does not have
  this). `ContainerCrash` exits, and the compose file sets `init`.
- `InAppUpdates: false` turns all of it off, installed build included.
- The runtime is the image's: a build needing a newer .NET is refused with
  "pull a newer image".
- **An administrator's app says so** outside the settings page: a banner on the
  desktop, a card atop a phone's Home (`ServerUpdateViewModel.ShowsNotice`,
  `MainViewModel.WatchServerUpdates`). It asks hourly, and when the paired
  server comes back or reports another version on `/info`. Listeners are never
  told: the routes are an administrator's.

Tried for real in the aspnet image: restart, install, container restart with the
update kept, a broken build rolled back, and a good one after it.

## Left

- The Mac swap on an app that came through Gatekeeper into `/Applications`:
  macOS may ask to let Flower manage apps, since it is not signed with an
  identity. Only tried on test bundles.
- The first dev publish, on GitHub's runners.
