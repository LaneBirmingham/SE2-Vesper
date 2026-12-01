"""``vesper``: command line companion for Space Engineers 2 blueprints and ships in world saves, and (through the
Vesper Link game plugin) the live game: ship state and autonomous drone missions (``vesper link|live|mission``).

Read commands print compact text (or JSON with ``--json``). Edit commands write the blueprint (or the world save) in
place after backing it up to ``%APPDATA%/SpaceEngineers2/VesperBackups`` (``--out NAME`` writes a new blueprint
instead, ``--dry-run`` writes nothing). Ships in worlds are only written while the game does not have that world
loaded.
"""

from __future__ import annotations

import argparse
import json
import shutil
import sys
from collections import Counter
from pathlib import Path
from typing import Any

from . import __version__, paths
from .blueprint import SELECTOR_HELP, Blueprint, BlueprintError, list_blueprints, select_blocks
from .game.catalog import load_catalog
from .game.running import describe_game, sessions
from .companion import commands as companion_commands
from .link import commands as link_commands
from .link.client import LinkError
from .link.plugin import PluginError
from . import perf as perf_commands
from .spec import (apply_spec, available_actions, find_group_any, resolve_controllers, strip_notes,
                   suggest_spec)
from .vrb import ArchiveError, CodecError
from .world import (World, WorldShip, list_worlds, open_target, restore_world, split_target, world_backups,
                    world_ships)

EPILOG = SELECTOR_HELP + """
Toolbar slots are PAGE.SLOT (1-based; slot 10 is the 0 key), e.g. 1.3.
Targets: a blueprint (folder name, display name, a unique part of it, or a path) or a ship in a world save as
"<world>/<ship>" (e.g. "Verdure/ForkLift"; see `vesper worlds`, `vesper ships <world>`). World ships are edited in
the save the game loads next, and only while the game does not have that world loaded (main menu or closed is fine).
"""


class Out:
    def __init__(self, as_json: bool):
        self.as_json = as_json

    def emit(self, data: Any, text: str | None = None) -> None:
        if self.as_json:
            print(json.dumps(data, indent=1, ensure_ascii=False, default=str))
        elif text is not None:
            print(text)


def _catalog(args):
    try:
        return load_catalog(rebuild=getattr(args, "rebuild", False),
                            log=(lambda m: print(m, file=sys.stderr)) if not args.json else None)
    except (paths.NotFound, FileNotFoundError) as e:
        print(f"warning: block catalog unavailable ({e}); names and some features are limited", file=sys.stderr)
        return None


def _open(args) -> Blueprint:
    return open_target(args.blueprint, catalog=_catalog(args))


def _plural(n: int, word: str) -> str:
    return f"{n} {word}{'' if n == 1 else 's'}"


def _table(rows: list[list[Any]], header: list[str] | None = None) -> str:
    rows = [[("" if c is None else str(c)) for c in r] for r in rows]
    if header:
        rows = [header] + rows
    if not rows:
        return ""
    widths = [max(len(r[i]) for r in rows if i < len(r)) for i in range(max(len(r) for r in rows))]
    lines = ["  ".join(c.ljust(widths[i]) for i, c in enumerate(r)).rstrip() for r in rows]
    if header:
        lines.insert(1, "  ".join("-" * w for w in widths))
    return "\n".join(lines)


def _save(bp: Blueprint, args, out: Out, report: dict[str, Any]) -> None:
    issues = bp.validate()
    if issues:
        report["issues"] = issues
    if args.dry_run:
        report["saved"] = False
    else:
        if isinstance(bp, WorldShip):
            bp.skip_game_check = args.skip_game_check
        report.update(bp.save(args.out, backup=not args.no_backup, new_name=getattr(args, "name", None) if args.out else None))
        report["saved"] = True
    text = []
    for c in report.get("changes", []):
        text.append(f"  {c}")
    for w in report.get("warnings", []):
        text.append(f"  warning: {w}")
    for i in report.get("issues", []):
        text.append(f"  issue: {i}")
    for g in report.get("pruned_empty_groups", []):
        text.append(f"  dropped empty group {g!r}")
    if report["saved"]:
        where = f" ({report['version']})" if report.get("version") else ""
        text.append(f"saved {report['path']}{where}"
                    + (f" (backup: {report['backup']})" if report.get("backup") else ""))
        if isinstance(bp, WorldShip):
            text.append("load the world to see the changes")
    else:
        text.append("dry run: nothing written")
    out.emit(report, "\n".join(text))


