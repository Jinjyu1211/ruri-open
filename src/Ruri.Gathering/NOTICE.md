# Notice

All code in this project is written for Ruri. GatherBuddyReborn
(https://github.com/AtmoOmen/GatherBuddyReborn, commit `e3c1e4c2`, plugin 7.5.0.5, a CN fork
of FFXIV-CombatReborn/GatherBuddyReborn, itself derived from Ottermandias' GatherBuddy) was
used as a behaviour reference and is the source of the following bundled data, distributed
under the Apache License 2.0 (`LICENSE-GatherBuddyReborn.txt`):

- `Data/world_locations.json` – gathering point world positions (unchanged).
- `Data/node_offsets.json` – standing positions next to nodes (unchanged).
- `Data/diadem_windmires.json` – Diadem windmire launch/landing positions (format only:
  C# array → JSON).
- `Data/fish_data.json` – the fish database (bait, mooch chains, bite/hookset, weather and
  time windows, predators, lures, spearfish data), converted from upstream's
  `GatherBuddy.GameData/Data/Fish/Data*.cs` by `tools/fish-data/export_gbr_fish_db.py`.
  Changes: format only (C# fluent calls → JSON fields).
- `Data/fishing_spot_positions.json` – fishing stand positions (position + facing per fishing
  spot) from upstream's crowd-sourced catch records `GatherBuddy/CustomInfo/fish_records.json`,
  converted by `tools/fish-data/export_gbr_spot_positions.py`. Changes: only spot id, position
  and rotation kept; records with no spot or a zero coordinate dropped; points within 2 yalms
  merged (with their record count), at most 40 per spot.

Game client facts the engine relies on (sheet names, gathering window value indices,
action ids, status ids) are verified against the client's own data where possible.
