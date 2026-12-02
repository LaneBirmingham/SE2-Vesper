"""What the Python Vesper's model layer makes of blueprints and world saves, for the C# port's differential tests
(ModelDifferentialTests.cs, which runs the same plan through Vesper.Core.Model and compares).

Run from the repository root: `uv run python <this file> <plan.json> <out.jsonl>` with SE2_DATA_DIR pointing at a
scratch copy of the data (this script edits it). The plan:

  {"targets": [...], "worlds": [...], "ships_per_world": 3, "edits": [{"target", "spec", "out", "name"}, ...],
   "generic_edits": [spec, ...], "selectors": [...], "catalog_out": path or null}

`targets` are blueprints or "<world>/<ship>"; every world in `worlds` adds its first `ships_per_world` ships with
controllers (and not NPC) as targets. Per target it records the read views (info, blocks, groups, toolbars, actions,
validate, suggest, selectors), then runs the edits: `edits` as given, then the target's own suggested spec and each of
`generic_edits` on every target. After each edit it records the report, the save result and a digest of the data
folder (timestamps and the data folder path normalized), so the C# side can compare written bytes. `catalog_out`
makes it also write the catalog as built from the game files (<catalog_out>.json, the cache file's bytes) and the
cache fingerprint (<catalog_out>.fp).
"""
import hashlib
import json
import os
import re
import sys
import traceback
from collections import Counter
from pathlib import Path

from se2_vesper import paths
from se2_vesper.blueprint import BlueprintError, list_blueprints, select_blocks
from se2_vesper.game import running
from se2_vesper.game.catalog import _fingerprint, build_catalog, load_catalog
from se2_vesper.schemas import default_library
from se2_vesper.vrb.archive import is_archive, read_archive
from se2_vesper.spec import apply_spec, available_actions, strip_notes, suggest_spec
from se2_vesper.world import World, WorldShip, list_worlds, open_target, world_ships

running.game_pids = lambda: []  # the game is "not running" for both implementations

DATA = str(paths.data_dir())
STAMP = re.compile(r"-\d{8}-\d{6}(-\d+)?(?=$|[\\/])")
TIMES = re.compile(r'"(LastEdited|UpdatedAt|created)": "[^"]*"')


def norm(o):
    """Data folder path -> <DATA> (and backup time stamps in such paths -> -<STAMP>), recursively."""
    if isinstance(o, str):
        return STAMP.sub("-<STAMP>", o.replace(DATA, "<DATA>")) if DATA in o else o
    if isinstance(o, dict):
        return {k: norm(v) for k, v in o.items()}
    if isinstance(o, (list, tuple)):
        return [norm(v) for v in o]
    return o


def error(e: Exception) -> dict:
    t = type(e).__name__
    if t == "AttributeError":
        t = "TypeError"
    msg = e.args[0] if isinstance(e, KeyError) and e.args else str(e)
    return {"error": norm(str(msg)), "type": t}


_hash_cache: dict = {}


def archive_hash(data: bytes) -> str | None:
    """sha256 of what a .vrb holds (version, bundles, section compression kinds, type table, every chunk's uncompressed
    payload): two brotli encoders may compress the same payload to different bytes, which the game reads alike."""
    if not is_archive(data):
        return None
    try:
        a = read_archive(data)
    except Exception:  # noqa: BLE001 - not an archive after all: the raw bytes decide
        return None
    sha = lambda b: hashlib.sha256(b).hexdigest()  # noqa: E731
    parts = [f"v{a.version}", "b" + ",".join(f"{b.name}:{'.'.join(map(str, b.version))}" for b in a.bundles),
             f"c{a.bundle_compression},{a.type_compression},{a.chunk_table_compression}", "t" + sha(a.type_table)]
    parts += [f"k{c.name}:{c.root_type}:{c.compression}:{int(c.delta_encoded)}:{sha(c.data)}" for c in [a.main, *a.chunks]]
    return sha(";".join(parts).encode("utf-8"))


def file_hash(p: str) -> tuple[str, str | None]:
    """(hash, raw hash) of a file. .container-info and backup manifests are hashed without their times and the data
    folder path; a .vrb archive by its content, with the hash of its bytes as the raw hash."""
    st = os.stat(p)
    key = (p, st.st_mtime_ns, st.st_size)
    h = _hash_cache.get(key)
    if h is None:
        data = Path(p).read_bytes()
        raw = None
        if os.path.basename(p) in (".container-info", "vesper-backup.json"):
            text = data.decode("utf-8", errors="replace")
            text = TIMES.sub(lambda m: f'"{m.group(1)}": "<TIME>"', text).replace(json.dumps(DATA)[1:-1], "<DATA>")
            data = text.encode("utf-8")
        elif p.endswith(".vrb") and (content := archive_hash(data)) is not None:
            raw = hashlib.sha256(data).hexdigest()
        h = ("vrb " + content, raw) if raw else (hashlib.sha256(data).hexdigest(), None)
        _hash_cache[key] = h
    return h


