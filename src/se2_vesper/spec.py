"""Declarative blueprint edits ("setup specs") and an automatic setup suggester.

A spec is JSON. Every key is optional; steps run in this order: grid renames, block renames, groups, toolbars.

    {
      "grid": "0",                                   default grid for groups (index or name; default: main grid)
      "rename_blueprint": "Bullfrog Mk2",            blueprint title = name of the pasted ship (grid 0)
      "rename_grids": {"1": "Drill Arm"},            subgrid names (grid 0 follows the blueprint title)
      "renames":  [{"select": "type=battery", "name": "Battery {n}"}],
      "groups": [
        {"path": "Thrusters/Up", "select": "thrust=up"},           mode "set" (default) | "add" | "remove"
        {"path": "Lights", "select": "type=light", "mode": "add"},
        {"path": "Old Stuff", "delete": true},
        {"path": "Lamps", "rename": "Lights"}
      ],
      "toolbars": [
        {"controller": "main",                                      "main" | block ref | selector (all matches)
         "clear": [1],                                              true = all pages, or a list of pages
         "slots": [
           {"slot": "1.1", "tool": "type=drill"},                   kind tile: fire all drills like a hand tool
           {"slot": "1.2", "group": "Lights", "action": "Powerable.Enabled"},
           {"slot": "1.3", "block": "0:42", "action": "Connector.Connect"},
           {"slot": "1.4", "group": "Batteries", "action": "ResourceContainer.Mode", "value": "Charge"},
           {"slot": "1.5", "clear": true}
         ]}
      ]
    }

``action`` matches ``Model.Member``, the member alone, or the label; ``kind`` ("toggle" | "set" | "button") resolves
ambiguity (a bool property is a toggle without ``value`` and a set with one). Rename placeholders: ``{n}`` (numbered
from 1 within each resulting name, so "Thruster {thrust} {n}" gives Up 1, Up 2, Down 1...), ``{name}`` (current
name), ``{type}``, ``{thrust}`` (direction the thruster pushes the ship), ``{nozzle}`` (direction its exhaust points,
the opposite), ``{facing}`` (where the block's front points); directions are relative to the main cockpit.

Group ``mode``: "set" (default) makes membership exactly the selection, "add" keeps existing members. A block belongs
to one group, so adding it elsewhere moves it (reported as a warning). ``suggest`` emits "add" + ``ungrouped``
selectors so it never takes blocks out of groups the player made.
"""

from __future__ import annotations

from collections import OrderedDict
from dataclasses import dataclass, field
from typing import Any

from .blueprint import Block, Blueprint, BlueprintError, Grid, Group, select_blocks
from .game.actions import Action, match_action


@dataclass
class Report:
    changes: list[str] = field(default_factory=list)
    warnings: list[str] = field(default_factory=list)

    def to_dict(self) -> dict:
        return {"changes": self.changes, "warnings": self.warnings}


# ---------------------------------------------------------------------------------------------
# resolution helpers
# ---------------------------------------------------------------------------------------------

def default_grid(bp: Blueprint) -> Grid:
    mc = bp.main_controller()
    return mc.grid if mc else bp.grid()


def resolve_grid(bp: Blueprint, ref: Any) -> Grid:
    return default_grid(bp) if ref in (None, "", "main") else bp.grid(ref)


def parse_slot(slot: Any, page: Any = None) -> tuple[int, int]:
    """``"1.3"`` / ``"1:3"`` / ``{"page": 1, "slot": 3}`` -> (1, 3). Slot 10 is the hotbar's 0 key."""
    if page is not None:
        return int(page), int(slot)
    s = str(slot).strip()
    for sep in (".", ":", "/"):
        if sep in s:
            a, b = s.split(sep, 1)
            return int(a), int(b)
    return 1, int(s)


