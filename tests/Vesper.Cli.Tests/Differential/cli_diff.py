"""Differential check: the Python vesper (``uv run vesper``) against the C# vesper.exe.

Every case runs both with the same arguments, the same stdin and the same environment: a temp folder per case holding
a fake game install, plugin folder, runtime folder, data folder and companion home (the env overrides in paths.py,
plugin.py and companion/config.py), and a named pipe that either nobody serves (the game is not running) or this
script serves with canned plugin answers (so the live, mission and holo text is compared too). It compares stdout,
stderr and the exit code byte for byte, the files each run left in its temp folder, and the requests each run sent to
the pipe. Nothing touches the real game, its install or the user's settings.

    uv run python tests/Vesper.Cli.Tests/Differential/cli_diff.py [--exe PATH] [-k TEXT] [-v] [--jobs N]

Build the exe first (dotnet build src/Vesper.Cli). Exit code 1 when an output differs that is not expected to.
"""
from __future__ import annotations

import argparse
import difflib
import json
import os
import shutil
import subprocess
import sys
import tempfile
import threading
import time
from concurrent.futures import ThreadPoolExecutor
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any, Callable

REPO = Path(__file__).resolve().parents[3]
BS = chr(92)
NOBODY = "se2-vesper-diff-nobody-listens"


def _plugin_files() -> tuple[str, ...]:
    from se2_vesper.link.plugin import PLUGIN_FILES
    return PLUGIN_FILES


# ------------------------------------------------------------------ fixtures


def _config(root: Path, extra: list[str] = ()) -> None:
    from se2_vesper.link.plugin import RUNTIMECONFIG

    game2 = root / "install" / "Game2"
    game2.mkdir(parents=True, exist_ok=True)
    (root / "install" / "GameData").mkdir(parents=True, exist_ok=True)
    dev = ";".join([f"..{BS}Game2.ContentBuilder{BS}Game2.ContentBuilder.csproj", *extra])
    cfg = {"runtimeOptions": {"tfm": "net9.0", "configProperties": {"DEV_PLUGINS": dev, "System.GC.Server": True}}}
    (game2 / RUNTIMECONFIG).write_text(json.dumps(cfg, indent=2), encoding="utf-8")


def fx_game(root: Path) -> None:
    _config(root)


def fx_deployed(root: Path) -> None:
    _config(root)
    d = root / "Deploy"
    d.mkdir(exist_ok=True)
    for f in _plugin_files():
        (d / f).write_bytes(b"MZ")


def fx_enabled(root: Path) -> None:
    fx_deployed(root)
    _config(root, [str(root / "Deploy" / "SE2Vesper.Loader.dll")])


def fx_legacy(root: Path) -> None:
    fx_deployed(root)
    old = root / "install" / "VesperLink"
    old.mkdir(parents=True)
    for f in ("VesperLink.dll", "VesperLink.Game.dll"):
        (old / f).write_bytes(b"MZ")
    (old / "link.log").write_text("old log\n", encoding="utf-8")
    _config(root, [str(old / "VesperLink.dll")])


def fx_build(root: Path) -> None:
    d = root / "build"
    d.mkdir()
    for f in _plugin_files():
        (d / f).write_bytes(b"new")


def fx_vrb(root: Path) -> None:
    from se2_vesper.vrb import load
    from se2_vesper.vrb.jsonview import to_json

    src = REPO / "tests" / "fixtures" / "blueprints" / "Grasshopper 1" / "grid.json.vrb"
    shutil.copy(src, root / "bp.vrb")
    doc = load(root / "bp.vrb")
    j = {"$root_type": doc.root_type_name, "$bundles": {b.name: ".".join(map(str, b.version)) for b in doc.bundles},
         "value": to_json(doc.model, doc.root_schema, doc.root)}
    (root / "bp.json").write_text(json.dumps(j, indent=1, ensure_ascii=False), encoding="utf-8")
    (root / "bare.json").write_text(json.dumps(j["value"]), encoding="utf-8")
    (root / "notvrb.vrb").write_bytes(b"this is not an archive")
    (root / "bad.json").write_text("{\"value\": [1, 2,", encoding="utf-8")


def fx_specs(root: Path) -> None:
    from se2_vesper.link.commands import EXAMPLE, survey_spec

    (root / "ok.json").write_text(json.dumps(EXAMPLE, indent=2), encoding="utf-8")
    (root / "broken.json").write_text(json.dumps(survey_spec("Broken")), encoding="utf-8")
    (root / "bad.json").write_text("{\"drone\": \"Scout\",\n \"steps\": [}", encoding="utf-8")
    (root / "latin1.json").write_bytes("{\"drone\": \"Sk\xf6ll\"}".encode("latin-1"))


def fx_companion(root: Path) -> None:
    (root / "home").mkdir(exist_ok=True)
    (root / "home" / "companion.json").write_text(json.dumps({"ptt": ["F8"], "voice": "off", "paused": True}), encoding="utf-8")


def fx_startmenu(root: Path) -> None:
    (root / "appdata" / "Microsoft" / "Windows" / "Start Menu" / "Programs").mkdir(parents=True)