def tree(top: str, skip: str | None, raw: list) -> list:
    """[relative path, hash] of every file below a folder, sorted; `skip` = a top level folder left out. The raw hashes
    of archives go to `raw` as [relative path, hash]."""
    out = []
    for root, dirs, files in os.walk(top):
        if root == top and skip in dirs:
            dirs.remove(skip)
        for f in files:
            p = os.path.join(root, f)
            rel = os.path.relpath(p, top).replace("\\", "/")
            h, r = file_hash(p)
            out.append([rel, h])
            if r:
                raw.append([rel, r])
    out.sort()
    return out


def digest(backup: str | None) -> dict:
    """The data folder after an edit: every file outside VesperBackups, how many backups there are (blueprint ones,
    world ones) and the files of the backup this edit made. Older backups are left out: which of them survive the
    pruning to 20 depends on how many fell in the same second (a name ending -10 sorts before -2). `vrb_raw` holds
    the hashes of the archives' bytes (compared apart from the rest)."""
    bk = os.path.join(DATA, "VesperBackups")

    def count(d: str) -> int:
        return sum(1 for e in os.scandir(d) if e.is_dir() and e.name != "Worlds") if os.path.isdir(d) else 0

    raw: list = []
    out = {"files": tree(DATA, "VesperBackups", raw), "backups": [count(bk), count(os.path.join(bk, "Worlds"))]}
    if backup is not None:
        out["backup"] = tree(backup, None, raw) if os.path.isdir(backup) else None
    out["vrb_raw"] = sorted(raw)
    return out


def info(bp) -> dict:
    mc = bp.main_controller()
    grids = []
    for g in bp.grids:
        blocks = g.blocks
        term = [b for b in blocks if b.is_terminal]
        thrust = Counter(bp.ship_direction(b.thrust_direction) for b in term if b.thrust_direction)
        grids.append({"index": g.index, "name": g.name, "raw_name": g.raw_name, "root_index": g.root_index,
                      "entity": g.entity, "blocks": len(blocks), "terminal_blocks": len(term),
                      "groups": [x.path_str for x in g.all_groups()],
                      "thrusters_by_push_direction": dict(thrust),
                      "families": dict(Counter(b.family for b in term).most_common())})
    ctrls = []
    for c in bp.controllers():
        v = c.toolbar.view()
        ctrls.append({"ref": c.ref, "name": c.name, "main": c == mc, "pages": c.toolbar.shape[0],
                      "slots_per_page": c.toolbar.shape[1], "used_slots": sum(1 for x in v if x.target_kind != "empty")})
    data = {"name": bp.name, "kind": bp.KIND, "folder": str(bp.folder), "game_version": bp.game_version,
            "title": bp.title, "grids": grids, "controllers": ctrls, "issues": bp.validate(),
            "all_grids": [[g.root_index, g.index, g.label, g.name] for g in bp.all_grids()],
            "all_blocks": len(bp.all_blocks())}
    if isinstance(bp, WorldShip):
        data.update({"world": bp.world.display_name, "world_folder": bp.world.name, "editing": bp.version.label,
                     "editing_reason": bp.version_reason, "ship": bp.ship.to_dict()})
    return data


def blocks(bp) -> list:
    out = []
    for b in select_blocks(bp, None):
        g = b.grid.group_of(b)
        td = b.thrust_direction
        out.append({"ref": b.ref, "name": b.name, "raw_name": b.raw_name, "type": b.type_name, "family": b.family,
                    "composite": b.composite, "group": g.path_str if g else None,
                    "thrust": bp.ship_direction(td) if td else None, "facing": bp.ship_direction(b.direction("Forward")),
                    "custom_name": b.has_custom_name, "toolbar": b.toolbar is not None, "terminal": b.is_terminal,
                    "tool": b.tool, "cell": list(b.occupied_cell), "components": b.component_names})
    return out


def groups(bp) -> list:
    out = []
    for g in bp.grids:
        for grp in g.all_groups():
            bl = grp.all_blocks()
            out.append({"grid": g.index, "path": grp.path_str, "direct_blocks": [b.ref for b in grp.blocks],
                        "total_blocks": len(bl), "show_in_terminal": grp.show_in_terminal})
    return out


def toolbars(bp) -> list:
    out = []
    for c in bp.controllers():
        tb = c.toolbar
        views = tb.view()
        out.append({"controller": c.ref, "name": c.name, "pages": tb.shape[0], "slots_per_page": tb.shape[1],
                    "tiles": [v.__dict__ | {"slot": f"{v.page}.{v.slot}", "in_game": v.in_game(), "describe": v.describe()}
                              for v in views]})
    return out


