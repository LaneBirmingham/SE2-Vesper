"""Vesper through Claude Code: the player's Claude login, no extra key.

One Claude Code session stays open for the conversation (``claude -p`` with stream-json in and out), so a turn costs
no start-up: the player's words go in as a line, her reply streams back token by token. It runs with no built-in
tools, none of the player's settings, hooks or CLAUDE.md files, and one MCP server: her own tools (start_job, look,
stop_ship...), served from this process over HTTP on 127.0.0.1 with a per-session token, so a tool call runs right
here, next to the jobs, the voice and the HUD.

The session is replaced every ``turns`` exchanges (and when it dies), with the last few exchanges passed on, so the
conversation never grows past what a quick model answers fast.
"""

from __future__ import annotations

import asyncio
import json
import os
import secrets
import shutil
import time
from collections.abc import Awaitable, Callable
from pathlib import Path
from typing import Any

from .brain import PERSONA, TOOLS, TextFn, ToolFn, ToolNoteFn, call_tool
from .config import data_dir

SERVER = "vesper"
TURN_TIMEOUT_S = 120

FRAME = """
How messages reach you here: each one starts with the live snapshot of the game at that moment (for you, never read
it out), then either "[player] ..." (what they said or typed) or a job report "[job ...]". Answer the player in your
own voice. Your tools are the mcp__vesper__* tools (start_job, look, stop_ship, go...); you have no others."""

# MCP protocol versions this server speaks (it echoes the client's when it is one of them).
PROTOCOLS = ("2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05")


def find_claude(agent: str = "claude") -> str | None:
    """The Claude Code executable: on PATH (the jobs' agent when it is a Claude Code), else where its native installer
    puts it."""
    names = [agent] if agent and Path(agent).name.lower().startswith("claude") else []
    for name in [*names, "claude"]:
        if p := shutil.which(name):
            return p
    local = Path.home() / ".local" / "bin" / ("claude.exe" if os.name == "nt" else "claude")
    return str(local) if local.exists() else None


def mcp_tools() -> list[dict[str, Any]]:
    """Her tools as MCP declares them (the same ones the API backend sends as functions)."""
    return [{"name": t["function"]["name"], "description": t["function"]["description"],
             "inputSchema": t["function"]["parameters"]} for t in TOOLS]


