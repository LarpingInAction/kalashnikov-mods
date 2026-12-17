"""Worn textures for a flat-coloured low-poly weapon: unwraps the dump's pieces (one atlas per set) and bakes, with
Cycles, a diffuse (alpha = the game shader's reflection mask), a gloss map and a normal map: worn edges, scuffs and
scratches, dirt in the corners, a fine surface grain and slightly rounded edges.

Run inside Blender:
  blender -b --factory-startup --python ak19_bake_textures.py -- <split dump.json> <ak19_textures.json> <out dir> [set ...]
Writes <out>/<set>_{col,msk,nrm}.png (col: sRGB colour; msk: R reflection mask, G gloss; nrm: tangent space, Y up) and
<out>/tris_<set>.json: the pieces' triangles with the new UVs and tangents ({piece: [{"m": set, "c": [[pos, normal, uv,
tangent xyzw] x3]}]}). Coordinates are the dump's (weapon space, metres), used as they are.
"""
import json, math, os, sys
import bpy

argv = sys.argv[sys.argv.index("--") + 1:]
dump = json.load(open(argv[0], encoding="utf-8"))
cfg = json.load(open(argv[1], encoding="utf-8"))["sets"]
out = argv[2]
only = argv[3:] or list(cfg)
os.makedirs(out, exist_ok=True)

lin = lambda c: tuple(x / 12.92 if x <= 0.04045 else ((x + 0.055) / 1.055) ** 2.4 for x in c)
# base colour (sRGB), worn colour, reflection mask base / worn, gloss base / worn, grain height, how easily edges wear
MATS = {
    "h-190":   dict(base=(0.128, 0.127, 0.124), worn=(0.43, 0.42, 0.40), mask=(0.23, 0.50), gloss=(0.60, 0.80), grain=0.10, scale=2600, wear=1.00),
    "polymer": dict(base=(0.150, 0.149, 0.144), worn=(0.30, 0.296, 0.284), mask=(0.16, 0.22), gloss=(0.48, 0.66), grain=0.34, scale=1500, wear=0.80),
    "stell":   dict(base=(0.34, 0.335, 0.325), worn=(0.52, 0.51, 0.49), mask=(0.36, 0.55), gloss=(0.66, 0.82), grain=0.12, scale=2200, wear=1.10),
    # base2 + pattern: a second colour in the grain of wood (along the gun) or the swirls of moulded bakelite
    "wood (walnut)":     dict(base=(0.375, 0.222, 0.130), base2=(0.225, 0.125, 0.072), pattern="wood", worn=(0.48, 0.35, 0.24), mask=(0.15, 0.10), gloss=(0.62, 0.42), grain=0.16, scale=1500, wear=0.75),
    "bakelite (orange)": dict(base=(0.455, 0.190, 0.078), base2=(0.315, 0.110, 0.048), pattern="swirl", worn=(0.60, 0.34, 0.20), mask=(0.20, 0.14), gloss=(0.70, 0.50), grain=0.10, scale=1500, wear=0.70),
    "bakelite (red)":    dict(base=(0.285, 0.098, 0.070), base2=(0.170, 0.056, 0.044), pattern="swirl", worn=(0.44, 0.22, 0.17), mask=(0.20, 0.14), gloss=(0.70, 0.50), grain=0.10, scale=1500, wear=0.70),
}
MATS["finish"] = MATS["h-190"]
MATS["finish_milled"] = dict(MATS["h-190"], base=(0.165, 0.163, 0.158), mask=(0.27, 0.52), gloss=(0.64, 0.82))
MATS["polymer_furniture"] = MATS["polymer_black"] = MATS["polymer"]
MATS["polymer_rough"] = dict(MATS["polymer"], grain=0.50, scale=1100)

# how used the gun looks: "light" (the first versions), "used" (2026-12-16, the user: more wear and tear)
LEVELS = {
    "light": dict(wide=0.0008, edge=(0.30, 0.66), gate=(0.02, 0.26), patch=0.45, lift=0.0, scratch=0.36, lines=((0.45, 0.1, 0.25, 0.56), (-0.95, -0.15, 0.6, 0.58), (1.75, 0.2, -0.5, 0.59)),
                  bent=(0.004, 0.14), convex=(0.05, 0.30), bright=0.0,
                  rub=(0.55, 0.74), rubbed=0.26, streaks=False, dirt=0.62, dirty=(0.30, 0.62), cut=0.22),
    "used":  dict(wide=0.0017, edge=(0.27, 0.60), gate=(0.015, 0.20), patch=1.75, lift=0.20, scratch=0.66, lines=((0.45, 0.1, 0.25, 0.51), (-0.95, -0.15, 0.6, 0.53), (1.75, 0.2, -0.5, 0.54), (0.1, 0.9, 1.35, 0.55), (-0.3, 0.4, -1.1, 0.55)),
                  bent=(0.002, 0.055), convex=(0.03, 0.20), bright=0.07,
                  rub=(0.47, 0.70), rubbed=0.50, streaks=True, dirt=0.74, dirty=(0.24, 0.56), cut=0.34),
}
LV = LEVELS[json.load(open(argv[1], encoding="utf-8")).get("wear", "used")]