def resolve_controllers(bp: Blueprint, ref: Any) -> list[Block]:
    if ref in (None, "", "main"):
        mc = bp.main_controller()
        if mc is None:
            raise BlueprintError("blueprint has no cockpit or other block with a toolbar")
        return [mc]
    ctrls = set(bp.controllers())
    sel = [b for b in select_blocks(bp, str(ref)) if b in ctrls]
    if not sel:
        raise BlueprintError(f"no controller (cockpit, seat, button panel...) matches {ref!r}; "
                             f"controllers: {[f'{c.ref} {c.name}' for c in bp.controllers()]}")
    return sel


def resolve_one_block(bp: Blueprint, selector: str) -> Block:
    sel = select_blocks(bp, selector)
    if len(sel) != 1:
        hint = ", ".join(f"{b.ref} {b.name}" for b in sel[:8])
        raise BlueprintError(f"block selector {selector!r} matched {len(sel)} blocks"
                             + (f" ({hint}{'...' if len(sel) > 8 else ''})" if sel else "")
                             + "; toolbar block tiles need exactly one (use a group for several)")
    return sel[0]


def find_group_any(bp: Blueprint, path: str, grid: Any = None) -> Group:
    if grid not in (None, ""):
        g = resolve_grid(bp, grid).find_group(path)
        if g:
            return g
    else:
        main = default_grid(bp)
        for gr in [main] + [g for g in bp.grids if g is not main]:
            g = gr.find_group(path)
            if g:
                return g
    names = [g.path_str for gr in bp.grids for g in gr.all_groups()]
    raise BlueprintError(f"group {path!r} not found; groups: {names}")


def available_actions(blocks: list[Block]) -> tuple[list[Action], dict[tuple, int]]:
    pool: "OrderedDict[tuple, Action]" = OrderedDict()
    support: dict[tuple, int] = {}
    for b in blocks:
        for a in b.actions():
            k = (a.kind, a.detail_model, a.member)
            pool.setdefault(k, a)
            support[k] = support.get(k, 0) + 1
    return list(pool.values()), support


def resolve_action(blocks: list[Block], spec: str, kind: str | None = None, value: Any = None) -> Action:
    if not blocks:
        raise BlueprintError("target has no blocks")
    actions, _support = available_actions(blocks)
    cands = match_action(actions, spec, kind)
    if not kind and cands:
        if value is not None:
            pref = [a for a in cands if a.kind == "set"]
        else:
            pref = [a for a in cands if a.kind in ("toggle", "button")]
        cands = pref or cands
    distinct = {(a.detail_model, a.member, a.kind): a for a in cands}
    if not distinct:
        keys = sorted({f"{a.kind}:{a.key}" for a in actions})
        raise BlueprintError(f"no action {spec!r}{f' of kind {kind}' if kind else ''} on {blocks[0].name}"
                             f"{' and others' if len(blocks) > 1 else ''}; available: {keys}")
    if len({(a.detail_model, a.member) for a in distinct.values()}) > 1:
        raise BlueprintError(f"action {spec!r} is ambiguous: {sorted(a.key for a in distinct.values())}; "
                             f"use Model.Member")
    a = next(iter(distinct.values()))
    if a.kind == "set" and value is None:
        raise BlueprintError(f"{a.key} sets a value; give one (\"value\": ...)"
                             + (f", options: {[k for k, _ in a.enum]}" if a.enum else ""))
    return a


# ---------------------------------------------------------------------------------------------
# apply
# ---------------------------------------------------------------------------------------------

OPPOSITE = {"Forward": "Backward", "Backward": "Forward", "Left": "Right", "Right": "Left", "Up": "Down", "Down": "Up"}


def _fmt_name(template: str, b: Block, n: int, bp: Blueprint) -> str:
    td = b.thrust_direction
    push = bp.ship_direction(td) if td else ""
    try:
        return template.format(
            n=n, name=b.name, type=b.type_name, thrust=push, nozzle=OPPOSITE.get(push, ""),
            facing=bp.ship_direction(b.direction("Forward")),
        ).strip()
    except (KeyError, IndexError, ValueError) as e:
        raise BlueprintError(f"bad name pattern {template!r} ({e}); placeholders: "
                             "{n} {name} {type} {thrust} {nozzle} {facing}") from None


