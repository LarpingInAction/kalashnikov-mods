"""Reframe a ported weapon's inventory icon: shift the container's PreviewPivot.pivotPosition by how far the assembled
new weapon's centre is from the source weapon's (weapon space -> container frame: (x, y, z) -> (x, z, -y)), and scale
PreviewPivot.scale by source length / new length.

Usage: python -I fit_weapon_icon.py <container export dir> <bounds.json from assembled_bounds>
bounds.json: {"source": [[min],[max]], "new": [[min],[max]]}   (weapon space, assembled with default parts)
"""
import json, os, sys
d, bpath = sys.argv[1], sys.argv[2]
b = json.load(open(bpath, encoding="utf-8"))
c = lambda bb: [(bb[0][i] + bb[1][i]) / 2 for i in range(3)]
cs, cn = c(b["source"]), c(b["new"])
dl = [cn[i] - cs[i] for i in range(3)]
ls = b["source"][1][1] - b["source"][0][1]
ln = b["new"][1][1] - b["new"][0][1]
doc = json.load(open(os.path.join(d, "prefab.json"), encoding="utf-8"))
for o in doc["objects"].values():
    if o and o["class"] == "MonoBehaviour" and "pivotPosition" in o.get("data", {}):
        p, s = o["data"]["pivotPosition"], o["data"]["scale"]
        old = (p["x"], p["y"], p["z"], s["x"])
        p["x"] += dl[0]; p["y"] += dl[2]; p["z"] += -dl[1]
        f = ls / ln
        for a in "xyz":
            s[a] *= f
        print("pivot (%.4f %.4f %.4f) scale %.4f -> (%.4f %.4f %.4f) scale %.4f" % (old + (p["x"], p["y"], p["z"], s["x"])))
with open(os.path.join(d, "prefab.json"), "w", encoding="utf-8") as f:
    json.dump(doc, f, indent=1)
