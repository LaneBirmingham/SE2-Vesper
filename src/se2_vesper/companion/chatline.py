"""Typing to Vesper in game: a line on the HUD that takes the keyboard while it is open.

The chat key opens it. A low-level keyboard hook (``WH_KEYBOARD_LL``, installed only while the line is open) turns
key presses into text and swallows them so the game does not see them (W does not fly the ship while you type the
word "what"). Releases always reach the game, so a key held when the line opened is not left stuck down. Modifiers,
Alt combos (Alt+Tab) and the Windows keys pass through. If another window comes to the front, the line closes.

``LineEditor`` is the text logic (tested on its own); ``TypeCapture`` is the hook.
"""

from __future__ import annotations

import sys
import threading
from collections.abc import Callable

MAX_CHARS = 500

VK_BACK, VK_TAB, VK_RETURN, VK_ESCAPE = 0x08, 0x09, 0x0D, 0x1B
VK_SHIFT, VK_CONTROL, VK_MENU, VK_CAPITAL = 0x10, 0x11, 0x12, 0x14
VK_LWIN, VK_RWIN, VK_APPS = 0x5B, 0x5C, 0x5D
VK_PACKET = 0xE7
_SHIFTS = {0x10, 0xA0, 0xA1}
_CTRLS = {0x11, 0xA2, 0xA3}
_ALTS = {0x12, 0xA4, 0xA5}
_PASS = {VK_CAPITAL, VK_LWIN, VK_RWIN, VK_APPS, 0x90, 0x91}  # caps/num/scroll lock, Windows keys


class LineEditor:
    """The line being typed. ``key`` returns what happened: ``"submit"``, ``"cancel"``, ``"edit"`` or ``""``."""

    def __init__(self, close_vk: int | None = None, paste: Callable[[], str] | None = None):
        self.text = ""
        self.close_vk = close_vk
        self._paste = paste

    def key(self, vk: int, char: str = "", ctrl: bool = False) -> str:
        if vk == VK_RETURN:
            return "submit"
        if vk == VK_ESCAPE or (self.close_vk is not None and vk == self.close_vk):
            return "cancel"
        if vk == VK_BACK:
            if not self.text:
                return ""
            if ctrl:  # a word at a time
                t = self.text.rstrip()
                cut = t.rfind(" ")
                self.text = t[:cut + 1] if cut >= 0 else ""
            else:
                self.text = self.text[:-1]
            return "edit"
        if ctrl:
            if vk == ord("V") and self._paste:
                return self.insert(" ".join(self._paste().split()))
            if vk == ord("U"):  # clear the line
                self.text = ""
                return "edit"
            return ""
        if vk == VK_TAB:
            return self.insert(" ")
        return self.insert(char) if char else ""

    def insert(self, s: str) -> str:
        s = "".join(c for c in s if c >= " " and c != "\x7f")
        if not s:
            return ""
        self.text = (self.text + s)[:MAX_CHARS]
        return "edit"


def read_clipboard() -> str:
    if sys.platform != "win32":
        return ""
    import ctypes
    from ctypes import wintypes
    u32, k32 = ctypes.windll.user32, ctypes.windll.kernel32
    u32.GetClipboardData.restype = wintypes.HANDLE
    k32.GlobalLock.argtypes = [wintypes.HANDLE]
    k32.GlobalLock.restype = ctypes.c_void_p
    k32.GlobalUnlock.argtypes = [wintypes.HANDLE]
    if not u32.OpenClipboard(None):
        return ""
    try:
        h = u32.GetClipboardData(13)  # CF_UNICODETEXT
        if not h:
            return ""
        p = k32.GlobalLock(h)
        if not p:
            return ""
        try:
            return ctypes.wstring_at(p)[:MAX_CHARS]
        finally:
            k32.GlobalUnlock(h)
    finally:
        u32.CloseClipboard()


