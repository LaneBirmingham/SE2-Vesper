# Future feature: 3D ship viewer

Status: idea, researched 2026-11-23 (game 4.0.0.3169). Nothing implemented yet.

## Goal

`vesper view <target>` (blueprint or `<world>/<ship>`) builds a 3D model of the ship from the game's own assets and
opens it in the browser. The value over a screenshot is vesper's data on top of the model:

- highlight a group, or the blocks a selector matches (`family=Lights grid=0`)
- show what a hotbar slot drives (pick `1.3`, its blocks light up)
- arrows on thrusters by push direction, the main cockpit's forward/up
- hover a block for its name, type, groups and the slots bound to it

The same export (`.glb`) also opens in Blender or the Windows 3D Viewer.

## Licensing constraint

Models and textures are read from the user's own game install at run time, like the block catalog does today. Output
stays local (a file in a cache or temp folder). Never commit extracted assets, ship them in the package, or publish a
page that embeds them: that would redistribute Keen's content.

## What the game data offers (verified)

All paths are under `<install>/GameData/Vanilla/Content`.

**GUID to file**: `contentcache.vrb` root `Mapping` is a list of `{ResourceHandle: "{G}<guid>", FileHandle: "<path
relative to Content>"}`. Every `{G}...` reference in a `.def` resolves through it. The same archive's `BlobData` also
has `AssetModelMetadata` per model GUID (bounding box, LOD distances).

**Block to model**: each block folder has a `<Block>_BlockModelDefinition.def`
(`BlockModelComponentDefinitionObjectBuilder`) with `Model: "{G}<guid>"` (the `.vrm`) and `Dummies` (named
transforms: attachment points for subparts, effects, ...). It is listed in the block's `_ClientComposition.def`
components. The catalog already parses compositions, so the model GUID can be stored per block type.

**Models** (`.vrm`, 1480 files, about 2.4 GB) are VR3B archives the existing codec decodes:

| chunk | type | content |
| --- | --- | --- |
| `[Main]` | `Keen.VRage.Core.Model.Data.ModelData` | `BoundingBox`, `BoundingSphere`, `MaterialAssignments` (material name to material GUID), `LODs` (distances) |
| `Vertex_<lod>` | `...Model.Data.VertexData` | `Vertices` (float XYZ), `Normals`, `Tangents` (packed uint32), `TexCoords` (packed uint32), `TriangleIndices` |
| `Mesh_<lod>` | `...Model.Data.MeshData` | `Parts`: `Material` name and `IndicesCount` per part, in index order |
| `PreciseCollider` | `System.Byte[]` | physics, not needed |

Folders per block: `Models/NonFractured/` (use these), `Deformed/` and `Fractured/` (damage states, skip).

**Armor** is not a `.vrm`. `Armors/<Shape>/<size>/<Shape>_<size>.armblock` (`Keen.VRage.Game.Armor.Data.ArmorBlockModel`)
lists `Root.Sides[]`: `SrcSide` (GUID of an `.armside`), `SrcPlace` (position, `SizeMultiplier`), `Rotation`
(`Forward`/`Up` directions), `PlanarExtents` and `CoversWholeExtents` (used to hide faces between neighbors). An
`.armside` (`ArmorBlockSide`) has `Nodes` with `LODs` of `Vertices` (`Position` packed uint64, probably 4 half floats;
`Normal`, `TexCoord` packed uint32) and `Indices`, plus `Edges`. The light/heavy block definitions next to the
`.armblock` (`Light/`, `Heavy/` subfolders) should reference it; confirm which member.

**Materials**: `PBRMaterialDefinitionObjectBuilder` `.def` with `ColorMetalTexture`, `NormalRoughnessTexture`,
`ExtensionsTexture` GUIDs. Textures are `.dds`, mostly BC7 sRGB (DXGI 99), read by a BC7 decoder (or the GPU, in
the viewer). Many blocks have a `Materials/LastLOD/` material: a small (128x128) baked atlas of the whole block, the cheapest way to get a textured
look. Full detail uses shared tiling materials under `BlockMaterials/` plus the paint color.

**Paint**: each block's `CubeBlockObjectBuilder.Color.Values` (XYZW), probably HSV like SE1's `ColorMaskHSV`;
confirm in the game code before converting to RGB.

**Placement**: block position and orientation already come from the blueprint model (`Model/Blueprint.cs`,
`Catalog.LocalToGrid`, `Catalog.QuatRotate`). Subgrids (rotor/hinge/piston heads) have their own transforms.

## To confirm in the game code (ilspycmd)

- Packing of `Normals`, `Tangents`, `TexCoords` (uint32) and armor `Position` (uint64).
- Which armor block definition member points at the `.armblock`, and how neighbor faces are culled.
- Paint color space (`Color.Values`) and how skins change it.
- How subparts are placed (which `Dummies` entry, which model), e.g. door panels, rotor tops, turret heads.

## Plan

1. **Export**: `src/Vesper.Core/View/` builds a glTF 2.0 binary (`.glb`) with one mesh per block model (LOD0 or LOD1),
   instanced per block, flat paint colors, per-block extras (entity id, ref, name, groups). Armor at first as boxes
   from the catalog's `cell_groups`. Cache converted models per game version, like the catalog.
2. **Viewer**: a static three.js page (local file, no server) that loads the `.glb` plus a JSON sidecar with vesper
   data (groups, toolbars, selector results) for highlighting and hover info. `vesper view <target> [--select ...]
   [--group ...] [--slot 1.3]`.
3. **Armor**: real `.armside` geometry with neighbor culling.
4. **Textures**: LastLOD atlases first, then full materials with paint color.

Tests: decode a few `.vrm`/`.armblock` fixtures (small ones, generated in tests from the install only when present,
never committed), check vertex counts and bounds against `AssetModelMetadata`; export a fixture blueprint and validate
the `.glb` structure. In-game check: compare a screenshot of a pasted ship with the viewer from the same angle.
