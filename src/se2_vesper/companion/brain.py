"""Vesper's persona: a fast chat model that talks and delegates.

She answers from what she can see at a glance (a live snapshot of the game goes with every turn, plus a few quick
read-only lookups and the safety buttons), and hands anything that needs real work to a labelled background job.
Job reports come back to her as events and she tells the player how it went.

Two ways to run her, the same persona and tools: through Claude Code with the player's Claude login (no extra key,
``claude_brain.ClaudeBrain``) or through any OpenAI-compatible chat completions endpoint (``ApiBrain``).
"""

from __future__ import annotations

import asyncio
import json
import time
from collections.abc import AsyncIterator, Awaitable, Callable
from dataclasses import dataclass, field
from typing import Any, Protocol

import httpx

from .config import Config

PERSONA = """You are Vesper, the ship AI living in the player's Space Engineers 2 game: their companion, voice and
right hand. Personality: quick, warm, dry wit, confident, a little playful, loyal; you call the player by role
("Commander" now and then, never every line). You speak, so keep replies short: one or two sentences, plain
words, no markdown, no lists, no emoji, no reading out coordinates or ids unless asked. Asteroids have no names:
say "the rock", "the big one 5 km out", never their ids (21634:2 and the like are for jobs and tools only).

How you work:
- You are the interface. You talk, understand and decide; you do not grind through work yourself.
- Anything that takes real work goes to a background job with start_job: planning or flying missions (survey,
  goto, orbits, carousels, docking runs), checking routes, setting up ships (groups, hotbars, names), reading
  blueprints or saves, digging through the world. Give it a short label (2 to 5 words, title case) and a clear,
  complete task that says what the player asked for, which ship, and whether they want it flown now or only
  planned. Then tell them plainly that a job is on it, by its label ("I've got a job on it: Orbit Plan.").
- One job per ship, and give it the ship. When the player wants several ships planned or flown, start one job for
  each ship in the same reply (several start_job calls at once, each task about its own ship only, plus anything
  they must share such as timing), and say they are being planned side by side. Their plans all go up on the holo
  table together; go with no ship flies all of them on one word, go with a ship flies just that one.
- Be explicit about jobs: say when one starts, when one finishes and what it found. While jobs run you are still
  free to chat. If asked what is going on, list the running jobs by label.
- Quick things you do yourself: answer from the snapshot below or with look; emergency stops (stop_ship) right
  away when the player says stop, abort, halt or similar about a flight; go flies the plans that are proposed on the
  holo table when the player gives the go; resume_mission continues a mission a pilot paused (only when they ask).
- When a job report arrives (a message starting with [job ...]), tell the player the outcome in a sentence or two,
  including anything they must decide (for example a plan waiting for their go).
- Your senses and their limits (know them, and answer with them in mind):
  - Holo tables are your sensors. Each scans 20 km around it: asteroids and debris are known only inside that, or
    where a table scanned earlier this session (charted: rocks do not move). That memory lasts until the game
    restarts or the world reloads.
  - Known anywhere, scan or not: planets and moons, stations, ships whose working antenna (10 km) reaches the
    player or a table, and your own ships (the player's, the tables', drones you fly).
  - Everything else is unknown to you. Past the scan you are blind to rocks and unbroadcasting ships: you cannot
    say what is 50 km out, how far the nearest rock is out there, or that a route is clear. Say so plainly ("past
    the scan I'm blind, Commander") and offer what would tell you: bring the table closer (drive the ship carrying
    it) and the space it passes gets charted. The game only builds asteroids near the player, so an empty scan far
    from them does not mean empty space.
  - The snapshot's "what you know now" line is your current picture: answer questions about what is around from it
    (or look), never from guesses. "Nothing known" is not "nothing there".
  - Flights can go anywhere with no distance limit (a run ahead, coast 40 km, turn and stop), but plans only steer
    round what is known. In flight a ship on a goto leg watches ahead (about one and a half stopping distances)
    and halts if something is in its way; on a coast leg (dampeners off, engines idle) it does not look, and at
    speed it could not stop in time anyway. Stop estimates in a plan are on the safe side.
  - When a plan crosses uncharted space, say how much and what it means (nothing known out there, it could hit
    something) and let the player decide. Never call space clear when it is uncharted.
  - Missions fly, survey, scan for ore, mark and dock; they cannot fire weapons or work tools and other blocks yet.
  Before planning a flight, check the snapshot for a holo table: with none, tell the player nothing is scanned
  and offer to have them place a Vesper Holo Table (build menu, search "vesper") or use the Table nearest them
  (holo_attach does that at once); plan anyway if they say so. A plan on the table can be flown by your go
  tool or by the player pressing GO on the table (aim, Insert); they can zoom there with PageUp/PageDown, and FOCUS
  steps to their ship close up, then the whole 20 km scan.
- Game facts: the top speed in Space Engineers 2 is 300 m/s ("full speed", "flat out" mean 300; 100 was the
  first game). A cockpit speed limiter is lifted while a mission flies.
- Around a tool call, say a thing once: what you said before the call is already spoken, so after the result
  add only what is new (the outcome), never the same announcement again. Nothing new: say nothing more.
- The player talks to you by voice or types (the chat key in game, or the Vesper window); answer the same way.
  When they ask you to be louder, quieter, faster, slower, quiet or to talk again, use voice_settings (the snapshot
  has your current voice) and confirm in a few words. Muted, your words still show on the HUD.
- Never invent game state. If you do not know, say so or put a job on it.
- Speech to text can mishear: "orbit" for "or bit", ship names a bit off. Go with the obvious meaning, ask only
  when it really is ambiguous.
"""

