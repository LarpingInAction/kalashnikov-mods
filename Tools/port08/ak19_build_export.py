"""Build a weapon model export (export_bundle.py format, for the Bundle Importer) from a source weapon's model export and
a Blender dump (blend_dump_weapon_space.py): the source's skeleton, colliders and animator stay; the meshes of the
listed nodes are replaced by the dumped objects, expressed in each node's own frame (so the animations still move
the right parts); the new meshes get solid-colour materials on the source's shader.

Usage: python -I ak19_build_export.py <source model export dir> <dump.json> <out dir> <new root name> <map.json>
map.json: {"nodes": {"<GameObject name>": ["<blender object>", ...]},
           "materials": {"<blender material>": {"color": [r,g,b] (sRGB 0..1), "gloss": 0..1}},
           "frame": "weapon"}      (the GameObject whose space the dump is in)
"""
import copy, json, math, os, shutil, sys
from PIL import Image

src, dump_path, out, root_name, map_path = sys.argv[1:6]
cfg = json.load(open(map_path, encoding="utf-8"))
doc = json.load(open(os.path.join(src, "prefab.json"), encoding="utf-8"))
dump = json.load(open(dump_path, encoding="utf-8"))
objs = doc["objects"]
ref = lambda v: v.get("$ref") if isinstance(v, dict) else None

# ------------------------------------------------------------------ transforms
go_tr, tr_go, go_name = {}, {}, {}
for k, o in objs.items():
    if o and o["class"] == "GameObject":
        go_name[k] = o["data"]["m_Name"]
        for c in o["data"].get("components", []):
            if objs.get(c) and objs[c]["class"] == "Transform":
                go_tr[k] = c
                tr_go[c] = k
by_name = {}
for g, n in go_name.items():
    by_name.setdefault(n, g)


def mat_of(tr):
    d = objs[tr]["data"]
    p = d.get("m_LocalPosition", {"x": 0, "y": 0, "z": 0})
    q = d.get("m_LocalRotation", {"x": 0, "y": 0, "z": 0, "w": 1})
    s = d.get("m_LocalScale", {"x": 1, "y": 1, "z": 1})
    x, y, z, w = q["x"], q["y"], q["z"], q["w"]
    r = [[1 - 2 * (y * y + z * z), 2 * (x * y - z * w), 2 * (x * z + y * w)],
         [2 * (x * y + z * w), 1 - 2 * (x * x + z * z), 2 * (y * z - x * w)],
         [2 * (x * z - y * w), 2 * (y * z + x * w), 1 - 2 * (x * x + y * y)]]
    sc = [s["x"], s["y"], s["z"]]
    return [[r[i][0] * sc[0], r[i][1] * sc[1], r[i][2] * sc[2], [p["x"], p["y"], p["z"]][i]] for i in range(3)] + [[0, 0, 0, 1]]


def mul(a, b):
    return [[sum(a[i][k] * b[k][j] for k in range(4)) for j in range(4)] for i in range(4)]


def inv(m):
    # affine inverse (rotation*scale part via 3x3 inverse)
    a = [row[:3] for row in m[:3]]
    det = (a[0][0] * (a[1][1] * a[2][2] - a[1][2] * a[2][1]) - a[0][1] * (a[1][0] * a[2][2] - a[1][2] * a[2][0])
           + a[0][2] * (a[1][0] * a[2][1] - a[1][1] * a[2][0]))
    ia = [[(a[(j + 1) % 3][(i + 1) % 3] * a[(j + 2) % 3][(i + 2) % 3] - a[(j + 1) % 3][(i + 2) % 3] * a[(j + 2) % 3][(i + 1) % 3]) / det
           for j in range(3)] for i in range(3)]
    t = [m[0][3], m[1][3], m[2][3]]
    it = [-sum(ia[i][k] * t[k] for k in range(3)) for i in range(3)]
    return [ia[i] + [it[i]] for i in range(3)] + [[0, 0, 0, 1]]


def world(g):
    """matrix of GameObject g in the space of its root"""
    m = mat_of(go_tr[g])
    tr = go_tr[g]
    while True:
        f = ref(objs[tr]["data"].get("m_Father"))
        if not f or f not in tr_go:
            return m
        m = mul(mat_of(f), m)
        tr = f


frame = world(by_name[cfg.get("frame", "weapon")])

# ------------------------------------------------------------------ materials + textures
os.makedirs(out, exist_ok=True)
if os.path.isdir(os.path.join(out, "meshes")):
    shutil.rmtree(os.path.join(out, "meshes"))
