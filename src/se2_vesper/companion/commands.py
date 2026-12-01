"""``vesper companion``: run Vesper (push-to-talk, HUD, voice), set her up, or ask her something from the terminal."""

from __future__ import annotations

import argparse
import asyncio
import json
from pathlib import Path

from .config import CHAT_MODES, Config, config_path, store_api_key


def _repo() -> Path:
    """The folder background jobs run their coding agent in: the repo, or ``companion/`` in the release zip (both
    hold pyproject.toml, AGENTS.md and the se2-vesper skill, so ``uv run vesper`` works there)."""
    here = Path(__file__).resolve()
    for p in here.parents:
        if (p / "pyproject.toml").exists() and (p / "AGENTS.md").exists():
            return p
    return Path.cwd()


def cmd_run(args, out) -> None:
    from .instance import AlreadyRunning, Instance
    try:
        with Instance():
            _run(args)
    except AlreadyRunning as e:
        raise SystemExit(str(e))


def _run(args) -> None:
    from .app import Companion
    cfg = Config.load()
    if args.ptt:
        cfg.ptt = [args.ptt]
    if args.voice is not None:
        cfg.voice = args.voice
    comp = Companion(cfg, _repo(), voice=not args.no_voice, mic=not args.no_mic, keys=not args.no_mic)
    print("Vesper companion: type to talk too, Ctrl+C to quit", flush=True)
    try:
        asyncio.run(comp.run(stdin=True))
    except KeyboardInterrupt:
        pass


def cmd_ask(args, out) -> None:
    """One exchange from the terminal (no microphone): waits for any job it starts and her answer about it."""
    from .app import Companion
    cfg = Config.load()
    comp = Companion(cfg, _repo(), voice=args.speak, mic=False, keys=False)

    async def go() -> None:
        await comp.inputs.put(("text", " ".join(args.text)))
        await comp.inputs.put(("eof", None))
        await comp.run(stdin=False, until_idle=True)

    asyncio.run(go())


def cmd_setup(args, out) -> None:
    cfg = Config.load()
    keys = ("ptt", "hud", "read", "skip", "chat")
    chat = ("mode", "api_base", "api_model", "claude_model")
    changing = (args.key or args.key_file is not None or args.mic is not None or args.voice
                or any(getattr(args, n) for n in keys) or any(getattr(args, n) is not None for n in chat))
    if args.models and not changing:
        fetch_models(cfg)  # --models alone: no settings to show or save
        return
    for name in chat:
        if (v := getattr(args, name)) is not None:
            setattr(cfg, name, v.strip())
    if args.key_file is not None:
        key = Path(args.key_file).read_text(encoding="utf-8").strip() if args.key_file else ""
        store_api_key(key, cfg.api_base)
        print(f"API key for {cfg.api_base} " + ("stored in the Windows credential store" if key else "removed"))
    elif args.key:
        import getpass
        store_api_key(getpass.getpass(f"API key for {cfg.api_base}: "), cfg.api_base)
        print(f"API key for {cfg.api_base} stored in the Windows credential store")
    for name in keys:
        if v := getattr(args, name):
            setattr(cfg, name, [k.strip() for k in v.split(",")])
    if args.voice:
        cfg.voice = args.voice
    if args.mic is not None:
        cfg.mic = args.mic
    p = cfg.save() if changing else config_path()
    if args.models:
        fetch_models(cfg)
    state = chat_state(cfg)
    if args.json:
        print(json.dumps(state, indent=1))
        return
    print(f"settings: {p}")
    print(json.dumps({k: getattr(cfg, k) for k in ("ptt", "hud", "read", "skip", "chat", "voice", "voice_volume",
                                                   "voice_rate", "voice_muted", "mic")}, indent=1))
    print(f"talks through: {state['talks_through']}")
    for problem in state["problems"]:
        print(f"  ! {problem}")