class TypeCapture:
    """Holds the keyboard for one line. ``on_event(kind, text)`` gets ``edit``/``submit``/``cancel`` from the hook
    thread (hand it on with ``call_soon_threadsafe``). ``start`` returns False when it cannot hook (not Windows)."""

    def __init__(self, on_event: Callable[[str, str], None], close_vk: int | None = None, only_tag: int | None = None):
        self.editor = LineEditor(close_vk, read_clipboard)
        self._only_tag = only_tag  # tests: take only keys injected with this dwExtraInfo, leave real typing alone
        self._on_event = on_event
        self._thread: threading.Thread | None = None
        self._tid = 0
        self._ready = threading.Event()
        self._ok = False
        self._done = False
        self._mods: set[int] = set()
        self._target = 0

    @property
    def text(self) -> str:
        return self.editor.text

    def start(self) -> bool:
        if sys.platform != "win32":
            return False
        self._thread = threading.Thread(target=self._run, name="vesper-type", daemon=True)
        self._thread.start()
        self._ready.wait(2.0)
        return self._ok

    def stop(self) -> None:
        self._done = True
        if self._tid:
            import ctypes
            ctypes.windll.user32.PostThreadMessageW(self._tid, 0x0012, 0, 0)  # WM_QUIT

    def _finish(self, kind: str) -> None:
        if self._done:
            return
        self._done = True
        self._emit(kind, self.editor.text)
        self.stop()

    def _emit(self, kind: str, text: str) -> None:
        try:
            self._on_event(kind, text)
        except Exception:
            pass

    def _run(self) -> None:
        import ctypes
        from ctypes import wintypes
        u32, k32 = ctypes.windll.user32, ctypes.windll.kernel32

        class KBD(ctypes.Structure):
            _fields_ = [("vkCode", wintypes.DWORD), ("scanCode", wintypes.DWORD), ("flags", wintypes.DWORD),
                        ("time", wintypes.DWORD), ("dwExtraInfo", ctypes.c_size_t)]

        PROC = ctypes.WINFUNCTYPE(ctypes.c_ssize_t, ctypes.c_int, wintypes.WPARAM, wintypes.LPARAM)
        u32.SetWindowsHookExW.argtypes = [ctypes.c_int, PROC, wintypes.HINSTANCE, wintypes.DWORD]
        u32.SetWindowsHookExW.restype = wintypes.HHOOK
        u32.CallNextHookEx.argtypes = [wintypes.HHOOK, ctypes.c_int, wintypes.WPARAM, wintypes.LPARAM]
        u32.CallNextHookEx.restype = ctypes.c_ssize_t
        u32.UnhookWindowsHookEx.argtypes = [wintypes.HHOOK]
        u32.GetForegroundWindow.restype = wintypes.HWND
        u32.GetKeyboardLayout.restype = wintypes.HKL
        u32.GetWindowThreadProcessId.argtypes = [wintypes.HWND, ctypes.c_void_p]
        u32.ToUnicodeEx.argtypes = [wintypes.UINT, wintypes.UINT, ctypes.c_char_p, wintypes.LPWSTR, ctypes.c_int,
                                    wintypes.UINT, wintypes.HKL]
        k32.GetModuleHandleW.restype = wintypes.HMODULE
        self._tid = k32.GetCurrentThreadId()
        self._target = u32.GetForegroundWindow() or 0
        layout = u32.GetKeyboardLayout(u32.GetWindowThreadProcessId(self._target, None)) if self._target else None
        # modifiers already down when the line opened (their releases come through the hook)
        for vk in (*_SHIFTS, *_CTRLS, *_ALTS):
            if u32.GetAsyncKeyState(vk) & 0x8000:
                self._mods.add(vk)
        buf = ctypes.create_unicode_buffer(8)

        def char_of(vk: int, scan: int) -> str:
            state = (ctypes.c_ubyte * 256)()
            if self._mods & _SHIFTS:
                state[VK_SHIFT] = 0x80
            if u32.GetKeyState(VK_CAPITAL) & 1:
                state[VK_CAPITAL] = 0x01
            if self._mods & _CTRLS and self._mods & _ALTS:  # AltGr
                state[VK_CONTROL] = state[VK_MENU] = 0x80
            n = u32.ToUnicodeEx(vk, scan, bytes(state), buf, 8, 0x4, layout)  # 0x4: leave dead-key state alone
            return buf.value[:n] if n > 0 else ""

        def proc(code: int, wparam: int, lparam: int) -> int:
            if code < 0 or self._done:
                return u32.CallNextHookEx(None, code, wparam, lparam)
            k = ctypes.cast(lparam, ctypes.POINTER(KBD)).contents
            if self._only_tag is not None and k.dwExtraInfo != self._only_tag:
                return u32.CallNextHookEx(None, code, wparam, lparam)
            vk = int(k.vkCode)
            down = wparam in (0x0100, 0x0104)  # WM_KEYDOWN, WM_SYSKEYDOWN
            if vk in _SHIFTS | _CTRLS | _ALTS:
                (self._mods.add if down else self._mods.discard)(vk)
                return u32.CallNextHookEx(None, code, wparam, lparam)
            if not down or vk in _PASS:
                return u32.CallNextHookEx(None, code, wparam, lparam)
            if self._target and u32.GetForegroundWindow() != self._target:  # Alt+Tabbed away: let go
                self._finish("cancel")
                return u32.CallNextHookEx(None, code, wparam, lparam)
            ctrl, alt = bool(self._mods & _CTRLS), bool(self._mods & _ALTS)
            if alt and not ctrl:  # Alt+Tab, Alt+F4 and friends belong to Windows
                return u32.CallNextHookEx(None, code, wparam, lparam)
            if vk == VK_PACKET:  # text sent as characters (macro keys, on-screen keyboards)
                ch = chr(k.scanCode) if 0x20 <= k.scanCode < 0xD800 else ""
            else:
                ch = "" if (ctrl and not alt) else char_of(vk, int(k.scanCode))
            r = self.editor.key(vk, ch, ctrl=ctrl and not alt)
            if r in ("submit", "cancel"):
                self._finish(r)
            elif r == "edit":
                self._emit("edit", self.editor.text)
            return 1  # the game never sees it

        cb = PROC(proc)
        hook = u32.SetWindowsHookExW(13, cb, k32.GetModuleHandleW(None), 0)  # WH_KEYBOARD_LL
        self._ok = bool(hook)
        self._ready.set()
        if not hook:
            return
        try:
            msg = wintypes.MSG()
            while not self._done and u32.GetMessageW(ctypes.byref(msg), None, 0, 0) > 0:
                u32.TranslateMessage(ctypes.byref(msg))
                u32.DispatchMessageW(ctypes.byref(msg))
        finally:
            u32.UnhookWindowsHookEx(hook)
