"""Space Engineers 2 blueprint model: grids, blocks, block groups and controller toolbars.

A blueprint folder (``%APPDATA%/SpaceEngineers2/AppData/Blueprints/<name>/``) contains:

* ``grid.json.vrb``   EntityBundle: ``Roots`` (number of root grids), ``Entities`` (entity ids referenced by name)
                      and ``Builders`` (one EntityObjectBuilder per entity; roots inline, others back references)
* ``snapshot.vrb``    EOB snapshots (component layout per composite definition) - untouched by these edits
* ``.container-info`` JSON metadata (display name, block count, PCU)
* ``icon.png``, ``screenshots/``

Functional blocks are children of their grid's ``HierarchyComponentObjectBuilder``. Groups live in the grid's
``CubeGridGroupsComponentObjectBuilder``; toolbars in each controller block's ``BlockToolbarServerObjectBuilder``.
Blocks referenced by groups/toolbars must be registered in the bundle's entity table (``Entities``/``Builders``).
"""

from __future__ import annotations

import json
import re
import shutil
import time
import uuid
from dataclasses import dataclass
from datetime import datetime
from pathlib import Path
from typing import Any, Iterable, Iterator

from . import paths
from .game.actions import Action, GameMetadata, load_metadata
from .game.catalog import BASE6_VECTORS, BlockType, Catalog, first_occupied_cell, quat_rotate, snap_direction
from .schemas import SchemaLibrary, default_library
from .vrb import Boxed, Document, Name, Obj, load
from .vrb.typemodel import P_BOOL, P_DOUBLE, P_INT32, P_SINGLE, P_STRING

GRID_FILE = "grid.json.vrb"
T = "Game2:Keen.Game2.Simulation."
TYPES = {
    "tile": T + "GameSystems.Toolbars.Actions.ToolbarActionTile",
    "target_block": T + "GameSystems.Toolbars.Targets.ToolbarActionBlock",
    "target_group": T + "GameSystems.Toolbars.Targets.ToolbarActionGroup",
    "toggle": T + "GameSystems.Toolbars.Actions.DetailModelToggleToolbarAction",
    "button": T + "GameSystems.Toolbars.Actions.DetailModelButtonToolbarAction",
    "set": T + "GameSystems.Toolbars.Actions.DetailModelSetToolbarAction",
    "grid_group": T + "WorldObjects.CubeBlocks.GridGroup",
    "target_kind": T + "GameSystems.Toolbars.Targets.ToolbarActionTargetKind",
}

# Tool actions (ToolbarActionTargetKind targets): fire every block of a kind like a hand tool, e.g. all drills.
# Component class that makes a block usable with each tool action.
TOOL_ACTIONS = {
    "Drill": ("Game2:Keen.Game2.Simulation.WorldObjects.Tools.Voxels.DrillComponent", "DrillBlockToolAction"),
    "Integrity": ("Game2:Keen.Game2.Simulation.WorldObjects.Tools.IntegrityToolComponent", "IntegrityBlockToolAction"),
    "Weapon": ("Game2:Keen.Game2.Simulation.WorldObjects.Weapons.ProjectileWeaponComponent", "WeaponBlockToolAction"),
    "Piston": ("Game2:Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks.PistonComponent", "PistonBlockToolAction"),
    "Hinge": ("Game2:Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks.HingeComponent", "HingeBlockToolAction"),
}
TOOL_ACTION_NS = T + "WorldObjects.CubeBlocks.Tools."


class BlueprintError(Exception):
    pass


def _bundle_entity_ids(doc: Document) -> Iterator[int]:
    """Entity ids of every EntityBundle in the document (root and nested)."""
    stack: list[Any] = [doc.root, *doc.extra_chunks.values()]
    while stack:
        o = stack.pop()
        if isinstance(o, dict):
            ents = o.get("Entities")
            if isinstance(ents, list) and "Builders" in o:
                yield from (e.value for e in ents if isinstance(e, Name) and isinstance(e.value, int))
            stack.extend(v for v in o.values() if isinstance(v, (dict, list, tuple)))
        elif isinstance(o, (list, tuple)):
            stack.extend(v for v in o if isinstance(v, (dict, list, tuple)))


def _short(type_name: str) -> str:
    return type_name.rsplit(".", 1)[-1]


def _components(model, builder: Obj) -> Iterator[tuple[str, Obj]]:
    for pair in builder.get("ObjectBuilders") or []:
        v = pair.get("Value")
        if isinstance(v, Obj):
            yield _short(model.schema_display(v.type)), v


# ---------------------------------------------------------------------------------------------

