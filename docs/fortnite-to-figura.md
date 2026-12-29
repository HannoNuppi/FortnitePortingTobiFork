# Fortnite Porting → Figura (NeoForge 1.21.1)

## Primary target

Figura is the preferred Minecraft target for Fortnite outfit models.

The target build is Figura `0.1.6+1.21.1` for NeoForge. Figura accepts Blockbench Generic Model projects (`.bbmodel`) and native mesh geometry. The exporter now writes Blockbench 5.0 format, including its separate `groups` and `outliner` fields.

- Mod: https://modrinth.com/mod/figura
- NeoForge 1.21.1 release: https://modrinth.com/mod/figura/version/AvgeQoZm
- Blockbench workflow: https://docs.figuramc.org/start_here/BlockBench
- Avatar ZIP format: https://docs.figuramc.org/start_here/Avatar%20File%20Format
- Blockbench .bbmodel format: https://blockbench.net/wiki/docs/bbmodel/

## Current exporter implementation

### Figura archive and Blockbench format

- Each export is a ZIP containing `avatar.json`, `models/fortnite_outfit.bbmodel`, a root-level `script.lua`, and external PNG files under `textures/`.
- The generated Lua script runs `vanilla_model.PLAYER:setVisible(false)` so Figura hides the vanilla player skin and cape while the imported outfit is rendered. `avatar.json` explicitly lists `autoScripts: ["script"]` so the hide script is selected at avatar initialization.
- The Blockbench project declares `meta.format_version = "5.0"` and `meta.model_format = "free"` (Generic Model).
- Groups and their outliner hierarchy are emitted as separate Blockbench 5 fields.
- Texture metadata uses external, relative paths. Those paths resolve from `models/fortnite_outfit.bbmodel` to the PNG files in the same avatar folder.
- Each face points to its actual material texture; the exporter no longer combines materials into a shared atlas.

### Geometry and texture quality

- `FiguraMeshConverter` reads the first non-Nanite skeletal-mesh LOD, normally LOD0, and preserves every vertex and triangle supplied by that LOD. The coordinate basis is Unreal `+X` forward, `+Y` right, `+Z` up to Figura `-Z` forward, `+X` right, `+Y` up, followed by the configured 180° yaw. Positions, directions, inverse bind scales, and quaternion rotations all use this same reflected basis; triangle winding is reversed to keep face normals and back-face culling consistent. Component-space bone-pivot deltas are transformed back into the selected bone's local frame before joint alignment, so the primary limb/spine axis and forward axis are compared in the same coordinate space. The exporter does not decimate or weld the mesh.
- `FiguraTextureCollectionBuilder` retains the full decoded width and height of each diffuse, normal, specular-mask, and emissive texture. Each material's texture set is emitted as a lossless PNG family: the base texture and `_n`, `_s`, `_e` channels where present. Secondary maps keep their own pixel dimensions while sharing the diffuse map's UV reference dimensions.
- Texture bitmaps are encoded to temporary files as they are collected, then streamed into the ZIP. This reduces peak memory use compared with keeping the entire texture set as decoded bitmaps.
- ZIP output has a 1 GiB uncompressed-payload limit. It is intended for local use; no cloud-upload cap is applied by this exporter.

### Fortnite outfit extraction

- `ExportContext.ExportFiguraOutfit` resolves the Outfit's `BaseCharacterParts`, with the HeroDefinition specialization fallback used by the normal Outfit exporter.
- Character-part material overrides are applied per material slot.
- Diffuse/BaseColor textures are resolved through CUE4Parse's layered material-parameter resolver, including its material-to-UV-channel mapping. The exporter reads the selected UV channel for each material section instead of always using UV0.
- Normal, specular-mask, and emissive maps are exported into Figura's `_n`, `_s`, and `_e` texture channels when those parameters are available. If no diffuse texture can be resolved, the exporter uses its BaseColor tint or a white fallback.
- The exporter writes one local `.zip` avatar per selected Outfit.

### UI

The Assets export menu includes **Minecraft (Figura)**. The option currently accepts Outfit selections only, prompts for an output folder, and writes Figura avatar ZIPs there. For automatic discovery, choose the Minecraft instance's `.minecraft/figura/avatars` folder as the destination.

## Local use and file size

Figura recognises avatar ZIPs containing `avatar.json` and Blockbench `.bbmodel` projects. Place the ZIP in `.minecraft/figura/avatars` for local use.

Figura's online multiplayer upload has a separate default size limit (commonly 100 KiB). That is not an exporter limit and does not prevent local ZIP use. This exporter intentionally does not target online upload size.

The 1 GiB exporter limit is a file-format/output safeguard, not a guarantee that every 1 GiB model will render smoothly. Very large textures and meshes can still exceed available RAM, GPU texture limits, or practical Minecraft rendering limits. Tests should increase outfit complexity progressively.

## What is and is not preserved

