---
name: Flower
description: A warm, quiet music player where the covers bring the colour.
colors:
  velvet: "#D4405A"
  velvet-deep: "#B8304B"
  ink: "#1D1A19"
  ink-soft: "#4A4240"
  muted: "#645B58"
  faint: "#B3A9A5"
  paper: "#FBF8F6"
  surface: "#FFFFFF"
  linen: "#F3EEEB"
  hover: "#EFE9E6"
  selected: "#E6DED9"
  border-control: "#D9CDC8"
  control-slider: "#3B3432"
  control-off: "#CFC5C0"
  danger: "#8E1C30"
  success: "#2F8A55"
  success-text: "#24613B"
  success-background: "#E3F0E7"
  warning-text: "#7A4A0B"
  warning-background: "#FBEBD3"
  on-art: "#FFFFFF"
  velvet-dark: "#D4405A"
  velvet-deep-dark: "#B8304B"
  ink-dark: "#F2ECE8"
  ink-soft-dark: "#D2C8C3"
  muted-dark: "#ABA19C"
  faint-dark: "#6E6562"
  paper-dark: "#1C1918"
  surface-dark: "#2A2524"
  linen-dark: "#221E1D"
  hover-dark: "#302A28"
  selected-dark: "#3D3633"
  border-control-dark: "#4D4542"
  control-off-dark: "#625956"
  danger-dark: "#F2909F"
typography:
  display:
    fontFamily: "Newsreader 72pt, Newsreader, Georgia, serif"
    fontSize: "56px"
    fontWeight: 600
    lineHeight: 1
    letterSpacing: "-1.1px"
  headline:
    fontFamily: "Newsreader 72pt, Newsreader, Georgia, serif"
    fontSize: "38px"
    fontWeight: 600
  title:
    fontFamily: "Newsreader 16pt, Newsreader, Georgia, serif"
    fontSize: "26px"
    fontWeight: 600
  body:
    fontFamily: "Geist, Inter, sans-serif"
    fontSize: "14px"
    fontWeight: 400
  body-small:
    fontFamily: "Geist, Inter, sans-serif"
    fontSize: "13px"
    fontWeight: 400
  button:
    fontFamily: "Geist, Inter, sans-serif"
    fontSize: "13px"
    fontWeight: 500
  label:
    fontFamily: "Geist, Inter, sans-serif"
    fontSize: "12px"
    fontWeight: 500
  caption:
    fontFamily: "Geist, Inter, sans-serif"
    fontSize: "11px"
    fontWeight: 400
  mono:
    fontFamily: "JetBrains Mono, monospace"
    fontSize: "12px"
    fontWeight: 400
rounded:
  row: "4px"
  cover: "6px"
  field: "8px"
  button: "10px"
  sheet: "12px"
  card: "18px"
  oval: "22px"
  pill: "9999px"
spacing:
  hair: "2px"
  xs: "4px"
  sm: "6px"
  md: "8px"
  lg: "10px"
  xl: "12px"
  2xl: "14px"
  3xl: "16px"
  sheet: "20px"
