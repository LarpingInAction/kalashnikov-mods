"""Repairs for a gun's split pieces ({piece: triangles}, weapon space), used by gun_port.py's dump step.

borrow: a piece from another gun's dump: {"as": name, "from": gun, "pieces": [...], "move": [x, y, z],
        "narrow": [half width now, half width wanted]}   (what lies further out, the charging handle, only moves)
shell:  paper-thin open pieces get an inside and an edge: {"thickness": metres, "least": smallest piece in triangles,
        "pieces": [...]}. The game hides back faces, so one looks right through a wall modelled as a single sheet.
"""
import json, os

sub = lambda a, b: [a[i] - b[i] for i in range(3)]
cross = lambda a, b: [a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]]
dot = lambda a, b: sum(x * y for x, y in zip(a, b))


def unit(v):
    l = dot(v, v) ** 0.5
    return [x / l for x in v] if l > 1e-12 else [0.0, 0.0, 0.0]


def borrow(tris, templates, r):
    src = json.load(open(os.path.join(templates, r["from"] + "_tris.json"), encoding="utf-8"))
    mv = r.get("move", [0, 0, 0])
    out = []
    for p in r["pieces"]:
        for t in src[p]:
            cs = []
            for c in t["c"]:
                x, y, z = c[0]
                if "narrow" in r:
                    a, b = r["narrow"]
                    x = x * b / a if abs(x) <= a else x - (a - b if x > 0 else b - a)
                cs.append([[x + mv[0], y + mv[1], z + mv[2]], c[1], c[2]])
            out.append({"m": t["m"], "c": cs})
    tris[r["as"]] = out
    return len(out)


def shell(tris, cfg, islands):
    key = lambda p: tuple(round(x, 5) for x in p)
    th, added = cfg["thickness"], 0
    for name in cfg["pieces"]:
        src, new = tris[name], []
        for idx in islands(src):
            if len(idx) < cfg.get("least", 30):
                continue
            face, edges, around = {}, {}, {}
            for i in idx:
                p = [c[0] for c in src[i]["c"]]
                n = cross(sub(p[1], p[0]), sub(p[2], p[0]))
                if dot(n, n) < 1e-20:
                    continue
                if dot(n, [sum(c[1][k] for c in src[i]["c"]) for k in range(3)]) < 0:
                    n = [-x for x in n]
                face[i] = unit(n)
                for a, b in ((0, 1), (1, 2), (2, 0)):
                    edges.setdefault(frozenset((key(p[a]), key(p[b]))), []).append((i, p[a], p[b]))
                    around.setdefault(key(p[a]), []).append(face[i])
            rim = [e[0] for e in edges.values() if len(e) == 1]
            if len(rim) < 3:
                continue  # closed: it has an inside already
            inner = {}
            for k, ns in around.items():
                n = unit([sum(x[i] for x in ns) for i in range(3)])
                c = max(0.5, min([dot(n, x) for x in ns] or [1.0]))   # keeps the wall's thickness at corners
                inner[k] = [k[i] - n[i] * th / c for i in range(3)]
            for i, n in face.items():
                t = src[i]
                new.append({"m": t["m"], "c": [[inner[key(c[0])], [-x for x in n], c[2]] for c in reversed(t["c"])]})
            for i, a, b in rim:
                centre = [sum(c[0][k] for c in src[i]["c"]) / 3 for k in range(3)]
                n = unit(cross(sub(b, a), face[i]))
                if dot(n, sub(a, centre)) < 0:
                    n = [-x for x in n]
                q = [a, b, inner[key(b)], inner[key(a)]]
                for tri in ((0, 1, 2), (0, 2, 3)):
                    new.append({"m": src[i]["m"], "c": [[list(q[j]), n, [0.0, 0.0]] for j in tri]})
        tris[name] = src + new
        added += len(new)
    return added
