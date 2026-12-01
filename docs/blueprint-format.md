# Space Engineers 2 blueprint and archive format

Reverse-engineered from the game assemblies (VRage / Game2, game 4.0.0.3169) and confirmed by byte-exact round trips
of every local blueprint and save, plus in-game paste tests.

## Blueprint folder

`%APPDATA%/SpaceEngineers2/AppData/Blueprints/<folder>/`

| File | Content |
|------|---------|
| `.container-info` | JSON `ContainerInfo<BlueprintMetadata>`: `UserInfo.DisplayName`, `BaseMetadata.Title` (the pasted root grid is renamed to this), `BlockCount`, `PCU`, workshop fields |
| `grid.json.vrb` | VR3B archive, root type `EntityBundle` |
| `snapshot.vrb` | entity object builder snapshots per composite definition (not affected by groups/toolbars) |
| `icon.png`, `screenshots/` | images |

The game loads `grid.json` (plain JSON) first if present, then `grid.json.vrb`, then `grid.json.bak.json`; the
deserializer detects JSON vs binary. Vesper writes binary VRB, like the game.

## VR3B archive

- 192-byte header: magic `VR3B`, version, entries for the main chunk, bundle table, type table and optional chunk
  table. Each entry: offset, xxh64 checksum (seed = uint32 of "VR3B"), stored size, uncompressed size, compression
  (0 none, 1 zlib, 2 brotli; the game writes brotli).
- Bundle table: (UTF-16 name, 4-int version) e.g. `Game2 2.3.0.2798`, `VRage`, `System.Runtime`.
- Type table: the reflected type model (below); the archive is self-describing.
- Main chunk: the root value, encoded against the type table.

## Type model

Name entries (`N` simple, `A` array, `G` generic) and schema entries (`T` atomic, `C` composite with members,
`D` dictionary, `L` list, `S` set). Indices below 512 are predefined .NET types (object, string, primitives, Guid,
List, Dictionary, Nullable...).

Type flags: Polymorphic 1, SharedRef 2, ValueType 4, KeyType 8, DiskBlittable 0x10, NamedType 0x20,
HumanReadable 0x40, CopyFlags 0x80. Serializer flags: Poly 1, NestedPoly 2, NNPoly 4, Shared 8, NestedShared 0x10,
NNShared 0x20, Optional 0x40, Copy 0x80, Transfer 0x100 (`Transfer()` shifts the nested bits one level down).

Values: prefix bytes Value 0x00, Null 0xFF, Delta 0x80, Name 0x81 (back reference / named value), InlineTypeName
0x82. Compact optional integers are 4 bytes (`b1 | b2<<8 | b3<<16 | b0<<24`); collection lengths double as the
prefix. Polymorphic slots carry a compact schema index; shared references carry an object id (later occurrences are
`Name(id)` back references). Blittable structs are raw bytes and may contain non-zero padding (preserved).

## EntityBundle

```
EntityBundle { Roots: int, Entities: [Name(entityId)], Builders: [EntityObjectBuilder | Name(objectId)] }
```

`Entities[i]` pairs with `Builders[i]`. The first `Roots` builders are the root grids, inline; `Builders[0]` is the
blueprint's GridRoot. Other entries register entities that something references by entity id (group members, toolbar
targets); their builder is a back reference to an object defined inside a grid. New entities use `max(id) + 1`.

`EntityObjectBuilder { Definition: Name(composite guid), ObjectBuilders: KeyedList<Guid, polymorphic OB> }`.

Grid builder components: `CubeGridObjectBuilder` (`DisplayName.RawText`), `HierarchyComponentObjectBuilder.Children`
(the blocks: `{Key: block uuid, Value: block builder}`; the uuid carries a sequential id in bytes 8..16, shown as
`grid:id` refs), `CubeGridGroupsComponentObjectBuilder` (groups).

Block builders: `ChildTransformComponentObjectBuilder` (position in meters, orientation quaternion), a component
with `DisplayName.RawText` (custom name, or `{Loc:Key} {BLOCK_SIZE:guid}` by default),
`BlockToolbarServerObjectBuilder` on controllers, plus per-feature object builders.

## Groups

`CubeGridGroupsComponentObjectBuilder.Groups: List<GridGroup> | null`

`GridGroup { Blocks: [Name(entityId)], SubGroups: [GridGroup], DisplayName: string, ShowInTerminal: bool, Depth: int }`
(2.x schema: no ShowInTerminal/Depth). Rules from `CubeGridGroupsComponent`: a block is in at most one group (later
duplicates are dropped on load), subgroups cannot have subgroups, members must be blocks of that grid, empty groups
are not saved. `Depth` is recomputed at runtime; the game always saves 1.

## Toolbars

