## TKMM-CC (cargocult fork of TotK Mod Manager)

Version `@@version@@` - [TKMM-CC on GitHub](https://github.com/cargocult-mods/TKMM-CC) - [Upstream TKMM](https://tkmm.org/)

> **Unofficial Fork Notice:** TKMM-CC is a floating patch stack maintained by [cargocult](https://github.com/cargocult-mods) on top of upstream TKMM. Please report TKMM-CC bugs or questions on the [TKMM-CC Issue Tracker](https://github.com/cargocult-mods/TKMM-CC/issues), not in the official TKMM Discord or upstream repository.

**Added in TKMM-CC**:

- **Auto-Pinwick Merge Provider (Pinwick v7):** Automatically compiles Pinwick's Lookout Landing map-lead NPC for whichever mods are enabled in your active profile, with top-sorted Side Quest leads, per-clue `Got it!` / `Not this one.` (silent scrub) choices, compact side Updated-toast handoff + clean Active/Completed removal, already-have-all-leads dialogue branch, non-EventFlow flag/item auto-completion (`clear_item` / `clear_flag`), optional `Enable Pinwick Debug Tools` flag menus (`debug_flags`, reachable on clues, top menu, and already-marked/all-marked states), and a live editable `pinwick/` folder beside `TKMM-CC.exe`.
- **Resizable Layout & Saved Window Size:** Draggable splitter between the mod details pane and mod list, uncapped title width, and saved window width/height/maximized state.
- **Mod Version Display:** Optional inline `[vX]` mod-list suffix toggle in Settings.
- **Local Mod Update Scanner:** Remembers local mod source folders, checks for newer builds on startup or on demand, lets you click the amber update arrow directly to update a mod, or pick a batch cleanly.
- **Dirty-Field Merge Indicators & Amber Apply Changes Button:** Highlights changed checkboxes, Options buttons, load-order moves, and updated builds in amber, switches the merge button to amber **Apply Changes** until merged (auto-disarming if you undo back to the exact intact merged state), and clears the persistent Merge Successful toast on any real edit or merge start.
- **Release-Notes `i` Badge:** Shows a cyan `i` icon on mods and `.tkcl` sub-options whenever their description includes a `New in this version` section, independent of merge state.
- **Markdown Warning Badges (Active-Only Cascade):** Surfaces a red warning triangle on `.tkcl` sub-options and parent mods whenever their description contains `[!WARNING]`, `[!CAUTION]`, or `[!RISK]` callouts. Warnings on unchecked sub-options stay visible dimmed inside Options without cascading noise onto the parent mod row.
- **Streamlined Options Panel:** Option groups start expanded by default (configurable in Settings), and newly imported multi-option mods open directly on Options.

***

**Upstream TKMM Written by the TKMM Team**:

- **[Arch Leaders](https://github.com/ArchLeaders)**: Lead Developer
- **[Lord Bubbles](https://github.com/LordBubblesDev)**: Developer & [TKMM-NX](https://github.com/TKMM-Team/TKMM-NX) Maintainer
- **[Mikachan](https://github.com/okmika)**: Developer
- **[Aster](https://github.com/AsteroidPizza39)**: Co-Founder, Artist, & Operations Manager
- **[The5thTear](https://github.com/The5thTear)**: Co-Founder & Developer

***

**Thanks to the early supporters of the project**: Draz Reckned, Hermy, Ignis, Intergalactic Crew, Jonathan Mota, Makako, Milkydad, Mindstormman, Nicole Fallen, Potato, Rashad Taylor, Steve K, vintii, xPretorianx, and 감자.

***

Copyright (C) TKMM Team. [MIT](https://github.com/TKMM-Team/Tkmm/blob/master/License.md).
