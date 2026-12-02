# User-flow review

Bugs a person using Flower would hit: data lost, the wrong thing done, a dead
end, or behaviour that misleads. The `user-flow-review` skill finds them and
keeps this list; `/release` treats every open **P0** here as blocking the tag.

**Status:** UF-40, UF-41, UF-43 to UF-45, UF-47, UF-49, UF-50, UF-52 and UF-57
to UF-62 open, none of them P0. From two audits: `f0372e98` on 2026-11-29 (file
sync, tag and cover editing, changes from several sources, local against
downloaded songs, conflicts, file corruption) and `afd064a6` on 2026-12-02 (the
same areas again, plus removal and restoring, pairing and unpairing, downloads,
and interrupted work). The second found UF-46, UF-48 and UF-51 to be P0 and
added UF-53 to UF-59; those P0s (UF-46, UF-48, UF-51, UF-53 to UF-56) are fixed.
UF-60 to UF-62 came up while fixing them.

Severities are the ones in `.claude/skills/release/REVIEW.md`. **Reproduced**
means a throwaway test against an export of the audited commit went red on the
bug, with real files, real scans and real sync against `SimulatedFlowerServer`,
whose ingest, tag and cover writes are the server's own code (its HTTP surface
skips the production trust gate). **Read** means the finding comes from tracing
the code. No finding was checked through the real UI, or on Windows, Linux or a
phone. Line numbers are as of `afd064a6`.

An id is never reused. A fixed finding leaves this list, and its commit records
the fix.

Each fix should bring its reproduction back as a regression test, most of them in
`LibraryMirrorScenarioTests`.

## Not checked

- The real UI, Windows, Linux and phones, and displayed feedback in general.
- Live Music.app integration and a phone reinstall.
- A real disk filling up, a real unmount, a power cut, and a process killed
  between two file operations. A missing drive was modelled by renaming its
  folder, a move between drives by a copy and a delete.
- APE and DSF files, native playback, output device changes and phone audio
  interruptions.
- A Docker deployment, remote transport changes and an installer or update cycle.
- Playlist sync, which had its own review (`PLAYLIST-SYNC-PLAN.md`).

## Fix now

- **UF-43 — A move between drives can lose a song's history.** Reproduced
  (`Library.cs:605`). Finder copies before it deletes, so a scan in between reads
  the copy in as a new song: no plays, no star, a new Date Added, and a playlist
  entry can follow the copy. The history stays on the record of the old one
  rather than being destroyed. Fix: when the original goes, join it to a copy that
  arrived while it was still there.
- **UF-44 — A song the server refuses (its name is taken there) is never
  reported.** Reproduced (`LibraryMirrorService.cs:991`). It is only logged, and the
  unchanged file is not offered again, so it stays on the one device. Fix: show the
  refusal, and a way out of it.
- **UF-45 — A year or number typed as "1999-05-01" or "3/12" erases that tag in the
  file.** Reproduced for the year (`TrackTags.cs:253`). `ParseUnsigned` reads it as
  0. Fix: refuse what is not a number before saving.
- **UF-49 — A download is not checked to be a song.** Reproduced
  (`LibraryDownloadService.cs:75`). A page answered with 200, from a proxy or a
  captive portal, is saved as the song, and downloading again answers that it is
  already downloaded. Fetched new versions are checked (`Importer.CanRead`).
- **UF-50 — A device follows the server's path for a move without checking it.**
  Reproduced (`LibrarySyncService.cs:597`). A path with `..` moves a downloaded
  file out of Flower's folder; no overwrite was shown. Downloads rebuild the path
  from safe parts, and moves should too.
- **UF-57 — Two tag edits of one song at once can leave the file and the library
  disagreeing.** Reproduced (`TrackTags.cs:315`, `TrackTags.cs:332`,
  `Library.cs:3465`). An older multi-song edit writes its first song and stalls on
  the second; a newer edit of the first song finishes; the older one then records
  its title and date. The file says "Newer", the library "Older", and both
  requests succeeded. Fix: check the dates again when the delayed result is
  applied.
- **UF-58 — Restoring a replaced file while its drive is away forgets it.**
  Reproduced (`SongFileReplacer.cs:211`). The file is not found, so Restore reports
  success and drops the record. With the drive back, the old file sits in
  `.flower-replaced` with nothing in Removed Songs to put it back from. Fix: say
  the file cannot be reached, and keep the record.
- **UF-59 — Restoring a removed song does not bring back its playlist entries.**
  Reproduced (`Library.cs:1119`, `LocalSettingsBackend.cs:163`). The song returns
  with its id and plays, but removal deleted its playlist rows and nothing kept
  them. `MANAGING-SONGS.md` says Restore brings them back. Fix: keep the entries,
  with their ids and places, on the removed song's record.
- **UF-60 — Another file put at a removed song's path never appears.** Read, while
  fixing UF-51. Exclusions are by path, so a new rip saved where a removed song
  was kept on disk is left out of every scan. *Delete Files…* no longer deletes it,
  but only Restore shows it, and Restore brings the old song's identity with it.
  Fix: a file whose stamp differs from the one recorded at removal
  (`ExcludedPath.FileStamp`) is a new file, not the excluded one.

## Later: confusing, or narrow

- **UF-40 — An edit from a device whose clock is ahead beats edits made before it
  is heard of.** Reproduced (`TrackTags.cs:315`). An edit is dated after the one it
  replaces, so one made once the early one has arrived wins; one made on a device
  that had not synced is still dropped. Fix: refuse a future date on the server,
  and tell the sender what it was dated instead.
- **UF-41 — Changing the cover of a half-downloaded album changes only the
  downloaded songs, and says nothing.** Reproduced (`AlbumArtEditor.cs:178`).
- **UF-47 — New files are not flushed to disk before replacing old ones.** Read.
  `TagFileSave`, `LibraryIngest` and `PeerMediaClient` rename without it;
  `AtomicJsonFile` flushes. A power cut can leave an empty song on some
  filesystems. Not tried: nothing cut the power or modelled a filesystem's write
  ordering.
- **UF-52 — An `.alac` file is accepted everywhere and never appears.** Reproduced
  (`Importer.cs:171`): TagLib does not read that extension, though the same bytes
  named `.m4a` import.
- **UF-61 — A song removed before the UF-51 fix cannot be deleted from Flower.**
  Read. Exclusions recorded before schema step 25 have no file stamp, so *Delete
  Files…* leaves their files alone and reports them as not deleted. They can still
  be restored, or deleted by hand.
- **UF-62 — A replacement stopped after its swap leaves the old file hidden beside
  the song.** Read. Since the UF-48 fix the song's path always holds a whole file,
  but a process stopped between the swap and setting the old file aside leaves a
  `.flower-replaced-…` copy that nothing lists or clears. It costs disk space, not
  a song. Fix: have the walk that clears `.flower-save-…` copies set it aside.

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
- A change to a downloaded copy is never sent to the server, so the server's next
  version replaces it, during a download or after. A download is the server's
  copy; only an owner's own file is protected (UF-54).
