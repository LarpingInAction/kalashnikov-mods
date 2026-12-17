"""Split objects of a Blender dump (blend_dump_weapon_space.py) into new named pieces, by connected piece (island) or by
a plane, and drop triangles by material. Writes a new dump with the original objects plus the new ones.

Usage: python -I split_dump.py <dump.json> <rules.json> <out.json>
rules.json: {"<new name>": {"from": "<object>", ...one selector...}, ...}
  "islands_in": [[xmin,ymin,zmin],[xmax,ymax,zmax]]   connected pieces whose bounding-box centre lies in the box
  "islands_not_in": [box, box...]                     connected pieces whose centre is in none of the boxes
  "y_below" / "y_above": v                           triangles whose centroid y is below / above v
  "drop_materials": ["brass", ...]                   (with any selector, or alone)
A rule named "_regions..." sorts all connected pieces of one object: {"from": "<object>", "rest": "<new name>",
  "order": [["<new name>", [[min],[max]] or null, ["<material>", ...] (optional)], ...]}; the first box its centre lies in
  (and, if given, whose materials are all listed) wins; several entries may feed one name.
"""
import json, sys

dump = json.load(open(sys.argv[1], encoding="utf-8"))
rules = json.load(open(sys.argv[2], encoding="utf-8"))


def islands(tris):
    parent = {}

    def find(a):
        while parent.setdefault(a, a) != a:
            parent[a] = parent[parent[a]]
            a = parent[a]
        return a
    keys = []
    for t in tris:
        ks = [tuple(round(c, 5) for c in corner[0]) for corner in t["c"]]
        keys.append(ks)
        for k in ks[1:]:
            ra, rb = find(ks[0]), find(k)
            if ra != rb:
                parent[ra] = rb
    groups = {}
    for i, ks in enumerate(keys):
        groups.setdefault(find(ks[0]), []).append(i)
    return list(groups.values())


def centre(tris, idx):
    pts = [c[0] for i in idx for c in tris[i]["c"]]
    return [(min(p[a] for p in pts) + max(p[a] for p in pts)) / 2 for a in range(3)]


def inside(p, box):
    return all(box[0][a] <= p[a] <= box[1][a] for a in range(3))


out = dict(dump)
for rname in [n for n in rules if n.startswith("_regions")]:
    r = rules.pop(rname)
    tris, new = dump[r["from"]], {}
    for idx in islands(tris):
        c, ms = centre(tris, idx), {tris[i]["m"] for i in idx}
        name = next((e[0] for e in r["order"] if (e[1] is None or inside(c, e[1])) and (len(e) < 3 or ms <= set(e[2]))), r["rest"])
        new.setdefault(name, []).extend(idx)
    for name, idx in new.items():
        dump[name] = out[name] = [tris[i] for i in sorted(idx)]
        pts = [c[0] for i in idx for c in tris[i]["c"]]
        print("%-22s <- %-32s %5d tris  y[%.3f %.3f] z[%.3f %.3f]" % (name, r["from"], len(idx), min(p[1] for p in pts), max(p[1] for p in pts),
                                                                      min(p[2] for p in pts), max(p[2] for p in pts)))
for name, r in rules.items():
    tris = dump[r["from"]]
    keep = set(range(len(tris)))
    if "islands_in" in r or "islands_not_in" in r:
        keep = set()
        for idx in islands(tris):
            c = centre(tris, idx)
            if "islands_in" in r and inside(c, r["islands_in"]):
                keep.update(idx)
            if "islands_not_in" in r and not any(inside(c, b) for b in r["islands_not_in"]):
                keep.update(idx)
    if "y_below" in r:
        keep = {i for i in keep if sum(c[0][1] for c in tris[i]["c"]) / 3 < r["y_below"]}
    if "y_above" in r:
        keep = {i for i in keep if sum(c[0][1] for c in tris[i]["c"]) / 3 >= r["y_above"]}
    drop = set(r.get("drop_materials", []))
    sel = [tris[i] for i in sorted(keep) if tris[i]["m"] not in drop]
    out[name] = sel
    pts = [c[0] for t in sel for c in t["c"]]
    print("%-22s <- %-32s %5d tris  y[%.3f %.3f] z[%.3f %.3f]" % (name, r["from"], len(sel),
          min(p[1] for p in pts), max(p[1] for p in pts), min(p[2] for p in pts), max(p[2] for p in pts)))
with open(sys.argv[3], "w", encoding="utf-8") as f:
    json.dump(out, f)