# ---------------------------------------------------------------------------------------------
# read commands
# ---------------------------------------------------------------------------------------------

def cmd_worlds(args, out: Out) -> None:
    ws = list_worlds()
    table = _table([[w["name"], w["folder"], w.get("loads", "")] for w in ws], ["world", "folder", "loads next"])
    out.emit(ws, (table or f"no worlds in {paths.saves_dir()}") + f"\ngame: {describe_game()}")


def cmd_ships(args, out: Out) -> None:
    world = World.resolve(args.world)
    v, why, _doc, _stat, ships = world_ships(world, _catalog(args))
    shown = ships if args.all else [s for s in ships if (s.controllers or s.groups) and not s.npc]
    names = Counter(s.name for s in shown)
    rows, entries = [], []
    for s in shown:
        target = f"{world.name}/{s.ref if names[s.name] > 1 else s.name}"
        rows.append([s.name, target, s.blocks, len(s.grids), s.controllers, s.groups, "npc" if s.npc else ""])
        entries.append(s.to_dict() | {"target": target})
    hidden = len(ships) - len(shown)
    data = {"world": world.display_name, "folder": world.name, "version": v.label, "why": why, "ships": entries}
    out.emit(data, f"{world.display_name}: edits go to the {v.label} ({why})\n"
             + (_table(rows, ["ship", "target", "blocks", "grids", "toolbars", "groups", ""]) or "no ships")
             + (f"\n{hidden} more (NPC grids, debris, grids without toolbars or groups): --all" if hidden else ""))


def cmd_game(args, out: Out) -> None:
    ss = sessions()
    data = [{"pid": s.pid, "state": s.state, "worlds": sorted(s.worlds), "log": str(s.log) if s.log else None}
            for s in ss]
    out.emit(data, "\n".join(s.describe() for s in ss) or "Space Engineers 2 is not running")


def cmd_blueprints(args, out: Out) -> None:
    bps = list_blueprints()
    out.emit(bps, _table([[b["name"], b.get("blocks"), b.get("pcu"), b["modified"], Path(b["path"]).name]
                          for b in bps], ["name", "blocks", "pcu", "modified", "folder"])
             or f"no blueprints in {paths.blueprints_dir()}")


def cmd_info(args, out: Out) -> None:
    bp = _open(args)
    mc = bp.main_controller()
    grids = []
    for g in bp.grids:
        blocks = g.blocks
        term = [b for b in blocks if b.is_terminal]
        thrust = Counter(bp.ship_direction(b.thrust_direction) for b in term if b.thrust_direction)
        grids.append({"index": g.index, "name": g.name, "blocks": len(blocks), "terminal_blocks": len(term),
                      "groups": [x.path_str for x in g.all_groups()],
                      "thrusters_by_push_direction": dict(thrust),
                      "families": dict(Counter(b.family for b in term).most_common())})
    ctrls = []
    for c in bp.controllers():
        v = c.toolbar.view()
        ctrls.append({"ref": c.ref, "name": c.name, "main": c == mc, "pages": c.toolbar.shape[0],
                      "slots_per_page": c.toolbar.shape[1], "used_slots": sum(1 for x in v if x.target_kind != "empty")})
    data = {"name": bp.name, "kind": bp.KIND, "folder": str(bp.folder), "game_version": bp.game_version,
            "grids": grids, "controllers": ctrls, "issues": bp.validate()}
    if isinstance(bp, WorldShip):
        data.update({"world": bp.world.display_name, "world_folder": bp.world.name, "editing": bp.version.label,
                     "editing_reason": bp.version_reason, "game": bp.game_status()})
        lines = [f"{bp.name}  (ship in world {bp.world.display_name!r}, saved by game {bp.game_version})",
                 f"edits go to the {bp.version.label}: {bp.version_reason}",
                 f"game: {data['game']}"]
    else:
        data["pastes_as"] = bp.name
        lines = [f"{bp.name}  (folder {bp.folder.name!r}, saved by game {bp.game_version}; "
                 f"pastes as a ship named {bp.name!r})"]
    for g in grids:
        lines.append(f"grid {g['index']} {g['name']!r}: {g['blocks']} blocks, {g['terminal_blocks']} terminal")
        if g["thrusters_by_push_direction"]:
            lines.append("  thrusters (push direction): " + ", ".join(f"{k} {v}" for k, v in g["thrusters_by_push_direction"].items()))
        if g["families"]:
            lines.append("  terminal blocks: " + ", ".join(f"{k or '?'} {v}" for k, v in g["families"].items()))
        lines.append("  groups: " + (", ".join(g["groups"]) or "(none)"))
    for c in ctrls:
        lines.append(f"toolbar {c['ref']} {c['name']}{' [main]' if c['main'] else ''}: "
                     f"{c['used_slots']} of {c['pages'] * c['slots_per_page']} slots used ({c['pages']}x{c['slots_per_page']})")
    for i in data["issues"]:
        lines.append(f"issue: {i}")
    out.emit(data, "\n".join(lines))


