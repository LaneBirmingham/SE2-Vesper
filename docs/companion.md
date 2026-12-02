# Vesper, the companion

The in-game face of SE2 Vesper: hold a key, talk, and Vesper answers out loud and on a HUD panel in the game.
She is the interface, not the worker. Anything that takes real work goes to a background job (a coding agent with
the `vesper` CLI), shown on the HUD by its label until it reports back, and she tells you how it went.

```
F3 held ─► mic (16 kHz, pre-roll) ─► Parakeet TDT 0.6B v3 (int8, sherpa-onnx, a few CPU threads)
                                               │
                                               ▼
   chat model, streamed, with tools ◄── live snapshot (world, missions, holo, jobs)
     Claude Code (haiku, your Anthropic API key)  or  any OpenAI-compatible endpoint (DeepSeek, OpenAI, local...)
             │ quick tools: look, stop_ship, go, resume_mission, cancel_job, voice_settings, holo_attach
             │ start_job(label, task, ship) ─► claude -p (headless, vesper CLI only) ─► report ─► back to her
             ▼
   Kokoro voice (local, first clause early, next sentence made while one plays)  +  hud.set ─► HUD in game
```

She runs inside the game plugin (see "Inside the game"). `vesper companion run` hosts the same companion in a
terminal instead, for development (see "Outside the game").

## Using it

<img src="images/chat-line.png" alt="The HUD panel with the chat line open" width="480">