class ToolServer:
    """A minimal MCP server (Streamable HTTP, JSON responses, tools only) for her tools, on 127.0.0.1."""

    def __init__(self, tools: dict[str, ToolFn], on_call: Callable[[str, dict], None]):
        self._tools = tools
        self._on_call = on_call
        self.token = secrets.token_urlsafe(24)
        self._session = secrets.token_hex(16)
        self._runner = None
        self.url = ""

    async def start(self) -> str:
        from aiohttp import web
        app = web.Application()
        app.router.add_post("/mcp", self._post)
        app.router.add_get("/mcp", self._get)  # no server-to-client stream: tools only
        app.router.add_delete("/mcp", self._delete)
        self._runner = web.AppRunner(app, access_log=None)
        await self._runner.setup()
        site = web.TCPSite(self._runner, "127.0.0.1", 0)
        await site.start()
        port = site._server.sockets[0].getsockname()[1]  # type: ignore[union-attr]
        self.url = f"http://127.0.0.1:{port}/mcp"
        return self.url

    async def close(self) -> None:
        if self._runner is not None:
            await self._runner.cleanup()
            self._runner = None

    def _authorized(self, request) -> bool:
        return secrets.compare_digest(request.headers.get("Authorization", ""), f"Bearer {self.token}")

    async def _get(self, request):
        from aiohttp import web
        if not self._authorized(request):
            return web.Response(status=401)
        return web.Response(status=405, headers={"Allow": "POST, DELETE"})

    async def _delete(self, request):
        from aiohttp import web
        return web.Response(status=200 if self._authorized(request) else 401)

    async def _post(self, request):
        from aiohttp import web
        if not self._authorized(request):
            return web.Response(status=401)
        try:
            msg = await request.json()
        except ValueError:
            return web.json_response({"jsonrpc": "2.0", "id": None,
                                      "error": {"code": -32700, "message": "parse error"}}, status=400)
        batch = msg if isinstance(msg, list) else [msg]
        replies = [r for m in batch if isinstance(m, dict) and (r := await self.rpc(m)) is not None]
        if not replies:
            return web.Response(status=202)
        return web.json_response(replies if isinstance(msg, list) else replies[0],
                                 headers={"Mcp-Session-Id": self._session})

    async def rpc(self, msg: dict[str, Any]) -> dict[str, Any] | None:
        """One JSON-RPC message; None for a notification."""
        method, mid, params = msg.get("method"), msg.get("id"), msg.get("params")
        params = params if isinstance(params, dict) else {}
        if mid is None:
            return None
        if method == "initialize":
            from .. import __version__
            asked = params.get("protocolVersion")
            result: dict[str, Any] = {
                "protocolVersion": asked if asked in PROTOCOLS else PROTOCOLS[0],
                "capabilities": {"tools": {"listChanged": False}},
                "serverInfo": {"name": SERVER, "version": __version__}}
        elif method == "ping":
            result = {}
        elif method == "tools/list":
            result = {"tools": mcp_tools()}
        elif method == "tools/call":
            name, args = str(params.get("name", "")), params.get("arguments")
            args = args if isinstance(args, dict) else {}
            self._on_call(name, args)
            out = await call_tool(self._tools, name, args)
            result = {"content": [{"type": "text", "text": json.dumps(out, default=str)[:6000]}],
                      "isError": isinstance(out, dict) and "error" in out and len(out) == 1}
        else:
            return {"jsonrpc": "2.0", "id": mid, "error": {"code": -32601, "message": f"no method {method}"}}
        return {"jsonrpc": "2.0", "id": mid, "result": result}


class TurnFailed(RuntimeError):
    """Claude Code finished the turn with an error (the session is still in step and stays open)."""


