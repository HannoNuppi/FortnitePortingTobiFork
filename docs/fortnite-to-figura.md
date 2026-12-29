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

- `FiguraMeshConverter.ConvertRuntimeSkinned` uses the assembled Run-32 reference geometry basis `(Unreal X, Unreal Z, Unreal Y) * (32/180)`. It preserves original mesh positions, UVs, per-material faces, and all supplied triangles without pre-rotating individual body parts. The `SkinMesh` root applies the requested 180° yaw to the assembled model as a whole. Every source vertex retains six normalized aggregate weights derived from its Fortnite bone influences. The exported mesh lives as one assembled child under `SkinMesh`; the six standard Figura player groups are emitted as empty animation drivers and are rendered before the mesh.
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

1. **Runtime weighted skinning on six Figura player joints (experimental branch).** The exporter keeps the original assembled Run-32-style mesh as one `SkinMesh` group instead of baking it into six rigid pieces. Each source vertex carries six normalized weights aggregated from its original Fortnite bone influences. The six Figura groups (`Head`, `Body`, `RightArm`, `LeftArm`, `RightLeg`, `LeftLeg`) are emitted as transform drivers and appear earlier in the Blockbench outliner. The final `SkinMesh` group's `midRender` callback therefore runs after those six groups have calculated their current sibling-local `getPositionMatrix()` values and before the mesh vertices are submitted for drawing. It transforms each vertex through the corresponding bind/current joint matrices, blends the results by the original weights, converts the result back into `SkinMesh` local space, and writes the deformed position with Figura's mutable `Vertex:setPos`. Normals are recomputed by accumulating adjacent deformed triangle normals per source vertex. The model root applies a 180° yaw while the six driver groups retain Figura's native orientation. It uses Minecraft's live player-part animations; it does not import Fortnite animation clips or independently animate secondary joints. High-poly outfits may require setting the avatar's Figura **Render Instructions** permission to **Max**; that avoids the default per-frame Lua instruction cap but can increase CPU time and should be tested progressively.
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

The `feature/figura-run32-runtime-skinning` branch is an isolated rewrite based on the older assembled Run-32 geometry path. It leaves the existing `feature/fortnite-cpm-export` branch and all previous releases untouched. The experimental version adds one final SkinMesh group, six Figura player-joint driver groups, quantized six-weight vertex metadata, and a SkinMesh mid-render callback. Figura 1.20 source confirms that `midRender` runs after the part's local matrix is recalculated and before its vertices are pushed; the exporter orders the SkinMesh group after the six drivers. The runtime script reads sibling-local `getPositionMatrix()` values rather than `partToWorldMatrix()`, because Figura's optional world-matrix cache is disabled by default in normal third-person rendering. This code still requires a successful Windows build and an in-game Figura test. A successful C# build alone does not establish that the Lua API calls, version compatibility, render permissions, or performance work correctly in Figura 0.1.6 for Minecraft 1.21.1.

## Validation checklist

- Build the full .NET 10 solution with the Windows GitHub Actions workflow.
- Export a simple Outfit, then a multi-part Outfit with several materials.
- Open the generated `.bbmodel` directly in Blockbench and confirm that all external textures load.
- Put the generated ZIP in `.minecraft/figura/avatars` and confirm that Figura lists and loads it.
- Check scale, facing direction, root alignment, texture orientation, transparency, and per-material texture assignment.
- Compare the exported LOD0 triangle/vertex counts against the source DTO and compare each PNG's dimensions against its decoded source bitmap.
- For the runtime-skinning branch, verify that the `SkinMesh` group appears after the six driver groups in the model outliner and that Figura runs its mid-render callback without a Lua error.
- Test neutral pose, walking, sprinting, jumping, sneaking, swimming, and first-person/third-person transitions. Check shoulder/hip continuity, feet on the ground, and head/neck alignment.
- Watch Figura's render instruction budget and frame time with a high-poly outfit. The script precomputes bind-local vertex data once, but it still performs per-influence transforms and normal recomputation each render.
- The existing `feature/fortnite-cpm-export` branch remains the rollback path if the experimental branch regresses.

The exporter is intended for local conversion of assets the user has access to. The generated avatar ZIP contains Fortnite-derived model and texture data; do not redistribute those files unless the relevant rights allow it.
