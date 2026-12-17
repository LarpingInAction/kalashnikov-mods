"""AK-19 item templates, texts and a trader offer in a mod workspace (Recon SDK Mods/<guid>/Workspace).
Item, slot and offer ids come from item_ids.json (item_ids.py), so re-running replaces the same entries.

Usage: python -I ak19_items.py <workspace> <guid>
"""
import copy, glob, json, os, sys
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))  # python -I leaves the script's folder out
from item_ids import Ids

ws, guid = sys.argv[1], sys.argv[2]
ITEMS = os.path.join(ws, "static", "items.json")
items = json.load(open(ITEMS, encoding="utf-8"))
bundle = lambda n: "assets/content/mods/%s/items/%s.bundle" % (guid, n)


nid = Ids(guid, "ak19")


AMMO_556 = ["54527a984bdc2d4e668b4567", "54527ac44bdc2d36668b4567", "m995"]   # the M4A1's chamber list
AK_GRIPS = ["5649ad3f4bdc2df8348b4585", "5649ade84bdc2d1b2b8b4587", "57e3dba62459770f0c32322b", "5649ae4a4bdc2d1b2b8b4588"]

PARTS = {  # key: (template id, prefab/bundle name, en name, en short, ru name, ru short, description en, description ru)
    "receiver":  ("5649af884bdc2d1b2b8b4589", "reciever_ak19_izhmash_ak19_std",
                  "AK-19 dust cover with rail", "AK-19 cover", "Крышка ствольной коробки АК-19 с планкой", "Крышка АК-19",
                  "Standard AK-19 dust cover with an integrated Picatinny rail for optics.",
                  "Штатная крышка ствольной коробки АК-19 с интегрированной планкой Пикатинни для прицелов."),
    "handguard": ("5648b4534bdc2d3d1c8b4580", "handguard_ak19_izhmash_ak19_std",
                  "AK-19 handguard", "AK-19 HG", "Цевье АК-19", "Цевье АК-19",
                  "Standard AK-19 handguard with rails for foregrips, lights, lasers and optics.",
                  "Штатное цевье АК-19 с планками для рукояток, фонарей, ЛЦУ и прицелов."),
    "sight":     ("5649b0544bdc2d1b2b8b458a", "sight_rear_ak19_izhmash_ak19_std",
                  "AK-19 rear sight", "AK-19 RS", "Целик АК-19", "Целик АК-19",
                  "Standard detachable diopter rear sight of the AK-19. Mounts on the rail of the dust cover.",
                  "Штатный съемный диоптрический целик АК-19. Устанавливается на планку крышки ствольной коробки."),
    "grip":      ("5649ade84bdc2d1b2b8b4587", "pistolgrip_ak19_izhmash_ak19_std",
                  "AK-19 pistol grip", "AK-19 grip", "Пистолетная рукоятка АК-19", "Рукоятка АК-19",
                  "Standard polymer pistol grip of the AK-19.", "Штатная полимерная пистолетная рукоятка АК-19."),
    "stock":     ("5649b0fc4bdc2d17108b4588", "stock_ak19_izhmash_ak19_std",
                  "AK-19 stock", "AK-19 stock", "Приклад АК-19", "Приклад АК-19",
                  "Standard adjustable folding stock of the AK-19.", "Штатный складной регулируемый приклад АК-19."),
    "mag":       ("55d480c04bdc2d1d4e8b456a", "mag_ak19_izhmash_std_556x45_30",
                  "AK-19 30-round 5.56x45 magazine", "AK-19 5.56", "Магазин АК-19 5.56x45 на 30 патронов", "АК-19 5.56",
                  "30-round polymer magazine for the AK-19 in 5.56x45 NATO.",
                  "30-зарядный полимерный магазин для АК-19 под патрон 5.56x45 NATO."),
    "muzzle":    ("5649aa744bdc2ded0b8b457e", "muzzle_ak19_izhmash_std_556x45",
                  "AK-19 5.56x45 muzzle brake", "AK-19 MB", "Дульный тормоз АК-19 5.56x45", "ДТК АК-19",
                  "Standard muzzle brake-compensator of the AK-19.", "Штатный дульный тормоз-компенсатор АК-19."),
}
WEAPON = ("5644bd2b4bdc2d3b4c8b4572", "weapon_ak19_545x39_container", "weapon_izhmash_ak19_556x45",
          "Kalashnikov AK-19 5.56x45 assault rifle", "AK-19", "Автомат Калашникова АК-19 5.56x45", "АК-19",
          "Assault rifle of the AK-12 family chambered in 5.56x45 NATO, with a folding adjustable stock and rails for "
          "optics and attachments.",
          "Автомат семейства АК-12 под патрон 5.56x45 NATO, со складным регулируемым прикладом и планками для прицелов "
          "и навесного оборудования.")

