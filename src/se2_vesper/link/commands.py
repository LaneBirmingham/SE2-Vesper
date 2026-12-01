"""``vesper link|live|mission``: the live side of Vesper, through the Vesper Link game plugin."""

from __future__ import annotations

import argparse
import json
import sys
import time
from pathlib import Path
from typing import Any

from . import launcher, plugin
from .client import LinkClient, LinkError, NotConnected

MISSION_DOC = """Mission spec (JSON). Positions are world coordinates in meters, [x, y, z]. Only "drone" and "steps" are
required; everything else has a safe default. `vesper mission example` prints a full example.

  name                 label for events and markers
  drone                ship name or grid id (see `vesper live grids`)
  home                 "auto" (default: the connector the drone starts docked to, else where it starts)
                       | {"connector": "Base/Dock Connector"} | {"position": [x, y, z]}
  limits               max_speed 40 m/s, min_battery 0.2, min_hydrogen 0.15, max_duration 3600 s,
                       safe_distance 25 m (clearance from obstacles); max_range (m from home) only if set.
                       Plans steer round known things only: asteroids within 20 km of a holo table (or
                       charted earlier), planets, stations, grids broadcasting by antenna. The check warns
                       about every step through uncharted space.
                       The game's top speed is 300 m/s (SE2; not SE1's 100): "full speed" means 300.
                       A cockpit speed limiter on the drone is lifted while the mission flies.
  on_pilot             "pause" (default: hand the ship over; after the pilot leaves it stays paused until
                       `vesper mission resume`, which first flies a checked route back to where they took
                       over) | "abort"
  on_low_resources     "return" (default: fly home and dock) | "abort" (stop where it is)
  on_failure           "stop" (default: hold where it is) | "return" (try going home)
  mark_finds           true (default): a GPS marker for every new ore find
  dampeners            true (default) | false: inertial dampeners for the flying steps (goto, path, orbit,
                       return_home, wait), each of which also takes its own "dampeners". Off: the autopilot
                       brakes and holds against gravity with its own thrust, and nothing brakes a coast.
                       Undock, dock, survey and scan always fly with dampeners on
  steps:
    {"do": "undock"}                                   unlock the connector and back out (no-op when not docked)
    {"do": "goto", "to": [x, y, z]}                    or "home", {"asteroid": "nearest"|id, "distance": 150},
                                                       {"grid": name|id, "distance": 100}; "speed", "radius",
                                                       "face": "travel"|"keep"|[x,y,z]|{"asteroid": ..}|
                                                       {"grid": ..} (nose on it while flying), "end_speed" (m/s
                                                       still flown at the target instead of stopping), "dampeners"
    {"do": "path", "points": [[x,y,z], ...]}           one smooth curve through the points, flown without stopping
                                                       (slower only where it is too tight); "speed", "radius"
                                                       (arrival at the end), "face" as for goto, "end_speed"
                                                       (leave the last point at this speed along the curve),
                                                       "dampeners"
    {"do": "orbit", "asteroid": "nearest"}             circle it (or "center": [x,y,z] + "radius"); "radius" (from
                                                       the center) or "altitude" (above the rock, default 150),
                                                       "loops" 1, "turn" (degrees the orbit plane turns per loop:
                                                       a new axis every loop), "axis" (first loop's normal),
                                                       "speed" (default max_speed, capped by the ship's thrust),
                                                       "face": "center" (default)|"travel"|"keep"|target
    {"do": "survey", "asteroid": "nearest"}            or "center": [x,y,z] + "radius"; "standoff" (height above the
                                                       surface, default 40% of the detector range), "cap" (degrees
                                                       of surface around "facing", default 180 = all),
                                                       "max_waypoints" 80, "dwell" 2 s, "speed" 20
    {"do": "scan", "seconds": 10}                      hold still while the detectors scan
    {"do": "wait", "seconds": 5}                       "dampeners": false coasts instead (no input, no braking)
    {"do": "mark", "name": "Ore field"}                GPS marker at the drone, or "at": [x, y, z]
    {"do": "return_home"}
    {"do": "dock"}                                     dock at home (no-op when home is not a dock); "target":
                                                       "Ship/Connector" to dock elsewhere, "connector": the drone's own
Every step takes an optional "label". Unknown keys are errors, so typos never pass silently.

Coasting: a mission that completes on a dampeners-off step leaves the dampeners off with no input, so
  {"dampeners": false, "steps": [{"do": "path", "points": [...], "speed": 60, "end_speed": 50}]}
leaves the drone coasting at 50 m/s after the last point (limits.max_speed must allow it). Failed or aborted
missions always release with dampeners on. The check warns about what a coast runs into, and gravity.
"""