def fx_logs(root: Path) -> None:
    (root / "data" / "Temp" / "Logs").mkdir(parents=True)


FIXTURES: dict[str, Callable[[Path], None]] = {
    "game": fx_game, "deployed": fx_deployed, "enabled": fx_enabled, "legacy": fx_legacy, "build": fx_build,
    "vrb": fx_vrb, "specs": fx_specs, "companion": fx_companion, "logs": fx_logs, "startmenu": fx_startmenu,
}


# ------------------------------------------------------------------ canned plugin answers


@dataclass
class Err:
    message: str


def _status(mid: str, state: str, **kw: Any) -> dict[str, Any]:
    m = {"id": mid, "name": "Ore survey (nearest asteroid)", "drone": "Scout", "state": state, "step": 2, "step_count": 4,
         "activity": "survey asteroid-1", "elapsed": 431.6, "speed": 19.96, "battery": 0.625, "hydrogen": None,
         "distance_home": 1530.5, "finds": 3, "ores": {"Iron": 2, "Nickel": 1}}
    m.update(kw)
    return m


LINK_STATUS = {
    "version": "0.2.1", "world_loaded": True, "world": "Test World", "simulating": True,
    "bindings": {"grids": "ok", "holo": "ok (2 patches)", "hud": "off: no screen"},
    "missions": [{"id": "m1", "state": "running", "activity": "survey asteroid-1", "progress": "4/12 waypoints"},
                 {"id": "m0", "state": "completed", "activity": None, "progress": None}],
    "perf": {"tick": {"count": 600, "avg_ms": 0.0214, "max_ms": 3.25, "over2_ms": 1, "over8_ms": 0},
             "holo.frame": {"count": 590, "avg_ms": 0.5, "max_ms": 12.125, "over2_ms": 30, "over8_ms": 2},
             "hud.frame": {"count": 590, "avg_ms": 0.0125, "max_ms": 0.5, "over2_ms": 0, "over8_ms": 0}},
    "gc": {"gen0": 4, "gen1": 1, "gen2": 1, "pause_ms": 12.5, "max_pause_ms": 6.1},
    "features": {"holo": False, "hud": True},
    "pace": {"frame": {"beats": 590, "per_second": 59.25, "avg_ms": 16.875, "max_ms": 140.05, "over50_ms": 3, "over100_ms": 1},
             "tick": {"beats": 600, "per_second": 60.0, "avg_ms": 16.666, "max_ms": 33.35, "over50_ms": 0, "over100_ms": 0}},
}

GRID = {
    "ship": {"id": "144115188075855873", "name": "Scout", "position": [10.5, -20.5, 30.49], "orientation": [0, 0, 0, 1],
             "linear_velocity": [3, 4, 0], "angular_velocity": [0, 0, 0], "mass": 8000.5, "piloted": True,
             "max_thrust": {"positive": [6e4, 9e4, 6e4], "negative": [6e4, 6e4, 1.2e5]}, "max_torque": 4e5,
             "dampeners": True, "battery": 0.805, "hydrogen": 0.5, "radius": 6, "block_count": 60, "speed_limit": 100},
    "max_speed": 500,
    "connectors": [{"id": "1", "name": "Connector", "status": "connected", "other_grid_id": "2"},
                   {"id": "4", "name": "Connector 2", "status": "unconnected"}],
    "ore_detectors": [{"id": "3", "name": "Ore Detector", "range": 350, "working": True},
                      {"id": "5", "name": "Ore Detector 2", "range": 150.5, "working": False}],
}


def _check(params: dict[str, Any]) -> Any:
    spec = params.get("spec") or {}
    if spec.get("drone") == "Broken":
        return {"ok": False, "errors": ["step 2 (survey): Broken has no ore detector"], "warnings": [], "steps": [], "drone": "Broken"}
    return {"ok": True, "errors": [], "warnings": ["the mission does not end docked", "battery is low (40%)"],
            "drone": spec.get("drone", "?"), "home": "dock Base/Dock", "scan": "Holo Table on Base", "uncharted": 2550,
            "steps": [{"step": 1, "kind": "undock", "summary": "unlock and back out 16 m", "distance": 16, "seconds": 8.4},
                      {"step": 2, "kind": "survey", "summary": "survey asteroid-1: 12 waypoints", "distance": 5400.5,
                       "seconds": 400, "waypoints": 12},
                      {"step": 3, "kind": "return_home", "summary": "fly home", "distance": 0, "seconds": 5500},
                      {"step": 4, "kind": "dock", "summary": "dock at Base/Dock"}],
            "distance": 5416.5, "seconds": 6000}


def _mission_status(params: dict[str, Any]) -> Any:
    mid = params.get("id")
    if mid is None:
        return {"missions": [_status("m1", "running", progress="4/12 waypoints"),
                             _status("m0", "completed", reason="docked", activity=None, last_event={"message": "docked at Base"})]}
    if mid == "missing":
        return Err("no mission 'missing'")
    return _status(mid, "completed", reason="docked", ores={}, last_event={"message": "docked at Base"})


