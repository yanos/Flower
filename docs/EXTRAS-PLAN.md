# Album Extras Plan

> Development plan. Nothing here is built. For current usage and setup, see the
> [user guides](README.md).

Goal: show an album's extras, meaning the booklet and disc scans, PDFs and rip
notes that came with it, inside Flower on every platform. Listeners see them
for a server's albums too. See **Extras** in `GLOSSARY.md`.

Out of scope: editing an extra (rotating, cropping, removing a page), making an
extra the album's cover, Save/Share/Open in another app, extras in Now Playing,
and downloading extras with an album for offline use.

| Phase | What | Blocked by |
|---|---|---|
| 1 | A `cover.*` above disc folders | nothing |
| 2 | Extras found by the scan, the viewer, local files on desktop | 1 (shares the folder rule) |
| 3 | Extras from the server: catalog, route, cache, browser, phones | 2 |
| 4 | Ingest carries extras | 3 |

## What is already there

- No album folder. An album is songs grouped by album artist and album
  (`CatalogIdentity.AlbumId`). Folder questions are answered per song from
  `Path.GetDirectoryName`, as `LocalAlbumArtReader.FirstFor` does for covers.
- `LocalAlbumArtReader.IsCoverFile` names the cover file (`cover.*`,
  `folder.*`), and `ImageMimeTypes` lists the image kinds Flower reads.
- The scanner (`Importer.ScannableFiles`) and `LibraryFolderWatcher.Note` drop
  every file that is not audio, so nothing today notices an image or a PDF.
- The server serves only a song's own file (`/stream`, `/download`) and cover
  art by id (`CoverArtCache`). No route takes a path.
- Ingest accepts only importable files (`LibraryIngest.ResolveTarget`), and
  downloads fetch only audio (`LibraryDownloadService`).
- `ArtworkViewer` is a full-screen overlay with previous/next by arrows, swipe
  and keys, but only in `OffersChoice` mode, and no zoom.
- `FileTrash` moves a file to the platform's trash on macOS, Windows, Linux
  and the server; phones delete outright.

## What counts as an extra

- **Kinds:** the image kinds of `LocalAlbumArtReader.ImageMimeTypes`, `.pdf`,
  and `.txt`, `.nfo`, `.log`. Not `.cue`, and not the cover file
  (`IsCoverFile`).
- **An album's folders:** each song's own folder, and every subfolder beneath it
  that holds no songs, at any depth. When a song's folder is a disc folder
  (`CD1`, `CD 2`, `Disc 1`, `Disk2`, case-insensitive, optionally followed by
  a title), its parent counts too, with the parent's other subfolders that
  hold no songs.
- **Shared folders:** a folder whose songs belong to more than one album gives
  extras to none of them, so a stray PDF in a "Singles" folder is nobody's.
- **Order:** PDFs, then images, then text files. Within a kind, the album's own
  folder first, then subfolders alphabetically, with names in natural order
  (`2.jpg` before `10.jpg`).

One class in `Flower.Core` owns this rule, given an album's song paths and a
way to list a folder, so that the scanner, the watcher and the server all ask
it, and it can be unit tested on a fake folder tree.

## Phase 1: the cover above disc folders

`LocalAlbumArtReader.FirstFor` looks for `cover.*` only in each song's own
folder, so a cover in `Album/` above `Album/CD1/` is never found. Use the disc
folder rule above: after a disc folder, check its parent. `CoverArtCache`'s
`consulted` list must include the parent folder, so that adding a cover there
refreshes the cache.

## Phase 2: finding extras and showing local ones

**Scan.** The scan records each album's extras: relative path, kind, size and
modification time. They live in `flower.db` as a new table, added by a
migration. The scanner already lists every folder it walks; it keeps the
non-audio files it currently throws away instead of dropping them.

**Watching.** `LibraryFolderWatcher` treats a change to an extra's kind in a
folder holding songs, or in a song-free subfolder of one, as "refresh this
album's extras". That lists folders but reads no tags, and never starts a full
pass.

**Menu.** **Show Extras…** in the song and album context menus (desktop,
browser) and the phone's song and album action sheets. It is shown only when
the album has extras, and for a multiple selection only when every selected
song is from that one album.

**Viewer.** `ArtworkViewer` grows, or a sibling built from it, into one
sequence of pages:

- the position ("3 / 12"), the file name (`Scans/Booklet 04.jpg`), and for a
  PDF the page within it ("page 2 of 8");
- previous/next by arrows, swipe and arrow keys; Close and Escape;
- zoom: pinch and pan on phones; scroll or trackpad zoom and double-click or
  double-tap to fit elsewhere. A zoomed PDF page is drawn again at the new
  scale, so small print stays sharp;