def cmd_blocks(args, out: Out) -> None:
    bp = _open(args)
    sel = select_blocks(bp, args.selector)
    if not args.all and not args.selector:
        sel = [b for b in sel if b.is_terminal]
    rows, data = [], []
    for b in sel:
        g = b.grid.group_of(b)
        td = b.thrust_direction
        d = {"ref": b.ref, "name": b.name, "type": b.type_name, "family": b.family,
             "group": g.path_str if g else None,
             "thrust": bp.ship_direction(td) if td else None,
             "facing": bp.ship_direction(b.direction("Forward")),
             "custom_name": b.has_custom_name, "toolbar": b.toolbar is not None}
        data.append(d)
        rows.append([b.ref, b.name, b.type_name, d["group"] or "",
                     (f"pushes {d['thrust']}" if td else ""), "has toolbar" if d["toolbar"] else ""])
    out.emit(data, (_table(rows, ["ref", "name", "type", "group", "thrust", "notes"]) if rows else "no blocks match")
             + (f"\n{_plural(len(sel), 'block')}" if len(sel) > 15 else ""))


def cmd_actions(args, out: Out) -> None:
    bp = _open(args)
    if args.group:
        blocks = find_group_any(bp, args.group).all_blocks()
    else:
        blocks = select_blocks(bp, args.selector)
    if not blocks:
        raise BlueprintError("no blocks selected")
    acts, support = available_actions(blocks)
    data, rows = [], []
    for a in acts:
        n = support[(a.kind, a.detail_model, a.member)]
        label = bp.catalog.text(a.label) if bp.catalog else a.label
        opts = [k if l == k else f"{k} ({l})" for k, _n, l in bp.enum_options(a)] if a.enum else None
        vt = a.value_type.rsplit(".", 1)[-1] if a.value_type else ""
        data.append({"action": a.key, "kind": a.kind, "label": label, "value_type": a.value_type,
                     "options": opts, "range": a.range, "blocks": n})
        extra = f"one of {opts}" if opts else (vt if a.kind == "set" else "")
        if a.range and a.kind == "set":
            extra += f" {a.range[0]}..{a.range[1]}"
        rows.append([a.kind, a.key, label, extra, f"{n}/{len(blocks)}" if n != len(blocks) else ""])
    names = Counter(b.type_name for b in blocks)
    head = f"{_plural(len(blocks), 'block')}: " + ", ".join(f"{v} x {k}" for k, v in names.most_common(6))
    out.emit(data, head + "\n" + _table(rows, ["kind", "action", "label", "value", "support"]))


def cmd_groups(args, out: Out) -> None:
    bp = _open(args)
    data, lines = [], []
    for g in bp.grids:
        for grp in g.all_groups():
            blocks = grp.all_blocks()
            data.append({"grid": g.index, "path": grp.path_str, "direct_blocks": [b.ref for b in grp.blocks],
                         "total_blocks": len(blocks), "show_in_terminal": grp.show_in_terminal})
            types = Counter(b.type_name for b in blocks)
            indent = "  " * (len(grp.path) - 1)
            lines.append(f"{indent}{grp.name} ({len(blocks)}; grid {g.index}): "
                         + ", ".join(f"{v} x {k}" for k, v in types.most_common(4)))
    out.emit(data, "\n".join(lines) or "no groups")