`BlockToolbarServerObjectBuilder.Tiles`: pages of slots (cockpit 9 x 10), each a polymorphic tile or null.

- `ToolbarActionTile { Icon, Overlays, Reference, Action }`; the game stores the target's icon.
- Targets:
  - `ToolbarActionBlock { Block: Name(entityId), Grid: Name(entityId), OccupiedCell, Valid, Label, GridName, Composite }`.
    `OccupiedCell` = min corner of the block's first occupied-cell group after transforming it by the block's
    position (`round(pos / 0.25)`) and orientation; used as a fallback when the entity ref does not resolve.
  - `ToolbarActionGroup { GroupName: string[] path, Grid, Label, Valid, GridName, GroupIcon }`; resolved by name
    path (case-insensitive), so renaming a group must update tiles.
  - `ToolbarActionTargetKind { Kind: Name(block kind guid), Valid }` for tool actions.
- Actions:
  - `DetailModelToggleToolbarAction { DetailModelType, PropertyName }`
  - `DetailModelButtonToolbarAction { DetailModelType, MethodName }`
  - `DetailModelSetToolbarAction { DetailModelType, PropertyName, Value: boxed }`
  - `DrillBlockToolAction`, `IntegrityBlockToolAction`, `WeaponBlockToolAction`, `PistonBlockToolAction`,
    `HingeBlockToolAction` (no members).

`DetailModelType` is the full name of the type declaring the member. Which members qualify (`ToolbarActionInfo`):
toggle = public bool property with a public setter and `[SyncFromClients]`; set = any such property; button = public
method with `[Button]` or `[Label]`; `[NoToolbarAction]` excludes. A detail model applies to a block when all its
`[Component]` requirements are present on the block's composition.

## Game data

`GameData/Vanilla/Content`: `.def` JSON definitions (with delta encodings for inherited definitions: keyed lists
`Keys/Changed/Removed`, dictionaries `ModifiedKeys/RemovedKeys`), `definitionsets.vrb` (base definition chains),
`contentcache.vrb` (model occupancy by model handle), `MainMenuData/Texts/<lang>/*.loc-texts` (localization; enum
labels use `<Enum>_<Name>` keys). Block size shown in names = `DisplaySizeOverride` or bounding box max * 0.25 m.

Thrusters push along the block's local Forward (0, 0, -1) rotated by the block orientation.

## World saves

`SaveGames/<folder>/` is a container: `savegame.vrb` (EntityBundle of the live world), `sessioncomponents.vrb`,
`snapshots.vrb` (EOB snapshots), `assetjournal.vrb`, `modlist.vrb`, `Blobs/` (streamed-out data: voxel storage,
encounters, entity bundles of areas far from the player at save time), `.container-info` (DisplayName,
`SaveGameCreationTimeInTicks` in UTC .NET ticks, SaveKind), `.autosaves/<n>/` (5 rotating full saves) and
`.backups/<id>/`.

- Root entities of `savegame.vrb` include grids, floating objects, voxel maps, encounters, safe zones and more;
  grids are the roots with a `CubeGridObjectBuilder`. Nested EntityBundles appear inside encounters and projector
  `ProjectionData`.
- Entity ids (`Name(int)` in `Entities`, and references to them) come from one `EntityProxySerializationContext` per
  save, shared by `sessioncomponents.vrb` (written first) and `savegame.vrb`, allocated from 0 in order of first use.
  New ids must exceed every id in every bundle of the file (nested ones go higher than the root table).
- Mechanical links: `MechanicalBlockObjectBuilder.ConnectedEntity` (and subclasses: Piston, Hinge, ...) names the
  attached block entity. Connector and landing gear (`MagneticBlockObjectBuilder`) links join separate ships.
- Ownership: `OwnershipObjectBuilder.Owner._id`; the game's own grids use identity 1 (and 2 for a hostile faction),
  players get large hash ids.
- `sessioncomponents.vrb` cannot be decoded by the reflection codec: `ProceduralGeneratorServerSessionComponent`
  still writes `SpawnedEncounters` although its schema (since 4.0.0.2300) no longer lists it.
- Which version loads: Continue uses `EngineOptions/GameOptions` `LatestGame` + `LatestBackup` (`{"Id":
  ".autosaves\169", ...}`, null = main save); the load menu preselects that for the latest world and the newest
  version by save time for others.
- Game log (`Temp/Logs/SpaceEngineers2_<date>_<time>_<ms>_<pid>.log`): `LoadGameAsync ... save:<folder>`,
  `[Saving] Starting autosave <folder>`, `[Saving] Finished save <display name>: Success`,
  `GameAppComponent.TransitionToMainMenu() - START` (leaving; waits for saves), `TransitionToMenu listener activated`
  (at the menu), `LOADING_TIME|ApplicationExit`.