- text files in a monospaced font, decoded by BOM, then UTF-8, then code page
  437 for `.nfo` and anything that fails UTF-8;
- **Delete** (below).

Paging, ordering and the current position belong in a view model, tested in
`Flower.Tests`; only gestures stay in the view.

**PDF pages.** Behind one interface in `Flower`, one implementation per head:

| Head | Engine |
|---|---|
| macOS, iOS | PDFKit (shared Apple code); iOS stays on 15.0 |
| Android | `android.graphics.pdf.PdfRenderer` |
| Windows, Linux (`Flower.Desktop`, also on a Mac) | PDFium: `bblanchon.PDFium.*` natives with our own P/Invoke (about a dozen calls) |
| Browser | none: a PDF opens in a new browser tab |

PDFium calls go through one process-wide lock (`fpdfview.h`: no API is thread
safe). PDFium is loaded from a file (`FPDF_LoadDocument` or
`FPDF_LoadCustomDocument`), never all of it in memory, and pages are drawn one
at a time. `PDFtoImage` is not usable: from 5.3.0 it needs SkiaSharp 4, and
Avalonia pins 3.119.

## Phase 3: extras from the server

**The server never draws or converts anything.** It sends the files as they
are, and every PDF is parsed on a device, never in the server process.

- **Catalog:** the album data the server sends carries the extras list as an
  optional field. Devices show **Show Extras…** only for a server that
  advertises the capability (`docs/API.md`).
- **Route:** `GET /api/flower/v1/extra?album=<id>&n=<index>`, with the device
  signature or a stream ticket for the browser. Never a path. The server
  resolves the album's current list, checks that the file is still under a
  library folder and still an extra, and sends it with range support.
- **Budget:** counted against the same budget as song downloads, not cover
  art, so a booklet cannot starve playback (`docs/CITED-DECISIONS.md` #2b).
- **Who sees what:** every listener sees every album's extras, like the songs
  themselves. Record this in `SECURITY.md`.
- **Devices:** a file is fetched whole, with progress, into an extras cache
  separate from `AlbumArtCache`, capped at 250 MB and evicting the least
  recently opened first. Albums a device downloaded still fetch their extras
  from the server; downloads stay audio-only.
- **Browser:** images and text files open in Flower's viewer; a PDF opens in a
  new tab from the same route.
- **Android:** extras come from the server and from Flower's own folder only.
  Flower never asks for broad storage or photo access to read files beside
  MediaStore's songs.

## Deleting an extra

- **Who:** anyone, for extras in files their own device holds (an unpaired
  desktop, a phone's own folder). For a server's extras, only an
  administrator's device; listeners never see Delete.
- **What:** always after a confirmation naming the file ("Move `Booklet.pdf`
  (8 pages) to the Trash?"). A PDF goes whole. On computers and the server the
  file goes to the trash through `FileTrash`; on phones it is deleted, and the
  confirmation says so. The viewer moves to the next page, or closes after the
  last extra; the album's list and the cache entry are updated.
- **A mirrored album:** Delete in Flower on an administrator's device that
  uploaded the album removes the extra both locally and on the server, through
  a new admin route. Deleting the file in Finder does not reach the server
  (phase 4). As with songs, taking something off the server is done in Flower,
  never inferred from a missing file.

## Phase 4: ingest carries extras

- When an administrator's device uploads an album, its extras go too, into the
  album's server folder (the song path format's folder) with their own
  subfolders kept (`Scans/01.jpg`).
- A new or changed extra goes up. An extra that vanishes from the device stays
  on the server, the rule the Music.app source already follows
  (`SYNC-PLAN.md`, "A paired device has two sources of files, and no folders").
- When a move on the server takes the last songs out of a folder, its extras
  move with them rather than staying behind with no songs.
- `LibraryIngest.ResolveTarget` accepts an extra's kinds only for these
  uploads, with the same path rules.

## Docs to update

- `API.md`: the catalog field, the capability, the extra route and the admin
  delete route.
- `SECURITY.md`: what the server sends to listeners, and why it never opens a
  PDF.
- `GETTING-STARTED.md` and `MANAGING-SONGS.md`: **Show Extras…**, where Flower
  looks, deleting.
- `GLOSSARY.md` already has **Extras**.

## Tests

Model-first, in `Flower.Tests` unless noted:

- the folder rule on a fake tree: disc folders, nested scan folders, a shared
  folder, cover and cue files left out, ordering;
- the scan's and the watcher's extras updates;
- text decoding: UTF-16 with BOM, UTF-8, code page 437;
- the viewer model's paging, position, and delete moving or closing;
- server (`Flower.Server.Tests`): the route refuses an index out of range, a
  file no longer an extra, and a file outside the library folders; a listener
  cannot delete; the catalog carries the list;
- a PDF page drawn by each engine, in the suites that run on that platform.
