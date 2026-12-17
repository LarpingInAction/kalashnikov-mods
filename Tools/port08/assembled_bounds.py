"""Weapon-space bounds of a weapon assembled from a model export and part exports (each part at its slot).
Usage: python -I assembled_bounds.py <out.json> <key> <model export> [<slot x,y,z>=<part export> ...]
Writes/updates out.json[key] = [[min], [max]]."""
import json, os, sys

out, key, model = sys.argv[1:4]


def bounds(d):
    doc = json.load(open(os.path.join(d, "prefab.json"), encoding="utf-8"))
    b = None
    for o in doc["objects"].values():
        if o and o["class"] == "Mesh" and "LOD1" not in o["name"]:
            v = json.load(open(os.path.join(d, o["file"]), encoding="utf-8"))["vertices"]
            mn = [min(p[i] for p in v) for i in range(3)]
            mx = [max(p[i] for p in v) for i in range(3)]
            b = (mn, mx) if b is None else ([min(b[0][i], mn[i]) for i in range(3)], [max(b[1][i], mx[i]) for i in range(3)])
    return b


mn, mx = bounds(model)
for arg in sys.argv[4:]:
    s, d = arg.split("=", 1)
    o = [float(v) for v in s.split(",")]
    a, b = bounds(d)
    mn = [min(mn[i], a[i] + o[i]) for i in range(3)]
    mx = [max(mx[i], b[i] + o[i]) for i in range(3)]
res = json.load(open(out, encoding="utf-8")) if os.path.exists(out) else {}
res[key] = [mn, mx]
with open(out, "w", encoding="utf-8") as f:
    json.dump(res, f, indent=1)
print(key, "min", [round(x, 3) for x in mn], "max", [round(x, 3) for x in mx], "length %.3f" % (mx[1] - mn[1]))
