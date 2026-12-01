"""Client for the Vesper Link plugin's named pipe.

The plugin (``SE2Vesper/`` in this repo, loaded by the game) serves line-delimited JSON on ``\\\\.\\pipe\\se2-vesper-link``,
readable only by the current Windows user::

    -> {"id": 1, "method": "grids.list", "params": {"radius": 5000}}
    <- {"id": 1, "ok": true, "result": {...}}       or   {"id": 1, "ok": false, "error": "..."}

Requests that touch the game run on the game's simulation thread at the next tick; the plugin answers within about
5 s or says why not (no world loaded, game paused...).
"""

from __future__ import annotations

import itertools
import json
import os
import sys
import time
from typing import Any, Protocol

PIPE_NAME = "se2-vesper-link"
PROTOCOL_VERSION = 1


class LinkError(Exception):
    """The plugin answered with an error, or could not be reached."""


class NotConnected(LinkError):
    pass


class Transport(Protocol):
    def request(self, line: str, timeout: float) -> str: ...
    def close(self) -> None: ...


def pipe_path(name: str = PIPE_NAME) -> str:
    return rf"\\.\pipe\{name}"


class PipeTransport:
    """A connection to the named pipe (Windows)."""

    def __init__(self, name: str = PIPE_NAME, connect_timeout: float = 3.0):
        if sys.platform != "win32":
            raise NotConnected("Vesper Link talks over a Windows named pipe; run vesper on the PC that runs the game")
        path = pipe_path(name)
        deadline = time.monotonic() + connect_timeout
        while True:
            try:
                self._f = open(path, "r+b", buffering=0)
                break
            except FileNotFoundError:
                raise NotConnected(
                    "Vesper Link is not running: start the game with the plugin enabled "
                    "(`vesper link status` explains what is missing)") from None
            except OSError as e:
                # Every server instance is serving someone (ERROR_PIPE_BUSY, 231): wait a little. Python's open() goes
                # through the C runtime, which reports that as EINVAL with no winerror, so any refusal but "no such
                # pipe" is retried until the deadline.
                if time.monotonic() < deadline:
                    time.sleep(0.05)
                    continue
                raise NotConnected(f"cannot open the Vesper Link pipe (busy or refused): {e}") from None
        self._buf = b""

    def request(self, line: str, timeout: float) -> str:
        self._f.write(line.encode("utf-8") + b"\n")
        while b"\n" not in self._buf:
            chunk = self._f.read(65536)
            if not chunk:
                raise NotConnected("Vesper Link closed the connection (the game exited?)")
            self._buf += chunk
        reply, _, self._buf = self._buf.partition(b"\n")
        return reply.decode("utf-8")

    def close(self) -> None:
        try:
            self._f.close()
        except OSError:
            pass


class LinkClient:
    """Calls methods on the plugin: ``LinkClient().call("grids.list", radius=5000)``."""

    def __init__(self, transport: Transport | None = None):
        self._transport = transport
        self._ids = itertools.count(1)

    def _t(self) -> Transport:
        if self._transport is None:
            self._transport = PipeTransport(os.environ.get("SE2_VESPER_PIPE", PIPE_NAME))
        return self._transport

    def call(self, method: str, timeout: float = 30.0, **params: Any) -> Any:
        rid = next(self._ids)
        line = json.dumps({"id": rid, "method": method, "params": {k: v for k, v in params.items() if v is not None}})
        raw = self._t().request(line, timeout)
        try:
            reply = json.loads(raw)
        except json.JSONDecodeError as e:
            raise LinkError(f"bad reply from Vesper Link: {e}") from None
        if not reply.get("ok"):
            raise LinkError(reply.get("error") or "unknown error")
        return reply.get("result")

    def close(self) -> None:
        if self._transport is not None:
            self._transport.close()
            self._transport = None

    def __enter__(self) -> LinkClient:
        return self

    def __exit__(self, *exc: object) -> None:
        self.close()