@dataclass(eq=False)
class Block:
    grid: "Grid"
    pair: Obj  # KeyedCollectionPair {Key, Value: EntityObjectBuilder}

    def __eq__(self, other: object) -> bool:
        return isinstance(other, Block) and other.pair is self.pair

    def __hash__(self) -> int:
        return id(self.pair)

    @property
    def bp(self) -> "Blueprint":
        return self.grid.bp

    @property
    def builder(self) -> Obj:
        return self.pair["Value"]

    @property
    def local_id(self) -> int:
        b = self.pair["Key"].bytes_le
        return int.from_bytes(b[8:16], "little") if b[:8] == bytes(8) else -1

    @property
    def ref(self) -> str:
        return f"{self.grid.label}:{self.local_id}" if self.local_id >= 0 else str(self.pair["Key"])

    @property
    def composite(self) -> str:
        d = self.builder.get("Definition")
        return str(d.value) if isinstance(d, Name) else str(d)

    @property
    def type(self) -> BlockType | None:
        return self.bp.catalog.block(self.composite) if self.bp.catalog else None

    @property
    def type_name(self) -> str:
        if self.bp.catalog:
            return self.bp.catalog.block_name(self.composite)
        return self.builder.get("DebugName") or self.composite

    def component(self, short_name: str) -> Obj | None:
        for name, ob in _components(self.bp.model, self.builder):
            if name == short_name:
                return ob
        return None

    @property
    def component_names(self) -> list[str]:
        return [n for n, _ in _components(self.bp.model, self.builder)]

    @property
    def component_types(self) -> list[str]:
        t = self.type
        if t:
            return t.component_types
        # Without the catalog, infer component classes from object builder names (best effort).
        return [self.bp.model.schema_display(ob.type).replace("ObjectBuilder", "Component")
                for _n, ob in _components(self.bp.model, self.builder)]

    def _name_holder(self) -> Obj | None:
        for _n, ob in _components(self.bp.model, self.builder):
            if "DisplayName" in ob and isinstance(ob["DisplayName"], dict):
                return ob
        return None

    @property
    def raw_name(self) -> str:
        h = self._name_holder()
        return (h["DisplayName"].get("RawText") or "") if h else ""

    @property
    def name(self) -> str:
        raw = self.raw_name
        if not raw:
            return self.type_name
        return self.bp.catalog.render(raw) if self.bp.catalog else raw

    @property
    def has_custom_name(self) -> bool:
        raw = self.raw_name
        return bool(raw) and "{Loc:" not in raw

    def rename(self, new_name: str) -> None:
        h = self._name_holder()
        if h is None:
            raise BlueprintError(f"block {self.ref} ({self.type_name}) has no editable name")
        h["DisplayName"]["RawText"] = new_name

    @property
    def transform(self) -> tuple[tuple[float, float, float], tuple[float, float, float, float]]:
        ct = self.component("ChildTransformComponentObjectBuilder")
        if not ct:
            return (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)
        t = ct["TransformWithEulerHint"]["Transform"]
        p, q = t["Position"], t["Orientation"]
        return (p["X"], p["Y"], p["Z"]), (q["X"], q["Y"], q["Z"], q["W"])

    @property
    def position(self) -> tuple[float, float, float]:
        return self.transform[0]

    def direction(self, local: str = "Forward") -> str:
        """Grid-space Base6 direction of one of the block's local axes."""
        return snap_direction(quat_rotate(self.transform[1], BASE6_VECTORS[local]))

    @property
    def thrust_direction(self) -> str | None:
        """Grid-space direction this thruster pushes the ship (None for non-thrusters)."""
        t = self.type
        local = t.thrust_direction if t else ("Forward" if self.component("ThrusterObjectBuilder") is not None else None)
        return self.direction(local) if local else None

    @property
    def occupied_cell(self) -> tuple[int, int, int]:
        p, q = self.transform
        return first_occupied_cell(self.type, p, q)

    @property
    def toolbar(self) -> "Toolbar | None":
        ob = self.component("BlockToolbarServerObjectBuilder")
        return Toolbar(self, ob) if ob is not None else None

    @property
    def enabled(self) -> bool | None:
        ob = self.component("PowerableBlockObjectBuilder")
        return ob.get("Enabled") if ob is not None else None

    def actions(self) -> list[Action]:
        return self.bp.metadata.actions_for(self.component_types)

    @property
    def tool(self) -> str | None:
        """Tool action family (Drill, Integrity = grinder/welder, Weapon, Piston, Hinge) for kind tiles."""
        comps = self.component_types
        for name, (component, _action) in TOOL_ACTIONS.items():
            if self.bp.metadata.satisfies(comps, component):
                return name
        return None

    @property
    def is_terminal(self) -> bool:
        """Has a terminal/toolbar presence (armor and decoration blocks do not)."""
        return bool(self.actions())

    @property
    def family(self) -> str:
        """Catalog folder of the block type, e.g. Thrusters, Lights, Batteries, Armors."""
        t = self.type
        if not t:
            return ""
        parts = t.path.split("/")
        return parts[1] if parts[0] == "Blocks" and len(parts) > 1 else parts[0]

    def __repr__(self) -> str:
        return f"<Block {self.ref} {self.name!r}>"


@dataclass(eq=False)
class Group:
    """A block group. Game rules (CubeGridGroupsComponent): a block is directly in at most one group of its grid,
    groups nest at most two levels (root groups and their subgroups), empty groups are dropped when saved."""

    grid: "Grid"
    ob: Obj
    parent: "Group | None" = None

    def __eq__(self, other: object) -> bool:
        return isinstance(other, Group) and other.ob is self.ob

    def __hash__(self) -> int:
        return id(self.ob)

    @property
    def name(self) -> str:
        return self.ob.get("DisplayName") or ""

    @property
    def path(self) -> list[str]:
        return (self.parent.path if self.parent else []) + [self.name]

    @property
    def path_str(self) -> str:
        return "/".join(self.path)

    @property
    def show_in_terminal(self) -> bool:
        return self.ob.get("ShowInTerminal", True)

    def _refs(self) -> list:
        if self.ob.get("Blocks") is None:
            self.ob["Blocks"] = []
        return self.ob["Blocks"]

    @property
    def blocks(self) -> list[Block]:
        """Blocks directly in this group."""
        out = []
        for ref in self.ob.get("Blocks") or []:
            b = self.grid.bp.block_for_entity(ref.value if isinstance(ref, Name) else ref)
            if b is not None:
                out.append(b)
        return out

    @property
    def subgroups(self) -> list["Group"]:
        return [Group(self.grid, g, self) for g in self.ob.get("SubGroups") or []]

    def all_blocks(self) -> list[Block]:
        """Blocks in this group and its subgroups (what a toolbar tile targeting the group acts on)."""
        out = list(self.blocks)
        seen = set(out)
        for g in self.subgroups:
            for b in g.all_blocks():
                if b not in seen:
                    out.append(b)
                    seen.add(b)
        return out

    def add(self, blocks: Iterable[Block]) -> dict[str, list[Block]]:
        """Add blocks, moving them out of any other group of the grid (a block lives in one group only)."""
        bp = self.grid.bp
        refs = self._refs()
        added, moved = [], []
        for b in blocks:
            if b.grid.root_index != self.grid.root_index:
                raise BlueprintError(f"block {b.ref} ({b.name}) is on grid {b.grid.name!r}, "
                                     f"group {self.path_str!r} is on grid {self.grid.name!r}")
            current = self.grid.group_of(b)
            if current == self:
                continue
            if current is not None:
                current.discard([b])
                moved.append(b)
            refs.append(Name(bp.entity_id(b)))
            added.append(b)
        return {"added": added, "moved": moved}

    def discard(self, blocks: Iterable[Block]) -> int:
        """Remove blocks directly in this group (subgroups untouched)."""
        ids = {self.grid.bp.entity_id(b, create=False) for b in blocks} - {None}
        refs = self._refs()
        before = len(refs)
        refs[:] = [r for r in refs if not (isinstance(r, Name) and r.value in ids)]
        return before - len(refs)

    def remove(self, blocks: Iterable[Block]) -> int:
        """Remove blocks from this group and its subgroups."""
        blocks = list(blocks)
        n = self.discard(blocks)
        for g in self.subgroups:
            n += g.remove(blocks)
        return n

    def set_blocks(self, blocks: Iterable[Block]) -> dict[str, list[Block]]:
        """Make the group's direct membership exactly ``blocks``."""
        blocks = list(blocks)
        keep = set(blocks)
        dropped = [b for b in self.blocks if b not in keep]
        self.discard(dropped)
        res = self.add(blocks)
        res["removed"] = dropped
        return res

    def rename(self, name: str) -> None:
        if not name or "/" in name:
            raise BlueprintError(f"invalid group name {name!r}")
        siblings = self.parent.subgroups if self.parent else self.grid.groups
        if any(g.name.lower() == name.lower() and g != self for g in siblings):
            raise BlueprintError(f"a group named {name!r} already exists there")
        old = self.path
        self.ob["DisplayName"] = name
        self.grid.bp.retarget_group_tiles(self.grid, old, self.path)

    @property
    def is_empty(self) -> bool:
        return not (self.ob.get("Blocks") or []) and not (self.ob.get("SubGroups") or [])

    def __repr__(self) -> str:
        return f"<Group {self.path_str!r} {len(self.ob.get('Blocks') or [])} blocks>"


