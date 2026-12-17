"""Build the Bundle Importer exports of the guns in a pack config (kalash_pack.json): all of them sit on the alpha's
AK-74N skeleton, like the AK-19 (rebuild_ak19.ps1), with its animations and the AK-19 port's (identical) controller.

Usage: python -X utf8 gun_port.py <pack.json> <step> [gun ...]
  dump      the .blend out of its zip -> weapon space (Blender), pieces split        templates/<gun>_tris.json
  bake      worn textures (Blender, GPU)                                             templates/<gun>_textures, <gun>_tris_tex.json
  exports   model, parts, container, icon framing, starting tuning file              PortWork/<name>/
Then rebuild_pack.ps1 imports, builds and installs.
"""
import json, os, shutil, subprocess, sys, zipfile

HERE = os.path.dirname(os.path.abspath(__file__))
SDK = os.path.dirname(os.path.dirname(HERE))
TPL = os.path.join(SDK, "PortWork", "templates")
BLENDER = os.environ.get("RECON_BLENDER", "blender")
AK19 = "weapon_ak19_545x39"
pack = json.load(open(sys.argv[1], encoding="utf-8"))
guid, step = pack["guid"], sys.argv[2]
guns = sys.argv[3:] or list(pack["guns"])
MAIN = "weapon_izhmash_ak74n_545x39_LOD0"


def run(*a, quiet=True):
    r = subprocess.run([str(x) for x in a], stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, encoding="utf-8", errors="replace")
    if r.returncode:
        sys.exit("failed: %s\n%s" % (a, r.stdout[-3000:]))
    return r.stdout


py = lambda *a: run(sys.executable, "-X", "utf8", "-I", *a)
tool = lambda n: os.path.join(HERE, n)


def load(p):
    return json.load(open(p, encoding="utf-8"))


def save(p, d, indent=1):
    os.makedirs(os.path.dirname(p), exist_ok=True)
    with open(p, "w", encoding="utf-8") as f:
        json.dump(d, f, indent=indent, ensure_ascii=False)


def widen_peep(tris, w):
    """Opens a diopter sight's hole: {"piece", "centre": [x, z], "hole": radius now, "to": new radius, "keep": radius that stays}."""
    for t in tris[w["piece"]]:
        for c in t["c"]:
            dx, dz = c[0][0] - w["centre"][0], c[0][2] - w["centre"][1]
            r = (dx * dx + dz * dz) ** 0.5
            if 1e-6 < r < w["keep"]:
                f = (w["to"] + (max(r, w["hole"]) - w["hole"]) * (w["keep"] - w["to"]) / (w["keep"] - w["hole"])) / r
                c[0][0], c[0][2] = w["centre"][0] + dx * f, w["centre"][1] + dz * f


def sets_of(g):
    """texture sets: receiver + barrel + the moving metal of the model, one per part"""
    on_barrel = lambda p: "barrel" in p or p in ("cleaning_rod", "lower_handguard_cover")
    s = {"receiver": [p for p in g["nodes"][MAIN] if not on_barrel(p)], "barrel": [p for p in g["nodes"][MAIN] if on_barrel(p)],
         "action": [p for n, ps in g["nodes"].items() if n != MAIN for p in ps]}
    s.update({k: p["pieces"] for k, p in g["parts"].items()})
    return {k: {"pieces": v, "size": g["sizes"].get(k, 1024)} for k, v in s.items()}


def other_part(ref):
    o, k = ref.split("/")
    return os.path.join(SDK, "PortWork", pack["guns"][o]["name"], "parts", pack["guns"][o]["parts"][k]["prefab"])


def boxes(g):
    """weapon-space corners of the game's own parts on the gun"""
    pts = []
    for q in g.get("game_parts", {}).values():
        if "uses" in q:  # another gun's part
            o, k = q["uses"].split("/")
            t = load(os.path.join(TPL, o + "_tris.json"))
            pts += [c[0] for p in pack["guns"][o]["parts"][k]["pieces"] for x in t[p] for c in x["c"]]
            continue
        d = os.path.join(TPL, "part_" + q.get("size_like", q["template"]))  # size_like: the 6L18's mesh is stored turned, the 6L26 is as big
        for o in load(os.path.join(d, "prefab.json"))["objects"].values():
            if o and o["class"] == "Mesh":
                v = load(os.path.join(d, o["file"]))["vertices"]
                pts += [[f(p[i] for p in v) + q["slot"][i] for i in range(3)] for f in (min, max)]
    return pts


