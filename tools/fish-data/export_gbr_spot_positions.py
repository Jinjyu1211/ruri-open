"""Export GatherBuddyReborn's fishing stand positions to Ruri's fishing_spot_positions.json.

GatherBuddyReborn ships crowd-sourced catch records (GatherBuddy/CustomInfo/fish_records.json),
each with the fishing spot id and the player's position and facing when the fish was caught.
Its auto-fisher walks to one of those recorded positions. Ruri ships only the positions:
per spot, recorded points are merged when they lie within MERGE_DISTANCE of each other and
ordered by how many records each merged point stands for (most used first). Records without a
spot or with a zero coordinate/rotation (GBR's PositionDataValid) are skipped. No filtering
against the spot's map marker happens here; the runtime does that with client sheet data.

Usage:
    python export_gbr_spot_positions.py <fish_records.json> <output json> <commit>

Data license: Apache-2.0 (GatherBuddyReborn); see THIRD_PARTY_NOTICES.md.
"""
import collections
import json
import math
import pathlib
import sys

MERGE_DISTANCE = 2.0
MAX_POINTS_PER_SPOT = 40


def valid(record):
    return (record['FishingSpot'] != 0
            and record['PositionX'] != 0 and record['PositionY'] != 0
            and record['PositionZ'] != 0 and record['Rotation'] != 0)


def merge(points):
    """Greedy merge: each point joins the first cluster whose seed is within MERGE_DISTANCE."""
    clusters = []  # [seed(x, y, z, rot), count]
    for p in points:
        for cluster in clusters:
            s = cluster[0]
            if math.dist((s[0], s[1], s[2]), (p[0], p[1], p[2])) <= MERGE_DISTANCE:
                cluster[1] += 1
                break
        else:
            clusters.append([p, 1])
    clusters.sort(key=lambda c: -c[1])
    return clusters[:MAX_POINTS_PER_SPOT]


def main(records_path, out_path, commit):
    records = json.loads(pathlib.Path(records_path).read_text(encoding='utf-8-sig'))
    by_spot = collections.defaultdict(list)
    for r in records:
        if valid(r):
            by_spot[r['FishingSpot']].append((r['PositionX'], r['PositionY'], r['PositionZ'], r['Rotation']))

    spots = {}
    for spot_id in sorted(by_spot):
        spots[str(spot_id)] = [
            [round(p[0], 2), round(p[1], 2), round(p[2], 2), round(p[3], 3), count]
            for p, count in merge(by_spot[spot_id])
        ]

    doc = {
        'source': 'AtmoOmen/GatherBuddyReborn GatherBuddy/CustomInfo/fish_records.json',
        'commit': commit,
        'license': 'Apache-2.0',
        'format': 'spot id -> [x, y, z, rotation (rad), records merged]',
        'spots': spots,
    }
    pathlib.Path(out_path).write_text(json.dumps(doc, separators=(',', ':')), encoding='utf-8')
    print(f'{len(spots)} spots, {sum(len(v) for v in spots.values())} positions exported to {out_path}')


if __name__ == '__main__':
    main(sys.argv[1], sys.argv[2], sys.argv[3])
