"""Export GatherBuddyReborn's curated fish database to Ruri's fish_data.json.

GatherBuddyReborn stores its fish facts (bait, mooch chain, bite, hookset, weather and
time windows, predators, lures, spearfish size/speed, ocean times) as a C# fluent DSL in
GatherBuddy.GameData/Data/Fish/Data*.cs. Ruri ships only the resulting *data*; this script
reads that DSL as text and never runs or copies upstream code.

Usage:
    python export_gbr_fish_db.py <GatherBuddy.GameData/Data/Fish dir> <output json> <commit>

Data license: Apache-2.0 (GatherBuddyReborn); see THIRD_PARTY_NOTICES.md.
"""
import json
import pathlib
import re
import sys

STATEMENT = re.compile(r'data\.Apply\s*\((?P<body>.*?);', re.S)
CALL = re.compile(r'\.\s*(?P<name>[A-Za-z]+)\s*\(')

BITE = {'轻竿': 'Weak', '普通竿': 'Strong', '鱼王竿': 'Legendary', '未知': 'Unknown', 'Unknown': 'Unknown'}
OCEAN_TIME = {'日落': 'Sunset', '夜晚': 'Night', '白昼': 'Day', '总是': 'Always', '永不': 'Never'}


def split_args(text):
    """Split a call's argument list on top-level commas."""
    args, depth, cur = [], 0, ''
    for ch in text:
        if ch == '(':
            depth += 1
        elif ch == ')':
            depth -= 1
        if ch == ',' and depth == 0:
            args.append(cur.strip())
            cur = ''
        else:
            cur += ch
    if cur.strip():
        args.append(cur.strip())
    return args


def read_call_args(text, start):
    """Return (args string, end index) for the parenthesised list opening at text[start]."""
    depth = 0
    for i in range(start, len(text)):
        if text[i] == '(':
            depth += 1
        elif text[i] == ')':
            depth -= 1
            if depth == 0:
                return text[start + 1:i], i + 1
    raise ValueError('unbalanced parentheses')


def enum_value(arg):
    return arg.split('.')[-1].strip()


def parse_statement(body):
    text = 'data.Apply(' + body
    calls = []
    i = 0
    while True:
        m = CALL.search(text, i)
        if not m:
            break
        args, i = read_call_args(text, m.end() - 1)
        calls.append((m.group('name'), split_args(args)))
    return calls


def main(src_dir, out_path, commit):
    fishes = {}
    for path in sorted(pathlib.Path(src_dir).glob('Data[0-9]*.cs')):
        text = re.sub(r'//[^\n]*', '', path.read_text(encoding='utf-8-sig'))
        for m in STATEMENT.finditer(text):
            calls = parse_statement(m.group('body'))
            name, args = calls[0]
            assert name == 'Apply', (path, calls[0])
            item_id = int(args[0])
            entry = fishes.setdefault(item_id, {'id': item_id})
            entry['patch'] = enum_value(args[1])
            for name, args in calls[1:]:
                vals = [a for a in args if a != 'data']
                if name == 'Bait':
                    if vals:
                        entry['bait'] = int(vals[0])
                elif name == 'Mooch':
                    ids = [int(v) for v in vals]
                    if len(ids) == 1:
                        entry['mooch'] = ids
                    else:
                        entry['bait'] = ids[0]
                        entry['mooch'] = ids[1:]
                elif name == 'Bite':
                    entry['hookSet'] = enum_value(vals[0])
                    if len(vals) > 1:
                        entry['bite'] = BITE[enum_value(vals[1])]
                elif name == 'Weather':
                    entry['weather'] = [int(v) for v in vals]
                elif name == 'Transition':
                    entry['transition'] = [int(v) for v in vals]
                elif name == 'Time':
                    entry['time'] = [int(vals[0]), int(vals[1])]
                elif name == 'Predators':
                    entry['intuition'] = int(vals[0])
                    preds = []
                    for tup in vals[1:]:
                        a, b = split_args(tup.strip()[1:-1])
                        preds.append([int(a), int(b)])
                    entry['predators'] = preds
                elif name == 'Snag':
                    entry['snagging'] = enum_value(vals[0])
                elif name == 'Lure':
                    entry['lure'] = enum_value(vals[0])
                elif name == 'Spear':
                    entry['spearSize'] = enum_value(vals[0])
                    if len(vals) > 1:
                        entry['spearSpeed'] = enum_value(vals[1])
                elif name == 'Ocean':
                    entry['oceanTime'] = [OCEAN_TIME[enum_value(v)] for v in vals]
                elif name == 'OceanType':
                    entry['oceanSpecies'] = enum_value(vals[0])
                elif name == 'Slap':
                    entry['surfaceSlap'] = int(vals[0])
                elif name == 'ForceLegendary':
                    entry['legendary'] = True
                elif name == 'ForceBig':
                    entry['big'] = vals[0] == 'true'
                elif name == 'MultiHook':
                    entry['multiHook'] = [int(v) for v in vals]
                elif name == 'Points':
                    entry['points'] = int(vals[0])
                elif name == 'Mission':
                    entry['mission'] = int(vals[0])
                elif name == 'Comment':
                    pass
                else:
                    raise ValueError(f'{path.name}: unknown DSL call {name}{args}')

    doc = {
        'source': 'AtmoOmen/GatherBuddyReborn GatherBuddy.GameData/Data/Fish',
        'commit': commit,
        'license': 'Apache-2.0',
        'fish': [fishes[k] for k in sorted(fishes)],
    }
    pathlib.Path(out_path).write_text(json.dumps(doc, ensure_ascii=False, separators=(',', ':')), encoding='utf-8')
    print(f'{len(fishes)} fish exported to {out_path}')


if __name__ == '__main__':
    main(sys.argv[1], sys.argv[2], sys.argv[3])
