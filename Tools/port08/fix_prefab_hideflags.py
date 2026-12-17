"""Set m_ObjectHideFlags to 1 on every object of a text-serialized prefab (how Unity saves prefabs); objects with 0
show as separate assets inside the prefab and the game's bundle loader refuses the bundle (BundleBuilderWindow checks
this). Stand-in for the main project's Tools/port1191/fix_prefab_hideflags.py. Run with the editor closed.

Usage: python -I fix_prefab_hideflags.py <prefab or folder>... [--apply]   (without --apply: report only)
"""
import os, re, sys

apply = "--apply" in sys.argv
paths = [a for a in sys.argv[1:] if a != "--apply"]
files = []
for p in paths:
    if os.path.isdir(p):
        for dp, dn, fn in os.walk(p):
            files += [os.path.join(dp, f) for f in fn if f.endswith(".prefab")]
    else:
        files.append(p)
pat = re.compile(r"^(\s+m_ObjectHideFlags: )(\d+)\s*$")
head = re.compile(r"^--- !u!(\d+) &(-?\d+)")
for f in sorted(files):
    text = open(f, encoding="utf-8").read()
    lines = text.split("\n")
    # the prefab's root GameObject stays visible (0): it is the prefab asset itself (AssetDatabase.FindAssets
    # "t:Prefab" skips a prefab whose root is hidden); the Prefab object (1001) keeps its own flags
    m_root = re.search(r"m_RootGameObject: \{fileID: (-?\d+)\}", text)
    root = m_root.group(1) if m_root else None
    n = 0
    cls = fid = None
    for i, line in enumerate(lines):
        h = head.match(line)
        if h:
            cls, fid = h.group(1), h.group(2)
            continue
        m = pat.match(line)
        if not m or cls == "1001":
            continue
        want = "0" if fid == root else "1"
        if m.group(2) != want:
            lines[i] = m.group(1) + want
            n += 1
    if n and apply:
        with open(f, "w", encoding="utf-8", newline="\n") as fh:
            fh.write("\n".join(lines))
    print("%s: %d object(s) %s" % (os.path.basename(f), n, "fixed" if apply else "to fix"))
