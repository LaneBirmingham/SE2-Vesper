"""Background jobs: real work handed to a coding agent (Claude Code, headless) that drives the ``vesper`` CLI.

Each job has a short label for the HUD ("Orbit the base rock"), a live one-line activity from the agent's stream
("vesper mission check"), and a final report that goes back to Vesper to relay in her own words.
"""

from __future__ import annotations

import asyncio
import itertools
import re
import json
import os
import shutil
import time
from collections.abc import Awaitable, Callable
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any

from .config import Config, data_dir

WORKER_BRIEF = """You are the background worker behind Vesper, the voice companion of a Space Engineers 2 player.
Vesper talked to the player and handed you this job. Work in this repository (SE2 Vesper) with the
`uv run vesper ...` CLI (live game: `vesper live|mission|holo`; ships, blueprints and world saves: the rest).

Rules:
- The player is in the game right now. Never launch, close or restart the game, never install or enable the plugin.
- Be quick: this is a voice conversation and the player is waiting. The live situation and the mission reference
  below were read for you just now: use them, do not re-read them. Run as few commands as you can (chain them in
  one Bash call). Bash is your shell. No code changes to this repository.
- Missions: you have what you need below (no skill to load). Write the spec with the Write tool to {scratch}/<name>.json, run
  `uv run vesper mission check <file>` (it shows the plan on the holo table). Start it only when the job says the
  player wants it flown now and the check is OK; otherwise leave the proposal up and report that it is waiting for
  their go. Never fly through a check error.
- Ship setup, blueprints, world saves (groups, hotbars, names, block settings): load the se2-vesper skill first.
  World/blueprint edits only through the CLI (it refuses while the game has the world loaded: report that).
- Game facts: the top speed is 300 m/s in SE2 ("full speed", "max speed", "flat out" mean 300; 100 was Space
  Engineers 1). `uv run vesper live grid <ship>` says how long and how far a burn to 300 takes. A cockpit speed
  limiter on the ship is lifted while a mission flies. To reach 300 a mission needs limits.max_speed 300.
- Knowledge: Vesper knows asteroids only within 20 km of a holo table (its scan) or where one scanned before;
  planets, stations, grids whose antenna reaches the player or a table, and own ships anywhere. `live asteroids`
  and `live grids` list only what is known (each says known_by); do not go looking past that (no include_unknown)
  and never plan with positions of things Vesper does not know. Plans may go anywhere and have no distance limit,
  but they steer only round known things: `mission check` warns per step about uncharted space ("N km of it is
  through uncharted space"). Keep those warnings in your report, plainly: nothing is known out there and the ship
  could hit something. Relative flights need no coordinates: goto {{"ahead": m, "right": m, "up": m}} (from where it
  starts, along the way it moves or its nose), {{"do": "coast", "distance": m}} after a step with end_speed and
  dampeners false, {{"do": "stop"}} to turn round and brake.
- One ship per job: plan and fly only the ship this job is for. Other jobs may be planning other ships at the same
  time, for one go; each ship's `mission check` replaces only that ship's plan on the table, so the plans stand side
  by side. Never start, clear or change another ship's plan (`vesper holo clear --drone <ship>` clears only yours).
- Finish with a short plain report (2 to 4 sentences, no markdown, no tables, no ids or coordinates: "the nearest
  rock", not "asteroid 21634:2") of what you found or did and anything
  the player must decide. Vesper reads it to them.

Live situation (read {age:.0f} s before this job started):
{situation}

Mission reference (`vesper mission help`):
{mission_doc}
Job: {label}{ship_line}
{task}
"""