@dataclass(eq=False)
class Grid:
    bp: "Blueprint"
    index: int | None  # position in the view: block refs ("0:12"), grid= selectors; None = outside the view
    builder: Obj
    root_index: int = -1  # position among the bundle's root builders

    def __post_init__(self) -> None:
        if self.root_index < 0:
            self.root_index = self.index if self.index is not None else -1

    @property
    def entity(self) -> int:
        return self.bp.root["Entities"][self.root_index].value

    @property
    def label(self) -> str:
        """Index used in block refs; grids outside the view (e.g. a docked station) show their name."""
        return str(self.index) if self.index is not None else f"[{self.name}]"

    def component(self, short_name: str) -> Obj | None:
        for name, ob in _components(self.bp.model, self.builder):
            if name == short_name:
                return ob
        return None

    @property
    def raw_name(self) -> str:
        ob = self.component("CubeGridObjectBuilder")
        return ((ob or {}).get("DisplayName") or {}).get("RawText") or ""

    @property
    def name(self) -> str:
        raw = self.raw_name
        return (self.bp.catalog.render(raw) if self.bp.catalog and raw
                else raw or f"Grid {self.index if self.index is not None else '#' + str(self.root_index)}")

    @property
    def is_root(self) -> bool:
        """Grid 0 of the view: a blueprint's first builder (the game names it after the blueprint title when
        pasting) or a world ship's main grid."""
        return self.index == 0

    def rename(self, name: str) -> None:
        ob = self.component("CubeGridObjectBuilder")
        if ob is None:
            raise BlueprintError("grid has no CubeGridObjectBuilder")
        ob["DisplayName"]["RawText"] = name
        if self.is_root and self.bp.TITLE_NAMES_ROOT:
            self.bp.title = name  # Blueprint.cs: GridRoot DisplayName = Meta.BaseMetadata.Title on load

    @property
    def blocks(self) -> list[Block]:
        h = self.component("HierarchyComponentObjectBuilder")
        return [Block(self, p) for p in (h or {}).get("Children") or [] if isinstance(p.get("Value"), dict)]

    # -- groups --

    @property
    def _groups_ob(self) -> Obj | None:
        return self.component("CubeGridGroupsComponentObjectBuilder")

    @property
    def groups(self) -> list[Group]:
        ob = self._groups_ob
        return [Group(self, g) for g in (ob or {}).get("Groups") or []]

    def all_groups(self) -> list[Group]:
        out = []

        def walk(gs):
            for g in gs:
                out.append(g)
                walk(g.subgroups)
        walk(self.groups)
        return out

    def find_group(self, path: str | list[str]) -> Group | None:
        parts = [p for p in (path.split("/") if isinstance(path, str) else path)]
        cur = self.groups
        found = None
        for p in parts:
            found = next((g for g in cur if g.name.lower() == p.lower()), None)
            if found is None:
                return None
            cur = found.subgroups
        return found

    def group_of(self, block: Block) -> Group | None:
        """The group directly containing ``block`` (None if ungrouped)."""
        eid = self.bp.entity_id(block, create=False)
        if eid is None:
            return None
        for g in self.all_groups():
            if any(isinstance(r, Name) and r.value == eid for r in g.ob.get("Blocks") or []):
                return g
        return None

    def ensure_group(self, path: str | list[str]) -> Group:
        """Find a group by path (``Thrusters/Up``), creating missing levels."""
        parts = [p for p in (path.split("/") if isinstance(path, str) else path) if p]
        if not 1 <= len(parts) <= 2:
            raise BlueprintError(f"group path {'/'.join(parts)!r}: groups nest at most two levels (Group/Subgroup)")
        parent = None
        for i in range(len(parts)):
            g = self.find_group(parts[: i + 1])
            if g is None:
                g = self.create_group(parts[i], parent)
            parent = g
        return parent  # type: ignore[return-value]

    def create_group(self, name: str, parent: Group | None = None) -> Group:
        ob = self._groups_ob
        if ob is None:
            raise BlueprintError(f"grid {self.name!r} has no groups component")
        if not name or "/" in name:
            raise BlueprintError(f"invalid group name {name!r}")
        if parent is not None and parent.parent is not None:
            raise BlueprintError("grid subgroups cannot have subgroups (max two levels)")
        siblings = parent.subgroups if parent else self.groups
        if any(g.name.lower() == name.lower() for g in siblings):
            raise BlueprintError(f"group {name!r} already exists")
        schema_idx = self.bp.ensure_type(TYPES["grid_group"])
        gs = self.bp.model.schema(schema_idx)
        g = Obj(schema_idx)
        for m in gs.members:
            if m.name == "Blocks":
                g["Blocks"] = []
            elif m.name == "SubGroups":
                g["SubGroups"] = []
            elif m.name == "DisplayName":
                g["DisplayName"] = name
            elif m.name == "ShowInTerminal":
                g["ShowInTerminal"] = True
            elif m.name == "Depth":
                g["Depth"] = 1  # runtime-only; the game recomputes it from the nesting and always saves 1
            else:
                raise BlueprintError(f"unexpected GridGroup member {m.name}")
        if parent:
            if parent.ob.get("SubGroups") is None:
                parent.ob["SubGroups"] = []
            parent.ob["SubGroups"].append(g)
        else:
            if ob.get("Groups") is None:
                ob["Groups"] = []
            ob["Groups"].append(g)
        return Group(self, g, parent)

    def delete_group(self, group: Group) -> None:
        """Delete a group (and its subgroups); its blocks become ungrouped."""
        holder = group.parent.ob["SubGroups"] if group.parent else self._groups_ob["Groups"]
        holder[:] = [g for g in holder if g is not group.ob]

    def prune_empty_groups(self) -> list[str]:
        """Drop groups without blocks or subgroups (the game does not keep them)."""
        dropped = []
        for g in reversed(self.all_groups()):
            if g.is_empty:
                dropped.append(g.path_str)
                self.delete_group(g)
        return dropped

    def __repr__(self) -> str:
        return f"<Grid {self.label} {self.name!r}>"


# ---------------------------------------------------------------------------------------------
# toolbars
# ---------------------------------------------------------------------------------------------

@dataclass
class TileView:
    page: int  # 1-based
    slot: int  # 1-based
    target_kind: str  # "block" | "group" | "kind" | "other" | "empty"
    target: str
    action_kind: str
    action: str
    detail_model: str | None
    value: Any = None
    valid: bool | None = None
    label: str = ""  # in-game action label, e.g. "Enabled", "Mode", "Connect"

    def describe(self) -> str:
        if self.target_kind == "empty":
            return "(empty)"
        v = f" = {self.value!r}" if self.action_kind == "set" else ""
        return f"{self.action_kind} {self.action}{v} -> {self.target_kind} {self.target}"

    def in_game(self) -> str:
        """Roughly the tooltip the game shows, e.g. "Lights: Toggle Enabled", "Power: Set Mode to Fill"."""
        if self.target_kind == "empty":
            return ""
        name = self.target.split(" ", 1)[1] if self.target_kind == "block" and " " in self.target else self.target
        if self.target_kind == "group":
            name = name.rsplit("/", 1)[-1]
        verb = {"toggle": "Toggle", "set": "Set", "button": "", "tool": "Use"}.get(self.action_kind, "")
        what = self.label or self.action.rsplit(".", 1)[-1]
        if self.action_kind == "set":
            val = str(self.value)
            if "(" in val:
                val = val.split("(", 1)[1].rstrip(")")
            return f"{name}: Set {what} to {val}"
        return f"{name}: {(verb + ' ' + what).strip()}" if self.action_kind != "tool" else f"{name}: use as tool"