EXAMPLE = {
    "name": "Survey the nearest asteroid",
    "drone": "Scout",
    "limits": {"max_speed": 40, "min_battery": 0.25, "safe_distance": 30},
    "steps": [
        {"do": "undock"},
        {"do": "survey", "asteroid": "nearest", "cap": 180, "dwell": 2},
        {"do": "return_home"},
        {"do": "dock"},
    ],
}


def _client() -> LinkClient:
    return LinkClient()


def _call(method: str, **params: Any) -> Any:
    with _client() as c:
        return c.call(method, **params)


def _v(v: Any) -> str:
    if isinstance(v, list) and len(v) == 3:
        return "[" + ", ".join(f"{x:.0f}" for x in v) + "]"
    return str(v)


def _pct(v: float | None) -> str:
    return "-" if v is None else f"{v * 100:.0f}%"


def _dur(seconds: float) -> str:
    seconds = int(round(seconds))
    if seconds < 90:
        return f"{seconds} s"
    if seconds < 5400:
        return f"{seconds / 60:.0f} min"
    return f"{seconds / 3600:.1f} h"


def _load_spec(arg: str) -> dict[str, Any]:
    text = sys.stdin.read() if arg == "-" else Path(arg).read_text(encoding="utf-8")
    try:
        return json.loads(text)
    except json.JSONDecodeError as e:
        raise ValueError(f"{arg}: not valid JSON: {e}") from None


# ------------------------------------------------------------------ link (install and status)


def cmd_link_status(args, out) -> None:
    st = plugin.status()
    data = st.to_dict()
    alive = None
    try:
        alive = _call("link.status")
        data["live"] = alive
    except NotConnected as e:
        data["live"] = None
        data["live_error"] = str(e)
    except LinkError as e:
        data["live_error"] = str(e)
    if alive and not st.enabled:
        # loaded from the -plugins: launch argument (SE2 Launcher): DEV_PLUGINS is not needed
        st.problems = [p for p in st.problems if not p.startswith("installed but not enabled")]
    enabled = "unknown" if st.enabled is None else "yes (game config)" if st.enabled else \
        "loaded from the launch arguments (launch.cmd, SE2 Launcher, Prototype Hub)" if alive else \
        "no (start the game with launch.cmd or SE2Vesper/run-game.ps1, or `vesper link enable`)"
    lines = [
        f"plugin: {'ready' if st.installed else 'not built'} ({st.install_dir})",
        f"runtime files and logs: {st.runtime_dir}",
        f"enabled: {enabled}",
        f"game: {'running' if st.game_running else 'not running'}",
    ]
    if alive:
        world = alive.get("world") or "-"
        lines.append(f"link: connected, v{alive.get('version')}, world loaded: {alive.get('world_loaded')} ({world}), "
                     f"simulating: {alive.get('simulating')}")
        for k, v in (alive.get("bindings") or {}).items():
            lines.append(f"  {k}: {v}")
        for m in alive.get("missions") or []:
            lines.append(f"  mission {m['id']} {m['state']}: {m.get('activity') or ''} {m.get('progress') or ''}".rstrip())
        if perf := alive.get("perf"):
            lines.append(f"plugin timings (last {10} s; ms):  calls  avg  max  >2ms  >8ms")
            for k, w in sorted(perf.items()):
                lines.append(f"  {k:28} {w['count']:6} {w['avg_ms']:6.3f} {w['max_ms']:6.2f} {w['over2_ms']:5} {w['over8_ms']:5}")
            if gc := alive.get("gc"):
                lines.append(f"  garbage collections: gen0 {gc['gen0']}, gen1 {gc['gen1']}, gen2 {gc['gen2']}, "
                             f"paused {gc['pause_ms']} ms (last pause {gc['max_pause_ms']} ms)")
    else:
        lines.append(f"link: {data.get('live_error', 'not connected')}")
    lines += [f"! {p}" for p in st.problems]
    out.emit(data, "\n".join(lines))


def cmd_link_build(args, out) -> None:
    built = plugin.build(args.configuration, log=(lambda m: print(m, file=sys.stderr)))
    out.emit({"output": str(built)}, f"built {built}")


def cmd_link_check(args, out) -> None:
    target = Path(args.dir) if args.dir else None
    if args.built:
        target = plugin.build(log=(lambda m: print(m, file=sys.stderr)))
    ok, report = plugin.load_check(target, log=(lambda m: print(m, file=sys.stderr)))
    out.emit({"passed": ok, "report": report}, report)
    if not ok:
        raise plugin.PluginError("load check failed: the plugin would stay off in this game build (see above)")