scene = bpy.context.scene
for o in list(bpy.data.objects):
    bpy.data.objects.remove(o)
scene.render.engine = "CYCLES"
prefs = bpy.context.preferences.addons["cycles"].preferences
for kind in ("OPTIX", "CUDA", "NONE"):
    try:
        prefs.compute_device_type = kind
        prefs.get_devices()
        if kind == "NONE" or any(d.type == kind for d in prefs.devices):
            break
    except TypeError:
        continue
for d in prefs.devices:
    d.use = d.type == prefs.compute_device_type
scene.cycles.device = "GPU" if prefs.compute_device_type != "NONE" else "CPU"
scene.cycles.samples = 48
scene.cycles.use_denoising = False
print("baking on", prefs.compute_device_type)


class Nodes:
    """Tiny helper: values are sockets or numbers."""

    def __init__(self, tree):
        self.t = tree

    def new(self, kind, **props):
        n = self.t.nodes.new(kind)
        for k, v in props.items():
            setattr(n, k, v)
        return n

    def put(self, sock, v):
        if hasattr(v, "is_output"):
            self.t.links.new(v, sock)
        else:
            sock.default_value = v

    def m(self, op, a, b=0.0, clamp=False):
        n = self.new("ShaderNodeMath", operation=op, use_clamp=clamp)
        self.put(n.inputs[0], a)
        self.put(n.inputs[1], b)
        return n.outputs[0]

    def ramp(self, v, lo, hi):
        """smooth 0..1 between lo and hi (hi < lo: falling)"""
        n = self.new("ShaderNodeMapRange", interpolation_type="SMOOTHSTEP")
        self.put(n.inputs["Value"], v)
        a, b = (lo, hi) if lo < hi else (hi, lo)
        n.inputs["From Min"].default_value, n.inputs["From Max"].default_value = a, b
        n.inputs["To Min"].default_value, n.inputs["To Max"].default_value = (0, 1) if lo < hi else (1, 0)
        return n.outputs["Result"]

    def mix(self, f, a, b):
        return self.m("ADD", self.m("MULTIPLY", a, self.m("SUBTRACT", 1.0, f)), self.m("MULTIPLY", b, f))

    def mixc(self, f, a, b):
        n = self.new("ShaderNodeMix", data_type="RGBA")
        self.put(n.inputs["Factor"], f)
        self.put(n.inputs[6], a)
        self.put(n.inputs[7], b)
        return n.outputs[2]

    def noise(self, scale, detail=6.0, rough=0.6, vec=None, offset=0.0):
        n = self.new("ShaderNodeTexNoise", noise_dimensions="4D")
        n.inputs["W"].default_value = offset
        n.inputs["Scale"].default_value = scale
        n.inputs["Detail"].default_value = detail
        n.inputs["Roughness"].default_value = rough
        self.put(n.inputs["Vector"], vec if vec is not None else self.pos)
        return n.outputs["Fac"]