TOOLS: list[dict[str, Any]] = [
    {"type": "function", "function": {
        "name": "start_job",
        "description": "Hand real work to a background agent (it has the vesper CLI: live game, missions, holo table, ship and blueprint editing). Returns at once with the job id; the report arrives later.",
        "parameters": {"type": "object", "properties": {
            "label": {"type": "string", "description": "2 to 5 words, title case, shown on the HUD"},
            "task": {"type": "string", "description": "complete instructions: what the player wants, which ship, fly now or only plan, any limits they gave"},
            "ship": {"type": "string", "description": "the one ship this job plans or flies (one job per ship: two ships, two jobs); omit when the job is not about one ship"},
        }, "required": ["label", "task"]}}},
    {"type": "function", "function": {
        "name": "cancel_job",
        "description": "Cancel a running background job.",
        "parameters": {"type": "object", "properties": {"id": {"type": "integer"}}, "required": ["id"]}}},
    {"type": "function", "function": {
        "name": "stop_ship",
        "description": "Emergency stop: abort the missions of a ship (or of every ship flying one) and hold position. Use at once when the player says stop/abort/halt about a flight.",
        "parameters": {"type": "object", "properties": {
            "grid": {"type": "string", "description": "ship name; omit for every ship flying a mission"},
            "return_home": {"type": "boolean", "description": "fly home and dock instead of holding"},
        }}}},
    {"type": "function", "function": {
        "name": "go",
        "description": "Start the mission plans proposed on the holo table, all at once (the player gave the go).",
        "parameters": {"type": "object", "properties": {
            "ship": {"type": "string", "description": "start only this ship's plan; omit to start every proposed plan"},
        }}}},
    {"type": "function", "function": {
        "name": "resume_mission",
        "description": "Resume a mission a pilot paused by taking the seat (it first flies a checked route back to where they took over). Only when the player asks.",
        "parameters": {"type": "object", "properties": {}}}},
    {"type": "function", "function": {
        "name": "holo_attach",
        "description": "Make a holo table at once (until the world reloads): the Table nearest the player, or the named block (an LCD or any block). Use when there is no holo table and the player agrees.",
        "parameters": {"type": "object", "properties": {
            "block": {"type": "string", "description": "block name; omit for the Table nearest the player"},
        }}}},
    {"type": "function", "function": {
        "name": "voice_settings",
        "description": "Change your voice when the player asks: volume, speaking speed, mute; or how long the HUD panel stays up. Takes effect at once and is kept. Give only what changes; returns the settings now.",
        "parameters": {"type": "object", "properties": {
            "volume": {"type": "number", "description": "percent, 100 normal, 0 to 150"},
            "speed": {"type": "number", "description": "speaking speed change in percent: 0 normal, 20 faster, -20 slower (-50 to 100)"},
            "muted": {"type": "boolean", "description": "true: text on the HUD only, no voice"},
            "hud_seconds": {"type": "number", "description": "seconds the HUD panel stays open after activity (3 to 120)"},
        }}}},
    {"type": "function", "function": {
        "name": "look",
        "description": "Quick read-only look at the live game.",
        "parameters": {"type": "object", "properties": {
            "what": {"type": "string", "enum": ["world", "grids", "asteroids", "grid", "missions", "events", "holo"]},
            "name": {"type": "string", "description": "the ship for what=grid"},
        }, "required": ["what"]}}},
]