components:
  button-primary:
    backgroundColor: "{colors.ink}"
    textColor: "{colors.surface}"
    typography: "{typography.button}"
    rounded: "{rounded.button}"
    padding: "0 16px"
    height: "36px"
  button-primary-hover:
    backgroundColor: "{colors.ink-soft}"
    textColor: "{colors.surface}"
  button-secondary:
    backgroundColor: "{colors.surface}"
    textColor: "{colors.ink}"
    typography: "{typography.button}"
    rounded: "{rounded.button}"
    padding: "0 16px"
    height: "36px"
  button-secondary-hover:
    backgroundColor: "{colors.hover}"
    textColor: "{colors.ink}"
  button-danger:
    backgroundColor: "{colors.surface}"
    textColor: "{colors.danger}"
    rounded: "{rounded.button}"
    height: "36px"
  button-small:
    typography: "{typography.label}"
    rounded: "{rounded.field}"
    padding: "0 10px"
    height: "28px"
  button-play:
    backgroundColor: "{colors.velvet}"
    textColor: "{colors.surface}"
    rounded: "22px"
    padding: "0 22px 0 18px"
    height: "44px"
  button-play-hover:
    backgroundColor: "{colors.velvet-deep}"
    textColor: "{colors.surface}"
  button-pill:
    textColor: "{colors.control-slider}"
    rounded: "{rounded.pill}"
    padding: "8px"
  button-pill-hover:
    backgroundColor: "{colors.hover}"
    textColor: "{colors.ink}"
  floating-oval:
    backgroundColor: "{colors.surface}"
    textColor: "{colors.ink}"
    rounded: "{rounded.oval}"
    height: "44px"
  input:
    backgroundColor: "{colors.surface}"
    textColor: "{colors.ink}"
    typography: "{typography.body}"
    rounded: "{rounded.field}"
    height: "36px"
  segmented-track:
    backgroundColor: "{colors.hover}"
    rounded: "{rounded.button}"
    padding: "3px"
  segmented-item:
    textColor: "{colors.ink-soft}"
    typography: "{typography.button}"
    rounded: "{rounded.field}"
    padding: "0 14px"
    height: "32px"
  segmented-item-selected:
    backgroundColor: "{colors.surface}"
    textColor: "{colors.ink}"
  track-row:
    textColor: "{colors.ink}"
    typography: "{typography.body-small}"
    rounded: "{rounded.field}"
    height: "34px"
  track-row-hover:
    backgroundColor: "{colors.hover}"
  track-row-selected:
    backgroundColor: "{colors.selected}"
  list-frame:
    backgroundColor: "{colors.surface}"
    rounded: "{rounded.button}"
    padding: "4px"
  sheet:
    backgroundColor: "{colors.surface}"
    rounded: "{rounded.sheet}"
    padding: "20px 20px 28px 20px"
  album-cover:
    backgroundColor: "{colors.hover}"
    rounded: "{rounded.cover}"
---

# Design System: Flower

## Overview

**Creative North Star: "The Listening Room"**

Flower is a quiet, warm room built for listening. The walls are paper and linen, the type is set in ink, and nothing in the room competes with the records on the shelf. The colour comes from the album covers: a cover is the brightest thing on any screen, and on the phone's Now Playing and album pages the whole sheet takes its colour from the cover. The room has one lamp of its own, Velvet, and it is lit only for listening.

The room is the same on every platform, while the furniture follows the house it sits in. Page names are set in Newsreader, a serif with an editorial voice, and everything you read or operate is in Geist. Surfaces are separated by tone, not by lines or shadows. Only what floats over the page lifts off it: the frosted mini player and tab bar, a round button, a dropdown, and a cover when it is the subject of the page. Hover is a grey wash, selection a deeper one, and a button that is not about playback is filled with ink.

Rejected: glossy gradients, glass and marketing gloss everywhere, and the skinned power player with dense gadget panels, meters and chrome. Flower can be precise about sound without looking like equipment.

**Key Characteristics:**
- Warm neutrals in light and dark, never pure grey, never pure black.
- One accent, Velvet, used sparingly; ink does the rest of the emphasis.
- Covers and cover-tinted sheets are where colour comes from.
- A serif for page names, a quiet sans for everything you read or operate.
- Flat tonal layers; shadows only for what floats.
- Rounded but not bubbly: 4px to 10px for controls, full ovals for floating chrome.

## Colors

Warm paper and ink in two variants (light and dark), with one red and a few state colours that always appear next to words. `Flower/Theme.axaml` is the only file that holds a colour value; views name brushes (`App*Brush`), never colours.