def actions(bp, selector) -> list:
    sel = select_blocks(bp, selector)
    acts, support = available_actions(sel)
    out = []
    for a in acts:
        label = bp.catalog.text(a.label) if bp.catalog else a.label
        opts = [k if l == k else f"{k} ({l})" for k, _n, l in bp.enum_options(a)] if a.enum else None
        out.append({"action": a.key, "kind": a.kind, "label": label, "value_type": a.value_type, "options": opts,
                    "range": list(a.range) if a.range else None, "blocks": support[(a.kind, a.detail_model, a.member)]})
    return out


def run(out, op: str, target, fn):
    try:
        result = {"ok": True, "value": norm(fn())}
    except Exception as e:  # noqa: BLE001 - the C# side must fail the same way
        result = {"ok": False, **error(e)}
        if os.environ.get("MODELREF_TRACE"):
            traceback.print_exc()
    out.write(json.dumps({"op": op, "target": target, "result": result}, ensure_ascii=False, default=str) + "\n")
    out.flush()


def edit(catalog, target: str, spec, save_out=None, name=None):
    bp = open_target(target, catalog)
    rep = apply_spec(bp, spec).to_dict()
    rep["issues"] = bp.validate()
    rep["save"] = bp.save(save_out, backup=True, new_name=name if save_out else None)
    rep["files"] = digest(rep["save"].get("backup"))
    return rep


def main() -> None:
    plan = json.loads(Path(sys.argv[1]).read_text(encoding="utf-8"))
    out_file = sys.argv[2]
    default_library.cache_clear()
    with open(out_file, "w", encoding="utf-8", newline="\n") as out:
        if plan.get("catalog_out"):  # the cache file's bytes and name, built afresh
            content = paths.content_dir()
            Path(plan["catalog_out"] + ".json").write_bytes(json.dumps(build_catalog(content)).encode("utf-8"))
            Path(plan["catalog_out"] + ".fp").write_text(_fingerprint(content), encoding="utf-8")
        catalog = load_catalog()
        targets = list(plan.get("targets") or [])
        run(out, "list_blueprints", None, list_blueprints)
        run(out, "list_worlds", None, list_worlds)
        for w in plan.get("worlds") or []:
            def ships(w=w):
                world = World.resolve(w)
                v, why, _doc, _stat, found = world_ships(world, catalog)
                return {"version": v.label, "why": why, "names": sorted(world.names),
                        "versions": [[x.kind, x.rel, x.ticks, x.label] for x in world.versions()],
                        "ships": [s.to_dict() | {"grids_list": s.grids} for s in found]}
            run(out, "ships", w, ships)
            try:
                world = World.resolve(w)
                found = world_ships(world, catalog)[4]
                mine = [s for s in found if s.controllers and not s.npc][: plan.get("ships_per_world", 3)]
                names = Counter(s.name for s in found)
                targets += [f"{world.name}/{s.ref if names[s.name] > 1 else s.name}" for s in mine]
            except BlueprintError:
                pass
        run(out, "targets", None, lambda: targets)
        for t in targets:
            run(out, "info", t, lambda t=t: info(open_target(t, catalog)))
            run(out, "blocks", t, lambda t=t: blocks(open_target(t, catalog)))
            run(out, "groups", t, lambda t=t: groups(open_target(t, catalog)))
            run(out, "toolbars", t, lambda t=t: toolbars(open_target(t, catalog)))
            run(out, "actions", t, lambda t=t: actions(open_target(t, catalog), "terminal"))
            run(out, "suggest", t, lambda t=t: suggest_spec(open_target(t, catalog)))
            run(out, "suggest_all", t, lambda t=t: strip_notes(suggest_spec(open_target(t, catalog), include_grouped=True)))
            for s in plan.get("selectors") or []:
                run(out, "select " + s, t, lambda t=t, s=s: [b.ref for b in select_blocks(open_target(t, catalog), s)])
        for e in plan.get("edits") or []:
            run(out, "edit", e["target"], lambda e=e: edit(catalog, e["target"], e["spec"], e.get("out"), e.get("name")))
        for t in targets:
            run(out, "edit suggest", t, lambda t=t: edit(catalog, t, suggest_spec(open_target(t, catalog))))
            for i, spec in enumerate(plan.get("generic_edits") or []):
                run(out, f"edit {i}", t, lambda t=t, spec=spec: edit(catalog, t, spec))
            run(out, "final", t, lambda t=t: {"info": info(open_target(t, catalog)), "toolbars": toolbars(open_target(t, catalog)),
                                               "groups": groups(open_target(t, catalog))})


if __name__ == "__main__":
    main()