@dataclass
class Job:
    id: int
    label: str
    task: str
    ship: str = ""  # the one ship this job plans or flies (one job per ship), "" when it is not about one ship
    state: str = "queued"  # queued | running | done | failed | cancelled
    activity: str = "starting"
    report: str = ""
    situation: str = ""  # the live game as Vesper saw it when she started the job
    situation_time: float = field(default_factory=time.time)
    started: float = field(default_factory=time.time)
    ended: float | None = None
    cost_usd: float | None = None
    _proc: asyncio.subprocess.Process | None = None

    @property
    def active(self) -> bool:
        return self.state in ("queued", "running")

    @property
    def elapsed(self) -> float:
        return (self.ended or time.time()) - self.started

    def view(self) -> dict[str, Any]:
        return {"id": self.id, "label": self.label, "ship": self.ship, "state": self.state, "activity": self.activity,
                "elapsed": round(self.elapsed), "report": self.report[:2000]}


def _short_command(cmd: str) -> str:
    """A shell command as a HUD line: the vesper part of it ("vesper mission check"), else its start."""
    segments = [s.strip() for s in re.split(r"&&|\|\||;|\|", " ".join(cmd.split())) if s.strip()]
    segments = [s for s in segments if not s.startswith("cd ")] or segments or [""]
    seg = next((s for s in segments if "vesper " in s), segments[0])
    if "vesper " in seg:
        words = [w for w in seg[seg.index("vesper "):].split() if not w.startswith("-")]
        return " ".join(w for w in words[:4] if not w.startswith(("C:", "E:", "/", "\"", "'", "{", "[")))
    return seg[:48]


def describe_event(ev: dict[str, Any]) -> str | None:
    """One HUD line from a stream-json event of the agent, or None."""
    if ev.get("type") != "assistant":
        return None
    for part in reversed(ev.get("message", {}).get("content", [])):
        if part.get("type") == "tool_use":
            name, inp = part.get("name", ""), part.get("input", {})
            if name == "Bash":
                return _short_command(inp.get("command", ""))
            if name in ("Read", "Write", "Edit"):
                return f"{name.lower()} {Path(inp.get('file_path', '')).name}"
            if name in ("Grep", "Glob"):
                return "searching"
            if name == "Skill":
                return "loading the ship skill"
            return name
        if part.get("type") == "text" and part.get("text", "").strip():
            t = part["text"].strip().splitlines()[0]
            return t[:70]
    return None