@dataclass(eq=False)
class Toolbar:
    block: Block
    ob: Obj

    @property
    def bp(self) -> "Blueprint":
        return self.block.bp

    @property
    def pages(self) -> list[list[Any]]:
        return self.ob.get("Tiles") or []

    @property
    def shape(self) -> tuple[int, int]:
        p = self.pages
        return len(p), max((len(x) for x in p), default=0)

    def _check(self, page: int, slot: int) -> None:
        pages, slots = self.shape
        if not (1 <= page <= pages and 1 <= slot <= len(self.pages[page - 1])):
            raise BlueprintError(f"{self.block.name}: page/slot {page}/{slot} out of range ({pages} pages x {slots} slots)")

    def view(self) -> list[TileView]:
        out = []
        m = self.bp.model
        for pi, page in enumerate(self.pages, 1):
            for si, tile in enumerate(page, 1):
                out.append(self._view_tile(pi, si, tile))
        return out

    def _view_tile(self, pi: int, si: int, tile: Any) -> TileView:
        m = self.bp.model
        if not isinstance(tile, Obj):
            return TileView(pi, si, "empty", "", "", "", None)
        ttype = _short(m.schema_display(tile.type))
        ref, act = tile.get("Reference"), tile.get("Action")
        tk, tdesc, valid = "other", ttype, None
        if isinstance(ref, Obj):
            rt = _short(m.schema_display(ref.type))
            valid = ref.get("Valid")
            if rt == "ToolbarActionBlock":
                b = self.bp.block_for_entity(ref["Block"].value) if isinstance(ref.get("Block"), Name) else None
                if b is None:
                    cell = ref.get("OccupiedCell") or {}
                    b = self.bp.block_at_cell((cell.get("X"), cell.get("Y"), cell.get("Z")), str(getattr(ref.get("Composite"), "value", "")))
                label = self.bp.render(((ref.get("Label") or {}).get("RawText")))
                tk, tdesc = "block", f"{b.ref} {b.name}" if b else f"(missing) {label}"
            elif rt == "ToolbarActionGroup":
                tk, tdesc = "group", "/".join(ref.get("GroupName") or [])
            elif rt == "ToolbarActionTargetKind":
                k = ref.get("Kind")
                tk, tdesc = "kind", self.bp.catalog.kind_name(str(k.value)) if (self.bp.catalog and isinstance(k, Name)) else str(k)
            else:
                tdesc = rt
        ak, aname, dm, value, label = "other", "", None, None, ""
        if isinstance(act, Obj):
            at = _short(m.schema_display(act.type))
            dm = act.get("DetailModelType")
            short = (dm or "").rsplit(".", 1)[-1].removesuffix("BlockDetailModel").removesuffix("DetailModel")
            if at == "DetailModelToggleToolbarAction":
                ak, aname = "toggle", f"{short}.{act.get('PropertyName')}"
            elif at == "DetailModelButtonToolbarAction":
                ak, aname = "button", f"{short}.{act.get('MethodName')}"
            elif at == "DetailModelSetToolbarAction":
                ak, aname = "set", f"{short}.{act.get('PropertyName')}"
                v = act.get("Value")
                value = v.value if isinstance(v, Boxed) else v
                a = next((x for x in self.bp.metadata.actions_for_model(dm) if x.member == act.get("PropertyName")
                          and x.kind == "set"), None)
                if a is not None and a.enum:
                    value = next((k if l == k else f"{k} ({l})" for k, n, l in self.bp.enum_options(a) if n == value), value)
            elif at.endswith("BlockToolAction"):
                ak, aname = "tool", at.removesuffix("BlockToolAction")
            else:
                ak, aname = "other", at
            member = act.get("PropertyName") or act.get("MethodName")
            meta = next((x for x in self.bp.metadata.actions_for_model(dm) if x.member == member), None)
            if meta is not None:
                label = self.bp.catalog.text(meta.label) if self.bp.catalog else meta.label
        return TileView(pi, si, tk, tdesc, ak, aname, dm, value, valid, label)

    def clear(self, page: int, slot: int) -> None:
        self._check(page, slot)
        self.pages[page - 1][slot - 1] = None

    def set(self, page: int, slot: int, target: "Block | Group", action: Action, value: Any = None) -> TileView:
        self._check(page, slot)
        bp = self.bp
        tile = Obj(bp.ensure_type(TYPES["tile"]))
        ts = bp.model.schema(tile.type)
        reference = self._target(target)
        for m in ts.members:
            if m.name == "Icon":
                # what ToolbarActionTile.GetReferenceIcon returns (the client recomputes it, the game stores it)
                tile["Icon"] = reference.get("GroupIcon") if "GroupIcon" in reference else (
                    target.type.icon if isinstance(target, Block) and target.type else None)
            elif m.name == "Overlays":
                tile["Overlays"] = []
            elif m.name == "Reference":
                tile["Reference"] = reference
            elif m.name == "Action":
                tile["Action"] = self._action(action, value)
            else:
                raise BlueprintError(f"unexpected ToolbarActionTile member {m.name} (game version change?)")
        self.pages[page - 1][slot - 1] = tile
        return self._view_tile(page, slot, tile)

    def set_tool(self, page: int, slot: int, block: Block) -> TileView:
        """Kind tile: fire all blocks of ``block``'s kind like a hand tool (drills, grinders, welders, weapons)."""
        self._check(page, slot)
        bp = self.bp
        tool = block.tool
        if tool is None:
            raise BlueprintError(f"{block.name} has no tool action (supported: drills, grinders, welders, weapons, pistons, hinges)")
        kind = block.type.kind if block.type else None
        if not kind:
            raise BlueprintError(f"block kind of {block.name} unknown (catalog missing?)")
        tile = Obj(bp.ensure_type(TYPES["tile"]))
        ref = Obj(bp.ensure_type(TYPES["target_kind"]))
        fields = {"Kind": Name(uuid.UUID(kind)), "Valid": True}
        for m in bp.model.schema(ref.type).members:
            if m.name not in fields:
                raise BlueprintError(f"unexpected member {m.name} on ToolbarActionTargetKind")
            ref[m.name] = fields[m.name]
        act = Obj(bp.ensure_type(TOOL_ACTION_NS + TOOL_ACTIONS[tool][1]))
        if bp.model.schema(act.type).members:
            raise BlueprintError(f"{TOOL_ACTIONS[tool][1]} has members; this game version is not supported for tool tiles")
        tile_fields = {"Icon": block.type.icon, "Overlays": [], "Reference": ref, "Action": act}
        for m in bp.model.schema(tile.type).members:
            if m.name not in tile_fields:
                raise BlueprintError(f"unexpected ToolbarActionTile member {m.name}")
            tile[m.name] = tile_fields[m.name]
        self.pages[page - 1][slot - 1] = tile
        return self._view_tile(page, slot, tile)

    def tiles(self) -> Iterator[tuple[int, int, Obj]]:
        for pi, page in enumerate(self.pages, 1):
            for si, tile in enumerate(page, 1):
                if isinstance(tile, Obj):
                    yield pi, si, tile

    def _target(self, target: "Block | Group") -> Obj:
        bp = self.bp
        if isinstance(target, Block):
            o = Obj(bp.ensure_type(TYPES["target_block"]))
            cell = target.occupied_cell
            fields = {
                "Block": Name(bp.entity_id(target)),
                "Grid": Name(target.grid.entity),
                "OccupiedCell": {"X": cell[0], "Y": cell[1], "Z": cell[2]},
                "Valid": True,
                "Label": {"RawText": target.raw_name or target.type_name},
                "GridName": {"RawText": target.grid.raw_name},
                "Composite": Name(uuid.UUID(target.composite)),
            }
        else:
            o = Obj(bp.ensure_type(TYPES["target_group"]))
            first = target.all_blocks()[:1]
            icon = None
            if first and first[0].type and first[0].type.icon:
                icon = first[0].type.icon
            if icon is None:
                raise BlueprintError(f"cannot pick an icon for group {target.name!r}: it has no blocks with a known type")
            fields = {
                "GroupName": list(target.path),
                "Grid": Name(target.grid.entity),
                "Label": {"RawText": target.name},
                "Valid": True,
                "GridName": {"RawText": target.grid.raw_name},
                "GroupIcon": icon,
            }
        for m in bp.model.schema(o.type).members:
            if m.name not in fields:
                raise BlueprintError(f"unexpected member {m.name} on {bp.model.schema_display(o.type)}")
            o[m.name] = fields[m.name]
        return o

    def _action(self, action: Action, value: Any) -> Obj:
        bp = self.bp
        o = Obj(bp.ensure_type(TYPES[action.kind]))
        fields: dict[str, Any] = {"DetailModelType": action.detail_model}
        if action.kind == "button":
            fields["MethodName"] = action.member
        else:
            fields["PropertyName"] = action.member
        if action.kind == "set":
            fields["Value"] = bp.box_value(action, value)
        for m in bp.model.schema(o.type).members:
            if m.name not in fields:
                raise BlueprintError(f"unexpected member {m.name} on {bp.model.schema_display(o.type)}")
            o[m.name] = fields[m.name]
        return o


