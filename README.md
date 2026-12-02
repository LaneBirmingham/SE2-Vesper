# SE2 Vesper

Your ship AI for **Space Engineers 2**. Hold a key and talk to her in game: she answers out loud and on a HUD panel,
flies drone missions (ore surveys, fly to, return and dock), shows the space around your ship on holo tables with
the drone plans on them, and hands bigger jobs to a coding agent in the background. A Space Engineers 2 prototype
plugin, laid out like Keen's [PrototypeEngineers](https://github.com/KeenSoftwareHouse/Se2PrototypeHubandSkill)
prototypes (#SE2Prototypes).

![Vesper on the HUD in game: she has taken a request and a background job is planning the flight](docs/images/in-game.jpg)

**[Watch the showcase on YouTube](https://www.youtube.com/watch?v=LTIh8v4fw04)** (50 s): ask her for a mission, she
plans every flight on the holo table and checks it, say go and the ships fly themselves, then call one to your side and
climb aboard.

## An experiment, not a product

SE2 Vesper is an experiment: a prototype built to try out the idea of a ship AI you talk to in Space Engineers 2.
There is no plan at this time to extend it or build it out into a full experience, and a game update may break parts
of it without a fix following. If you like the idea, fork it and build it into something more: the MIT licence
allows that, no need to ask. Issues and pull requests are welcome, but no support is promised and they may not get a
reply or a review ([CONTRIBUTING.md](CONTRIBUTING.md)).

## Try it

Download the latest `SE2Vesper_v<version>.zip` from [Releases](https://github.com/LaneBirmingham/SE2-Vesper/releases),
unzip it into a new folder you own and double-click `launch.cmd`. It starts the game from Steam with the plugin;
Vesper runs inside it, nothing else to install (from 0.3.0; the 0.2.x zips set up a separate Python companion on
first run, as their README says). The first time, her settings page opens in your browser so you can pick how she
talks:

- **Claude Code** with your Anthropic API key (from [console.anthropic.com](https://console.anthropic.com), pasted on
  her settings page). [Claude Code](https://claude.com/claude-code) also runs her background jobs (planning missions,
  ship setup), so it is the one thing to have installed. Anthropic's terms ask apps like this one to use an API key
  rather than a Claude subscription.
- **Any OpenAI-compatible API**: DeepSeek, OpenAI, OpenRouter, or a local server such as Ollama or LM Studio.

Her voice and speech-to-text models (local, about 800 MB) download in the background on first use; until then she
answers in text. Requirements: Windows, Space Engineers 2 from Steam, single player. The zip's README covers keys,
the settings page, logs and removal.

**Before you run it:** a plugin is code that runs inside the game with the same access to your PC as any program,
and nobody signs or checks it. Only run builds from people you trust, and back up saves you care about.

## In game

Hold **F3** and talk, or press **PageUp** and type: she answers out loud and on the HUD panel, with the jobs she
started under it. **Home** shows the whole conversation, **F10** pins the panel, **End** skips the rest of what she
is saying. Her keys work only while the game is in front, and while you type the game's keys are hers.

<img src="docs/images/chat-line.png" alt="Typing to her: PageUp opens a line on the HUD" width="480">

![The whole conversation over the screen (Home), job reports included](docs/images/full-text.jpg)

## Her settings page

While the game runs she serves a page on 127.0.0.1: the conversation and a box to type to her, volume, speed, mute,
how she talks (Claude Code or an endpoint, with a test button; keys go to the Windows Credential Manager), voice,
microphone, keys, model downloads and where her jobs run. Open it with `/settings` on her chat line (PageUp),
`Vesper.url` in `%APPDATA%\SpaceEngineers2\Vesper\`, or `vesper companion window`. Details in `docs/companion.md`.

<img src="docs/images/settings-page.png" alt="Her settings page: the conversation, status, voice and HUD, how she talks" width="720">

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

### Live ship AI (Vesper Link)

The plugin connects Vesper to the running game: where your ships and the asteroids are, ship status, what the ore
detectors see, and autonomous drone missions flown by the plugin itself:

> "Send the scout to survey the nearest asteroid and mark what it finds."

Vesper plans the mission (`vesper mission survey Scout`), shows you the plan (waypoints, distance, time), and the
plugin flies it: undock, sweep the asteroid at detector range, mark every ore find as a GPS point, come back and
dock. It pauses when you take the controls and turns home on low power. Details in `docs/vesper-link.md`.

## The vesper command

The release zip ships `vesper.exe` next to the plugin; in a checkout `.\vesper.cmd` builds and runs it. It needs only
the .NET 9 runtime, which the game already needs.

```sh
vesper blueprints                          # lists your blueprints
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
vesper install-skill                       # the agent skill for Claude Code in any folder (--agent codex, --dir)
```

`vesper -h`, `vesper <command> -h` and `vesper spec-help` document everything. Add `--json` for machine output.
Inside this repository the skill is already available to Claude Code (`.claude/skills/`) and to agents that read
`AGENTS.md` / `.agents/skills/`.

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

## From source

Requirements: Windows, Space Engineers 2 from Steam, the [.NET SDK](https://dotnet.microsoft.com/download) 9 or newer.

```sh
git clone https://github.com/LaneBirmingham/SE2-Vesper && cd SE2-Vesper
.\vesper.cmd blueprints                          # builds vesper.exe the first time, then lists your blueprints
SE2Vesper\run-game.ps1                           # build the plugin (Vesper inside), deploy to SE2Vesper\bin\Deploy, launch
.\vesper.cmd link install                        # or: build, deploy and enable it for every game start (game closed)
.\vesper.cmd link status                         # the whole chain: plugin, game, link
```

```
src/Vesper.Core/       blueprint and world files: VR3B codec, model, specs, catalog, the link's pipe client
src/Vesper.Cli/        vesper.exe
src/Vesper.Companion/  Vesper herself: chat backends, jobs, keys, HUD state, the settings page
src/Vesper.Voice/      microphone, speech to text and her voice (sherpa-onnx, NAudio), model downloads
SE2Vesper/             the game plugin, a PrototypeEngineers-style project; Hosting/ runs her inside it
skill/se2-vesper/      the agent skill
package/, package.ps1  the release zip
launcher/              SE2 Launcher (WPF), a dev launcher for Vesper and VBind's controllers
```

```sh
dotnet test Vesper.slnx                          # codec, model, CLI, companion, voice
dotnet test SE2Vesper/tests/SE2Vesper.Tests      # plugin: flight, planners, missions (simulated), holo, HUD
dotnet test launcher/SE2Launcher.slnx            # the launcher
.\vesper.cmd link check --built                  # offline load check against the installed game
.\package.ps1 -Test                              # dist/SE2Vesper_v<version>.zip, unzipped and checked
.\vesper.cmd catalog --rebuild                   # after a game update
```

The plugin builds against your Steam install of the game, found automatically (`SE2Vesper/Game2Dir.local.props`
remembers it). After a game update, Keen's `compat-check.ps1 -Root <this repo>` (from the PrototypeEngineers skill)
reports which of Vesper's features still work, without starting the game. `vesper companion run` hosts Vesper in a
terminal instead of the game, for development (`docs/companion.md`).

`.\vesper.cmd launcher` opens the SE2 Launcher, a small dev app that starts the game with Vesper and, if you have it,
VBind's controller adapter on the `-plugins:` argument (`docs/launcher.md`). Optional: the release zip's `launch.cmd`
and `run-game.ps1` do the same for Vesper alone.

<img src="docs/images/launcher.png" alt="The SE2 Launcher (sample states)" width="480">

See `AGENTS.md` for the code map and `docs/blueprint-format.md` for the reverse-engineered file formats.
`tools/GameMetadataExtractor` regenerates the toolbar action metadata from the game assemblies.

## Licence

MIT (`LICENSE`). `SE2Vesper/SE2Core/` is Keen Software House's PrototypeEngineers core, vendored unchanged, MIT
(`SE2Vesper/tools/SE2Core-LICENSE.txt`); Harmony is MIT (`SE2Vesper/tools/0Harmony-LICENSE.txt`). NAudio,
sherpa-onnx, ONNX Runtime and the speech models she downloads are listed with their licences in
`package/THIRD-PARTY-NOTICES.txt` (shipped in the zip). Space Engineers 2 is a trademark of Keen Software House;
this is a fan-made prototype, not an official one. Not made by or affiliated with Anthropic; Claude and Claude Code
are trademarks of Anthropic.