def apply_spec(bp: Blueprint, spec: dict[str, Any]) -> Report:
    rep = Report()
    known = {"grid", "rename_blueprint", "rename_grids", "renames", "groups", "toolbars", "$schema", "description"}
    for k in spec:
        if k not in known:
            raise BlueprintError(f"unknown spec key {k!r}; expected {sorted(known)}")
    default = spec.get("grid")

    if spec.get("rename_blueprint"):
        if not bp.TITLE_NAMES_ROOT:
            raise BlueprintError(f"{bp.name!r} is a ship in a world, not a blueprint: rename it with "
                                 '"rename_grids": {"main": "<new name>"} (or `vesper rename-grid <ship> main <name>`)')
        bp.title = str(spec["rename_blueprint"])
        g0 = next((g for g in bp.grids if g.is_root), None)
        if g0 is not None:
            g0.rename(bp.title)
        rep.changes.append(f"blueprint renamed to {bp.title!r} (the pasted ship takes this name)")

    for gref, name in (spec.get("rename_grids") or {}).items():
        g = resolve_grid(bp, gref)
        old = g.name
        g.rename(name)
        rep.changes.append(f"grid {g.index} renamed {old!r} -> {name!r}"
                           + (" (also the blueprint title: the game names the pasted ship after it)"
                              if g.is_root and bp.TITLE_NAMES_ROOT else ""))

    for r in spec.get("renames") or []:
        blocks = select_blocks(bp, r["select"])
        if not blocks:
            rep.warnings.append(f"rename: selector {r['select']!r} matched no blocks")
        # {n} counts within each distinct name, so "Thruster {thrust} {n}" numbers each direction from 1
        counters: dict[str, int] = {}
        planned = []
        for b in blocks:
            stem = _fmt_name(r["name"].replace("{n}", "\0"), b, 0, bp)
            counters[stem] = counters.get(stem, 0) + 1
            planned.append((b, stem.replace("\0", str(counters[stem]))))
        for b, new in planned:
            old = b.name
            b.rename(new)
            rep.changes.append(f"block {b.ref} renamed {old!r} -> {new!r}")

    for g in spec.get("groups") or []:
        _apply_group(bp, g, default, rep)

    for tb in spec.get("toolbars") or []:
        _apply_toolbar(bp, tb, default, rep)
    return rep


def _apply_group(bp: Blueprint, g: dict, default: Any, rep: Report) -> None:
    path = g.get("path") or g.get("name")
    if not path:
        raise BlueprintError(f"group entry without path: {g}")
    grid = resolve_grid(bp, g.get("grid", default))
    if g.get("delete"):
        grp = grid.find_group(path)
        if grp is None:
            rep.warnings.append(f"group {path!r} not found (nothing to delete)")
            return
        grid.delete_group(grp)
        rep.changes.append(f"group {path!r} deleted")
        return
    if g.get("rename"):
        grp = grid.find_group(path)
        if grp is None:
            raise BlueprintError(f"group {path!r} not found")
        grp.rename(g["rename"])
        rep.changes.append(f"group {path!r} renamed to {grp.path_str!r}")
        if "select" not in g:
            return
        path = grp.path_str
    if "select" not in g:
        raise BlueprintError(f"group {path!r}: give \"select\" (blocks), \"delete\" or \"rename\"")
    mode = g.get("mode", "set")
    blocks = select_blocks(bp, g["select"], grid)
    others = [b for b in select_blocks(bp, g["select"]) if b.grid.root_index != grid.root_index]
    if others:
        rep.warnings.append(f"group {path!r}: {len(others)} matching blocks on other grids skipped "
                            f"(groups hold blocks of one grid)")
    if not blocks and mode != "remove":
        rep.warnings.append(f"group {path!r}: selector {g['select']!r} matched no blocks on grid {grid.name!r}")
        return
    if mode == "remove":
        grp = grid.find_group(path)
        n = grp.remove(blocks) if grp else 0
        rep.changes.append(f"group {path!r}: removed {n} blocks")
        return
    existed = grid.find_group(path) is not None
    grp = grid.ensure_group(path)
    if mode == "set":
        res = grp.set_blocks(blocks)
    elif mode == "add":
        res = grp.add(blocks)
        res["removed"] = []
    else:
        raise BlueprintError(f"group mode {mode!r}: expected set, add or remove")
    msg = f"group {grp.path_str!r} {'updated' if existed else 'created'}: {len(grp.blocks)} blocks"
    if res["added"]:
        msg += f", +{len(res['added'])}"
    if res["removed"]:
        msg += f", -{len(res['removed'])}"
    rep.changes.append(msg)
    if res["moved"]:
        rep.warnings.append(f"group {grp.path_str!r}: moved {len(res['moved'])} blocks out of other groups "
                            f"(a block belongs to one group): {', '.join(b.ref for b in res['moved'][:10])}")