ids = {k: nid(v[1]) for k, v in PARTS.items()}
ids["weapon"] = nid(WEAPON[2])
taken = set(items) - set(ids.values())
assert not (set(ids.values()) & taken), "id collision"
node = lambda i: "node:" + i


def clone(tpl_id, new_id, name, props):
    it = copy.deepcopy(items[tpl_id])
    it["_id"] = new_id
    it["_name"] = name
    it["_props"].update(props)
    for group in ("Slots", "Chambers", "Cartridges"):
        for s in it["_props"].get(group, []) or []:
            s["_id"] = nid(name + "/" + group + "/" + s["_name"])
            s["_parent"] = new_id
    return it


def set_filter(slot, ids_):
    slot["_props"]["filters"][0]["Filter"] = [node(i) for i in ids_]


# traders pay the base price (CreditsPrice) of an item plus its attachments: keep it below what Prapor charges
RESALE = {"receiver": 5200, "handguard": 6200}

out = {}
for k, (tpl, pref, en, ens, ru, rus, den, dru) in PARTS.items():
    it = clone(tpl, ids[k], pref, {"Name": ru, "ShortName": rus, "Description": dru, "Prefab": {"path": bundle(pref), "rcid": ""}})
    if k == "mag":
        set_filter(it["_props"]["Cartridges"][0], AMMO_556)
        it["_props"]["Cartridges"][0]["_max_count"] = 30
    if k in RESALE:
        it["_props"]["CreditsPrice"] = RESALE[k]
    if k == "handguard":  # no side rails on the AK-19's handguard: anything there would sit in the hand
        it["_props"]["Slots"] = [s for s in it["_props"]["Slots"] if s["_name"] not in ("mod_tactical_001", "mod_tactical_002")]
    if k == "receiver":  # the rear sight clamps to the dust cover's rail and comes off
        s = copy.deepcopy(next(x for x in items[WEAPON[0]]["_props"]["Slots"] if x["_name"] == "mod_sight_rear"))
        s["_id"], s["_parent"], s["_required"] = nid(pref + "/Slots/mod_sight_rear"), ids[k], False
        set_filter(s, [ids["sight"]])
        it["_props"]["Slots"] = [x for x in it["_props"]["Slots"] if x["_name"] != "mod_sight_rear"] + [s]
    out[k] = it

w = clone(WEAPON[0], ids["weapon"], WEAPON[2], {
    "Name": WEAPON[5], "ShortName": WEAPON[6], "Description": WEAPON[8],
    "Prefab": {"path": bundle(WEAPON[1]), "rcid": ""}, "ammoCaliber": "Caliber556x45NATO",
    "defMagType": node(ids["mag"]), "Weight": 2.3})
set_filter(w["_props"]["Chambers"][0], AMMO_556)
keep = {"mod_handguard": [ids["handguard"]], "mod_muzzle": [ids["muzzle"]], "mod_pistol_grip": [ids["grip"]] + AK_GRIPS,
        "mod_reciever": [ids["receiver"]], "mod_stock": [ids["stock"]], "mod_magazine": [ids["mag"]]}
w["_props"]["Slots"] = [s for s in w["_props"]["Slots"] if s["_name"] in keep]
for s in w["_props"]["Slots"]:
    set_filter(s, keep[s["_name"]])
out["weapon"] = w

for k, it in out.items():
    items[it["_id"]] = it
with open(ITEMS, "w", encoding="utf-8") as f:
    json.dump(items, f, ensure_ascii=False, indent=1)
for k, it in out.items():
    print("%-9s %s %-36s slots %s" % (k, it["_id"], it["_name"], [(s["_name"], len(s["_props"]["filters"][0]["Filter"])) for s in it["_props"].get("Slots", [])]))