def material(name, seed):
    p = MATS[name]
    mat = bpy.data.materials.new(name)
    mat.use_nodes = True
    t = mat.node_tree
    t.nodes.clear()
    N = Nodes(t)
    N.pos = N.new("ShaderNodeTexCoord").outputs["Object"]
    geo = N.new("ShaderNodeNewGeometry")
    # edges: where a rounded normal leaves the surface's own; kept where the surface is convex (little behind it)
    bev = N.new("ShaderNodeBevel", samples=12)
    bev.inputs["Radius"].default_value = 0.0008
    wide = N.new("ShaderNodeBevel", samples=12)   # how far the finish is gone from an edge
    wide.inputs["Radius"].default_value = LV["wide"]
    dot = N.new("ShaderNodeVectorMath", operation="DOT_PRODUCT")
    N.put(dot.inputs[0], wide.outputs[0])
    N.put(dot.inputs[1], geo.outputs["Normal"])
    bent = N.ramp(N.m("SUBTRACT", 1.0, dot.outputs["Value"]), *LV["bent"])
    inner = N.new("ShaderNodeAmbientOcclusion", samples=12, inside=True, only_local=True)
    inner.inputs["Distance"].default_value = 0.0016
    convex = N.ramp(N.m("SUBTRACT", 1.0, inner.outputs["AO"]), *LV["convex"])
    edge = N.m("MULTIPLY", bent, convex)
    outer = N.new("ShaderNodeAmbientOcclusion", samples=16, only_local=True)
    outer.inputs["Distance"].default_value = 0.0070
    cavity = N.ramp(N.m("SUBTRACT", 1.0, outer.outputs["AO"]), 0.22, 0.85)
    # wear: edges broken up by noise, plus a few rubbed patches
    broken = N.noise(230, 9, 0.68, offset=seed)
    patch = N.ramp(N.noise(26, 3, 0.5, offset=seed + 5), 0.44, 0.66)
    chips = N.noise(1100, 4, 0.6, offset=seed + 3)
    wear = N.m("ADD", N.m("MULTIPLY", edge, 0.72 * p["wear"]), N.m("MULTIPLY", N.m("SUBTRACT", broken, 0.5), 3.0))
    wear = N.m("ADD", wear, N.m("ADD", N.m("MULTIPLY", N.m("SUBTRACT", chips, 0.5), 1.3), N.m("MULTIPLY", N.m("SUBTRACT", patch, 0.5), LV["patch"])))
    wear = N.m("ADD", wear, N.m("MULTIPLY", edge, LV["lift"]))
    wear = N.m("MULTIPLY", N.ramp(wear, *LV["edge"]), N.ramp(edge, *LV["gate"]))
    # rubbed flats: where hands, slings and cases touch it
    rub = N.m("MULTIPLY", N.ramp(N.noise(17, 4, 0.55, offset=seed + 71), *LV["rub"]), N.ramp(N.noise(420, 6, 0.7, offset=seed + 72), 0.44, 0.66))
    if LV["streaks"]:   # scuffs: fine strokes along the gun instead of speckles, dense in the middle of a patch
        mp = N.new("ShaderNodeMapping", vector_type="TEXTURE")
        N.put(mp.inputs["Vector"], N.pos)
        mp.inputs["Rotation"].default_value = (0.06, 0.02, 0.10)
        mp.inputs["Scale"].default_value = (1.0, 26.0, 1.0)
        fine = N.noise(1900, 4, 0.65, vec=mp.outputs[0], offset=seed + 73)
        where = N.ramp(N.noise(15, 3, 0.5, offset=seed + 71), *LV["rub"])
        rub = N.m("MULTIPLY", where, N.ramp(N.m("ADD", fine, N.m("MULTIPLY", where, 0.16)), 0.52, 0.72))
    # scratches: thin stretched cells in two directions, only here and there
    scratch = 0.0
    for k, (rot, where) in enumerate((l[:3], l[3]) for l in LV["lines"]):
        mp = N.new("ShaderNodeMapping", vector_type="TEXTURE")  # turned first, then stretched along its own Y
        N.put(mp.inputs["Vector"], N.pos)
        mp.inputs["Rotation"].default_value = rot
        mp.inputs["Scale"].default_value = (1.0, 22.0, 1.0)
        line = N.ramp(N.noise(950, 2, 0.4, vec=mp.outputs[0], offset=seed + 11 + k * 1.37), 0.69, 0.74)
        scratch = N.m("MAXIMUM", scratch, N.m("MULTIPLY", line, N.ramp(N.noise(34, 2, 0.5, offset=seed + 21 + k * 1.37), where, where + 0.08)))
    worn = N.m("MAXIMUM", wear, N.m("ADD", N.m("MULTIPLY", scratch, LV["scratch"]), N.m("MULTIPLY", rub, LV["rubbed"])), clamp=True)
    dirt = N.m("MULTIPLY", N.m("MULTIPLY", cavity, N.ramp(N.noise(120, 6, 0.6, offset=seed + 31), *LV["dirty"])), N.m("SUBTRACT", 1.0, worn), clamp=True)
    haze = N.noise(48, 5, 0.6, offset=seed + 41)           # large soft differences (handling, oil)
    speck = N.noise(p["scale"] * 0.35, 3, 0.6, offset=seed + 51)
    # ---- outputs
    tone = N.m("ADD", 1.0, N.m("ADD", N.m("MULTIPLY", N.m("SUBTRACT", haze, 0.5), 1.1), N.m("MULTIPLY", N.m("SUBTRACT", speck, 0.5), 0.7)))
    scaled = N.new("ShaderNodeVectorMath", operation="SCALE")
    if "pattern" in p:
        mp = N.new("ShaderNodeMapping", vector_type="TEXTURE")
        N.put(mp.inputs["Vector"], N.pos)
        if p["pattern"] == "wood":  # long fibres along the gun (Y), a little tilted, plus darker year rings
            mp.inputs["Rotation"].default_value = (0.05, 0.0, 0.03)
            mp.inputs["Scale"].default_value = (1.0, 16.0, 1.0)
            fibre = N.noise(620, 5, 0.62, vec=mp.outputs[0], offset=seed + 81)
            ring = N.noise(95, 3, 0.5, vec=mp.outputs[0], offset=seed + 82)
            f = N.ramp(N.m("ADD", N.m("MULTIPLY", fibre, 0.55), N.m("MULTIPLY", ring, 0.45)), 0.38, 0.62)
        else:
            mp.inputs["Scale"].default_value = (1.0, 2.2, 2.6)
            warp = N.new("ShaderNodeTexNoise", noise_dimensions="4D")
            warp.inputs["W"].default_value = seed + 83
            warp.inputs["Scale"].default_value = 60
            N.put(warp.inputs["Vector"], mp.outputs[0])
            mixv = N.new("ShaderNodeVectorMath", operation="MULTIPLY_ADD")
            N.put(mixv.inputs[0], warp.outputs["Color"])
            mixv.inputs[1].default_value = (0.03, 0.03, 0.03)
            N.put(mixv.inputs[2], mp.outputs[0])
            f = N.ramp(N.noise(130, 6, 0.6, vec=mixv.outputs[0], offset=seed + 84), 0.36, 0.64)
        N.put(scaled.inputs[0], N.mixc(f, (*lin(p["base"]), 1), (*lin(p["base2"]), 1)))
    else:
        scaled.inputs[0].default_value = lin(p["base"])
    N.put(scaled.inputs["Scale"], tone)
    col = N.mixc(worn, scaled.outputs[0], (*lin(tuple(min(1.0, c + LV["bright"]) for c in p["worn"])), 1))
    col = N.mixc(N.m("MULTIPLY", dirt, LV["dirt"]), col, (*lin((0.150, 0.135, 0.112)), 1))
    msk = N.mix(worn, N.m("MULTIPLY", p["mask"][0], N.m("ADD", 0.55, N.m("MULTIPLY", haze, 0.90))), p["mask"][1])
    msk = N.m("MULTIPLY", msk, N.m("SUBTRACT", 1.0, N.m("MULTIPLY", dirt, 0.65)))
    gls = N.mix(worn, N.m("ADD", p["gloss"][0] - 0.30, N.m("ADD", N.m("MULTIPLY", haze, 0.40), N.m("MULTIPLY", speck, 0.20))), p["gloss"][1])
    gls = N.m("MULTIPLY", gls, N.m("SUBTRACT", 1.0, N.m("MULTIPLY", dirt, 0.40)))
    comb = N.new("ShaderNodeCombineColor")
    N.put(comb.inputs[0], msk)
    N.put(comb.inputs[1], gls)
    N.put(comb.inputs[2], worn)
    # height: grain (rubbed off where worn), scratches and chipped edges cut in
    grain = N.m("MULTIPLY", N.noise(p["scale"], 2, 0.55, offset=seed + 61), N.m("SUBTRACT", 1.0, N.m("MULTIPLY", worn, 0.8)))
    b1 = N.new("ShaderNodeBump")
    b1.inputs["Strength"].default_value = p["grain"]
    b1.inputs["Distance"].default_value = 0.0004
    N.put(b1.inputs["Height"], grain)
    N.put(b1.inputs["Normal"], bev.outputs[0])
    b2 = N.new("ShaderNodeBump", invert=True)
    b2.inputs["Strength"].default_value = LV["cut"]
    b2.inputs["Distance"].default_value = 0.00025
    N.put(b2.inputs["Height"], worn)
    N.put(b2.inputs["Normal"], b1.outputs[0])
    e1, e2 = N.new("ShaderNodeEmission"), N.new("ShaderNodeEmission")
    N.put(e1.inputs[0], col)
    N.put(e2.inputs[0], comb.outputs[0])
    d = N.new("ShaderNodeBsdfDiffuse")
    N.put(d.inputs["Normal"], b2.outputs[0])
    end = N.new("ShaderNodeOutputMaterial")
    return mat, N, {"col": e1.outputs[0], "msk": e2.outputs[0], "nrm": d.outputs[0]}, end