class ClaudeBrain:
    """Her chat through one long-lived Claude Code session (see the module docstring)."""

    def __init__(self, exe: str | list[str], model: str, effort: str, tools: dict[str, ToolFn],
                 snapshot: Callable[[], Awaitable[str]], turns: int = 20, workdir: Path | None = None):
        self._exe = [exe] if isinstance(exe, str) else list(exe)  # the executable (or a command that runs one)
        self._model = model
        self._effort = effort
        self._snapshot = snapshot
        self._server = ToolServer(tools, self._tool_called)
        self._max_turns = turns
        self._dir = workdir or data_dir() / "persona"
        self._proc: asyncio.subprocess.Process | None = None
        self._stderr = None
        self._turns = 0
        self._fresh = True  # the next message opens a new session: it carries the recap
        self._recent: list[tuple[str, str]] = []
        self._on_tool: ToolNoteFn | None = None
        self._lock = asyncio.Lock()
        self._refresh: asyncio.Task | None = None
        self._closed = False
        pid = os.getpid()  # per process: `vesper companion ask` may run next to the companion
        self._prompt_file = self._dir / f"persona-{pid}.md"
        self._mcp_file = self._dir / f"mcp-{pid}.json"
        self.label = f"Claude Code ({model or 'its default model'})"

    def _tool_called(self, name: str, args: dict) -> None:
        if self._on_tool is not None:
            self._on_tool(name, args)

    def command(self) -> list[str]:
        """Files for the prompt and the MCP config keep the command line plain (an npm install runs claude.cmd
        through cmd.exe, which would cut a multi-line argument)."""
        cmd = [*self._exe, "-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose",
               "--include-partial-messages", "--system-prompt-file", str(self._prompt_file), "--tools", "",
               "--strict-mcp-config", "--mcp-config", str(self._mcp_file),
               "--allowedTools", f"mcp__{SERVER}", "--permission-mode", "dontAsk",
               "--setting-sources", "project", "--no-session-persistence", "--disable-slash-commands"]
        if self._model:
            cmd += ["--model", self._model]
        if self._effort:
            cmd += ["--effort", self._effort]
        return cmd

    async def start(self) -> None:
        """Checks Claude Code is signed in, opens the tool server and the session (so the first words get a quick
        answer). Raises BrainUnavailable when Claude Code cannot answer."""
        from .brain import BrainUnavailable
        if await self._signed_out():
            raise BrainUnavailable("Claude Code is not signed in: run `claude` once and log in, or give her an "
                                   "OpenAI-compatible endpoint: `vesper companion setup --mode api --key`")
        self._dir.mkdir(parents=True, exist_ok=True)
        self._prompt_file.write_text(PERSONA + FRAME, encoding="utf-8")
        url = await self._server.start()
        cfg = {"mcpServers": {SERVER: {"type": "http", "url": url,
                                       "headers": {"Authorization": f"Bearer {self._server.token}"}}}}
        self._mcp_file.write_text(json.dumps(cfg, indent=1), encoding="utf-8")
        await self._spawn()

    async def _signed_out(self) -> bool:
        """True only when Claude Code says plainly that nobody is signed in (and no API key stands in)."""
        if os.environ.get("ANTHROPIC_API_KEY"):
            return False
        try:
            p = await asyncio.create_subprocess_exec(*self._exe, "auth", "status", stdout=asyncio.subprocess.PIPE,
                                                     stderr=asyncio.subprocess.DEVNULL)
            try:
                out, _ = await asyncio.wait_for(p.communicate(), 20)
            except TimeoutError:
                await _kill_tree(p)
                return False
            return json.loads(out).get("loggedIn") is False
        except Exception:  # noqa: BLE001 - an older Claude Code, a slow start: let the session tell
            return False

    async def _spawn(self) -> None:
        await self._stop_session()
        env = dict(os.environ)
        env.pop("CLAUDECODE", None)  # a nested session would refuse to start
        env["CLAUDE_CODE_DISABLE_CLAUDE_MDS"] = "1"  # the player's own instructions are not hers
        self._stderr = (self._dir / "session.log").open("ab")
        self._proc = await asyncio.create_subprocess_exec(
            *self.command(), cwd=str(self._dir), env=env, stdin=asyncio.subprocess.PIPE,
            stdout=asyncio.subprocess.PIPE, stderr=self._stderr, limit=16 * 1024 * 1024)
        self._turns = 0
        self._fresh = True

    async def _stop_session(self) -> None:
        p, self._proc = self._proc, None
        if p is not None and p.returncode is None:
            ended = False
            try:
                assert p.stdin is not None
                p.stdin.close()
                await asyncio.wait_for(p.wait(), 3)
                ended = True
            except (TimeoutError, OSError, AssertionError):
                pass
            finally:
                if not ended:  # also when cancelled midway: never leave the session running
                    await asyncio.shield(_kill_tree(p))
        if self._stderr is not None:
            self._stderr.close()
            self._stderr = None

    def _message(self, text: str, snap: str) -> str:
        parts = []
        if self._fresh and self._recent:
            lines = [f"Player: {u[:400]}\nVesper: {v[:400]}" for u, v in self._recent]
            parts.append("Earlier in this conversation (your session was refreshed, carry on from it):\n"
                         + "\n".join(lines))
        parts.append(f"[live snapshot, local time {time.strftime('%H:%M')}]\n{snap}")
        parts.append(text if text.startswith("[job") else f"[player] {text}")
        return "\n\n".join(parts)

    async def turn(self, text: str, on_text: TextFn, on_tool: ToolNoteFn) -> str:
        async with self._lock:
            if self._closed:
                raise RuntimeError("Vesper's chat is shut down")
            if self._proc is None or self._proc.returncode is not None or self._turns >= self._max_turns:
                await self._spawn()  # gone, or due for renewal and the background renewal has not run yet
            snap = await self._snapshot()
            line = json.dumps({"type": "user", "message": {"role": "user", "content": self._message(text, snap)}})
            assert self._proc is not None and self._proc.stdin is not None
            self._on_tool = on_tool
            try:
                self._proc.stdin.write(line.encode("utf-8") + b"\n")
                await self._proc.stdin.drain()
                self._fresh = False
                async with asyncio.timeout(TURN_TIMEOUT_S):
                    reply = await self._read_turn(on_text)
            except TurnFailed:
                self._turns += 1  # the turn ended properly: the session is in step
                raise
            except TimeoutError:
                await self._stop_session()
                raise RuntimeError(f"Claude Code did not answer in {TURN_TIMEOUT_S} s") from None
            except BaseException as e:
                # Anything else (the session died, a cancel, a line over the limit) leaves the session's output out of
                # step with the turns: the next turn starts a new one, with the recap.
                await self._stop_session()
                if isinstance(e, (ConnectionError, OSError)):
                    raise RuntimeError(f"the Claude Code session stopped: {e}") from None
                raise
            finally:
                self._on_tool = None
            self._turns += 1
            self._recent = [*self._recent, (text, reply)][-6:]
            if self._turns >= self._max_turns:
                self._refresh = asyncio.get_running_loop().create_task(self._renew())  # not while she is waited on
            return reply

    async def _renew(self) -> None:
        async with self._lock:
            if self._turns >= self._max_turns and not self._closed:
                await self._spawn()

    async def _read_turn(self, on_text: TextFn) -> str:
        assert self._proc is not None and self._proc.stdout is not None
        reply = ""

        def emit(chunk: str) -> None:
            try:
                on_text(chunk)
            except Exception:  # noqa: BLE001 - the voice or HUD failing must not cut the turn off midway
                pass

        while True:
            raw = await self._proc.stdout.readline()
            if not raw:
                raise ConnectionError(f"it ended ({self._tail_log()})")
            try:
                ev = json.loads(raw)
            except json.JSONDecodeError:
                continue
            kind = ev.get("type")
            if kind == "stream_event":
                e = ev.get("event") or {}
                if e.get("type") == "content_block_start" and (e.get("content_block") or {}).get("type") == "text":
                    if reply and not reply.endswith((" ", "\n")):
                        emit(" ")
                        reply += " "
                elif e.get("type") == "content_block_delta" and (e.get("delta") or {}).get("type") == "text_delta":
                    chunk = e["delta"].get("text", "")
                    reply += chunk
                    emit(chunk)
            elif kind == "result":
                if ev.get("is_error") or ev.get("subtype") != "success":
                    raise TurnFailed(f"Claude Code: {ev.get('result') or ev.get('subtype')}")
                if not reply.strip() and (final := (ev.get("result") or "").strip()):
                    emit(final)
                    reply = final
                return reply.strip()

    def _tail_log(self) -> str:
        try:
            tail = (self._dir / "session.log").read_bytes()[-300:].decode("utf-8", "replace").strip()
            return tail.splitlines()[-1] if tail else "no output"
        except OSError:
            return "no log"

    async def close(self) -> None:
        """Ends the session (a turn in progress then fails at once) and the tool server; no turn starts after."""
        self._closed = True
        if self._refresh is not None and not self._refresh.done():
            self._refresh.cancel()
            try:
                await self._refresh
            except BaseException:  # noqa: BLE001 - cancelled or failed: either way it is over
                pass
        await self._stop_session()
        await self._server.close()
        for f in (self._prompt_file, self._mcp_file):
            f.unlink(missing_ok=True)


async def _kill_tree(p: asyncio.subprocess.Process) -> None:
    """Ends the session and whatever it started (claude.cmd runs node under cmd.exe: killing cmd alone orphans it)."""
    try:
        if os.name == "nt":
            k = await asyncio.create_subprocess_exec("taskkill", "/PID", str(p.pid), "/T", "/F",
                                                     stdout=asyncio.subprocess.DEVNULL,
                                                     stderr=asyncio.subprocess.DEVNULL)
            await k.wait()
        if p.returncode is None:
            p.kill()
    except (ProcessLookupError, OSError):
        pass
    try:
        await asyncio.wait_for(p.wait(), 5)
    except TimeoutError:
        pass