# ---------------------------------------------------------------------------------------------

class Blueprint:
    """An entity bundle seen as one ship: a blueprint, or (``world.WorldShip``) a ship inside a world save.

    ``scope`` limits the view to some root builders (the grids of one ship in a world). Selection, groups and
    toolbars work on the view; entity lookups (tile targets, group members) search the whole bundle.
    """

    KIND = "blueprint"
    TITLE_NAMES_ROOT = True  # renaming grid 0 renames the blueprint (the game names the pasted ship after the title)

    def __init__(self, folder: Path, doc: Document, info: dict | None, catalog: Catalog | None,
                 metadata: GameMetadata | None = None, library: SchemaLibrary | None = None,
                 scope: list[int] | None = None):
        self.folder = folder
        self.doc = doc
        self.info = info
        self.catalog = catalog
        self.metadata = metadata or load_metadata()
        self._library = library
        self._scope = list(scope) if scope is not None else None
        self._entity_index: dict[int, int] | None = None
        self._blocks: list[Block] | None = None
        self._all_blocks: list[Block] | None = None
        self._by_oid: dict[int, Block] | None = None
        self._grids: list[Grid] | None = None
        self._all_grids: list[Grid] | None = None
        self._next_entity: int | None = None
        self.title: str | None = None  # new blueprint title (also the pasted ship's name), written by save()

    # -- loading / saving --

    @staticmethod
    def resolve_folder(ref: str | Path) -> Path:
        p = Path(ref)
        if p.is_file() and p.name == GRID_FILE:
            return p.parent
        if p.is_dir() and (p / GRID_FILE).exists():
            return p
        cand = paths.blueprints_dir() / str(ref)
        if (cand / GRID_FILE).exists():
            return cand
        names = list_blueprints()
        hits = [b for b in names if b["name"].lower() == str(ref).lower()] or \
               [b for b in names if str(ref).lower() in b["name"].lower()]
        if len(hits) == 1:
            return Path(hits[0]["path"])
        if len(hits) > 1:
            raise BlueprintError(f"blueprint {ref!r} is ambiguous: {[h['name'] for h in hits]}")
        raise BlueprintError(f"blueprint {ref!r} not found in {paths.blueprints_dir()}")

    @classmethod
    def open(cls, ref: str | Path, catalog: Catalog | None = None) -> "Blueprint":
        folder = cls.resolve_folder(ref)
        grid_file = folder / GRID_FILE
        plain = folder / "grid.json"
        if plain.exists():
            raise BlueprintError(f"{plain} exists: the game loads it instead of {GRID_FILE}; remove it first")
        doc = load(grid_file)
        if not doc.root_type_name.endswith("EntityBundle"):
            raise BlueprintError(f"{grid_file} is not an entity bundle ({doc.root_type_name})")
        info = None
        ci = folder / ".container-info"
        if ci.exists():
            info = json.loads(ci.read_text(encoding="utf-8-sig"))
        return cls(folder, doc, info, catalog)

    @property
    def model(self):
        return self.doc.model

    @property
    def root(self) -> Obj:
        return self.doc.root

    @property
    def library(self) -> SchemaLibrary:
        if self._library is None:
            self._library = default_library()
        return self._library

    @property
    def name(self) -> str:
        try:
            return self.info["$Value"]["Meta"]["UserInfo"]["DisplayName"]["RawText"]
        except (TypeError, KeyError):
            return self.folder.name

    @property
    def game_version(self) -> str | None:
        return next((".".join(map(str, b.version)) for b in self.doc.bundles if b.name == "Game2"), None)

    def render(self, raw: str | None) -> str:
        return self.catalog.render(raw) if self.catalog and raw else (raw or "")

    def backup(self) -> Path:
        dest_root = paths.data_dir() / "VesperBackups"
        stamp = datetime.now().strftime("%Y%m%d-%H%M%S")
        dest = dest_root / f"{self.folder.name}-{stamp}"
        n = 1
        while dest.exists():
            n += 1
            dest = dest_root / f"{self.folder.name}-{stamp}-{n}"
        shutil.copytree(self.folder, dest)
        keep = 20  # per blueprint, newest first
        pat = re.compile(re.escape(self.folder.name) + r"-\d{8}-\d{6}(-\d+)?")
        old = sorted((d for d in dest_root.iterdir() if d.is_dir() and pat.fullmatch(d.name)),
                     key=lambda d: d.name, reverse=True)[keep:]
        for d in old:
            shutil.rmtree(d, ignore_errors=True)
        return dest

    def save(self, out: str | Path | None = None, backup: bool = True, new_name: str | None = None) -> dict:
        """Write the blueprint. ``out`` = new folder (copy) or None to overwrite in place (with a backup)."""
        result: dict[str, Any] = {}
        pruned = [p for g in self.grids for p in g.prune_empty_groups()]
        if pruned:
            result["pruned_empty_groups"] = pruned
        self.refresh_tiles()
        data = self.doc.encode()
        from .vrb import decode as _decode
        _decode(data)  # never write something we cannot read back
        if out is None:
            target = self.folder
            if backup:
                result["backup"] = str(self.backup())
        else:
            target = Path(out)
            if not target.is_absolute() and len(target.parts) == 1:
                target = paths.blueprints_dir() / target
            if target.exists():
                raise BlueprintError(f"{target} already exists")
            shutil.copytree(self.folder, target)
        tmp = target / (GRID_FILE + ".tmp")
        tmp.write_bytes(data)
        tmp.replace(target / GRID_FILE)
        if self.info is not None:
            info = json.loads(json.dumps(self.info))
            try:
                meta = info["$Value"]["Meta"]
                display = new_name or self.title or (target.name if out is not None else None)
                if display:
                    meta["UserInfo"]["DisplayName"]["RawText"] = display
                    meta["BaseMetadata"]["Title"] = display
                    if out is not None:  # a copy is a new local blueprint, not the workshop item
                        meta["BaseMetadata"]["Id"] = None
                        meta["BaseMetadata"]["WorkshopURL"] = None
                        meta["BaseMetadata"]["IsSubscribed"] = False
                now = datetime.now().astimezone().isoformat()
                meta["LastEdited"] = now
                meta["BaseMetadata"]["UpdatedAt"] = now
            except (KeyError, TypeError):
                pass
            (target / ".container-info").write_text(json.dumps(info, indent=2, ensure_ascii=False), encoding="utf-8")
        result["path"] = str(target)
        return result

    # -- structure --

    @property
    def grids(self) -> list[Grid]:
        """Grids of the view: every root grid of a blueprint, one ship's grids in a world (main grid first)."""
        if self._grids is None:
            self.all_grids()
        return self._grids  # type: ignore[return-value]

    def all_grids(self) -> list[Grid]:
        """Every root grid of the bundle in builder order (grids outside the view have ``index`` None)."""
        if self._all_grids is None:
            pos = {ri: n for n, ri in enumerate(self._scope)} if self._scope is not None else None
            grids = []
            for i in range(self.root["Roots"]):
                b = self.root["Builders"][i]
                if isinstance(b, Obj) and any(n == "CubeGridObjectBuilder" for n, _ in _components(self.model, b)):
                    grids.append(Grid(self, i if pos is None else pos.get(i), b, root_index=i))
            self._all_grids = grids
            self._grids = sorted((g for g in grids if g.index is not None), key=lambda g: g.index)
        return self._all_grids

    def grid_by_entity(self, entity: int) -> Grid | None:
        return next((g for g in self.all_grids() if g.entity == entity), None)

    def blocks(self) -> list[Block]:
        if self._blocks is None:
            self._blocks = [b for g in self.grids for b in g.blocks]
        return self._blocks

    def all_blocks(self) -> list[Block]:
        """Blocks of every grid in the bundle; the view's blocks are the same objects ``blocks()`` returns."""
        if self._all_blocks is None:
            if self._scope is None:
                self._all_blocks = self.blocks()
            else:
                mine: dict[int, list[Block]] = {}
                for b in self.blocks():
                    mine.setdefault(b.grid.root_index, []).append(b)
                self._all_blocks = [b for g in self.all_grids() for b in mine.get(g.root_index, g.blocks)]
        return self._all_blocks

    def block(self, ref: str) -> Block:
        ref = ref.strip().lstrip("#")
        gi, _, bi = ref.rpartition(":")
        grids = self.grids
        for b in self.blocks():
            if b.ref == ref or (not gi and str(b.local_id) == bi and len(grids) == 1):
                return b
        raise BlueprintError(f"no block {ref!r} (use '<grid>:<id>', see `vesper blocks`)")

    def grid(self, ref: str | int | None = None) -> Grid:
        grids = self.grids
        if ref is None:
            if len(grids) == 1:
                return grids[0]
            return max(grids, key=lambda g: len(g.blocks))
        for g in grids:
            if str(g.index) == str(ref) or g.name.lower() == str(ref).lower():
                return g
        raise BlueprintError(f"no grid {ref!r}; grids: {[(g.index, g.name) for g in grids]}")

    def controllers(self) -> list[Block]:
        return [b for b in self.blocks() if b.component("BlockToolbarServerObjectBuilder") is not None]

    def main_controller(self) -> Block | None:
        ctrls = self.controllers()
        cockpits = [b for b in ctrls if b.component("CockpitObjectBuilder") is not None]
        return (cockpits or ctrls or [None])[0]

    def ship_direction(self, grid_direction: str, reference: Block | None = None) -> str:
        """Translate a grid-space direction into the pilot's frame of a cockpit (Forward/Up/... as seen when seated)."""
        ref = reference or self.main_controller()
        if ref is None:
            return grid_direction
        q = ref.transform[1]
        v = BASE6_VECTORS[grid_direction]
        # inverse rotate by the cockpit orientation
        x, y, z, w = q
        local = quat_rotate((-x, -y, -z, w), v)
        return snap_direction(local)

    # -- entity table --

    def _index(self) -> dict[int, int]:
        if self._entity_index is None:
            self._entity_index = {e.value: i for i, e in enumerate(self.root["Entities"])}
        return self._entity_index

    def block_for_entity(self, entity_id: int) -> Block | None:
        i = self._index().get(entity_id)
        if i is None:
            return None
        b = self.root["Builders"][i]
        oid = b.value if isinstance(b, Name) else getattr(b, "object_id", None)
        if self._by_oid is None:
            self._by_oid = {blk.builder.object_id: blk for blk in self.all_blocks() if blk.builder.object_id is not None}
        return self._by_oid.get(oid) if oid is not None else None

    def block_at_cell(self, cell, composite: str | None = None) -> Block | None:
        for b in self.blocks():
            if b.occupied_cell == tuple(cell) and (not composite or b.composite == composite):
                return b
        return None

    def entity_id(self, block: Block, create: bool = True) -> int | None:
        """Entity id of a block, registering it in the bundle's entity table when needed."""
        oid = block.builder.object_id
        builders = self.root["Builders"]
        for i, b in enumerate(builders):
            if b is block.builder or (isinstance(b, Name) and b.value == oid):
                return self.root["Entities"][i].value
        if not create:
            return None
        if oid is None:
            raise BlueprintError(f"block {block.ref} has no shared object id; cannot reference it")
        new = self._allocate_entity_id()
        self.root["Entities"].append(Name(new))
        builders.append(Name(oid))
        self._entity_index = None
        return new

    def _allocate_entity_id(self) -> int:
        """A new entity id above every id the file uses.

        Entity ids are shared by every entity bundle in the file (nested ones too: encounters, projections) and, in
        world saves, by sessioncomponents.vrb. The game numbers them from 0 on each save
        (EntityProxySerializationContext) and writes sessioncomponents first, so its ids sit below the ones
        savegame.vrb adds: the maximum over this file's bundles bounds them all.
        """
        if self._next_entity is None:
            self._next_entity = max(_bundle_entity_ids(self.doc), default=-1) + 1
        new = self._next_entity
        self._next_entity += 1
        return new

    # -- toolbar maintenance --

    def toolbars(self) -> list[Toolbar]:
        return [c.toolbar for c in self.controllers()]  # type: ignore[misc]

    def all_toolbars(self) -> list[Toolbar]:
        """Toolbars of every grid in the file, not only the view (a station's button panel may use a ship's group)."""
        if self._scope is None:
            return self.toolbars()
        return [b.toolbar for b in self.all_blocks()  # type: ignore[misc]
                if b.component("BlockToolbarServerObjectBuilder") is not None]

    def _tile_ref(self, tile: Obj, short: str) -> Obj | None:
        ref = tile.get("Reference")
        if isinstance(ref, Obj) and _short(self.model.schema_display(ref.type)) == short:
            return ref
        return None

    def retarget_group_tiles(self, grid: Grid, old_path: list[str], new_path: list[str]) -> int:
        """After a group rename, point tiles at the new name (the game resolves groups by name path)."""
        n = 0
        low = [p.lower() for p in old_path]
        for tb in self.all_toolbars():
            for _p, _s, tile in tb.tiles():
                ref = self._tile_ref(tile, "ToolbarActionGroup")
                if ref is None or not isinstance(ref.get("Grid"), Name) or ref["Grid"].value != grid.entity:
                    continue
                name = list(ref.get("GroupName") or [])
                if [x.lower() for x in name[: len(low)]] == low:
                    ref["GroupName"] = list(new_path) + name[len(low):]
                    if len(name) == len(low):
                        ref["Label"] = {"RawText": new_path[-1]}
                    n += 1
        return n

    def refresh_tiles(self) -> None:
        """Sync labels and names stored in tiles with the current block, group and grid names."""
        for tb in self.toolbars():
            for _p, _s, tile in tb.tiles():
                ref = self._tile_ref(tile, "ToolbarActionBlock")
                if ref is not None and isinstance(ref.get("Block"), Name):
                    b = self.block_for_entity(ref["Block"].value)
                    if b is not None:
                        ref["Label"] = {"RawText": b.raw_name or b.type_name}
                        ref["GridName"] = {"RawText": b.grid.raw_name}
                    continue
                ref = self._tile_ref(tile, "ToolbarActionGroup")
                if ref is not None and isinstance(ref.get("Grid"), Name):
                    grid = self.grid_by_entity(ref["Grid"].value)
                    if grid is not None:
                        ref["GridName"] = {"RawText": grid.raw_name}

    def validate(self) -> list[str]:
        """Problems the game would silently fix or drop when loading this blueprint."""
        issues = []
        entity_ids = [e.value for e in self.root["Entities"]]
        if len(entity_ids) != len(set(entity_ids)):
            issues.append("duplicate entity ids in the entity table")
        if len(self.root["Entities"]) != len(self.root["Builders"]):
            issues.append("entity table and builder table lengths differ")
        for grid in self.grids:
            seen: dict[int, str] = {}
            for g in grid.all_groups():
                if len(g.path) > 2:
                    issues.append(f"group {g.path_str!r} is nested deeper than two levels")
                if g.is_empty:
                    issues.append(f"group {g.path_str!r} is empty (the game drops it)")
                for r in g.ob.get("Blocks") or []:
                    eid = r.value if isinstance(r, Name) else None
                    b = self.block_for_entity(eid) if eid is not None else None
                    if b is None:
                        issues.append(f"group {g.path_str!r} references an unknown block entity {eid}")
                    elif b.grid.root_index != grid.root_index:
                        issues.append(f"group {g.path_str!r} contains {b.ref} from another grid")
                    if eid in seen:
                        issues.append(f"block {b.ref if b else eid} is in both {seen[eid]!r} and {g.path_str!r} "
                                      f"(the game keeps only the first)")
                    seen.setdefault(eid, g.path_str)
        for tb in self.toolbars():
            for v in tb.view():
                if v.target_kind == "block" and v.target.startswith("(missing)"):
                    issues.append(f"{tb.block.ref} toolbar {v.page}.{v.slot}: target block not found")
                if v.target_kind == "group":
                    ref = self._tile_ref(tb.pages[v.page - 1][v.slot - 1], "ToolbarActionGroup")
                    grid = self.grid_by_entity(ref["Grid"].value) if isinstance(ref.get("Grid"), Name) else None
                    if grid is None or grid.find_group(ref.get("GroupName") or []) is None:
                        issues.append(f"{tb.block.ref} toolbar {v.page}.{v.slot}: group {v.target!r} not found")
        return issues

    # -- types and values --

    def ensure_type(self, display_name: str) -> int:
        return self.library.ensure(self.model, display_name)

    def box_value(self, action: Action, value: Any) -> Boxed:
        vt = action.value_type or ""
        if vt == "System.Boolean":
            return Boxed(P_BOOL, _parse_bool(value))
        if vt in ("System.Single", "System.Double", "System.Int32"):
            num = _parse_number(value, action)
            if vt == "System.Int32":
                if num != int(num):
                    raise BlueprintError(f"{action.key} takes a whole number, got {value!r}")
                return Boxed(P_INT32, int(num))
            return Boxed(P_SINGLE if vt == "System.Single" else P_DOUBLE, float(num))
        if vt == "System.String":
            return Boxed(P_STRING, str(value))
        if action.enum:
            num = None
            s = str(value).strip().lower()
            for name, n, label in self.enum_options(action):
                if s in (name.lower(), label.lower()):
                    num = n
                    break
            if num is None:
                try:
                    num = int(value)
                except ValueError:
                    raise BlueprintError(f"{action.key}: {value!r} is not one of "
                                         f"{[f'{k} ({l})' if l != k else k for k, _n, l in self.enum_options(action)]}") from None
                if num not in {n for _k, n, _l in self.enum_options(action)}:
                    raise BlueprintError(f"{action.key}: {num} is not a valid option")
            return Boxed(self.ensure_type(vt), num)
        raise BlueprintError(f"setting values of type {vt} from the toolbar is not supported yet")

    def enum_options(self, action: Action) -> list[tuple[str, int, str]]:
        """(code name, value, in-game label) per option; labels follow the game's ``<Enum>_<Name>`` text keys."""
        enum_type = (action.value_type or "").rsplit(".", 1)[-1]
        out = []
        for name, n in action.enum or ():
            label = self.catalog.texts.get(f"{enum_type}_{name}") if self.catalog else None
            out.append((name, n, label or name))
        return out

    def find_blocks(self, query: str | None = None, grid: Grid | None = None) -> list[Block]:
        return select_blocks(self, query, grid)


