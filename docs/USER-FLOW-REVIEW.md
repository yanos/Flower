# User-flow review

Bugs a person using Flower would hit: data lost, the wrong thing done, a dead
end, or behaviour that misleads. The `user-flow-review` skill finds them and
keeps this list; `/release` treats every open **P0** here as blocking the tag.

**Status:** UF-40, UF-41 and UF-43 to UF-52 open, none of them P0, from an
audit of `f0372e98` on 2026-11-29. It covered file sync, tag and cover editing, changes from several sources, local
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

Each fix should bring its reproduction back as a regression test, most of them in
`LibraryMirrorScenarioTests`.

## Not checked

- The real UI, Windows, Linux and phones.
- APE and DSF files.
- Playlist sync, which had its own review (`PLAYLIST-SYNC-PLAN.md`).

## Later: confusing, or narrow

- **UF-40 — An edit from a device whose clock is ahead beats edits made before it
  is heard of.** An edit is dated after the one it replaces, so one made once the
  early one has arrived wins; one made on a device that had not synced is still
  dropped. Fix: refuse a future date on the server, and tell the sender what it was
  dated instead.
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
- **UF-48 — Flower stopped in the middle of a replacement can hide a song.** Read.
  `SongFileReplacer.Replace`, on the server and on devices alike, renames the old file
  to `.flower-replaced-…` before the new one is in place, and nothing restores or
  clears one left behind. The name says nothing about the song it was. On an owner's
  device the song also looks deleted, so the next sync can take it out of the
  server's library. Fix: name the file after its song, and have the walk that clears
  `.flower-save-…` copies put it back where the song is missing.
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