def chat_state(cfg: Config) -> dict:
    """How Vesper will talk and what is missing for it (setup.ps1 reads this as JSON)."""
    from .brain import is_local
    from .claude_brain import find_claude
    mode = cfg.chat_mode()
    claude = find_claude(cfg.agent)
    key = bool(cfg.api_key())
    problems = []
    if mode == "api" and not key and not is_local(cfg.api_base):
        problems.append(f"no API key for {cfg.api_base}: vesper companion setup --key")
    if claude is None:
        problems.append("Claude Code is not installed: " + ("she cannot talk, and " if mode == "claude" else "")
                        + "background jobs need it (https://claude.com/claude-code)")
    through = (f"Claude Code, model {cfg.claude_model or 'default'} (your Claude login, no key)" if mode == "claude"
               else f"{cfg.api_model} at {cfg.api_base}")
    return {"mode": cfg.mode, "resolved": mode, "talks_through": through, "api_base": cfg.api_base,
            "api_model": cfg.api_model, "api_key": key, "claude": claude, "problems": problems}


def fetch_models(cfg: Config) -> None:
    """Downloads what speech needs once, so the first push-to-talk in game does not wait: the Kokoro voice (about
    120 MB) and the speech-to-text model (about 650 MB, unless Voice Operator's copy is there)."""
    from . import voice
    if voice.is_kokoro(cfg.voice):
        print("voice model: " + ("ready" if voice.kokoro_ready() or voice.fetch_kokoro() else "download failed "
                                 "(she speaks with an online voice until it works)"), flush=True)
    print("speech-to-text model: loading (downloads once)...", flush=True)
    try:
        voice.Transcriber(cfg.stt_model, cfg.resolved_stt_path(), threads=2)
        print("speech-to-text model: ready", flush=True)
    except Exception as e:  # noqa: BLE001 - any download or runtime failure: report, the rest still works
        print(f"speech-to-text model: failed ({type(e).__name__}: {e}); typing to her still works", flush=True)


def cmd_keys(args, out) -> None:
    from . import keys
    print(keys.__doc__)
    c = Config.load()
    print(f"current: talk {c.ptt}, pin HUD {c.hud}, full text {c.read}, skip voice {c.skip}, type {c.chat}  "
          f"({config_path()})")


def cmd_window(args, out) -> None:
    if args.shortcut:
        print(f"shortcut: {make_window_shortcut()}")
        return
    from .instance import settings_page
    if (url := settings_page()) is not None:
        # she runs inside the game: her settings page has the conversation and every setting this window has
        import webbrowser
        print(f"Vesper's settings page: {url}")
        webbrowser.open(url)
        return
    from .window import run
    run()


def make_window_shortcut() -> Path:
    """A "Vesper Window" Start menu entry: this environment's pythonw (no console window) running
    ``python -m se2_vesper companion window``, so it works from the repo and from the release zip alike."""
    import os
    import subprocess
    import sys
    exe = Path(sys.executable)
    pythonw = exe.with_name("pythonw.exe")
    lnk = Path(os.environ["APPDATA"]) / "Microsoft" / "Windows" / "Start Menu" / "Programs" / "Vesper Window.lnk"
    repo = _repo()
    ps = ("$s=(New-Object -ComObject WScript.Shell).CreateShortcut($env:LNK); $s.TargetPath=$env:TGT; "
          "$s.Arguments=$env:ARGS; $s.WorkingDirectory=$env:REPO; $s.Description='Vesper: chat and voice settings'; "
          "$s.Save()")
    env = {**os.environ, "LNK": str(lnk), "TGT": str(pythonw if pythonw.exists() else exe), "REPO": str(repo),
           "ARGS": "-m se2_vesper companion window"}
    subprocess.run(["powershell", "-NoProfile", "-Command", ps], env=env, check=True)
    return lnk


def cmd_voices(args, out) -> None:
    from . import voice
    if voice.kokoro_ready() or voice.fetch_kokoro():
        import numpy as np
        names = sorted(np.load(voice.kokoro_dir() / "voices-v1.0.bin").files)
        print("Kokoro (local, quick; a=American b=British, f/m=female/male):")
        print("  " + ", ".join(n for n in names if n[:1] in ("a", "b")))
        print("\nedge-tts (online, slower to start):")
    import edge_tts

    async def go():
        vs = await edge_tts.list_voices()
        for v in vs:
            if v["Locale"].startswith(args.locale):
                print(f"{v['ShortName']:28} {v['Gender']:7} {', '.join(v.get('VoiceTag', {}).get('VoicePersonalities', []))}")

    asyncio.run(go())