def _events(params: dict[str, Any]) -> Any:
    if params.get("since", 0) > 50:
        return {"events": []}
    return {"events": [{"time": 1.25, "level": "info", "message": "undocked"},
                       {"utc": "2026-11-23T19:00:40.476Z", "level": "warning", "message": "battery low"},
                       {"time": 12, "level": "error", "message": "lost sight of Base ü"},
                       {"utc": "short", "message": "no level"}]}


def _holo_clear(params: dict[str, Any]) -> Any:
    return {None: {"cleared": True, "count": 2}, "Scout": {"cleared": False}, "One": {"cleared": True}}.get(params.get("drone"), {"cleared": False, "count": 0})


def _holo_focus(params: dict[str, Any]) -> Any:
    if params.get("target") == "auto":
        return {"focus": "auto"}
    return {"label": params.get("target") or "a position", "radius": params.get("radius", 2500.0)}


def _holo_style(params: dict[str, Any]) -> Any:
    style = {"width": 1.0, "opacity": 0.8, "flicker": 0.1, "label_scale": 1, "scan_period": 4.5, "radius": None,
             "labels": True, "scan": False, "xray": False}
    if params.pop("reset", False):
        return style
    style.update(params)
    return style


ANSWERS: dict[str, Any] = {
    "link.status": LINK_STATUS,
    "link.features": lambda p: {k: v for k, v in p.items()},
    "world.info": {"name": "Test World", "time": 1234.5, "player_position": [1.5, -2.5, 1000.49], "player_grid_name": "Scout",
                   "max_speed": 300},
    "grids.list": lambda p: {"count": 0, "grids": []} if p.get("radius", 0) < 100 else {"count": 3, "grids": [
        {"name": "Scout", "id": "1441", "distance": 12.5, "blocks": 60, "is_static": False, "piloted": True, "controlled": True,
         "speed": 0.05, "known_by": "Holo Table"},
        {"name": "Base", "id": "2", "distance": 250.0, "is_static": True, "speed": 0},
        {"name": "Drone ü", "id": "3", "distance": 1e4, "blocks": 12, "speed": 15.25, "known_by": None}]},
    "grid.info": lambda p: GRID if p.get("grid") != "Nowhere" else Err("no grid 'Nowhere'"),
    "asteroids.list": lambda p: {"asteroids": [] if p.get("radius", 0) < 100 else [
        {"name": None, "id": "asteroid-1", "kind": "asteroid", "radius": 512.4, "surface_distance": 1500.5,
         "center": [1000, 2000, -3000.5], "known_by": "Holo Table"},
        {"name": "Earthlike", "id": "planet-1", "kind": "planet", "radius": 60000, "surface_distance": 30000, "center": [0, 0, 0]}],
        "scan": {"range": 20000, "tables": 1, "charted": 2}},
    "ore.detect": {"grid": "Scout", "count": 2, "note": "scanning for 60 s",
                   "deposits": [{"ore": "Iron", "distance": 120.4, "center": [1, 2, 3]},
                                {"ore": "Platinum", "distance": 1500, "center": [4.5, 5.5, 6.5]}]},
    "marker.add": {"ok": True},
    "drone.stop": lambda p: {"missions": ["m1", "m2"]} if p.get("grid") == "Scout" else {"missions": []},
    "link.ping": lambda p: {"pong": True, "params": p},
    "mission.check": _check,
    "mission.start": lambda p: _status("m2", "starting", activity="undock", step=1, elapsed=0, speed=0, finds=0, ores=None),
    "mission.status": _mission_status,
    "mission.abort": lambda p: _status(p.get("id") or "m1", "aborted", reason="aborted by the player", activity=None),
    "mission.resume": lambda p: _status(p.get("id") or "m1", "running", progress="5/12 waypoints", reason="resumed"),
    "mission.events": _events,
    "mission.finds": {"id": "m1", "state": "running", "count": 2, "finds": [
        {"number": 1, "ore": "Iron", "center": [1, 2, 3], "detections": 4},
        {"number": 12, "ore": "Gold", "center": [-1.5, 2.5, 3.5], "detections": 1}]},
    # the second wait fails, so `mission watch --all` (which only Ctrl+C stops) ends the same way in both
    "events.wait": lambda p: Err("the game exited") if p.get("since") == 5 else {"last": 5, "events": [
        {"mission": "m1", "time": 3.0, "level": "info", "message": "survey started"},
        {"mission": None, "time": 4.0, "level": "info", "message": "link event"},
        {"mission": "m9", "time": 4.5, "level": "info", "message": "another mission"}]},
    "holo.status": {"tables": [
        {"name": "Holo Table", "grid": "Base", "on_table": True, "screen": True, "radius": 1.25, "range": 2500, "lines": 812,
         "summary": "3 asteroids, 2 grids, 1 plan"},
        {"name": "Table 2", "grid": "Base", "on_table": False, "radius": 2, "range": 12345.6, "lines": 0, "summary": "idle"}],
        "proposals": [{"name": "Ore survey", "drone": "Scout", "ok": False, "distance": 5416.5, "seconds": 408}],
        "focus": {"label": "asteroid-1", "radius": 2500.5},
        "render": {"binding": "ok", "frames": 1200, "last_frame_age_s": 0.25, "last_frame_lines": 812, "error": "late"},
        "compose_error": "boom"},
    "holo.attach": {"attached": {"name": "Table", "type": "Table_1x1", "grid_name": "Base", "distance": 2.345},
                    "note": "a holo table until the world reloads"},
    "blocks.near": lambda p: {"blocks": [] if p.get("limit") == 0 else [
        {"name": "Table", "type": "Table_Large_1x1", "grid_name": "Base", "distance": 1.25, "is_table": True},
        {"name": "LCD é", "type": "LCDPanel", "grid_name": "Base", "distance": 3.0}]},
    "holo.detach": {"detached": ["Table", "Holo Table"]},
    "holo.clear": _holo_clear,
    "holo.focus": _holo_focus,
    "holo.style": _holo_style,
}

