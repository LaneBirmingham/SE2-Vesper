"""Is Space Engineers 2 running, and which world does it have loaded?

World saves may only be edited while the game does not have that world loaded: a loaded world is saved again by the
game (autosave, quick save, save on exit) and that save would overwrite the edit. The game being open at the main
menu, or playing a different world, is fine.

The game writes one log per process, named after its process id::

    <data dir>/Temp/Logs/SpaceEngineers2_<yymmdd>_<hhmmss>_<ms>_<pid>.log

Lines this module relies on (WorldSessionComponent / GameAppComponent, checked on build 4.0.0.3169):

    GameAppComponent.TransitionToMainMenu() - START              leaving a world (also at startup); a save may still
                                                                  be running, the game waits for it next
    TransitionToMenu listener activated: <name>                  saves are finished, the main menu is coming up
    LoadGameAsync <scenario> save:<container> saveBackup:<backup> mods:     a world starts loading
    Loading save <container id> - version: ...                    (<container>_0 when a backup is promoted)
    [Saving] Starting autosave <container>                         autosaves name the save folder
    [Saving] Finished save <display name>: Success                 manual saves name the world
    LOADING_TIME|ApplicationExit / WriteLine Closed                shutting down

Anything the parser does not recognise counts as "unknown", which blocks edits: a missed state must never let an
edit through.
"""

from __future__ import annotations

import re
import sys
from dataclasses import dataclass, field
from pathlib import Path

from .. import paths

EXE_NAME = "SpaceEngineers2.exe"

_LEAVING = "GameAppComponent.TransitionToMainMenu() - START"
_MENU = "TransitionToMenu listener activated:"
_LOAD = re.compile(r"LoadGameAsync .*?save:(.*?) saveBackup:(.*?) mods:")
_LOADING_SAVE = re.compile(r"Loading save (.+?) - version:")
_AUTOSAVE = re.compile(r"\[Saving\] (?:Starting|Finished) autosave (.+?)(?:: \w+)?\s*$")
_SAVE_DONE = re.compile(r"\[Saving\] Finished save (.+?): \w+\s*$")
_EXIT = ("LOADING_TIME|ApplicationExit", "WriteLine Closed")


@dataclass
class GameSession:
    """What one running game process is doing, as far as its log tells."""

    pid: int | None
    log: Path | None
    state: str = "unknown"  # "starting" | "menu" | "world" | "leaving" | "exiting" | "unknown"
    worlds: set[str] = field(default_factory=set)  # folder and display names of the loaded world (lower case)
    detail: str = ""

    def has_loaded(self, names: set[str]) -> bool:
        return bool(self.worlds & {n.lower() for n in names})

    def describe(self) -> str:
        what = {
            "starting": "is starting up",
            "menu": "is at the main menu",
            "world": "has a world loaded" + (f" ({', '.join(sorted(self.worlds))})" if self.worlds else ""),
            "leaving": "is leaving a world (finishing its last save)",
            "exiting": "is shutting down",
            "unknown": "is running, but its state is unknown",
        }[self.state]
        return f"Space Engineers 2 (pid {self.pid}) {what}" + (f": {self.detail}" if self.detail else "")


def logs_dir() -> Path:
    return paths.data_dir() / "Temp" / "Logs"


def game_pids() -> list[int]:
    """Process ids of running game clients (Windows; Proton/Wine processes on Linux)."""
    return client_pids(game_processes())


def client_pids(procs: list[tuple[int, int]]) -> list[int]:
    """The game clients among ``(pid, parent pid)`` game processes.

    Started from Steam, ``SpaceEngineers2.exe`` is a launcher that starts the real client as a child process of the
    same name and stays alive without writing a log. A game process with a game child is that launcher.
    """
    parents = {ppid for _, ppid in procs}
    return [pid for pid, _ in procs if pid not in parents]


def game_processes() -> list[tuple[int, int]]:
    """``(pid, parent pid)`` of every running ``SpaceEngineers2.exe``."""
    if sys.platform == "win32":
        return _windows_processes(EXE_NAME)
    out = []
    for d in Path("/proc").glob("[0-9]*"):
        try:
            cmd = (d / "cmdline").read_bytes()
            if EXE_NAME.lower().encode() not in cmd.lower():
                continue
            stat = (d / "stat").read_text()
        except OSError:
            continue
        out.append((int(d.name), int(stat.rsplit(")", 1)[1].split()[1])))  # "pid (comm) state ppid ..."
    return out


