"""Build a weapon part export (Bundle Importer format) from one of the alpha's part exports used as a template
(PreviewPivot, LODGroup, LOD meshes, collider, slot transforms, grip poses) and pieces of a Blender dump in the
weapon's space (blend_dump_weapon_space.py / split_dump.py).

The part sits at a slot of the weapon at <slot> (weapon space). Every mesh node gets the pieces in its own frame;
the part root's frame is the weapon frame turned -90 degrees about X (the alpha's convention: a weapon-space offset
(x, y, z) from the slot is (x, z, -y) in the part root), so the listed child transforms are moved to weapon-space
points; their rotations stay the template's. Box colliders are fitted to the new mesh.

Usage: python -I build_part_export.py <template export> <dump.json> <out dir> <spec.json>
spec.json: {"name": "<new root name>", "slot": [x,y,z], "pieces": ["<dump object>", ...],
            "children": {"<template child name>": [x,y,z] (weapon space), ...},
            "drop_children": ["<template child name>", ...],
            "materials": {"<blender material>": {"color": [r,g,b], "gloss": g}}}
"""
import copy, json, math, os, shutil, sys
from PIL import Image

tpl, dump_path, out, spec_path = sys.argv[1:5]
spec = json.load(open(spec_path, encoding="utf-8"))
doc = json.load(open(os.path.join(tpl, "prefab.json"), encoding="utf-8"))
dump = json.load(open(dump_path, encoding="utf-8"))
objs = doc["objects"]
ref = lambda v: v.get("$ref") if isinstance(v, dict) else None
slot = spec["slot"]
old_root_name = objs[doc["root"]]["data"]["m_Name"]
new_name = spec["name"]

go_tr, tr_go, go_name = {}, {}, {}
for k, o in objs.items():
    if o and o["class"] == "GameObject":
        go_name[k] = o["data"]["m_Name"]
        for c in o["data"].get("components", []):
            if objs.get(c) and objs[c]["class"] == "Transform":
                go_tr[k] = c
                tr_go[c] = k


def mat_of(tr):
    d = objs[tr]["data"]
    p, q, s = d["m_LocalPosition"], d["m_LocalRotation"], d["m_LocalScale"]
    x, y, z, w = q["x"], q["y"], q["z"], q["w"]
    r = [[1 - 2 * (y * y + z * z), 2 * (x * y - z * w), 2 * (x * z + y * w)],
         [2 * (x * y + z * w), 1 - 2 * (x * x + z * z), 2 * (y * z - x * w)],
         [2 * (x * z - y * w), 2 * (y * z + x * w), 1 - 2 * (x * x + y * y)]]
    return [[r[i][0] * s["x"], r[i][1] * s["y"], r[i][2] * s["z"], [p["x"], p["y"], p["z"]][i]] for i in range(3)] + [[0, 0, 0, 1]]


def mul(a, b):
    return [[sum(a[i][k] * b[k][j] for k in range(4)) for j in range(4)] for i in range(4)]


def inv(m):
    a = [row[:3] for row in m[:3]]
    det = (a[0][0] * (a[1][1] * a[2][2] - a[1][2] * a[2][1]) - a[0][1] * (a[1][0] * a[2][2] - a[1][2] * a[2][0])
           + a[0][2] * (a[1][0] * a[2][1] - a[1][1] * a[2][0]))
    ia = [[(a[(j + 1) % 3][(i + 1) % 3] * a[(j + 2) % 3][(i + 2) % 3] - a[(j + 1) % 3][(i + 2) % 3] * a[(j + 2) % 3][(i + 1) % 3]) / det
           for j in range(3)] for i in range(3)]
    t = [m[0][3], m[1][3], m[2][3]]
    return [ia[i] + [-sum(ia[i][k] * t[k] for k in range(3))] for i in range(3)] + [[0, 0, 0, 1]]


def in_root(g):
    """matrix of g in the part root's frame (root itself excluded)"""
    if g == doc["root"]:
        return [[1, 0, 0, 0], [0, 1, 0, 0], [0, 0, 1, 0], [0, 0, 0, 1]]
    m = mat_of(go_tr[g])
    tr = go_tr[g]
    while True:
        f = ref(objs[tr]["data"].get("m_Father"))
        if not f or tr_go.get(f) == doc["root"]:
            return m
        m = mul(mat_of(f), m)
        tr = f


