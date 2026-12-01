"""Push-to-talk and HUD keys, read with ``GetAsyncKeyState`` (works while the game has the focus, takes nothing from it).

Key names: letters and digits, ``F1``..``F24``, ``MOUSE4``/``MOUSE5`` (side buttons), ``CAPSLOCK``, ``TAB``,
``LALT``/``RALT``/``LCTRL``/``RCTRL``/``LSHIFT``/``RSHIFT``, ``SPACE``, ``NUMPAD0``..``NUMPAD9``, ``INSERT``, ``HOME``,
``PAGEUP``, ``PAGEDOWN``, ``END``, ``DELETE``, ``PAUSE``, ``SCROLLLOCK``, ``BACKTICK``, or a raw ``VK_0x..`` code.
A binding with ``+`` (``"LCTRL+F8"``) needs all of its keys held.
"""

from __future__ import annotations

import sys
import threading
import time
from collections.abc import Callable

_NAMED = {
    "MOUSE4": 0x05, "MOUSE5": 0x06, "XBUTTON1": 0x05, "XBUTTON2": 0x06, "MMB": 0x04, "MOUSE3": 0x04,
    "BACKSPACE": 0x08, "TAB": 0x09, "ENTER": 0x0D, "PAUSE": 0x13, "CAPSLOCK": 0x14, "ESC": 0x1B, "SPACE": 0x20,
    "PAGEUP": 0x21, "PAGEDOWN": 0x22, "END": 0x23, "HOME": 0x24, "LEFT": 0x25, "UP": 0x26, "RIGHT": 0x27,
    "DOWN": 0x28, "INSERT": 0x2D, "DELETE": 0x2E, "SCROLLLOCK": 0x91, "NUMLOCK": 0x90,
    "LSHIFT": 0xA0, "RSHIFT": 0xA1, "LCTRL": 0xA2, "RCTRL": 0xA3, "LALT": 0xA4, "RALT": 0xA5,
    "SHIFT": 0x10, "CTRL": 0x11, "ALT": 0x12, "BACKTICK": 0xC0, "TILDE": 0xC0,
    "NUMPADPLUS": 0x6B, "NUMPADMINUS": 0x6D, "NUMPADSTAR": 0x6A, "NUMPADSLASH": 0x6F,
}


def vk_code(name: str) -> int:
    n = name.strip().upper()
    if n in _NAMED:
        return _NAMED[n]
    if n.startswith("VK_0X"):
        return int(n[3:], 16)
    if len(n) == 1 and (n.isalpha() or n.isdigit()):
        return ord(n)
    if n.startswith("F") and n[1:].isdigit() and 1 <= int(n[1:]) <= 24:
        return 0x6F + int(n[1:])
    if n.startswith("NUMPAD") and n[6:].isdigit():
        return 0x60 + int(n[6:])
    raise ValueError(f"unknown key {name!r} (see `vesper companion keys`)")


def parse_binding(binding: str) -> tuple[int, ...]:
    return tuple(vk_code(k) for k in binding.split("+"))


class KeyWatcher:
    """Polls bindings at 100 Hz on a thread and calls ``on_change(name, down)`` on every press and release."""

    def __init__(self, bindings: dict[str, list[str]], on_change: Callable[[str, bool], None], poll_s: float = 0.01):
        self._bindings = {name: [parse_binding(b) for b in keys] for name, keys in bindings.items()}
        self._on_change = on_change
        self._poll = poll_s
        self._state = dict.fromkeys(self._bindings, False)
        self._stop = threading.Event()
        self._thread: threading.Thread | None = None
        if sys.platform == "win32":
            import ctypes
            self._get = ctypes.windll.user32.GetAsyncKeyState
        else:
            self._get = None

    def held(self, combo: tuple[int, ...]) -> bool:
        return self._get is not None and all(self._get(vk) & 0x8000 for vk in combo)

    def start(self) -> None:
        if self._get is None:
            return
        self._thread = threading.Thread(target=self._run, name="vesper-keys", daemon=True)
        self._thread.start()

    def stop(self) -> None:
        self._stop.set()

    def _run(self) -> None:
        while not self._stop.is_set():
            for name, combos in self._bindings.items():
                down = any(self.held(c) for c in combos)
                if down != self._state[name]:
                    self._state[name] = down
                    try:
                        self._on_change(name, down)
                    except Exception:
                        pass
            time.sleep(self._poll)