def cmd_link_install(args, out) -> None:
    src = Path(args.from_dir) if args.from_dir else plugin.build(args.configuration, log=(lambda m: print(m, file=sys.stderr)))
    copied = plugin.install(src)
    msg = [f"installed {len(copied)} files to {plugin.install_dir()}"] + plugin.remove_legacy()
    if not args.no_enable:
        msg.append(plugin.set_enabled(True) + f" in {plugin.runtimeconfig_path()}")
        plugin.set_kill_switch(False)
    if args.no_enable:
        msg.append("not enabled: run `vesper link enable` (game closed) to load it at the next game start")
    else:
        msg.append("start the game to load it; check with `vesper link status`")
    out.emit({"installed": copied, "enabled": not args.no_enable}, "\n".join(msg))


def cmd_link_enable(args, out) -> None:
    what = plugin.set_enabled(True)
    plugin.set_kill_switch(False)
    out.emit({"result": what}, f"{what} ({plugin.runtimeconfig_path()}); takes effect at the next game start")


def cmd_link_disable(args, out) -> None:
    if args.soft:
        plugin.set_kill_switch(True)
        out.emit({"result": "kill switch on"}, "kill switch on: the plugin stays inert from the next game start")
        return
    what = plugin.set_enabled(False)
    out.emit({"result": what}, f"{what}; takes effect at the next game start")


def cmd_link_autoload(args, out) -> None:
    """Testing aid: the next time the main menu opens, it presses Continue by itself (once)."""
    from .. import paths
    f = paths.link_dir() / "autoload"
    f.parent.mkdir(parents=True, exist_ok=True)
    plugin._check_visible(f.parent)
    f.write_text("continue\n", encoding="utf-8")
    out.emit({"file": str(f)}, f"the next main menu continues the latest world by itself ({f})")


def cmd_link_uninstall(args, out) -> None:
    done = plugin.uninstall()
    out.emit({"done": done}, "\n".join(done))


# ------------------------------------------------------------------ live (state of the running game)


def cmd_live_status(args, out) -> None:
    st = _call("link.status")
    out.emit(st, json.dumps(st, indent=1))


def cmd_live_world(args, out) -> None:
    w = _call("world.info")
    text = (f"world: {w.get('name') or '-'}  time {w.get('time', 0):.0f} s\n"
            f"player at {_v(w.get('player_position'))}" + (f", in {w.get('player_grid_name')}" if w.get("player_grid_name") else "")
            + f"\ngame top speed {w.get('max_speed', 300):.0f} m/s")
    out.emit(w, text)


def _near(args) -> Any:
    if not args.near:
        return None
    parts = [p for p in args.near.replace(",", " ").split() if p]
    if len(parts) == 3:
        try:
            return [float(p) for p in parts]
        except ValueError:
            pass
    return args.near


def cmd_live_grids(args, out) -> None:
    r = _call("grids.list", near=_near(args), radius=args.radius, include_static=not args.ships_only,
              include_unknown=args.include_unknown)
    rows = [[g["name"], g["id"], f"{g['distance']:.0f}", g.get("blocks", ""), "station" if g.get("is_static") else "ship",
             ("pilot" if g.get("piloted") else "") + (" (you)" if g.get("controlled") else ""), f"{g.get('speed', 0):.1f}",
             g.get("known_by") or ""]
            for g in r["grids"]]
    out.emit(r, _table(rows, ["name", "id", "dist m", "blocks", "kind", "", "m/s", "known by"]) if rows else "no known grids in range")


def top_speed_run(ship: dict[str, Any], top: float = 300) -> str | None:
    """How long and how far a straight forward burn takes to reach the game's top speed (no gravity, no drag)."""
    mass, fwd = ship.get("mass") or 0, (ship.get("max_thrust") or {}).get("negative", [0, 0, 0])[2]
    if mass <= 0 or fwd <= 0:
        return None
    a = fwd / mass
    line = f"full speed {top:.0f} m/s: {top / a:.0f} s and {top * top / (2 * a) / 1000:.1f} km of forward burn ({a:.1f} m/s²)"
    if lim := ship.get("speed_limit"):
        line += f"; cockpit speed limiter on at {lim:.0f} m/s (missions lift it while they fly)"
    return line