ERRORS: dict[str, Any] = {m: Err("no world loaded") for m in ANSWERS}
OLD_PLUGIN: dict[str, Any] = {**ANSWERS, "link.features": Err("unknown method \"link.features\"")}
EMPTY: dict[str, Any] = {**ANSWERS, "holo.status": {}, "link.status": {"version": "0.1.0", "world_loaded": False},
                         "mission.status": {"missions": []}, "grid.info": {"ship": {**GRID["ship"], "mass": 0}}}


class FakePlugin:
    """Serves the plugin's pipe protocol (a JSON request per line, a JSON reply per line) from an answer table."""

    def __init__(self, name: str, answers: dict[str, Any]):
        self.path = BS * 2 + "." + BS + "pipe" + BS + name
        self.answers = answers
        self.requests: list[Any] = []
        self._stop = threading.Event()
        self._thread = threading.Thread(target=self._serve, daemon=True)
        self._ready = threading.Event()
        self._thread.start()
        self._ready.wait(5)

    def _instance(self) -> int:
        import _winapi
        return _winapi.CreateNamedPipe(self.path, _winapi.PIPE_ACCESS_DUPLEX, _winapi.PIPE_WAIT,
                                       _winapi.PIPE_UNLIMITED_INSTANCES, 65536, 65536, 0, _winapi.NULL)

    def _serve(self) -> None:
        import _winapi
        h = self._instance()
        self._ready.set()
        while True:
            try:
                _winapi.ConnectNamedPipe(h, False)
            except OSError as e:
                if e.winerror != 535:  # ERROR_PIPE_CONNECTED: the client was quicker than us
                    raise
            # the next instance exists before this one is handed off, so a client never finds no pipe at all
            nxt = self._instance()
            if self._stop.is_set():
                _winapi.CloseHandle(h)
                _winapi.CloseHandle(nxt)
                return
            threading.Thread(target=self._handle, args=(h,), daemon=True).start()
            h = nxt

    def _handle(self, h: int) -> None:
        import _winapi
        buf = b""
        try:
            while True:
                while b"\n" not in buf:
                    chunk, _ = _winapi.ReadFile(h, 65536)
                    if not chunk:
                        return
                    buf += chunk
                line, _, buf = buf.partition(b"\n")
                req = json.loads(line)
                self.requests.append({k: v for k, v in req.items() if k != "id"})
                a = self.answers.get(req["method"], Err(f"unknown method \"{req['method']}\""))
                if callable(a):
                    a = a(dict(req.get("params") or {}))
                reply = {"id": req.get("id"), "ok": False, "error": a.message} if isinstance(a, Err) else \
                    {"id": req.get("id"), "ok": True, "result": a}
                _winapi.WriteFile(h, json.dumps(reply).encode("utf-8") + b"\n")
        except OSError:
            return
        finally:
            _winapi.CloseHandle(h)

    def close(self) -> None:
        self._stop.set()
        try:
            open(self.path, "r+b", buffering=0).close()  # wakes the waiting ConnectNamedPipe
        except OSError:
            pass
        self._thread.join(5)


# ------------------------------------------------------------------ cases


@dataclass
class Case:
    args: list[str]
    fixtures: tuple[str, ...] = ()
    answers: dict[str, Any] | None = None  # None: nobody serves the pipe
    stdin: str | None = None
    expect: str | None = None  # why the two differ on purpose
    env: dict[str, str | None] = field(default_factory=dict)

    @property
    def name(self) -> str:
        extra = f" [{','.join(self.fixtures)}]" if self.fixtures else ""
        pipe = "" if self.answers is None else " (pipe)"
        cols = f" COLUMNS={self.env['COLUMNS']}" if "COLUMNS" in self.env else ""
        return " ".join(self.args) + extra + pipe + cols