def fit_icon(path, tris, g, more=()):
    """Centre the inventory icon (PreviewPivot.Icon). The game's icon camera is fixed (63 px a cell, fitted to the height),
    so a gun of another length or magazine than the AK-74N sits off centre. Measured on the MPi-KMS's 5x2 icon in game:
    270 px per metre at the AK's scale 0.602, gun origin at (132.7, 2.8) px right of / below the centre."""
    W, H = 63.0 * g["item"]["props"].get("Width", 5), 126.0
    pts = [c[0] for ps in list(g["nodes"].values()) + [p["pieces"] for p in g["parts"].values()] for p in ps for t in tris[p] for c in t["c"]] + list(more)
    y0, y1, z0, z1 = (f(p[i] for p in pts) for i in (1, 2) for f in (min, max))
    doc = load(path)
    icon = next(o["data"]["Icon"] for o in doc["objects"].values() if o and o["class"] == "MonoBehaviour" and "pivotPosition" in o.get("data", {}))
    f = min(1.0, 0.94 * W / (270 * (y1 - y0)), 0.90 * H / (270 * (z1 - z0)))
    unit = 270 / icon["scale"]["x"]
    icon["position"]["x"] += (-270 * f * (y0 + y1) / 2 - 132.7) / unit
    icon["position"]["y"] -= (270 * f * (z0 + z1) / 2 - 2.8) / unit
    for a in "xyz":
        icon["scale"][a] *= f
    save(path, doc)
    print("icon %.0f x %.0f px in %.0f x %.0f, scale x%.3f, position %.4f %.4f" % (270 * f * (y1 - y0), 270 * f * (z1 - z0), W, H, f, icon["position"]["x"], icon["position"]["y"]))