The exporter now preserves the selected LOD's geometry and the decoded pixel dimensions of exported material maps. That removes the deliberate geometry/texture reduction that was present in the first version. It does **not** make Figura render Fortnite's Unreal material pipeline identically.

Current limitations:

1. **Native Figura player-joint retargeting (weighted bind-pose pass).** The exporter reads Fortnite's reference skeleton and all per-vertex bone influences, aggregates those weights into six Figura parent types (`Head`, `Body`, `RightArm`, `LeftArm`, `RightLeg`, and `LeftLeg`), and blends each vertex's transformed position into one shared Minecraft neutral pose. The same baked vertex position is reused by every triangle/group that references that source vertex, preventing neutral-pose cracks where triangles are split across parent types. Triangles are still assigned to the dominant parent type for native Figura animation, so joints remain rigid per triangle while moving; animation seams can still occur at shoulders and hips. The source bone's inverse component rotation and scale are applied before per-joint alignment. All six target frames align both their primary axis and the same converted Unreal `+X` forward vector to Minecraft's `-Z` front. Primary joint axes are now derived from component-space pivot deltas and transformed into the selected source bone's local frame before alignment. Actual `neck` joints are assigned to the torso, while `necklace` accessory bones inherit their real parent rather than being mistaken for neck joints. The head's local up/forward frame is aligned to the upright Minecraft head frame. Leg vertical scale is calculated from each outfit's thigh-to-foot bone distance, with a sole allowance, to keep shoes at Minecraft ground level. A modest 1.08 horizontal/depth cross-section factor enlarges parts around their own joint pivots without increasing player height or lowering the feet. The Fortnite pelvis maps to Y=12, the head anchor to Y=28, and the six groups use Figura's built-in player transforms without a per-frame Lua vertex loop. Secondary Fortnite joints such as elbows, knees, fingers, and facial bones are not independently animated.
2. **No imported Fortnite emotes or animation clips yet.** The model follows Minecraft's built-in player pose through Figura parent types. Unreal animation sequences, montages, curves, notifies, and timing are not converted.
3. **No edit styles yet.** The exporter resolves the base character parts and material overrides. ItemVariant/style selection and mesh replacement styles require another pass.
4. **Approximate material and mesh shading.** Diffuse, normal, specular-mask, and emissive textures are exported where CUE4Parse can resolve them. Roughness, metallic, opacity logic, layered Unreal shader operations, and Fortnite's original material graph are not reproduced. The Blockbench mesh format used here does not carry Fortnite's original per-vertex normals; Figura calculates normals from the triangles and can smooth them, so the result cannot reproduce Unreal's exact shading.
5. **Player reference calibration.** Unreal centimeters now map 180 cm to the standard 32-unit Blockbench player height. Figura `Head` and `Body` groups use the standard `(0, 24, 0)` pivot; the writer also has standard arm/leg pivot coordinates ready for future per-limb groups. The exact Fortnite skeleton-to-player pose still needs in-game validation.
6. **No Nanite geometry reconstruction.** The exporter uses the normal non-Nanite LOD path. It does not reconstruct Nanite's virtualized geometry representation.

## CPM remains available as a secondary format

The native CPM writer remains in the branch at:

`src/FortnitePorting.Exporting/Minecraft/CpmModelWriter.cs`

CPM is useful as a secondary, more cube-oriented export. It is not the recommended primary target for Fortnite skins because arbitrary triangle meshes must be approximated as cubes and therefore lose surface detail.

## Validation status

GitHub Actions Run #84 successfully compiled the preceding joint-frame revision, but an in-game screenshot showed that it regressed orientation: the converted skeleton used the wrong forward basis and mixed parent-space child translations with component-space rotations. The latest correction changes the full Unreal-to-Figura axis mapping, quaternion and scale conversion, and derives bone axes from component-space pivot differences before bringing them into the selected bone's local frame. It retains weighted shared bind-pose retargeting, exact neck-versus-necklace classification, outfit-specific leg-height fitting, and the 1.08 cross-section adjustment. This correction still requires a successful build and an in-game verification. A successful C# build does not prove that every outfit is correctly aligned or textured.

## Validation checklist

- Build the full .NET 10 solution with the Windows GitHub Actions workflow.
- Export a simple Outfit, then a multi-part Outfit with several materials.
- Open the generated `.bbmodel` directly in Blockbench and confirm that all external textures load.
- Put the generated ZIP in `.minecraft/figura/avatars` and confirm that Figura lists and loads it.
- Check scale, facing direction, root alignment, texture orientation, transparency, and per-material texture assignment.
- Compare the exported LOD0 triangle/vertex counts against the source DTO and compare each PNG's dimensions against its decoded source bitmap.
- Only after static models load correctly, add skeleton-aware parent transforms, skinning, and animation conversion.

The exporter is intended for local conversion of assets the user has access to. The generated avatar ZIP contains Fortnite-derived model and texture data; do not redistribute those files unless the relevant rights allow it.