def parser_paths() -> list[list[str]]:
    """Every parser of the Python CLI: [], ["link"], ["link", "status"]..."""
    import argparse as ap
    from se2_vesper.cli import build_parser

    out: list[list[str]] = []

    def walk(p: ap.ArgumentParser, path: list[str]) -> None:
        out.append(path)
        for a in p._actions:
            if isinstance(a, ap._SubParsersAction):
                for name, sp in a.choices.items():
                    walk(sp, path + [name])

    walk(build_parser(), [])
    return out


BLUEPRINT_COMMANDS = {"blueprints", "worlds", "ships", "info", "blocks", "actions", "groups", "validate", "suggest", "apply",
                      "group", "toolbar", "rename", "rename-grid", "rename-blueprint", "backups", "restore", "catalog",
                      "spec-help"}
NOT_WIRED = "the blueprint layer is not ported yet (WP3b): the C# stub says so"


def cases() -> list[Case]:
    c: list[Case] = []
    # help for every parser, at the default width and two others
    for path in parser_paths():
        expect = None
        if path in (["companion", "setup"], ["companion", "run"]):
            expect = "--voice help names the Kokoro voices (edge-tts is not part of the C# companion)"
        c.append(Case(path + ["-h"], expect=expect))
    for cols in ("40", "132"):
        for path in ([], ["mission", "survey"], ["holo", "style"], ["toolbar", "set"], ["perf"], ["link", "install"]):
            c.append(Case(path + ["--help"], env={"COLUMNS": cols}))
    c.append(Case(["mission", "-h"], env={"COLUMNS": None}))
    c.append(Case(["--version"], expect="the C# build is 0.3.0"))

    # parse errors
    for args in ([], ["bogus"], ["live"], ["link"], ["mission"], ["companion"], ["vrb"], ["toolbar"], ["group"],
                 ["live", "mark", "Base", "1", "x", "3"], ["live", "grids", "--radius", "abc"], ["holo", "blocks", "--limit", "2.5"],
                 ["mission", "status", "a", "b"], ["perf", "maybe"], ["install-skill", "--agent", "vim"], ["link", "install", "--from"],
                 ["--json"], ["holo", "style", "--s", "on"], ["holo", "style", "--labels", "maybe"], ["companion", "setup", "--mode", "x"],
                 ["vrb", "dump"], ["vrb", "pack", "a"], ["toolbar", "set"], ["toolbar", "set", "x", "--slot", "abc"], ["apply"],
                 ["group", "add"], ["info", "-x"], ["rename", "a"], ["mission", "survey"], ["companion", "ask"],
                 ["live", "mark", "--description"], ["mission", "events", "--since", "1.5"], ["holo", "focus"],
                 ["live", "ore", "Scout", "--seconds", "nan", "--seconds"], ["-h", "bogus"], ["link", "status", "extra"],
                 ["mission", "--json", "status", "--bogus"], ["perf", "on", "--every"]):
        c.append(Case(args))

    # the blueprint commands parse like Python's but are not wired yet
    for args in (["blueprints"], ["worlds"], ["info", "x"], ["--json", "catalog"], ["spec-help"]):
        c.append(Case(args, expect=NOT_WIRED))

    # no game: the pipe is not there
    no_game = [
        ["link", "status"], ["live", "status"], ["live", "world"], ["live", "grids"], ["live", "grids", "--near", "1 2 3"],
        ["live", "grid", "Scout"], ["live", "asteroids"], ["live", "ore", "Scout"], ["live", "mark", "Base", "1", "-2", "3e3"],
        ["live", "stop", "Scout"], ["live", "call", "link.ping"], ["live", "call", "link.ping", "{bad"],
        ["live", "call", "link.ping", "[1, 2"], ["mission", "status"], ["mission", "status", "m1"], ["mission", "abort"],
        ["mission", "resume"], ["mission", "events"], ["mission", "finds"], ["mission", "watch"], ["mission", "survey", "Scout"],
        ["holo", "status"], ["holo", "attach"], ["holo", "blocks"], ["holo", "detach"], ["holo", "clear"], ["holo", "focus", "auto"],
        ["holo", "style"], ["perf"], ["perf", "status"],
    ]
    for args in no_game:
        c.append(Case(args, ("game",)))
        c.append(Case(["--json", *args], ("game",)))
    c.append(Case(["perf", "on"], ("game", "companion")))
    c.append(Case(["perf", "off", "hud", "VOICE"], ("game", "companion")))
    c.append(Case(["perf", "on", "holo", "lasers"]))
    c.append(Case(["--json", "perf", "off"], ("game",)))
    c.append(Case(["perf", "status"], ("game", "companion")))

    # spec files (read before connecting)
    for args in (["mission", "check", "missing.json"], ["mission", "check", "bad.json"], ["mission", "start", "bad.json"],
                 ["mission", "check", "latin1.json"], ["mission", "check", "-"], ["--json", "mission", "check", "bad.json"]):
        c.append(Case(args, ("specs",), stdin="{\"drone\": 1" if "-" in args else None))
    c.append(Case(["mission", "check", "-"], ("specs",), stdin=""))
    c.append(Case(["mission", "help"]))
    c.append(Case(["--json", "mission", "help"]))
    c.append(Case(["mission", "example"]))
    c.append(Case(["mission", "example", "-o", "ex.json"]))
    c.append(Case(["--json", "mission", "example", "--output", "ex.json"]))
    c.append(Case(["mission", "example", "-o", "nofolder/ex.json"]))
    c.append(Case(["mission", "survey", "Scout", "-o", "survey.json", "--cap", "90", "--max-speed", "35"]))

    # the game: install, enable, disable, autoload against the temp folders
    link = [
        (["link", "status"], ()), (["link", "status"], ("game",)), (["link", "status"], ("deployed",)),
        (["link", "status"], ("enabled",)), (["link", "status"], ("legacy",)), (["--json", "link", "status"], ("enabled",)),
        (["link", "install", "--from-dir", "build"], ("game", "build")),
        (["link", "install", "--from-dir", "build", "--no-enable"], ("game", "build")),
        (["--json", "link", "install", "--from-dir", "build"], ("legacy", "build")),
        (["link", "install", "--from-dir", "nothing"], ("game",)),
        (["link", "install", "--from-dir", "build"], ("build",)),
        (["link", "enable"], ("deployed",)), (["link", "enable"], ("enabled",)), (["link", "enable"], ("game",)),
        (["link", "enable"], ("legacy",)), (["link", "enable"], ()),
        (["link", "disable"], ("enabled",)), (["link", "disable"], ("deployed",)), (["link", "disable", "--soft"], ("enabled",)),
        (["--json", "link", "disable"], ("legacy",)),
        (["link", "uninstall"], ("enabled",)), (["link", "uninstall"], ("legacy",)), (["link", "uninstall"], ("game",)),
        (["--json", "link", "uninstall"], ("deployed",)),
        (["link", "autoload"], ()), (["--json", "link", "autoload"], ("game",)),
        (["link", "check", "--dir", "empty"], ("game",)), (["--json", "link", "check", "--dir", "empty"], ("game",)),
        (["game"], ("logs",)), (["--json", "game"], ("logs",)),
    ]
    for args, fx in link:
        c.append(Case(args, fx))

    # vrb
    for args in (["vrb", "dump", "bp.vrb"], ["vrb", "dump", "bp.vrb", "-o", "out.json"], ["vrb", "dump", "missing.vrb"],
                 ["vrb", "dump", "notvrb.vrb"], ["vrb", "pack", "bp.vrb", "bp.json", "out.vrb"],
                 ["vrb", "pack", "bp.vrb", "bare.json", "out.vrb"], ["--json", "vrb", "pack", "bp.vrb", "bp.json", "out.vrb"],
                 ["vrb", "pack", "bp.vrb", "bad.json", "out.vrb"], ["vrb", "pack", "bp.vrb", "missing.json", "out.vrb"],
                 ["--json", "vrb", "dump", "notvrb.vrb"]):
        c.append(Case(args, ("vrb",)))

    # skill and companion settings
    c.append(Case(["install-skill", "--dir", "skills"], expect="SKILL.md's command note names vesper.exe, not uv run"))
    c.append(Case(["--json", "install-skill", "--dir", "skills"], expect="SKILL.md's command note names vesper.exe, not uv run"))
    c.append(Case(["companion", "keys"]))
    c.append(Case(["--json", "companion", "keys"]))
    for args in (["companion", "setup"], ["companion", "setup", "--json"], ["--json", "companion", "setup"],
                 ["companion", "setup", "--mode", "api", "--api-base", "https://api.example.invalid/v1", "--api-model", "m1"],
                 ["companion", "setup", "--mode", "api", "--api-base", "http://localhost:11434/v1", "--api-model", "llama"],
                 ["companion", "setup", "--ptt", "F8, MOUSE5", "--hud", "F9", "--read", "F10", "--skip", "F11", "--chat", "F12"],
                 ["companion", "setup", "--ptt", "NOTAKEY"], ["companion", "setup", "--claude-model", " sonnet "],
                 ["companion", "setup", "--voice", "off"], ["companion", "setup", "--mic", ""]):
        c.append(Case(args, ("companion",)))
        c.append(Case(args))
    c.append(Case(["companion", "voices"], expect="lists the Kokoro voices (edge-tts dropped)"))
    # `companion window` without a live page opens Python's own window (a GUI that waits): only the shortcut is
    # compared, into a temp Start menu (the .lnk points at pythonw in one, vesper.exe in the other)
    c.append(Case(["companion", "window", "--shortcut"], ("startmenu",), env={"APPDATA": "{root}/appdata"},
                  expect="the shortcut targets vesper.exe companion window, not pythonw -m se2_vesper"))

    # canned plugin answers
    live = [
        ["link", "status"], ["live", "status"], ["live", "world"], ["live", "grids"], ["live", "grids", "--radius", "50"],
        ["live", "grids", "--near", "1, 2, 3", "--ships-only", "--include-unknown"], ["live", "grids", "--near", "Base"],
        ["live", "grid", "Scout"], ["live", "grid", "Nowhere"], ["live", "asteroids"], ["live", "asteroids", "--include-unknown"],
        ["live", "asteroids", "--radius", "5"], ["live", "ore", "Scout", "--seconds", "5"], ["live", "mark", "Home", "1", "-2.5", "3e3", "--description", "d"],
        ["live", "stop", "Scout"], ["live", "stop", "Other"], ["live", "call", "link.ping", "{\"a\": [1, 2.5, null, \"ü\"]}"],
        ["live", "call", "nope.method"], ["live", "call", "link.ping", "[1]"],
        ["mission", "status"], ["mission", "status", "m1"], ["mission", "status", "missing"], ["mission", "abort"],
        ["mission", "abort", "m3", "--return"], ["mission", "resume", "m1"], ["mission", "events"], ["mission", "events", "m1", "--since", "99"],
        ["mission", "finds"], ["mission", "watch"], ["mission", "watch", "m1", "--poll", "1"], ["mission", "watch", "--all"],
        ["mission", "survey", "Scout"], ["mission", "survey", "Scout", "--start", "--asteroid", "asteroid-7", "--standoff", "50",
                                         "--dwell", "1", "--max-waypoints", "8", "--speed", "15"],
        ["mission", "survey", "Broken", "--start"], ["mission", "check", "ok.json"], ["mission", "check", "broken.json"],
        ["mission", "start", "ok.json"], ["mission", "start", "ok.json", "--skip-check"], ["mission", "check", "-"],
        ["holo", "status"], ["holo", "attach", "Table", "--radius", "5"], ["holo", "blocks"], ["holo", "blocks", "--limit", "0"],
        ["holo", "detach"], ["holo", "clear"], ["holo", "clear", "--drone", "Scout"], ["holo", "clear", "--drone", "One"],
        ["holo", "clear", "--drone", "Zero"], ["holo", "focus", "auto"], ["holo", "focus", "asteroid-1", "--radius", "800"],
        ["holo", "focus", "1,", "-2,", "3"], ["holo", "focus", "Base", "Station"], ["holo", "style"],
        ["holo", "style", "--width", "2", "--labels", "off", "--xray", "on", "--scan-period", "3"], ["holo", "style", "--reset"],
        ["perf"], ["perf", "off", "holo"], ["perf", "on", "all"],
    ]
    for args in live:
        stdin = json.dumps({"drone": "Scout", "steps": [{"do": "undock"}]}) if args[-1] == "-" else None
        fx = ("game", "specs", "enabled", "companion")
        expect = "Python crashes with a TypeError traceback; C# says the params must be an object" if args[-1] == "[1]" else None
        c.append(Case(args, fx, ANSWERS, stdin=stdin, expect=expect))
        c.append(Case(["--json", *args], fx, ANSWERS, stdin=stdin, expect=expect))
    for args in (["live", "world"], ["mission", "status"], ["holo", "focus", "auto"], ["mission", "survey", "Scout"], ["link", "status"],
                 ["perf"]):
        c.append(Case(args, ("game",), ERRORS))
        c.append(Case(["--json", *args], ("game",), ERRORS))
    for args in (["perf", "off"], ["perf", "on", "hud"], ["--json", "perf", "off", "holo", "voice"]):
        c.append(Case(args, ("game", "companion"), OLD_PLUGIN))
    for args in (["holo", "status"], ["link", "status"], ["live", "status"], ["mission", "watch"], ["mission", "status"],
                 ["live", "grid", "Scout"], ["perf"]):
        c.append(Case(args, ("game",), EMPTY))
    return c