for key in guns:
    g = pack["guns"][key]
    name, work = g["name"], os.path.join(SDK, "PortWork", g["name"])
    tris, tex = os.path.join(TPL, key + "_tris.json"), os.path.join(TPL, key + "_textures")
    tris_tex = os.path.join(TPL, key + "_tris_tex.json")
    if step == "dump":
        src = os.path.join(work, "_source")
        shutil.rmtree(src, ignore_errors=True)
        with zipfile.ZipFile(os.path.join(os.path.join(SDK, pack["models"]), g["dump"]["zip"])) as z:
            blend = next(n for n in z.namelist() if n.lower().endswith((".blend", ".fbx")))
            z.extract(blend, src)
        if blend.lower().endswith(".fbx"):
            new = os.path.join(src, "model.blend")
            code = ("import bpy; [bpy.data.objects.remove(o) for o in list(bpy.data.objects)]; bpy.ops.import_scene.fbx(filepath=%r, use_anim=False); "
                    "bpy.ops.wm.save_as_mainfile(filepath=%r)" % (os.path.join(src, blend), new))
            run(BLENDER, "-b", "--factory-startup", "--python-exit-code", "1", "--python-expr", code)
            blend = "model.blend"
        raw, rules = os.path.join(work, "dump.json"), os.path.join(work, "split.json")
        run(BLENDER, "-b", "--factory-startup", "--disable-autoexec", os.path.join(src, blend), "--python", tool("blend_dump_weapon_space.py"), "--", raw, *g["dump"]["transform"])
        save(rules, g["split"])
        print(key, py(tool("split_dump.py"), raw, rules, tris))
        if "materials" in g["dump"]:  # the model's material names -> the baker's
            d = load(tris)
            for ts in d.values():
                for t in ts:
                    t["m"] = g["dump"]["materials"].get(t["m"], t["m"])
            save(tris, d, None)
        if "borrow" in g["dump"] or "shell" in g["dump"]:
            sys.path.insert(0, HERE)
            import mesh_fixes
            text = open(tool("split_dump.py"), encoding="utf-8").read()
            ns = {}
            exec(text[text.index("def islands"):text.index("def inside")], ns)
            d = load(tris)
            for r in g["dump"].get("borrow", []):
                print("  %-24s <- %s: %d triangles" % (r["as"], r["from"], mesh_fixes.borrow(d, TPL, r)))
            if "shell" in g["dump"]:
                print("  inner walls: %d triangles" % mesh_fixes.shell(d, g["dump"]["shell"], ns["islands"]))
            save(tris, d, None)
        if "peephole" in g["dump"]:
            d = load(tris)
            widen_peep(d, g["dump"]["peephole"])
            save(tris, d, None)
    elif step == "bake":
        cfg, out = os.path.join(work, "textures.json"), os.path.join(work, "bake")
        save(cfg, {"sets": sets_of(g)})
        shutil.rmtree(out, ignore_errors=True)
        log = run(BLENDER, "-b", "--factory-startup", "--python", tool("ak19_bake_textures.py"), "--", tris, cfg, out)
        done = [l for l in log.splitlines() if l.startswith("SET")]
        if len(done) != len(sets_of(g)):
            sys.exit(log[-4000:])
        print(key + "\n" + "\n".join(done))
        py(tool("ak19_pack_textures.py"), tris, out, tex, tris_tex)
    elif step == "exports":
        rel = lambda p: os.path.relpath(p, SDK).replace("\\", "/")
        baked = lambda *s: {k: {"baked": rel(tex)} for k in s}
        shutil.rmtree(os.path.join(work, "built_model"), ignore_errors=True)
        save(os.path.join(work, "map.json"), {"frame": "weapon", "prefix": key, "nodes": g["nodes"], "materials": baked("receiver", "barrel", "action"),
                                               "points": g["points"], "new_points": g["new_points"]})
        print(key, py(tool("ak19_build_export.py"), os.path.join(TPL, "ak74n_model"), tris_tex, os.path.join(work, "built_model"), name + "_wo_launcher", os.path.join(work, "map.json")))
        parts = []
        for k, p in g["parts"].items():
            out = os.path.join(work, "parts", p["prefab"])
            spec = {"name": p["prefab"], "prefix": key, "slot": p["slot"], "pieces": p["pieces"], "children": p.get("children", {}),
                    "new_children": p.get("new_children", {}), "drop_children": p.get("drop_children", []), "materials": baked(k), "container": "Content/mods/%s/items/%s.prefab" % (guid, p["prefab"])}
            save(out + ".spec.json", spec)
            print(py(tool("build_part_export.py"), os.path.join(TPL, "part_" + p["template"]), tris_tex, out, out + ".spec.json").strip())
            if k == "handguard":
                print(py(tool("fit_grip_pose.py"), out, ",".join(map(str, p["slot"])), 0.021).strip())
            parts.append(out.replace("\\", "/") + "|Assets")
        py(tool("ak19_prepare_exports.py"), work, os.path.join(work, "built_model"), os.path.join(TPL, "ak74n_container"), os.path.join(TPL, "ak74n_event_data"), guid, name, AK19)
        # the simple model (other players' view) has the same skeleton: same attachment points
        sp = os.path.join(work, "simple", "prefab.json")
        doc, model = load(sp), load(os.path.join(work, "model", "prefab.json"))
        nodes = lambda d: {o["data"]["m_Name"]: (k, next(c for c in o["data"]["components"] if d["objects"][c]["class"] == "Transform"))
                           for k, o in d["objects"].items() if o and o["class"] == "GameObject"}
        ms, mm = nodes(doc), nodes(model)
        for n in list(g["points"]) + list(g["new_points"]):
            if n in ms:
                doc["objects"][ms[n][1]]["data"]["m_LocalPosition"] = model["objects"][mm[n][1]]["data"]["m_LocalPosition"]
            elif n in g["new_points"]:
                (sg, st), ng, nt = ms["mod_sight_rear"], "gun:go_" + n, "gun:tr_" + n
                doc["objects"][ng] = json.loads(json.dumps(doc["objects"][sg]).replace(json.dumps(st), json.dumps(nt)))
                doc["objects"][ng]["name"] = doc["objects"][ng]["data"]["m_Name"] = n
                t = json.loads(json.dumps(doc["objects"][st]))
                t["data"].update({"m_GameObject": {"$ref": ng}, "m_Children": [], "m_LocalPosition": model["objects"][mm[n][1]]["data"]["m_LocalPosition"]})
                doc["objects"][nt] = t
                doc["objects"][t["data"]["m_Father"]["$ref"]]["data"]["m_Children"].append({"$ref": nt})
        save(sp, doc)
        b = os.path.join(work, "assembled_bounds.json")
        at = lambda p, d: ",".join(map(str, p)) + "=" + d
        old = {"mz": [0.0003, -0.8694, -0.0005], "st": [0.0001, -0.2308, -0.0186], "mag": [-0.0001, -0.4402, -0.0241], "pg": [0, -0.3038, -0.0355],
               "dc": [0.0001, -0.4710, 0.0394], "hg": [0.0001, -0.4895, 0.0124]}
        print(py(tool("assembled_bounds.py"), b, "source", os.path.join(TPL, "ak74n_model"), *[at(v, os.path.join(TPL, "part_" + k)) for k, v in old.items()]).strip())
        print(py(tool("assembled_bounds.py"), b, "new", os.path.join(work, "model"), *[at(p["slot"], os.path.join(work, "parts", p["prefab"])) for p in g["parts"].values()],
                 *[at(p["slot"], other_part(p["uses"]) if "uses" in p else os.path.join(TPL, "part_" + p.get("size_like", p["template"]))) for p in g.get("game_parts", {}).values()]).strip())
        print(py(tool("fit_weapon_icon.py"), os.path.join(work, "container"), b).strip())
        previews = []   # the game's own items the gun comes with: shown in the Weapon Tuning window, not part of the mod
        for k, q in g.get("game_parts", {}).items():
            if "uses" in q:
                o, part = q["uses"].split("/")
                previews.append((k, None, "Assets/Content/mods/%s/items/%s.prefab" % (guid, pack["guns"][o]["parts"][part]["prefab"])))
                continue
            d = os.path.join(work, "preview_" + k)
            shutil.rmtree(d, ignore_errors=True)
            shutil.copytree(os.path.join(TPL, "part_" + q["template"]), d)
            doc = load(os.path.join(d, "prefab.json"))
            doc["container"] = "Content/port/%s/preview/%s.prefab" % (name, doc["objects"][doc["root"]]["data"]["m_Name"])
            save(os.path.join(d, "prefab.json"), doc)
            previews.append((k, d.replace("\\", "/") + "|Assets", "Assets/" + doc["container"]))
        fit_icon(os.path.join(work, "container", "prefab.json"), load(tris_tex), g, boxes(g))
        with open(os.path.join(work, "import_all.txt"), "w", encoding="ascii") as f:
            w = work.replace("\\", "/")
            f.write("\n".join([w + "/%s|Assets" % x for x in ("model", "simple", "muzzle_default", "muzzleflash", "event_data")] + parts + [x[1] for x in previews if x[1]] + [w + "/container|Assets"]) + "\n")
        for n in ("plan.json", "anim_poses.json"):   # same animations as the AK-19 port (the AK-74N's)
            shutil.copyfile(os.path.join(SDK, "PortWork", AK19, n), os.path.join(work, n))
        # the tuning file: only created, never overwritten (the user's work)
        port = "Assets/Content/port/" + name
        tf = os.path.join(SDK, port, name + ".tuning.json")
        if not os.path.exists(tf):
            t = load(os.path.join(SDK, "Assets/Content/port", AK19, AK19 + ".tuning.json"))
            mp = "%s/%s_wo_launcher.prefab" % (port, name)
            q = {"aim_camera": {"x": 0.0, "y": 1.0, "z": 0.0, "w": 0.0}}
            rot = lambda n: q.get(n) or model["objects"][mm[n][1]]["data"]["m_LocalRotation"]
            rec = [{"prefab": mp, "path": "Weapon_root/Weapon_root_anim/weapon/" + n, "position": dict(zip("xyz", p)), "rotation": rot(n)} for n, p in g["points"].items()]
            slots = {"cover": "mod_reciever", "sight": "mod_sight_rear", "handguard": "mod_handguard", "grip": "mod_pistol_grip", "stock": "mod_stock", "mag": "mod_magazine", "muzzle": "mod_muzzle", "bipod": "mod_bipod", "rail": "mod_mount"}
            t.update({"weapon": name, "guid": guid, "modelPrefab": mp, "animPlan": "PortWork/%s/plan.json" % name, "records": rec, "animLayers": [], "animOffsets": [], "animWelds": [], "animGroup": "",
                      "containerBundle": "client/bundles/assets/content/mods/%s/items/%s_container.bundle" % (guid, name),
                      "parts": [{"slot": slots[k], "prefab": "Assets/Content/mods/%s/items/%s.prefab" % (guid, p["prefab"])} for k, p in g["parts"].items()] + [{"slot": slots[k], "prefab": x} for k, _, x in previews]})
            save(tf, t, 4)
            print("new tuning file", tf)
