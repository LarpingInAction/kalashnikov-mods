# Kalashnikov mods for the Escape from Tarkov alpha reconstruction

Source of the **Kalashnikov pack** (`com.fiak.kalashnikovs`) by Fiak, made with the Recon Modding SDK (Unity 5.3.6p6):
AK-19, AK-12, RPK-74, RPK-74M, MPi-KMS, FB Beryl and Zastava M70.

Every stock, grip, handguard, dust cover, rear sight and muzzle device is its own item. The guns are sold by Prapor.
The mod has a client and a server side, and no DLLs. Its Prapor file replaces his whole offer list, so other mods
that change Prapor's offers clash with it. Downloads are under **Releases**.

The gun models are by DU1701, notcplkerry, GoldbergR and TastyTony: see [CREDITS.md](CREDITS.md).

## What is here

The folders mirror the SDK project, so they can be copied over it.

- `SourceModels/`: the original models, as downloaded.
- `Tools/port08/`: the scripts that turn them into game weapons. `kalash_pack.json` and the `ak19_*.json` files describe
  each gun: placement, pieces, attachment points, prices.
- `Assets/Content/Editor/`: the editor scripts, among them the **Weapon Tuning** window (*Reconstruction > Weapon
  Tuning*) for sights, hand poses and animation corrections.
- `Assets/Content/port/<gun>/<gun>.tuning.json`: the corrections made in that window.
- `mod/`: the server side exactly as it is in the release zip (items, texts, Prapor's offers, `mod.json`).
- `Tools/port08/item_ids.json`: the ids of every item, slot and offer. Saves hold them, so they never change.

## Building

Not in this repository, because it is not ours to publish:

- the Recon Modding SDK;
- the game. The guns use the skeleton, animations, sounds and materials of its AK-74N, which the scripts read from your
  own copy;
- the community's `port08` weapon porting scripts (`anim_plan.py`, `anim_transplant.py`, `typetree_adapt.py`,
  `weapon_port.py` ...), which go into `Tools/port08` next to these.

You also need Python 3 with UnityPy and Pillow, and Blender 4.5.

1. Copy `Assets`, `Tools` and `SourceModels` over the SDK project.
2. Set `RECON_UNITY` (Unity.exe of 5.3.6p6), `RECON_ALPHA` (the game's folder), `RECON_BLENDER` and `RECON_PYTHON`.
3. Export the game's AK-74N and its parts with the SDK's `export_bundle.py` into `PortWork/templates` (`ak74n_model`,
   `ak74n_container`, `ak74n_event_data`, `part_*`), and make the animation plan with `anim_plan.py`.
4. Bake the AK-19's textures: `blend_dump_weapon_space.py`, `split_dump.py`, `ak19_bake_textures.py`,
   `ak19_pack_textures.py`; the other guns' with `gun_port.py kalash_pack.json dump`, then `bake`.
5. `rebuild_pack.ps1 -NoInstall` makes the mod (the AK-19 first, through `rebuild_ak19.ps1`), builds and zips it.

Each script explains its arguments at the top. The zip ends up in `Build/Mods`.
