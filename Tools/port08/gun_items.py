"""Item templates, texts and Prapor's offers of a gun pack (kalash_pack.json) in its mod workspace. Item,
slot and offer ids come from item_ids.json (item_ids.py), so re-running replaces the same entries. A mod's trader file replaces the game's (and other mods')
whole file. The AK-19's items come from ak19_items.py.

Usage: python -X utf8 -I gun_items.py <Mods folder> <pack.json>
"""
import copy, json, os, sys
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))  # python -I leaves the script's folder out
from item_ids import Ids

mods, pack = sys.argv[1], json.load(open(sys.argv[2], encoding="utf-8"))
guid = pack["guid"]
ws = os.path.join(mods, guid, "Workspace")
RUB, PRAPOR = "5449016a4bdc2d6f028b456f", "54cb50c76803fa8b248b4571"
BASE, SV98 = "5644bd2b4bdc2d3b4c8b4572", "55801eed4bdc2d89578b4588"
SLOT = {"cover": "mod_reciever", "sight": "mod_sight_rear", "handguard": "mod_handguard", "grip": "mod_pistol_grip", "stock": "mod_stock",
        "mag": "mod_magazine", "muzzle": "mod_muzzle", "bipod": "mod_bipod", "rail": "mod_mount"}
B33 = "5649af884bdc2d1b2b8b4589"   # the dust cover with a rail: its list of optics
load = lambda p: json.load(open(p, encoding="utf-8"))


def save(p, d):
    with open(p, "w", encoding="utf-8") as f:
        json.dump(d, f, ensure_ascii=False, indent=1)


nid = Ids(guid, "pack")
node = lambda i: "node:" + i
plain = lambda i: i.replace("node:", "")
bundle = lambda n: "assets/content/mods/%s/items/%s.bundle" % (guid, n)
ITEMS = os.path.join(ws, "static", "items.json")
doc = load(ITEMS)
items = doc.get("data", doc) if "err" in doc else doc
out, texts = {}, {}


def clone(tpl, name, prefab, text, props):
    it = copy.deepcopy(items[tpl])
    i = it["_id"] = nid(name)
    assert i not in items or items[i]["_name"] == name, "id collision " + name
    it["_name"] = name
    it["_props"].update({"Name": text["ru"][0], "ShortName": text["ru"][1], "Description": text["ru"][2], "Prefab": {"path": bundle(prefab), "rcid": ""}})
    it["_props"].update(props)
    for group in ("Slots", "Chambers", "Cartridges"):
        for s in it["_props"].get(group) or []:
            s["_id"], s["_parent"] = nid(name + "/" + group + "/" + s["_name"]), i
    out[i], texts[i] = it, text
    return it


def allow(slot, ids):
    slot["_props"]["filters"][0]["Filter"] = [node(i) for i in ids]


# "game_parts": the gun comes with one of the game's own items there
def part_id(gun, k):
    q = pack["guns"][gun].get("game_parts", {}).get(k)
    if q:
        return part_id(*q["uses"].split("/")) if "uses" in q else q["id"]
    return nid(pack["guns"][gun]["parts"][k]["prefab"])


retired = []
for q in pack.get("retired", {}).get("items", []):  # saves may hold them: the game's item under the old id
    it = copy.deepcopy(items[q["as"]])
    it["_id"], it["_name"] = nid(q["name"]), q["name"]
    for group in ("Slots", "Chambers", "Cartridges"):
        for s in it["_props"].get(group) or []:
            s["_id"], s["_parent"] = nid(q["name"] + "/" + group + "/" + s["_name"]), it["_id"]
    out[it["_id"]] = it
    retired.append((it["_id"], q["as"]))
