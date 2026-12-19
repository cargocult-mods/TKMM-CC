# TKMM-CC

An unofficial fork of [Tears of the Kingdom Mod Manager (TKMM)](https://github.com/TKMM-Team/TKMM), maintained by **[cargocult](https://github.com/cargocult-mods)** as a small floating patch stack replayed onto upstream TKMM releases.

> **Support:** Please report TKMM-CC bugs and questions on the [TKMM-CC Issue Tracker](https://github.com/cargocult-mods/TKMM-CC/issues), **not** in the official TKMM Discord or upstream repository.

---

## How this fork is organized

- **`master`** stays an untouched mirror of upstream [TKMM-Team/TKMM](https://github.com/TKMM-Team/TKMM).
- **`tkmm-cc`** (default branch) applies each `cargocult` addition as its own cleanly segregated commit on top of upstream, so every change is easy to audit, easy to rebase onto new upstream releases, and easy to offer upstream as standalone pull requests.
- **Safe side-by-side use:** Portable mod data (`.data2/`) stays next to `Tkmm.exe`, while settings (`Config.json`) stay compatible with stock TKMM (`%LOCALAPPDATA%\tkmm2`). The built-in updater is pointed at `cargocult-mods/TKMM-CC` releases so upstream TKMM updates never overwrite your fork features.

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
- **Clean Adventure Log lifecycle:** Selecting a single lead gives Pinwick's field note and confirms `"Marked on your map."` (no repeated dialogue), while `"Mark all of these."` steps through each lead's roll-call line one by one. When you actually find and start a target quest in game, TKMM-CC's auto-spliced EventFlow hook silently rolls Pinwick's lead back to `Ready` so it vanishes cleanly from your Adventure Log.
- **Editable by hand (`pinwick/`):** Lives right next to `Tkmm.exe` with no rebuild needed:
  - `pinwick/dialogue.json` edits Pinwick's name, greeting lines, menu prompts, and choices live on the next Merge.
  - `pinwick/sidecars/*.json` holds lead manifests for mods that do not yet embed their own manifest (and lets local edits override an embedded manifest).
  - `pinwick/romfs/` (optional, gitignored) lets you drop unpacked TOTK files to customize Pinwick's appearance, placement, or greeting EventFlow; otherwise TKMM-CC uses its built-in 23 KB diff shell.
- **For mod authors (`extras/pinwick.json`):** Drop a `pinwick.json` inside `extras/` right beside `romfs/` in your mod ZIP containing intrinsic metadata (`id`, `kind`, `pins`, `label`, `note`, `crumb`, `journal`, optional `challenge_id` / `lead_title` / `pin_source: "challenge"`). TKMM-CC preserves `extras/pinwick.json` on import and compiles it automatically.

---

## Planned Patches (Roadmap)

Each upcoming feature will land as its own segregated patch on top of upstream TKMM:

1. **Wider / resizable mod list & `.tkcl` version display:** Replace the fixed 33% mod-list column with a draggable splitter so long mod names aren't clipped, plus show internal `.tkcl` version numbers on hover or as an optional name suffix.
2. **Smarter local mod updater:** Remember each mod's original source folder/file path, scan for newer versioned files or higher internal `.tkcl` versions, optionally badge outdated mods on startup, add a **Check all mods for updates** button and single-mod right-click check, and offer clean update-all or pick-a-subset confirmation.
3. **ELink2 (`.belnk.zs`) merging:** Add automatic ELink2 merging (evaluating existing community tooling such as King Kuranes's Elink Studio first) so effect-heavy mods stop colliding.
4. **Pane-level `.bflyt` UI merging & `.ainb` merging:** Explore diff-based merging for competing edits to shared vanilla `.bflyt` layouts and `.ainb` graphs (such as `Player.brain.root.ainb`).

---

## Downloads & Usage

Download the latest build for your platform from [GitHub Releases](https://github.com/cargocult-mods/TKMM-CC/releases/latest), extract it into its own folder (e.g. alongside your existing TKMM folder), and run `Tkmm.exe`.

---

## Upstream Credit & License

TKMM-CC is built on [TKMM](https://github.com/TKMM-Team/TKMM) by the **TKMM Team** (Arch Leaders, Lord Bubbles, Mikachan, Aster, and The5thTear). All upstream work and this fork remain under the [MIT License](License.md).