def w2root(p):
    d = [p[0] - slot[0], p[1] - slot[1], p[2] - slot[2]]
    return [d[0], d[2], -d[1]]


# ---- output folder, materials (as ak19_build_export.py)
if os.path.isdir(out):
    shutil.rmtree(out)
shutil.copytree(tpl, out)
os.makedirs(os.path.join(out, "textures"), exist_ok=True)
# the game's weapon shader (with a _SpecMap), not the LOD1's default "Standard" material some templates list first
_mats = [o for o in objs.values() if o and o["class"] == "Material"]
template_mat = next((m for m in _mats if "_SpecMap" in m["data"]["textures"]), _mats[0])
prefix = new_name


PX = spec.get("prefix", "ak19")  # texture and material names


def png(name, rgba):
    rel = "textures/%s.png" % name
    Image.new("RGBA", (8, 8), tuple(int(round(c * 255)) for c in rgba)).save(os.path.join(out, rel))
    return rel


def tex(key, name, rel, normal=False, linear=False):
    t = {"class": "Texture2D", "name": name, "file": rel,
         "settings": {"m_FilterMode": 1, "m_Aniso": 1, "m_MipBias": 0.0, "m_WrapMode": 0},
         "mipmaps": True, "width": 8, "height": 8, "colorSpace": 0 if (normal or linear) else 1,
         "lightmapFormat": 3 if normal else 0, "format": 12}
    if normal:
        t["normal"] = True
    objs[key] = t
    return {"$ref": key}


# one shine for the whole gun (the templates come from different weapons): the maps make the differences
SHINE = {"_Glossness": 0.70, "_Specularness": 0.92}


def unify(mat):
    mat["data"]["floats"].update(SHINE)
    mat["data"]["colors"]["_Color"] = [1.0, 1.0, 1.0, 1.0]
    mat["data"]["colors"]["_ReflectColor"] = [0.5, 0.5, 0.5, 0.5]


def image(name, path, normal=False, linear=False):
    """a baked texture (ak19_pack_textures.py) copied into the export"""
    rel = "textures/%s.png" % name
    shutil.copyfile(path, os.path.join(out, rel))
    r = tex("ak19:img_" + name, name, rel, normal, linear)
    t = objs[r["$ref"]]
    t["width"], t["height"] = Image.open(path).size
    t["settings"]["m_Aniso"] = 5
    return r


def baked(set_name, folder):
    folder = os.path.join(os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__)))), folder)  # relative to the SDK
    f = lambda k: os.path.join(folder, "%s_%s.png" % (set_name, k))
    return (image(PX + "_%s_diff" % set_name, f("diff")), image(PX + "_%s_nrm" % set_name, f("nrm"), normal=True),
            image(PX + "_%s_spec" % set_name, f("spec"), linear=True))


flat = tex("ak19:tex_nrm", PX + "_flat_nrm", png(PX + "_flat_nrm", (0.5, 0.5, 1.0, 1.0)), normal=True)
mat_keys = {}
for mname, m in spec["materials"].items():
    safe = "".join(ch if ch.isalnum() else "_" for ch in mname)
    mat = copy.deepcopy(template_mat)
    mat["name"] = PX + "_" + safe
    tx = mat["data"]["textures"]
    if "baked" in m:
        for slot_name, r in zip(("_MainTex", "_BumpMap", "_SpecMap"), baked(mname, m["baked"])):
            tx[slot_name] = {"texture": r, "scale": [1.0, 1.0], "offset": [0.0, 0.0]}
        unify(mat)
        objs["ak19:mat_" + safe] = mat
        mat_keys[mname] = "ak19:mat_" + safe
        continue
    col, g = m["color"], m.get("gloss", 0.5)
    # like the game's weapon textures: the diffuse alpha is the reflection/specular mask (theirs average 0.18-0.31;
    # an opaque 1.0 made the parts mirror the sky, light grey in game) and the _SpecMap ("..._gloss") is bright grey
    tx["_MainTex"] = {"texture": tex("ak19:diff_" + safe, PX + "_%s_diff" % safe, png(PX + "_%s_diff" % safe, (col[0], col[1], col[2], 0.12 + 0.25 * g))), "scale": [1.0, 1.0], "offset": [0.0, 0.0]}
    tx["_BumpMap"] = {"texture": flat, "scale": [1.0, 1.0], "offset": [0.0, 0.0]}
    sp = 0.45 + 0.35 * g
    tx["_SpecMap"] = {"texture": tex("ak19:spec_" + safe, PX + "_%s_spec" % safe, png(PX + "_%s_spec" % safe, (sp, sp, sp, 1.0)), linear=True), "scale": [1.0, 1.0], "offset": [0.0, 0.0]}
    mat["data"]["colors"]["_Color"] = [1.0, 1.0, 1.0, 1.0]
    objs["ak19:mat_" + safe] = mat
    mat_keys[mname] = "ak19:mat_" + safe

