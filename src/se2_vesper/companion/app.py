"""Wires the companion together: keys -> microphone -> speech to text -> Vesper -> voice + HUD, and jobs."""

from __future__ import annotations

import asyncio
import json
import re
import sys
import threading
import time
from pathlib import Path
from typing import Any

from ..link.client import LinkClient, LinkError
from .brain import Brain, BrainUnavailable, make_brain
from .config import LIVE_SETTINGS, Config, clamp_live, config_path, data_dir, inbox_path, rate_pct, save_live
from .hud import TRANSCRIPT_KEEP, HudLink, HudState
from .jobs import Job, JobManager

_SENTENCE_END = re.compile(r"(?<=[.!?])\s+")
_CLAUSE_END = re.compile(r"(?<=[,;:])\s+|\s+[-\u2013\u2014]\s+")
FIRST_CLAUSE_CHARS = 24  # the first words go to the voice at a comma once this long: she starts talking sooner


def split_speech(pending: str, first: bool) -> tuple[list[str], str]:
    """Whole sentences ready to speak, and the rest still coming. The first piece of a reply may be a clause."""
    parts = _SENTENCE_END.split(pending)
    ready, rest = [p for p in parts[:-1] if p.strip()], parts[-1]
    if first and not ready and len(rest) >= FIRST_CLAUSE_CHARS:
        for m in _CLAUSE_END.finditer(rest):
            if m.start() >= FIRST_CLAUSE_CHARS:
                return [rest[:m.start()]], rest[m.end():]
    return ready, rest


def _link(method: str, timeout: float = 4.0, **params: Any) -> Any:
    with LinkClient() as c:
        return c.call(method, timeout=timeout, **params)


async def link(method: str, timeout: float = 4.0, **params: Any) -> Any:
    return await asyncio.to_thread(_link, method, timeout, **params)


def _compact_mission(m: dict[str, Any]) -> dict[str, Any]:
    keep = ("id", "name", "drone", "state", "reason", "step", "step_count", "step_kind", "activity", "progress",
            "speed", "battery", "distance_home", "finds")
    out = {k: m[k] for k in keep if k in m and m[k] not in (None, "", {})}
    if isinstance(out.get("speed"), float):
        out["speed"] = round(out["speed"], 1)
    if isinstance(out.get("distance_home"), float):
        out["distance_home"] = round(out["distance_home"])
    return out


def _dist(a: Any, b: Any) -> float:
    """Distance between two positions ([x, y, z] or {"x", "y", "z"})."""
    pa, pb = _vec(a), _vec(b)
    return sum((x - y) ** 2 for x, y in zip(pa, pb)) ** 0.5


def _vec(p: Any) -> list[float]:
    if isinstance(p, dict):
        return [float(p.get(k, 0)) for k in ("x", "y", "z")]
    return [float(x) for x in p]


def _xyz(v: Any) -> str:
    return "[" + ", ".join(f"{x:.0f}" for x in v) + "]" if isinstance(v, list) and len(v) == 3 else "?"


def _knowing(w: dict[str, Any], h: dict[str, Any], a: dict[str, Any]) -> str:
    """One line on what Vesper knows right now: her scan, where the player is in it, the nearest known rocks."""
    scan = a.get("scan") or {}
    rng = float(scan.get("range") or 20000)
    tops = [t["position"] for t in h.get("tables") or [] if t.get("position")]
    if tops:
        parts = [f"{len(tops)} holo table(s) scanning {rng / 1000:.0f} km each"]
        if w.get("player_position"):
            d = min(_dist(w["player_position"], t) for t in tops)
            parts.append(f"the player is {d / 1000:.1f} km from the nearest table ("
                         + ("inside its scan" if d <= rng else "OUTSIDE every scan: blind to rocks around them") + ")")
    else:
        parts = ["no holo table: nothing is scanned"]
    bodies = a.get("asteroids") or []
    rocks = [r for r in bodies if str(r.get("kind")).lower() == "asteroid"]
    if rocks:
        parts.append("nearest known asteroids to the player: " + ", ".join(
            f"{r.get('id')} {r.get('surface_distance', 0) / 1000:.1f} km ({r.get('known_by')})" for r in rocks))
    else:
        parts.append("no asteroids known")
    parts.append(f"{int(scan.get('charted') or 0)} charted this session")
    planets = [r.get("name") or r.get("id") for r in bodies if str(r.get("kind")).lower() == "planet"]
    if planets:
        parts.append("planets: " + ", ".join(map(str, planets)))
    return ("what you know now (your sensors): " + "; ".join(parts)
            + ". Past the scan only planets, stations, antenna ships and your own are known: the rest is unknown, not empty.")


