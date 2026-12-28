Editable Pinwick Folder (TKMM-CC + Auto-Pinwick v10)
====================================================

You can edit Pinwick directly here with zero TKMM-CC rebuilds. Save any file and click Merge in TKMM-CC:

1. pinwick\dialogue.json
   - Edit Pinwick's NPC name, Lookout Landing greeting lines, menu prompts, unplayed/older leads break (`OlderLeadsBreak` + choices `914`/`915`), single-pick confirmation ("Marked"), choice buttons, and sheet intros in any text editor.
   - Applied live on every Merge.

2. pinwick\sidecars\*.json (fallback for legacy mods)
   - Plain JSON lead manifests used only as a fallback for older builds that do not embed extras/pinwick.json beside romfs/.
   - Whenever an enabled mod or option bundles its own extras/pinwick.json, the mod's own manifest wins automatically so updates are never masked by older sidecars.
   - To intentionally override a mod's embedded manifest locally, place your custom JSON in pinwick\overrides\*.json (empty by default and never overwritten by TKMM-CC updates).
   - Applied live on every Merge.

3. pinwick\romfs\ (optional local override)
   - By default, TKMM-CC uses its built-in 23 KB diff-only NPC shell (no full game archives needed).
   - If you ever want to customize Pinwick's appearance, placement, or greeting EventFlow with standard TOTK modding tools, drop your unpacked `romfs\` files into `pinwick\romfs\`.
   - On your next Merge, TKMM-CC detects file changes automatically, updates its local `.pinwick-shell-cache\`, and merges your override.

Fallback safety:
- If you delete a key from `dialogue.json` or omit `pinwick\romfs\`, TKMM-CC falls back to its built-in defaults cleanly.
