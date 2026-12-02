# SE2 Vesper

Vesper, a ship AI companion for **Space Engineers 2**, all C# on .NET 9. Two ways in: the player talks to her in game
(the Vesper plugin, with Vesper herself running inside it), or talks to their coding agent, which drives the
`vesper` CLI to read and edit game files and, through the plugin, the running game. Scopes so far: ship setup in
blueprints and world saves (block groups, cockpit/button panel hotbars, action bindings, names), and a live ship AI:
reading the running world and flying autonomous drone missions (ore surveys, goto, return and dock).

## Talking to the user about their ships

Load the skill at `.agents/skills/se2-vesper/SKILL.md` (Claude Code: `.claude/skills/se2-vesper/`) whenever the
user mentions SE2 ships, blueprints, groups, hotbars or toolbars. It holds the persona, workflow, game rules and
command reference. Run the CLI from this repo with `.\vesper.cmd <command>` (`./vesper.cmd` from bash): it builds
`vesper.exe` when its sources changed (needs the .NET SDK 9+), then runs it.

## Working on the code

- Build and test: `dotnet test Vesper.slnx` (codec, model, CLI, companion, voice), `dotnet test
  SE2Vesper\tests\SE2Vesper.Tests` (the plugin's logic, missions flown against a simulator), `dotnet test
  launcher\SE2Launcher.slnx`. One version for everything in `version.props` (plugin, Vesper, vesper.exe, launcher,
  release zip).
- Layout:
  - `src/Vesper.Core/` blueprint and world files, no UI:
    - `Vrb/` VR3B archive + reflected type model codec. Must stay byte-exact (`tests/Vesper.Core.Tests`: `VrbTests`,
      `CodecTests`).
    - `Game/Catalog.cs` block catalog built from game data (cached in `%LOCALAPPDATA%/se2-vesper/cache`).
    - `Game/Actions.cs` + `Data/game_metadata.json` toolbar actions per block (regenerate with
      `tools/GameMetadataExtractor`: `dotnet run -c Release -- <SE2 install> ../../src/Vesper.Core/Data/game_metadata.json`).
    - `Schemas.cs` + `Data/schema_library.typetable` type layouts imported into blueprints that lack them.
    - `Model/Blueprint.cs` model (grids, blocks, groups, toolbars, selectors, validation, save with backup). A scope
      restricts the view to one ship's grids inside a bigger bundle.
    - `Model/World.cs` world saves: save versions (which one the game loads next), ship discovery, `WorldShip`
      (writes only when the game does not have the world loaded, the file is unchanged since read, after a backup),
      and `OpenTarget` (`<blueprint>` or `<world>/<ship>`).
    - `Game/Running.cs` running game detection from the game's per-process log (main menu vs loaded world).
    - `Model/Spec.cs` declarative edits and the suggester. Every CLI edit command builds a spec and calls
      `ApplySpec`, so new edit features belong there first.
    - `Link/` the Vesper Link pipe client (`LinkClient.cs`) and building, deploying and enabling the plugin
      (`Plugin.cs`: deploy to `SE2Vesper/bin/Deploy`, DEV_PLUGINS, the runtime folder).
    - `Py.cs`, `Py.Text.cs`, `Json/PyJson.cs`: Python-compatible formatting (float repr, `str.format`, `json.dumps`
      layout, sorting). The CLI's output, `companion.json` and the cache files keep the exact formats agents, the
      skill and existing user files were written against; golden values in `tests/Vesper.Core.Tests/Data`.
  - `src/Vesper.Cli/` `vesper.exe` (framework-dependent): `Cli.cs`, `Commands/` (blueprint, world, link, live,
    mission, holo, perf, companion, vrb, install-skill, launcher), an argparse-compatible parser (`Args/`). Same
    commands, flags, exit codes and `--json` shapes as before; `-h` lists them.
  - `src/Vesper.Companion/` Vesper herself, plain logic (no game types, no native code; see `docs/companion.md`):
    settings, credentials, the turn loop, chat backends (Claude Code + MCP tool server, any OpenAI-compatible
    endpoint), background jobs (headless coding agent), keys, the chat line, HUD state (`hud.set`), the settings page,
    `Hosting/CompanionHost.cs` (runs her for the plugin).
  - `src/Vesper.Voice/` microphone (NAudio), speech to text and her voice (sherpa-onnx: Parakeet TDT v3, Kokoro),
    model downloads, native library loading from next to the DLL. Implements `Vesper.Companion.Speech`.
  - `skill/se2-vesper/` the agent skill (source of truth). After editing it, run `.\vesper.cmd install-skill
    --project` to refresh the copies in `.claude/skills/` and `.agents/skills/` (a test checks they match).
  - `tests/` xunit per project; `tests/fixtures/` blueprints and a spec; `tests/FakeClaude` stands in for Claude
    Code. Voice tests that need the real models skip until they are downloaded (`tests/Vesper.Voice.Smoke`).
  - `tools/` `GameMetadataExtractor` (toolbar actions from the game assemblies), `HoloBlock` (the Vesper Holo Table
    content project), `vesper-build.ps1` (what `vesper.cmd` runs to rebuild vesper.exe).
- Plugin (`SE2Vesper/`, see `docs/vesper-link.md`), laid out like the PrototypeEngineers prototypes (Keen's skill,
  `%USERPROFILE%\prototype-engineers-skill`): `SE2Vesper.csproj` with `VesperPlugin.cs` (entry, a 1 s pump that
  installs the features once the engine is up), `Game/` (the only code touching the game: features and their hooks
  in `Game/Hooks.cs`, the binding, holo renderer, HUD screen), plain-logic folders (`Flight/ Holo/ Hud/ Link/ Math/
  Missions/ Planning/ Ships/`, no game types: the build's boundary check and the tests enforce it), `Hosting/`
  (Vesper herself in the plugin: `GameCompanion` starts `src/Vesper.Companion` once the link is up, `InProcessLink`;
  see docs/companion.md "Inside the game"), `SE2Core/` (vendored from the skill, never edit), `PluginKeys.cs`
  (keybinds.json), `Loader/` (`SE2Vesper.Loader.dll`, what the game loads: it loads SE2Vesper.dll in a try/catch so
  a game update can never stop the game's start). Her DLLs deploy next to SE2Vesper.dll. Dev loop:
  `SE2Vesper/run-game.ps1` (build, deploy to `SE2Vesper/bin/Deploy`, launch) or `.\vesper.cmd link install`; offline
  load check: `.\vesper.cmd link check --built`; after a game update the skill's `compat-check.ps1 -Project
  SE2Vesper`. Mission features belong in the logic folders first, with a simulator test; `Game/` stays thin.
  Runtime files (logs `Vesper_*.log`, `status.json`, switches, `Vesper.url`) go to `%APPDATA%\SpaceEngineers2\Vesper`.
- Everything that ships targets `net9.0` (the game runs on .NET 9; not `net9.0-windows`, so the plugin can reference
  it). Windows APIs go through P/Invoke with `[SupportedOSPlatform("windows")]`; no reflection tricks that fight
  trimming.
- Release: `package.ps1 [-Test]` builds `dist/SE2Vesper_v<version>.zip`: the prototype package format (plugin DLLs,
  `launch.cmd`, `find-game.ps1`, README, `built-for.txt`) plus her DLLs and natives, `vesper.exe` next to them,
  `workspace/` (AGENTS.md and the skill, where her background jobs run) and `THIRD-PARTY-NOTICES.txt`. The zip's own
  files live in `package/`. `-Test` runs the tests, then unzips the result and proves it (offline load check,
  vesper.exe commands, her jobs' workspace and CLI, no Python). New or updated dependencies go into
  `package/THIRD-PARTY-NOTICES.txt`.
- Launcher (`launcher/`, WPF, see `docs/launcher.md`): the desktop app that starts the game through Steam with Vesper
  and VBind's Kontrol adapter on the `-plugins:` launch argument (no game file edits). `SE2Launcher.Core` holds
  discovery, plugin checks and launch planning; the app is a thin view. `.\vesper.cmd launcher [--build-only]`
  publishes it to `launcher/dist` and opens it. Check the look without opening a window: `SE2Launcher.exe --render
  out.png [--sample]`.
- Files and formats stay compatible with earlier versions: `~/.se2-vesper/companion.json` (snake_case keys and
  defaults), `companion.pid`, `companion.log.jsonl`, `inbox.jsonl`, `jobs/`, the credential store entries (service
  `se2-vesper`, users `chat-api:<host>` and legacy `deepseek`), the pipe protocol, `%LOCALAPPDATA%/se2-vesper/cache`
  and `models/`.
- Game facts in this code come from the game's own assemblies (decompile with ilspycmd when in doubt) and are checked
  in game. Keep that standard: when behavior is uncertain, read the game code, and confirm changes by pasting an
  edited blueprint in game (or by saving a world after pasting and decoding `savegame.vrb` with `vesper vrb dump`).
- Never write a `.vrb` the codec cannot read back; `Blueprint.Save` re-decodes before writing.
- Docs: `docs/blueprint-format.md` (file formats, blueprint and world save structure), `docs/vesper-link.md` (the
  plugin), `docs/companion.md` (Vesper herself), `docs/launcher.md`. Researched future features: `docs/future/` (3D
  ship viewer from the game's own models).
- Never test edits on the user's own worlds: use `SE2_DATA_DIR` pointing at a copy, or a fresh test world in game.
  Her data folder and the plugin's runtime folder have overrides too (`SE2_VESPER_HOME`, `SE2_VESPER_LINK`).
- Never launch the game or install/enable the plugin without asking: the user plays on this PC.

## Extending beyond blueprints

World saves use the same EntityBundle format (`savegame.vrb`) and every edit command already works on
`<world>/<ship>` targets. New features (LCD text, block settings, inventory, projector setup...) should reuse
`Vrb/`, `Model/Blueprint.cs` and `Model/World.cs` patterns, add a spec section or a CLI command, tests with
fixtures, and a skill update.