class JobManager:
    def __init__(self, cfg: Config, repo: Path, on_change: Callable[[], None],
                 on_finished: Callable[[Job], Awaitable[None]]):
        self._cfg = cfg
        self._repo = repo
        self._on_change = on_change
        self._on_finished = on_finished
        self._ids = itertools.count(1)
        self.jobs: list[Job] = []
        self._scratch = data_dir() / "jobs"
        self._scratch.mkdir(parents=True, exist_ok=True)

    def active(self) -> list[Job]:
        return [j for j in self.jobs if j.active]

    def recent(self, seconds: float = 90) -> list[Job]:
        now = time.time()
        return [j for j in self.jobs if j.active or (j.ended and now - j.ended < seconds)]

    def get(self, job_id: int) -> Job | None:
        return next((j for j in self.jobs if j.id == job_id), None)

    def start(self, label: str, task: str, situation: str = "", situation_time: float | None = None,
              ship: str = "") -> Job:
        ship = " ".join(ship.split())
        if ship and (busy := next((j for j in self.active() if j.ship.casefold() == ship.casefold()), None)):
            raise RuntimeError(f"job #{busy.id} \"{busy.label}\" is already working on {busy.ship} (one job per ship): "
                               "wait for its report, or cancel it first")
        if len(self.active()) >= self._cfg.max_jobs:
            raise RuntimeError(f"{len(self.active())} jobs are already running (max {self._cfg.max_jobs})")
        job = Job(next(self._ids), label.strip()[:48] or "job", task.strip(), ship=ship, situation=situation)
        if situation_time is not None:
            job.situation_time = situation_time
        self.jobs.append(job)
        asyncio.get_running_loop().create_task(self._run(job))
        self._on_change()
        return job

    async def cancel(self, job_id: int) -> bool:
        job = self.get(job_id)
        if job is None or not job.active:
            return False
        job.state = "cancelled"
        job.activity = "cancelled"
        if job._proc and job._proc.returncode is None:
            try:
                job._proc.kill()
            except ProcessLookupError:
                pass
        self._on_change()
        return True

    def prompt(self, job: Job) -> str:
        from ..link.commands import MISSION_DOC
        return WORKER_BRIEF.format(label=job.label, task=job.task, ship_line=f" (ship: {job.ship})" if job.ship else "",
                                   scratch=Path(os.path.realpath(self._scratch)).as_posix(),
                                   situation=job.situation or "(not available: read it with the CLI)",
                                   age=max(0.0, job.started - job.situation_time), mission_doc=MISSION_DOC)

    def _command(self, job: Job) -> list[str]:
        """The headless agent, kept lean: only the tools it needs (no MCP servers, no user plugins or hooks), so it
        starts in a few seconds and does not spend turns on tools it may not use. The prompt goes in on stdin."""
        exe = shutil.which(self._cfg.agent) or self._cfg.agent
        cmd = [exe, "-p", "--output-format", "stream-json", "--verbose", "--permission-mode", "acceptEdits",
               "--tools", ",".join(self._cfg.agent_builtin_tools), "--allowedTools", *self._cfg.agent_tools,
               "--strict-mcp-config", "--setting-sources", "project,local", "--no-session-persistence"]
        if self._cfg.agent_model:
            cmd += ["--model", self._cfg.agent_model]
        if self._cfg.agent_effort:
            cmd += ["--effort", self._cfg.agent_effort]
        return cmd

    async def _run(self, job: Job) -> None:
        job.state = "running"
        log = (self._scratch / f"job-{int(job.started)}-{job.id}.jsonl").open("w", encoding="utf-8")
        try:
            env = dict(os.environ)
            env.pop("CLAUDECODE", None)  # a nested session would refuse to start
            job._proc = await asyncio.create_subprocess_exec(
                *self._command(job), cwd=str(self._repo), env=env, stdin=asyncio.subprocess.PIPE,
                stdout=asyncio.subprocess.PIPE, stderr=asyncio.subprocess.STDOUT, limit=16 * 1024 * 1024)
            assert job._proc.stdin is not None
            job._proc.stdin.write(self.prompt(job).encode("utf-8"))
            await job._proc.stdin.drain()
            job._proc.stdin.close()
            self._on_change()
            result: dict[str, Any] | None = None
            assert job._proc.stdout is not None
            async with asyncio.timeout(self._cfg.job_timeout_s):
                async for raw in job._proc.stdout:
                    line = raw.decode("utf-8", "replace").strip()
                    if not line:
                        continue
                    log.write(line + "\n")
                    try:
                        ev = json.loads(line)
                    except json.JSONDecodeError:
                        continue
                    if ev.get("type") == "result":
                        result = ev
                    elif (d := describe_event(ev)) and job.state == "running":
                        job.activity = d
                        self._on_change()
            await job._proc.wait()
            if job.state == "cancelled":
                return
            if result and not result.get("is_error"):
                job.state, job.report = "done", (result.get("result") or "").strip() or "Done, nothing to report."
            else:
                job.state = "failed"
                job.report = (result or {}).get("result") or f"the agent exited with code {job._proc.returncode}"
            job.cost_usd = (result or {}).get("total_cost_usd")
            job.activity = "finished" if job.state == "done" else "failed"
        except TimeoutError:
            job.state, job.activity, job.report = "failed", "timed out", f"it ran past {self._cfg.job_timeout_s} s"
            if job._proc and job._proc.returncode is None:
                job._proc.kill()
        except Exception as e:
            job.state, job.activity, job.report = "failed", "failed", f"{type(e).__name__}: {e}"
        finally:
            log.close()
            job.ended = time.time()
            self._on_change()
        if job.state in ("done", "failed"):
            await self._on_finished(job)