def cmd_toolbar_show(args, out: Out) -> None:
    bp = _open(args)
    ctrls = bp.controllers() if args.controller == "all" else resolve_controllers(bp, args.controller)
    data, lines = [], []
    for c in ctrls:
        tb = c.toolbar
        views = tb.view()
        used = [v for v in views if v.target_kind != "empty"]
        data.append({"controller": c.ref, "name": c.name, "pages": tb.shape[0], "slots_per_page": tb.shape[1],
                     "tiles": [v.__dict__ | {"slot": f"{v.page}.{v.slot}"} for v in (views if args.empty else used)]})
        lines.append(f"{c.ref} {c.name} ({tb.shape[0]} pages x {tb.shape[1]} slots)")
        pages = {v.page for v in used} | ({args.page} if args.page else set())
        for p in sorted(pages):
            if args.page and p != args.page:
                continue
            for v in views:
                if v.page == p and (v.target_kind != "empty" or args.empty):
                    lines.append(f"  {v.page}.{v.slot:<2} {v.in_game() or '(empty)':<34} [{v.describe()}]"
                                 + ("" if v.valid in (None, True) else "  INVALID"))
        if not used:
            lines.append("  (empty)")
    out.emit(data, "\n".join(lines))


def cmd_validate(args, out: Out) -> None:
    bp = _open(args)
    issues = bp.validate()
    out.emit({"issues": issues}, "\n".join(f"issue: {i}" for i in issues) or "no issues")


def cmd_suggest(args, out: Out) -> None:
    bp = _open(args)
    spec = suggest_spec(bp, args.grid, include_grouped=args.include_grouped)
    text = json.dumps(spec if not args.no_notes else strip_notes(spec), indent=2, ensure_ascii=False)
    if args.output:
        Path(args.output).write_text(text + "\n", encoding="utf-8")
        print(f"wrote {args.output}", file=sys.stderr)
    else:
        print(text)


# ---------------------------------------------------------------------------------------------
# edit commands (all go through apply_spec)
# ---------------------------------------------------------------------------------------------

def _run_spec(args, out: Out, spec: dict[str, Any]) -> None:
    bp = _open(args)
    rep = apply_spec(bp, spec)
    _save(bp, args, out, rep.to_dict())


def cmd_apply(args, out: Out) -> None:
    raw = sys.stdin.read() if args.spec == "-" else Path(args.spec).read_text(encoding="utf-8-sig")
    try:
        spec = json.loads(raw)
    except json.JSONDecodeError as e:
        raise BlueprintError(f"spec is not valid JSON: {e}") from None
    _run_spec(args, out, spec)


def cmd_group(args, out: Out) -> None:
    g: dict[str, Any] = {"path": args.path}
    if args.grid is not None:
        g["grid"] = args.grid
    if args.group_cmd == "delete":
        g["delete"] = True
    elif args.group_cmd == "rename":
        g["rename"] = args.new_name
    else:
        g["select"] = args.selector
        g["mode"] = args.group_cmd
    _run_spec(args, out, {"groups": [g]})


def cmd_toolbar_set(args, out: Out) -> None:
    slot: dict[str, Any] = {"slot": args.slot}
    targets = [x for x in (args.group, args.block, args.tool) if x]
    if len(targets) != 1:
        raise BlueprintError("give exactly one of --group, --block or --tool")
    if args.group:
        slot["group"] = args.group
    if args.block:
        slot["block"] = args.block
    if args.tool:
        slot["tool"] = args.tool
    if args.action:
        slot["action"] = args.action
    if args.kind:
        slot["kind"] = args.kind
    if args.value is not None:
        slot["value"] = args.value
    _run_spec(args, out, {"toolbars": [{"controller": args.controller, "slots": [slot]}]})


def cmd_toolbar_clear(args, out: Out) -> None:
    t: dict[str, Any] = {"controller": args.controller}
    if args.page:
        t["clear"] = args.page
    t["slots"] = [{"slot": s, "clear": True} for s in args.slots]
    if not args.page and not args.slots:
        raise BlueprintError("give slots (1.3 1.4) or --page N")
    _run_spec(args, out, {"toolbars": [t]})


def cmd_rename(args, out: Out) -> None:
    _run_spec(args, out, {"renames": [{"select": args.selector, "name": args.new_name}]})


