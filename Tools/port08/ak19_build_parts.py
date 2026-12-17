"""Build every AK-19 part export listed in ak19_parts.json and the import list for the Bundle Importer.
Usage: python -I ak19_build_parts.py <part template exports dir (part_<key>)> <split dump> <work dir> <guid>"""
import json, os, subprocess, sys
here = os.path.dirname(os.path.abspath(__file__))
tpl_dir, dump, work, guid = sys.argv[1:5]
cfg = json.load(open(os.path.join(here, "ak19_parts.json"), encoding="utf-8"))
lines = []
for name, p in cfg["parts"].items():
    spec = {"name": name, "slot": p["slot"], "pieces": p["pieces"], "children": p.get("children", {}),
            "new_children": p.get("new_children", {}), "drop_children": p.get("drop_children", []),
            "materials": {p["set"]: {"baked": os.path.join(os.path.dirname(os.path.dirname(here)), cfg["textures"])}}, "container": "Content/mods/%s/items/%s.prefab" % (guid, name)}
    out = os.path.join(work, "parts", name)
    os.makedirs(os.path.dirname(out), exist_ok=True)
    spec_path = out + ".spec.json"
    with open(spec_path, "w", encoding="utf-8") as f:
        json.dump(spec, f, indent=1)
    print("#### " + name)
    r = subprocess.run([sys.executable, "-I", os.path.join(here, "build_part_export.py"),
                        os.path.join(tpl_dir, "part_" + p["template"]), dump, out, spec_path])
    if r.returncode:
        sys.exit("failed: " + name)
    lines.append(out.replace("\\", "/") + "|Assets")
with open(os.path.join(work, "import_parts.txt"), "w", encoding="ascii") as f:
    f.write("\n".join(lines) + "\n")
print("import list:", os.path.join(work, "import_parts.txt"))
