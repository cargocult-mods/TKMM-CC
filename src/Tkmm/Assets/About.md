## TKMM-CC (cargocult fork of TotK Mod Manager)

Version `@@version@@` - [TKMM-CC on GitHub](https://github.com/cargocult-mods/TKMM-CC) - [Upstream TKMM](https://tkmm.org/)

> **Unofficial Fork Notice:** TKMM-CC is a floating patch stack maintained by [cargocult](https://github.com/cargocult-mods) on top of upstream TKMM. Please report TKMM-CC bugs or questions on the [TKMM-CC Issue Tracker](https://github.com/cargocult-mods/TKMM-CC/issues), not in the official TKMM Discord or upstream repository.

**Added in TKMM-CC**:

- **Auto-Pinwick Merge Provider (Pinwick v10):** Automatically compiles Pinwick's Lookout Landing map-lead NPC for whichever mods are enabled in your active profile as a flat, group-free list ordered new-first before pausing for older leads (`OlderLeadsBreak`), tracking freshness per lead so unchanged signed-off leads stay tucked away, adding accepted leads quietly on `Got it!` (`Not this one.` leaves your log untouched with zero popup), supporting a single standalone spoken line (`spoken` / `note`), top-sorted Side Quest leads, compact side Updated-toast handoff + clean Active/Completed removal, non-EventFlow flag/item auto-completion (`clear_item` / `clear_flag`), optional `Enable Pinwick Debug Tools` directly in Pinwick's opening menu with 6-slot forward-only flag menus (`Back.` / `Exit.`), and a live editable `pinwick/` folder beside `TKMM-CC.exe`.
- **Resizable Layout & Saved Window Size:** Draggable splitter between the mod details pane and mod list, uncapped title width, and saved window width/height/maximized state.
- **Mod Version Display:** Optional inline `[vX]` mod-list suffix toggle in Settings.
- **Local Mod Update Scanner:** Remembers local mod source folders, checks for newer builds on startup or on demand, lets you click the amber update arrow directly to update a mod, or pick a batch cleanly.
- **Dirty-Field Merge Indicators & Amber Apply Changes Button:** Highlights changed checkboxes, Options buttons, load-order moves, and updated builds in amber, switches the merge button to amber **Apply Changes** until merged (auto-disarming if you undo back to the exact intact merged state), and clears the persistent Merge Successful toast on any real edit or merge start.
- **Quiet Two-Icon Signals (Unplayed/Started Dot & 3-State Crash-Risk Triangle):** Replaces inline info clutter with two aligned bare icons per row, with details in hover tooltips and marks resetting automatically only when a mod or submodule's version number changes (right-click any row to mark seen/started/new or restore a cleared warning):
  - **Review dot (`●` Unplayed / `◐` Started):** Solid dot for every unplayed mod or checked sub-option (muted inside Options when unchecked), amber half-dot for items marked **Started** (looked at but not yet signed off), and hidden once marked **Played**; click the dot to mark that version seen (multi-option packs and started marks confirm before clearing), synced to Pinwick on your next Merge (both Unplayed and Started stay in Pinwick's front new-leads group).
  - **Crash-risk triangle (`▲`):** Parses `[!WARNING]`, `[!CAUTION]`, and `[!RISK]` Markdown callouts (active-only cascade to parent rows). Bright red until merged, softer red once merged, and cleared once clicked and confirmed **Proven working** (independent of the unplayed dot).
- **Save Editor Mod Variables CSV (`mod-gamedata.csv`):** Automatically writes a Marc Robledo TOTK Master Editor compatible variable list into your merged output folder in the background after Merge (zero wait added to Merge), recovering readable names and enum dropdowns across enabled mods with per-mod scanned-word caching and a **Tools -> Open Save Editor CSV** shortcut.
- **Persistent Merge History (`merge-history.jsonl`):** Appends a chronological log of every merge (timestamps, profile, ordered mods, versions, enabled sub-options, and diff from the previous merge) to both `.data2/merge-history.jsonl` and `<MergedOutput>/merge-history.jsonl`, surviving output wipes with a **Tools -> Open Merge History** shortcut.
- **Persisted Post-Merge Playtest Review Screen & Generic Mod Test Notes:** Optional **Show Review Screen after Merge** toggle in Settings (`Playtesting & Notes`) switches TKMM after Merge to a flat checklist of unplayed/started mods and warnings from that run (split into **New** vs **Carried**, persisted across restarts until clicking **Back to Mods**, with 1-click **Started**, **Played**, and independent **Works** crash-warning controls plus a folded **Not yet signed off** group; **Mark all played** skips Started items). Configure any local or shared **Mod Test Notes Folder** (plus optional open URI/command template like `obsidian://open?path={path_uri}`) to auto-match, pin, or create plain `.md`/`.txt` notes per mod or submodule with zero `.tkcl` format changes.
- **Clean Drag-and-Drop Reordering & Fast State Saving:** Drag mods from the subtle left grip (`⋮⋮`) or mod name (ignoring checkboxes, Options toggles, and row icons) with a dimmed source row, accent drop-insertion line, edge auto-scrolling, and Esc/outside-drop cancel. Dropping shifts rows cleanly instead of swapping, preserves file drop-to-install and Profiles-page cross-list drops, batches arrow/drag moves into a single refresh, and writes profile edits off the UI thread via fast atomic tail-splicing (identical `state.db` format).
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