def _ship_line(r: dict[str, Any]) -> str:
    """One ship in detail for a job: mass, thrust, speed, resources, connectors, ore detectors, top speed run."""
    from ..link.commands import top_speed_run
    s = r.get("ship") or {}
    t = s.get("max_thrust") or {"positive": [0, 0, 0], "negative": [0, 0, 0]}
    v = s.get("linear_velocity") or [0, 0, 0]
    speed = sum(x * x for x in v) ** 0.5
    pct = lambda x: "-" if x is None else f"{x * 100:.0f}%"  # noqa: E731
    parts = [f"ship {s.get('name')!r} ({s.get('id')}): {s.get('mass', 0) / 1000:.0f} t, radius {s.get('radius', 0):.0f} m, "
             f"speed {speed:.1f} m/s, dampeners {'on' if s.get('dampeners') else 'off'}"
             + (", PILOTED" if s.get("piloted") else "") + f"; battery {pct(s.get('battery'))}, hydrogen {pct(s.get('hydrogen'))}",
             "    thrust kN fwd {:.0f} back {:.0f} up {:.0f} down {:.0f} left {:.0f} right {:.0f}; gyros {:.0f} kNm".format(
                 t["negative"][2] / 1000, t["positive"][2] / 1000, t["positive"][1] / 1000, t["negative"][1] / 1000,
                 t["negative"][0] / 1000, t["positive"][0] / 1000, s.get("max_torque", 0) / 1000)]
    if run := top_speed_run(s, r.get("max_speed") or 300):
        parts.append("    " + run)
    cons = r.get("connectors") or []
    if cons:
        parts.append("    connectors: " + ", ".join(f"{c.get('name')!r} {str(c.get('status')).lower()}" for c in cons[:4]))
    dets = r.get("ore_detectors") or []
    if dets:
        parts.append("    ore detectors: " + ", ".join(f"{d.get('range', 0):.0f} m" for d in dets[:3]))
    return "\n".join(parts)


