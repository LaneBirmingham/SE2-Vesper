"""Companion settings: ``~/.se2-vesper/companion.json`` (every key optional), secrets in the keyring."""

from __future__ import annotations

import json
import os
from dataclasses import asdict, dataclass, field, fields
from pathlib import Path
from typing import Any

KEYRING_SERVICE = "se2-vesper"
KEYRING_API = "chat-api"  # + ":<host>": an OpenAI-compatible endpoint's key, kept per host
KEYRING_LEGACY = "deepseek"  # where 0.1 kept it (still read)
LEGACY_KEY_ENV = "DEEPSEEK_API_KEY"

CHAT_MODES = ("auto", "claude", "api")


def data_dir() -> Path:
    """Settings, logs, job transcripts: ``~/.se2-vesper`` (or ``SE2_VESPER_HOME``).

    Not under AppData: the Microsoft Store build of Python silently redirects writes there into its own package
    folder, where nobody would find the logs.
    """
    base = os.environ.get("SE2_VESPER_HOME") or str(Path.home() / ".se2-vesper")
    return Path(base)


def config_path() -> Path:
    return data_dir() / "companion.json"


def inbox_path() -> Path:
    """Lines typed in the Vesper window (``vesper companion window``) for the running companion, one JSON per line."""
    return data_dir() / "inbox.jsonl"


# What the Vesper window and the typed /commands may change while she runs (the rest needs a restart).
LIVE_SETTINGS = ("voice_volume", "voice_rate", "voice_muted", "hud_linger_s", "paused")


@dataclass
class Config:
    # Keys (Windows virtual key names, see keys.py): hold `ptt` to talk; `hud` pins the HUD up or hides it.
    ptt: list[str] = field(default_factory=lambda: ["F3"])
    hud: list[str] = field(default_factory=lambda: ["F10"])
    # The game binds every F key but F3 and F10 (and none of Insert/Home/End/PageUp/PageDown/ScrollLock).
    read: list[str] = field(default_factory=lambda: ["HOME"])  # the full conversation over the screen, on/off
    skip: list[str] = field(default_factory=lambda: ["END"])  # stop her talking (the rest of this reply)
    # Type to her in game: the key opens a line on the HUD, Enter sends, Esc cancels. While it is open the keys go
    # to the line, not the game (the mouse still flies). One key, no combos (it also closes the line).
    chat: list[str] = field(default_factory=lambda: ["SCROLLLOCK"])
    # Who Vesper talks through. "claude": Claude Code with your Claude login (no extra key; the same agent runs her
    # background jobs). "api": any OpenAI-compatible chat completions endpoint (DeepSeek, OpenAI, OpenRouter, a local
    # server...). "auto": the endpoint when its key is set, else Claude Code.
    mode: str = "auto"
    claude_model: str = "haiku"  # an alias or a full model name; the fastest model keeps her replies quick
    claude_effort: str = "low"  # empty: the model's default
    api_base: str = "https://api.deepseek.com"
    api_model: str = "deepseek-flash"
    api_key_env: str = "VESPER_API_KEY"  # used when set, else the credential store
    # Extra fields for each request (merged over max_tokens/temperature; null removes one). None: the endpoint's
    # known needs (DeepSeek: thinking off, so she answers at once).
    api_params: dict[str, Any] | None = None
    history: int = 40  # messages kept in the conversation
    # Speech.
    stt_model: str = "nemo-parakeet-tdt-0.6b-v3"
    stt_path: str = ""  # a local copy; empty: Voice Operator's copy when present, else downloaded once
    mic: str = ""  # input device name (part of it); empty: the Windows default
    # Kokoro voice (af_heart, af_bella, bf_emma... local, ~0.3 s to speak) or an edge-tts voice (en-US-AvaNeural...,
    # online, 1 to 2 s); "" or "off": no speech, HUD text only. `vesper companion voices` lists both.
    voice: str = "af_heart"
    voice_rate: str = "+8%"  # speaking speed, -50%..+100%
    voice_pitch: str = "+0Hz"
    voice_volume: float = 1.0  # 0..1.5
    voice_muted: bool = False  # HUD text only, without unloading the voice
    # Switched off for a performance test (`vesper perf off`, `/off`): no voice, no HUD, no keys but the chat key.
    paused: bool = False
    # Background jobs: a coding agent run headless in this repo with the vesper CLI.
    agent: str = "claude"
    agent_model: str = "claude-opus-5-5"  # empty: the agent's default
    agent_effort: str = "low"  # low/medium/high/xhigh/max; empty: the agent's default
    agent_builtin_tools: list[str] = field(default_factory=lambda: [  # all the job's agent gets (--tools)
        "Bash", "Read", "Write", "Edit", "Grep", "Glob", "Skill",
    ])
    agent_tools: list[str] = field(default_factory=lambda: [  # allowed without asking (--allowedTools)
        "Bash(uv run vesper:*)", "Bash(vesper:*)", "Read", "Grep", "Glob", "Write", "Edit", "Skill",
    ])
    max_jobs: int = 3
    job_timeout_s: int = 1800
    # HUD: seconds it stays up after the last activity (talking, a reply, a job change).
    hud_linger_s: float = 12.0
    # The C# companion inside the game plugin (read there only; kept here so both write the same file).
    in_game: bool = True  # false: she stays off in game (run her with `vesper companion run` instead)
    jobs_workspace: str = ""  # where her jobs run (AGENTS.md + the se2-vesper skill); empty: found
    vesper_cli: str = ""  # vesper.exe (or its folder) for her jobs; empty: found
    page_port: int = 41987  # her settings page on 127.0.0.1 (the next free port when taken)

    @classmethod
    def load(cls, path: Path | None = None) -> Config:
        p = path or config_path()
        cfg = cls()
        if p.exists():
            raw: dict[str, Any] = json.loads(p.read_text(encoding="utf-8-sig"))
            if "model" in raw and "api_model" not in raw:  # 0.1 settings
                raw["api_model"] = raw["model"]
            if raw.get("api_key_env") == LEGACY_KEY_ENV:
                raw.pop("api_key_env")  # 0.1's default: still read as the fallback
            known = {f.name for f in fields(cls)}
            for k, v in raw.items():
                if k in known:
                    setattr(cfg, k, v)
        for k in ("ptt", "hud", "read", "skip", "chat"):
            v = getattr(cfg, k)
            if isinstance(v, str):
                setattr(cfg, k, [v])
        return cfg

    def save(self, path: Path | None = None) -> Path:
        p = path or config_path()
        p.parent.mkdir(parents=True, exist_ok=True)
        p.write_text(json.dumps(asdict(self), indent=2) + "\n", encoding="utf-8")
        return p

    def api_key(self) -> str | None:
        """The endpoint's key: the environment variable, else the credential store's key for this endpoint's host.
        A key stored for one host is never sent to another; 0.1's DeepSeek key (its credential entry,
        DEEPSEEK_API_KEY) counts only while the endpoint is DeepSeek's."""
        if self.api_key_env and (k := os.environ.get(self.api_key_env)):
            return k
        deepseek = is_deepseek(self.api_base)
        try:
            import keyring
            users = (key_user(self.api_base), KEYRING_LEGACY) if deepseek else (key_user(self.api_base),)
            for user in users:
                if k := keyring.get_password(KEYRING_SERVICE, user):
                    return k
        except Exception:
            pass
        return (os.environ.get(LEGACY_KEY_ENV) or None) if deepseek else None

    def chat_mode(self) -> str:
        """``claude`` or ``api``: what ``mode`` means now ("auto" picks the endpoint only when its key is set)."""
        if self.mode in ("claude", "api"):
            return self.mode
        return "api" if self.api_key() else "claude"

    def request_params(self) -> dict[str, Any]:
        """The fields every chat request carries besides the model, messages and tools."""
        params: dict[str, Any] = {"max_tokens": 600, "temperature": 0.7}
        extra = self.api_params
        if extra is None:
            extra = {"thinking": {"type": "disabled"}} if "deepseek" in self.api_base.lower() else {}
        for k, v in extra.items():
            if v is None:
                params.pop(k, None)
            else:
                params[k] = v
        return params

    def resolved_stt_path(self) -> str | None:
        if self.stt_path:
            return self.stt_path
        vo = Path(os.environ.get("LOCALAPPDATA", "")) / "VoiceOperator" / "models" / "parakeet-tdt-0.6b-v3-int8"
        if self.stt_model == "nemo-parakeet-tdt-0.6b-v3" and (vo / "encoder-model.int8.onnx").exists():
            return str(vo)
        return None


