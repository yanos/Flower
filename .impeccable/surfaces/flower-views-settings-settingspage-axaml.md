---
version: 1
slug: "flower-views-settings-settingspage-axaml"
primary_target: "Flower/Views/Settings/SettingsPage.axaml"
related_targets: []
---

# Settings page and server page

Mode: Operate. Platforms: desktop (macOS, Windows, Linux) and the browser head. Phone settings out of scope.
Direction: pinned by the approved mocks in `.impeccable/mocks/settings/` ("build the redesigned settings page, see docs/SETTINGS-REDESIGN-PLAN.md and the mockups"). seed: none (pinned). Code-led, no comp generation.

- THESIS: Settings holds only what somebody chooses, one section at a time; watching and managing a server is a page of its own.
- OWN-WORLD: DESIGN.md as it stands. Paper page, white groups with a Selected hairline, ink for switches and primary buttons, Newsreader for page and section names, Geist for the rest, JetBrains Mono for paths, addresses and logs. No accent: nothing here is about listening.
- STORY: find the section in the list, read a name (and one sentence where the name is not enough), change it. This computer's options apply as changed; the server's wait for Save.
- FIRST VIEWPORT: sidebar with Settings at its foot, section list grouped by machine, the section's name in the serif, its first groups of rows.
- FORM: option rows in hairline groups, control at the right; underlined tabs and a four-fact strip on the server page.
- FINISH: "unreviewed and undocumented is unfinished; this build ends with the finish review, the verdict, DESIGN.md, and every shipping raster carrying its provenance"