def cmd_live_grid(args, out) -> None:
    r = _call("grid.info", grid=args.grid)
    s = r["ship"]
    t = s["max_thrust"]
    lines = [
        f"{s['name']} ({s['id']}): {s.get('block_count', '?')} blocks, {s['mass']:.0f} kg, radius {s.get('radius', 0):.1f} m",
        f"at {_v(s['position'])}, speed {_norm(s['linear_velocity']):.1f} m/s, dampeners {'on' if s.get('dampeners') else 'off'}"
        + (", piloted" if s.get("piloted") else "") + (", static" if s.get("is_static") else ""),
        f"battery {_pct(s.get('battery'))}, hydrogen {_pct(s.get('hydrogen'))}, cargo {_pct(s.get('cargo'))}",
        "thrust kN  fwd {:.0f}  back {:.0f}  up {:.0f}  down {:.0f}  left {:.0f}  right {:.0f}".format(
            t["negative"][2] / 1000, t["positive"][2] / 1000, t["positive"][1] / 1000, t["negative"][1] / 1000,
            t["negative"][0] / 1000, t["positive"][0] / 1000),
        f"gyro torque {s.get('max_torque', 0) / 1000:.0f} kNm",
    ]
    if run := top_speed_run(s, r.get("max_speed") or 300):
        lines.append(run)
    for c in r.get("connectors") or []:
        lines.append(f"connector {c['name']}: {c.get('status')}" + (f" -> {c.get('other_grid_id')}" if c.get("other_grid_id") else ""))
    for d in r.get("ore_detectors") or []:
        lines.append(f"ore detector {d['name']}: range {d['range']:.0f} m{'' if d.get('working') else ' (not working)'}")
    out.emit(r, "\n".join(lines))


def _norm(v: list[float]) -> float:
    return sum(x * x for x in v) ** 0.5


def cmd_live_asteroids(args, out) -> None:
    r = _call("asteroids.list", near=_near(args), radius=args.radius, include_unknown=args.include_unknown)
    rows = [[a.get("name") or a["id"], a["id"], a["kind"], f"{a['radius']:.0f}", f"{a['surface_distance']:.0f}", _v(a["center"]),
             a.get("known_by") or ""]
            for a in r["asteroids"]]
    sc = r.get("scan") or {}
    note = (f"\nknown: within {sc.get('range', 20000) / 1000:.0f} km of {sc.get('tables', 0)} holo table(s), "
            f"{sc.get('charted', 0)} asteroid(s) charted" if sc and not args.include_unknown else "")
    out.emit(r, (_table(rows, ["name", "id", "kind", "radius m", "dist m", "center", "known by"]) if rows
                 else "no known asteroids in range") + note)


def cmd_live_ore(args, out) -> None:
    r = _call("ore.detect", grid=args.grid, seconds=args.seconds)
    lines = [f"{r['grid']}: {r['count']} deposits in detector range"]
    if r.get("note"):
        lines.append(r["note"])
    for d in r["deposits"]:
        lines.append(f"  {d['ore']:<10} {d['distance']:6.0f} m  at {_v(d['center'])}")
    out.emit(r, "\n".join(lines))


def cmd_live_mark(args, out) -> None:
    r = _call("marker.add", name=args.name, position=[args.x, args.y, args.z], description=args.description)
    out.emit(r, f"marker \"{args.name}\" added")


def cmd_live_stop(args, out) -> None:
    r = _call("drone.stop", grid=args.grid)
    out.emit(r, f"{args.grid}: controls released" + (f", stopped {', '.join(r['missions'])}" if r.get("missions") else ""))


def cmd_live_call(args, out) -> None:
    params = json.loads(args.params) if args.params else {}
    with _client() as c:
        r = c.call(args.method, **params)
    print(json.dumps(r, indent=1))


# ------------------------------------------------------------------ missions


def _check_text(r: dict[str, Any]) -> str:
    lines = [f"{'OK' if r['ok'] else 'NOT OK'}: {r.get('drone', '?')}, home {r.get('home') or '?'}"
             + (f", scanned by {r['scan']}" if r.get("scan") else ", nothing scanning (no holo table)")
             + (f", {r['uncharted'] / 1000:.1f} km through uncharted space" if r.get("uncharted", 0) >= 50 else "")]
    for s in r.get("steps", []):
        extra = []
        if s.get("distance"):
            extra.append(f"{s['distance']:.0f} m")
        if s.get("seconds"):
            extra.append(_dur(s["seconds"]))
        lines.append(f"  {s['step']}. {s['kind']}: {s['summary']}" + (f"  ({', '.join(extra)})" if extra else ""))
    if r.get("steps"):
        lines.append(f"  total ~{r.get('distance', 0) / 1000:.1f} km, ~{_dur(r.get('seconds', 0))}")
    lines += [f"error: {e}" for e in r.get("errors", [])]
    lines += [f"warning: {w}" for w in r.get("warnings", [])]
    return "\n".join(lines)


