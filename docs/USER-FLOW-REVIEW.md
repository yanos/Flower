# User-flow review

Bugs a person using Flower would hit: data lost, the wrong thing done, a dead
end, or behaviour that misleads. The `user-flow-review` skill finds them and
keeps this list; `/release` treats every open **P0** here as blocking the tag.

**Status:** UF-25 to UF-52 open, from an audit of `f0372e98` on 2026-11-29. It
covered file sync, tag and cover editing, changes from several sources, local
against downloaded songs, conflicts, and file corruption. The other flows were
not walked.

Severities are the ones in `.claude/skills/release/REVIEW.md`. **Reproduced**
means a throwaway test against an export of that commit went red on the bug,
with real files, real scans and real sync against `SimulatedFlowerServer`, whose
ingest, tag and cover writes are the server's own code. **Read** means the
finding comes from tracing the code. No finding was checked through the real UI,
or on Windows, Linux or a phone. Line numbers are as of that commit.

An id is never reused. A fixed finding leaves this list, and its commit records
the fix.

## Fix order

1. **UF-27, UF-28, UF-42.** Stop scans and pulls from overwriting or missing a
   newer change.
2. **UF-32, UF-25.** Both turn on how Flower decides a file has already been sent
   (`Track.OriginFileStamp`, lending).
3. **UF-29, UF-30, UF-31.** Keep unsent edits per tag. The largest change; UF-40
   belongs with it, since it changes how edits are dated.