def _apply_toolbar(bp: Blueprint, t: dict, default: Any, rep: Report) -> None:
    for ctrl in resolve_controllers(bp, t.get("controller")):
        tb = ctrl.toolbar
        assert tb is not None
        clear = t.get("clear")
        if clear:
            pages = range(1, tb.shape[0] + 1) if clear is True else [int(x) for x in clear]
            for p in pages:
                for s in range(1, len(tb.pages[p - 1]) + 1):
                    tb.clear(p, s)
            rep.changes.append(f"{ctrl.ref} {ctrl.name}: cleared page(s) {list(pages)}")
        for slot in t.get("slots") or []:
            page, idx = parse_slot(slot.get("slot"), slot.get("page"))
            where = f"{ctrl.ref} {ctrl.name} {page}.{idx}"
            if slot.get("clear"):
                tb.clear(page, idx)
                rep.changes.append(f"{where}: cleared")
                continue
            if slot.get("tool"):
                sel = [b for b in select_blocks(bp, slot["tool"]) if b.tool]
                if not sel:
                    raise BlueprintError(f"{where}: no tool blocks (drill, grinder, welder, weapon...) match {slot['tool']!r}")
                before = tb._view_tile(page, idx, tb.pages[page - 1][idx - 1]).describe()
                view = tb.set_tool(page, idx, sel[0])
                rep.changes.append(f"{where}: {view.describe()}" + (" (unchanged)" if view.describe() == before else ""))
                continue
            value = slot.get("value")
            if slot.get("group"):
                target: Block | Group = find_group_any(bp, slot["group"], slot.get("grid", default))
                blocks = target.all_blocks()
            elif slot.get("block"):
                target = resolve_one_block(bp, slot["block"])
                blocks = [target]
            else:
                raise BlueprintError(f"{where}: slot needs \"group\", \"block\", \"tool\" or \"clear\"")
            if not slot.get("action"):
                acts = sorted({f"{a.kind}:{a.key}" for a in available_actions(blocks)[0]})
                raise BlueprintError(f"{where}: missing \"action\"; available: {acts}")
            action = resolve_action(blocks, slot["action"], slot.get("kind"), value)
            _all, support = available_actions(blocks)
            n = support.get((action.kind, action.detail_model, action.member), 0)
            if n < len(blocks):
                rep.warnings.append(f"{where}: {action.key} applies to {n} of {len(blocks)} blocks in the group")
            before = tb._view_tile(page, idx, tb.pages[page - 1][idx - 1]).describe()
            view = tb.set(page, idx, target, action, value)
            rep.changes.append(f"{where}: {view.describe()}" + (" (unchanged)" if view.describe() == before else ""))


# ---------------------------------------------------------------------------------------------
# suggest
# ---------------------------------------------------------------------------------------------