def _parse_number(v: Any, action: Action) -> float:
    """Number within the action's [Range]; ``"50%"`` maps onto the range (0..1 -> 0.5)."""
    lo = hi = None
    if action.range:
        try:
            lo, hi = float(action.range[0]), float(action.range[1])
        except (TypeError, ValueError):
            lo = hi = None  # symbolic bounds (e.g. SurfaceIndexMax)
    s = str(v).strip()
    try:
        if s.endswith("%"):
            pct = float(s[:-1]) / 100
            num = lo + (hi - lo) * pct if lo is not None and hi is not None else pct
        else:
            num = float(s)
    except ValueError:
        raise BlueprintError(f"{action.key} takes a number, got {v!r}") from None
    if lo is not None and hi is not None and not lo <= num <= hi:
        hint = f" (did you mean {num / 100:g}, i.e. \"{s}%\"?)" if hi == 1 and 1 < num <= 100 else ""
        raise BlueprintError(f"{action.key} must be within {lo:g}..{hi:g}, got {num:g}{hint}")
    return num


def _parse_bool(v: Any) -> bool:
    if isinstance(v, bool):
        return v
    s = str(v).strip().lower()
    if s in ("1", "true", "on", "yes", "enable", "enabled"):
        return True
    if s in ("0", "false", "off", "no", "disable", "disabled"):
        return False
    raise BlueprintError(f"not a boolean: {v!r}")


