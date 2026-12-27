"""Fetch the NPC shop and crafter/gatherer gear parts of garlandtools.cn into ruri's bundled
snapshot (src/Ruri.Plugin/Data/garland-*.json).

Garland Tools is MIT licensed (Copyright (c) 2018 Chris Faulhaber, github.com/ufx/GarlandTools);
the data itself is FINAL FANTASY XIV game data (c) SQUARE ENIX. See NOTICE.

Inputs are the offline client export (tools/Ruri.DataExport): client-vendors.json gives the
shop NPC ids, client-crafter-gear.json the gear item ids. Every document is cached on disk,
so a rerun only fetches what is missing. Requests are throttled (--delay, default 0.5 s).

Usage: python -I fetch_garland.py --export DIR --cache DIR --out DIR [--delay 0.5]
"""
import argparse
import concurrent.futures
import datetime
import json
import os
import sys
import time
import urllib.error
import urllib.request

BASE = "https://garlandtools.cn/db/doc"
UA = "ruri-data-export/1.0 (offline snapshot)"


def fetch(url, path, delay):
    if os.path.exists(path):
        with open(path, encoding="utf-8") as f:
            return json.load(f)
    for attempt in range(4):
        try:
            req = urllib.request.Request(url, headers={"User-Agent": UA})
            with urllib.request.urlopen(req, timeout=120) as resp:
                body = resp.read().decode("utf-8")
            data = json.loads(body)
            with open(path, "w", encoding="utf-8") as f:
                f.write(body)
            time.sleep(delay)
            return data
        except urllib.error.HTTPError as e:
            if e.code == 404:
                with open(path, "w", encoding="utf-8") as f:
                    f.write("null")
                time.sleep(delay)
                return None
            time.sleep(delay * (2 ** (attempt + 2)))
        except Exception:
            time.sleep(delay * (2 ** (attempt + 2)))
    print(f"giving up on {url}", file=sys.stderr)
    return None


def intid(value):
    """Garland uses strings such as 'fccredit' for non-item currencies; those are skipped."""
    try:
        return int(value)
    except (TypeError, ValueError):
        return 0