def _status_text(m: dict[str, Any]) -> str:
    head = f"{m['id']} {m['name']} on {m['drone']}: {m['state']}"
    if m.get("reason") and m["state"] not in ("running", "starting"):
        head += f" ({m['reason']})"
    lines = [head]
    if m.get("activity"):
        lines.append(f"  step {m['step']}/{m['step_count']}: {m['activity']}" + (f", {m['progress']}" if m.get("progress") else ""))
    lines.append(f"  {_dur(m.get('elapsed', 0))} elapsed, {m.get('speed', 0):.1f} m/s, battery {_pct(m.get('battery'))}, "
                 f"hydrogen {_pct(m.get('hydrogen'))}, {m.get('distance_home') or 0:.0f} m from home")
    ores = m.get("ores") or {}
    lines.append(f"  finds: {m.get('finds', 0)}" + (" (" + ", ".join(f"{k} {v}" for k, v in ores.items()) + ")" if ores else ""))
    if m.get("last_event"):
        lines.append(f"  last: {m['last_event']['message']}")
    return "\n".join(lines)


def cmd_mission_help(args, out) -> None:
    out.emit({"doc": MISSION_DOC, "example": EXAMPLE}, MISSION_DOC)


def cmd_mission_example(args, out) -> None:
    text = json.dumps(EXAMPLE, indent=2)
    if args.output:
        Path(args.output).write_text(text + "\n", encoding="utf-8")
        out.emit({"written": args.output}, f"wrote {args.output}")
    else:
        out.emit(EXAMPLE, text)


def survey_spec(drone: str, asteroid: str = "nearest", standoff: float | None = None, cap: float | None = None,
                dwell: float | None = None, max_waypoints: int | None = None, speed: float | None = None,
                max_speed: float | None = None) -> dict[str, Any]:
    survey: dict[str, Any] = {"do": "survey", "asteroid": asteroid}
    for k, v in (("standoff", standoff), ("cap", cap), ("dwell", dwell), ("max_waypoints", max_waypoints), ("speed", speed)):
        if v is not None:
            survey[k] = v
    spec: dict[str, Any] = {
        "name": f"Ore survey ({asteroid} asteroid)" if asteroid == "nearest" else f"Ore survey of {asteroid}",
        "drone": drone,
        "steps": [{"do": "undock"}, survey, {"do": "return_home"}, {"do": "dock"}],
    }
    if max_speed is not None:
        spec["limits"] = {"max_speed": max_speed}
    return spec


def cmd_mission_survey(args, out) -> None:
    spec = survey_spec(args.drone, args.asteroid, args.standoff, args.cap, args.dwell, args.max_waypoints, args.speed,
                       args.max_speed)
    if args.output:
        Path(args.output).write_text(json.dumps(spec, indent=2) + "\n", encoding="utf-8")
    with _client() as c:
        check = c.call("mission.check", spec=spec)
        if not args.start or not check["ok"]:
            out.emit({"spec": spec, "check": check}, json.dumps(spec, indent=2) + "\n" + _check_text(check)
                     + ("" if args.start else "\n(add --start to fly it)"))
            return
        started = c.call("mission.start", spec=spec)
    out.emit({"spec": spec, "check": check, "mission": started}, _check_text(check) + "\nstarted:\n" + _status_text(started))


def cmd_mission_check(args, out) -> None:
    r = _call("mission.check", spec=_load_spec(args.spec))
    out.emit(r, _check_text(r))


def cmd_mission_start(args, out) -> None:
    r = _call("mission.start", spec=_load_spec(args.spec), skip_check=args.skip_check or None)
    out.emit(r, _status_text(r))


def cmd_mission_status(args, out) -> None:
    r = _call("mission.status", id=args.id)
    if args.id:
        out.emit(r, _status_text(r))
    else:
        ms = r["missions"]
        out.emit(r, "\n".join(_status_text(m) for m in ms) if ms else "no missions")


def cmd_mission_resume(args, out) -> None:
    r = _call("mission.resume", id=args.id)
    out.emit(r, _status_text(r))


def cmd_mission_abort(args, out) -> None:
    r = _call("mission.abort", id=args.id, return_home=args.return_home or None)
    out.emit(r, _status_text(r))


def _event_line(e: dict[str, Any]) -> str:
    t = e.get("time")
    when = f"{t:7.1f}" if isinstance(t, (int, float)) else (e.get("utc", "")[11:19])
    return f"{when} {e.get('level', 'info')[0].upper()} {e.get('message', '')}"


def cmd_mission_events(args, out) -> None:
    r = _call("mission.events", id=args.id, since=args.since)
    out.emit(r, "\n".join(_event_line(e) for e in r["events"]) or "no events")


def cmd_mission_finds(args, out) -> None:
    r = _call("mission.finds", id=args.id)
    lines = [f"{r['id']} ({r['state']}): {r['count']} finds"]
    for f in r["finds"]:
        lines.append(f"  #{f['number']:<3} {f['ore']:<10} at {_v(f['center'])}  seen {f['detections']}x")
    out.emit(r, "\n".join(lines))