# ---- texts
names = {k: (v[2], v[3], v[6], v[4], v[5], v[7]) for k, v in PARTS.items()}
names["weapon"] = (WEAPON[3], WEAPON[4], WEAPON[7], WEAPON[5], WEAPON[6], WEAPON[8])
for lang in ("en", "ru"):
    p = os.path.join(ws, "locales", lang, "global.json")
    g = json.load(open(p, encoding="utf-8"))
    for k, (en, ens, den, ru, rus, dru) in names.items():
        g["data"]["templates"]["node_" + ids[k]] = ({"Name": en, "ShortName": ens, "Description": den} if lang == "en"
                                                    else {"Name": ru, "ShortName": rus, "Description": dru})
    with open(p, "w", encoding="utf-8") as f:
        json.dump(g, f, ensure_ascii=False, indent=1)
print("texts: en, ru")

# ---- Prapor: an assembled AK-19, each part, magazines (roubles, loyalty 1)
RUB = "5449016a4bdc2d6f028b456f"
p = os.path.join(ws, "assort", "54cb50c76803fa8b248b4571.json")
a = json.load(open(p, encoding="utf-8"))
d = a.get("data", a)
mine = {i for i in [x["_id"] for x in d["items"]] if i.startswith(nid("assort")[:8])}
d["items"] = [x for x in d["items"] if x["_id"] not in mine and x.get("parentId") not in mine]
for i in mine:
    d["barter_scheme"].pop(i, None)
    d["loyal_level_items"].pop(i, None)
aid = lambda key: nid("assort")[:8] + nid("assort/" + key)[8:]


def offer(key, tpl, price, count, children=(), level=1):
    root = aid(key)
    d["items"].append({"_id": root, "_tpl": tpl, "parentId": "hideout", "slotId": "hideout", "upd": {"StackObjectsCount": count}})
    for path, ctpl in children:  # "slot" on the offer itself, "slot/slot" on one of its parts
        on, _, slot_id = path.rpartition("/")
        d["items"].append({"_id": aid(key + "/" + path), "_tpl": ctpl, "parentId": aid(key + "/" + on) if on else root, "slotId": slot_id, "upd": {"StackObjectsCount": 1}})
    d["barter_scheme"][root] = [[{"count": price, "_tpl": RUB}]]
    d["loyal_level_items"][root] = level


offer("ak19", ids["weapon"], 52000, 20, [("mod_handguard", ids["handguard"]), ("mod_muzzle", ids["muzzle"]),
                                         ("mod_pistol_grip", ids["grip"]), ("mod_reciever", ids["receiver"]),
                                         ("mod_reciever/mod_sight_rear", ids["sight"]),
                                         ("mod_stock", ids["stock"]), ("mod_magazine", ids["mag"])])
for k, price in (("receiver", 6500), ("sight", 1600), ("handguard", 7800), ("grip", 1900), ("stock", 5200), ("mag", 2900), ("muzzle", 2400)):
    offer(k, ids[k], price, 50)
# 5.56x45 for it (nobody sells loose M193 otherwise): priced like his 5.45, M995 at his third level like 5.45 BP
for k, tpl, price, count, level in (("m193ball", AMMO_556[0], 9, 900, 1), ("m193fmj", AMMO_556[1], 12, 900, 1), ("m995", AMMO_556[2], 60, 400, 3)):
    offer(k, tpl, price, count, level=level)


def base_price(root):
    it = next(x for x in d["items"] if x["_id"] == root)
    return items[it["_tpl"].replace("node:", "")]["_props"].get("CreditsPrice", 0) + sum(
        base_price(x["_id"]) for x in d["items"] if x.get("parentId") == root)

ours = set(ids.values()) | set(AMMO_556)
for x in d["items"]:   # none of our items may sell back for as much as it costs; the game's own ammo is only reported
    if x.get("parentId") == "hideout" and x["_tpl"].replace("node:", "") in ours:
        cost = [c for c in d["barter_scheme"][x["_id"]][0] if c["_tpl"].replace("node:", "") == RUB]
        if cost:
            print("offer %-34s costs %6d, sells for %6d" % (items[x["_tpl"].replace("node:", "")]["_name"], cost[0]["count"], base_price(x["_id"])))
            if base_price(x["_id"]) >= cost[0]["count"]:
                assert x["_tpl"].replace("node:", "") in AMMO_556, "resale profit on " + x["_tpl"]
                print("  WARNING: sells for more than it costs")
with open(p, "w", encoding="utf-8") as f:
    json.dump(a, f, ensure_ascii=False, indent=1)
nid.save()
print("Prapor: AK-19 (assembled), 7 parts and 5.56x45 ammo on sale")