for si, sname in enumerate(cfg):
    if sname not in only:
        continue
    c = cfg[sname]
    verts, faces, normals, fmat, src = [], [], [], [], []
    names = []
    for piece in c["pieces"]:
        index = {}
        for t in dump[piece]:
            ids = []
            for co in t["c"]:
                k = tuple(round(x, 5) for x in co[0])
                if k not in index:
                    index[k] = len(verts)
                    verts.append(co[0])
                ids.append(index[k])
            a, b, d = [verts[i] for i in ids]
            e1 = [b[i] - a[i] for i in range(3)]
            e2 = [d[i] - a[i] for i in range(3)]
            cr = [e1[1] * e2[2] - e1[2] * e2[1], e1[2] * e2[0] - e1[0] * e2[2], e1[0] * e2[1] - e1[1] * e2[0]]
            if len(set(ids)) < 3 or sum(x * x for x in cr) < 1e-20:
                continue
            order = [0, 1, 2]
            if sum(cr[i] * sum(co[1][i] for co in t["c"]) for i in range(3)) < 0:
                order = [0, 2, 1]
            if t["m"] not in names:
                names.append(t["m"])
            faces.append([ids[i] for i in order])
            normals += [t["c"][i][1] for i in order]
            fmat.append(names.index(t["m"]))
            src.append((piece, [t["c"][i][0] for i in order]))
    me = bpy.data.meshes.new(sname)
    me.from_pydata(verts, [], faces)
    assert len(me.polygons) == len(faces)
    for p, i in zip(me.polygons, fmat):
        p.material_index = i
        p.use_smooth = True
    ob = bpy.data.objects.new(sname, me)
    scene.collection.objects.link(ob)
    bpy.context.view_layer.objects.active = ob
    ob.select_set(True)
    me.uv_layers.new(name="uv")
    bpy.ops.object.mode_set(mode="EDIT")
    bpy.ops.mesh.select_all(action="SELECT")
    bpy.ops.uv.smart_project(angle_limit=math.radians(60), island_margin=0.003, area_weight=0.0, correct_aspect=True)
    bpy.ops.uv.select_all(action="SELECT")
    bpy.ops.uv.average_islands_scale()
    bpy.ops.uv.pack_islands(margin=0.003, rotate=True)
    bpy.ops.object.mode_set(mode="OBJECT")
    me.normals_split_custom_set([tuple(n) for n in normals])
    mats = [material(n, 100.0 * si + 7.0 * k) for k, n in enumerate(names)]
    for m in mats:
        me.materials.append(m[0])
    for kind in ("col", "msk", "nrm"):
        img = bpy.data.images.new("%s_%s" % (sname, kind), c["size"], c["size"], alpha=False, float_buffer=False)
        img.colorspace_settings.name = "sRGB" if kind == "col" else "Non-Color"
        for mat, N, outs, end in mats:
            for l in list(end.inputs["Surface"].links):
                mat.node_tree.links.remove(l)
            mat.node_tree.links.new(outs[kind], end.inputs["Surface"])
            n = N.new("ShaderNodeTexImage", image=img)
            mat.node_tree.nodes.active = n
        bpy.ops.object.bake(type="NORMAL" if kind == "nrm" else "EMIT", margin=12, use_clear=True)
        img.filepath_raw = os.path.join(out, "%s_%s.png" % (sname, kind))
        img.file_format = "PNG"
        img.save()
        bpy.data.images.remove(img)
    me.calc_tangents(uvmap="uv")
    uv = me.uv_layers["uv"].data
    res = {p: [] for p in c["pieces"]}
    for poly, (piece, pos) in zip(me.polygons, src):
        cs = []
        for li, p in zip(poly.loop_indices, pos):
            lo = me.loops[li]
            cs.append([p, [round(x, 6) for x in normals[li]], [round(x, 6) for x in uv[li].uv], [round(x, 5) for x in lo.tangent] + [lo.bitangent_sign]])
        res[piece].append({"m": sname, "c": cs})
    json.dump(res, open(os.path.join(out, "tris_%s.json" % sname), "w"))
    area = sum(abs((uv[i].uv[0] - uv[k].uv[0]) * (uv[j].uv[1] - uv[k].uv[1]) - (uv[j].uv[0] - uv[k].uv[0]) * (uv[i].uv[1] - uv[k].uv[1])) / 2 for i, j, k in (p.loop_indices for p in me.polygons))
    surf = sum(p.area for p in me.polygons)
    print("SET %-10s %5d triangles, %s, atlas used %.0f%%, %.0f px per cm" % (sname, len(faces), names, 100 * area, c["size"] * math.sqrt(area / surf) / 100))
    bpy.data.objects.remove(ob)