# ---------------------------------------------------------------------------------------------
# block selection
# ---------------------------------------------------------------------------------------------

SELECTOR_HELP = """\
Block selectors. Space separated terms are ANDed, commas inside a term mean OR, a leading ! negates a term.
Quote values with spaces: type="hydrogen tank".
  0:12 / 0:12,0:13  blocks by reference (grid:id), as shown by `vesper blocks`
  name=Thruster*    display name (glob; plain text = substring), case-insensitive
  type=thruster     block type name, catalog path or kind (substring, case-insensitive)
  family=Lights     catalog family folder: Thrusters, Lights, Batteries, Tanks, Connectors, LandingGear, ...
  thrust=up         thrusters by the direction they push the ship, relative to the main cockpit
                    (forward, backward, left, right, up, down)
  facing=forward    blocks whose front faces this way, relative to the main cockpit
  group=Lights      blocks in a group or its subgroups (path with '/')
  has=Magnetic      blocks supporting a toolbar action or detail model (has=Powerable.Enabled, has=Door)
  grid=1            blocks on this grid (index or name)
  tool              blocks usable as a tool tile (drills, grinders, welders, weapons, pistons, hinges)
  terminal          blocks with toolbar actions (not armor/decoration)
  grouped / ungrouped
  all               every block
"""

