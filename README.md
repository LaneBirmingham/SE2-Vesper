# SE2 Vesper

Your ship AI for **Space Engineers 2**. Hold a key and talk to her in game: she answers out loud and on a HUD panel,
flies drone missions (ore surveys, fly to, return and dock), shows the space around your ship on holo tables with
the drone plans on them, and hands bigger jobs to a coding agent in the background. A Space Engineers 2 prototype
plugin, laid out like Keen's [PrototypeEngineers](https://github.com/KeenSoftwareHouse/Se2PrototypeHubandSkill)
prototypes (#SE2Prototypes).

**[Watch the 45 s showcase](https://github.com/LaneBirmingham/SE2-Vesper/releases/download/v0.2.1/SE2Vesper_showcase_1080p.mp4)**
(1080p): ask her what's out there, have her plan a run to the nearest asteroid, say go, and watch it fly.

## Try it

Download `SE2Vesper_v<version>.zip` from [Releases](https://github.com/LaneBirmingham/SE2-Vesper/releases), unzip
it anywhere you own and double-click `launch.cmd`. The first run sets Vesper up (Python, her packages and voice
models) and asks how she should talk:

- **Claude Code**: your Claude login, no extra key. [Claude Code](https://claude.com/claude-code) also runs her
  background jobs (planning missions, ship setup), so it is the one thing to have installed and signed in.
- **Any OpenAI-compatible API**: DeepSeek, OpenAI, OpenRouter, or a local server such as Ollama or LM Studio.

Then it starts her and the game with the plugin. The zip's README covers keys, logs and removal. Requirements:
Windows, Space Engineers 2 from Steam.

**Before you run it:** a plugin is code that runs inside the game with the same access to your PC as any program,
and nobody signs or checks it. Only run builds from people you trust, and back up saves you care about.

## Ship setup from your coding agent

Build a ship, save it as a blueprint, then tell your coding agent (Claude Code, Codex, ...) how you want it set up:

> "Set up the Bullfrog for salvage: group the thrusters by direction, put the grinders on 1, lights on 2,
> connector connect/disconnect on 3 and 4, and battery charge/auto on 5 and 6."

Vesper groups the blocks, binds the cockpit hotbar and renames things directly in the blueprint file. Paste the ship
in game and everything is wired.

## What it can do

- Inspect blueprints: grids, blocks by family/type/direction, groups, every controller's hotbar, problems.
- Groups and subgroups (`Thrusters/Up`, `Thrusters/Forward`, ...), following the game's rules.
- Hotbar tiles on cockpits, seats and button panels: toggles, buttons (Connect, Lock, Open...), set-value tiles
  (battery mode, thrust override...) and tool tiles (fire all drills/grinders/welders/weapons).
- Rename blocks with patterns (`Thruster {thrust} {n}`), rename the ship.
- Suggest a complete setup for a ship, then apply it from a reviewable JSON spec.
- Automatic backups and one-command restore; dry runs; write to a copy instead of the original.

Verified in game (SE2 4.0): edited blueprints paste cleanly, all generated tiles resolve as valid, groups and
subgroups appear in the control panel, tooltips show the bound actions.

### Live ship AI (Vesper Link, preview)

A game plugin connects Vesper to the running game: where your ships and the asteroids are, ship status, what the
ore detectors see, and autonomous drone missions flown by the plugin itself:

> "Send the scout to survey the nearest asteroid and mark what it finds."

Vesper plans the mission (`vesper mission survey Scout`), shows you the plan (waypoints, distance, time), and the
plugin flies it: undock, sweep the asteroid at detector range, mark every ore find as a GPS point, come back and
dock. It pauses when you take the controls and turns home on low power. From a checkout: `SE2Vesper/run-game.ps1`
(or `vesper link install`, game closed; needs the .NET 9 SDK), then `vesper link status`. Details in
`docs/vesper-link.md`.

### Vesper in game (voice companion, preview)

`vesper companion run` (or the "Vesper" Start menu shortcut) puts Vesper in the game: hold **F3**, talk, let go.
She answers out loud and on a HUD panel, and hands real work (planning and flying missions, ship setup, digging
through the world) to labelled background jobs run by a coding agent, shown on the HUD until they report back.
Speech to text runs on your PC; she talks through Claude Code with your Claude login (no extra key) or any
OpenAI-compatible endpoint (DeepSeek, OpenAI, a local server: `vesper companion setup --mode api --key`). Needs
`uv sync --extra companion`. Details in `docs/companion.md`.

## Install

Requirements: Windows with Space Engineers 2 installed (Steam), [uv](https://docs.astral.sh/uv/).

```sh
git clone <this repo> SE2-Vesper && cd SE2-Vesper
uv sync
uv run vesper blueprints            # lists your blueprints
uv tool install --editable .         # optional: `vesper` on PATH everywhere
uv run vesper install-skill         # optional: the agent skill for Claude Code in any folder
uv run vesper install-skill --agent codex   # or for Codex (~/.codex/skills), --dir <folder> for others
```

Inside this repository the skill is already available to Claude Code (`.claude/skills/`) and to agents that read
`AGENTS.md` / `.agents/skills/`.

## Using the CLI directly

```sh
vesper info bullfrog                       # overview
vesper blocks bullfrog "thrust=up"         # selectors: family=, type=, name=, thrust=, facing=, group=, has=, grid=
vesper actions bullfrog "type=connector"   # what can be bound
vesper suggest bullfrog -o plan.json       # proposed groups + hotbar (only empty slots, ungrouped blocks)
vesper apply bullfrog plan.json --dry-run
vesper apply bullfrog plan.json            # in place, with a backup
vesper apply bullfrog plan.json --out "Bullfrog Mk2"   # or as a new blueprint
vesper group set bullfrog "Thrusters/Up" "family=Thrusters thrust=up"
vesper toolbar set bullfrog 1.2 --group Lights --action Powerable.Enabled
vesper toolbar set bullfrog 1.5 --group Batteries --action ResourceContainer.Mode --value Charge
vesper toolbar show bullfrog
vesper restore bullfrog                    # undo the last change
```

`vesper -h`, `vesper <command> -h` and `vesper spec-help` document everything. Add `--json` for machine output.

After editing, open the blueprint list in game (Shift+G), refresh, and paste. Ships already built in a world are not
changed by editing their blueprint; edit them in the world save instead.

### Ships already in a world

```sh
vesper worlds                              # world saves and which version the game loads next
vesper ships "Verdure"                     # your ships there, with their targets
vesper info "Verdure/ForkLift"             # every command takes <world>/<ship> in place of a blueprint
vesper apply "Verdure/ForkLift" plan.json  # refused while the game has that world loaded
vesper game                                # what the running game is doing
```

Exit the world to the main menu (or close the game) before editing; the game would overwrite the edit on its next
save. vesper reads the game's log to check, edits the save version the game will load next (main save or the
autosave Continue picks), and backs it up to `VesperBackups/Worlds`. Load the world to see the changes.

## Development

```
SE2Vesper/        the game plugin, a PrototypeEngineers-style project: SE2Vesper.csproj, VesperPlugin.cs, Game/
                  (the only code touching the game; features in Game/Hooks.cs), plain-logic folders, SE2Core/
                  (Keen's shared core, vendored), Loader/ (guards the game's start), run-game.ps1, deploy.cmd
src/se2_vesper/   the vesper CLI and Vesper's companion app (Python)
package/          the release zip's own files (launch.cmd, setup.ps1, README); package.ps1 builds the zip
launcher/         SE2 Launcher (WPF), a dev launcher for Vesper and VBind's controllers
```

```sh
uv run pytest                                   # codec round trips, model, specs, CLI, companion
dotnet test SE2Vesper/tests/SE2Vesper.Tests      # plugin: flight, planners, missions (simulated), holo, HUD
SE2Vesper/run-game.ps1                           # build, deploy to SE2Vesper/bin/Deploy, launch the game with it
uv run vesper link check --built                 # offline load check against the installed game
./package.ps1 -Test                             # dist/SE2Vesper_v<version>.zip
vesper catalog --rebuild                         # after a game update
```

The plugin builds against your Steam install of the game, found automatically (`SE2Vesper/Game2Dir.local.props`
remembers it). After a game update, Keen's `compat-check.ps1 -Root <this repo>` (from the PrototypeEngineers skill)
reports which of Vesper's features still work, without starting the game.

See `AGENTS.md` for the code map and `docs/blueprint-format.md` for the reverse-engineered file formats.
`tools/GameMetadataExtractor` (.NET) regenerates the toolbar action metadata from the game assemblies.

## Licence

MIT (`LICENSE`). `SE2Vesper/SE2Core/` is Keen Software House's PrototypeEngineers core, vendored unchanged, MIT
(`SE2Vesper/tools/SE2Core-LICENSE.txt`); Harmony is MIT (`SE2Vesper/tools/0Harmony-LICENSE.txt`). Space Engineers 2
is a trademark of Keen Software House; this is a fan-made prototype, not an official one.
