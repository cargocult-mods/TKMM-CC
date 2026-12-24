Editable Pinwick Folder (TKMM-CC + Auto-Pinwick v8)
===================================================

You can edit Pinwick directly here with zero TKMM-CC rebuilds. Save any file and click Merge in TKMM-CC:

1. pinwick\dialogue.json
   - Edit Pinwick's NPC name, Lookout Landing greeting lines, menu prompts, unplayed/older leads break (`OlderLeadsBreak` + choices `914`/`915`), single-pick confirmation ("Marked"), choice buttons, and sheet intros in any text editor.
   - Applied live on every Merge.

2. pinwick\sidecars\*.json
   - Plain JSON lead manifests for builds that do not yet embed extras/pinwick.json beside romfs/ inside their ZIP, or local overrides for mods that do.
   - Local files here take priority over embedded extras/pinwick.json while still only activating when the target mod is enabled in your profile.
   - Each manifest matches its mod via `challenge_id` or `match_mod`, and every pin coordinate is verified against the mod's Challenge/Banc placements.
   - Applied live on every Merge.

3. pinwick\romfs\ (optional local override)
   - By default, TKMM-CC uses its built-in 23 KB diff-only NPC shell (no full game archives needed).
   - If you ever want to customize Pinwick's appearance, placement, or greeting EventFlow with standard TOTK modding tools, drop your unpacked `romfs\` files into `pinwick\romfs\`.
   - On your next Merge, TKMM-CC detects file changes automatically, updates its local `.pinwick-shell-cache\`, and merges your override.

Fallback safety:
- If you delete a key from `dialogue.json` or omit `pinwick\romfs\`, TKMM-CC falls back to its built-in defaults cleanly.
