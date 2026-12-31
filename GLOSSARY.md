# Flower

A music player whose devices play their own songs or pair with one owner's server.

## Language

**Song path format**:
The rule, built from a song's tags, that decides the folders and, optionally, the file name a song gets when Flower copies it into a library folder. It never moves songs already there. It has a *folder format* and an optional *file name format*.
_Avoid_: library structure, library dir scheme, import format

**Extras**:
The pictures and documents that came with an album, such as booklet pages, back cover, tray, disc and obi scans, as image files, PDFs or text files such as rip logs and `.nfo` notes. The album's cover file is not among them, nor is a cue sheet. Flower never edits an extra; it can only show it or delete it.
_Avoid_: booklet, scans, artwork, digital booklet

**Move**:
A song's file going to another place in its library folder. It stays the same song, with its history and playlists.
_Avoid_: relocate, refile