# ---- meshes
tris = [t for p in spec["pieces"] for t in dump[p]]
mesh_nodes = {}
for k, o in objs.items():
    if o and o["class"] == "MeshFilter":
        mesh_nodes[ref(o["data"]["m_GameObject"])] = (k, ref(o["data"]["m_Mesh"]))
renderer_of = {ref(o["data"]["m_GameObject"]): k for k, o in objs.items() if o and o["class"] == "MeshRenderer"}
collider_of = {ref(o["data"]["m_GameObject"]): k for k, o in objs.items() if o and o["class"] == "BoxCollider"}

for g, (mf, mk) in mesh_nodes.items():
    to_local = inv(in_root(g))
    rot = [row[:3] for row in to_local[:3]]
    verts, normals, tangents, uvs, index, subs = [], [], [], [], {}, {}
    for t in tris:
        ids = []
        for corner in t["c"]:
            p, n, uv = corner[:3]
            rp = w2root(p)
            lp = [sum(to_local[i][j] * rp[j] for j in range(3)) + to_local[i][3] for i in range(3)]
            rn = [n[0], n[2], -n[1]]
            ln = [sum(rot[i][j] * rn[j] for j in range(3)) for i in range(3)]
            l = math.sqrt(sum(c * c for c in ln)) or 1.0
            ln = [c / l for c in ln]
            tan = None
            if len(corner) > 3:  # baked sets: the tangent the normal map was baked with (x, y, z, sign)
                q = corner[3]
                rt = [q[0], q[2], -q[1]]
                tan = [sum(rot[i][j] * rt[j] for j in range(3)) for i in range(3)] + [q[3]]
            key = tuple(round(c, 6) for c in lp) + tuple(round(c, 4) for c in ln) + tuple(round(c, 5) for c in uv) + tuple(round(c, 2) for c in tan or ())
            if key not in index:
                index[key] = len(verts)
                verts.append(lp); normals.append(ln); uvs.append(uv)
                a = [1.0, 0.0, 0.0] if abs(ln[0]) < 0.9 else [0.0, 1.0, 0.0]
                tg = [a[1] * ln[2] - a[2] * ln[1], a[2] * ln[0] - a[0] * ln[2], a[0] * ln[1] - a[1] * ln[0]]
                tl = math.sqrt(sum(c * c for c in tg)) or 1.0
                tangents.append(tan or [tg[0] / tl, tg[1] / tl, tg[2] / tl, -1.0])
            ids.append(index[key])
        a, b, c = ids
        if len({a, b, c}) < 3:
            continue
        e1 = [verts[b][i] - verts[a][i] for i in range(3)]
        e2 = [verts[c][i] - verts[a][i] for i in range(3)]
        cr = [e1[1] * e2[2] - e1[2] * e2[1], e1[2] * e2[0] - e1[0] * e2[2], e1[0] * e2[1] - e1[1] * e2[0]]
        ns = [normals[a][i] + normals[b][i] + normals[c][i] for i in range(3)]
        if sum(cr[i] * ns[i] for i in range(3)) < 0:
            b, c = c, b
        subs.setdefault(t["m"], []).extend([a, b, c])
    order = sorted(subs)
    node = go_name[g].replace(old_root_name, new_name)
    m = {"name": node, "vertices": verts, "normals": normals, "tangents": tangents, "colors": [],
         "submeshes": [subs[k] for k in order], "bindposes": [], "boneWeights": [], "uv0": uvs, "uv1": [], "uv2": [], "uv3": []}
    with open(os.path.join(out, objs[mk]["file"]), "w", encoding="utf-8") as f:
        json.dump(m, f)
    objs[mk]["name"] = node
    objs[renderer_of[g]]["data"]["m_Materials"] = [{"$ref": mat_keys[k]} for k in order]
    if g in collider_of:
        mn = [min(v[i] for v in verts) for i in range(3)]
        mx = [max(v[i] for v in verts) for i in range(3)]
        cd = objs[collider_of[g]]["data"]
        cd["m_Center"] = {"x": (mn[0] + mx[0]) / 2, "y": (mn[1] + mx[1]) / 2, "z": (mn[2] + mx[2]) / 2}
        cd["m_Size"] = {"x": mx[0] - mn[0], "y": mx[1] - mn[1], "z": mx[2] - mn[2]}
    print("mesh %-40s %5d verts %5d tris %s" % (node, len(verts), sum(len(s) for s in subs.values()) // 3, order))

# ---- icon framing: PreviewPivot.pivotPosition is the centre of the part's model in the root frame (exactly so on
# the alpha's parts); the template's value would frame the icon on the template's model
allv = []
for g, (mf, mk) in mesh_nodes.items():
    if "LOD1" in go_name[g] and len(mesh_nodes) > 1:
        continue
    allv += json.load(open(os.path.join(out, objs[mk]["file"]), encoding="utf-8"))["vertices"]
if allv:
    mn = [min(v[i] for v in allv) for i in range(3)]
    mx = [max(v[i] for v in allv) for i in range(3)]
    c = [(mn[i] + mx[i]) / 2 for i in range(3)]  # mesh-local = weapon-space offset from the slot
    for k, o in objs.items():
        if o and o["class"] == "MonoBehaviour" and "pivotPosition" in o["data"]:
            o["data"]["pivotPosition"] = {"x": c[0], "y": c[2], "z": -c[1]}
            print("icon pivot -> root (%.4f, %.4f, %.4f)" % (c[0], c[2], -c[1]))

# ---- child transforms
by_name = {v: k for k, v in go_name.items()}
for child, like in spec.get("new_children", {}).items():  # an attachment point the template lacks: a copy of another
    g, tr = by_name[like], go_tr[by_name[like]]
    ng, nt = "ak19:go_" + child, "ak19:tr_" + child
    objs[ng], objs[nt] = copy.deepcopy(objs[g]), copy.deepcopy(objs[tr])
    objs[ng]["name"] = objs[ng]["data"]["m_Name"] = child
    objs[ng]["data"]["components"] = [nt]
    if "m_Component" in objs[ng]["data"]:
        objs[ng]["data"]["m_Component"] = json.loads(json.dumps(objs[ng]["data"]["m_Component"]).replace(json.dumps(tr), json.dumps(nt)))
    objs[nt]["data"]["m_GameObject"] = {"$ref": ng}
    objs[nt]["data"]["m_Children"] = []
    objs[ref(objs[nt]["data"]["m_Father"])]["data"]["m_Children"].append({"$ref": nt})
    by_name[child], go_tr[ng], tr_go[nt], go_name[ng] = ng, nt, ng, child
for child, wp in spec.get("children", {}).items():
    g = by_name[child]
    rp = w2root(wp)
    objs[go_tr[g]]["data"]["m_LocalPosition"] = {"x": rp[0], "y": rp[1], "z": rp[2]}
    print("child %-18s -> root (%.4f, %.4f, %.4f)" % (child, rp[0], rp[1], rp[2]))
for child in spec.get("drop_children", []):
    g = by_name[child]
    tr = go_tr[g]
    father = ref(objs[tr]["data"].get("m_Father"))
    objs[father]["data"]["m_Children"] = [c for c in objs[father]["data"]["m_Children"] if ref(c) != tr]
    stack = [g]
    while stack:
        x = stack.pop()
        for c in objs[x]["data"].get("components", []):
            if objs.get(c) and objs[c]["class"] == "Transform":
                for ch in objs[c]["data"].get("m_Children", []):
                    stack.extend(k for k, v in go_tr.items() if v == ref(ch))
            objs.pop(c, None)
        objs.pop(x, None)
    print("child %s dropped" % child)

# ---- names
for k, o in objs.items():
    if o and o["class"] == "GameObject" and old_root_name in o["data"]["m_Name"]:
        o["data"]["m_Name"] = o["data"]["m_Name"].replace(old_root_name, new_name)
doc["container"] = spec.get("container", "Content/port/ak19_parts/%s.prefab" % new_name)
with open(os.path.join(out, "prefab.json"), "w", encoding="utf-8") as f:
    json.dump(doc, f, indent=1)
print("written", out, "->", doc["container"])
