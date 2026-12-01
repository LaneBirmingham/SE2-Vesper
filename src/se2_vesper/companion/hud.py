"""What the in-game HUD shows, pushed to Vesper Link (``hud.set``) whenever it changes (at most 20 times a second).

The plugin only draws: the state lives here. ``visible`` follows push-to-talk, replies, job changes and the pin key,
and falls back to a small indicator after ``hud_linger_s`` without activity.
"""

from __future__ import annotations

import threading
import time
from collections.abc import Callable
from dataclasses import dataclass, field
from typing import Any

from ..link.client import LinkClient, LinkError


@dataclass
class HudState:
    mode: str = "idle"  # idle | listening | transcribing | thinking | speaking | offline
    heard: str = ""  # what the player said last
    reply: str = ""  # what Vesper said last (streams in)
    note: str = ""  # a line under the reply: a tool in use, an error
    level: float = 0.0  # microphone level 0..1 while listening
    jobs: list[dict[str, Any]] = field(default_factory=list)
    pinned: bool = False
    full: bool = False  # the whole conversation over the screen (the read key)
    transcript: list[dict[str, str]] = field(default_factory=list)  # {"who": you|vesper|job, "text"}, oldest first
    active_until: float = 0.0
    ptt_key: str = "F3"
    read_key: str = "HOME"
    skip_key: str = "END"
    chat_key: str = "SCROLLLOCK"
    typed: str | None = None  # the line being typed to her (the chat key), None when closed
    jobs_fn: Callable[[], list[dict[str, Any]]] | None = None  # live job list (elapsed keeps counting)

    def payload(self) -> dict[str, Any]:
        now = time.time()
        expanded = self.full or self.pinned or self.mode != "idle" or now < self.active_until
        typing = self.typed is not None
        out: dict[str, Any] = {
            "visible": True,
            "expanded": expanded or typing,
            "mode": "typing" if typing and self.mode == "idle" else self.mode,
            "heard": (self.typed[-299:] + "▌") if typing else self.heard[-300:],
            "reply": _tail(self.reply, 380),
            "note": self.note[:120],
            "level": round(min(1.0, self.level), 3),
            "jobs": [{"id": j["id"], "label": j["label"], "state": j["state"], "activity": j["activity"][:60],
                      "elapsed": j["elapsed"]} for j in (self.jobs_fn() if self.jobs_fn else self.jobs)[-5:]],
            "hint": ("typing to Vesper  ·  Enter send  ·  Esc cancel  ·  Ctrl+V paste" if typing else
                     f"hold {self.ptt_key} to talk  ·  {self.chat_key} type  ·  {self.read_key} full text  ·  "
                     f"{self.skip_key} skip"),
            "time": round(now, 2),
        }
        if self.full:
            entries = self.transcript
            if self.reply and self.mode in ("thinking", "speaking") and (
                    not entries or entries[-1] != {"who": "vesper", "text": self.reply}):
                entries = entries + [{"who": "vesper", "text": self.reply}]  # still streaming in
            out["full"] = True
            out["transcript"] = fit(entries, TRANSCRIPT_CHARS)
        return out


TRANSCRIPT_CHARS = 6000  # under the plugin's HudModel.TranscriptChars; older lines drop off the top
TRANSCRIPT_KEEP = 30


def fit(entries: list[dict[str, str]], budget: int) -> list[dict[str, str]]:
    """The newest entries whose text fits in ``budget`` characters (the oldest one kept is cut at its start)."""
    out: list[dict[str, str]] = []
    for e in reversed(entries):
        if budget <= 0:
            break
        text = e["text"] if len(e["text"]) <= budget else "…" + e["text"][-budget:]
        out.append({"who": e["who"], "text": text})
        budget -= len(text)
    return out[::-1]


def _tail(text: str, n: int) -> str:
    """The end of a long reply (the part being spoken), cut at a word."""
    if len(text) <= n:
        return text
    cut = text[-n:]
    return "…" + cut[cut.find(" ") + 1:] if " " in cut else "…" + cut


class HudLink:
    """Sends the HUD to the game on its own thread, so a busy or closed game never blocks the conversation."""

    def __init__(self, state: HudState):
        self.state = state
        self._dirty = threading.Event()
        self._stop = threading.Event()
        self._client: LinkClient | None = None
        self.paused = False  # switched off: the HUD comes down once, then nothing is sent
        self._hidden_sent = False
        self.connected = False
        self.error = ""
        self._t = threading.Thread(target=self._run, name="vesper-hud", daemon=True)

    def start(self) -> None:
        self._t.start()

    def stop(self) -> None:
        self._stop.set()
        self._dirty.set()

    def touch(self, linger: float | None = None) -> None:
        if linger is not None:
            self.state.active_until = max(self.state.active_until, time.time() + linger)
        self._dirty.set()

    def _send(self) -> None:
        if self.paused and self._hidden_sent:
            return
        if self._client is None:
            self._client = LinkClient()
        self._client.call("hud.set", timeout=3, state={"visible": False} if self.paused else self.state.payload())
        self._hidden_sent = self.paused

    def _run(self) -> None:
        last_expanded = None
        while not self._stop.is_set():
            self._dirty.wait(timeout=1.0)
            self._dirty.clear()
            if self._stop.is_set():
                break
            expanded = self.state.payload()["expanded"]
            try:
                self._send()
                self.connected, self.error = True, ""
            except (LinkError, OSError) as e:
                self.connected, self.error = False, str(e)
                if self._client is not None:
                    self._client.close()
                    self._client = None
                self._stop.wait(2.0)
            last_expanded = expanded
            self._stop.wait(0.05)
        try:
            if self._client is not None:
                self._client.call("hud.set", timeout=2, state={"visible": False})
                self._client.close()
        except (LinkError, OSError):
            pass
        _ = last_expanded