for key, g in pack["guns"].items():
    w = g["item"]
    for k, p in g["parts"].items():
        it = clone(p["item"]["clone"], p["prefab"], p["prefab"], p["text"], {"CreditsPrice": p["item"]["base"]})
        if k == "rail":
            f = next(s for s in items[B33]["_props"]["Slots"] if s["_name"] == "mod_scope")["_props"]["filters"][0]["Filter"]
            allow(next(s for s in it["_props"]["Slots"] if s["_name"] == "mod_scope"), [plain(x) for x in f])
        if k == "mag":
            c = it["_props"]["Cartridges"][0]
            c["_max_count"] = w["mag_size"]
            if w["ammo"]:
                allow(c, w["ammo"])
    it = clone(BASE, w["name"], g["name"] + "_container", g["text"], dict(w["props"], CreditsPrice=w["base"], defMagType=node(part_id(key, "mag"))))
    if w["caliber"]:
        it["_props"]["ammoCaliber"] = w["caliber"]
        allow(it["_props"]["Chambers"][0], w["ammo"])
    have = {s["_name"]: s for s in it["_props"]["Slots"]}
    if "bipod" in g["parts"]:
        s = have["mod_bipod"] = copy.deepcopy(next(x for x in items[SV98]["_props"]["Slots"] if x["_name"] == "mod_bipod"))
        s["_id"], s["_parent"] = nid(w["name"] + "/Slots/mod_bipod"), it["_id"]
    on = {k: p["on"] for k, p in g["parts"].items() if "on" in p}   # parts that sit on another part (a rear sight on the dust cover)
    if "rail" in g["parts"]:
        s = have["mod_mount"] = copy.deepcopy(have["mod_mount_000"])
        s.update({"_name": "mod_mount", "_id": nid(w["name"] + "/Slots/mod_mount"), "_required": False})
    game = g.get("game_parts", {})
    it["_props"]["Slots"] = [have[SLOT[k]] for k in list(g["parts"]) + list(game) if k not in on]
    for k, parent in on.items():
        s, host = have[SLOT[k]], out[part_id(key, parent)]
        s["_id"], s["_parent"], s["_required"] = nid(host["_name"] + "/Slots/" + SLOT[k]), host["_id"], False
        host["_props"]["Slots"] = [x for x in host["_props"].get("Slots") or [] if x["_name"] != SLOT[k]] + [s]
    for k in list(g["parts"]) + list(game):
        more = [part_id(*m[1:].split("/")) if m[0] == "@" else m for m in w["also_fits"].get(k, [])]
        assert all(m in items or m.startswith(tuple(nid(q["prefab"]) for x in pack["guns"].values() for q in x["parts"].values())) for m in more), more
        own = part_id(key, k)
        ids = [own] + [m for m in more if m != own]
        allow(have[SLOT[k]], ids + [old for old, like in retired if like in ids])
items.update(out)
save(ITEMS, doc)
for lang in ("en", "ru"):
    p = os.path.join(ws, "locales", lang, "global.json")
    d = load(p)
    for i, t in texts.items():
        d["data"]["templates"]["node_" + i] = dict(zip(("Name", "ShortName", "Description"), t[lang]))
    for old, like in retired:
        d["data"]["templates"]["node_" + old] = copy.deepcopy(d["data"]["templates"]["node_" + like])
    save(p, d)

# ---- Prapor
p = os.path.join(ws, "assort", PRAPOR + ".json")
a = load(p)
d = a.get("data", a)


def remove(prefix):
    gone = {x["_id"] for x in d["items"] if x["_id"].startswith(prefix)}
    d["items"] = [x for x in d["items"] if x["_id"] not in gone]
    for i in gone:
        d["barter_scheme"].pop(i, None)
        d["loyal_level_items"].pop(i, None)


mine = nid("assort")[:8]
remove(mine)
aid = lambda key: mine + nid("assort/" + key)[8:]


def offer(key, tpl, price, count, children=(), level=1):
    root = aid(key)
    d["items"].append({"_id": root, "_tpl": tpl, "parentId": "hideout", "slotId": "hideout", "upd": {"StackObjectsCount": count}})
    for path, c in children:  # "slot", or "slot/slot" on one of its parts
        host, _, slot = path.rpartition("/")
        d["items"].append({"_id": aid(key + "/" + path), "_tpl": c, "parentId": aid(key + "/" + host) if host else root, "slotId": slot, "upd": {"StackObjectsCount": 1}})
    d["barter_scheme"][root] = [[{"count": price, "_tpl": RUB}]]
    d["loyal_level_items"][root] = level
    back = items[tpl]["_props"]["CreditsPrice"] + sum(items[c]["_props"]["CreditsPrice"] for _, c in children)
    print("offer %-46s costs %6d, sells for %6d" % (items[tpl]["_name"], price, back))
    assert back < price, "resale profit"


for key, g in pack["guns"].items():
    offer(key, nid(g["item"]["name"]), g["item"]["price"], 20, [((SLOT[p["on"]] + "/" if "on" in p else "") + SLOT[k], part_id(key, k)) for k, p in list(g["parts"].items()) + list(g.get("game_parts", {}).items())])
    for k, q in g["parts"].items():
        offer(key + "/" + k, part_id(key, k), q["item"]["price"], 50)
for e in pack.get("extra_offers", []):
    offer(e["key"], e["tpl"], e["price"], e["count"], level=e["level"])
ids = [x["_id"] for x in d["items"]]
assert len(ids) == len(set(ids))
save(p, a)
nid.save()