def clamp_live(changes: dict[str, Any]) -> dict[str, Any]:
    """The live settings in ``changes``, checked and kept in range (``voice_rate`` as ``+N%``)."""
    out: dict[str, Any] = {}
    for k, v in changes.items():
        if k not in LIVE_SETTINGS or v is None:
            continue
        if k == "voice_volume":
            out[k] = round(max(0.0, min(1.5, float(v))), 2)
        elif k == "voice_rate":
            pct = float(str(v).strip().rstrip("%")) if not isinstance(v, (int, float)) else float(v)
            out[k] = f"{round(max(-50.0, min(100.0, pct))):+d}%"
        elif k in ("voice_muted", "paused"):
            out[k] = v if isinstance(v, bool) else str(v).lower() in ("1", "true", "yes", "on")
        elif k == "hud_linger_s":
            out[k] = round(max(3.0, min(120.0, float(v))), 1)
    return out


def rate_pct(rate: str) -> float:
    """``+8%`` -> 8.0."""
    try:
        return float(str(rate).strip().rstrip("%"))
    except ValueError:
        return 0.0


def save_live(changes: dict[str, Any], path: Path | None = None) -> Path:
    """Writes only these live settings into the settings file (keeps whatever else is there, comments aside)."""
    p = path or config_path()
    raw: dict[str, Any] = {}
    if p.exists():
        try:
            raw = json.loads(p.read_text(encoding="utf-8-sig"))
        except ValueError:
            raw = {}
    raw.update(clamp_live(changes))
    p.parent.mkdir(parents=True, exist_ok=True)
    tmp = p.with_suffix(".json.tmp")
    tmp.write_text(json.dumps(raw, indent=2) + "\n", encoding="utf-8")
    os.replace(tmp, p)
    return p


def _host(url: str) -> str:
    from urllib.parse import urlparse
    return (urlparse(url).hostname or "").lower()


def is_deepseek(url: str) -> bool:
    host = _host(url)
    return host == "deepseek.com" or host.endswith(".deepseek.com")


def key_user(api_base: str) -> str:
    """The credential entry of an endpoint's key: one per host."""
    return f"{KEYRING_API}:{_host(api_base) or api_base}"


def store_api_key(key: str, api_base: str) -> None:
    """Keeps the key of the endpoint at ``api_base`` in the Windows Credential Manager (never in a file), for that
    host only; an empty key removes it."""
    import keyring
    from keyring.errors import PasswordDeleteError
    key = key.strip()
    if key:
        keyring.set_password(KEYRING_SERVICE, key_user(api_base), key)
    stale = [KEYRING_LEGACY] if is_deepseek(api_base) else []  # replaced by the new entry
    for user in stale if key else [key_user(api_base), *stale]:
        try:
            keyring.delete_password(KEYRING_SERVICE, user)
        except PasswordDeleteError:
            pass