class Companion:
    def __init__(self, cfg: Config, repo: Path, voice: bool = True, mic: bool = True, keys: bool = True,
                 echo: bool = True):
        self.cfg = cfg
        self.repo = repo
        self.hud = HudLink(HudState(ptt_key="/".join(cfg.ptt), read_key="/".join(cfg.read),
                                    skip_key="/".join(cfg.skip), chat_key="/".join(cfg.chat)))
        self.echo = echo
        self._want_voice, self._want_mic, self._want_keys = voice, mic, keys
        self.loop: asyncio.AbstractEventLoop | None = None
        self.inputs: asyncio.Queue[tuple[str, Any]] = asyncio.Queue()
        self.jobs = JobManager(cfg, repo, self._jobs_changed, self._job_finished)
        self.hud.state.jobs_fn = lambda: [j.view() for j in self.jobs.recent()]
        self.mic = None
        self.stt = None
        self.speaker = None
        self.keys = None
        self._snap_cache: tuple[float, str] = (0.0, "")
        self._log = (data_dir() / "companion.log.jsonl").open("a", encoding="utf-8")
        self._spoken_upto = 0
        self._pending_sentence = ""
        self._muted = False  # the skip key: nothing more of this reply is spoken
        self._spoke = False  # some of this reply went to the voice (the first clause goes early)
        self._typing = None  # the open chat line (chatline.TypeCapture)
        self._typing_closed = 0.0
        self._cfg_mtime = 0.0
        self._inbox_at = 0

    # ------------------------------------------------------------------ output

    def say_line(self, who: str, text: str) -> None:
        self._log.write(json.dumps({"t": time.time(), "who": who, "text": text}) + "\n")
        self._log.flush()
        if self.echo:
            print(f"{who:>8}: {text}", flush=True)
        if who in ("you", "vesper", "job") and text:
            t = self.hud.state.transcript
            t.append({"who": who, "text": text})
            del t[:-TRANSCRIPT_KEEP]
            self.hud.touch()

    def _set(self, linger: float | None = None, **kw: Any) -> None:
        for k, v in kw.items():
            setattr(self.hud.state, k, v)
        self.hud.touch(self.cfg.hud_linger_s if linger is None else linger)

    def _jobs_changed(self) -> None:
        self.hud.state.jobs = [j.view() for j in self.jobs.recent()]
        self.hud.touch(self.cfg.hud_linger_s)

    async def _job_finished(self, job: Job) -> None:
        self.say_line("job", f"#{job.id} {job.label}: {job.state} after {job.elapsed:.0f} s: {job.report}")
        await self.inputs.put(("event", f"[job #{job.id} \"{job.label}\" {job.state} after {job.elapsed:.0f} s] "
                                        f"Report from the worker:\n{job.report}"))

    # ------------------------------------------------------------------ tools

    async def snapshot(self) -> str:
        if time.time() - self._snap_cache[0] < 1.5:
            return self._snap_cache[1]
        lines: list[str] = []
        try:
            # one game tick for all three, not three in a row
            w, mst, h, a = await asyncio.gather(link("world.info", timeout=2.5), link("mission.status", timeout=2.5),
                                                link("holo.status", timeout=2.5),
                                                link("asteroids.list", timeout=2.5, radius=1_000_000, limit=3))
            lines.append(f"game: world {w.get('name')!r} loaded, game time {w.get('time', 0):.0f} s, player at "
                         f"{[round(x) for x in w.get('player_position') or []]}"
                         + (f", aboard {w.get('player_grid_name')!r}" if w.get("player_grid_name") else ", on foot"))
            ms = mst.get("missions", [])
            active = [_compact_mission(m) for m in ms if m.get("active")]
            last = [_compact_mission(m) for m in ms if not m.get("active")][-2:]
            lines.append("missions flying: " + (json.dumps(active) if active else "none"))
            if last:
                lines.append("recent missions: " + json.dumps(last))
            tables = [t.get("name") for t in h.get("tables") or []]
            lines.append("holo tables: " + (", ".join(f"{t!r}" for t in tables) if tables else
                                            "NONE (plans cannot be shown: see 'Before planning a flight')"))
            lines.append(_knowing(w, h, a))
            props = [{k: p.get(k) for k in ("name", "drone", "ok", "distance", "seconds") if k in p}
                     for p in h.get("proposals") or []]
            lines.append("holo table proposals (one per ship, go flies them all): " + (json.dumps(props) if props else "none"))
            lines.append(f"game top speed: {w.get('max_speed', 300):.0f} m/s")
        except LinkError as e:
            lines.append(f"game: Vesper Link not answering ({e})")
        js = [j.view() for j in self.jobs.recent(600)]
        st = self.settings()
        lines.append(f"your voice: volume {st['volume_percent']}%, speed {st['speed_percent']:+.0f}%"
                     + (", MUTED (HUD text only)" if st["muted"] else "") + f"; HUD stays up {st['hud_seconds']:.0f} s")
        lines.append("background jobs: " + (json.dumps([{k: j[k] for k in ("id", "label", "state", "activity", "elapsed")} for j in js]) if js else "none"))
        s = "\n".join(lines)
        self._snap_cache = (time.time(), s)
        return s

    async def situation(self) -> str:
        """The live game for a background job, so its agent can plan without re-reading it: the world, the ships
        near the player (the player's own ship and the nearest ones in detail), asteroids, holo tables, missions."""
        out: list[str] = []
        try:
            w = await link("world.info", timeout=2.5)
            out.append(f"world {w.get('name')!r}, player at {_xyz(w.get('player_position'))}"
                       + (f", aboard {w.get('player_grid_name')!r}" if w.get("player_grid_name") else ", on foot")
                       + f"; game top speed {w.get('max_speed', 300):.0f} m/s")
            g = await link("grids.list", timeout=2.5, radius=6000, limit=12)
            grids = g.get("grids") or []
            if grids:
                out.append("grids near the player (name, id, kind, distance m, speed m/s, position):")
                out += [f"  {x.get('name')!r} {x.get('id')} {'station' if x.get('is_static') else 'ship'}"
                        + (" (player aboard)" if x.get("controlled") else " (piloted)" if x.get("piloted") else "")
                        + (" (known by antenna)" if x.get("known_by") == "antenna" else "")
                        + f" {x.get('distance', 0):.0f} {x.get('speed', 0):.1f} {_xyz(x.get('position'))}" for x in grids]
            ships = [x for x in grids if not x.get("is_static")]
            detail = sorted(ships, key=lambda x: (not x.get("controlled"), x.get("distance", 0)))[:3]
            for x in detail:
                try:
                    out.append(_ship_line(await link("grid.info", timeout=2.5, grid=x.get("id"))))
                except LinkError:
                    pass
            a = await link("asteroids.list", timeout=2.5, radius=60000, limit=8)
            rocks = a.get("asteroids") or []
            if rocks:
                out.append("known asteroids/planets nearest the player (id, kind, center, radius m, surface distance m):")
                out += [f"  {r.get('id')} {str(r.get('kind')).lower()}{' ' + repr(r['name']) if r.get('name') else ''} "
                        f"{_xyz(r.get('center'))} {r.get('radius', 0):.0f} {r.get('surface_distance', 0):.0f}"
                        + (" (charted earlier, out of scan now)" if r.get("known_by") == "charted" else "") for r in rocks]
            h = await link("holo.status", timeout=2.5)
            tables = [f"{t.get('name')!r} on {t.get('grid')!r} at {_xyz(t.get('position'))}" for t in h.get("tables") or []]
            out.append("holo tables (each scans 20 km: asteroids are known only there or where one scanned before; "
                       "plans may go farther but steer round nothing unknown): "
                       + (", ".join(tables) if tables else "NONE: nothing is scanned, no asteroids are known"))
            tops = [t["position"] for t in h.get("tables") or [] if t.get("position")]
            if tops:
                def to_table(p: Any) -> str:
                    if not p:
                        return ""
                    d = min(_dist(p, t) for t in tops)
                    return f"{d / 1000:.1f} km from the table" + (" (beyond its scan)" if d > 20000 else "")
                dists = [f"{x.get('name')!r} {to_table(x.get('position'))}" for x in grids]
                dists += [f"{r.get('id')} {to_table(r.get('center'))}" for r in rocks]
                if dists:
                    out.append("distance to the nearest holo table: " + "; ".join(dists))
            ms = (await link("mission.status", timeout=2.5)).get("missions", [])
            active = [_compact_mission(m) for m in ms if m.get("active")]
            out.append("missions flying: " + (json.dumps(active) if active else "none"))
        except LinkError as e:
            out.append(f"Vesper Link not answering ({e}): read the game with the CLI")
        return "\n".join(out)

    async def t_start_job(self, label: str, task: str, ship: str | None = None) -> dict[str, Any]:
        t0 = time.time()
        sit = await self.situation()
        job = self.jobs.start(label, task, situation=sit, situation_time=t0, ship=ship or "")
        self.say_line("job", f"#{job.id} {job.label} started{f' ({job.ship})' if job.ship else ''}: {task}")
        return {"job": job.id, "label": job.label, **({"ship": job.ship} if job.ship else {}), "state": "running"}

    async def t_cancel_job(self, id: int) -> dict[str, Any]:
        return {"cancelled": await self.jobs.cancel(int(id))}

    async def t_stop_ship(self, grid: str | None = None, return_home: bool = False) -> Any:
        if grid and not return_home:
            return await link("drone.stop", grid=grid)
        ms = (await link("mission.status")).get("missions", [])
        out = []
        for m in ms:
            if m.get("active") and (not grid or grid.lower() in m.get("drone", "").lower()):
                r = await link("mission.abort", id=m["id"], return_home=return_home or None)
                out.append(_compact_mission(r))
        return {"stopped": out} if out else {"stopped": [], "note": "no mission was flying"}

    async def t_holo_attach(self, block: str | None = None) -> Any:
        """Makes a holo table of the Table nearest the player, or of a named block, until the world reloads. Looks
        within 15 m first, then across a big ship (a pilot sits far from the table on a 100 m hull)."""
        params = {"block": block} if block else {}
        try:
            return await link("holo.attach", **params)
        except LinkError as e:
            if "within" not in str(e):
                raise
            return await link("holo.attach", radius=150, **params)

    async def t_go(self, ship: str | None = None) -> Any:
        r = await link("mission.start", timeout=8, proposed=True, **({"drone": ship} if ship else {}))
        out: dict[str, Any] = {"started": [_compact_mission(m) for m in r.get("missions") or []]}
        if r.get("errors"):
            out["not_started"] = r["errors"]
        return out

    async def t_resume_mission(self) -> Any:
        return _compact_mission(await link("mission.resume", timeout=8))

    async def t_look(self, what: str, name: str | None = None) -> Any:
        if what == "world":
            return await link("world.info")
        if what == "grids":
            r = await link("grids.list", limit=15)
            grids = [{k: g.get(k) for k in ("name", "is_static", "distance", "blocks", "speed", "known_by")}
                     for g in r.get("grids") or []]
            return {"known_grids": grids, "note": "only what you know: stations, ships in a table's 20 km scan or "
                                                  "broadcasting by antenna to the player or a table, your own"}
        if what == "asteroids":
            r = await link("asteroids.list", radius=1_000_000, limit=8)
            rocks = [{k: x.get(k) for k in ("id", "name", "kind", "radius", "surface_distance", "known_by")}
                     for x in r.get("asteroids") or []]
            return {"known_asteroids": rocks, "scan": r.get("scan"),
                    "note": "only what you know (within 20 km of a holo table, or charted earlier); past that unknown, not empty"}
        if what == "grid":
            return await link("grid.info", grid=name or "")
        if what == "missions":
            return [_compact_mission(m) for m in (await link("mission.status")).get("missions", [])]
        if what == "events":
            return await link("mission.events")
        if what == "holo":
            return await link("holo.status")
        return {"error": f"unknown {what}"}

    # ------------------------------------------------------------------ conversation

    def _on_text(self, chunk: str) -> None:
        self.hud.state.reply += chunk
        speak = (self.speaker is not None and self.speaker.enabled and not self._muted and not self.cfg.voice_muted
                 and not self.cfg.paused)
        self.hud.state.mode = "speaking" if speak else "idle"
        self.hud.touch(self.cfg.hud_linger_s)
        if speak:
            self._pending_sentence += chunk
            parts, self._pending_sentence = split_speech(self._pending_sentence, first=not self._spoke)
            for s in parts:
                self.speaker.say(s)
                self._spoke = True

    def _on_tool(self, name: str, args: dict[str, Any]) -> None:
        labels = {"start_job": f"starting job: {args.get('label', '')}", "stop_ship": "stopping",
                  "go": "starting the plan", "look": f"looking: {args.get('what', '')}",
                  "cancel_job": "cancelling a job", "resume_mission": "resuming",
                  "holo_attach": "setting up the holo table", "voice_settings": "adjusting my voice"}
        self._set(note=labels.get(name, name))
        self.say_line("tool", f"{name} {json.dumps(args)}")

    async def converse(self, text: str, event: bool = False) -> None:
        if not event:
            self.say_line("you", text)
            self._set(heard=text)
        self._set(mode="thinking", reply="", note="")
        self._pending_sentence = ""
        self._muted = False
        self._spoke = False
        try:
            reply = await self.brain.turn(text, self._on_text, self._on_tool)
            if self.speaker and self._pending_sentence.strip() and not self._muted and not self.cfg.voice_muted:
                self.speaker.say(self._pending_sentence)
            self._pending_sentence = ""
            self.say_line("vesper", reply)
            self._set(reply=reply or self.hud.state.reply)
        except Exception as e:
            self.say_line("error", f"{type(e).__name__}: {e}")
            self._set(note=f"brain error: {e}"[:120])
        finally:
            if not (self.speaker and self.speaker.busy):
                self._set(mode="idle")

    # ------------------------------------------------------------------ settings

    def settings(self) -> dict[str, Any]:
        return {"volume_percent": round(self.cfg.voice_volume * 100), "speed_percent": rate_pct(self.cfg.voice_rate),
                "muted": self.cfg.voice_muted, "hud_seconds": self.cfg.hud_linger_s}

    def apply_settings(self, changes: dict[str, Any], save: bool = True) -> dict[str, Any]:
        """Changes voice volume/speed/mute and HUD linger now, and keeps them in the settings file."""
        ch = {k: v for k, v in clamp_live(changes).items() if getattr(self.cfg, k) != v}
        for k, v in ch.items():
            setattr(self.cfg, k, v)
        if self.speaker is not None:
            self.speaker.volume = self.cfg.voice_volume
            if "voice_rate" in ch:
                self.speaker.set_rate(self.cfg.voice_rate)
            if ch.get("voice_muted") or ch.get("paused"):
                self.skip()
        if "paused" in ch:
            self.hud.paused = self.cfg.paused
            if self.cfg.paused and self.mic is not None and self.mic.recording:
                self.mic.end()
            self.hud.touch()
        if ch and save:
            try:
                save_live(ch)
                self._cfg_mtime = config_path().stat().st_mtime
            except OSError as e:
                self.say_line("system", f"settings not saved: {e}")
        if ch:
            self.say_line("system", "settings: " + json.dumps(self.settings()))
        return ch

    async def t_voice_settings(self, volume: float | None = None, speed: float | None = None,
                               muted: bool | None = None, hud_seconds: float | None = None) -> dict[str, Any]:
        self.apply_settings({"voice_volume": None if volume is None else float(volume) / 100,
                             "voice_rate": speed, "voice_muted": muted, "hud_linger_s": hud_seconds})
        return self.settings()

    COMMANDS_HELP = ("/volume 0-150  ·  /speed -50..100 (0 normal)  ·  /mute  ·  /unmute  ·  /hud 3-120 (seconds "
                     "the panel stays up)  ·  /settings  ·  /off, /on (all of Vesper, for a performance test)")

    async def switch_all(self, on: bool) -> str:
        """Everything of Vesper off or on at once (a performance test): her voice, HUD and keys here, the holo tables
        and the HUD in the game. The chat key stays, so /on can bring her back."""
        self.apply_settings({"paused": not on})
        try:
            await link("link.features", holo=on, hud=on)
            game = "holo tables and HUD " + ("on" if on else "off")
        except LinkError as e:
            game = f"the game's part did not switch ({e})"
        return ("Vesper on" if on else "Vesper off (type /on, or vesper perf on)") + f"; {game}"

    def command(self, text: str) -> str:
        """A typed /command (settings without asking her). Returns what to show."""
        name, _, arg = text[1:].strip().partition(" ")
        name, arg = name.lower(), arg.strip().rstrip("%")
        try:
            if name in ("volume", "vol") and arg:
                self.apply_settings({"voice_volume": float(arg) / 100})
            elif name in ("speed", "rate") and arg:
                self.apply_settings({"voice_rate": float(arg)})
            elif name == "mute":
                self.apply_settings({"voice_muted": True})
            elif name == "unmute":
                self.apply_settings({"voice_muted": False})
            elif name in ("hud", "linger") and arg:
                self.apply_settings({"hud_linger_s": float(arg)})
            elif name not in ("settings", "set"):
                return self.COMMANDS_HELP
        except ValueError:
            return self.COMMANDS_HELP
        s = self.settings()
        return (f"volume {s['volume_percent']}%  ·  speed {s['speed_percent']:+.0f}%  ·  "
                f"{'muted' if s['muted'] else 'voice on'}  ·  HUD {s['hud_seconds']:.0f} s")

    async def _watch_files(self) -> None:
        """Picks up the Vesper window: settings it saved, lines typed in it."""
        cp, ip = config_path(), inbox_path()
        try:
            self._cfg_mtime = cp.stat().st_mtime
        except OSError:
            pass
        try:
            self._inbox_at = ip.stat().st_size  # lines from before she started are old news
        except OSError:
            self._inbox_at = 0
        while True:
            await asyncio.sleep(0.5)
            try:
                m = cp.stat().st_mtime
                if m != self._cfg_mtime:
                    self._cfg_mtime = m
                    raw = json.loads(cp.read_text(encoding="utf-8-sig"))
                    self.apply_settings({k: raw[k] for k in LIVE_SETTINGS if k in raw}, save=False)
            except (OSError, ValueError):
                pass
            try:
                size = ip.stat().st_size
            except OSError:
                continue
            if size < self._inbox_at:
                self._inbox_at = 0
            if size > self._inbox_at:
                with ip.open("rb") as f:
                    f.seek(self._inbox_at)
                    data = f.read()
                end = data.rfind(b"\n") + 1  # whole lines only
                self._inbox_at += end
                for line in data[:end].decode("utf-8", "replace").splitlines():
                    try:
                        text = str(json.loads(line).get("text", "")).strip()
                    except (ValueError, AttributeError):
                        continue
                    if text:
                        await self.inputs.put(("typed", ("submit", text)))

    # ------------------------------------------------------------------ typing in game

    def open_typing(self) -> None:
        if self._typing is not None:
            return
        from .chatline import TypeCapture
        from .keys import vk_code
        close_vk = None
        try:
            close_vk = vk_code(self.cfg.chat[0]) if self.cfg.chat and "+" not in self.cfg.chat[0] else None
        except ValueError:
            pass
        cap = TypeCapture(self._typed_from_hook, close_vk)
        self._typing = cap
        if not cap.start():
            self._typing = None
            self._set(note="typing needs Windows: use the terminal or the Vesper window")
            return
        self.hud.state.typed = ""
        self.hud.touch(self.cfg.hud_linger_s)

    def close_typing(self) -> None:
        if self._typing is not None:
            self._typing.stop()
            self._typing = None
            self._typing_closed = time.time()
        self.hud.state.typed = None
        self.hud.touch(self.cfg.hud_linger_s)

    def _typed_from_hook(self, kind: str, text: str) -> None:
        if self.loop:
            self.loop.call_soon_threadsafe(self.inputs.put_nowait, ("typed", (kind, text)))

    def typed(self, kind: str, text: str) -> str | None:
        """A chat line event (the in-game line or the Vesper window). Returns the text for her when one was sent."""
        if kind == "edit":
            if self._typing is not None:
                self.hud.state.typed = text
                self.hud.touch(self.cfg.hud_linger_s)
            return None
        if self._typing is not None:
            self.close_typing()
        text = text.strip()
        if kind != "submit" or not text:
            return None
        if text.startswith("/"):
            self.say_line("you", text)
            if text.strip().lower() in ("/off", "/on"):
                return text.strip().lower()  # switched in the loop (it talks to the game)
            note = self.command(text)
            self.say_line("system", note)
            self._set(heard=text, note=note)
            return None
        return text

    # ------------------------------------------------------------------ input

    def _key(self, name: str, down: bool) -> None:
        if self.loop:
            self.loop.call_soon_threadsafe(self.inputs.put_nowait, ("key", (name, down)))

    def _stdin(self) -> None:
        """Typed lines from the terminal. The end of stdin does not quit (Ctrl+C does): a start with no console (hidden,
        from the launcher or a script) has an empty stdin, and Windows reports NUL as a terminal."""
        try:
            for line in sys.stdin or ():
                line = line.strip()
                if line and self.loop:  # like the chat line: /volume 80 and friends work here too
                    self.loop.call_soon_threadsafe(self.inputs.put_nowait, ("typed", ("submit", line)))
        except (OSError, ValueError):
            pass

    def skip(self) -> None:
        """Stops her voice now and for the rest of the reply she is still writing (the text keeps coming)."""
        if self.speaker is None:
            return
        self._muted = True
        self._pending_sentence = ""
        self.speaker.stop()
        if self.hud.state.mode == "speaking":
            self._set(mode="idle")

    def _voice_ready(self) -> None:
        """Loads the voice before the first reply; fetches the Kokoro model on first use (edge-tts meanwhile)."""
        from . import voice
        sp = self.speaker
        if sp is None:
            return
        if voice.is_kokoro(sp.voice) and not voice.kokoro_ready():
            sp.use(voice.EdgeVoice(voice.KOKORO_FALLBACK, self.cfg.voice_rate, self.cfg.voice_pitch))
            if not voice.fetch_kokoro(lambda m: self.say_line("system", m)):
                return
            try:
                sp.use(voice.KokoroVoice(sp.voice, self.cfg.voice_rate))
                self.say_line("system", f"voice: {sp.voice} (Kokoro)")
            except Exception as e:
                self.say_line("system", f"Kokoro voice unavailable: {e}")
            return
        sp.warm()

    def _speaking(self, on: bool) -> None:
        self.hud.state.mode = "speaking" if on else "idle"
        self.hud.touch(self.cfg.hud_linger_s)

    def _save_utterance(self, audio) -> None:
        """The last push-to-talk recording, for checking the microphone (``last_utterance.wav``)."""
        try:
            import wave

            import numpy as np
            with wave.open(str(data_dir() / "last_utterance.wav"), "wb") as w:
                w.setnchannels(1)
                w.setsampwidth(2)
                w.setframerate(16000)
                w.writeframes((np.clip(audio, -1, 1) * 32767).astype("<i2").tobytes())
        except Exception:
            pass

    async def _level_pump(self) -> None:
        while True:
            await asyncio.sleep(0.05)
            if self.mic is not None and self.mic.recording:
                self.hud.state.level = min(1.0, self.mic.level * 12)
                self.hud.touch(self.cfg.hud_linger_s)

    async def run(self, stdin: bool = True, until_idle: bool = False) -> None:
        self.loop = asyncio.get_running_loop()
        try:
            self.brain: Brain = make_brain(self.cfg, {
                "start_job": self.t_start_job, "cancel_job": self.t_cancel_job, "stop_ship": self.t_stop_ship,
                "go": self.t_go, "resume_mission": self.t_resume_mission, "look": self.t_look,
                "holo_attach": self.t_holo_attach, "voice_settings": self.t_voice_settings,
            }, self.snapshot)
            await self.brain.start()
        except BaseException as e:
            if getattr(self, "brain", None) is not None:
                await self.brain.close()  # the tool server and a half-started session
            if isinstance(e, BrainUnavailable):
                raise SystemExit(str(e)) from None
            raise
        try:
            await self._serve(stdin, until_idle)
        finally:
            await self.brain.close()

    async def _serve(self, stdin: bool, until_idle: bool) -> None:
        self.say_line("system", f"talking through {self.brain.label}")
        self.hud.paused = self.cfg.paused
        self.hud.start()
        self._set(mode="idle", reply="Vesper online.", note="")
        if self._want_voice and self.cfg.voice not in ("", "off"):
            from .voice import Speaker
            self.speaker = Speaker(self.cfg.voice, self.cfg.voice_rate, self.cfg.voice_pitch, self._speaking,
                                   log=lambda m: self.say_line("system", m), volume=self.cfg.voice_volume)
            threading.Thread(target=self._voice_ready, daemon=True, name="vesper-voice-load").start()
        if self._want_mic:
            from .voice import Microphone, Transcriber
            self.say_line("system", "loading speech model...")
            self.stt = await asyncio.to_thread(Transcriber, self.cfg.stt_model, self.cfg.resolved_stt_path())
            self.mic = Microphone(self.cfg.mic)
            self.mic.start()
            self.say_line("system", f"microphone: {self.mic.name}")
        if self._want_keys:
            from .keys import KeyWatcher
            self.keys = KeyWatcher({"ptt": self.cfg.ptt, "hud": self.cfg.hud, "read": self.cfg.read,
                                    "skip": self.cfg.skip, "chat": self.cfg.chat}, self._key)
            self.keys.start()
            self.say_line("system", f"hold {'/'.join(self.cfg.ptt)} to talk, {'/'.join(self.cfg.hud)} pins the HUD, "
                                    f"{'/'.join(self.cfg.read)} shows the full text, "
                                    f"{'/'.join(self.cfg.skip)} skips her voice, "
                                    f"{'/'.join(self.cfg.chat)} types to her")
        if stdin:
            threading.Thread(target=self._stdin, daemon=True, name="vesper-stdin").start()
        pump = asyncio.create_task(self._level_pump())
        watch = asyncio.create_task(self._watch_files())
        talks: set[asyncio.Task] = set()
        try:
            while True:
                kind, val = await self.inputs.get()
                if kind == "eof":
                    if not until_idle:
                        break
                    # wait for running turns and jobs, then their reports
                    while talks or self.jobs.active() or not self.inputs.empty():
                        if not self.inputs.empty():
                            k2, v2 = await self.inputs.get()
                            if k2 in ("text", "event"):
                                t = asyncio.create_task(self.converse(v2, event=k2 == "event"))
                                talks.add(t)
                                t.add_done_callback(talks.discard)
                        await asyncio.sleep(0.2)
                    break
                if kind == "typed":
                    if (text := self.typed(*val)) in ("/off", "/on"):
                        note = await self.switch_all(text == "/on")
                        self.say_line("system", note)
                        self._set(note=note)
                    elif text and self.cfg.paused:
                        self.say_line("system", "Vesper is switched off for a performance test: /on brings her back")
                    elif text:
                        t = asyncio.create_task(self.converse(text))
                        talks.add(t)
                        t.add_done_callback(talks.discard)
                    continue
                if kind == "key":
                    name, down = val
                    if name == "chat":
                        # open only: the line itself takes the key that closes it (it swallows the press, but the
                        # same press may still show here just after it closed)
                        if down and self._typing is None and time.time() - self._typing_closed > 0.5:
                            self.open_typing()
                        continue
                    if self._typing is not None or self.cfg.paused:
                        continue  # the keys belong to the line being typed (or she is switched off)
                    if name == "hud" and down:
                        self._set(pinned=not self.hud.state.pinned)
                    elif name == "read" and down:
                        self._set(full=not self.hud.state.full)
                    elif name == "skip" and down:
                        self.skip()
                    elif name == "ptt" and self.mic is not None:
                        if down:
                            if self.speaker:
                                self.speaker.stop()
                            self.mic.begin()
                            self._set(mode="listening", heard="", reply="", note="")
                        else:
                            audio = self.mic.end()
                            self._save_utterance(audio)
                            self._set(mode="transcribing", level=0.0)
                            text = await asyncio.to_thread(self.stt, audio) if self.stt else ""
                            if not text:
                                self._set(mode="idle", note="didn't catch that")
                                continue
                            t = asyncio.create_task(self.converse(text))
                            talks.add(t)
                            t.add_done_callback(talks.discard)
                elif kind in ("text", "event"):
                    t = asyncio.create_task(self.converse(val, event=kind == "event"))
                    talks.add(t)
                    t.add_done_callback(talks.discard)
        finally:
            pump.cancel()
            watch.cancel()
            self.close_typing()
            if self.speaker:
                while self.speaker.busy:
                    await asyncio.sleep(0.1)
                self.speaker.close()
            if self.keys:
                self.keys.stop()
            if self.mic:
                self.mic.close()
            for t in list(talks):
                t.cancel()
            for j in self.jobs.active():
                await self.jobs.cancel(j.id)
            self.hud.stop()
            await asyncio.sleep(0.3)
