"""``vesper perf``: is Vesper costing the game frames? Switch her parts off and on while the game runs, and watch.

Parts:
- ``holo``: the holo tables in game (finding them, scanning, composing and drawing the hologram),
- ``hud``: Vesper's HUD panel in game,
- ``voice``: the companion (her voice, HUD updates, microphone and keys; the chat key stays so ``/on`` works).

The link itself, missions already flying and requests stay on. The game's switches are kept in the plugin's
``features.json`` (they hold across a game restart), the companion's in ``companion.json`` (``paused``).

The status shows the game's own pace measured by the plugin: UI frames per second, the longest frame and hitches
(frames over 50 and 100 ms) in the last 10 s, the world tick the same way, and what Vesper's own work costs per tick
and frame. Compare a stuttering stretch with everything on and with everything off.
"""

from __future__ import annotations

import argparse
import ctypes
import sys
import time
from typing import Any

from .link.client import LinkClient, LinkError

PARTS = ("holo", "hud", "voice")


def _call(method: str, timeout: float = 4.0, **params: Any) -> Any:
    with LinkClient() as c:
        return c.call(method, timeout=timeout, **params)


def switch(on: bool, parts: list[str] | None = None) -> list[str]:
    """Switches the parts (all by default). Returns a line per part that did not switch, empty when all did."""
    parts = parts or list(PARTS)
    problems: list[str] = []
    game = {p: on for p in ("holo", "hud") if p in parts}
    if game:
        try:
            _call("link.features", **game)
        except LinkError as e:
            msg = str(e)
            if "unknown method" in msg:
                msg = "the plugin in the running game is older than this switch: install the new one (`vesper link " \
                      "install`, game closed) and it works from the next start"
            problems.append(f"{'/'.join(game)}: {msg}")
    if "voice" in parts:
        from .companion.config import save_live
        save_live({"paused": not on})
    return problems


def companion_cpu(seconds: float = 1.0) -> tuple[int | None, float | None]:
    """The running companion's pid and its CPU use over ``seconds`` (percent of one core)."""
    from .companion.instance import running
    pid = running()
    if pid is None or sys.platform != "win32":
        return pid, None
    k32 = ctypes.windll.kernel32
    h = k32.OpenProcess(0x1000, False, pid)
    if not h:
        return pid, None
    try:
        def busy() -> int:
            c, e, kt, ut = (ctypes.c_ulonglong() for _ in range(4))
            k32.GetProcessTimes(h, ctypes.byref(c), ctypes.byref(e), ctypes.byref(kt), ctypes.byref(ut))
            return kt.value + ut.value  # 100 ns units

        a, t0 = busy(), time.perf_counter()
        time.sleep(seconds)
        b, t1 = busy(), time.perf_counter()
        return pid, round((b - a) / 1e7 / (t1 - t0) * 100, 1)
    finally:
        k32.CloseHandle(h)


def status(sample_s: float = 1.0) -> dict[str, Any]:
    from .companion.config import Config
    out: dict[str, Any] = {}
    try:
        out["link"] = _call("link.status")
    except LinkError as e:
        out["link_error"] = str(e)
    pid, cpu = companion_cpu(sample_s)
    out["companion"] = {"pid": pid, "cpu_percent": cpu, "paused": Config.load().paused}
    return out


def describe(st: dict[str, Any]) -> str:
    lines: list[str] = []
    link = st.get("link")
    if link is None:
        lines.append(f"game: {st.get('link_error', 'not connected')}")
    else:
        f = link.get("features")
        lines.append("in game: " + (f"holo {'on' if f.get('holo') else 'OFF'}, HUD {'on' if f.get('hud') else 'OFF'}"
                                    if f else "holo and HUD on (this plugin build has no switches yet)"))
        pace = link.get("pace") or {}
        for key, name in (("frame", "game frames"), ("tick", "world ticks")):
            if p := pace.get(key):
                lines.append(f"  {name:12} {p['per_second']:6.1f}/s  avg {p['avg_ms']:6.2f} ms  worst {p['max_ms']:6.1f} ms"
                             f"  hitches >50 ms {p['over50_ms']}, >100 ms {p['over100_ms']}")
        perf = link.get("perf") or {}
        tick, hud, holo = perf.get("tick"), perf.get("hud.frame"), perf.get("holo.frame")
        cost = []
        if tick:
            cost.append(f"per tick avg {tick['avg_ms']:.3f} ms, worst {tick['max_ms']:.1f} ms")
        if hud:
            cost.append(f"HUD per frame {hud['avg_ms']:.3f} ms")
        if holo:
            cost.append(f"hologram per frame {holo['avg_ms']:.3f} ms, worst {holo['max_ms']:.1f} ms")
        if cost:
            lines.append("  Vesper's own work (last 10 s): " + "; ".join(cost))
        if gc := link.get("gc"):
            n = gc["gen0"] + gc["gen1"] + gc["gen2"]
            lines.append(f"  game memory clean-ups (.NET GC, last 10 s): {n} ({gc['gen2']} full), {gc['pause_ms']} ms "
                         f"paused in all; the latest one paused the game {gc['max_pause_ms']} ms")
    c = st.get("companion") or {}
    if c.get("pid"):
        cpu = "" if c.get("cpu_percent") is None else f", {c['cpu_percent']:.0f}% of one core"
        lines.append(f"companion: {'OFF (paused)' if c.get('paused') else 'on'}{cpu}")
    else:
        lines.append("companion: not running" + (" (set to off for when it starts)" if c.get("paused") else ""))
    return "\n".join(lines)


def cmd_perf(args, out) -> None:
    parts = [p.lower() for p in args.parts or []]
    if bad := [p for p in parts if p not in PARTS and p != "all"]:
        raise SystemExit(f"unknown part {bad[0]!r}: one of {', '.join(PARTS)}, all")
    parts = [] if "all" in parts else parts
    problems: list[str] = []
    if args.state in ("on", "off"):
        problems = switch(args.state == "on", parts)
        if not args.watch:
            time.sleep(0.6)  # the companion picks the change up within half a second
    if args.watch:
        print("every 10 s, Ctrl+C to stop; switch parts in game with /off and /on (chat key)", flush=True)
        try:
            while True:
                st = status()
                print(time.strftime("%H:%M:%S ") + describe(st).replace("\n", "\n         "), flush=True)
                time.sleep(max(0.0, args.every - 1))
        except KeyboardInterrupt:
            return
    st = status()
    st["problems"] = problems
    out.emit(st, describe(st) + "".join(f"\n! {p}" for p in problems))


def register(sub: argparse._SubParsersAction) -> None:
    p = sub.add_parser("perf", help="is Vesper costing frames? switch her parts off/on live and watch the game's pace",
                       description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("state", nargs="?", choices=["on", "off", "status"], default="status")
    p.add_argument("parts", nargs="*", help=f"which parts (default all): {', '.join(PARTS)}")
    p.add_argument("--watch", action="store_true", help="keep printing the pace every 10 s")
    p.add_argument("--every", type=float, default=10.0, help=argparse.SUPPRESS)
    p.set_defaults(fn=cmd_perf)