SELECTOR_KEYS = ("name", "type", "family", "thrust", "facing", "group", "has", "grid", "ref", "id")
SELECTOR_FLAGS = ("all", "tool", "terminal", "grouped", "ungrouped")
_REF_RE = re.compile(r"#?\d+(:\d+)?")


def _glob(pattern: str, text: str) -> bool:
    import fnmatch

    return fnmatch.fnmatch(text.lower(), pattern.lower())


def _grouped_blocks(bp: Blueprint) -> set[Block]:
    out: set[Block] = set()
    for grid in bp.grids:
        for g in grid.groups:
            out.update(g.all_blocks())
    return out


def select_blocks(bp: Blueprint, query: str | None, grid: Grid | None = None) -> list[Block]:
    """Blocks matching a selector (see SELECTOR_HELP), in blueprint order."""
    import shlex

    blocks = list(grid.blocks if grid else bp.blocks())
    if not query or not query.strip():
        return blocks
    try:
        terms = shlex.split(query)
    except ValueError as e:
        raise BlueprintError(f"bad selector {query!r}: {e}") from None
    for term in terms:
        negate = term.startswith("!") and len(term) > 1
        if negate:
            term = term[1:]
        tl = term.lower()
        if tl in SELECTOR_FLAGS:
            if tl == "all":
                keep = set(blocks)
            elif tl == "tool":
                keep = {b for b in blocks if b.tool}
            elif tl == "terminal":
                keep = {b for b in blocks if b.is_terminal}
            else:
                grouped = _grouped_blocks(bp)
                keep = {b for b in blocks if (b in grouped) == (tl == "grouped")}
        elif "=" not in term and all(_REF_RE.fullmatch(t) for t in term.split(",") if t):
            keep = {bp.block(t) for t in term.split(",") if t}
        else:
            key, val = term.split("=", 1) if "=" in term else ("type", term)
            key = key.lower()
            if key not in SELECTOR_KEYS:
                raise BlueprintError(f"unknown selector {key!r}\n{SELECTOR_HELP}")
            opts = [v.strip() for v in val.split(",") if v.strip()]
            keep = _match_key(bp, blocks, key, opts)
        blocks = [b for b in blocks if (b in keep) != negate]
    return blocks


def _match_key(bp: Blueprint, blocks: list[Block], key: str, opts: list[str]) -> set[Block]:
    keep: set[Block] = set()
    low = [o.lower() for o in opts]
    if key == "group":
        for o in opts:
            for grid in bp.grids:
                g = grid.find_group(o)
                if g is None and "/" not in o:
                    g = next((x for x in grid.all_groups() if x.name.lower() == o.lower()), None)
                if g is not None:
                    keep.update(g.all_blocks())
        return keep
    for b in blocks:
        if key == "name":
            hit = any(_glob(o if any(c in o for c in "*?[") else f"*{o}*", b.name) for o in opts)
        elif key == "type":
            t = b.type
            hay = [b.type_name.lower(), b.composite]
            if t:
                hay += [t.path.lower(), (bp.catalog.kind_name(t.kind) if bp.catalog else "").lower()]
            hit = any(o in h for o in low for h in hay)
        elif key == "family":
            hit = b.family.lower() in low
        elif key == "thrust":
            td = b.thrust_direction
            hit = bool(td) and bp.ship_direction(td).lower() in low
        elif key == "facing":
            hit = bp.ship_direction(b.direction("Forward")).lower() in low
        elif key == "has":
            hit = any(o in (a.key.lower(), a.model_short.lower(), a.member.lower()) for a in b.actions() for o in low)
        elif key == "grid":
            hit = str(b.grid.index) in opts or b.grid.name.lower() in low
        else:  # ref / id
            hit = b.ref in opts
        if hit:
            keep.add(b)
    return keep


def bp_all_groups(bp: Blueprint) -> list[Group]:
    return [g for grid in bp.grids for g in grid.all_groups()]


def list_blueprints(folder: Path | None = None) -> list[dict]:
    root = folder or paths.blueprints_dir()
    out = []
    if not root.exists():
        return out
    for d in sorted(root.iterdir()):
        if not (d / GRID_FILE).exists():
            continue
        entry: dict[str, Any] = {"name": d.name, "path": str(d), "modified": time.strftime(
            "%Y-%m-%d %H:%M", time.localtime((d / GRID_FILE).stat().st_mtime))}
        try:
            info = json.loads((d / ".container-info").read_text(encoding="utf-8-sig"))
            meta = info["$Value"]["Meta"]
            entry["name"] = meta["UserInfo"]["DisplayName"]["RawText"] or d.name
            entry["blocks"] = meta.get("BlockCount")
            entry["pcu"] = meta.get("PCU")
            entry["game_build"] = meta.get("GameBuildNumber")
        except (OSError, ValueError, KeyError, TypeError):
            pass
        out.append(entry)
    return out