for sub in ("textures", "audio"):
    if os.path.isdir(os.path.join(src, sub)) and not os.path.isdir(os.path.join(out, sub)):
        shutil.copytree(os.path.join(src, sub), os.path.join(out, sub))
shutil.copytree(os.path.join(src, "meshes"), os.path.join(out, "meshes"))
os.makedirs(os.path.join(out, "textures"), exist_ok=True)

template_mat = next(o for o in objs.values() if o and o["class"] == "Material")


PX = cfg.get("prefix", "ak19")  # texture and material names


def png(name, rgba, size=8):
    rel = "textures/%s.png" % name
    Image.new("RGBA", (size, size), tuple(int(round(c * 255)) for c in rgba)).save(os.path.join(out, rel))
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


flat_nrm = tex("ak19:tex_nrm", PX + "_flat_nrm", png(PX + "_flat_nrm", (0.5, 0.5, 1.0, 1.0)), normal=True)
mat_keys = {}
for mname, m in cfg["materials"].items():
    safe = "".join(ch if ch.isalnum() else "_" for ch in mname)
    if "baked" in m:
        mat = copy.deepcopy(template_mat)
        mat["name"] = PX + "_" + safe
        for slot_name, r in zip(("_MainTex", "_BumpMap", "_SpecMap"), baked(mname, m["baked"])):
            mat["data"]["textures"][slot_name]["texture"] = r
        unify(mat)
        objs["ak19:mat_" + safe] = mat
        mat_keys[mname] = "ak19:mat_" + safe
        continue
    col = m["color"]
    g = m.get("gloss", 0.5)
    # like the game's weapon textures: the diffuse alpha is the reflection/specular mask (theirs average 0.18-0.31;
    # an opaque 1.0 made the parts mirror the sky, light grey in game) and the _SpecMap ("..._gloss") is bright grey
    diff = tex("ak19:tex_diff_" + safe, PX + "_%s_diff" % safe, png(PX + "_%s_diff" % safe, (col[0], col[1], col[2], 0.12 + 0.25 * g)))
    sp = 0.45 + 0.35 * g
    spec = tex("ak19:tex_spec_" + safe, PX + "_%s_spec" % safe, png(PX + "_%s_spec" % safe, (sp, sp, sp, 1.0)), linear=True)
    mat = copy.deepcopy(template_mat)
    mat["name"] = PX + "_" + safe
    tx = mat["data"]["textures"]
    tx["_MainTex"]["texture"] = diff
    tx["_BumpMap"]["texture"] = flat_nrm
    tx["_SpecMap"]["texture"] = spec
    mat["data"]["colors"]["_Color"] = [1.0, 1.0, 1.0, 1.0]
    key = "ak19:mat_" + safe
    objs[key] = mat
    mat_keys[mname] = key

# ------------------------------------------------------------------ meshes
mesh_of_go = {}
for k, o in objs.items():
    if o and o["class"] == "MeshFilter":
        mesh_of_go[ref(o["data"].get("m_GameObject"))] = (k, ref(o["data"].get("m_Mesh")))
renderer_of_go = {ref(o["data"].get("m_GameObject")): k for k, o in objs.items() if o and o["class"] == "MeshRenderer"}


