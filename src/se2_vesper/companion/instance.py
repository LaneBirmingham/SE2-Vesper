"""One companion at a time: ``companion.pid`` in the data dir holds the running one's pid.

The launcher reads the same file to show whether Vesper is up and to start her before the game.
"""

from __future__ import annotations

import ctypes
import json
import os
import time
from pathlib import Path

from .config import data_dir


def pid_path() -> Path:
    return data_dir() / "companion.pid"


def _alive(pid: int) -> bool:
    if pid <= 0:
        return False
    if os.name != "nt":
        try:
            os.kill(pid, 0)
            return True
        except OSError:
            return False
    k32 = ctypes.windll.kernel32
    h = k32.OpenProcess(0x1000, False, pid)  # PROCESS_QUERY_LIMITED_INFORMATION
    if not h:
        return False
    try:
        code = ctypes.c_ulong()
        return bool(k32.GetExitCodeProcess(h, ctypes.byref(code))) and code.value == 259  # STILL_ACTIVE
    finally:
        k32.CloseHandle(h)


def running() -> int | None:
    """The pid of a live companion, or None."""
    try:
        pid = int(json.loads(pid_path().read_text(encoding="utf-8"))["pid"])
    except (OSError, ValueError, KeyError, TypeError):
        return None
    return pid if pid != os.getpid() and _alive(pid) else None


def settings_page() -> str | None:
    """The settings page of the companion running inside the game plugin (``settings_page.json``, written while her
    page is up), or None when there is none or the process that served it is gone."""
    try:
        info = json.loads((data_dir() / "settings_page.json").read_text(encoding="utf-8"))
        url, pid = str(info["url"]), int(info["pid"])
    except (OSError, ValueError, KeyError, TypeError):
        return None
    return url if url.startswith("http://127.0.0.1:") and _alive(pid) else None


class AlreadyRunning(RuntimeError):
    pass


class Instance:
    """Claims the pid file for this process; releases it on exit (only if still ours)."""

    def __enter__(self) -> Instance:
        if (other := running()) is not None:
            raise AlreadyRunning(f"Vesper is already running (pid {other})")
        p = pid_path()
        p.parent.mkdir(parents=True, exist_ok=True)
        p.write_text(json.dumps({"pid": os.getpid(), "started": time.time()}), encoding="utf-8")
        return self

    def __exit__(self, *exc) -> None:
        try:
            if int(json.loads(pid_path().read_text(encoding="utf-8"))["pid"]) == os.getpid():
                pid_path().unlink()
        except (OSError, ValueError, KeyError, TypeError):
            pass