# catalog folder (Blocks/<Family>/...) -> group name. Families not listed get no automatic group.
FAMILY_GROUPS = {
    "Thrusters": "Thrusters", "Lights": "Lights", "Batteries": "Batteries", "Connectors": "Connectors",
    "LandingGear": "Landing Gear", "Drills": "Drills", "Grinder": "Grinders", "Welder": "Welders",
    "Gyroscopes": "Gyroscopes", "Doors": "Doors", "Antennas": "Antennas", "CargoContainers": "Cargo",
    "Reactor": "Reactors", "SolarPanel": "Solar Panels", "WindTurbine": "Wind Turbines",
    "O2H2Generator": "O2-H2 Generators", "Pistons": "Pistons", "Hinge": "Hinges", "Rotor": "Rotors",
    "SuspensionWheels": "Wheels", "GatlingCannon": "Weapons", "GatlingTurret": "Turrets",
    "RocketLauncher": "Weapons", "RocketTurret": "Turrets", "InteriorTurret": "Turrets", "Warheads": "Warheads",
    "RSS_Scanner": "Ore Detectors", "Refinery": "Refineries", "Assembler": "Assemblers",
}
TANK_GROUPS = {"Hydrogen": "Hydrogen Tanks", "Oxygen": "Oxygen Tanks"}

# (group, action, kind, value, label) in priority order for the main cockpit's first free slots
# Same order as skill/references/layouts.md: tools, lights, docking pairs, lift toggle, then tanks and the rest.
TOOLBAR_PLAN = [
    ("Lights", "Powerable.Enabled", "toggle", None),
    ("Connectors", "Connector.Connect", "button", None),
    ("Connectors", "Connector.Disconnect", "button", None),
    ("Landing Gear", "Magnetic.Lock", "button", None),
    ("Landing Gear", "Magnetic.Unlock", "button", None),
    ("Batteries", "ResourceContainer.Mode", "set", "Charge"),
    ("Batteries", "ResourceContainer.Mode", "set", "Auto"),
    ("Thrusters/Up", "Powerable.Enabled", "toggle", None),
    ("Thrusters", "Powerable.Enabled", "toggle", None),
    ("Hydrogen Tanks", "ResourceContainer.Mode", "set", "Charge"),
    ("Hydrogen Tanks", "ResourceContainer.Mode", "set", "Auto"),
    ("Doors", "Door.Open", "button", None),
    ("Doors", "Door.Close", "button", None),
    ("Antennas", "Powerable.Enabled", "toggle", None),
]


def _group_name_for(b: Block) -> str | None:
    fam = b.family
    if fam == "Tanks":
        sub = b.type.path.split("/")[2] if b.type else ""
        return TANK_GROUPS.get(sub, "Tanks")
    return FAMILY_GROUPS.get(fam)


