# Vesper Holo Table block

`VesperHoloBlock` (this folder) builds `SE2Vesper/content/VesperHolo`, the content project that adds the **Vesper Holo
Table 2.5 m** to the build menu (Decor, next to the vanilla tables; search "vesper"). It is a clone of the vanilla
Table 2.5 m under new GUIDs, so model, collision, placement and recipe stay vanilla; the plugin recognizes it by its
cube block GUID (`GameDrone.HoloBlockDefinition`) as a table and a holo emitter in one: no LCD, no naming, no
`holo attach`.

```
dotnet run -c Release --project tools/HoloBlock -- [--game <SE2 install>] [--out SE2Vesper/content]
```

Regenerate after a game update that changes Table250 or the definition set format (the output is deterministic; an
unchanged game gives byte-identical files). It reads the vanilla `Blocks/Table/250/*.def`, `definitionsets.vrb` and
`contentcache.vrb` (through Vesper.Core's VR3B codec), and writes:

- `VesperHolo.vrgproj`: a Mod project depending on Vanilla.
- `Content/Blocks/VesperHoloTable/*.def`: the six Table250 definitions with remapped GUIDs, plus a BlockKind in the
  vanilla Table block group (unlocked from the start in survival).
- `Content/definitionsets.vrb`: our definitions with their template bases. The bases are repeated as stubs listing
  our partials, which the game's `DefinitionList.Merge` appends to vanilla's.
- `Content/contentcache.vrb`: definition GUID -> file. Both binaries use the vanilla files' type tables and are
  decoded again before writing.

How it loads: the game only mounts content projects it is told about. The plugin's constructor
(`SE2Vesper/Game/HoloBlockProject.cs`, called from `VesperPlugin`) subscribes to `PluginHost.OnBeforeProjectsLoaded` and
adds `VesperHolo/` next to the plugin DLL (deployed there by `SE2Vesper/run-game.ps1` and `vesper link install`, shipped
in the release zip) with `LocalProjectLocator.GetProject`. Opt out with an empty `no-holo-block` file in the runtime
folder (`%APPDATA%\SpaceEngineers2\Vesper`). `vesper link status` shows `holo_block: ok` when the definition is
loaded.

Not yet tested: what the game does with a placed Vesper Holo Table when a world is loaded without the plugin. Keep
the plugin on for worlds that use one.
