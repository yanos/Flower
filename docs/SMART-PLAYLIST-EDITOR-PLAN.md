# Smart playlist editor

Designed, not built. A page for the desktop app and the browser that replaces
the smart playlist window. The phone keeps its sheet, and the rule format and
sync don't change. The mockups are in `.impeccable/mocks/smart-playlist/`
(local only): `1-empty.html` and `2-genre.html`.

## Why

The window is a form. Values are typed without seeing what the library holds,
so a rule can name a genre no song has. Nothing shows what the playlist will be
like until it is written. People usually arrive with a loose idea, and the form
asks for a field, an operator and a value.

In the browser the window probably doesn't open at all:
`OnSmartPlaylistEditorRequested` (`MainView.axaml.cs`) falls back to
`Window.Show()`, and a browser has no windows. This comes from reading the
code; it has not been run.

## The page

From top to bottom: the name, with Cancel and Create playlist (Save when
editing); the line; its menu; then the rules so far beside the matching songs.
On a narrow window the songs move below the rules.

### The line

- It holds only the rule being added. Accepted rules are listed under "So far"
  and nowhere else.
- It has no placeholder and no prompts such as "Which genre?". The page opens
  with the caret in it and the menu below. Screen readers get an accessible
  name for it.
- Typing filters field names, the library's values and everyday words: "old"
  offers Year, "forgotten" offers Last Played. Text that matches nothing offers
  "Title contains ..." above the full menu.

### The menu

- Empty, it lists all 28 fields with an example each. There are no group
  titles; a gap separates related fields.
- Choosing a field lists the library's values for it, each with the number of
  songs that would match along with the rules so far. Operators sit above the
  list, and "All rules" goes back.
- Songs without a value are counted in their own row ("No genre 9,486"), which
  adds an "is empty" rule. Only text and date fields have that operator, so
  number and duration fields don't show the row.
- Pointing at a value, or moving to it with the arrow keys, previews its songs,
  albums and covers. Enter or the Add button adds the rule.
- A field with no data in the library is dimmed and says so. In the owner's
  library no song has a key and 23 of 16,320 have a BPM.
- Free text, numbers, lengths, dates and yes or no keep an input suited to
  each. A value that can't be read shows its error there and can't be added.

### So far

- Each rule is a sentence whose parts can be changed, with a song count and a
  way to remove it.
- Below the rules: match all or any, the limit and its order, and whether the
  playlist is kept up to date.
- Counts in the menu follow the match mode. With "any", a value's count is the
  songs it matches by itself.
- The limit doesn't affect counts in the menu, only the list of songs.

### Start from a record

Choosing one or more albums suggests rules from what they have in common. A
suggestion is on when every record shares it. Rules about listening history are
offered but off. Only the rules are saved, not the records.

### States

| State | What shows |
|---|---|
| Nothing added | The open menu; Create playlist is disabled |
| Records with nothing in common | A short message, and the menu |
| No songs match | A count of zero, with the rules still editable; it can be saved |
| A rule still in the line | Create playlist doesn't add it silently; it asks to add or clear it |
| Many rules | The rules scroll with the page and the line stays short |
| Leaving with unsaved changes | Asks first, as Settings does (`SettingsPageViewModel.MayLeave`) |

A new playlist joins the library only when it is created, as now.

## Limits

- A playlist has one match mode and there is no "is any of" operator, so "Jazz
  or Blues" can't be combined with rules that must all match. That needs a
  change to the rule format and is left out.
- Offering a Vibe Playlist when the text matches no rule is an idea for later.

## Building it

1. **Value counts** (`Flower.Core`). Given the rules so far and a field, return
   its values with counts, and the number of songs with none. Work out which
   songs count once, then group them in one pass, rather than evaluating the
   playlist per value. Group text as the evaluator compares it
   (`SearchText.Fold`), or a count will differ from the rule it adds. Run off
   the UI thread and drop overtaken passes, as `PreviewTracks` does.
2. **Typed matching.** A class that turns text into ranked fields, values and
   everyday words, with no UI in it.
3. **View model.** A new one for the line and its menu, over
   `SmartPlaylistEditorViewModel`, which keeps the rules, preview, validation
   and saving. It must allow an editor with no rules: today it always adds a
   blank row and won't remove the last one, and the phone depends on both.
4. **The page**, hosted and left the way Settings is, with Back and Forward.
   It needs its own view, because the phone's sheet hosts
   `SmartPlaylistEditorView`. `SmartPlaylistEditorWindow` goes away. Use the
   app's palette: the window's checkboxes are stock blue.
5. **Start from a record**: a class that finds what albums share, then its
   picker.
6. **Check it running** on the desktop and in the browser, in light and dark,
   and update `GETTING-STARTED.md` if its label changes.

Steps 1, 2, 3 and 5 are tested in `Flower.Tests`
(`Playlists/Smart/`), leaving and navigation in `Flower.Tests.UI`.