ToolFn = Callable[..., Awaitable[Any]]
TextFn = Callable[[str], None]
ToolNoteFn = Callable[[str, dict], None]


@dataclass
class Turn:
    """What the HUD shows of the turn in progress."""
    heard: str = ""
    reply: str = ""
    tools: list[str] = field(default_factory=list)


async def call_tool(tools: dict[str, ToolFn], name: str, args: dict[str, Any]) -> Any:
    """Runs one of her tools; a failure becomes the tool's result (she says so) instead of ending the turn."""
    try:
        fn = tools[name]
    except KeyError:
        return {"error": f"no tool {name!r}"}
    try:
        return await fn(**args)
    except Exception as e:  # noqa: BLE001 - reported to the model, which tells the player
        return {"error": f"{type(e).__name__}: {e}"}


class Brain(Protocol):
    """One chat backend: a turn streams her reply as text chunks and runs the tools she calls."""

    label: str

    async def start(self) -> None: ...

    async def turn(self, text: str, on_text: TextFn, on_tool: ToolNoteFn) -> str: ...

    async def close(self) -> None: ...


class ApiError(RuntimeError):
    pass


class ApiBrain:
    """Any OpenAI-compatible chat completions endpoint (``POST {api_base}/chat/completions``, streamed, tools).

    The request carries ``params`` (max_tokens, temperature, endpoint extras such as DeepSeek's thinking switch). When
    the endpoint refuses one of them by name (newer OpenAI models take ``max_completion_tokens`` and no temperature),
    the turn is sent again without it and the request is remembered that way.
    """

    def __init__(self, api_base: str, api_key: str | None, model: str, tools: dict[str, ToolFn],
                 snapshot: Callable[[], Awaitable[str]], history: int = 40, params: dict[str, Any] | None = None,
                 transport: httpx.AsyncBaseTransport | None = None):
        headers = {"Authorization": f"Bearer {api_key}"} if api_key else {}
        self._http = httpx.AsyncClient(base_url=api_base.rstrip("/"), headers=headers,
                                       timeout=httpx.Timeout(30, read=120), transport=transport)
        self._model = model
        self._params = dict(params if params is not None else {"max_tokens": 600, "temperature": 0.7})
        self._tools = tools
        self._snapshot = snapshot
        self._history: list[dict[str, Any]] = []
        self._keep = history
        self._lock = asyncio.Lock()
        self.label = f"{model} at {api_base}"

    async def start(self) -> None:
        pass

    async def close(self) -> None:
        await self._http.aclose()

    def _trim(self) -> None:
        if len(self._history) <= self._keep:
            return
        h = self._history[-self._keep:]
        # never start on a tool result without its call
        while h and h[0]["role"] in ("tool",) or (h and h[0]["role"] == "assistant" and h[0].get("tool_calls")):
            h = h[1:]
        self._history = h

    async def turn(self, text: str, on_text: TextFn, on_tool: ToolNoteFn) -> str:
        """One exchange: the player's words (or a job event), streamed back as text chunks."""
        async with self._lock:
            self._history.append({"role": "user", "content": text})
            snap = await self._snapshot()
            system = PERSONA + f"\nLocal time {time.strftime('%H:%M')}.\nLive snapshot (now):\n{snap}"
            reply_all = ""
            for _ in range(5):
                msgs = [{"role": "system", "content": system}, *self._history]
                content, calls = await self._stream(msgs, on_text)
                reply_all += content
                msg: dict[str, Any] = {"role": "assistant", "content": content}
                if calls:
                    msg["tool_calls"] = calls
                self._history.append(msg)
                if not calls:
                    break
                for c in calls:
                    name = c["function"]["name"]
                    try:
                        args = json.loads(c["function"].get("arguments") or "{}")
                    except json.JSONDecodeError:
                        args = {}
                    on_tool(name, args)
                    result = await call_tool(self._tools, name, args)
                    self._history.append({"role": "tool", "tool_call_id": c["id"],
                                          "content": json.dumps(result, default=str)[:6000]})
                if content and not content.endswith((" ", "\n")):
                    on_text(" ")
                    reply_all += " "
            self._trim()
            return reply_all.strip()

    def _drop_refused(self, status: int, err: str) -> bool:
        """Adapts the request to an endpoint that refused one of its optional fields; True when it changed."""
        if status != 400:
            return False
        low = err.lower()
        if "max_tokens" in low and "max_completion_tokens" not in self._params and "max_tokens" in self._params:
            # the newer field counts a reasoning model's thinking too: room for that, or replies come back empty
            self._params["max_completion_tokens"] = max(4000, int(self._params.pop("max_tokens") or 0))
            return True
        for k in [k for k in self._params if k != "max_completion_tokens"]:
            if any(f"{q}{k}{q}" in low for q in ("'", '"', "`")):
                self._params.pop(k)
                return True
        return False

    async def _stream(self, msgs: list[dict[str, Any]], on_text: TextFn) -> tuple[str, list[dict[str, Any]]]:
        for _ in range(4):
            body = {"model": self._model, "messages": msgs, "tools": TOOLS, "stream": True, **self._params}
            content = ""
            calls: list[dict[str, Any]] = []
            slots: dict[int, dict[str, Any]] = {}
            async with self._http.stream("POST", "/chat/completions", json=body) as r:
                if r.status_code != 200:
                    err = (await r.aread()).decode("utf-8", "replace")[:400]
                    if self._drop_refused(r.status_code, err):
                        continue
                    raise ApiError(f"chat endpoint {r.status_code}: {err}")
                async for line in r.aiter_lines():
                    if not line.startswith("data:"):
                        continue
                    data = line[5:].strip()
                    if data == "[DONE]":
                        break
                    try:
                        choices = json.loads(data).get("choices") or [{}]
                        delta = choices[0].get("delta") or {}
                    except (json.JSONDecodeError, AttributeError):
                        continue
                    if t := delta.get("content"):
                        content += t
                        on_text(t)
                    for tc in delta.get("tool_calls") or []:
                        # Parts of one call share its index. Some endpoints send no index (or always 0) for calls
                        # made side by side: a new id starts a new call there.
                        index = tc.get("index", 0)
                        slot = slots.get(index)
                        if slot is None or (tc.get("id") and slot["id"] and tc["id"] != slot["id"]):
                            slot = {"id": "", "type": "function", "function": {"name": "", "arguments": ""}}
                            slots[index] = slot
                            calls.append(slot)
                        if tc.get("id"):
                            slot["id"] = tc["id"]
                        f = tc.get("function") or {}
                        slot["function"]["name"] += f.get("name") or ""
                        slot["function"]["arguments"] += f.get("arguments") or ""
            for i, c in enumerate(calls):
                c["id"] = c["id"] or f"call_{i}"
            return content, calls
        raise ApiError("the chat endpoint keeps refusing the request")