def cmd_mission_watch(args, out) -> None:
    """Stream link events until the mission ends (Ctrl+C stops watching, not the mission)."""
    with _client() as c:
        if args.id:
            mid = c.call("mission.status", id=args.id)["id"]
        else:
            active = [m for m in c.call("mission.status")["missions"] if m["state"] in ("starting", "running", "paused", "returning")]
            if not active and not args.all:
                out.emit({"missions": []}, "no running mission (give an id, or --all to follow every link event)")
                return
            mid = active[0]["id"] if active else None
        since = -1
        try:
            while True:
                r = c.call("events.wait", since=since, timeout=args.poll)
                since = r["last"]
                for e in r["events"]:
                    if mid is None or e.get("mission") in (mid, None):
                        if out.as_json:
                            print(json.dumps(e, ensure_ascii=False), flush=True)
                        else:
                            print(f"[{e.get('mission') or 'link'}] {_event_line(e)}", flush=True)
                if mid is not None:
                    st = c.call("mission.status", id=mid)
                    if st["state"] not in ("starting", "running", "paused", "returning"):
                        if not out.as_json:
                            print(_status_text(st))
                        return
        except KeyboardInterrupt:
            return


# ------------------------------------------------------------------ parser


# ------------------------------------------------------------------ holo tables


def _holo_text(r: dict[str, Any]) -> str:
    tables = r.get("tables") or []
    lines = []
    if not tables:
        lines.append("no holo table: name a block \"Holo Table\" (an LCD on or next to a Table), "
                     "or `vesper holo attach` at a table")
    for t in tables:
        where = "on a table" if t.get("on_table") else "above the block"
        lines.append(f"{t['name']} on {t['grid']} ({where}{', with screen' if t.get('screen') else ''}): "
                     f"radius {t['radius']:.2f} m, showing {t['range'] / 1000:.1f} km, {t['lines']} lines")
        lines.append(f"  {t['summary']}")
    for p in r.get("proposals") or []:
        lines.append(f"proposal: {p['name']} ({p['drone']}), {'ok' if p['ok'] else 'BLOCKED'}, "
                     f"{p['distance'] / 1000:.1f} km, ~{_dur(p['seconds'])} (start it, or `vesper holo clear --drone {p['drone']}`)")
    f = r.get("focus")
    if f:
        lines.append(f"focus: {f['label']}, {f['radius']:.0f} m (`vesper holo focus auto` to follow the action)")
    rd = r.get("render") or {}
    age = rd.get("last_frame_age_s")
    lines.append(f"render: {rd.get('binding')}, {rd.get('frames', 0)} frames"
                 + (f", last {age:.1f} s ago ({rd.get('last_frame_lines', 0)} lines)" if age is not None else "")
                 + (f", error: {rd['error']}" if rd.get("error") else ""))
    if r.get("compose_error"):
        lines.append(f"compose error: {r['compose_error']}")
    return "\n".join(lines)


def cmd_holo_status(args, out) -> None:
    r = _call("holo.status")
    out.emit(r, _holo_text(r))


def cmd_holo_attach(args, out) -> None:
    r = _call("holo.attach", block=args.block, radius=args.radius)
    b = r["attached"]
    out.emit(r, f"holo table: {b['name']} ({b['type']}) on {b['grid_name']}, {b['distance']:.1f} m away\n{r['note']}")


def cmd_holo_blocks(args, out) -> None:
    r = _call("blocks.near", radius=args.radius, limit=args.limit)
    rows = [[b["name"], b["type"].split("_")[0], b["grid_name"], f"{b['distance']:.1f}", "table" if b.get("is_table") else ""]
            for b in r["blocks"]]
    out.emit(r, _table(rows, ["block", "type", "grid", "m", ""]) if rows else "no blocks nearby")


def cmd_holo_detach(args, out) -> None:
    r = _call("holo.detach", block=args.block)
    out.emit(r, f"detached {r['detached']}")


def cmd_holo_clear(args, out) -> None:
    r = _call("holo.clear", drone=args.drone)
    n = r.get("count", 1 if r["cleared"] else 0)
    out.emit(r, f"{n} proposal{'s' if n != 1 else ''} cleared" if n else "no proposal was shown")


def cmd_holo_focus(args, out) -> None:
    target = " ".join(args.target)
    pos = None
    parts = target.replace(",", " ").split()
    if len(parts) == 3:
        try:
            pos = [float(x) for x in parts]
        except ValueError:
            pos = None
    r = _call("holo.focus", target=None if pos else target, position=pos, radius=args.radius)
    out.emit(r, "following the action" if r.get("focus") == "auto" else f"showing {r['label']} out to {r['radius']:.0f} m")


_STYLE_KEYS = ["width", "opacity", "flicker", "label_scale", "scan_period", "radius", "height"]


