# Notice

`quest-steps.json.gz` and `gathering-points.json.gz` hold quest and object ids, positions,
territories, item ids, quest variables and text keys exported from PunishXIV/Questionable
(https://github.com/PunishXIV/Questionable, v15.756.3.56, `272865e1`). License: AGPL-3.0, the same
as Ruri (see `LICENSE` in the repository root).

Changes: `tools/quest-data/export_quest_facts.py` renames the fields, turns positions into arrays
and drops the authors' comments; `tools/quest-data/pack.py` drops the remaining prose and
compresses the result.

`quest-names.json` holds sheet row ids of the English names in those files, matched against the
English sheets (xivapi/ffxiv-datamining) and the CN client sheets; see its `meta` section.
`quest-offers.json` and `path-corrections.json` hold accept conditions (quest, mount and
achievement ids) and position corrections derived from Questionable, also under AGPL-3.0.

The quest engine's code was written for Ruri, with Questionable's behaviour as the reference.
