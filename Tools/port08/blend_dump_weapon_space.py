"""Blender (run with blender -b <file.blend> --python this.py -- <out.json> <scale> <ty> <tz>): dump every mesh object's
triangles in the alpha's weapon space, for building weapon meshes (ak19_build_export.py).

Weapon space (the alpha's AK-74N "weapon" bone): +X = right side, -Y = toward the muzzle, +Z = up, metres.
Blender model: +X = toward the muzzle, -Y = right side (charging handle side), +Z = up.
  weapon = (-s*y, -s*x + ty, s*z + tz)
With a 5th argument "yfwd" the model has +Y toward the muzzle and +X = right side: weapon = (s*x, -s*y + ty, s*z + tz)
(low-poly-rpk-74m.zip: 1 -0.395 0.001 yfwd; the AK-19, RPK-74 and MPi-KM: 0.1 -0.3332 -0.01813).
"yback": the model has -Y toward the muzzle and -X = right side: weapon = (-s*x, s*y + ty, s*z + tz) (the AK-12).
Per triangle corner: position, normal (corner normals: sharp edges kept), uv (active map or 0,0); per triangle: material.
"""
import bpy, json, sys

argv = sys.argv[sys.argv.index("--") + 1:]
out, s, ty, tz = argv[0], float(argv[1]), float(argv[2]), float(argv[3])
yfwd = len(argv) > 4 and argv[4] == "yfwd"
yback = len(argv) > 4 and argv[4] == "yback"


def P(v):
    if yback:
        return [-s * v.x, s * v.y + ty, s * v.z + tz]
    return [s * v.x, -s * v.y + ty, s * v.z + tz] if yfwd else [-s * v.y, -s * v.x + ty, s * v.z + tz]


def N(v):
    if yback:
        l = (v.x ** 2 + v.y ** 2 + v.z ** 2) ** 0.5 or 1.0
        return [-v.x / l, v.y / l, v.z / l]
    n = [v.x, -v.y, v.z] if yfwd else [-v.y, -v.x, v.z]
    l = (n[0] ** 2 + n[1] ** 2 + n[2] ** 2) ** 0.5 or 1.0
    return [n[0] / l, n[1] / l, n[2] / l]


dg = bpy.context.evaluated_depsgraph_get()
result = {}
for o in bpy.data.objects:
    if o.type != 'MESH':
        continue
    ev = o.evaluated_get(dg)
    me = ev.to_mesh()
    me.calc_loop_triangles()
    mw = o.matrix_world
    nm = mw.to_3x3().inverted_safe().transposed()
    cn = me.corner_normals
    uvl = me.uv_layers.active
    mats = [s_.material.name if s_.material else "default" for s_ in o.material_slots] or ["default"]
    tris = []
    for t in me.loop_triangles:
        corners = []
        for li, vi in zip(t.loops, t.vertices):
            p = P(mw @ me.vertices[vi].co)
            n = N(nm @ cn[li].vector)
            uv = list(uvl.data[li].uv) if uvl else [0.0, 0.0]
            corners.append([p, n, uv])
        tris.append({"m": mats[t.material_index] if 0 <= t.material_index < len(mats) else mats[0], "c": corners})
    ev.to_mesh_clear()
    result[o.name] = tris
    print("DUMP %s: %d triangles" % (o.name, len(tris)))
with open(out, "w", encoding="utf-8") as f:
    json.dump(result, f)
print("DUMP written", out)
