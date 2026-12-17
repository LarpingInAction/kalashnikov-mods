"""Lay out the Bundle Importer exports of a weapon port whose source is one of the alpha's own weapons (same Unity
version, so only the animator needs the plan/transplant route).

Usage: python -I ak19_prepare_exports.py <work dir> <model export (built)> <container export> <event data export>
       <guid> <name>       (name: e.g. weapon_ak19_545x39)

Writes <work dir>/{model,simple,muzzle_default,muzzleflash,event_data,container}/ and <work dir>/import_1.txt
(model, simple, muzzles), import_2.txt (event data), import_3.txt (container): "<export dir>|Assets" lines for
BundleImporterWindow.BatchBuild -bundleExportList. Project paths:
  Assets/Content/port/<name>/...                 model, simple model, muzzle prefabs, event data, Anim/ (controller)
  Assets/Content/mods/<guid>/items/<name>_container.prefab   (Build Mod makes it the item's bundle)
"""
import copy, json, os, shutil, sys

work, model_dir, cont_dir, ev_dir, guid, name = sys.argv[1:7]
port = "Content/port/" + name
anim = "Assets/Content/port/" + (sys.argv[7] if len(sys.argv) > 7 else name) + "/Anim"  # [7]: use another port's controller (same source weapon)
anim_name = sys.argv[7] if len(sys.argv) > 7 else name
ctrl_path = anim + "/" + anim_name + ".controller"
ov_path = anim + "/" + anim_name + "_simple.generated.overrideController"
os.makedirs(work, exist_ok=True)
ref = lambda v: v.get("$ref") if isinstance(v, dict) else None


def load(d):
    return json.load(open(os.path.join(d, "prefab.json"), encoding="utf-8"))


def save(d, doc):
    with open(os.path.join(d, "prefab.json"), "w", encoding="utf-8") as f:
        json.dump(doc, f, indent=1)


def fresh(sub, src_dir):
    d = os.path.join(work, sub)
    if os.path.isdir(d):
        shutil.rmtree(d)
    shutil.copytree(src_dir, d)
    return d


def reachable(objs, root):
    seen, stack = set(), [root]
    while stack:
        k = stack.pop()
        if k in seen or k not in objs or objs[k] is None:
            continue
        seen.add(k)
        o = objs[k]
        if o["class"] == "GameObject":
            stack.extend(o["data"].get("components", []))
        txt = json.dumps(o.get("data", {}))
        i = 0
        while True:
            i = txt.find('"$ref": "', i)
            if i < 0:
                break
            j = txt.find('"', i + 9)
            stack.append(txt[i + 9:j])
            i = j
    return seen


def root_by_name(doc, n):
    objs = doc["objects"]
    for k, o in objs.items():
        if o and o["class"] == "GameObject" and o["data"].get("m_Name") == n:
            for c in o["data"].get("components", []):
                if objs.get(c) and objs[c]["class"] == "Transform" and not ref(objs[c]["data"].get("m_Father")):
                    return k
    sys.exit("no root " + n)


prefab_of = {}

# model (already built by ak19_build_export.py)
d = fresh("model", model_dir)
doc = load(d)
mroot = doc["objects"][doc["root"]]["data"]["m_Name"]
doc["container"] = port + "/" + mroot + ".prefab"
save(d, doc)
prefab_of["model"] = "Assets/" + doc["container"]

# simple model and muzzle prefabs: split out of the container export
cont = load(cont_dir)
src_prefix = None
for k, o in cont["objects"].items():
    if o and o["class"] == "GameObject" and o["data"]["m_Name"].endswith("_wo_launcher_simple.generated"):
        src_prefix = o["data"]["m_Name"][:-len("_wo_launcher_simple.generated")]