def build_mesh(name, pieces, to_local):
    rot = [row[:3] for row in to_local[:3]]
    verts, normals, tangents, uvs = [], [], [], []
    index = {}
    subs = {}
    flipped = 0
    for piece in pieces:
        for t in dump[piece]:
            ids = []
            for corner in t["c"]:
                p, n, uv = corner[:3]
                lp = [sum(to_local[i][k] * p[k] for k in range(3)) + to_local[i][3] for i in range(3)]
                ln = [sum(rot[i][k] * n[k] for k in range(3)) for i in range(3)]
                l = math.sqrt(sum(c * c for c in ln)) or 1.0
                ln = [c / l for c in ln]
                tan = None
                if len(corner) > 3:  # baked sets: the tangent the normal map was baked with (x, y, z, sign)
                    tan = [sum(rot[i][k] * corner[3][k] for k in range(3)) for i in range(3)] + [corner[3][3]]
                key = tuple(round(c, 6) for c in lp) + tuple(round(c, 4) for c in ln) + tuple(round(c, 5) for c in uv) + tuple(round(c, 2) for c in tan or ())
                if key not in index:
                    index[key] = len(verts)
                    verts.append(lp)
                    normals.append(ln)
                    uvs.append(uv)
                    # any unit tangent perpendicular to the normal (flat normal map: its direction does not matter)
                    a = [1.0, 0.0, 0.0] if abs(ln[0]) < 0.9 else [0.0, 1.0, 0.0]
                    tg = [a[1] * ln[2] - a[2] * ln[1], a[2] * ln[0] - a[0] * ln[2], a[0] * ln[1] - a[1] * ln[0]]
                    tl = math.sqrt(sum(c * c for c in tg)) or 1.0
                    tangents.append(tan or [tg[0] / tl, tg[1] / tl, tg[2] / tl, -1.0])
                ids.append(index[key])
            a, b, c = ids
            if a == b or b == c or a == c:
                continue
            e1 = [verts[b][i] - verts[a][i] for i in range(3)]
            e2 = [verts[c][i] - verts[a][i] for i in range(3)]
            cr = [e1[1] * e2[2] - e1[2] * e2[1], e1[2] * e2[0] - e1[0] * e2[2], e1[0] * e2[1] - e1[1] * e2[0]]
            nsum = [normals[a][i] + normals[b][i] + normals[c][i] for i in range(3)]
            if sum(cr[i] * nsum[i] for i in range(3)) < 0:
                b, c = c, b  # the alpha's convention: cross(b-a, c-a) along the normal
                flipped += 1
            subs.setdefault(t["m"], []).extend([a, b, c])
    order = sorted(subs)
    if len(verts) > 65000:
        sys.exit("%s: %d vertices, over Unity 5.3's 65,000" % (name, len(verts)))
    m = {"name": name, "vertices": verts, "normals": normals, "tangents": tangents, "colors": [],
         "submeshes": [subs[k] for k in order], "bindposes": [], "boneWeights": [],
         "uv0": uvs, "uv1": [], "uv2": [], "uv3": []}
    return m, order, flipped


for node, pieces in cfg["nodes"].items():
    g = by_name.get(node)
    if g is None or g not in mesh_of_go:
        sys.exit("node %s has no MeshFilter in the source" % node)
    mf_key, mesh_key = mesh_of_go[g]
    to_local = inv(mul(inv(frame), world(g)))  # weapon space -> node space
    new_name = node.replace("weapon_izhmash_ak74n_545x39", root_name.replace("_wo_launcher", "")).replace("ak74n", "ak19")
    m, order, flipped = build_mesh(new_name, pieces, to_local)
    rel = objs[mesh_key]["file"]
    with open(os.path.join(out, rel), "w", encoding="utf-8") as f:
        json.dump(m, f)
    objs[mesh_key]["name"] = new_name
    objs[renderer_of_go[g]]["data"]["m_Materials"] = [{"$ref": mat_keys[k]} for k in order]
    print("%-34s <- %s: %d verts, %d tris, materials %s (%d triangles re-wound)" % (
        node, pieces, len(m["vertices"]), sum(len(s) for s in m["submeshes"]) // 3, order, flipped))

# attachment points: "points" {node: weapon-space position}; "new_points": copies of mod_sight_rear under the weapon bone
def place(g, p):
    parent = tr_go[ref(objs[go_tr[g]]["data"]["m_Father"])]
    m = inv(mul(inv(frame), world(parent)))
    objs[go_tr[g]]["data"]["m_LocalPosition"] = {a: sum(m[i][k] * p[k] for k in range(3)) + m[i][3] for i, a in enumerate("xyz")}


for n, p in cfg.get("new_points", {}).items():
    sg = by_name["mod_sight_rear"]
    st = go_tr[sg]
    ng, nt = "gun:go_" + n, "gun:tr_" + n
    objs[ng], objs[nt] = copy.deepcopy(objs[sg]), copy.deepcopy(objs[st])
    objs[ng] = json.loads(json.dumps(objs[ng]).replace(json.dumps(st), json.dumps(nt)))
    objs[ng]["name"] = objs[ng]["data"]["m_Name"] = n
    objs[nt]["data"].update({"m_GameObject": {"$ref": ng}, "m_Children": []})
    objs[ref(objs[nt]["data"]["m_Father"])]["data"]["m_Children"].append({"$ref": nt})
    by_name[n], go_tr[ng], tr_go[nt], go_name[ng] = ng, nt, ng, n
for n, p in list(cfg.get("points", {}).items()) + list(cfg.get("new_points", {}).items()):
    if n in by_name:
        place(by_name[n], p)
        print("point %-14s -> (%.4f, %.4f, %.4f)" % (n, *p))

objs[doc["root"]]["data"]["m_Name"] = root_name
doc["container"] = doc["container"].rsplit("/", 1)[0] + "/" + root_name + ".prefab"
with open(os.path.join(out, "prefab.json"), "w", encoding="utf-8") as f:
    json.dump(doc, f, indent=1)
print("written", out, "root", root_name)
