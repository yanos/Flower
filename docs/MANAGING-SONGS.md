# Managing songs

How to add, edit, move, remove and restore songs. Some steps depend on whether you use Flower locally or connect to a server.

[Add music](#adding-songs) · [Delete a download](#deleting-a-copy-vs-removing-a-song) · [Remove or restore](#removing-songs) · [Edit tags and covers](#editing-tags-and-covers) · [Move or replace files](#renaming-and-moving-files)

## Local files and server access

| How you use Flower | What you can change |
|---|---|
| **Local only** (not paired) | Your files and library |
| **Server administrator** | Your files, the shared server library, and server settings—changes can affect everyone |
| **Listener** | Your own files and playlists; server songs are read-only |

The server owner grants administrator access when pairing a device. Below, **owner's device** means a paired administrator device.

## Adding songs

### On a computer

| Setup | How to add music |
|---|---|
| **Local only** | Drag songs into Flower. They're copied to `Music/Flower/Local`; the originals remain in place. |
| **Owner's device** | Drag songs into Flower. They're copied to `Music/Flower/Servers/<server name>` and uploaded to the server. |
| **Listener's device** | Drag songs into Flower. They're stored in `Music/Flower/Servers/<server name>` and not uploaded. |

Flower detects new songs in its music folders automatically. On desktop, add songs by dragging files or folders into the window, or with **File > Import…** (on Windows and Linux, **Import Files…** or **Import Folder…**). On an owner's device, songs added this way are uploaded straight away; a file added or changed outside Flower is uploaded once it has stayed unchanged for 30 seconds.

A copied song goes into a folder named for its album artist, inside one named for its album, and keeps its file name. To change this on a computer that isn't paired, go to **Settings → Library → Added songs**:

- **Folders** is a format such as `{Album Artist}/{Album}`. Each `/` starts a new folder. Leave it empty to put songs directly in the library folder.
- **Rename songs from their tags** names each file from a second format, `[{Disc}-][{Track} ]{Title}` by default.

A format can use these tags: `{Album Artist}`, `{Artist}`, `{Album}`, `{Title}`, `{Track}`, `{Disc}`, `{Year}`, `{Genre}` and `{Composer}`. Text in square brackets is left out when a tag inside it is empty, so `[{Year} - ]{Album}` gives `Pastel Blues` for a song with no year. `{Disc}` is empty unless the album has more than one disc. A missing artist, album, year, genre or composer outside brackets becomes `Unknown Artist`, `Unknown Album` and so on; a missing title keeps the file's own name. Characters that Windows, macOS or Linux doesn't allow in a name become `_`, so the same path works on every device; this also applies to a file name that is kept. Settings shows an example path as you type. Songs already in the library are not moved or renamed.

While paired, the server decides where added songs go, for owners and listeners alike. The computer's own formats come back after unpairing. A server owner changes the server's in its **Library** settings. On an owner's device, the server files each uploaded song by its formats, and the copy on the computer moves to the same place.

### Where Flower keeps songs

On a computer, Flower keeps the songs it is given in `Music/Flower`:

- **`Local`** is a library folder for your own songs. A new install starts with it. You can add other folders beside it in **Settings → Library**, or remove it. While it is listed, songs you add to an unpaired computer are copied into it.
- **`Servers/<server name>`** holds one server's songs: your downloads, and the songs you add while paired. Each server you pair with gets its own folder.

Flower never moves songs between these folders:

- **Pairing as an owner** uploads the songs in `Local`. Once the server has a song, it stays in `Local`. Deleting it there frees the space and leaves the song on the server.
- **Unpairing** keeps the server's folder as a library folder, so the songs you downloaded stay in your library. They are yours from then on: deleting one deletes the song. Songs you only streamed leave the library.
- **Pairing with the same server again** finds its folder, so nothing is downloaded twice.
- **Pairing with a different server** as an owner asks before uploading another server's folder to it. Without a yes, those songs stay on this computer.

**Settings → Library** lists every folder Flower scans. While paired, the list cannot be changed.

Flower offers to import **Music.app** on first launch. On an owner's device, **Settings → Library → Add songs from Music.app** also uploads any songs missing from the server.

### On a phone

| Device | How to add music |
|---|---|
| iPhone / iPad | In Finder (iTunes on Windows), select your device → **Files** and drag songs into **Flower**. Or copy files into **On My iPhone → Flower** in the Files app. |
| Android | Allow music access when prompted; Flower reads your phone's music library. |

### From a server

Songs from a paired server appear automatically. To keep offline copies in an installed app, use **Download** or **Download Album** from a song, album, or playlist menu.

Owners can also copy files into the server's music folder. Local changes usually appear within seconds; changes on network drives can take up to five minutes. See [Self-hosting](SELF-HOSTING.md#adding-music-to-the-servers-folder).

## Deleting a copy vs removing a song

These commands have different effects:

| Action | Result |
|---|---|
| **Delete Local File** | Removes the copy on this device. If the server still has it, you can stream or download it again. |
| **Remove from Library** | Removes the song from the library and playlists. The file remains unless you also choose to delete it. Not offered on a song in a playlist you made, where **Remove from Playlist** is; use the album or the Songs list instead. |
| **Remove from Playlist** | Removes it from that playlist only. |

If **Delete Local File** would remove your only copy, Flower warns you first. Deleted files go to the Trash on computers; **phone deletions are permanent**.

Songs temporarily unavailable from a server remain in your playlists until they're available again.

## Removing songs

### With “Remove from Library”

| Setup | What happens |
|---|---|
| Local only | The song disappears from your library, including after a rescan. To remove the file too, select **Also move the files to the Trash**. |
| Owner's device | Removing a server song **removes it for everyone**. To delete the files too, select **Also delete the files, here and on the server**. |
| Listener's device | You can remove your own songs; only an administrator can remove server songs. |

### By deleting a file outside Flower

| File location | What happens |
|---|---|
| Local-only device | The song disappears on the next scan. Its history returns if the file comes back. |
| Owner's device: `Local`, the server's folder, or Music.app | Only this device's copy disappears; the song stays on the server. |
| Owner's device: an older library folder retained from before pairing | **The song is removed from the server for everyone.** Other independently owned files stay on disk; downloaded copies are removed. |
| Listener's device | Only the local copy disappears. |

Flower treats a missing or empty library folder as a disconnected drive instead of immediately removing its songs. Back up your music before moving large numbers of files.

### Removed songs: undo or clean up

On a computer, select the server in the sidebar: administrators have a **Removed songs** tab for the server and this computer, and listeners see this computer's own below. On a computer that isn't paired, they are in **Settings → Library**. Phones don't show them.

- **Restore** brings back the song, play history, and playlist entries. Restoring a server song affects everyone.
- The old files of songs you replaced are listed here too. Restoring one puts it back in place of the new file, which is then listed instead. **Restore all** leaves them alone.
- **Delete files…** permanently deletes remaining files, replaced ones included, after confirmation. Until then they take up space. A different file saved under a removed song's name, such as a new rip, is a new song: the next scan adds it, and Delete files leaves it alone.
- On a local-only computer, dragging a removed file back into Flower also restores it.

## Changing songs

### Editing tags and covers

Open **Track Info** from a song menu, or press `Cmd/Ctrl+I` on desktop. Edit the title, artist, album, other metadata, or cover art. Changes are written to the music file.

| Setup | Where edits apply |
|---|---|
| Local only | Your local file |
| Owner's device | The server and other paired devices, including downloaded copies. You can edit streamed songs; the latest edit of each field wins. |
| Listener's device | Your own files only |

- A comma in an artist, album artist or composer is part of the name: what you type is saved as one name. A file that already holds several keeps them until you edit that field.
- Artwork is stored in songs by default. Turn on **Save covers in the album's folder** to save a separate image instead.
- **Find online** looks for artwork. You can adjust search words without changing song information. Step through the covers with the arrows, a swipe or the `←` `→` keys; `Enter` takes one.
- **Paste** takes a copied image, a copied image file, or the path or web link of one.
- On desktop, you can drop an image onto the cover at the top of Track Info or onto the **Artwork** tab.
- A new or removed cover is written when you save, like the other fields. Closing Track Info without saving leaves the files unchanged.
- If some files couldn't be changed, Track Info stays open and names them. Flower doesn't change a damaged file; use **Replace File…** to swap in a good copy, then save again.
- You can't edit tags in the browser player yet.

### Editing in another program

Flower detects changed tags on its next scan. On an owner's device, the edited file replaces the server's copy and copies on other devices, downloads included: a song in Flower's folder retagged there is sent too. A listener's separately added files are never replaced by the owner's edits.

A file retagged or replaced in the server's own music folder reaches downloaded copies once the server has scanned it. If it has new tags and its audio was swapped for a recording of exactly the same length, bitrate and format, only the tags follow; use **Replace File…** for the audio.

If the audio changed too, the server's old file is kept under **Removed Songs**. The server refuses a file that looks cut short, and Flower tells you so; it keeps its own file when yours is lower quality. In both cases tags changed outside Flower in that file stay on your device.

### Renaming and moving files

Editing a song in Flower **does not rename its file**.

| Change outside Flower | Result |
|---|---|
| Move or rename a file without changing its tags | Play history and playlists stay linked. Moves on an owner's device also sync to the server. |
| Move a file and change its title, artist, or album at the same time | Flower may see it as a new song, breaking the link to its history and creating a duplicate on a server. |
| Rename a file without title, artist, or album tags | Flower treats it as a new song. |

To keep the song's history, move the file, wait until Flower shows it in its new place (usually within seconds on a local disk; restarting Flower also scans), and *then* edit its tags. Music.app's *Keep Music Media folder organised* can perform both changes together, so be careful when editing there.

### Replacing a file with a better one

Use **Replace File…** in a song's menu or on Track Info's **File** tab, or **Replace Album Files…** in an album's menu. Choose the new files; they can be another format, such as FLAC in place of MP3. Flower warns you about a file that is worse, damaged, or a different length, and replaces it anyway if you confirm.

For an album, Flower matches files to songs by title, track number and length. It allows for typos and for what an edition adds to its titles, such as “(Remastered)”. Nothing changes until you confirm, and before that you can:

- **Change a match:** choose another file for the song, or **Keep the current file**. A file whose title differs from the song's is pointed out.
- **Leave out or add a new file:** files no song uses are listed under **Files not used** and left out. Select **Add to album** to add one as a new song in the album's folder. With **Keep the songs' tags and covers** on, it takes the album's name and album artist.
- **Keep or remove an old song:** a song with no new file keeps the one it has. Choose **Remove from library** to remove it, as under [Removing songs](#removing-songs). On a phone, the file of a song that isn't on a server is deleted.

The song keeps its play history, star, **Date Added** and playlists. With **Keep the songs' tags and covers** on (the default), only the audio comes from the new files: titles, artists, lyrics, covers and the rest are copied from the old ones. Turn it off to use the tags and covers in the new files instead. Fields other programs add are copied too where the new file has none by that name. ReplayGain always comes from the new file.

| Setup | What happens |
|---|---|
| Local only | Your file is replaced. On a computer the old one is kept under **Removed Songs**; on a phone it is deleted. |
| Owner's device | The server's file is replaced, even for a song you only stream, and every device with a copy downloads the new one. The server keeps the old file under **Removed Songs**. |
| Listener's device | Your own files only. |

You can also put the better file in a scanned folder yourself and delete the old one before the next scan. Flower takes it for a replacement when the title, artist and album match and the length is within two seconds. A lower-quality file swapped in this way stays on that device and is never sent to the server.

A copy inside Music.app's folder is not changed to another format.

**By default, automatic uploads and replacement downloads wait until you're home.** Enable **Transfer songs on any network** (**Transfer songs away from home** on a phone) to allow them over remote or cellular connections. Tag edits, artwork, moves, and removals sync on any connection. Streaming and manual downloads already work remotely.

## Duplicate songs

Flower flags songs with the same **title, artist, album, and duration to the second**. Select **Show Duplicates** in the banner to compare file paths and remove unwanted copies.

While duplicates exist, the **Duplicates** page appears in the desktop sidebar or phone **Home** menu. It's available to local-only and administrator devices, not listeners.

## How Flower recognises a song

Flower first checks the file path. For a moved file or a match against the server, it compares **title, artist, album, and duration to the second**. File format, artwork, genre, and year don't affect the match.

Copies in different folders can remain separate library entries. Flower also keeps records of removed songs, so a returning file may recover its original **Date Added**, play counts, star rating, and playlist entries. On administrator devices, plays and stars sync; **Date Added** uses the earliest known date.
