Optional Local Pinwick Overrides
================================

By default, every enabled mod's own extras/pinwick.json manifest wins
automatically over the legacy fallback files in pinwick\sidecars\.

Only place a *.json file in this folder if you intentionally want to override a
mod's built-in Pinwick lead locally. TKMM-CC releases never ship *.json files
here, so updates will not overwrite your custom overrides.