# ------------------------------------------------------------------ running


@dataclass
class Run:
    code: int
    out: bytes
    err: bytes
    files: dict[str, bytes]
    requests: list[Any]


def snapshot(root: Path) -> dict[str, bytes]:
    return {p.relative_to(root).as_posix(): p.read_bytes() for p in sorted(root.rglob("*")) if p.is_file()}


def run_one(case: Case, cmd: list[str], root: Path, pipe: str) -> Run:
    if root.exists():
        shutil.rmtree(root)
    root.mkdir(parents=True)
    for f in case.fixtures:
        FIXTURES[f](root)
    env = dict(os.environ)
    env.update({
        "SE2_INSTALL_DIR": str(root / "install"), "SE2_DATA_DIR": str(root / "data"), "SE2_VESPER_LINK": str(root / "runtime"),
        "SE2_VESPER_PLUGIN": str(root / "Deploy"), "SE2_VESPER_CACHE": str(root / "cache"), "SE2_VESPER_HOME": str(root / "home"),
        "SE2_VESPER_PIPE": pipe, "COLUMNS": "80",
    })
    for k in ("PYTHONIOENCODING", "PYTHONUTF8", "VIRTUAL_ENV"):
        env.pop(k, None)
    for k, v in case.env.items():
        if v is None:
            env.pop(k, None)
        else:
            env[k] = v.replace("{root}", str(root))
    server = FakePlugin(pipe, case.answers) if case.answers is not None else None
    try:
        p = subprocess.Popen(cmd + case.args, cwd=root, env=env, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                             stderr=subprocess.PIPE)
        try:
            out, err = p.communicate(case.stdin.encode("utf-8") if case.stdin is not None else b"", timeout=90)
            code = p.returncode
        except subprocess.TimeoutExpired:
            # uv runs python as a child that would keep the pipes open: end the whole tree
            subprocess.run(["taskkill", "/T", "/F", "/PID", str(p.pid)], capture_output=True)
            out, err = p.communicate()
            code, err = -1, err + b" [timed out]"
    finally:
        if server:
            server.close()
    return Run(code, out, err, snapshot(root), server.requests if server else [])