def cmd_holo_style(args, out) -> None:
    params: dict[str, Any] = {k: getattr(args, k) for k in _STYLE_KEYS if getattr(args, k) is not None}
    for k in ("labels", "scan", "xray"):
        v = getattr(args, k)
        if v is not None:
            params[k] = v == "on"
    if args.reset:
        params["reset"] = True
    r = _call("holo.style", **params)
    out.emit(r, "  ".join(f"{k}={v}" for k, v in r.items()))


def _table(rows: list[list[Any]], header: list[str]) -> str:
    cols = [header] + [[str(c) for c in r] for r in rows]
    widths = [max(len(r[i]) for r in cols) for i in range(len(header))]
    return "\n".join("  ".join(c.ljust(w) for c, w in zip(r, widths)).rstrip() for r in cols)


def register(sub: argparse._SubParsersAction) -> None:
    def group(name: str, help: str):
        gp = sub.add_parser(name, help=help, description=help)
        return gp.add_subparsers(dest=f"{name}_cmd", required=True, metavar="ACTION")

    def action(g, name, fn, help):
        sp = g.add_parser(name, help=help, description=help, formatter_class=argparse.RawDescriptionHelpFormatter)
        sp.set_defaults(fn=fn)
        return sp

    g = group("link", "install, enable and check the Vesper Link game plugin (live ship control)")
    action(g, "status", cmd_link_status, "is the plugin installed, enabled, loaded and connected")
    sp = action(g, "build", cmd_link_build, "build the plugin from this checkout against the installed game")
    sp.add_argument("--configuration", default="Release")
    sp = action(g, "check", cmd_link_check, "offline load check against the installed game (no game start): binding, hook, pipe")
    sp.add_argument("--built", action="store_true", help="build first and check the build output instead of the install")
    sp.add_argument("--dir", help="check the plugin files in this folder")
    sp = action(g, "install", cmd_link_install, "build the plugin, deploy it to SE2Vesper/bin/Deploy and enable it in the "
                                                "game's config (the game must be closed)")
    sp.add_argument("--configuration", default="Release")
    sp.add_argument("--from-dir", help="install prebuilt files from this folder instead of building")
    sp.add_argument("--no-enable", action="store_true", help="copy the files only")
    action(g, "enable", cmd_link_enable, "load the plugin at game start (edits DEV_PLUGINS in the game's runtimeconfig, with a backup)")
    sp = action(g, "disable", cmd_link_disable, "stop loading the plugin at game start")
    sp.add_argument("--soft", action="store_true", help="keep it registered but inert (kill switch file)")
    action(g, "uninstall", cmd_link_uninstall, "disable and remove the plugin")
    action(g, "autoload", cmd_link_autoload, "testing: the next main menu presses Continue by itself (once)")

    desc = "open the SE2 Launcher app: start the game with Vesper Link and VBind controllers, without editing game files"
    sp = sub.add_parser("launcher", help=desc, description=desc)
    sp.set_defaults(fn=launcher.cmd_launcher)
    sp.add_argument("--build-only", action="store_true", help="build (publish to launcher/dist) without opening it")
    sp.add_argument("--rebuild", action="store_true", help="publish again even if it looks up to date")

    g = group("live", "read the running game through Vesper Link")
    action(g, "status", cmd_live_status, "raw link status (version, world, bindings, missions)")
    action(g, "world", cmd_live_world, "loaded world, player position and ship")
    sp = action(g, "grids", cmd_live_grids, "ships and stations near the player (or --near)")
    sp.add_argument("--near", help="'x y z', a grid name, or 'player' (default)")
    sp.add_argument("--radius", type=float, default=50000)
    sp.add_argument("--ships-only", action="store_true")
    sp.add_argument("--include-unknown", action="store_true", help="debug: also grids Vesper does not know of")
    sp = action(g, "grid", cmd_live_grid, "one grid: position, speed, thrust, power, connectors, ore detectors")
    sp.add_argument("grid", help="grid name or id")
    sp = action(g, "asteroids", cmd_live_asteroids, "known asteroids (and planets) near the player, nearest surface first")
    sp.add_argument("--near")
    sp.add_argument("--radius", type=float, default=50000)
    sp.add_argument("--include-unknown", action="store_true", help="debug: also asteroids no holo table has scanned")
    sp = action(g, "ore", cmd_live_ore, "what a grid's ore detectors see (turns scanning on for --seconds)")
    sp.add_argument("grid")
    sp.add_argument("--seconds", type=float, default=60)
    sp = action(g, "mark", cmd_live_mark, "add a GPS marker")
    sp.add_argument("name")
    sp.add_argument("x", type=float)
    sp.add_argument("y", type=float)
    sp.add_argument("z", type=float)
    sp.add_argument("--description")
    sp = action(g, "stop", cmd_live_stop, "emergency stop: abort the grid's missions and release its controls")
    sp.add_argument("grid")
    sp = action(g, "call", cmd_live_call, "call a link method directly (JSON params)")
    sp.add_argument("method")
    sp.add_argument("params", nargs="?")

    g = group("mission", "autonomous drone missions (ore surveys...) flown by Vesper Link")
    action(g, "help", cmd_mission_help, "the mission spec format")
    sp = action(g, "example", cmd_mission_example, "print (or write) an example mission")
    sp.add_argument("-o", "--output")
    sp = action(g, "survey", cmd_mission_survey, "plan an ore survey (undock, survey, return, dock); --start flies it")
    sp.add_argument("drone")
    sp.add_argument("--asteroid", default="nearest", help="asteroid id or 'nearest' (default)")
    sp.add_argument("--standoff", type=float, help="height above the surface (default 40%% of the detector range)")
    sp.add_argument("--cap", type=float, help="degrees of surface to cover around the near side (default 180 = all)")
    sp.add_argument("--dwell", type=float, help="seconds to hold at each waypoint (default 2)")
    sp.add_argument("--max-waypoints", type=int)
    sp.add_argument("--speed", type=float, help="survey speed (default 20 m/s)")
    sp.add_argument("--max-speed", type=float, help="cruise speed limit (default 40 m/s)")
    sp.add_argument("-o", "--output", help="also write the spec to a file")
    sp.add_argument("--start", action="store_true", help="start it when the check passes")
    sp = action(g, "check", cmd_mission_check, "dry run: resolve targets, plan routes, estimate distance and time")
    sp.add_argument("spec", help="mission JSON file, or - for stdin")
    sp = action(g, "start", cmd_mission_start, "check and start a mission")
    sp.add_argument("spec", help="mission JSON file, or - for stdin")
    sp.add_argument("--skip-check", action="store_true", help=argparse.SUPPRESS)
    sp = action(g, "status", cmd_mission_status, "state of one mission (default: all recent)")
    sp.add_argument("id", nargs="?")
    sp = action(g, "abort", cmd_mission_abort, "stop a mission (holds position), or --return to fly home and dock")
    sp.add_argument("id", nargs="?", help="default: the running mission")
    sp.add_argument("--return", dest="return_home", action="store_true")
    sp = action(g, "resume", cmd_mission_resume,
                "continue a mission a pilot paused: flies back to where they took over (checked route), then on")
    sp.add_argument("id", nargs="?", help="default: the paused mission")
    sp = action(g, "events", cmd_mission_events, "a mission's event log")
    sp.add_argument("id", nargs="?")
    sp.add_argument("--since", type=int, default=0)
    sp = action(g, "finds", cmd_mission_finds, "ore found by a mission")
    sp.add_argument("id", nargs="?")
    sp = action(g, "watch", cmd_mission_watch, "stream events until the mission ends (default: the running one)")
    sp.add_argument("id", nargs="?")
    sp.add_argument("--all", action="store_true", help="follow every link event, even with no mission running")
    sp.add_argument("--poll", type=float, default=20, help=argparse.SUPPRESS)

    g = group("holo", "the holo table: a stylized hologram of the space around it, with plans and missions on it")
    action(g, "status", cmd_holo_status, "holo tables found, what they show, render state")
    sp = action(g, "attach", cmd_holo_attach,
                "make the Table nearest to you (or a named block) a holo table until the world reloads")
    sp.add_argument("block", nargs="?", help="block name (default: the nearest Table block)")
    sp.add_argument("--radius", type=float, default=15, help="search radius around you in meters")
    sp = action(g, "blocks", cmd_holo_blocks, "blocks around you (to pick one for attach or to name \"Holo Table\")")
    sp.add_argument("--radius", type=float, default=10)
    sp.add_argument("--limit", type=int, default=40)
    sp = action(g, "detach", cmd_holo_detach, "undo attach (default: all attached tables)")
    sp.add_argument("block", nargs="?", help="block id")
    sp = action(g, "clear", cmd_holo_clear, "take the proposed plans (from mission check) off the table")
    sp.add_argument("--drone", help="only this ship's plan (default: all of them)")
    sp = action(g, "focus", cmd_holo_focus, "show an asteroid, a grid or 'x y z' (or 'auto': follow plans and missions)")
    sp.add_argument("target", nargs="+")
    sp.add_argument("--radius", type=float, help="meters from the target to the edge of the hologram")
    sp = action(g, "style", cmd_holo_style, "tune the look live (no args: show it)")
    for k in _STYLE_KEYS:
        sp.add_argument("--" + k.replace("_", "-"), dest=k, type=float)
    for k in ("labels", "scan", "xray"):
        sp.add_argument("--" + k, choices=["on", "off"])
    sp.add_argument("--reset", action="store_true")