### Primary
- **Velvet** (#D4405A, both themes, and the app icon's tile): the room's lamp. It fills the Play button on an album or playlist page (`Button.play`) and colours the icon of an active pill (such as Search on the phone). It also draws an album's listening progress (`AlbumCard`), the line where a dragged row will land, and a row being dragged in the phone's settings. Pressed and hover state: **Velvet Deep** (#B8304B).

### Neutral
- **Ink** (#1D1A19 / #F2ECE8): every primary text, page titles, the frame's icons (floating ovals, the tab showing, the A-Z bar), and the fill of a button that is not playback (Done, Save, OK). A switch that is on and a ticked box are ink too: Fluent's accent is set to ink, not to Velvet.
- **Ink Soft** (#4A4240 / #D2C8C3): values such as an album or a length, and ink under the pointer.
- **Muted** (#645B58 / #ABA19C): an artist, metadata, a column heading, a subtitle, an icon at rest.
- **Faint** (#B3A9A5 / #6E6562): grips and disabled controls. Never text someone has to read.
- **Paper** (#FBF8F6 / #1C1918): the window's background.
- **Surface** (#FFFFFF / #2A2524): fields, outlined buttons, sheets, the player bar, the mini player and tab bar.
- **Linen** (#F3EEEB / #221E1D): the desktop sidebar, a second column, a panel.
- **Hover** (#EFE9E6 / #302A28): under the pointer, behind a segmented control, a missing cover.
- **Selected** (#E6DED9 / #3D3633): a picked row, the page shown in the sidebar, a drop target; also the rule between rows and a panel's edge.
- **Control Border** (#D9CDC8 / #4D4542): the outline of a field, a secondary button, and the rim of every floating oval.
- **Slider** (#3B3432 / #D2C8C3): every slider (seek, volume, equalizer) and the transport's play/pause ring.
- **Control Off** (#CFC5C0 / #625956): the filled track of a switch that is off.

### States
- **Danger** (#8E1C30 / #F2909F): what cannot be undone (Unpair, a delete), in words, and as the fill of the phone dialogs' confirming button (`.primary.danger`). Its 10% tint sits behind a softer destructive button.
- **Success** (#2F8A55, text #24613B on #E3F0E7; dark #4CB57A, text #8AD6A8 on #1E3528).
- **Warning** (text #7A4A0B on #FBEBD3; dark #F0C77F on #3A2C14): the library-write banner, and the log's warning level.
- **Log levels** have their own fills and texts (info #E4ECF6 / #24497A, error #F8E0E3 with Danger text). They are used only in the log viewer.
- **No Cover** (#51453F, both themes): the warm stone a cover-tinted page (`ArtBackdrop.FallbackTint`) is washed in when there is no cover.
- **On Art** (#FFFFFF): words and controls on a sheet tinted with a cover's colour, which is dark in either theme. Muted at 50% and as a ring at 60%.

### Named Rules

**The One Lamp Rule.** Velvet is the only accent, and it is about listening: starting playback, the Search pill while it is on, listening progress, and where a dragged item lands. Repeat, shuffle and the rest of the transport are ink. It is never decoration, never a link colour, and never a non-playback button.

**The Covers Bring the Colour Rule.** No surface takes a hue of its own. Colour on a screen comes from album art, from a sheet tinted from it (`ArtBackdrop.SheetBrush`), with On Art text over it, or from the desktop's open album (`ArtBackdrop.CardTint`), pale in light and deep in dark, with ink over it. A black-and-white cover tints nothing, and a missing one gives a warm stone, never the accent.

**The One Source Rule.** A colour value lives only in `Theme.axaml`, as a palette colour with a light and a dark value under one name. A fainter version of a colour is that colour at an opacity, never a second value. The browser's loading page (`Flower.Web/wwwroot/app.css`) is the only restatement.

## Typography

**Display Font:** Newsreader, bundled in two static optical cuts: 72pt for large titles and 16pt for small headings. Both are SemiBold only. It gives page names the voice of a printed booklet.
**Body Font:** Geist (Regular, Medium, SemiBold, Bold), with Inter as the first fallback for the scripts Geist lacks, then named platform fonts per script (Hiragino Sans for Japanese on Apple platforms; see `FlowerFonts`). It is neutral and legible at the small sizes a dense track list needs.
**Mono Font:** JetBrains Mono, for addresses, fingerprints and log lines.

### Hierarchy
- **Display** (Newsreader 72pt SemiBold, 56px, line height 1, tracking -1.1px): a desktop page's title (`TextBlock.pageTitle`), and the song playing where it is the screen's subject.
- **Headline** (Newsreader 72pt SemiBold, 38px): a phone screen's title (`TextBlock.screenTitle`, in the chrome's ink).
- **Title** (Newsreader 16pt SemiBold, 24px to 28px): section headings and an expanded album's name (`TextBlock.sectionTitle`).
- **Card titles** (Geist SemiBold, 15px to 17px): an album card's name, a sheet's heading.
- **Body** (Geist Regular, 14px; 13px in dense lists): track rows, settings text, descriptions.
- **Button** (Geist Medium, 13px; SemiBold on a primary button): every standard button and segmented item.
- **Label** (Geist Medium, 12px): column headings, small buttons, tab labels.
- **Caption** (Geist Regular, 11px): counts, sidebar metadata, the status bar. It is the most common size in the app.

### Named Rules

**The Serif Names, the Sans Works Rule.** Newsreader is used only for the name of a page, a section or the subject of a screen. Anything a person reads to act, or operates, is Geist.

**The Weight Marks Playing Rule.** The song playing is shown by weight (Bold across the whole row) plus a faint ink wash (ink at 14%). It is not shown by a glyph or a colour, so it costs no layout and reads the same in light and dark.

## Layout

- **Desktop:** a sidebar on Linen (240px default, resizable from 170px to 320px), and the content on Paper. The track list is hand-rolled and virtualised, with uniform 34px rows, album grouping computed, and the cover spanning down the group's rows. The player bar's controls sit at the bottom by default and can be moved (`PlaybackControlsPlacement`).
- **Phones:** each screen has a 52px header band. A list scrolling under it blurs and fades gradually (`AppHeaderBlurMask`), not at a hard edge. Screen titles sit 16px from the sides. Navigation is a floating frosted tab bar, with a floating mini player above it. Menus and dialogs become bottom sheets.
- **Spacing rhythm:** small steps from 2px to 16px, mostly 8px and 10px between items, 2px to 6px inside compact groups, and 12px to 16px between groups. Sheets pad 20px at the sides and top and 28px at the bottom.
- **Density:** desktop is dense and keyboard-driven; phone targets are larger (44px badges and ovals) and spaced for thumbs.
- The user can arrange the layout: columns, cover size, where the controls sit, the phone's tabs and labels, and the Home shelves and their order. A layout must survive every arrangement the user can choose.

## Elevation & Depth

Flat room, lifted chrome. Surfaces are told apart by tone (Paper, Linen, Surface, Hover, Selected). A shadow means something floats over the page or is its subject. This is the incumbent rule; it is open to revision.

**Shadow Vocabulary:**
- **Button** (`0 1 4 0 #1A000000`): a round button, a floating oval at rest, the selected segment.
- **Oval** (`0 6 16 0 #38000000, 0 2 5 0 #26000000`): the mini player and the tab bar over a list scrolling past. A tight shadow sits over a softer spread so the bar reads as lifted rather than hazed.
- **Cover** (`0 6 20 0 #38000000`): a cover that is the page's subject (an album page, Now Playing).
- **Dropdown** (`0 4 16 0 #33000000`): something dropped down over the page, such as recent searches.
- **Scrim** (black at 40%): behind an action sheet.
- **Dim** (black at 50%, `AppDimBrush`): over something out of use for now, such as a cover being written.
- **Frost:** floating ovals blur what is behind them (`FrostedBorder`, 18px blur) under a tint of Surface: 65% in light and 74% in dark.

### Named Rules

**The Float Earns the Shadow Rule.** A panel, card or row sitting on the page gets no shadow; give it a tone instead. Only something above the page, or the cover a page is about, casts one.

## Shapes

Rounded, never bubbly. Corners grow with the size of the thing:
- a list item 4px, a cover 6px (`AlbumArtView.CoverRadius`), a field or small button 8px;
- a standard button, segmented track or list frame 10px;
- a sheet's top corners 12px, an expanded album card 18px;
- floating ovals are full half-height ovals (22px on 44px), as are the Play button (22px on 44px) and icon pills.

Round art (an artist picture, the mini player's cover) sets its radius to half its width. A missing cover is a record on a blank sleeve (`AlbumArtPlaceholder`): Control Border on Hover, or white at 16% on white at 10% where the page is tinted. Every cover carries a hairline of ink at 12% so its edge reads over art and placeholder alike. Track rows have no rule between them; a row is a rounded shape only when it is playing, pointed at or picked.

Icons: Material Icons for most controls. The phone's navigation and the app icon use Flower's own set (`NavIcon*Geometry`): one 24-unit grid, one line weight and round ends, with each glyph filling its box the same way.

## Components

Today's controls are quiet until touched. A control is plain at rest, a grey wash when pointed at, a deeper grey when pressed, and filled with ink only when it is the main act. This describes what is built; the intended feel of controls is not yet decided.

### Buttons
- **Primary** (`Button.standard.primary`): ink fill, Surface text, 36px high, 16px sides, 10px corners, Geist SemiBold 13px. Hover and pressed: Ink Soft. Disabled: 50% opacity.
- **Secondary** (`Button.standard.secondary`): Surface fill, 1px Control Border, ink text, Geist Medium 13px. Hover and pressed: Hover fill.
- **Danger** (`.secondary.danger`): the secondary shape with Danger text. In a phone dialog that deletes or removes, the confirming button is `.primary.danger`: Danger fill, on-ink text. Its icon stays the frame's colour.
- **Small** (`.small`): 28px high, 10px sides, 8px corners, 12px text.
- **Play** (`Button.play`, `Button.pagePlay`): Velvet fill with white text and icon, 44px high, 22px corners, padded 18px before and 22px after. Hover and pressed: Velvet Deep. It starts listening, and it is the only filled red control.
- **Pill** (`Button.pill`): an icon in a transparent circle with 8px padding; Hover wash on pointer. `.selected` turns the icon Velvet (Search on the phone). A transport toggle that is on (`.active`: repeat, shuffle) is ink on a Selected wash, never Velvet. `.circle` adds a 1px ring in Control Border.
- **Play/Pause** in the transport is an ink ring, not a red fill, so it sits in the same ink as its neighbours.

### Floating chrome
- **Floating oval** (`Border.floating`): 44px high (the mini player 56px, the tab bar 68px), fully round ends, 1px Control Border rim, button shadow. On the phone it is frosted (`FrostedBorder`): a blur washed with Surface, 65% in light and 74% in dark. It is used for the mini player, the tab bar, search and header buttons. Icons and words inside are ink, never Muted, which is unreadable over a dark cover. The tab showing has a Selected highlight with 20px corners. A Velvet ring round the mini player's cover shows how far through the song is, and a title too long for it scrolls round. On its side, the phone puts the mini player and tab bar in one 56px row. On a cover-tinted sheet (`.onArt`) the fill drops away and the rim and icons turn white.

### Inputs
- **Text field:** Surface fill, 8px corners, Control Border outline, Geist 14px to 16px. On phones the platform's own field takes over while focused (`TextInput`). Inside an oval (`TextBox.inOval`) the field has no border or fill of its own.
- **Combo box:** 36px minimum height, 8px corners, Surface fill.
- **Switch:** off is a filled Control Off track, and on is an ink track. The knob is the same on both sides (white in light, Paper in dark), so on and off differ only by track colour and knob position.
- **Check box and radio:** ink when on, Control Border outline when off, Muted outline under the pointer.
- **Slider** (`Slider.control`, seek, volume): Slider ink for the filled part and the thumb, Selected for the unfilled track.

### Segmented control
`TabControl.segmented`: a Hover track with 10px corners and 3px padding, holding items that are 32px high with 8px corners and 14px sides, in Geist Medium 13px Ink Soft. The selected item turns Surface, SemiBold ink, with the button shadow. On the phone's cards the items are 38px high and the selected one is Segment Chosen, since Surface in dark is all but the track's colour.

### Track row (signature)
Track rows are 34px high, with no dividers. The cover column sits outside the row's shape so covers read as a column. Hover draws a Hover wash, and a picked row draws Selected (8px corners, from the cells on). The playing row is Bold with ink at 14%, and rows already played in the Queue fade to 60%.

### Cards and sheets
- **Album card:** a cover with 6px corners, a Geist SemiBold title at 15px to 17px, and a Muted artist line. A 4px Velvet progress line appears when the album is partly heard (Continue Playing).
- **Open album** (`OpenAlbumOutline`, `AlbumDetails`): the tile and the card under it are one shape, the tile being the tab: 14px corners on the tab, 18px on the card, 10px where they meet. It takes its cover's colour, or Hover with a Control Border outline when the cover has none or Settings > Appearance > Tint open albums is off. Inside: a 160px cover, a 26px Newsreader title, the artist, year, count and length on one line, Play and Shuffle at the right, and 35px song rows, in two columns from 720px for an album of more than six songs. A compilation names each song's artist and stays in one column.
- **Album on the Artists page:** the same `AlbumDetails` in a Linen card, with a 220px cover and never tinted.
- **Song rows on a card:** washes of ink rather than fixed greys, so they read on any tint: 9% under the pointer, 14% playing, 20% picked. Small text is Ink Soft instead of Muted, and ink on a playing or picked row.
- **Sheet (phone):** a `.scrim` (black at 40%) and a `SheetCard` over it: Surface with 12px top corners. The scrim is a `Button` where a tap closes the sheet, and a `Border` where only the card's own buttons may answer.
  - `.menu` holds a `SheetHeader` (art or icon, name, detail line, X) and rows of `Button.action`, 14px by 20px. A long name wraps to four lines, or is cut to one with `.oneLine`.
  - `.question` holds a `SheetQuestion` (icon, question, explanation) and its answers, `Button.sheetAnswer` with `.primary`, `.primary.danger` or `.secondary`. It is padded 20px, and 28px at the bottom.
- **Page card (phone):** `Border.card`, Surface with 18px corners and the button shadow, on Settings, Info and the playlist editors. Its heading is `TextBlock.cardTitle` (Newsreader SemiBold 20px) and its smaller actions are `Button.soft`. The navigation bar page uses 14px corners.
- **Notice** (`Notice`): a message, what can be done about it, and an X. On the desktop it is a strip across the page in Hover with a 16px icon and a line under it; `.warning` takes the Warning colours. On the phone's Home (`.card`) it has 12px corners, no icon, and its links under the message.
- **Desktop dialog:** the question in `TextBlock.dialogTitle` (14px SemiBold), the explanation in `TextBlock.dialogText` (12px at 75%).
- **List frame** (`Border.listFrame`): Surface, 1px Control Border, 10px corners, 4px padding.

### Focus and motion
- **Focus:** Fluent's default focus visual. Flower does not restyle it.
- **Motion:** short and purposeful. Opacity fades take 120ms; reveals and expansions take 180ms to 220ms, eased out (cubic). An album opening under its row takes 380ms and closing 260ms, eased in and out, with the page's scroll part of the same motion (`ExpansionReveal`). On the phone a screen, a sheet and a list springing back share 280ms and one ease-out curve (`ScreenEasing`). The spinner turns once a second. With the OS reduce-motion setting on, an album opens and closes at once (`ReducedMotion`, on the desktops and in the browser). No other animation honours the setting yet, although PRODUCT.md commits to it for all of them.

## Do's and Don'ts

### Do:
- **Do** take every colour from a palette colour in `Theme.axaml` through an `App*Brush`, and give any new colour a light and a dark value under one name.
- **Do** keep Velvet (#D4405A) for listening: the Play button, the Search pill while it is on, progress, a drop line.
- **Do** fill a non-playback main action with ink (#1D1A19) and pair it with a secondary outlined in Control Border (#D9CDC8).
- **Do** separate surfaces by tone (Paper #FBF8F6, Linen #F3EEEB, Surface #FFFFFF) before reaching for a border or shadow.
- **Do** set page and section names in Newsreader SemiBold (56px desktop page, 38px phone screen, 24px to 28px section), and everything else in Geist.
- **Do** mark the playing song by weight and a 14% ink wash, as the track rows do.
- **Do** let a cover or a cover-tinted sheet carry a screen's colour, with On Art white over it.
- **Do** follow each platform's conventions for menus, sheets and text input (`PlatformContextMenu`, `TextInput`) within this look.

### Don't:
- **Don't** use glossy gradients, decorative glass, or marketing gloss. Frost belongs only to the floating ovals.
- **Don't** make Flower look like a skinned power player: no dense gadget panels, LED meters or equipment chrome.
- **Don't** use Velvet for links, badges, decoration, or a button that does not start or show playback.
- **Don't** put a shadow under a card, panel or row that sits on the page.
- **Don't** state a colour, font or shadow in a view; add or reuse a role in `Theme.axaml`.
- **Don't** use Faint (#B3A9A5) for text anyone has to read.
- **Don't** add a rule between track rows or a glyph column to mark the song playing.
- **Don't** give a surface a hue of its own; the only hue on a screen comes from album art.
