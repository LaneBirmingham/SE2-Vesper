# SE2 Vesper

A ship AI companion for Space Engineers 2, as a game plugin. Hold a key and talk: Vesper answers out loud and on a
HUD panel, flies drone missions (ore surveys, fly to, return and dock), shows the space around your ship on holo
tables with the drone plans on them, and hands bigger jobs (ship setup, digging through your world) to a coding agent
in the background.

## An experiment, not a product

SE2 Vesper is an experiment: a prototype built to try out the idea. There is no plan at this time to extend it or
build it out into a full experience, and a game update may break parts of it without a fix following. If you like
the idea, fork the source and build it into something more; the MIT licence allows that. No support is promised.
Showcase: https://www.youtube.com/watch?v=LTIh8v4fw04

## Before you run it

This is a prototype plugin, not part of the game. A plugin is code that runs inside Space Engineers 2 with the same
access to your PC as any program you start, and nobody signs or checks it. Only run it if you trust the person who
gave you this zip, and back up any save you care about first. What you say to her goes (as text) to the chat model
you pick: Claude (through Claude Code) or the OpenAI-compatible API you give her. Speech to text and her voice run on
your PC.

## Start

1. Unzip into a new folder you own (Desktop, Documents; not Program Files).
2. Double-click `launch.cmd`. It checks the game version and starts Space Engineers 2 from Steam with the plugin.
   If it can't find Steam, run `.\find-game.ps1 -SteamDir "<folder containing steam.exe>"` once in PowerShell.
3. The first time, her settings page opens in your browser once the game reaches the main menu. Pick how she talks:
   - **Claude Code** with your Anthropic API key (from console.anthropic.com, pasted on the settings page; it goes
     to the Windows Credential Manager). Needs [Claude Code](https://claude.com/claude-code) installed. Claude Code
     also runs her background jobs. Anthropic's terms ask apps like this one to use an API key rather than a Claude
     subscription.
   - **An OpenAI-compatible API**: its URL, model and key, e.g. DeepSeek (`https://api.deepseek.com`,
     `deepseek-flash`, a few cents a day), OpenAI, OpenRouter, or a local server such as Ollama (no key). The key
     goes to the Windows Credential Manager.
4. Load a world (single player), hold **F3** and say hello.

Her voice and speech-to-text models download in the background the first time (about 800 MB, progress on the HUD and
the settings page); until then she answers in text. A ship with an ore detector, a connector and a remote control
can fly missions ("survey the nearest asteroid"); build the Vesper Holo Table (build menu, search "vesper") or ask
her to make a Table a holo table.

Prefer starting from Steam? Add this to the game's Launch Options:
`-plugins:"C:\full\path\to\SE2Vesper.Loader.dll"`

## Her settings page

While the game runs, her page has the conversation, a box to type to her, volume, speed, mute, how she talks, voice,
microphone and keys, and the model downloads. Open it with `/settings` on her chat line, `Vesper.url` in
`%APPDATA%\SpaceEngineers2\Vesper\`, or `vesper.exe companion window` from this folder. It only answers on this PC;
its address changes every game.

## Keys

Hers (change them on the settings page):

- F3 (hold) - talk to her
- F10 - pin the HUD open
- Home - the whole conversation over the screen
- End - stop her talking (the text still comes)
- PageUp - type to her (Enter sends, Esc cancels); `/settings` opens her page, `/off` and `/on` switch all of
  Vesper off and on live

The holo table's control panel (ids for rebinding in brackets):

- Insert - press the button you aim at (holo-press)
- PageUp / PageDown - zoom (holo-zoom-in, holo-zoom-out)

To rebind those, create `keybinds.json` next to `SE2Vesper.dll`, e.g. `{"holo-press": "Keyboard::F6"}`.

## Background jobs

Real work (planning missions, setting up a ship's groups and hotbars, reading a world save) runs as a job: Claude
Code started in this folder's `workspace\` with `vesper.exe`, the command line next to the plugin. Jobs show on the
HUD until they report back. `vesper.exe -h` lists its commands if you want to use it yourself.

## Known limits

- Prototype: single player only. Windows only.
- Built against Space Engineers 2 __GAMEVERSION__ (Steam). A game update can turn parts of it off (the log says
  which); a loader in front of the plugin keeps a broken update from stopping the game's start.
- Speech to text uses 4 CPU threads for a moment each time you talk.

## Logs and files

- Plugin and Vesper: `%APPDATA%\SpaceEngineers2\Vesper\` (`Vesper_<time>_<pid>.log`; `loader.log` if it did not load)
- Her settings, conversation and jobs: `%USERPROFILE%\.se2-vesper\`; models: `%LOCALAPPDATA%\se2-vesper\`
- Game: `%APPDATA%\SpaceEngineers2\Temp\Logs\` (search for "Plugin NOT loaded" if nothing happens)
- `vesper.exe link status` checks the whole chain; `vesper.exe perf` shows whether Vesper costs the game frames.

To remove Vesper: delete this folder, `%USERPROFILE%\.se2-vesper` and `%LOCALAPPDATA%\se2-vesper`.

## Licences

SE2 Vesper is MIT licensed (`LICENSE.txt`). The libraries it ships (Harmony, Keen's PrototypeEngineers core, NAudio,
sherpa-onnx, ONNX Runtime) and the models it downloads (Parakeet TDT 0.6B v3 by NVIDIA, CC BY 4.0; Kokoro-82M,
Apache 2.0) are listed with their licences in `THIRD-PARTY-NOTICES.txt`. Not made by or affiliated with Anthropic or
Keen Software House; Claude and Claude Code are trademarks of Anthropic, Space Engineers 2 of Keen Software House.

## Version

SE2 Vesper __VERSION__. __SOURCE__