- Hold **F3** to talk, let go to send (F3 and F10 are not bound by the game's controls). Talking interrupts her.
- **F10** pins the HUD open; otherwise it shrinks to the small indicator 12 s after the last activity, and stays
  visible while jobs run. The game hides it in menus and with the HUD toggle.
- **Home** puts the whole conversation over the screen (newest at the bottom, job reports included; press again to
  close). **End** stops her voice for the rest of the reply; the text still comes in. The game binds every F key
  but F3 and F10, and none of Insert, Home, End, PageUp, PageDown or ScrollLock, so those are the safe picks.
- **PageUp** opens a line on the HUD to type to her (the game does not bind it, and unlike ScrollLock nearly every
  keyboard has it): type, **Enter** sends, **Esc** (or PageUp again) cancels, Ctrl+V pastes, Ctrl+Backspace deletes
  a word. While the line is open the game's keys are hers: in game the plugin's "Vesper chat line" feature hands her
  the game window's key messages and blanks the game's keyboard (`SE2Vesper/Hosting/GameChatLine.cs`,
  `Game/ChatInput.cs`), so W does not fly the ship while "what" is typed; the key that closes the line (Enter, Esc)
  stays hidden from the game until it is released, so Esc does not also open the game's menu. Alt combos still reach
  Windows, the mouse still flies, and the line closes when the game loses the focus. `vesper companion run` (her own process) uses a low-level keyboard hook instead
  (`Input/ChatLine.cs`, installed only then): from inside the game's process Windows never calls such a hook. One
  key, no combos.
- In game her keys count only while the game is in front (as the game's own): F3 in a browser is not push-to-talk.
- Typed lines starting with `/` change settings without asking her: `/volume 0-150`, `/speed -50..100` (0 normal),
  `/mute`, `/unmute`, `/hud 3-120` (seconds the panel stays up), `/settings` (opens her settings page). Or just ask
  ("talk slower", "quieter", "text only"): her `voice_settings` tool does the same, and the snapshot tells her the
  current voice.
- Performance test: `/off` on the chat line (or `vesper perf off`, or the page's on/off switch) switches all of
  Vesper off live: her voice, HUD updates and keys (`paused`; the chat key stays so `/on` brings her back, typed
  blind), and the holo tables and HUD in game (`link.features`). `vesper perf` shows the game's frame pace and
  hitches next to what Vesper costs; `vesper perf --watch` keeps printing it.
- Keys, voice and microphone are on her settings page, or `vesper companion setup --ptt MOUSE5 --read ... --skip
  ... --chat ...` (`vesper companion keys` lists key names, `vesper companion voices` her voices).
- Her files: `%USERPROFILE%/.se2-vesper/` (`SE2_VESPER_HOME` overrides): settings `companion.json`, the
  conversation `companion.log.jsonl`, the last push-to-talk recording `last_utterance.wav` (check the microphone
  with it), job transcripts in `jobs/`, `settings_page.json` while her page is up. Models:
  `%LOCALAPPDATA%/se2-vesper/models/` (`SE2_VESPER_MODELS`). Jobs run on `agent_model` / `agent_effort` (default
  `claude-opus-5-5` on `low`; empty strings use Claude Code's defaults).

## How she talks

Two backends, the same persona, tools and HUD (`mode` in the settings, picked on her settings page or with
`vesper companion setup --mode`):

- **`claude`: Claude Code**, the same agent that runs her background jobs, so it is the one thing to install. It
  runs on the player's Anthropic API key (stored in the Windows Credential Manager from her settings page or
  `vesper companion setup --claude-key`, passed to Claude Code and her jobs as `ANTHROPIC_API_KEY`); without one,
  Claude Code uses `ANTHROPIC_API_KEY` from the environment or its own sign-in. Anthropic's terms ask third-party
  apps to use an API key rather than a Claude subscription, so the page and README lead with the key. One `claude -p` session stays open (stream-json in and out),
  so a turn has no start-up: about 1 s to her first words on `haiku` (`claude_model`, `claude_effort`). It runs with
  no built-in tools, none of the player's settings, hooks or CLAUDE.md, and one MCP server: her tools, served by the
  companion itself over HTTP on 127.0.0.1 with a per-session token. The session is replaced every 20 exchanges with
  the last few passed on, so it stays quick.
- **`api`: any OpenAI-compatible chat completions endpoint** (`api_base`, `api_model`, the key in the Windows
  Credential Manager or `VESPER_API_KEY`): DeepSeek (`https://api.deepseek.com`, `deepseek-flash`, about 1 s, a few
  cents a day), OpenAI, OpenRouter, or a local server (Ollama, LM Studio, llama.cpp: no key needed). `api_params`
  adds request fields (`null` removes one); DeepSeek gets thinking off by default. A field the endpoint refuses by
  name (`max_tokens` on newer OpenAI models, `temperature`) is dropped and the turn sent again.
- `auto` (the default): the endpoint when its key is set, else Claude Code. Settings from 0.1 (`model`, the DeepSeek
  key) keep working.

`vesper companion setup` shows which one she uses, what is missing, and where her background jobs run; `--json` for
scripts.

## Her voice and ears (`src/Vesper.Voice`)

- Speech to text: Parakeet TDT 0.6B v3 (int8) through sherpa-onnx's offline transducer, on a few CPU threads. The
  microphone (NAudio, WASAPI shared mode) stays open; audio is kept only while the talk key is held, with a short
  pre-roll so the first syllable is not cut. `SE2_VESPER_MIC_FILE=<16 kHz wav>` stands in for the microphone in
  tests.
- Voice: Kokoro 82M v1.0 (int8) through sherpa-onnx, `af_heart` by default (`bf_emma`...; `"voice": "off"` for HUD
  text only; an online edge-tts voice name from 0.2 settings falls back to the default, with a log line). sherpa-onnx 2.x reads words only through its lexicon, so Vesper makes the phonemes herself
  (`Phonemizer.cs`, misaki's rules: numbers and units become words, unknown words try the lexicon's suffix rules).
  The speaker synthesizes each sentence as soon as it is queued, so the next one is ready before the current one
  ends, and plays from one output stream that stays open. The first clause of a reply goes to the voice at its first
  comma once it is 24+ characters, so she starts talking before the first sentence is complete.
- Models (`ModelStore.cs`, `Models.cs`): downloaded once in the background from sherpa-onnx's Hugging Face mirrors
  at pinned revisions, about 800 MB in all, every file checked against its size and SHA-256 before sherpa-onnx sees
  it. Progress shows on the HUD and the settings page; until her voice is there she answers in text.
  `vesper companion setup --models` downloads them ahead of time. Licences: `package/THIRD-PARTY-NOTICES.txt`.
- The native libraries (`sherpa-onnx-c-api.dll`, `onnxruntime.dll`) load from next to `Vesper.Voice.dll` (`Native.cs`),
  never from the game's folder or System32.

## Inside the game (`src/Vesper.Companion/Hosting`, `SE2Vesper/Hosting/`)

The companion runs inside the game plugin: no separate process, no setup step. Once Vesper Link is up (at the main
menu), the plugin starts her on the thread pool (`GameCompanion.Start` returns at once) and she runs on her own
threads; she reaches the link in process (`InProcessLink`, the same methods and JSON as the pipe), so the game thread
only ever answers queued requests on its tick, as it does for the pipe. The plugin's Dispose stops her with a 5 s
wait: her HUD comes down, her Claude Code session and jobs end (a kill-on-close job object holds them), her page
closes. If she cannot start (a missing DLL, an error while she comes up), the log says "the companion is off this
session: <why>" and the link, HUD, holo tables and missions run on. A voice that does not load leaves her text only.

She stays off, with the reason in the plugin log, when:

- `no-companion` is in the runtime folder (`%APPDATA%\SpaceEngineers2\Vesper`) at game start,
- `"in_game": false` is in `companion.json` (to run her outside the game instead),
- another companion is running (`companion.pid` names a live process): one Vesper at a time.

With no way to talk yet (no Claude Code, no endpoint key) she still comes up, says so on the HUD and points to
`/settings`. The release's `launch.cmd` opens her settings page by itself the first time (no `companion.json` yet).

Background jobs need a workspace (a folder with AGENTS.md and the se2-vesper skill, where the coding agent runs)
and the `vesper` command (`Jobs/JobSetup.cs`). Defaults: the release zip's `workspace\` and `vesper.exe` next to the
plugin DLLs; else the source checkout the plugin was deployed from, with the `vesper.exe` built there (`vesper.cmd`
builds it in `src/Vesper.Cli/bin/Release`). Set `jobs_workspace` and `vesper_cli` (a file or a folder) in
`companion.json` or on the settings page to point elsewhere. Without them she says jobs are unavailable here and
why, and never promises one.

### Settings page

While she runs, her settings page is at `http://127.0.0.1:41987/<token>/` (`page_port`; the next free port if that
one is taken). `/settings` on the chat line opens it in the browser; the URL is in the plugin log, in
`settings_page.json` in her data dir (`vesper companion window` opens it from there, and the SE2 Launcher shows it)
and in `Vesper.url` in the runtime folder (double-click). It has her status (how she talks, Claude Code, voice and
speech models with download progress, the game link, jobs), the live conversation with a box to type to her, volume,
speed, HUD time, mute and on/off (at once), how she talks (Claude Code or an endpoint: base URL, model, the key saved
to the Windows Credential Manager and never shown again, a test button), voice and microphone, keys, and the jobs
paths. Settings that only apply after a restart say so, and the Restart button restarts her (not the game).

<img src="images/settings-page.png" alt="Her settings page" width="720">

The token changes every time she starts, so an old link stops working. The page answers only on 127.0.0.1, only
with the right `Host` header (no DNS rebinding), and changes only come from its own origin as JSON (no other web
page can post to it). Keep its address to yourself: anyone on this PC with the address can change her settings.

## Outside the game (`vesper companion run`)

For development, the same companion runs in a terminal and reaches the game over the pipe:

```
.\vesper.cmd companion setup --mode claude --claude-key   # Claude Code on your Anthropic API key, or:
.\vesper.cmd companion setup --mode api --api-base https://api.deepseek.com --api-model deepseek-flash --key
.\vesper.cmd companion run                   # microphone, voice and keys; the terminal takes typed lines too
.\vesper.cmd companion ask "what's out there?"   # one exchange, waits for any job it starts and her answer
```

Set `"in_game": false` in `companion.json` (or put `no-companion` in the runtime folder) so the plugin's copy stays
off; while `vesper companion run` runs, the plugin's copy refuses to start anyway (`companion.pid`). Her jobs find
their workspace and `vesper.exe` from the running vesper.exe's folder, as in game.

## Pieces (`src/Vesper.Companion`)

- `Companion.cs` her turn loop: push-to-talk, the snapshot, the chat backend, her tools, typed lines and `/`
  commands, settings file watching, the HUD.
- `Input/Keys.cs` push-to-talk and the other keys through `GetAsyncKeyState` (no focus taken, works with the game in
  front; the host may limit them to its window being in front); `Input/ChatLine.cs` the typed line
  (`ITypingLine`: the game plugin's own, or `TypeCapture`'s keyboard hook outside the game).
- `Brains/` the persona and her tools (`Brain.cs`), the OpenAI-compatible backend (`ApiBrain.cs`), the Claude Code
  backend (`ClaudeBrain.cs`: the long-lived session) and its MCP server (`ToolServer.cs`: Streamable HTTP, JSON
  responses, tools only).
- `Jobs/` background jobs: `claude -p` with `--output-format stream-json`, kept lean so they start in seconds: only
  the tools a job needs (`--tools Bash,Read,Write,Edit,Grep,Glob,Skill`), no MCP servers (`--strict-mcp-config`),
  project settings only (no user plugins or hooks), no saved session. The brief (sent on stdin) carries the live
  situation Vesper read just before starting the job (world, ships near the player with thrust, mass and the burn
  to top speed, asteroids, holo tables, missions) and the mission spec reference, so a mission job writes and checks
  its spec in a few turns instead of re-reading the skill and the world. The worker brief says: never launch or
  close the game or install the plugin, check every mission and only fly it when the player said so, short
  spoken-style report.
- `Hud/` the HUD state, sent whole with `hud.set` whenever it changes and once a second (the plugin drops the HUD
  6 s after the companion stops).
- `Settings/` the settings page (`page.html`, one self-contained file served from memory) and its JSON calls.
- `Hosting/CompanionHost.cs` runs her for a host that is not a terminal (the plugin): start, restart, stop, the page.
- `Speech/Speech.cs` the interfaces `Vesper.Voice` implements (tests use fakes); `Link/ILink.cs` how she calls
  Vesper Link (in process in the game, the pipe from `vesper companion run`).

## In game (`SE2Vesper/Game/VesperHud.cs`, `SE2Vesper/Hud/HudHost.cs`)

A `ScreenView` on the game's HUD layer (`ScreenLayer.Bottom`, like the hit marker), created from a postfix on
`SessionInGameUISessionComponent.OnSessionLoaded` and disposed before the session unloads. The view model turns off
UI input (`NeedsGeneralUIInput = false`, `AllowsInputBelowUI = true`) so it never takes the mouse or keys; its
per-frame `Update` (UI thread) reads `HudHost.Current` and animates the core. Never touch Avalonia's
`Dispatcher.UIThread` before the game's UI is up: it binds the dispatcher to the wrong thread and the game hangs
loading. The renderer fills a `Border` with uneven thickness, so stripes are separate rectangles. The game's fonts
are partial: RobotoMono has no geometric shapes or block elements (●, ◌, ◆, ▌ draw as nothing) and the NotoSans
italic face has none either (a box), while NotoSans regular has them all, so state icons are their own text in the
default font and the line being typed is drawn upright.

![The full-text panel (Home)](images/full-text.jpg)

She knows asteroids only within 20 km of a holo table (or where one scanned earlier), plus planets, stations,
grids broadcasting by antenna and her own ships anywhere; plans can go anywhere, but when one crosses uncharted
space she says so (nothing known out there, it could hit something) instead of calling it clear. Every turn her
snapshot carries a "what you know now" line (tables and their scan, whether the player is inside it, the nearest
known rocks, how many are charted), and her persona lists her limits (blind past the scan, coast legs do not watch
ahead, no weapons or tools in missions yet), so questions like "how far can you see" or "is it clear out there" get
honest answers. Before planning a flight she checks the snapshot for a holo table: with none she asks the player to
place a Vesper Holo Table (or an LCD with "Holo" in its name on or next to a Table) or, if they agree, makes the
nearest Table one at once with her `holo_attach` tool, then starts the planning job. She knows the game's top speed
(300 m/s) and that missions lift a cockpit speed limiter while they fly.

`mission.start {"proposed": true}` flies the plans that `mission.check` put on the holo tables ("go"; `go` with a
ship flies just that one).

One job per ship: `start_job` takes the `ship` it is for, and a second job for a ship that already has one running is
refused. Asked to plan several ships, she starts one job per ship in the same reply; the jobs plan side by side (each
check replaces only its own ship's plan on the table) and one "go" flies them all. The player can do the same on the
table (aim at GO, press Insert), and she says so when a plan is up.
