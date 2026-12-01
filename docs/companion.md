# Vesper, the companion

The in-game face of SE2 Vesper: hold a key, talk, and Vesper answers out loud and on a HUD panel in the game.
She is the interface, not the worker. Anything that takes real work goes to a background job (a coding agent with
the `vesper` CLI), shown on the HUD by its label until it reports back, and she tells you how it went.

```
F3 held ─► mic (16 kHz, 0.3 s pre-roll) ─► Parakeet TDT 0.6B (int8 ONNX, 4 CPU threads, ~0.1 s)
                                               │
                                               ▼
   chat model, streamed, with tools ◄── live snapshot (world, missions, holo, jobs)
     Claude Code (haiku, your Claude login)  or  any OpenAI-compatible endpoint (DeepSeek, OpenAI, local...)
             │ quick tools: look, stop_ship, go, resume_mission, cancel_job
             │ start_job(label, task) ─► claude -p (headless, vesper CLI only) ─► report ─► back to her
             ▼
   Kokoro voice (local, first clause early, next sentence made while one plays)  +  hud.set ─► HUD in game
```

## Using it

From the release zip, `launch.cmd` does all of this (`setup.ps1` the first time) and starts her minimized next to the
game; `vesper.cmd companion ...` runs the commands below there. From a checkout:

```
uv sync --extra companion
uv run vesper companion setup --mode claude   # talk through Claude Code (no key), or:
uv run vesper companion setup --mode api --api-base https://api.deepseek.com --api-model deepseek-flash --key
uv run vesper companion setup --models   # optional: download the voice and speech-to-text models now
uv run vesper companion run              # or the "Vesper" Start menu shortcut; the launcher starts it too
```

