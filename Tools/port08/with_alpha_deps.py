"""Run a port08 script (anim_plan.py / anim_transplant.py) with the alpha's shared weapon animation bundles as extra
dependencies. The alpha's .manifest files are scrambled, so export_bundle.manifest_deps finds no dependencies there;
a weapon's clips live in animations.bundle / simple_animations.bundle.

Usage: python -I with_alpha_deps.py <StreamingAssets/Windows of the alpha> <script.py> <script args...>
"""
import os, runpy, sys

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
sys.path.insert(0, os.path.join(os.path.dirname(HERE), "bundle_import"))
import export_bundle

streaming = sys.argv[1]
script = sys.argv[2]
EXTRA = [os.path.join(streaming, "assets", "content", "weapons", "animations", n)
         for n in ("animations.bundle", "simple_animations.bundle")]
for p in EXTRA:
    if not os.path.exists(p):
        sys.exit("missing " + p)

_orig = export_bundle.manifest_deps


def manifest_deps(bundle, deps_root):
    deps = _orig(bundle, deps_root)
    return deps + [p for p in EXTRA if p not in deps and os.path.abspath(p) != os.path.abspath(bundle)]


export_bundle.manifest_deps = manifest_deps
sys.argv = [script] + sys.argv[3:]
if os.path.basename(script).lower() == "export_bundle.py":
    export_bundle.main()  # run_path would re-define manifest_deps in a fresh module, without the extra dependencies
else:
    runpy.run_path(script, run_name="__main__")
