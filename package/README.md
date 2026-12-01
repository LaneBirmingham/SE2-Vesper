# SE2 Vesper

A ship AI companion for Space Engineers 2. Hold a key and talk: Vesper answers out loud and on a HUD panel, flies
drone missions (ore surveys, fly to, return and dock), shows the space around your ship on holo tables with the drone
plans on them, and hands bigger jobs (ship setup, digging through your world) to a coding agent in the background.

## Before you run it

This is a prototype plugin, not part of the game. A plugin is code that runs inside Space Engineers 2 with the same
access to your PC as any program you start, and it is not signed or checked by anyone. Only run it if you trust the
person who gave you this zip, and back up any save you care about first. Vesper also runs a companion app on your PC
(Python), and sends what you say to her (as text) to the chat model you pick at setup: Claude (through Claude Code)
or the OpenAI-compatible API you give it.

## Try it

1. Unzip anywhere you own (Desktop, Documents; not Program Files).
2. Double-click `launch.cmd`. The first time it sets Vesper up, which takes a few minutes and about 1 GB of
   downloads: Python and her packages (into this folder), her voice and speech-to-text models. It asks how she
   should talk:
   - **Claude Code** (Enter): your Claude login, no extra key. Needs [Claude Code](https://claude.com/claude-code)
     installed and signed in (run `claude` once).
   - **An OpenAI-compatible API**: its URL, model and key, e.g. DeepSeek (`https://api.deepseek.com`,
     `deepseek-flash`, [key](https://platform.deepseek.com/api_keys), a few cents a day), OpenAI, OpenRouter, or a
     local server such as Ollama (no key).

   Then it starts her (a minimized window) and Space Engineers 2 with the plugin. Change it later with
   `vesper.cmd companion setup --mode claude` or `--mode api --api-base <url> --api-model <name> --key`.
   If it can't find Steam, run `.\find-game.ps1 -SteamDir "<folder containing steam.exe>"` once in PowerShell.
3. Load a world, hold **F3** and say hello. A ship with an ore detector, a connector and a remote control can fly
   missions ("survey the nearest asteroid"); a Table block becomes a holo table when you ask her for one, or build
   the Vesper Holo Table from the build menu.

Prefer starting from Steam? Run `launch.cmd -NoGame` for the companion and add this to the game's Launch Options:
`-plugins:"C:\full\path\to\SE2Vesper.Loader.dll"`

## What it does

- **Talk to her**: hold F3, speak, let go. Speech to text runs on your PC; she starts answering in about a second,
  out loud (a local voice) and on her HUD panel. Or type: ScrollLock opens a line on the HUD.
- **Drone missions**: she plans them, shows you the plan (waypoints, distance, time) and the plugin flies them:
  undock, sweep an asteroid at detector range, mark every ore find as a GPS point, come back and dock. A mission
  pauses when you take the controls and turns home on low power.
- **Holo tables**: a stylized hologram of the space around the table (ships, asteroids, ore finds, mission plans),
  with a control panel you aim at.
- **Background jobs** (need [Claude Code](https://claude.com/claude-code) installed and signed in): plan and fly
  missions, set up a ship's groups and hotbars, read through a world save. Shown on the HUD until they report.
- **The Vesper window** (Start menu, "Vesper Window"): the conversation, a box to type to her, volume, speaking speed.

## Keys

Hers (the companion; change with `vesper.cmd companion setup --ptt F8` and so on):

- F3 (hold) - talk to her
- F10 - pin the HUD open
- Home - the whole conversation over the screen
- End - stop her talking (the text still comes)
- ScrollLock - type to her (Enter sends, Esc cancels); `/off` and `/on` switch all of Vesper off and on live

The holo table's control panel (the plugin; ids for rebinding in brackets):

- Insert - press the button you aim at (holo-press)
- PageUp / PageDown - zoom (holo-zoom-in, holo-zoom-out)

To rebind those, create `keybinds.json` next to `SE2Vesper.dll`, e.g. `{"holo-press": "Keyboard::F6"}`.

## Known limits

- Prototype: single player only.
- Built against Space Engineers 2 __GAMEVERSION__ (Steam). A game update can turn parts of it off (the log says
  which); a loader in front of the plugin keeps a broken update from stopping the game's start.
- Windows only. Speech to text uses 4 CPU threads for a moment each time you talk.

## Logs and files

- Plugin: `%APPDATA%\SpaceEngineers2\Vesper\` (`Vesper_<time>_<pid>.log`; `loader.log` if it did not load)
- Companion: `%USERPROFILE%\.se2-vesper\` (settings `companion.json`, conversation `companion.log.jsonl`, jobs)
- Game: `%APPDATA%\SpaceEngineers2\Temp\Logs\` (search for "Plugin NOT loaded" if nothing happens)
- `vesper.cmd link status` checks the whole chain; `vesper.cmd perf` shows whether Vesper costs the game frames.

To remove Vesper: delete this folder, `%USERPROFILE%\.se2-vesper`, `%LOCALAPPDATA%\se2-vesper` and the Start menu
entry "Vesper Window".

## Third-party

SE2 Vesper is MIT licensed (`LICENSE.txt`). It uses [Harmony](https://github.com/pardeike/Harmony)
(`0Harmony.dll`, MIT - `0Harmony-LICENSE.txt`) and Keen Software House's PrototypeEngineers core
([Se2PrototypeHubandSkill](https://github.com/KeenSoftwareHouse/Se2PrototypeHubandSkill), compiled into
`SE2Vesper.dll`, MIT - `SE2Core-LICENSE.txt`).
The companion installs its Python packages from PyPI (`companion\uv.lock` lists them) with
[uv](https://github.com/astral-sh/uv), and downloads the [Kokoro](https://github.com/thewh1teagle/kokoro-onnx) voice
and the [Parakeet](https://huggingface.co/nvidia/parakeet-tdt-0.6b-v3) speech-to-text model.

## Version

SE2 Vesper __VERSION__. __SOURCE__
