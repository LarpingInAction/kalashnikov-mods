"""After ak19_bake_textures.py: packs its maps for the alpha's weapon shader and merges the unwrapped triangles.
  <set>_diff.png = colour + alpha (reflection mask), <set>_spec.png = gloss (grey), <set>_nrm.png = normal map (RGB)
Usage: python -I ak19_pack_textures.py <split dump.json> <bake dir> <textures out dir> <out dump.json>"""
import glob, json, os, shutil, sys
from PIL import Image, ImageChops
# bare metal comes out brighter under the game's shader than in Blender: worn pixels (the bake's blue channel) toned down
SOFT_COLOUR, SOFT_SHINE = 0.26, 0.30
tone = lambda im, worn, k: ImageChops.multiply(im, worn.point(lambda v: int(round(255 - k * v))))
dump_path, bake, tex, out = sys.argv[1:5]
dump = json.load(open(dump_path, encoding="utf-8"))
os.makedirs(tex, exist_ok=True)
for f in sorted(glob.glob(os.path.join(bake, "tris_*.json"))):
    name = os.path.basename(f)[5:-5]
    dump.update(json.load(open(f, encoding="utf-8")))
    col = Image.open(os.path.join(bake, name + "_col.png")).convert("RGB")
    mask, gloss, worn = Image.open(os.path.join(bake, name + "_msk.png")).convert("RGB").split()
    col = Image.merge("RGB", [tone(c, worn, SOFT_COLOUR) for c in col.split()])
    mask = tone(mask, worn, SOFT_SHINE)
    Image.merge("RGBA", (*col.split(), mask)).save(os.path.join(tex, name + "_diff.png"))
    Image.merge("RGB", (gloss, gloss, gloss)).save(os.path.join(tex, name + "_spec.png"))
    Image.open(os.path.join(bake, name + "_nrm.png")).convert("RGB").save(os.path.join(tex, name + "_nrm.png"))
    print(name, col.size)
json.dump(dump, open(out, "w", encoding="utf-8"))