def cmd_rename_grid(args, out: Out) -> None:
    _run_spec(args, out, {"rename_grids": {args.grid: args.new_name}})


def cmd_rename_blueprint(args, out: Out) -> None:
    _run_spec(args, out, {"rename_blueprint": args.new_name})


# ---------------------------------------------------------------------------------------------
# backups, catalog, raw files
# ---------------------------------------------------------------------------------------------

def _backups_for(folder: Path) -> list[Path]:
    import re

    root = paths.data_dir() / "VesperBackups"
    if not root.exists():
        return []
    pat = re.compile(re.escape(folder.name) + r"-\d{8}-\d{6}(-\d+)?")
    return sorted((d for d in root.iterdir() if d.is_dir() and pat.fullmatch(d.name)),
                  key=lambda d: d.name, reverse=True)


def _world_of(ref: str) -> World | None:
    """The world named by a world target ("<world>" or "<world>/<ship>"); None for blueprints."""
    if not ref.startswith("world:"):
        try:
            Blueprint.resolve_folder(ref)
            return None
        except BlueprintError:
            pass
    target = split_target(ref)
    if target is not None:
        return target[0]
    try:
        return World.resolve(ref.removeprefix("world:"))
    except BlueprintError:
        return None


def cmd_backups(args, out: Out) -> None:
    world = _world_of(args.blueprint)
    bks = world_backups(world) if world else _backups_for(Blueprint.resolve_folder(args.blueprint))
    out.emit([str(b) for b in bks], "\n".join(str(b) for b in bks) or "no backups")


def cmd_restore(args, out: Out) -> None:
    world = _world_of(args.blueprint)
    if world is not None:
        res = restore_world(world, Path(args.backup) if args.backup else None, skip_game_check=args.skip_game_check)
        out.emit(res, f"restored {res['to']} from {Path(res['restored']).name} "
                      f"(the version it replaced is backed up in {res['previous_saved_as']})"
                 + (f"\nwarning: {res['warning']}" if res.get("warning") else ""))
        return
    folder = Blueprint.resolve_folder(args.blueprint)
    bks = _backups_for(folder)
    src = Path(args.backup) if args.backup else (bks[0] if bks else None)
    if src is None or not (src / "grid.json.vrb").exists():
        raise BlueprintError(f"no backup to restore for {folder.name}")
    safety = Blueprint.open(folder).backup()
    for f in ("grid.json.vrb", ".container-info"):
        if (src / f).exists():
            shutil.copy2(src / f, folder / f)
    out.emit({"restored": str(src), "previous_saved_as": str(safety)},
             f"restored {folder.name} from {src.name} (current version backed up to {safety.name})")


def cmd_catalog(args, out: Out) -> None:
    cat = _catalog(args)
    if cat is None:
        raise BlueprintError("catalog unavailable")
    term = (args.search or "").lower()
    rows, data = [], []
    for b in cat.blocks.values():
        name = cat.block_name(b.composite)
        if term and term not in name.lower() and term not in b.path.lower():
            continue
        data.append({"name": name, "path": b.path, "composite": b.composite, "kind": cat.kind_name(b.kind)})
        rows.append([name, b.path])
    rows.sort()
    out.emit(data, f"{len(rows)} block types (game {cat.game_version})\n" + _table(rows, ["name", "path"]))


SKILL_NAME = "se2-vesper"
SKILL_TARGETS = {
    "claude": Path.home() / ".claude" / "skills",
    "codex": Path.home() / ".codex" / "skills",
    "agents": Path.home() / ".agents" / "skills",
}


def _repo_root() -> Path | None:
    root = Path(__file__).resolve().parents[2]
    return root if (root / "pyproject.toml").exists() and (root / "src" / "se2_vesper").exists() else None


def install_skill(dest_root: Path, command_note: str | None) -> Path:
    from importlib import resources

    src = Path(str(resources.files("se2_vesper") / "skill"))
    dest = dest_root / SKILL_NAME
    if dest.exists():
        shutil.rmtree(dest)
    shutil.copytree(src, dest, ignore=shutil.ignore_patterns("__pycache__"))
    if command_note:
        md = dest / "SKILL.md"
        md.write_text(md.read_text(encoding="utf-8").replace("<!-- vesper-command -->", command_note), encoding="utf-8")
    return dest


