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

<!-- impeccable:design-map -->
Name: Flower
Colors: primary: velvet #D4405A; neutral: ink #1D1A19; state: danger #8E1C30; neutral: paper #FBF8F6; state: success #2F8A55; state: warning-text #7A4A0B
Fonts: Newsreader 72pt (display, headline); Newsreader 16pt (title); Geist (body, body-small, button, label, caption); JetBrains Mono (mono)
Type sizes: display 56px, headline 38px, title 26px, body 14px, body-small 13px, button 13px, label 12px, caption 11px, mono 12px
Spacing: hair 2px, xs 4px, sm 6px, md 8px, lg 10px, xl 12px, 2xl 14px, 3xl 16px, sheet 20px
Radius: row 4px, cover 6px, field 8px, button 10px, sheet 12px, card 18px, oval 22px, pill 9999px
North Star: "The Listening Room"
Rules:
- The One Lamp Rule. Velvet is the only accent, and it is about listening: starting playback, the Search pill while it is on, listening progress, and where a dragged item lands.
- The Covers Bring the Colour Rule. No surface takes a hue of its own.
- The One Source Rule. A colour value lives only in `Theme.axaml`, as a palette colour with a light and a dark value under one name.
- The Serif Names, the Sans Works Rule. Newsreader is used only for the name of a page, a section or the subject of a screen.
- The Weight Marks Playing Rule. The song playing is shown by weight (Bold across the whole row) plus a faint ink wash (ink at 14%).
- The Float Earns the Shadow Rule. A panel, card or row sitting on the page gets no shadow; give it a tone instead.
Elevation:
- Button: 0 1 4 0 #1A000000
- Oval: 0 6 16 0 #38000000, 0 2 5 0 #26000000
- Cover: 0 6 20 0 #38000000
- Dropdown: 0 4 16 0 #33000000
- Scrim (black at 40%): behind an action sheet.
- Dim (black at 50%, `AppDimBrush`): over something out of use for now, such as a cover being written.
- (+1 more)
Don't:
- Don't use glossy gradients, decorative glass, or marketing gloss.
- Don't make Flower look like a skinned power player: no dense gadget panels, LED meters or equipment chrome.
- Don't use Velvet for links, badges, decoration, or a button that does not start or show playback.
- Don't put a shadow under a card, panel or row that sits on the page.
- Don't state a colour, font or shadow in a view; add or reuse a role in `Theme.axaml`.
- Don't use Faint (#B3A9A5) for text anyone has to read.
- Don't add a rule between track rows or a glyph column to mark the song playing.
- Don't give a surface a hue of its own; the only hue on a screen comes from album art.
Components (17): Buttons, Floating chrome, Inputs, Segmented control, Track row (signature), Cards and sheets, Focus and motion, Primary Button, Secondary Button, Danger Button, Play Button, Pill Icon Button, Floating Oval, Text Field, Segmented Control, Track Row, Switch
Map: Flower/Theme.axaml
Map: Flower.Web/wwwroot/app.css
Full: .impeccable/design-full.md (read a section when you need its detail)
