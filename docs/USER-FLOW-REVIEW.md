# User-flow review

Bugs a person using Flower would hit: data lost, the wrong thing done, a dead
end, or behaviour that misleads. The `user-flow-review` skill finds them and
keeps this list; `/release` treats every open **P0** here as blocking the tag.

**Status:** UF-63 open, not P0. From two audits: `f0372e98` on 2026-11-29 (file
sync, tag and cover editing, changes from several sources, local against
downloaded songs, conflicts, file corruption) and `afd064a6` on 2026-12-02 (the
same areas again, plus removal and restoring, pairing and unpairing, downloads,
and interrupted work). The second found UF-46, UF-48 and UF-51 to be P0 and added
UF-53 to UF-59; UF-60 to UF-62 came up while fixing those, and UF-63 while fixing
UF-40. Every other finding is fixed.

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

## Later: confusing, or narrow

- **UF-63 — A cover changed on a device whose clock is ahead beats later
  changes.** Read (`TrackArtwork.cs:39`). UF-40's fix for tags, not yet made for
  artwork: the server takes `editedAt` as sent, so a cover dated in its future
  wins over one changed after it arrived by a device that had not synced. Fix:
  the same as for tags, dating it the server's now and telling the sender.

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