def cmd_install_skill(args, out: Out) -> None:
    repo = _repo_root()
    if args.project:
        if repo is None:
            raise BlueprintError("--project needs a source checkout of SE2-Vesper")
        dests = [repo / ".claude" / "skills", repo / ".agents" / "skills"]
        note = None  # inside the repo `uv run vesper` works
    else:
        dests = [Path(args.dir)] if args.dir else [SKILL_TARGETS[a] for a in (args.agent or ["claude"])]
        found = shutil.which("vesper")
        # `uv run` puts the project venv on PATH; only a shim outside the running environment is global
        on_path = bool(found) and not Path(found).resolve().is_relative_to(Path(sys.prefix).resolve())
        if on_path:
            note = "On this machine `vesper` is on PATH."
        elif repo is not None:
            note = f'On this machine run it as: `uv run --project "{repo}" vesper <command>`'
        else:
            note = "On this machine run it as: `python -m se2_vesper.cli <command>`"
    done = [str(install_skill(d, note)) for d in dests]
    out.emit({"installed": done}, "\n".join(f"installed skill to {d}" for d in done))


def cmd_vrb_dump(args, out: Out) -> None:
    from .vrb import load
    from .vrb.jsonview import to_json

    doc = load(args.file)
    j = {"$root_type": doc.root_type_name, "$bundles": {b.name: ".".join(map(str, b.version)) for b in doc.bundles},
         "value": to_json(doc.model, doc.root_schema, doc.root)}
    text = json.dumps(j, indent=1, ensure_ascii=False)
    if args.output:
        Path(args.output).write_text(text, encoding="utf-8")
        print(f"wrote {args.output}", file=sys.stderr)
    else:
        print(text)


def cmd_vrb_pack(args, out: Out) -> None:
    """Re-encode an edited JSON dump into the original archive (type table and bundles are kept)."""
    from .vrb import load
    from .vrb.jsonview import from_json

    doc = load(args.original)
    j = json.loads(Path(args.dump).read_text(encoding="utf-8"))
    doc.root = from_json(doc.model, doc.root_schema, j["value"] if "value" in j else j)
    data = doc.encode()
    from .vrb import decode

    decode(data)
    Path(args.output).write_bytes(data)
    out.emit({"written": args.output, "bytes": len(data)}, f"wrote {args.output} ({len(data)} bytes)")


# ---------------------------------------------------------------------------------------------