- Hold **F3** to talk, let go to send (F3 and F10 are not bound by the game's controls). Talking interrupts her.
- **F10** pins the HUD open; otherwise it shrinks to the small indicator 12 s after the last activity, and stays
  visible while jobs run. The game hides it in menus and with the HUD toggle.
- **Home** puts the whole conversation over the screen (newest at the bottom, job reports included; press again to
  close). **End** stops her voice for the rest of the reply; the text still comes in. The game binds every F key
  but F3 and F10, and none of Insert, Home, End, PageUp, PageDown or ScrollLock, so those are the safe picks
  (`vesper companion setup --read ... --skip ...`).
- **ScrollLock** opens a line on the HUD to type to her (the game does not bind it): type, **Enter** sends, **Esc**
  (or ScrollLock again) cancels, Ctrl+V pastes, Ctrl+Backspace deletes a word. While the line is open a low-level
  keyboard hook (`chatline.py`, installed only then) takes key presses so the game never sees them; releases,
  modifiers, Alt combos and the Windows keys pass through, the mouse still flies, and the line closes if another
  window comes to the front. Rebind with `vesper companion setup --chat KEY` (one key, no combos).
- Typed lines starting with `/` change settings without asking her: `/volume 0-150`, `/speed -50..100` (0 normal),
  `/mute`, `/unmute`, `/hud 3-120` (seconds the panel stays up), `/settings`. Or just ask ("talk slower", "quieter",
  "text only"): her `voice_settings` tool does the same, and the snapshot tells her the current voice.
- `vesper companion window` (or `--shortcut` once for a "Vesper Window" Start menu entry) opens the Vesper window:
  the conversation, a box to type to her, sliders for volume, speaking speed and how long the HUD stays up, and a
  mute box. It is a separate process: it reads `companion.log.jsonl`, appends typed lines to `inbox.jsonl` and saves
  the live settings into `companion.json`; the running companion picks both up within half a second, so the window
  can be opened and closed at any time. Changes take effect at once (volume mid-sentence, speed from the next one).
  When she runs inside the game it opens her settings page instead (see "Inside the game").
- The terminal also takes typed lines (and the `/` commands).
- Performance test: `/off` on the chat line (or `vesper perf off`, or the window's "Vesper on" box) switches all of
  Vesper off live: her voice, HUD updates and keys here (`paused`, the chat key stays so `/on` brings her back; typed
  blind, the HUD is down), and the holo tables and HUD in game (`link.features`). `vesper perf` shows the game's
  frame pace and hitches next to what Vesper costs; `vesper perf --watch` keeps printing it. `vesper companion ask "..."` is a one-shot from the terminal (waits for any
  job it starts and her answer about it).
- Settings: `%USERPROFILE%/.se2-vesper/companion.json` (`vesper companion setup --ptt MOUSE5 --voice ...`,
  `vesper companion keys`, `vesper companion voices`). Log: `companion.log.jsonl`; the last push-to-talk recording
  is `last_utterance.wav` (check the microphone with it). Job transcripts: `jobs/`. Jobs run on
  `agent_model` / `agent_effort` (default `claude-opus-5-5` on `low`; empty strings use Claude Code's defaults).

## How she talks

Two backends, the same persona, tools and HUD (`mode` in the settings, `vesper companion setup --mode`):

- **`claude`: Claude Code**, with the player's Claude login: no extra key, and the same agent that runs her
  background jobs, so it is the one thing to install. One `claude -p` session stays open (stream-json in and out),
  so a turn has no start-up: about 1 s to her first words on `haiku` (`claude_model`, `claude_effort`). It runs with
  no built-in tools, none of the player's settings, hooks or CLAUDE.md, and one MCP server: her tools, served by the
  companion itself over HTTP on 127.0.0.1 with a per-session token. The session is replaced every 20 exchanges with
  the last few passed on, so it stays quick.
- **`api`: any OpenAI-compatible chat completions endpoint** (`api_base`, `api_model`, the key in the Windows
  Credential Manager or `VESPER_API_KEY`): DeepSeek (`https://api.deepseek.com`, `deepseek-flash`, about 1 s, a few
  cents a day), OpenAI, OpenRouter, or a local server (Ollama, LM Studio, llama.cpp: no key needed). `api_params`
  adds request fields (`null` removes one); DeepSeek gets thinking off by default. A field the endpoint refuses by
  name (`max_tokens` on newer OpenAI models, `temperature`) is dropped and the turn sent again.
- `auto` (the default): the endpoint when its key is set, else Claude Code. 0.1 settings (`model`, the DeepSeek key)
  keep working.

`vesper companion setup` shows which one she uses and what is missing; `--json` for scripts.

## Inside the game (`src/Vesper.Companion`, `SE2Vesper/Hosting/`)

The C# companion runs inside the game plugin: no separate process, no setup script. Once Vesper Link is up, the
plugin starts her on the thread pool (`GameCompanion.Start` returns at once) and she runs on her own threads; she
reaches the link in process (`InProcessLink`, the same methods and JSON as the pipe), so the game thread only ever
answers queued requests on its tick, as it does for the pipe. The plugin's Dispose stops her with a 5 s wait: her
HUD comes down, her Claude Code session and jobs end (a kill-on-close job object holds them), her page closes. If
she cannot start (a missing DLL, an error while she comes up), the log says "the companion is off this session:
<why>" and the link, HUD, holo tables and missions run on. A voice that does not load leaves her text only.

She stays off, with the reason in the plugin log, when:

- `no-companion` is in the runtime folder (`%APPDATA%\SpaceEngineers2\Vesper`) at game start,
- `"in_game": false` is in `companion.json` (to keep using the separate companion app instead),
- another companion is running (`companion.pid` names a live process): one Vesper at a time.

With no way to talk yet (no Claude Code, no endpoint key) she still comes up, says so on the HUD and points to
`/settings`. Model downloads run in the background with their progress on the HUD; she talks text only until her
voice is there.

Background jobs need a workspace (a folder with AGENTS.md and the se2-vesper skill, where the coding agent runs)
and the `vesper` command. Defaults: next to the plugin DLLs (the release: `companion\` or the DLLs' own folder),
else the source checkout the plugin was deployed from (`uv run vesper` there, or the built `vesper.exe`). Set
`jobs_workspace` and `vesper_cli` (a file or a folder) in `companion.json` or on the settings page to point
elsewhere. Without them she says jobs are unavailable here and why, and never promises one.

### Settings page

While she runs, her settings page is at `http://127.0.0.1:41987/<token>/` (`page_port`; the next free port if that
one is taken). `/settings` on the chat line opens it in the browser; the URL is in the plugin log, in
`settings_page.json` in her data dir (`vesper companion window` opens it from there) and in `Vesper.url` in the
runtime folder (double-click). It has her status (how she talks, Claude Code, voice and speech models with download
progress, the game link, jobs), the live conversation with a box to type to her, volume, speed, HUD time, mute and
on/off (at once), how she talks (Claude Code or an endpoint: base URL, model, the key saved to the Windows
Credential Manager and never shown again, a test button), voice and microphone, keys, and the jobs paths. Settings
that only apply after a restart say so, and the Restart button restarts her (not the game).

The token changes every time she starts, so an old link stops working. The page answers only on 127.0.0.1, only
with the right `Host` header (no DNS rebinding), and changes only come from its own origin as JSON (no other web
page can post to it). Keep its address to yourself: anyone on this PC with the address can change her settings.

## Pieces (`src/se2_vesper/companion/`)

- `keys.py` push-to-talk through `GetAsyncKeyState` (no focus taken, works with the game in front).
- `voice.py` microphone (always open, audio dropped unless the key is held), speech to text (the Parakeet model from
  Voice Operator's folder when present, else downloaded once by `onnx-asr`), voice. The voice name picks the engine:
  Kokoro ids (`af_heart`, the default; `bf_emma`...) run Kokoro 82M int8 on 4 CPU threads, about 0.3 s for a short
  sentence, model in `%LOCALAPPDATA%/se2-vesper/models/kokoro` (downloaded once, ~120 MB; edge-tts speaks until it
  is there); edge-tts names (`en-US-AvaNeural`) use Microsoft's online voices, streamed and decoded as they arrive
  (1 to 2 s to the first word). `"voice": "off"` for HUD text only. The speaker synthesizes each sentence as soon as
  it is queued, so the next one is ready before the current one ends, and plays from one output stream that stays
  open (opening one costs up to a second on some devices). The first clause of a reply goes to the voice at its
  first comma once it is 24+ characters, so she starts talking before the first sentence is complete. Measured on
  this PC: about 1.1 s from the end of the player's words to her first audible word (was 3 to 3.5 s with
  sentence-by-sentence edge-tts). `SE2_VESPER_MIC_FILE=<16 kHz wav>` stands in for the
  microphone in tests.
- `brain.py` the persona, her tools and the OpenAI-compatible backend; `make_brain` picks the backend.
- `claude_brain.py` the Claude Code backend: the long-lived session and a minimal MCP server (Streamable HTTP,
  JSON responses, tools only) for her tools.
- `jobs.py` background jobs: `claude -p` with `--output-format stream-json`, kept lean so they start in seconds:
  only the tools a job needs (`--tools Bash,Read,Write,Edit,Grep,Glob,Skill`), no MCP servers
  (`--strict-mcp-config`), project settings only (no user plugins or hooks), no saved session. The brief (sent on
  stdin) carries the live situation Vesper read just before starting the job (world, ships near the player with
  thrust, mass and the burn to top speed, asteroids, holo tables, missions) and the mission spec reference, so a
  mission job writes and checks its spec in a few turns instead of re-reading the skill and the world. The worker brief says: never launch or close the game or install the
  plugin, check every mission and only fly it when the player said so, short spoken-style report.
- `hud.py` the HUD state, sent whole with `hud.set` on every change and once a second (the plugin drops the HUD
  6 s after the companion stops).

## In game (`SE2Vesper/Game/VesperHud.cs`, `SE2Vesper/Hud/HudHost.cs`)

A `ScreenView` on the game's HUD layer (`ScreenLayer.Bottom`, like the hit marker), created from a postfix on
`SessionInGameUISessionComponent.OnSessionLoaded` and disposed before the session unloads. The view model turns off
UI input (`NeedsGeneralUIInput = false`, `AllowsInputBelowUI = true`) so it never takes the mouse or keys; its
per-frame `Update` (UI thread) reads `HudHost.Current` and animates the core. Never touch Avalonia's
`Dispatcher.UIThread` before the game's UI is up: it binds the dispatcher to the wrong thread and the game hangs
loading. The renderer fills a `Border` with uneven thickness, so stripes are separate rectangles.

She knows asteroids only within 20 km of a holo table (or where one scanned earlier), plus planets, stations,
grids broadcasting by antenna and her own ships anywhere; plans can go anywhere, but when one crosses uncharted
space she says so (nothing known out there, it could hit something) instead of calling it clear. Every turn her snapshot carries a "what you know now" line (tables and their scan, whether the player is inside it, the nearest known rocks, how many are charted), and her persona lists her limits (blind past the scan, coast legs do not watch ahead, no weapons or tools in missions yet), so questions like "how far can you see" or "is it clear out there" get honest answers. Before planning a flight she checks the snapshot for a
holo table: with none she asks the player to place a
Vesper Holo Table (or an LCD with "Holo" in its name on or next to a Table) or, if they agree, makes the nearest
Table one at once with her `holo_attach` tool, then starts the planning job. She knows the game's top speed (300 m/s) and that missions
lift a cockpit speed limiter while they fly.

Also new for the companion: `mission.start {"proposed": true}` flies the plans that `mission.check` put on the holo
tables ("go"; `go` with a ship flies just that one).

One job per ship: `start_job` takes the `ship` it is for, and a second job for a ship that already has one running is
refused. Asked to plan several ships, she starts one job per ship in the same reply; the jobs plan side by side (each
check replaces only its own ship's plan on the table) and one "go" flies them all. The player can do the same on the table (aim at GO, press Insert), and she says so when a plan is up.
