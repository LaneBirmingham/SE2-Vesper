# The C# port: Vesper without Python

Status: in progress on the `csharp-port` branch. This file is the plan and the contract between the work packages;
it is replaced by the real docs (README, AGENTS.md, docs/companion.md) when the port lands.

## Why

Today a player needs uv, Python 3.13, a virtualenv and ~1 GB of models before Vesper says a word (`setup.ps1`), and
she runs as a second process next to the game. After the port:

- **Players** unzip and run `launch.cmd`: the game starts with the plugin, and the companion runs **inside the
  plugin** (Keen's prototype pattern: one in-process plugin, settings on a local page). Models download in the
  background on first use, with progress on the HUD. Nothing else to install: the game already needs the .NET 9
  Desktop runtime, and that is all Vesper's C# needs.
- **Coding agents** (the se2-vesper skill, her background jobs) get `vesper.exe`, a framework-dependent .NET 9 CLI
  with the same commands, flags and output as the Python `vesper` (only `uv run vesper` becomes `vesper`).

## Layout

```
src/Directory.Build.props     shared: net9.0, nullable, one Version for everything
src/Vesper.Core/              blueprint/world files: VR3B codec, type model, blueprint, world, spec, catalog,
                              actions, schemas, paths, running-game detection, the Vesper Link pipe client
src/Vesper.Cli/               vesper.exe (AssemblyName "vesper"): every command of the Python CLI
src/Vesper.Companion/         Vesper herself, plain logic: settings, credentials, HUD state, chat backends
                              (Claude Code + MCP tool server, OpenAI-compatible API), jobs, the turn loop,
                              push-to-talk keys, the chat line, the settings page. No game types, no native deps.
src/Vesper.Voice/             microphone (NAudio), speech to text (sherpa-onnx, Parakeet TDT 0.6B v3 int8),
                              voice (sherpa-onnx Kokoro int8), playback, model downloads. Implements the
                              Vesper.Companion.Speech interfaces.
tests/Vesper.*.Tests/         xunit, one per project
SE2Vesper/                    the plugin (unchanged layout); hosts the companion in-process (Phase D)
launcher/                     the WPF launcher (switches from `uv run vesper` to vesper.exe in Phase D)
src/se2_vesper/, tests/*.py   the Python implementation: the reference until parity, then removed (Phase D)
```

All new projects target `net9.0` (not `net9.0-windows`: the plugin is `net9.0` and must reference them). Windows
APIs go through P/Invoke with `[SupportedOSPlatform("windows")]`. No reflection-based tricks that fight trimming.

## Contracts between the packages

- `Vesper.Companion.Speech` (`src/Vesper.Companion/Speech/Speech.cs`): `IMicrophone`, `ITranscriber`, `ISpeaker`,
  `IVoiceFactory`. Vesper.Voice implements them; the companion only sees the interfaces (tests use fakes).
- `Vesper.Companion.Link.ILink` (`src/Vesper.Companion/Link/ILink.cs`): how she calls Vesper Link. In the game it
  is an in-process call into `LinkHost.Handle` (same methods, same JSON as the pipe); in `vesper companion run`
  it is the pipe client from Vesper.Core.
- Files and formats stay **exactly** compatible with the Python version, so both can run against the same data
  during the transition: `~/.se2-vesper/companion.json` (same snake_case keys and defaults), `companion.pid`,
  `companion.log.jsonl`, `inbox.jsonl`, `jobs/`, the credential store entries (service `se2-vesper`, users
  `chat-api:<host>` and legacy `deepseek`, as Python's keyring WinVaultKeyring stores them), the pipe protocol,
  `%LOCALAPPDATA%/se2-vesper/cache` and `models/`.
- The CLI keeps every command, flag, exit code and `--json` shape. Text output should match too (agents and the
  skill read it); help text may differ in layout.

## Work packages

| WP | What | Depends on |
|----|------|-----------|
| 1 | Vesper.Core VR3B layer: `vrb/` (archive, codec, typemodel, jsonview, document), `schemas.py` + the typetable. Byte-exact, ported `test_vrb.py` | - |
| 2 | Vesper.Core model layer: `blueprint.py`, `world.py`, `spec.py`, `game/` (catalog, actions, running), `paths.py`. Ported `test_blueprint/world/spec_cli` | 1 |
| 3 | Vesper.Cli: `cli.py`, `link/` (client, commands, plugin, launcher), `perf.py`, `companion/commands.py`, `install-skill`; a differential harness that runs Python and C# side by side on copies of the fixtures and compares output and written files | 2, 4 |
| 4 | Vesper.Companion: `config`, credentials, `hud`, `brain` (API), `claude_brain` (+ MCP server), `jobs`, `app` (the turn loop, tools, snapshot, typed commands, file watching), `keys`, `chatline`, `instance`. Ported `test_companion.py` (with a fake Claude) | - |
| 5 | Vesper.Voice: microphone, transcriber, Kokoro speaker, model store (download, verify, progress), native library loading from the plugin folder | - |
| 6 | Hosting and shipping: the plugin starts the companion in-process (try/catch, off on failure, never blocks the game thread); the settings page (replaces `vesper companion window` and the setup prompts); `package.ps1` without Python; launcher on vesper.exe; skill and docs; remove Python | 1-5 |

Verification: unit tests per package; the WP3 differential harness until Python is removed; then in game end to
end (talk, a job, a mission, the settings page, first run on a clean data dir) before release.

## Decisions

- **sherpa-onnx** (NuGet `org.k2fsa.sherpa.onnx`) for both speech to text and the voice: one native runtime,
  maintained Parakeet TDT and Kokoro support (espeak-ng built in, so no phonemizer to ship). Models:
  `sherpa-onnx-nemo-parakeet-tdt-0.6b-v3-int8` (~490 MB, the same model the Python version runs) and
  `kokoro-int8-multi-lang-v1_0` (~130 MB, has `af_heart`), in `%LOCALAPPDATA%/se2-vesper/models/`.
- **NAudio** (netstandard assets only) for the microphone and playback, WASAPI shared mode.
- **edge-tts voices are dropped**: until Kokoro is downloaded she shows text only. Their config values fall back to
  the default Kokoro voice with a log line.
- **The Vesper window becomes the settings page**: a local page served on 127.0.0.1 (the PrototypeEngineers
  pattern), lazy, with the conversation, a box to type to her, the live sliders, how she talks (Claude Code or an
  endpoint + key), voice, keys and model download progress.
- **Jobs** run `claude -p` exactly as now, with `vesper.exe` on PATH and `Bash(vesper:*)` allowed.
- **Claude Code mode** keeps one long-lived `claude -p` stream-json session plus the MCP tool server over HTTP on
  127.0.0.1 with a per-session token, now an `HttpListener` inside the game.
