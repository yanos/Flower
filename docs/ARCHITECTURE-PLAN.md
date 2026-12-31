# Architecture Plan

> Development plan. For current usage and setup, see the [user guides](README.md).

Eight places where one rule is spread over several callers, found by the
architecture review of December 2026. Each is designed, built and tried before
the next is designed, because each changes the code the next is about.

**Status (December 2026): the first is designed. Nothing is built.**

1. Moving a song's file and its library row together
2. The commit step of `Library`: memory, database, announcement
3. The rules for merging a song's state between device and server
4. Rescanning a device's library
5. A sync session as one sequence
6. What a device knows about its paired server
7. The desktop's song menu actions
8. Phone navigation

## 1. Moving a song's file

Five places move a song's file and then call `Library.MoveTrack`:
`LibrarySyncService.ApplyMoves`, `LibraryMirrorService.PutWhereServerFiled`,
`FlowerFolder.MoveLooseSongs`, `FlowerFolder.MoveDownloads` and
`LibraryIngest.MoveAsync`. None of them waits for a tag save.

Decided:

- Only moves of songs the library already has. Placing a new file is separate.
- The two suspected races (a tag save during a move; a removed song's row
  coming back) get failing tests before any restructuring.
- A move waits for a tag save of the same song to finish.
- Only the server moves a removed song's file out of the way to the trash.
- A device follows a rename that changes only upper and lower case.
- What happens when the name is taken stays as it is, chosen by each caller.
- The module is `SongFileMover`, in `Flower.Core` beside `SongFileReplacer`.
- A tag or cover save that waited for a move looks up the song's path again, so
  the edit follows the song.
- A move that waited checks again. If the song was removed, replaced or moved
  meanwhile, it touches nothing and says so.
- A target outside the folder the move was given is refused, for every caller.
- The rules are tested on `SongFileMover`. A caller's test goes only when one
  there covers the same behaviour; the scenario tests stay.

### To analyse further: when the name is taken

Kept as they are for now, not settled. Each caller does something different:

| Caller | When another file has the name |
|---|---|
| Following a move made on the server | Leaves the song where it is |
| Moving old downloads into Flower's folder | Leaves the song where it is |
| Filing a song where the server put it | Adds a number to the name |
| Moving loose songs into the server's folder | Adds a number, or keeps the existing file if the bytes are the same |
| The server, asked to move a song | Refuses |

To find out: whether these differences are wanted, and what a song left where it
is means for later moves. A device follows a move only while its copy is at the
same relative path as the server's, so one skipped move stops it following the
next.

The same goes for a move that fails. On Windows a playing song cannot be moved,
and following a server's move is not tried again, so that song stops following
the server too. Whether to retry belongs to the same analysis.