for sub, src_name, new_name in (("simple", src_prefix + "_wo_launcher_simple.generated", name + "_wo_launcher_simple.generated"),
                                ("muzzle_default", "muzzle_default", "muzzle_default"),
                                ("muzzleflash", "default_muzzleflash_no_dtk_big", "default_muzzleflash_no_dtk_big")):
    d = fresh(sub, cont_dir)
    doc = load(d)
    r = root_by_name(doc, src_name)
    keep = reachable(doc["objects"], r)
    doc["objects"] = {k: v for k, v in doc["objects"].items() if k in keep}
    doc["root"] = r
    doc["objects"][r]["data"]["m_Name"] = new_name
    doc["container"] = port + "/" + new_name + ".prefab"
    save(d, doc)
    prefab_of[sub] = "Assets/" + doc["container"]
    print(sub, len(doc["objects"]), "objects ->", prefab_of[sub])

# event data: its entries name the controller -> the rebuilt one
d = fresh("event_data", ev_dir)
doc = load(d)
ev_name = name + "_event_data"
doc["objects"][doc["root"]]["data"]["m_Name"] = ev_name
n = 0
for k, o in doc["objects"].items():
    if o and o["class"] == "AnimatorController":
        o["asset"] = ctrl_path
        n += 1
doc["container"] = port + "/" + ev_name + ".prefab"
save(d, doc)
prefab_of["event_data"] = "Assets/" + doc["container"]
print("event_data: %d controller reference(s) -> %s" % (n, ctrl_path))

# container: every other root and the animator assets point at project assets
d = fresh("container", cont_dir)
doc = load(d)
objs = doc["objects"]
redirect = {src_prefix + "_wo_launcher": prefab_of["model"],
            src_prefix + "_wo_launcher_simple.generated": prefab_of["simple"],
            "muzzle_default": prefab_of["muzzle_default"],
            "default_muzzleflash_no_dtk_big": prefab_of["muzzleflash"],
            src_prefix + "_event_data": prefab_of["event_data"]}
for rn, asset in redirect.items():
    r = root_by_name(doc, rn)
    drop = reachable(objs, r) - {r}
    # keep assets other roots still use (textures/materials of the muzzle jet...) : only drop this root's own tree
    tree = set()
    stack = [r]
    while stack:
        g = stack.pop()
        if g in tree or objs.get(g) is None or objs[g]["class"] != "GameObject":
            continue
        tree.add(g)
        for c in objs[g]["data"].get("components", []):
            tree.add(c)
            if objs.get(c) and objs[c]["class"] == "Transform":
                for ch in objs[c]["data"].get("m_Children", []):
                    t = ref(ch)
                    for gk, go in objs.items():
                        if go and go["class"] == "GameObject" and t in go["data"].get("components", []):
                            stack.append(gk)
    keep_comp = None
    if rn.endswith("_event_data"):
        # WeaponPrefab._eventData names the MecanimEventData component: keep it as a redirect to the prefab
        for c in objs[r]["data"].get("components", []):
            if objs.get(c) and objs[c]["class"] == "MonoBehaviour":
                keep_comp = c
    for k in tree:
        if k != r and k != keep_comp:
            objs.pop(k, None)
    objs[r] = {"class": "GameObject", "name": rn, "asset": asset, "data": {}}
    if keep_comp:
        mb = objs[keep_comp]
        objs[keep_comp] = {"class": "MonoBehaviour", "name": mb.get("name", ""), "asset": asset,
                           "data": {"m_Script": mb["data"].get("m_Script")}}
    print("container: root %s -> %s" % (rn, asset))
for k, o in objs.items():
    if o and o["class"] == "AnimatorController":
        o["asset"] = ctrl_path
    elif o and o["class"] == "AnimatorOverrideController":
        o["asset"] = ov_path
croot = doc["root"]
objs[croot]["data"]["m_Name"] = name + "_container"
doc["container"] = "Content/mods/%s/items/%s_container.prefab" % (guid, name)
save(d, doc)
print("container ->", "Assets/" + doc["container"])

for i, subs in enumerate((["model", "simple", "muzzle_default", "muzzleflash"], ["event_data"], ["container"]), 1):
    with open(os.path.join(work, "import_%d.txt" % i), "w", encoding="ascii") as f:
        for s in subs:
            f.write(os.path.join(work, s).replace("\\", "/") + "|Assets\n")
print("bundle", ("assets/content/mods/%s/items/%s_container.bundle" % (guid, name)).lower())
