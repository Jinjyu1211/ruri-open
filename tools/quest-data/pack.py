"""Packs the exported quest facts into the resources embedded by Ruri.Quests.

Usage: python -I tools/quest-data/pack.py [source folder] [target folder]

Input:  out/quest-data/{quest-steps,gathering-points}.json, written by export_quest_facts.py
Output: src/Ruri.Quests/Data/{quest-steps,gathering-points}.json.gz

The output is compact UTF-8 JSON in source order, gzipped without name or timestamp, so the
same input gives the same bytes. Changes to the content: a leftover "schema" URL on
gathering points is dropped, and so is everything the upstream authors wrote as prose or as plugin
presets ("instruction", "notes", "preset"): only facts are shipped.
"""

import gzip
import io
import json
import pathlib
import sys

ROOT = pathlib.Path(__file__).resolve().parents[2]
FILES = {"quest-steps": "quests", "gathering-points": "gatheringPoints"}


PROSE = ("instruction", "notes", "preset")


def strip(value):
    if isinstance(value, dict):
        return {key: strip(item) for key, item in value.items() if key not in PROSE}
    if isinstance(value, list):
        return [strip(item) for item in value]
    return value


def pack(document: dict) -> bytes:
    text = json.dumps(document, ensure_ascii=False, separators=(",", ":"))
    buffer = io.BytesIO()
    with gzip.GzipFile(filename="", mode="wb", compresslevel=9, fileobj=buffer, mtime=0) as stream:
        stream.write(text.encode("utf-8"))
    return buffer.getvalue()


def main() -> None:
    source = pathlib.Path(sys.argv[1]) if len(sys.argv) > 1 else ROOT / "out/quest-data"
    target = pathlib.Path(sys.argv[2]) if len(sys.argv) > 2 else ROOT / "src/Ruri.Quests/Data"
    target.mkdir(parents=True, exist_ok=True)
    for name, root in FILES.items():
        document = json.loads((source / f"{name}.json").read_text(encoding="utf-8"))
        for entry in document[root].values():
            entry.pop("schema", None)
        data = pack(strip(document))
        (target / f"{name}.json.gz").write_bytes(data)
        print(f"{name}: {len(document[root])} entries, {len(data)} bytes")


if __name__ == "__main__":
    main()