def _windows_processes(exe: str) -> list[tuple[int, int]]:
    import ctypes
    from ctypes import wintypes

    class PROCESSENTRY32W(ctypes.Structure):
        _fields_ = [("dwSize", wintypes.DWORD), ("cntUsage", wintypes.DWORD), ("th32ProcessID", wintypes.DWORD),
                    ("th32DefaultHeapID", ctypes.c_size_t), ("th32ModuleID", wintypes.DWORD),
                    ("cntThreads", wintypes.DWORD), ("th32ParentProcessID", wintypes.DWORD),
                    ("pcPriClassBase", wintypes.LONG), ("dwFlags", wintypes.DWORD),
                    ("szExeFile", wintypes.WCHAR * 260)]

    k32 = ctypes.WinDLL("kernel32", use_last_error=True)
    k32.CreateToolhelp32Snapshot.restype = wintypes.HANDLE
    k32.CreateToolhelp32Snapshot.argtypes = [wintypes.DWORD, wintypes.DWORD]
    k32.Process32FirstW.argtypes = k32.Process32NextW.argtypes = [wintypes.HANDLE, ctypes.POINTER(PROCESSENTRY32W)]
    k32.CloseHandle.argtypes = [wintypes.HANDLE]
    snap = k32.CreateToolhelp32Snapshot(0x2, 0)  # TH32CS_SNAPPROCESS
    if snap in (None, ctypes.c_void_p(-1).value):
        raise RuntimeError(f"cannot list processes to check whether the game is running "
                           f"(error {ctypes.get_last_error()})")
    out = []
    try:
        entry = PROCESSENTRY32W()
        entry.dwSize = ctypes.sizeof(entry)
        ok = k32.Process32FirstW(snap, ctypes.byref(entry))
        while ok:
            if entry.szExeFile.lower() == exe.lower():
                out.append((entry.th32ProcessID, entry.th32ParentProcessID))
            ok = k32.Process32NextW(snap, ctypes.byref(entry))
    finally:
        k32.CloseHandle(snap)
    return out


def _main_logs(folder: Path) -> list[Path]:
    """Main game logs (not the _Mission/_Render12/_Stats side logs), newest first."""
    pat = re.compile(r"SpaceEngineers2_\d{6}_\d{6}_\d+_(\d+)\.log")
    try:
        logs = [p for p in folder.iterdir() if pat.fullmatch(p.name)]
    except OSError:
        return []
    return sorted(logs, key=lambda p: p.stat().st_mtime, reverse=True)


def log_for_pid(pid: int, folder: Path | None = None) -> Path | None:
    for p in _main_logs(folder or logs_dir()):
        if p.stem.rsplit("_", 1)[-1] == str(pid):
            return p
    return None


def parse_log(text: str) -> tuple[str, set[str]]:
    """(state, names of the loaded world) at the end of a game log."""
    state, worlds = "starting", set()
    seen_marker = False
    for line in text.splitlines():
        if _MENU in line:
            state, worlds, seen_marker = "menu", set(), True
            continue
        if _LEAVING in line:
            if state == "world":
                state = "leaving"  # keep the names: the world may still be saving
            seen_marker = True
            continue
        m = _LOAD.search(line)
        if m:
            state, seen_marker = "world", True
            worlds = {m.group(1).strip().lower()} - {""}
            continue
        if any(x in line for x in _EXIT):
            state, seen_marker = "exiting", True
            continue
        if state not in ("world", "leaving"):
            continue
        m = _LOADING_SAVE.search(line) or _AUTOSAVE.search(line) or _SAVE_DONE.search(line)
        if m:
            name = m.group(1).strip().lower()
            worlds.add(name)
            worlds.add(re.sub(r"_\d+$", "", name))  # promoted backups load as "<container>_0"
    return (state if seen_marker else "starting"), worlds


def sessions() -> list[GameSession]:
    """One entry per running game process."""
    out = []
    folder = logs_dir()
    for pid in game_pids():
        log = log_for_pid(pid, folder)
        if log is None:
            # Proton reports Linux pids while the log carries the Windows pid: fall back to the newest open log
            open_logs = [p for p in _main_logs(folder) if not _log_closed(p)]
            log = open_logs[0] if len(open_logs) == 1 else None
        if log is None:
            out.append(GameSession(pid, None, "unknown", detail=f"no log for this process in {folder}"))
            continue
        try:
            text = log.read_text(encoding="utf-8", errors="replace")
        except OSError as e:
            out.append(GameSession(pid, log, "unknown", detail=f"cannot read {log}: {e}"))
            continue
        state, worlds = parse_log(text)
        out.append(GameSession(pid, log, state, worlds))
    return out


def _log_closed(p: Path) -> bool:
    try:
        with p.open("rb") as f:
            f.seek(max(0, p.stat().st_size - 4096))
            tail = f.read().decode("utf-8", errors="replace")
    except OSError:
        return False
    return any(x in tail for x in _EXIT)


@dataclass
class GameCheck:
    ok: bool
    message: str
    sessions: list[GameSession] = field(default_factory=list)


def check_world_not_loaded(names: set[str]) -> GameCheck:
    """Is it safe to write the world known by ``names`` (folder name, display name)?"""
    try:
        running = sessions()
    except RuntimeError as e:
        return GameCheck(False, str(e))
    if not running:
        return GameCheck(True, "Space Engineers 2 is not running", running)
    for s in running:
        if s.state in ("menu", "exiting"):
            continue
        if s.state in ("world", "leaving") and s.worlds and not s.has_loaded(names):
            continue  # playing (or leaving) another world
        if s.state == "world":
            why = "this world is loaded in the game" if s.worlds else "a world is loading and vesper cannot tell which"
            return GameCheck(False, f"{s.describe()}: {why}. Exit to the main menu (or quit) first, then retry; "
                                    "the game would overwrite the edit when it saves", running)
        return GameCheck(False, f"{s.describe()}. Wait for the main menu (or quit the game), then retry", running)
    return GameCheck(True, "; ".join(s.describe() for s in running), running)


def describe_game() -> str:
    try:
        running = sessions()
    except RuntimeError as e:
        return str(e)
    return "; ".join(s.describe() for s in running) or "Space Engineers 2 is not running"


__all__ = ["GameCheck", "GameSession", "check_world_not_loaded", "client_pids", "describe_game", "game_pids",
           "game_processes", "log_for_pid", "logs_dir", "parse_log", "sessions"]
