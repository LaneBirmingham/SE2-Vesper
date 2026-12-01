# SE2 Vesper

Vesper, a ship AI companion for **Space Engineers 2**: the user talks to their coding agent, the agent drives the
`vesper` CLI to read and edit game files and, through the Vesper Link game plugin, the running game. Scopes so far:
ship setup in blueprints and world saves (block groups, cockpit/button panel hotbars, action bindings, names), and a
live ship AI: reading the running world and flying autonomous drone missions (ore surveys, goto, return and dock).

## Talking to the user about their ships

Load the skill at `.agents/skills/se2-vesper/SKILL.md` (Claude Code: `.claude/skills/se2-vesper/`) whenever the
user mentions SE2 ships, blueprints, groups, hotbars or toolbars. It holds the persona, workflow, game rules and
command reference. Run the CLI from this repo with `uv run vesper <command>`.

## Working on the code

- Python 3.13, managed with uv: `uv sync`, `uv run pytest`, `uv run vesper --help`.
- Layout (`src/se2_vesper/`):
  - `vrb/` VR3B archive + reflected type model codec. Must stay byte-exact: `tests/test_vrb.py`.
  - `game/catalog.py` block catalog built from game data (cached in `%LOCALAPPDATA%/se2-vesper/cache`).
  - `game/actions.py` + `data/game_metadata.json` toolbar actions per block (regenerate with
    `tools/GameMetadataExtractor`: `dotnet run -c Release -- <SE2 install> ../../src/se2_vesper/data/game_metadata.json`).
  - `schemas.py` + `data/schema_library.typetable` type layouts imported into blueprints that lack them.
  - `blueprint.py` model (grids, blocks, groups, toolbars, selectors, validation, save with backup). A `scope`
    restricts the view to one ship's grids inside a bigger bundle.
  - `world.py` world saves: save versions (which one the game loads next), ship discovery, `WorldShip` (writes only
    when the game does not have the world loaded, the file is unchanged since read, after a backup), and
    `open_target` (`<blueprint>` or `<world>/<ship>`).
  - `game/running.py` running game detection from the game's per-process log (main menu vs loaded world).
  - `spec.py` declarative edits and the suggester. Every CLI edit command builds a spec and calls `apply_spec`,
    so new edit features belong there first.
  - `link/` Vesper Link client side: `client.py` (named pipe JSON), `plugin.py` (build, deploy to
    `SE2Vesper/bin/Deploy`, enable via DEV_PLUGINS, the runtime folder), `commands.py` (`vesper link|live|mission`).
  - `companion/` Vesper the voice companion (`vesper companion`, see `docs/companion.md`): push-to-talk, speech to
    text, the chat persona (Claude Code with the player's login, or any OpenAI-compatible endpoint), background jobs (headless coding agent), the in-game HUD state (`hud.set`).
    Optional deps: `uv sync --extra companion`.
  - `cli.py` the `vesper` command. `skill/` the agent skill (source of truth).
- Plugin (`SE2Vesper/`, C# .NET 9, see `docs/vesper-link.md`), laid out like the PrototypeEngineers prototypes (Keen's
  skill, `%USERPROFILE%\prototype-engineers-skill`): `SE2Vesper.csproj` with `VesperPlugin.cs` (entry, a 1 s pump
  that installs the features once the engine is up), `Game/` (the only code touching the game: features and their
  hooks in `Game/Hooks.cs`, the binding, holo renderer, HUD screen), plain-logic folders (`Flight/ Holo/ Hud/ Link/
  Math/ Missions/ Planning/ Ships/`, no game types: the build's boundary check and the tests enforce it), `Hosting/`
  (Vesper herself in the plugin: `src/Vesper.Companion` started once the link is up, her settings page, the
  in-process link; see docs/companion.md "Inside the game"), `SE2Core/`
  (vendored from the skill, never edit; `scripts/update-core.ps1` refreshes it), `PluginKeys.cs` (keybinds.json),
  `Loader/` (`SE2Vesper.Loader.dll`, what the game loads: it loads SE2Vesper.dll in a try/catch so a game update can
  never stop the game's start). Dev loop: `SE2Vesper/run-game.ps1` (build, deploy to `SE2Vesper/bin/Deploy`, launch) or
  `uv run vesper link install`; offline load check: `uv run vesper link check --built`; after a game update the
  skill's `compat-check.ps1 -Project SE2Vesper`. Tests: `dotnet test SE2Vesper/tests/SE2Vesper.Tests` (they compile the
  logic folders and fly missions against `Sim/`, a ship model taken from the game's thrust and gyro code). Mission
  features belong in the logic folders first, with a simulator test; `Game/` stays thin. Runtime files (logs
  `Vesper_*.log`, `status.json`, switches) go to `%APPDATA%\SpaceEngineers2\Vesper`.
- Release: `package.ps1 [-Test]` builds `dist/SE2Vesper_v<version>.zip` (one version for plugin and companion, from
  `pyproject.toml`): the prototype package format (DLLs, `launch.cmd`, `find-game.ps1`, README, `built-for.txt`) plus
  `companion/` (this Python project, AGENTS.md and the skill for background jobs) and `setup.ps1` (uv, Python,
  packages, how she talks, models). The zip's own files live in `package/`.
- Launcher (`launcher/`, WPF .NET 9, see `docs/launcher.md`): the desktop app that starts the game through Steam with
  Vesper Link and VBind's Kontrol adapter on the `-plugins:` launch argument (no game file edits). `SE2Launcher.Core`
  holds discovery, plugin checks and launch planning (tested in `tests/SE2Launcher.Tests`: `dotnet test
  launcher/SE2Launcher.slnx`); the app is a thin view. `uv run vesper launcher [--build-only]` publishes it to
  `launcher/dist` and opens it. Check the look without opening a window: `SE2Launcher.exe --render out.png [--sample]`.
- After editing `src/se2_vesper/skill/`, run `uv run vesper install-skill --project` to refresh the copies in
  `.claude/skills/` and `.agents/skills/` (a test checks they match).
- Game facts in this code come from the game's own assemblies (decompile with ilspycmd when in doubt) and are checked
  in game. Keep that standard: when behavior is uncertain, read the game code, and confirm changes by pasting an
  edited blueprint in game (or by saving a world after pasting and decoding `savegame.vrb` with `vesper vrb dump`).
- Never write a `.vrb` the codec cannot read back; `Blueprint.save` re-decodes before writing.
- Docs: `docs/blueprint-format.md` (file formats, blueprint and world save structure). Researched future features:
  `docs/future/` (3D ship viewer from the game's own models).
- Never test edits on the user's own worlds: use `SE2_DATA_DIR` pointing at a copy, or a fresh test world in game.
- Never launch the game or install/enable the plugin without asking: the user plays on this PC.

## Extending beyond blueprints

World saves use the same EntityBundle format (`savegame.vrb`) and every edit command already works on
`<world>/<ship>` targets. New features (LCD text, block settings, inventory, projector setup...) should reuse `vrb/`,
`blueprint.py` and `world.py` patterns, add a spec section or a CLI command, tests with fixtures, and a skill update.