def text(b: bytes) -> str:
    return b.decode("utf-8", errors="replace")


def diff(a: bytes, b: bytes, label: str) -> str:
    return "".join(difflib.unified_diff(text(a).splitlines(True), text(b).splitlines(True), f"python {label}", f"c# {label}", n=1))


def _sent_timeout_dropped(requests: list[Any]) -> list[Any]:
    """The C# client sends events.wait its "timeout" (the plugin holds the wait open that long); Python's call() took
    it as its own keyword and never sent it. That is the one intended difference in what goes over the pipe."""
    out = []
    for r in requests:
        if r.get("method") == "events.wait":
            r = {**r, "params": {k: v for k, v in r["params"].items() if k != "timeout"}}
        out.append(r)
    return out


def compare(py: Run, cs: Run) -> list[str]:
    problems = []
    if py.code != cs.code:
        problems.append(f"exit code: python {py.code}, c# {cs.code}")
    for label, a, b in (("stdout", py.out, cs.out), ("stderr", py.err, cs.err)):
        if a != b:
            problems.append(diff(a, b, label) or f"{label}: bytes differ ({a[:80]!r} vs {b[:80]!r})")
    if py.files.keys() != cs.files.keys():
        problems.append(f"files: only python {sorted(py.files.keys() - cs.files.keys())}, only c# {sorted(cs.files.keys() - py.files.keys())}")
    for k in sorted(py.files.keys() & cs.files.keys()):
        if py.files[k] != cs.files[k]:
            problems.append(diff(py.files[k], cs.files[k], k) or f"file {k}: bytes differ")
    if py.requests != _sent_timeout_dropped(cs.requests):
        problems.append("requests:\n  python " + json.dumps(py.requests) + "\n  c#     " + json.dumps(cs.requests))
    return problems


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("--exe", default=str(REPO / "src" / "Vesper.Cli" / "bin" / "Debug" / "net9.0" / "vesper.exe"))
    ap.add_argument("--python", default=None, help="the Python command (default: uv run --project <repo> vesper)")
    ap.add_argument("-k", help="only cases whose name contains this")
    ap.add_argument("-v", action="store_true", help="also show the expected differences")
    ap.add_argument("--jobs", type=int, default=8)
    a = ap.parse_args()
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")  # the diffs hold any text the commands print
    if sys.platform != "win32":
        print("the differential check needs Windows (named pipes, vesper.exe)")
        return 0
    uv = shutil.which("uv")
    py_cmd = a.python.split() if a.python else ([uv, "run", "--project", str(REPO), "--no-sync", "vesper"] if uv else None)
    if py_cmd is None or not Path(a.exe).exists():
        print(f"skipped: needs uv and {a.exe} (dotnet build src/Vesper.Cli)")
        return 0
    todo = [c for c in cases() if not a.k or a.k in c.name]
    base = Path(tempfile.mkdtemp(prefix="vesper-diff-"))
    stamp = f"{os.getpid()}-{int(time.time())}"

    def go(i: int, case: Case) -> tuple[Case, list[str]]:
        root = base / f"c{i:03}" / "w"
        pipe = NOBODY if case.answers is None else f"se2-vesper-diff-{stamp}-{i}"
        try:
            py = run_one(case, py_cmd, root, pipe)
            cs = run_one(case, [a.exe], root, pipe)
            return case, compare(py, cs)
        except Exception as e:  # a harness failure is a difference too
            return case, [f"harness: {type(e).__name__}: {e}"]

    with ThreadPoolExecutor(a.jobs) as pool:
        results = list(pool.map(lambda t: go(*t), enumerate(todo)))
    shutil.rmtree(base, ignore_errors=True)

    same = [c for c, p in results if not p]
    expected = [(c, p) for c, p in results if p and c.expect]
    unexpected = [(c, p) for c, p in results if p and not c.expect]
    matched_expected = [c for c, p in results if not p and c.expect]
    for c, p in unexpected:
        print(f"DIFFERENT: vesper {c.name}")
        for x in p:
            print("  " + x.replace("\n", "\n  ").rstrip())
    if a.v:
        for c, p in expected:
            print(f"expected: vesper {c.name} ({c.expect})")
            for x in p:
                print("  " + x.replace("\n", "\n  ").rstrip())
    print(f"{len(results)} cases: {len(same)} identical, {len(expected)} different as expected, {len(unexpected)} different")
    for c in matched_expected:
        print(f"  note: expected a difference but got none: {c.name}")
    return 1 if unexpected else 0


if __name__ == "__main__":
    sys.exit(main())