def build_parser() -> argparse.ArgumentParser:
    p = argparse.ArgumentParser(prog="vesper", description="Space Engineers 2 ship companion (blueprints and world saves)",
                                epilog=EPILOG, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--json", action="store_true", help="machine-readable output")
    p.add_argument("--version", action="version", version=f"vesper {__version__}")
    sub = p.add_subparsers(dest="cmd", required=True, metavar="COMMAND")

    def cmd(name, fn, help, edit=False, bp=True, **kw):
        sp = sub.add_parser(name, help=help, description=help, epilog=EPILOG,
                            formatter_class=argparse.RawDescriptionHelpFormatter, **kw)
        sp.set_defaults(fn=fn)
        if bp:
            sp.add_argument("blueprint", metavar="target", help="blueprint (name, folder, path) or <world>/<ship>")
        if edit:
            _edit_args(sp)
        return sp

    cmd("blueprints", cmd_blueprints, "list local blueprints", bp=False)
    cmd("worlds", cmd_worlds, "list world saves and which version the game loads next", bp=False)
    sp = cmd("ships", cmd_ships, "list ships in a world save (targets for the other commands)", bp=False)
    sp.add_argument("world", help="world folder or name, or a path")
    sp.add_argument("--all", action="store_true", help="include NPC grids, debris and grids without toolbars")
    cmd("game", cmd_game, "is Space Engineers 2 running, and which world does it have loaded", bp=False)
    cmd("info", cmd_info, "overview: grids, block families, thrusters, groups, toolbars")
    sp = cmd("blocks", cmd_blocks, "list blocks (terminal blocks unless a selector or --all is given)")
    sp.add_argument("selector", nargs="?", help="block selector")
    sp.add_argument("--all", action="store_true", help="include armor and decoration blocks")
    sp = cmd("actions", cmd_actions, "toolbar actions available for blocks or a group")
    sp.add_argument("selector", nargs="?", default="terminal", help="block selector")
    sp.add_argument("--group", help="group path instead of a selector")
    cmd("groups", cmd_groups, "list block groups")
    cmd("validate", cmd_validate, "check groups and toolbar references")
    sp = cmd("suggest", cmd_suggest, "propose a setup spec (groups + main cockpit toolbar) to review and apply")
    sp.add_argument("--grid", help="grid to set up (default: the main cockpit's grid)")
    sp.add_argument("--include-grouped", action="store_true", help="also regroup blocks that are already grouped")
    sp.add_argument("--no-notes", action="store_true", help="omit explanatory notes")
    sp.add_argument("-o", "--output", help="write the spec to a file")

    sp = cmd("apply", cmd_apply, "apply a JSON setup spec (see `vesper spec-help`)", edit=True)
    sp.add_argument("spec", help="spec file, or - for stdin")

    gp = sub.add_parser("group", help="create/edit/delete a block group")
    gsub = gp.add_subparsers(dest="group_cmd", required=True, metavar="ACTION")
    for name, help in (("set", "make a group contain exactly the selected blocks (creates it)"),
                       ("add", "add selected blocks to a group (creates it)"),
                       ("remove", "remove selected blocks from a group")):
        sp = gsub.add_parser(name, help=help, description=help, epilog=EPILOG,
                             formatter_class=argparse.RawDescriptionHelpFormatter)
        sp.set_defaults(fn=cmd_group)
        sp.add_argument("blueprint", metavar="target")
        sp.add_argument("path", help="group path: Name or Parent/Child")
        sp.add_argument("selector", help="block selector")
        sp.add_argument("--grid", help="grid holding the group (default: main grid)")
        _edit_args(sp)
    sp = gsub.add_parser("delete", help="delete a group (blocks become ungrouped)")
    sp.set_defaults(fn=cmd_group)
    sp.add_argument("blueprint", metavar="target")
    sp.add_argument("path")
    sp.add_argument("--grid")
    _edit_args(sp)
    sp = gsub.add_parser("rename", help="rename a group (toolbar tiles follow)")
    sp.set_defaults(fn=cmd_group)
    sp.add_argument("blueprint", metavar="target")
    sp.add_argument("path")
    sp.add_argument("new_name")
    sp.add_argument("--grid")
    _edit_args(sp)

    tp = sub.add_parser("toolbar", help="show or edit controller toolbars (cockpits, seats, button panels)")
    tsub = tp.add_subparsers(dest="toolbar_cmd", required=True, metavar="ACTION")
    sp = tsub.add_parser("show", help="show toolbar tiles")
    sp.set_defaults(fn=cmd_toolbar_show)
    sp.add_argument("blueprint", metavar="target")
    sp.add_argument("--controller", default="main", help="main (default), all, a block ref or selector")
    sp.add_argument("--page", type=int, help="show this page (with empty slots)")
    sp.add_argument("--empty", action="store_true", help="include empty slots")
    sp = tsub.add_parser("set", help="put an action in a slot", epilog=EPILOG,
                         formatter_class=argparse.RawDescriptionHelpFormatter)
    sp.set_defaults(fn=cmd_toolbar_set)
    sp.add_argument("blueprint", metavar="target")
    sp.add_argument("slot", help="PAGE.SLOT, e.g. 1.3")
    sp.add_argument("--group", help="target group path")
    sp.add_argument("--block", help="target block (selector matching one block)")
    sp.add_argument("--tool", help="tool tile for a block kind (selector, e.g. type=drill)")
    sp.add_argument("--action", help="action: Model.Member, member or label (see `vesper actions`)")
    sp.add_argument("--kind", choices=["toggle", "set", "button"])
    sp.add_argument("--value", help="value for set actions (on/off, a number, an option name)")
    sp.add_argument("--controller", default="main")
    _edit_args(sp)
    sp = tsub.add_parser("clear", help="clear slots or pages")
    sp.set_defaults(fn=cmd_toolbar_clear)
    sp.add_argument("blueprint", metavar="target")
    sp.add_argument("slots", nargs="*", help="PAGE.SLOT ...")
    sp.add_argument("--page", type=int, action="append", help="clear a whole page (repeatable)")
    sp.add_argument("--controller", default="main")
    _edit_args(sp)

    sp = cmd("rename", cmd_rename, "rename blocks ({n}, {name}, {type}, {thrust}, {facing} placeholders)", edit=True)
    sp.add_argument("selector")
    sp.add_argument("new_name")
    sp = cmd("rename-grid", cmd_rename_grid, "rename a grid (grid 0 also renames the blueprint: the game names "
             "the pasted ship after the blueprint)", edit=True)
    sp.add_argument("grid", help="grid index or name ('main' for the main grid)")
    sp.add_argument("new_name")
    sp = cmd("rename-blueprint", cmd_rename_blueprint, "rename the blueprint (its title and the pasted ship's name)",
             edit=True)
    sp.add_argument("new_name")

    cmd("backups", cmd_backups, "list backups of a blueprint or a world")
    sp = cmd("restore", cmd_restore, "restore a blueprint or world save from its latest (or a given) vesper backup")
    sp.add_argument("backup", nargs="?", help="backup folder (default: latest)")
    sp.add_argument("--skip-game-check", action="store_true", help=argparse.SUPPRESS)

    sp = cmd("catalog", cmd_catalog, "list or search block types", bp=False)
    sp.add_argument("search", nargs="?")
    sp.add_argument("--rebuild", action="store_true", help="rebuild from game files")

    sp = cmd("spec-help", lambda a, o: print(__import__("se2_vesper.spec", fromlist=["x"]).__doc__), "spec format", bp=False)

    sp = cmd("install-skill", cmd_install_skill, "install the Vesper agent skill for your coding agent", bp=False)
    sp.add_argument("--agent", action="append", choices=sorted(SKILL_TARGETS),
                    help="user-level skills folder of this agent (default: claude; repeatable)")
    sp.add_argument("--dir", help="install into this skills folder instead")
    sp.add_argument("--project", action="store_true", help="refresh the copies inside this repository")

    link_commands.register(sub)
    companion_commands.register(sub)
    perf_commands.register(sub)

    vp = sub.add_parser("vrb", help="raw VR3B archive access (any .vrb file)")
    vsub = vp.add_subparsers(dest="vrb_cmd", required=True, metavar="ACTION")
    sp = vsub.add_parser("dump", help="decode an archive to lossless JSON")
    sp.set_defaults(fn=cmd_vrb_dump)
    sp.add_argument("file")
    sp.add_argument("-o", "--output")
    sp = vsub.add_parser("pack", help="encode an edited JSON dump back into an archive")
    sp.set_defaults(fn=cmd_vrb_pack)
    sp.add_argument("original", help="the archive the dump came from (provides the type table)")
    sp.add_argument("dump", help="the edited JSON dump (from vrb dump)")
    sp.add_argument("output")
    return p


def _edit_args(sp: argparse.ArgumentParser) -> None:
    sp.add_argument("--out", metavar="NAME", help="write a new blueprint (folder NAME) instead of editing in place")
    sp.add_argument("--name", help="display name for the new blueprint (with --out)")
    sp.add_argument("--dry-run", action="store_true", help="show what would change, write nothing")
    sp.add_argument("--no-backup", action="store_true", help="skip the backup when editing in place")
    sp.add_argument("--skip-game-check", action="store_true",
                    help="world ships: write even if the game seems to have the world loaded (only when the player "
                         "confirms the game is closed; a loaded world overwrites the edit when it saves)")


def main(argv: list[str] | None = None) -> int:
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    argv = list(sys.argv[1:] if argv is None else argv)
    as_json = "--json" in argv  # accepted anywhere on the command line
    argv = [a for a in argv if a != "--json"]
    parser = build_parser()
    args = parser.parse_args(argv)
    args.json = as_json
    out = Out(args.json)
    try:
        args.fn(args, out)
    except (BlueprintError, ArchiveError, CodecError, KeyError, ValueError, FileNotFoundError, LinkError, PluginError,
            paths.NotFound) as e:
        msg = e.args[0] if isinstance(e, KeyError) and e.args else str(e)
        if args.json:
            print(json.dumps({"error": msg, "type": type(e).__name__}))
        else:
            print(f"error: {msg}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
