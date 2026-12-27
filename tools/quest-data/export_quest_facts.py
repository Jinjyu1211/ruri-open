# Exports factual fields of quest/gathering path JSON into ruri's own neutral schema.
import json, os, re, sys, collections
src, out = sys.argv[1], sys.argv[2]
DROP = {'$schema','Author','LastChecked','Comment'}
RENAME = {'AetheryteShdortcut':'AetheryteShortcut','DataId':'target','TerritoryId':'territory',
          'InteractionType':'type','TargetTerritoryId':'targetTerritory'}
def camel(k):
    k = RENAME.get(k,k)
    return k[0].lower()+k[1:]
def conv(v):
    if isinstance(v, dict):
        if set(v.keys()) == {'X','Y','Z'}: return [v['X'],v['Y'],v['Z']]
        r = {}
        if v.get('InteractionType') in ('Instruction','WaitForManualProgress','Snipe') and isinstance(v.get('Comment'),str):
            r['instruction'] = v['Comment']
        for k,x in v.items():
            if k in DROP or k.startswith('$'): continue
            r[camel(k)] = conv(x)
        return r
    if isinstance(v, list): return [conv(x) for x in v]
    return v
def walk(root, kind):
    res = {}; stats = collections.Counter()
    for dp,_,fs in os.walk(root):
        for f in sorted(fs):
            m = re.match(r'^([A-Z]?\d+)_(.*)\.json$', f)
            if not m: continue
            p = os.path.join(dp,f)
            d = json.load(open(p, encoding='utf-8-sig'))
            rel = os.path.relpath(dp, root).replace(os.sep,'/')
            e = conv(d); e['nameEn'] = m.group(2); e['group'] = rel
            key = m.group(1)
            if key in res: key = key+'#'+m.group(2)  # duplicates
            res[key] = e; stats[rel.split('/')[0]] += 1
    return res, stats
q, qs = walk(os.path.join(src,'QuestPaths'), 'quest')
g, gs = walk(os.path.join(src,'GatheringPaths'), 'gather')
meta = {'source':'PunishXIV/Questionable v15.756.3.56 (272865e1)','note':'factual fields only; author comments removed; schema = ruri quest-data v1 (see spec-data-model.md / data/README.md)'}
json.dump({'meta':meta,'quests':q}, open(os.path.join(out,'quest-steps.json'),'w',encoding='utf-8'), ensure_ascii=False, separators=(',',':'))
json.dump({'meta':meta,'gatheringPoints':g}, open(os.path.join(out,'gathering-points.json'),'w',encoding='utf-8'), ensure_ascii=False, separators=(',',':'))
print(len(q), dict(qs)); print(len(g), dict(gs))
print([k for k in q if '#' in k])