def num(value):
    try:
        return float(value)
    except (TypeError, ValueError):
        return 0.0


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--export", required=True)
    ap.add_argument("--cache", required=True)
    ap.add_argument("--out", required=True)
    ap.add_argument("--delay", type=float, default=0.5)
    ap.add_argument("--workers", type=int, default=2, help="concurrent requests (keep it small)")
    args = ap.parse_args()
    os.makedirs(os.path.join(args.cache, "npc"), exist_ok=True)
    os.makedirs(os.path.join(args.cache, "item"), exist_ok=True)
    os.makedirs(args.out, exist_ok=True)

    core = fetch(f"{BASE}/core/chs/3/data.json", os.path.join(args.cache, "core.json"), args.delay)
    browse = fetch(f"{BASE}/browse/chs/2/npc.json", os.path.join(args.cache, "npc-browse.json"), args.delay)
    locations = {int(k): v["name"] for k, v in core["locationIndex"].items()}
    jobs = {j["id"]: j["abbreviation"] for j in core["jobs"]}

    with open(os.path.join(args.export, "client-vendors.json"), encoding="utf-8") as f:
        client_vendors = json.load(f)
    with open(os.path.join(args.export, "client-crafter-gear.json"), encoding="utf-8") as f:
        client_gear = json.load(f)

    npc_ids = sorted({o["NpcId"] for o in client_vendors}
                     | {n["i"] for n in browse["browse"] if n.get("s")})
    gear_ids = sorted({g["ItemId"] for g in client_gear if g.get("Stats")})
    print(f"npc docs: {len(npc_ids)}, gear docs: {len(gear_ids)}", flush=True)

    jobs_to_fetch = [(f"{BASE}/npc/chs/2/{i}.json", os.path.join(args.cache, "npc", f"{i}.json")) for i in npc_ids]
    jobs_to_fetch += [(f"{BASE}/item/chs/3/{i}.json", os.path.join(args.cache, "item", f"{i}.json")) for i in gear_ids]
    jobs_to_fetch = [job for job in jobs_to_fetch if not os.path.exists(job[1])]
    print(f"to fetch: {len(jobs_to_fetch)}", flush=True)
    with concurrent.futures.ThreadPoolExecutor(max_workers=max(1, args.workers)) as pool:
        for done, _ in enumerate(pool.map(lambda job: fetch(job[0], job[1], args.delay), jobs_to_fetch)):
            if done % 200 == 0:
                print(f"fetched {done}/{len(jobs_to_fetch)}", flush=True)

    npcs = {}
    offers = []
    for index, npc_id in enumerate(npc_ids):
        doc = fetch(f"{BASE}/npc/chs/2/{npc_id}.json",
                    os.path.join(args.cache, "npc", f"{npc_id}.json"), args.delay)
        if index % 100 == 0:
            print(f"npc {index}/{len(npc_ids)}", flush=True)
        if not doc or "npc" not in doc:
            continue
        npc = doc["npc"]
        coords = npc.get("coords") or []
        zone = locations.get(npc.get("zoneid") or 0, "")
        npcs[npc_id] = {
            "n": npc.get("name", ""),
            "z": zone,
            "x": round(num(coords[0]), 1) if len(coords) > 1 else 0,
            "y": round(num(coords[1]), 1) if len(coords) > 1 else 0,
        }
        for shop in npc.get("shops") or []:
            for entry in shop.get("entries") or []:
                if not isinstance(entry, dict):
                    continue  # gil entries: the client gil shops already price these
                items = entry.get("item") or []
                currency = entry.get("currency") or []
                if len(items) != 1 or len(currency) != 1 or items[0].get("hq"):
                    continue
                if not intid(items[0]["id"]) or not intid(currency[0]["id"]):
                    continue
                offers.append([int(items[0]["id"]), npc_id, int(currency[0]["id"]),
                               int(currency[0]["amount"]), int(items[0].get("amount") or 1),
                               shop.get("name", "").replace("<br>", " ")])

    gear = {}
    for index, item_id in enumerate(gear_ids):
        doc = fetch(f"{BASE}/item/chs/3/{item_id}.json",
                    os.path.join(args.cache, "item", f"{item_id}.json"), args.delay)
        if index % 200 == 0:
            print(f"gear {index}/{len(gear_ids)}", flush=True)
        if not doc or "item" not in doc:
            continue
        item = doc["item"]
        partial_npcs = {int(p["id"]): p["obj"] for p in doc.get("partials") or [] if p.get("type") == "npc"}
        sources = []
        for craft in item.get("craft") or []:
            sources.append({"k": "Craft", "d": jobs.get(craft.get("job"), ""), "l": craft.get("lvl", 0)})
        for npc_id in item.get("vendors") or []:
            obj = partial_npcs.get(int(npc_id), {})
            c = obj.get("c") or []
            sources.append({"k": "Vendor", "d": obj.get("n", ""), "npc": int(npc_id),
                            "z": locations.get(obj.get("l") or 0, ""),
                            "x": round(num(c[0]), 1) if len(c) > 1 else 0,
                            "y": round(num(c[1]), 1) if len(c) > 1 else 0,
                            "ci": 1, "c": int(item.get("price") or 0)})
        for shop in item.get("tradeShops") or []:
            npc_list = shop.get("npcs") or []
            obj = partial_npcs.get(intid(npc_list[0]), {}) if npc_list else {}
            c = obj.get("c") or []
            for listing in shop.get("listings") or []:
                received = [i for i in listing.get("item") or [] if intid(i["id"]) == item_id]
                currency = listing.get("currency") or []
                if not received or len(currency) != 1 or not intid(currency[0]["id"]):
                    continue
                sources.append({"k": "Exchange", "d": obj.get("n", "") or shop.get("shop", ""),
                                "npc": intid(npc_list[0]) if npc_list else 0,
                                "z": locations.get(obj.get("l") or 0, ""),
                                "x": round(num(c[0]), 1) if len(c) > 1 else 0,
                                "y": round(num(c[1]), 1) if len(c) > 1 else 0,
                                "ci": int(currency[0]["id"]), "c": int(currency[0]["amount"])})
        if sources:
            gear[item_id] = sources

    stamp = datetime.date.today().isoformat()
    meta = {"source": "https://garlandtools.cn/db/ (MIT, Copyright (c) 2018 Chris Faulhaber)",
            "fetched": stamp}
    with open(os.path.join(args.out, "garland-vendors.json"), "w", encoding="utf-8") as f:
        json.dump({**meta, "npcs": npcs, "offers": offers}, f, ensure_ascii=False, separators=(",", ":"))
    with open(os.path.join(args.out, "garland-crafter-gear.json"), "w", encoding="utf-8") as f:
        json.dump({**meta, "items": gear}, f, ensure_ascii=False, separators=(",", ":"))
    print(f"npcs {len(npcs)}, exchange offers {len(offers)}, gear with sources {len(gear)}", flush=True)


if __name__ == "__main__":
    main()
