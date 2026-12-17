"""First-person hands for the Weapon Tuning window's preview: one of the alpha's hand skins (assets/content/hands/...)
as a flat JSON mesh (Unity 5.3 JsonUtility can read it) plus its diffuse textures as PNG.

The skins carry no bones of their own: SkinnedMeshInfo._bonePaths names them on the player's skeleton
("Base HumanPelvis/.../Base HumanLUpperarm", ...); the window binds them by their last name to the weapon model's
arm bones (Base HumanL/R Upperarm, Forearm1-3, Palm, Digit11-53), which the clips animate.

Usage: python -I hands_export.py <hands skin .bundle> <out dir>
Writes <out dir>/hands.json and diffuse_<n>.png.
"""
import json, os, sys

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(os.path.dirname(HERE), "bundle_import"))
import UnityPy
from UnityPy.helpers.MeshHelper import MeshHandler


def main(bundle, out):
    os.makedirs(out, exist_ok=True)
    env = UnityPy.load(bundle)
    smr = info = None
    for o in env.objects:
        if o.type.name == "SkinnedMeshRenderer" and smr is None:
            smr = o
        elif o.type.name == "MonoBehaviour":
            t = o.read_typetree()
            if "_bonePaths" in t:
                info = t
    if smr is None or info is None:
        sys.exit("no skinned hands (SkinnedMeshRenderer + SkinnedMeshInfo) in " + bundle)
    r = smr.read()
    mesh = r.m_Mesh.read()
    h = MeshHandler(mesh)
    h.process()
    tris = h.get_triangles()
    mt = r.m_Mesh.deref_parse_as_dict() if hasattr(r.m_Mesh, "deref_parse_as_dict") else None
    bind = []
    for m in (mt or {}).get("m_BindPose", []) or []:
        bind += [m["e%d%d" % (i, j)] for i in range(4) for j in range(4)]
    if not bind:
        for m in mesh.m_BindPose:
            bind += [getattr(m, "e%d%d" % (i, j)) for i in range(4) for j in range(4)]
    idx, wts = [], []
    for w, ix in zip(h.m_BoneWeights, h.m_BoneIndices):
        ix, w = list(ix[:4]), list(w[:4])
        idx += ix + [0] * (4 - len(ix))
        wts += w + [0.0] * (4 - len(w))
    subs = []
    for k, sm in enumerate(tris):
        tex = ""
        if k < len(r.m_Materials):
            try:
                mat = r.m_Materials[k].read()
                for name, env_ in mat.m_SavedProperties.m_TexEnvs:
                    nm = name if isinstance(name, str) else getattr(name, "name", str(name))
                    if nm == "_MainTex" and env_.m_Texture.m_PathID:
                        img = env_.m_Texture.read().image
                        tex = "diffuse_%d.png" % k
                        img.save(os.path.join(out, tex))
            except Exception as ex:
                print("submesh %d: texture not exported (%s)" % (k, ex))
        subs.append({"indices": [int(i) for tri in sm for i in tri], "texture": tex})
    doc = {
        "name": os.path.splitext(os.path.basename(bundle))[0],
        "bones": [p.rsplit("/", 1)[-1] for p in info["_bonePaths"]],
        "vertices": [c for v in h.m_Vertices for c in v[:3]],
        "normals": [c for v in (h.m_Normals or []) for c in v[:3]],
        "uv": [c for v in (h.m_UV0 or []) for c in v[:2]],
        "boneIndices": idx,
        "boneWeights": wts,
        "bindposes": bind,
        "submeshes": subs,
    }
    with open(os.path.join(out, "hands.json"), "w", encoding="utf-8") as f:
        json.dump(doc, f, separators=(",", ":"))
    print("hands %s: %d vertices, %d bones, %d submeshes -> %s" % (doc["name"], len(h.m_Vertices), len(doc["bones"]), len(subs), out))


if __name__ == "__main__":
    if len(sys.argv) < 3:
        print(__doc__)
        sys.exit(2)
    main(sys.argv[1], sys.argv[2])