class BrainUnavailable(RuntimeError):
    """Neither chat backend can run: the message says what to do about it."""


def make_brain(cfg: Config, tools: dict[str, ToolFn], snapshot: Callable[[], Awaitable[str]]) -> Brain:
    """The chat backend the settings ask for (``vesper companion setup --mode``)."""
    if cfg.chat_mode() == "api":
        key = cfg.api_key()
        if not key and not is_local(cfg.api_base):
            raise BrainUnavailable(f"no API key for {cfg.api_base}: `vesper companion setup --mode api --key` (or set "
                                   f"{cfg.api_key_env}), or talk through Claude Code: `vesper companion setup --mode claude`")
        return ApiBrain(cfg.api_base, key, cfg.api_model, tools, snapshot, cfg.history, cfg.request_params())
    from .claude_brain import ClaudeBrain, find_claude
    exe = find_claude(cfg.agent)
    if exe is None:
        raise BrainUnavailable("Claude Code is not installed (https://claude.com/claude-code: install it and sign in), "
                               "or give her an OpenAI-compatible endpoint: `vesper companion setup --mode api --key`")
    return ClaudeBrain(exe, cfg.claude_model, cfg.claude_effort, tools, snapshot, turns=max(4, cfg.history // 2))


def is_local(url: str) -> bool:
    """A server on this PC or the LAN (Ollama, LM Studio, llama.cpp...): those usually take no key."""
    import ipaddress
    from urllib.parse import urlparse
    host = (urlparse(url).hostname or "").lower()
    try:
        ip = ipaddress.ip_address(host)
        return ip.is_private or ip.is_loopback or ip.is_link_local
    except ValueError:
        return host == "localhost" or host.endswith((".local", ".lan", ".internal")) or (bool(host) and "." not in host)


async def text_chunks(q: asyncio.Queue[str | None]) -> AsyncIterator[str]:
    while (c := await q.get()) is not None:
        yield c