4. **UF-26.** Set replaced files aside (`SYNC-PLAN.md`, "Replacing a song's file
   with a better one", step 5).
5. The rest, which are mostly small and independent. UF-33 is easiest with
   UF-32, as both come from `ClearOrigin`. UF-34 and UF-35 also need
   `MANAGING-SONGS.md` checked against what they end up doing.

Each fix should bring its reproduction back as a regression test, most of them in
`LibraryMirrorScenarioTests`.

## Not checked

- The real UI, Windows, Linux and phones.
- APE and DSF files.
- Playlist sync, which had its own review (`PLAYLIST-SYNC-PLAN.md`).

## P0: files lost or damaged

- **UF-25 — A file still being copied in becomes the server's song, cut short.**
  Reproduced. An administrator's Mac copies a large song into Flower's folder
  from a slow drive. A scan or a watcher pass (forced after 15 s,
  `LibraryFolderWatcher.MaxDelay`) reads the half that is there, and it uploads.
  `LendImports` (`LibraryMirrorService.cs:671`) then marks it a download, so the
  finished file is never sent. The server and every other device keep the
  truncated song. The only complete copy now counts as disposable, so *Delete
  Local File* deletes it outright without a warning. `LibraryDrop.cs:81` also
  copies straight to the final name. In an ordinary library folder the next round
  sends the full file. Fix: upload only a file whose size and date have been still
  for a while; lend only if the file still has the stamp that was sent; copy drops
  to a temporary name and rename.
- **UF-26 — A damaged file on one device replaces the server's good copy for
  good.** Reproduced. A song on an administrator's device is truncated by another
  program. Its tags still read, so it uploads as a new version.
  `LibraryIngest.Replace` deletes the server's old file and every device fetches
  the damaged one. Nothing is kept to go back to. Fix: step 5 of `SYNC-PLAN.md`
  ("the old file is set aside, not deleted"), plus refusing or asking about a
  version much shorter than the one it replaces.

## Fix now: edits lost, or copies that never agree again

### The library and a scan

- **UF-27 — An edit made while a scan is running is undone, and the old value is
  sent to the server.** Reproduced. A scan reads a song, its title is edited in
  Track Info, the scan lands. `Library.UpdateTracks` puts back the title it read
  but carries `TagsEditedAt` and `TagFieldsToSend`, so the push sends the *old*
  title as the new edit. The server keeps it. The next scan here shows the new
  title from the file and nothing is ever sent again. The server refuses edits
  while it scans; the app does not. Fix: read a song again when it was edited
  after the scan started.
- **UF-28 — An edit saved in a Track Info window opened before a scan finished
  never reaches the server.** Reproduced. The window holds `Track` instances the
  scan has replaced. The file is written, but `NotifyTagsEdited` and
  `NotifyTracksChanged` (`Library.cs:2957`, `:3082`) mark and store the stale
  instance. A downloaded song's edit stays on this device for ever; an own file
  goes up whole later. Storing the stale row can also put back older play counts
  (read). Covers take the same road (`AlbumArtEditor`). Fix: resolve to the
  library's own instance, as `ApplySyncedTags` does.
- **UF-42 — A scan that lands during a pull is not compared before uploading.**
  Reproduced (the stale token; the upload is read). `OnLibraryChanged` clears the
  token, then the pull sets it again when it finishes (`LibrarySyncService.cs:387`),
  which can be minutes later while files download. New files are then offered as
  if the server lacked them, and can become second copies. Fix: set the token only
  if the library has not changed since the fetch.

### Two edits to one song

- **UF-29 — Edits to different tags of one song do not merge, and can leave
  devices disagreeing.** Reproduced. The phone fixes the title offline; later the
  desktop sets the genre and syncs. The server's date is newer, so the phone's
  title is dropped (`Library.cs:3025`, `:2084`; `TrackTags.cs:310`). If the phone
  has a file it goes on showing its title for ever while the server has the other.
  If it only streams, the edit vanishes. Nobody is told. Fix: date each field, or
  keep the fields still owed and send them again over the newer base.
- **UF-30 — A new version of a file erases an unsent edit.** Reproduced. A phone
  edits a downloaded song offline while the desktop replaces that song's file. The
  pull runs before the push, so `ReplaceWithNewerFileAsync` (`LibrarySyncService.cs:704`)
  overwrites the edited file and the edit is cleared, or the old value is sent as
  the edit. Only non-downloads are guarded. Fix: write the fields still owed into
  the new file and keep them owed.
- **UF-31 — A streamed song edited and then downloaded loses the edit on this
  device.** Reproduced. Edit, then Download before the push: the file arrives with
  the old tags, then the server's date equals this device's, so the file is never
  corrected. The next scan shows the old title. Fix: write owed fields into the
  file when a download finishes.

### A change waiting to go up

- **UF-32 — Any tag or cover edit makes Flower forget a changed file it had not
  sent.** Reproduced four ways; a control without the edit passes. A re-ripped song
  waits for home. Meanwhile it is edited in Track Info (`AcceptAsSent`,
  `LibraryMirrorService.cs:408`), or another device's tag or cover arrives
  (`LibrarySyncService.cs:825`, `:775`), or the server loses its music folder for
  one scan (`ClearOrigin`). Each takes the file's current stamp as "already sent".
  The new file never goes up. Fix: take the new stamp only if the old one matched
  just before the write, and keep it across a withdrawal.
- **UF-33 — A server whose music folder is missing for one scan costs a device its
  unsent edits and leaves a duplicate row.** Reproduced. `ClearOrigin` forgets which
  server song the copy was. When the folder returns the retitled copy no longer
  matches by tags, so it stays as a separate local song and the edit is never sent.
  Fix: keep the origin id on a withdrawn track and match by it.
- **UF-38 — One file the server cannot place stops every upload behind it, at every
  sync.** Reproduced, with a folder name the server already has as a file. Any
  `IOException` there (a name too long for the server's disk, for example) is
  reported as "cannot write to its music folder", which ends the round
  (`LibraryMirrorService.cs:679`). The same song is first in the next one. The owner
  is told to fix a folder that is fine. Fix: answer `CannotWrite` only when the
  probe fails.

### Changes made outside Flower

- **UF-34 — A song in Flower's folder retagged in another program never reaches the
  server.** Reproduced. Imports there become downloads, and downloads are never sent
  (`OwnFilesOnServer`, `LibraryMirrorService.cs:188`). This device shows the new
  tags and everyone else the old. On a paired computer that is where every drop
  goes, and `MANAGING-SONGS.md` promises the opposite. Fix: notice a changed
  download on an administrator's device and send it.
- **UF-35 — A song retagged or replaced on the server's disk never reaches
  downloaded copies.** Reproduced, including for a song already edited in Flower.
  The server's scan dates neither `TagsEditedAt` nor `FileReplacedAt`, so streaming
  devices show the new song and downloads stay as they were for good. Fix: have the
  server's scan and watcher date a file whose tags or bytes changed.

### Covers and tags

- **UF-36 — A device removes its cover when the server cannot read its own file.**
  Reproduced. A cover is changed, then the server's share drops out. It answers 404
  for the picture, which `ApplyNewerArtAsync` (`LibrarySyncService.cs:758`) takes as
  "removed": it deletes every picture from this device's file and records the date,
  so it never asks again. Fix: have the catalog say the cover was removed, and treat
  404 as "try later".
- **UF-37 — A name with a comma is rewritten on an ID3v2.3 MP3.** Reproduced.
  Setting the artist to "Tyler, The Creator" writes two artists, which v2.3 joins
  with "/". The next scan, here and on the server, shows "Tyler/The Creator". The
  song's matching key changes with it. On other formats it becomes two artists for
  other players (read). Fix: write what was typed as one value unless the song
  already had several.
- **UF-39 — Saving a cover in an album's folder deletes the old one first.**
  Reproduced. `TryWriteCoverFile` deletes `cover.*` and `folder.*`, then writes. If
  the write fails (a full disk), both are gone. Fix: write beside, rename, then
  delete.

## Later: confusing, or narrow

- **UF-40 — An edit from a device whose clock is ahead blocks later edits.**
  Reproduced with a date a year ahead: the server kept it and silently dropped every
  other device's. Fix: refuse a future date on the server, and date a new edit after
  the one it replaces.
- **UF-41 — Changing the cover of a half-downloaded album changes only the
  downloaded songs, and says nothing.** Reproduced (`AlbumArtEditor.cs:178`).
- **UF-43 — A move between drives can lose a song's history.** Reproduced. The copy
  is read in as a new song before the original goes, so plays, star and Date Added
  stay with the record of the old one.
- **UF-44 — A song the server refuses (its name is taken there) is never reported.**
  Reproduced. It is only logged, and stays on the one device.
- **UF-45 — A year or number typed as "1999-05-01" or "3/12" erases that tag in the
  file.** Reproduced for the year. `ParseUnsigned` reads it as 0.
- **UF-46 — Tag saves and file replacements do not share a lock.** Read.
  `TagFileSave` takes turns only with itself. An upload replacing a song
  (`LibraryIngest.Replace`), a move, or a fetched new version during a save is
  undone by the save's rename.
- **UF-47 — New files are not flushed to disk before replacing old ones.** Read.
  `TagFileSave`, `LibraryIngest` and `PeerMediaClient` rename without it;
  `AtomicJsonFile` flushes. A power cut can leave an empty song on some
  filesystems.
- **UF-48 — A server stopped in the middle of a replacement can hide a song.** Read.
  `LibraryIngest.cs:361` renames the old file to `.flower-replaced-…` first, and
  nothing restores or clears one left behind. A check before one overwriting
  rename, as the devices do, has no such gap.
- **UF-49 — A download is not checked to be a song.** Read. A page answered with 200
  is saved as the song (`LibraryDownloadService.cs:75`). Fetched new versions are
  checked (`Importer.CanRead`).
- **UF-50 — A device follows the server's path for a move without checking it.**
  Read. `ApplyMoves` (`LibrarySyncService.cs:547`) accepts `..`; downloads rebuild
  the path from safe parts.
- **UF-51 — *Delete Files…* deletes whatever is now at a removed song's path.** Read.
  A different song put there since is kept out of the library and then deleted for
  good.
- **UF-52 — An `.alac` file is accepted everywhere and never appears.** Reproduced:
  TagLib does not read that extension.

## Checked and found sound

The first by experiment; the rest by reading the code and its existing tests.

- Audio survives tag and cover writes. A 5,000-character title, lyrics and a 300 kB
  cover left the decoded audio identical in MP3, FLAC, AAC and ALAC M4A (with and
  without faststart), WAV, AIFF, Ogg Vorbis and Opus. APE and DSF were not tried.
- Uploads are checked against their hash, resume correctly and never overwrite a
  different library file. Interrupted downloads resume only the same version.
- A missing or empty library folder deletes nothing from the server.
- A damaged database or settings file is set aside, not overwritten.
- Two edits to the *same* tag settle on the newer one everywhere.
