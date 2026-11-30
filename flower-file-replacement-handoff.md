# Handoff: Flower file replacement (UF-26, SYNC-PLAN step 5)

Repo: `/Users/yanos/dev/Flower`, branch `master`, base commit `8538ff25`.
**Everything is uncommitted** (about 51 modified and 25 new files; see `git status` and `git diff`).
`docs/todo.txt` holds the user's own edit: leave it alone and out of any commit.

## Read first
- `CLAUDE.md` (repo) and the user's global `~/.claude/CLAUDE.md`: standing rules. Commit only when asked.
- `docs/SYNC-PLAN.md`, "Replacing a song's file with a better one" (around line 1302): design and status.
- `docs/MANAGING-SONGS.md`, "Replacing a file with a better one": user-facing behaviour.
- `docs/API.md`, upload section: the wire contract.
- `docs/USER-FLOW-REVIEW.md`: UF-26 was removed; UF-25 is annotated as partly fixed and still open.

## What is built
1. **Replacing files**: one song or a whole album, on device and server, with the old file set aside under Removed Songs.
   `SongFileReplacer`, `SongReplacementService`, `AudioProbe`, `AudioQuality`, `TagCarry`, `CustomFields`.
2. **Tags**: "Keep the song's tags and cover" is on by default and copies file to file, the exact date and custom fields included.
   ReplayGain stays the new file's. A comma never splits a name, anywhere; the user was explicit about that.
3. **Matching**: `AlbumFileMatcher`, `SongTitle`, `Assignment` (Hungarian). The user asked for no hard-coded words in any
   language: brackets, shared edition text, prefix then drift, typos, numbers never treated as spelling.
   In a throwaway simulation (3,000 replacements, 29,975 songs): 0 wrong, 8 matched though absent, 418 missed. It was
   partly tuned on those cases. The harness was deleted.
4. **The window** (`ReplaceFilesViewModel`, `ReplaceFilesView`, desktop dialog and phone sheet): always shown, fix a match,
   leave out or "Add to album" for unused files, "Remove from library" for a song with no file. Order: replace, add, remove.
   Defaults add and remove nothing.
5. **Match percentages** (latest request, "so we can debug the algo"): shown on every row and unused file, matched or not
   (`PairScore`, `AlbumFileMatcher.Explain`). Score out of 9; a pair needs 3, shown as 33%.
   Meant for debugging; nobody has decided whether it stays.

## State of verification
- Last passes: Flower.Tests 3102 (2 skipped), UI 404, Server 374, Decoding 98.
  Server and Decoding were **not** rerun after the percentages, nor were Desktop, Android, iOS and Web rebuilt; Mac and
  server were. All five heads built just before.
- The window was rendered at 620 and 390 px and looked right.
- **Not verified**: clicking through the real app, file pickers, Windows, a real phone, an older app opening the migrated
  database (schema step 22 adds `replaced_files`).
- No Flower server should be running; no scratch worktrees or throwaway tests should remain.

## Open question: awaiting the user's answer
A new app talking to an **old server** (code at `HEAD`, without these changes) is unsafe. Checked by running HEAD's
`LibraryIngest`: a same-format replacement deletes the old file permanently, ignores KeepTags and reports success; a
different format is refused, nothing lost. The server must be updated before pressing Replace on server songs. Local songs,
and opening the window then Cancel, are fine.

Offered fix, **not started, do not start without a yes**: send replacements to a new route an old server lacks, so it
refuses instead of deleting. It would touch `AdminEndpoints.cs` (`UploadsRoute`), `ServerAdminClient.BeginUploadAsync`,
`LibraryMirrorService` (both `UploadOneAsync` with `replaces`, and `SendChosenAsync` for a replacement),
`SimulatedFlowerServer`, endpoint tests, `docs/API.md`. `IsUpload` must cover the new path so the rate budget applies.
Note the mirror's automatic replacements use the same request, not only the Replace button.

Also not asked yet: committing.

## Suggested skills
- `user-flow-review`: before a release, or to re-check UF-25/UF-26 (an open P0 blocks `/release`).
- `mattpocock-skills:tdd`: if the user says yes to the new route.
- `mattpocock-skills:diagnosing-bugs`: if the user reports wrong matches from the percentages. Ask for the row text;
  add each case to `AlbumFileMatcherTests`.
- `code-review`: before committing, given the size of the diff.
- `run`: only if asked to launch the app. Use scratch data (see memory `feedback_scratch_desktop_app.md`); synthetic
  clicks are blocked on this Mac.

## Practical notes
- Throwaway servers: scratch `--Flower:DataDirectory`, iTunes options off, `--pairing-code` last, then kill and check
  (`CLAUDE.md`, "Throwaway servers").
- The user's answers so far favour short, plain explanations with what was and was not checked.
- Don't spawn subagents unless asked; they/them pronouns.
