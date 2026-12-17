"""Close a handguard's left-hand grip poses (GripPose: "Base HumanLPalm..." with the 15 finger joints) around a
narrower handguard: for every finger and the thumb, curl its 2nd and 3rd joints about one local axis until the
fingertip joint reaches the target side of the handguard (|x| = target in the weapon's space), keeping the hand in place.
Edits a part export (build_part_export.py output) in place. Part root frame -> weapon offset: (x, y, z) -> (x, -z, y).

Usage: python -I fit_grip_pose.py <part export dir> <slot x,y,z> <half width target, e.g. 0.022>
"""
import json, math, os, sys

d = sys.argv[1]
slot = [float(v) for v in sys.argv[2].split(",")]
target = float(sys.argv[3])
doc = json.load(open(os.path.join(d, "prefab.json"), encoding="utf-8"))
objs = doc["objects"]
ref = lambda v: v.get("$ref") if isinstance(v, dict) else None
go_tr, tr_go, nm = {}, {}, {}
for k, o in objs.items():
    if o and o["class"] == "GameObject":
        nm[k] = o["data"]["m_Name"]
        for c in o["data"].get("components", []):
            if objs.get(c) and objs[c]["class"] == "Transform":
                go_tr[k] = c
                tr_go[c] = k


def qmul(a, b):
    ax, ay, az, aw = a
    bx, by, bz, bw = b
    return (aw * bx + ax * bw + ay * bz - az * by, aw * by - ax * bz + ay * bw + az * bx,
            aw * bz + ax * by - ay * bx + az * bw, aw * bw - ax * bx - ay * by - az * bz)


def mat(tr, rot=None):
    dd = objs[tr]["data"]
    p, s = dd["m_LocalPosition"], dd["m_LocalScale"]
    q = dd["m_LocalRotation"]
    x, y, z, w = rot if rot else (q["x"], q["y"], q["z"], q["w"])
    r = [[1 - 2 * (y * y + z * z), 2 * (x * y - z * w), 2 * (x * z + y * w)],
         [2 * (x * y + z * w), 1 - 2 * (x * x + z * z), 2 * (y * z - x * w)],
         [2 * (x * z - y * w), 2 * (y * z + x * w), 1 - 2 * (x * x + y * y)]]
    return [[r[i][0] * s["x"], r[i][1] * s["y"], r[i][2] * s["z"], [p["x"], p["y"], p["z"]][i]] for i in range(3)] + [[0, 0, 0, 1]]


def mul(a, b):
    return [[sum(a[i][k] * b[k][j] for k in range(4)) for j in range(4)] for i in range(4)]


def W(g, override=None):
    override = override or {}
    tr = go_tr[g]
    m = mat(tr, override.get(tr))
    while True:
        f = ref(objs[tr]["data"].get("m_Father"))
        if not f or tr_go.get(f) == doc["root"]:
            break
        m = mul(mat(f, override.get(f)), m)
        tr = f
    return [slot[0] + m[0][3], slot[1] - m[2][3], slot[2] + m[1][3]]


def children(g):
    out = []
    for ch in objs[go_tr[g]]["data"].get("m_Children", []):
        out += [tr_go[ref(ch)]] if ref(ch) in tr_go else []
    return out


def axis_quat(axis, ang):
    h = ang / 2
    v = [0.0, 0.0, 0.0]
    v[axis] = math.sin(h)
    return (v[0], v[1], v[2], math.cos(h))


def q_of(tr):
    q = objs[tr]["data"]["m_LocalRotation"]
    return (q["x"], q["y"], q["z"], q["w"])


palms = [k for k, v in nm.items() if "Palm" in v]
for palm in palms:
    palm_w = W(palm)
    print("%s at (%.3f, %.3f, %.3f)" % (nm[palm], *palm_w))
    for base in children(palm):
        chain = [base]
        while children(chain[-1]):
            chain.append(children(chain[-1])[0])
        if len(chain) < 3:
            continue
        tip = chain[-1]
        t0 = W(tip)
        side = 1.0 if t0[0] > 0 else -1.0
        goal = side * target
        best = None
        for axis in range(3):
            for deg in range(-60, 61, 2):
                ov = {}
                for j in chain[1:]:
                    tr = go_tr[j]
                    ov[tr] = qmul(q_of(tr), axis_quat(axis, math.radians(deg) / 2))
                t = W(tip, ov)
                err = (t[0] - goal) ** 2 + 0.3 * (t[1] - t0[1]) ** 2 + 0.3 * max(0.0, t0[2] - 0.02 - t[2]) ** 2
                if best is None or err < best[0]:
                    best = (err, axis, deg, t, ov)
        err, axis, deg, t, ov = best
        for tr, q in ov.items():
            objs[tr]["data"]["m_LocalRotation"] = {"x": q[0], "y": q[1], "z": q[2], "w": q[3]}
        print("  %-24s tip x %.3f -> %.3f (goal %.3f)  curl %+d deg about local %s" % (nm[base], t0[0], t[0], goal, deg, "XYZ"[axis]))
with open(os.path.join(d, "prefab.json"), "w", encoding="utf-8") as f:
    json.dump(doc, f, indent=1)
