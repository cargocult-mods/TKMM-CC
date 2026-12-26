# TKMM-CC

An unofficial fork of [Tears of the Kingdom Mod Manager (TKMM)](https://github.com/TKMM-Team/TKMM), maintained by **[cargocult](https://github.com/cargocult-mods)** as a small floating patch stack replayed onto upstream TKMM releases.

> **Support:** Please report TKMM-CC bugs and questions on the [TKMM-CC Issue Tracker](https://github.com/cargocult-mods/TKMM-CC/issues), **not** in the official TKMM Discord or upstream repository.

---

## How this fork is organized

- **`master`** stays an untouched mirror of upstream [TKMM-Team/TKMM](https://github.com/TKMM-Team/TKMM).
- **`tkmm-cc`** (default branch) applies each `cargocult` addition as its own cleanly segregated commit on top of upstream, so every change is easy to audit, easy to rebase onto new upstream releases, and easy to offer upstream as standalone pull requests.
- **Safe side-by-side use:** Portable mod data (`.data2/`) stays next to `TKMM-CC.exe`, while settings (`Config.json`) stay compatible with stock TKMM (`%LOCALAPPDATA%\tkmm2`). The built-in updater is pointed at `cargocult-mods/TKMM-CC` releases so upstream TKMM updates never overwrite your fork features.

---

## Included Patches

### 1. Fork Identity & Release Plumbing (`branding`)
- Identifies the app clearly as **TKMM-CC** in the window title, bottom status bar, and **Help -> About** dialog.
- Repoints `AppUpdater` to `cargocult-mods/TKMM-CC` releases.
- Adapts GitHub Actions releases so Windows, Linux, and macOS builds bundle the editable `pinwick/` folder automatically.

### 2. Pinwick: Dynamic mod clue NPC (`feature/pinwick`)
Pinwick is an in-universe Hyrule field cartographer stationed at the Lookout Landing Emergency Shelter map board. He can give you Leads: mini quests that are **automatically generated** from compatible mods. 

Leads are usually a map pin guiding you to the key location to get started with the mod's content, and for best effect, a little spoiler-free clue and description for the Adventure Log.

His eventflow is automatically and dynamically generated during the merge based on `pinwick.json` files alongside each mod. They are easily-written files defining the lead's details and text.
This means his offered leads only reflect the mods you have installed and no more.
We also inject an event into any relevant quest to clear off the Lead once the mod's quest has been commenced.

**What TKMM-CC automates on Merge:**
- **Zero manual Pinwick ZIP juggling:** Whenever you toggle mods on or off and click **Merge**, TKMM-CC scans your enabled profile and compiles Pinwick automatically for that exact mod stack (toggleable under Settings via `EnablePinwick`, and automatically skipped if you enable a manual Pinwick mod).
- **Clean Adventure Log lifecycle & unplayed-first order (Pinwick v8):** Pinwick leads sort to the top of Side Quests (`SortIndex` 4000+). Leads for mods or sub-options still marked unplayed (`●`) come first; when both unplayed and seen leads are open, Pinwick pauses after the latest reports to ask if you want the older leads too (`OlderLeadsBreak`, B cancels cleanly). Ask Pinwick `"Tell me everything."` for a single sequential rundown across all sheets, or `"Tell me about..."` to browse by group (`Above ground.`, `Below ground.`, `Field benches.`). Each quest clue offers `"Got it!"` (default) to keep it in your log and `"Not this one."` (last / B) to silently scrub it back out of your log. When a target quest starts in game, Pinwick's auto-spliced EventFlow advances `Lead -> Shelved` (queued right after the primary quest's Start banner for a compact side-of-screen Updated toast) and rolls back `Shelved -> Ready` so the lead clears cleanly out of both Active and Completed tabs.
- **Opt-in Debug Flag Tools (`EnablePinwickDebug`):** Disabled by default so normal play stays 100% diegetic. When enabled in Settings (`Merging -> Enable Pinwick Debug Tools`), any lead declaring `debug_flags` in `extras/pinwick.json` adds a `DEBUG` option on each quest clue (between `Got it!` and `Not this one.`), on the top menu, and on the already-marked / already-have-all prompts. The debug workflow uses up to 6 choice slots with unplayed/started leads first, forward-only paging (`Next page...` / `Next flags...`), fused ON/OFF confirmations directly on the reopened menu, and `Exit.` bound to B on every debug screen (`Done.` sits above `Exit.` on inline clue/note debug menus).
- **Editable by hand (`pinwick/`):** Lives right next to `TKMM-CC.exe` with no rebuild needed:
  - `pinwick/dialogue.json` edits Pinwick's name, greeting lines, menu prompts, and choices live on the next Merge.
  - `pinwick/sidecars/*.json` holds fallback lead manifests for older mods that do not embed their own `extras/pinwick.json`; whenever a mod bundles `extras/pinwick.json`, the mod's own lead wins automatically. Put intentional local overrides in `pinwick/overrides/*.json` (empty by default).
  - `pinwick/romfs/` (optional, gitignored) lets you drop unpacked TOTK files to customize Pinwick's appearance, placement, or greeting EventFlow; otherwise TKMM-CC uses its built-in 23 KB diff shell.
- **Flexible closing rules for mod authors (`extras/pinwick.json`):** Drop a `pinwick.json` inside `extras/` right beside `romfs/` containing intrinsic metadata (`id`, `kind`, `pins`, `label`, `note`, `crumb`, `journal`, plus optional `challenge_id` / `lead_title` / `pin_source: "challenge"`). Non-EventFlow mods can close leads automatically via vanilla `ForceProgressGameData` using `clear_item` (auto-maps to `IsGet.<Actor>`), `clear_flag` / `clear_flags` (`clear_mode`: `"any"` or `"all"`), or keep test benches perpetually open with `close_mode: "keep_open"`.

### 3. Resizable Mod List (`feature/resizable-mod-list`)
- Replaces the fixed 33% mod-list column divider on the Home page with a draggable vertical splitter (`GridSplitter`) so long mod names aren't clipped.
- Persists your preferred left/right panel proportions in `HomePageLayout.json` (with a wider default ratio of `1 : 0.75`).
- Available as a standalone upstream-ready branch: [`feature/resizable-mod-list`](https://github.com/cargocult-mods/TKMM-CC/tree/feature/resizable-mod-list).

### 4. Mod List Version Display (`feature/mod-list-version-display`)
- Shows each mod's internal version (`.tkcl` / `info.json`) in the mod-list hover tooltip (`Name [vX]`, normalized without `vv` duplication).
- Adds an optional **Show Mod Version in Mod List** setting (`Settings -> Application`) to display compact `[vX]` suffixes inline next to every mod name.
- Available as a standalone upstream-ready branch: [`feature/mod-list-version-display`](https://github.com/cargocult-mods/TKMM-CC/tree/feature/mod-list-version-display).

### 5. Local Mod Update Scanner (`feature/local-mod-update-scanner`)
- Remembers each imported mod's original local source file/folder path and known mod folders in `.data2/local-sources.json` (zero changes to `state.db`).
- Scans remembered folders for newer versions using natural version comparison (`v31a < v32`, `1.2 < 1.10`), subtitle-tolerant filename matching, and fast `.tkcl` metadata header peeking.
- Optional **Check Local Mod Updates on Startup** setting (on by default) quietly highlights mods with newer local builds using an amber badge and hover tooltip.
- Replaces the bottom-bar manual update icon with **Check All Mods for Local Updates** (with a checklist dialog to select all, select none, or pick specific mods), and adds right-click **Check for Update** (spot-check + folder-picker fallback) and **Update from File/Folder...** per mod.
- Available as a standalone upstream-ready branch: [`feature/local-mod-update-scanner`](https://github.com/cargocult-mods/TKMM-CC/tree/feature/local-mod-update-scanner).

### 6. Dirty-Field Merge Indicators & Amber Apply Changes
- Tracks the full verified merged recipe (enabled mods in load order, selected `.tkcl` sub-options, file signatures, and effective merge settings) per output folder in `.data2/merge-state.json` (zero changes to `state.db`).
- Switches **Apply Mods** to an amber **Apply Changes** button whenever the stack differs from intact merged output (or output was cleared/not yet merged), auto-disarming back to **Apply Mods** if you revert to the exact intact merged state.
- Highlights the exact changed control in amber (checkbox border/tint on toggled mods or sub-options, `Options` button border/tint when sub-options changed, subtle row tint on load-order moves or file updates) and automatically dismisses the persistent green **Merge Successful** toast on any real stack edit or merge start.

### 7. Quiet Two-Icon Signals (`●` New & 3-State `▲` Crash Risk), Tooltips & Options UX
- **Review dot (`●` Unplayed / `◐` Started):** Replaces the always-on `i` badge with a version-tied dot persisted in `.data2/mod-review-state.json` (solid blue/cyan on dark/light rows or white on checked options when Unplayed; amber half-dot when marked **Started**). Hover for release notes (`## New in this version`) or version info; click the dot to mark that version seen (confirming when clearing 2+ options or any Started mark from a parent row). Parent rows show solid blue if any enabled option or root payload is Unplayed, else an amber half-dot if any is Started, and Pinwick keeps both Unplayed and Started leads in the front group on the next Merge.
- **3-state crash-risk triangle (`▲`):** Parses standard `[!WARNING]`, `[!CAUTION]`, and `[!RISK]` Markdown callouts (or `<!-- warning: ... -->` comments) from `Mod.Description` and `TkModOption.Description` with zero `.tkcl` format changes, cascading **only active (checked) sub-option warnings** up to the parent mod row. Bright red until that version is merged, softer red once merged, and hidden once clicked and confirmed **Proven working** (independent of the unplayed dot).
- **Version-tied reset & right-click restore:** Both marks stay quiet until a mod or sub-option's version number bumps; right-clicking any mod or option row lets you mark it seen/new or restore a cleared warning without adding toolbar clutter.
- Keeps warning, update, and pending-merge tooltips concise (raw `[!WARNING]`, `## New in this version`, and `Source: ...zip` stripped from option-row tooltips), with clickable amber update arrows, saved window size/maximized state, uncapped left-pane title width, option groups expanded by default (configurable in Settings), and newly added multi-option mods opening on Options.

### 8. Save Editor Mod Variables CSV & Persistent Merge History
- **Background Save Editor CSV (`mod-gamedata.csv`):** After Merge completes (adding zero wait to Merge itself), TKMM-CC exports all non-vanilla saved 32-bit GameData variables from the merged stack to `<MergedOutput>/mod-gamedata.csv` in Marc Robledo TOTK Master Editor format (Unix `\n`, `EnumValues;` lines emitted first, 64-bit/unsaved entries excluded). Scans mod files once per installed mod/option version (cached under `.data2/gamedata-word-cache/`), pools words across all enabled mods so shared/cross-mod variables resolve cleanly, cancels and restarts cleanly on a new Merge, swaps the file atomically, and skips work when re-merging an unchanged stack. Accessible via **Tools -> Open Save Editor CSV**.
- **Chronological Merge History (`merge-history.jsonl`):** Appends a compact JSONL entry on every Merge (UTC + local timestamp, profile name, output path, ordered mods, versions, enabled sub-options, and exact diff from the previous merge) to both `.data2/merge-history.jsonl` and `<MergedOutput>/merge-history.jsonl` (rolling cap of 250 merges; preserved across `Empty Merge Output`), plus logs a readable summary into `Logs/*.log`. Accessible via **Tools -> Open Merge History**.

### 9. Persisted Post-Merge Playtest Review Screen & Generic Mod Test Notes
- **Opt-in Playtest Review Screen (`Show Review Screen after Merge`):** Behind a toggle under **Settings -> Playtesting & Notes** (off by default). When enabled, completing a Merge switches TKMM to a flat checklist of unplayed modules and open crash warnings from that run (sorted **New** first, then **Carried** from the prior merge via merge history) and stays there across app restarts until you click **Back to Mods**.
- **Separate Started, Played & Works controls:** Each row offers a 1-click **Started** toggle alongside **Played** and independent **Works** (crash-warning sign-off) checkboxes. Started rows stay highlighted in amber in the main list across restarts and re-merges of the same version (including reopening the Review Screen after a Merge when only Started items remain), and **Mark all played** skips Started items (hiding when only Started rows remain). Once ticked **Played**, any row with an unconfirmed warning leaves the main list and waits in a folded **Not yet signed off** section, while completed rows wait in **Reviewed this run** for quick undo. Also accessible anytime via the **Review** toolbar button or **Tools -> Open Playtest Review**.
- **Generic Mod Test Notes (zero `.tkcl` format changes):** Configure any local or shared **Mod Test Notes Folder** (plain `.md` / `.txt` files) plus an optional **Notes Open Command / URI** template (leave blank for your default editor, or set e.g. `obsidian://open?path={path_uri}`). TKMM links mods and submodules via pinned user links (`.data2/mod-notes-links.json`), optional invisible Markdown comments (`<!-- note: slug -->`), or automatic filename/heading matching, with one-click **Open**, **Link**, and **Create new note** controls.

### 10. Clean Drag-and-Drop Reordering & Fast Atomic State Saving
- **Native drag-and-drop mod reordering:** Adds a subtle 6-dot drag grip (`⋮⋮`) on each profile mod row (Home and Profiles pages). Drag from the grip or mod name (with a 6-pixel threshold that ignores checkboxes, Options toggles, dots, warnings, and update buttons). Hovering dims the source row, draws a crisp accent insertion line between rows, and gently auto-scrolls tall lists near viewport edges. Nothing changes until drop (Esc or dropping outside cancels cleanly with a no-drop cursor); dropping shifts intervening mods cleanly instead of swapping, preserves window-level `.tkcl`/`.zip` drop-to-install, lets Profiles-page library drags land at a specific slot, and stops shuffling the alphabetically sorted library list.
- **Batched moves & fast atomic `state.db` saves:** Drag drops and Up/Down/Top/Bottom arrows shift mods in one batched move (1 status refresh instead of 6, skipping merge-dirty recalculation on mere row clicks). Profile-only changes debounce (300 ms) and splice only the tiny profiles tail onto the unchanged installed-mods prefix off the UI thread with atomic `File.Replace` backup (`state.db` + `state.db.bak`, byte-for-byte identical format), flushing automatically before Merge, Import, Uninstall, Update, or exit.

---

## Planned Patches (Roadmap)

Each upcoming feature will land as its own segregated patch on top of upstream TKMM:

1. **Public Pinwick v2 (versioned manifests & general triggers):** Versioned backwards-compatible manifest schema, general flag-driven cross-off (so non-EventFlow mods like item/armor packs can clear leads via `IsGet.*` or custom flags), and automated arrival/proximity cross-off.
2. **ELink2 (`.belnk.zs`) merging:** Add automatic ELink2 merging (evaluating existing community tooling such as King Kuranes's Elink Studio first) so effect-heavy mods stop colliding.
3. **Pane-level `.bflyt` UI merging & `.ainb` merging:** Explore diff-based merging for competing edits to shared vanilla `.bflyt` layouts and `.ainb` graphs (such as `Player.brain.root.ainb`).

---

## Downloads & Usage

Download the latest build for your platform from [GitHub Releases](https://github.com/cargocult-mods/TKMM-CC/releases/latest), extract it into its own folder (e.g. alongside your existing TKMM folder), and run `TKMM-CC.exe`.

---

## Upstream Credit & License

TKMM-CC is built on [TKMM](https://github.com/TKMM-Team/TKMM) by the **TKMM Team** (Arch Leaders, Lord Bubbles, Mikachan, Aster, and The5thTear). All upstream work and this fork remain under the [MIT License](License.md).