def register(sub: argparse._SubParsersAction) -> None:
    p = sub.add_parser("companion", help="Vesper herself: push-to-talk voice companion with an in-game HUD",
                       description="Vesper, the voice companion: hold the talk key in game, speak; she answers and "
                                   "puts real work on labelled background jobs (shown on the in-game HUD).")
    g = p.add_subparsers(dest="companion_cmd", required=True, metavar="ACTION")

    sp = g.add_parser("run", help="start Vesper (microphone, voice, HUD); also reads typed lines")
    sp.add_argument("--ptt", help="push-to-talk key for this run (default from settings: F3)")
    sp.add_argument("--voice", help="edge-tts voice, or off")
    sp.add_argument("--no-voice", action="store_true", help="HUD text only")
    sp.add_argument("--no-mic", action="store_true", help="typed input only")
    sp.set_defaults(fn=cmd_run)

    sp = g.add_parser("ask", help="say something to Vesper from the terminal and wait for her (and her jobs)")
    sp.add_argument("text", nargs="+")
    sp.add_argument("--speak", action="store_true", help="also speak the answer")
    sp.set_defaults(fn=cmd_ask)

    sp = g.add_parser("setup", help="how she talks (Claude Code or an API), keys, voice, microphone",
                      description="Shows or changes Vesper's settings. She talks through Claude Code (your Claude "
                                  "login, no key: --mode claude) or any OpenAI-compatible chat endpoint (--mode api "
                                  "--api-base URL --api-model NAME --key).")
    sp.add_argument("--mode", choices=CHAT_MODES, help="claude: Claude Code, no key; api: an OpenAI-compatible "
                                                       "endpoint; auto: the endpoint when its key is set")
    sp.add_argument("--api-base", help="the endpoint's base URL, e.g. https://api.deepseek.com, "
                                       "https://api.openai.com/v1, http://localhost:11434/v1")
    sp.add_argument("--api-model", help="the endpoint's model name (e.g. deepseek-flash)")
    sp.add_argument("--claude-model", help="Claude Code model for her chat (default haiku: the quickest)")
    sp.add_argument("--key", action="store_true", help="prompt for the endpoint's API key (kept in the credential store)")
    sp.add_argument("--key-file", help="read the endpoint's API key from a file (an empty file removes it)")
    sp.add_argument("--json", action="store_true", help="print how she talks and what is missing, as JSON")
    sp.add_argument("--ptt", help="push-to-talk key(s), comma separated (e.g. F8,MOUSE5)")
    sp.add_argument("--hud", help="HUD pin key(s)")
    sp.add_argument("--read", help="key(s) that show the full conversation over the screen")
    sp.add_argument("--skip", help="key(s) that stop her talking")
    sp.add_argument("--chat", help="key that opens a line to type to her in game (one key, no combos)")
    sp.add_argument("--voice", help="edge-tts voice name (vesper companion voices), or off")
    sp.add_argument("--mic", help="microphone name (part of it); empty for the default")
    sp.add_argument("--models", action="store_true", help="download the voice and speech-to-text models now")
    sp.set_defaults(fn=cmd_setup)

    sp = g.add_parser("window", help="the Vesper window: the conversation, type to her, volume and speaking speed")
    sp.add_argument("--shortcut", action="store_true", help="add a 'Vesper Window' Start menu entry instead")
    sp.set_defaults(fn=cmd_window)

    sp = g.add_parser("keys", help="key names for push-to-talk")
    sp.set_defaults(fn=cmd_keys)
    sp = g.add_parser("voices", help="list voices")
    sp.add_argument("--locale", default="en-")
    sp.set_defaults(fn=cmd_voices)