def suggest_spec(bp: Blueprint, grid_ref: Any = None, include_grouped: bool = False) -> dict[str, Any]:
    """A starting-point setup: family groups (thrusters split by push direction) and a main cockpit toolbar.

    Blocks already in a group are left alone unless ``include_grouped``. Only empty toolbar slots are used.
    """
    grid = resolve_grid(bp, grid_ref)
    on_grid = f" grid={grid.index}" if len(bp.grids) > 1 else ""
    families: "OrderedDict[str, list[Block]]" = OrderedDict()
    for b in grid.blocks:
        if not b.is_terminal:
            continue
        if not include_grouped and grid.group_of(b) is not None:
            continue
        name = _group_name_for(b)
        if name:
            families.setdefault(name, []).append(b)

    groups: list[dict[str, Any]] = []
    created: dict[str, list[Block]] = {}
    scope = on_grid + ("" if include_grouped else " ungrouped")
    for name, blocks in families.items():
        if name == "Thrusters":
            by_dir: "OrderedDict[str, list[Block]]" = OrderedDict()
            for b in blocks:
                td = b.thrust_direction
                if td:
                    by_dir.setdefault(bp.ship_direction(td), []).append(b)
            for d in ("Forward", "Backward", "Up", "Down", "Left", "Right"):
                if d in by_dir:
                    groups.append({"path": f"Thrusters/{d}", "select": f"family=Thrusters thrust={d.lower()}{scope}",
                                   "mode": "add", "note": f"{len(by_dir[d])} thrusters pushing the ship {d.lower()}"})
                    created[f"Thrusters/{d}"] = by_dir[d]
            created["Thrusters"] = blocks
            continue
        fams = sorted({b.family for b in blocks})
        if name in TANK_GROUPS.values():
            sel = 'type="' + name.removesuffix("s").lower() + '"'
        else:
            sel = "family=" + ",".join(fams)
        groups.append({"path": name, "select": f"{sel} terminal{scope}", "mode": "add",
                       "note": f"{len(blocks)} x {', '.join(sorted({b.type_name for b in blocks}))}"})
        created[name] = blocks

    toolbars: list[dict[str, Any]] = []
    mc = bp.main_controller()
    if mc is not None:
        tb = mc.toolbar
        free = [(v.page, v.slot) for v in tb.view() if v.target_kind == "empty"]
        slots: list[dict[str, Any]] = []
        existing_tools = {v.target for v in tb.view() if v.target_kind == "kind"}
        seen_tools = set()
        for b in grid.blocks:
            if b.tool and b.type and b.type.kind not in seen_tools:
                kind_name = bp.catalog.kind_name(b.type.kind) if bp.catalog else b.type_name
                seen_tools.add(b.type.kind)
                if kind_name not in existing_tools:
                    slots.append({"tool": f"type={kind_name.lower()!r}{on_grid}".replace("'", '"'),
                                  "note": f"use all {kind_name}s like a hand tool"})
        existing_groups = {(v.target.lower(), v.action, str(v.value)) for v in tb.view() if v.target_kind == "group"}
        for group, action, kind, value in TOOLBAR_PLAN:
            blocks = created.get(group) or (g.all_blocks() if (g := grid.find_group(group)) else [])
            if not blocks:
                continue
            if group == "Thrusters" and "Thrusters/Up" in created:
                continue  # lift toggle is the useful one when directions are split
            try:
                a = resolve_action(blocks, action, kind, value)
            except BlueprintError:
                continue
            if (group.lower(), a.key, str(value if value is None else _enum_value(a, value))) in existing_groups:
                continue
            entry: dict[str, Any] = {"group": group, "action": a.key, "kind": kind}
            if value is not None:
                entry["value"] = value
            slots.append(entry)
        _assign_slots(slots, free)
        slots = [e for e in slots if "slot" in e]
        if slots:
            toolbars.append({"controller": mc.ref, "slots": slots})

    return {"description": f"Suggested setup for {bp.name} (grid {grid.index} {grid.name!r}); "
                           f"review, edit, then `vesper apply`.",
            "grid": str(grid.index), "groups": groups, "toolbars": toolbars}


def _assign_slots(entries: list[dict[str, Any]], free: list[tuple[int, int]]) -> None:
    """Fill free slots in order, keeping pairs (same group and action, e.g. Connect/Disconnect, Charge/Auto) on
    one page so the pilot finds them side by side."""
    free = list(free)
    i = 0
    while i < len(entries) and free:
        e = entries[i]
        nxt = entries[i + 1] if i + 1 < len(entries) else None
        pair = nxt is not None and nxt.get("group") == e.get("group") and nxt.get("group") and             nxt.get("action", "").split(".")[0] == e.get("action", "").split(".")[0]
        if pair:
            for k in range(len(free) - 1):
                if free[k][0] == free[k + 1][0]:
                    (p1, s1), (p2, s2) = free.pop(k), free.pop(k)
                    e["slot"], nxt["slot"] = f"{p1}.{s1}", f"{p2}.{s2}"
                    break
            i += 2
            continue
        p, s_ = free.pop(0)
        e["slot"] = f"{p}.{s_}"
        i += 1


def _enum_value(a: Action, value: Any) -> Any:
    if a.enum and isinstance(value, str):
        for k, v in a.enum:
            if k.lower() == value.lower():
                return v
    if a.value_type == "System.Boolean" and isinstance(value, str):
        return value.lower() in ("1", "true", "on", "yes")
    return value


def strip_notes(spec: dict[str, Any]) -> dict[str, Any]:
    """Remove the explanatory ``note`` keys a suggestion carries (apply ignores them anyway)."""
    import copy

    s = copy.deepcopy(spec)
    for g in s.get("groups") or []:
        g.pop("note", None)
    for t in s.get("toolbars") or []:
        for sl in t.get("slots") or []:
            sl.pop("note", None)
    return s
