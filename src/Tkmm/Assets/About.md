## TKMM-CC (cargocult fork of TotK Mod Manager)

Version `@@version@@` - [TKMM-CC on GitHub](https://github.com/cargocult-mods/TKMM-CC) - [Upstream TKMM](https://tkmm.org/)

> **Unofficial Fork Notice:** TKMM-CC is a floating patch stack maintained by [cargocult](https://github.com/cargocult-mods) on top of upstream TKMM. Please report TKMM-CC bugs or questions on the [TKMM-CC Issue Tracker](https://github.com/cargocult-mods/TKMM-CC/issues), not in the official TKMM Discord or upstream repository.

**Added in TKMM-CC**:

- **Auto-Pinwick Merge Provider (Pinwick v6):** Automatically compiles Pinwick's Lookout Landing map-lead NPC for whichever mods are enabled in your active profile, with top-sorted Side Quest leads, compact side Updated-toast handoff + clean Active/Completed removal, already-have-all-leads dialogue branch, non-EventFlow flag/item auto-completion (`clear_item` / `clear_flag`), optional `Enable Pinwick Debug Tools` flag menus (`debug_flags`), and a live editable `pinwick/` folder beside `Tkmm.exe`.
- **Resizable Layout & Saved Window Size:** Draggable splitter between the mod details pane and mod list, uncapped title width, and saved window width/height/maximized state.
- **Mod Version Display:** Optional inline `[vX]` mod-list suffix toggle in Settings.
- **Local Mod Update Scanner:** Remembers local mod source folders, checks for newer builds on startup or on demand, lets you click the amber update arrow directly to update a mod, or pick a batch cleanly.
- **Pending-Merge Indicator (Mod & Submodule Level):** Shows a bright cyan exclamation badge next to checked mods and `.tkcl` sub-options waiting for Merge, and a dimmed badge next to unchecked "radar" mods and sub-options with unmerged updates, with compact 1-line tooltips.
- **Markdown Warning Badges (Active-Only Cascade):** Surfaces a red warning triangle on `.tkcl` sub-options and parent mods whenever their description contains `[!WARNING]`, `[!CAUTION]`, or `[!RISK]` callouts. Warnings on unchecked sub-options stay visible dimmed inside Options without cascading noise onto the parent mod row.
- **Streamlined Options Panel:** Option groups start expanded by default (configurable in Settings), newly imported multi-option mods open directly on Options, and multi-select groups include **All**, **None**, and **Only Unmerged** quick buttons.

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
