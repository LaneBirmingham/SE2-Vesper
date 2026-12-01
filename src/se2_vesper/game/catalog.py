"""Block catalog built from the game's own content files.

Sources (all inside ``GameData/Vanilla/Content`` of the install):

* ``**/*.def``              JSON definitions (game JSON serialization format, often delta-encoded)
* ``definitionsets.vrb``    index of every definition: type, base definition, partials
* ``contentcache.vrb``      generated block data (cell occupancy per block model)
* ``MainMenuData/Texts/<lang>/*.loc-texts``  localization tables

The resolved catalog is cached as JSON in :func:`se2_vesper.paths.cache_dir` and rebuilt automatically
when the game files change (keyed on the size/mtime of ``definitionsets.vrb`` and ``contentcache.vrb``).
"""

from __future__ import annotations

import hashlib
import json
import math
import re
from dataclasses import asdict, dataclass, field
from functools import cached_property
from pathlib import Path
from typing import Any, Iterable

from .. import paths
from ..vrb import load as load_vrb
from ..vrb.archive import read_archive
from ..vrb.jsonview import to_json

CATALOG_FORMAT = 3
NULL_GUID = "00000000-0000-0000-0000-000000000000"

BASE6 = ["Forward", "Backward", "Left", "Right", "Up", "Down"]
BASE6_VECTORS = {
    "Forward": (0, 0, -1), "Backward": (0, 0, 1), "Left": (-1, 0, 0),
    "Right": (1, 0, 0), "Up": (0, 1, 0), "Down": (0, -1, 0),
}


@dataclass
class BlockType:
    composite: str
    path: str  # content-relative path of the composition, without the "_ServerComposition.def" suffix
    name_key: str | None = None  # localization key of the block type name (UIData.Name)
    block_definition: str | None = None
    kind: str | None = None  # BlockKindDefinition guid
    icon: str | None = None  # resource handle "{G}guid"
    size: float | None = None  # display size in meters (what {BLOCK_SIZE:...} renders)
    pcu: int | None = None
    components: list[list[str | None]] = field(default_factory=list)  # [key, component type, definition]
    cell_groups: list[list[list[int]]] = field(default_factory=list)  # [[min xyz], [max xyz]] in block cells
    thrust_direction: str | None = None  # Base6 direction the thrust pushes the block (thrusters only)

    @property
    def component_types(self) -> list[str]:
        return [c[1] for c in self.components if c[1]]

    @property
    def category(self) -> list[str]:
        parts = self.path.split("/")
        return parts[1:-2] if parts and parts[0] == "Blocks" else parts[:-1]


@dataclass
class BlockKind:
    guid: str
    name_key: str
    path: str


class Catalog:
    def __init__(self, data: dict[str, Any], content: Path | None, texts: dict[str, str] | None = None):
        self.data = data
        self.content = content
        self.blocks: dict[str, BlockType] = {g: BlockType(**b) for g, b in data["blocks"].items()}
        self.kinds: dict[str, BlockKind] = {g: BlockKind(**k) for g, k in data["kinds"].items()}
        self.block_definitions: dict[str, str] = data.get("block_definitions", {})  # cube block def -> composite
        self._texts = texts

    @property
    def game_version(self) -> str | None:
        return self.data.get("game_version")

    # -- localization --

    @property
    def texts(self) -> dict[str, str]:
        if self._texts is None:
            self._texts = load_texts(self.content) if self.content else {}
        return self._texts

    def text(self, key: str | None) -> str:
        if not key:
            return ""
        return self.texts.get(key, key)

    def render(self, raw: str | None) -> str:
        """Render a LocalizableText.RawText (``{Loc:Key}``, ``{BLOCK_SIZE:guid}`` tokens) like the game does."""
        if not raw:
            return ""

        def sub(m: re.Match) -> str:
            kind, arg = m.group(1), m.group(2)
            if kind == "Loc":
                return self.text(arg)
            if kind == "BLOCK_SIZE":
                comp = self.block_definitions.get(arg)
                size = self.blocks[comp].size if comp in self.blocks else None
                return f"{format_size(size)} m" if size else ""
            return m.group(0)

        return re.sub(r"\{(\w+):([^}]*)\}", sub, raw).replace(" ", " ").strip()

    def block(self, composite: str) -> BlockType | None:
        return self.blocks.get(str(composite))

    def block_name(self, composite: str) -> str:
        b = self.block(composite)
        if not b:
            return f"<unknown block {composite}>"
        name = self.text(b.name_key) if b.name_key else b.path.rsplit("/", 1)[-1]
        return f"{name} {format_size(b.size)} m" if b.size else name

    def kind_name(self, guid: str | None) -> str:
        k = self.kinds.get(str(guid)) if guid else None
        return self.text(k.name_key) if k else ""


def format_size(size: float | None) -> str:
    if size is None:
        return ""
    return f"{size:g}"


def load_texts(content: Path, lang: str = "en-US") -> dict[str, str]:
    texts: dict[str, str] = {}
    folder = content / "MainMenuData" / "Texts" / lang
    for f in sorted(folder.glob("*.loc-texts")):
        try:
            texts.update(json.loads(f.read_text(encoding="utf-8-sig")))
        except (OSError, ValueError):
            continue
    return texts


# ---------------------------------------------------------------------------------------------
# building
# ---------------------------------------------------------------------------------------------

def _fingerprint(content: Path) -> str:
    h = hashlib.sha1()
    h.update(str(content.resolve()).encode())
    h.update(str(CATALOG_FORMAT).encode())
    for name in ("definitionsets.vrb", "contentcache.vrb"):
        st = (content / name).stat()
        h.update(f"{name}:{st.st_size}:{int(st.st_mtime)}".encode())
    return h.hexdigest()[:16]


def load_catalog(install: Path | None = None, rebuild: bool = False, log=None) -> Catalog:
    content = paths.content_dir(install)
    fp = _fingerprint(content)
    cache = paths.cache_dir() / f"catalog-{fp}.json"
    if cache.exists() and not rebuild:
        return Catalog(json.loads(cache.read_text(encoding="utf-8")), content)
    if log:
        log("Building block catalog from game files (one time, ~15 s)...")
    data = build_catalog(content)
    cache.write_text(json.dumps(data), encoding="utf-8")
    return Catalog(data, content)


class _Definitions:
    def __init__(self, content: Path):
        self.content = content
        self.files: dict[str, tuple[str, str, dict]] = {}  # guid -> (relpath, $Type, $Value)
        for f in content.rglob("*.def"):
            try:
                d = json.loads(f.read_text(encoding="utf-8-sig"))
            except (OSError, ValueError):
                continue
            v = d.get("$Value") if isinstance(d, dict) else None
            if isinstance(v, dict) and isinstance(v.get("Guid"), str):
                rel = f.relative_to(content).as_posix()
                self.files[v["Guid"]] = (rel, d.get("$Type", ""), v)
        doc = load_vrb(content / "definitionsets.vrb")
        j = to_json(doc.model, doc.root_schema, doc.root)
        self.base: dict[str, str] = {}
        for _set, dl in j["DefinitionSets"]:
            for guid, info in dl["_definitions"]:
                b = info.get("BaseGuid")
                if b and b != NULL_GUID:
                    self.base[guid] = b
        self._resolved: dict[str, dict] = {}

    def type_of(self, guid: str) -> str:
        return self.files.get(guid, ("", "", {}))[1]

    def resolved(self, guid: str | None) -> dict:
        if not guid or guid not in self.files:
            return {}
        if guid in self._resolved:
            return self._resolved[guid]
        self._resolved[guid] = {}  # cycle guard
        base = self.resolved(self.base.get(guid))
        out = _merge(base, self.files[guid][2])
        self._resolved[guid] = out
        return out


def _normalize(v: Any) -> Any:
    """Non delta-encoded dictionaries are lists of {$Key,$Value}; keyed lists are lists of {Key,Value}."""
    if isinstance(v, list) and v and all(isinstance(e, dict) for e in v):
        if all(set(e) == {"$Key", "$Value"} for e in v):
            return {e["$Key"]: e["$Value"] for e in v}
        if all(set(e) == {"Key", "Value"} for e in v):
            return {"$keyed": [[e["Key"], e["Value"]] for e in v]}
    return v


def _merge(base: Any, own: Any) -> Any:
    own = _normalize(own)
    if isinstance(own, dict) and own.get("$DeltaEncoded"):
        return _apply_delta(base, own)
    if isinstance(own, dict) and isinstance(base, dict):
        out = dict(base)
        for k, v in own.items():
            out[k] = _merge(base.get(k), v)
        return out
    return own


def _apply_delta(base: Any, delta: dict) -> Any:
    if "Keys" in delta:  # keyed list
        prev = dict(base["$keyed"]) if isinstance(base, dict) and "$keyed" in base else {}
        for k in delta.get("Removed") or []:
            prev.pop(k, None)
        keys = delta["Keys"]
        changed = {c["Index"]: c for c in delta.get("Changed") or []}
        items = []
        for i, k in enumerate(keys):
            c = changed.get(i)
            if c is None:
                items.append([k, prev.get(k)])
            elif c.get("Kind") == "Update":
                items.append([k, _merge(prev.get(k), c.get("Value"))])
            else:
                items.append([k, c.get("Value")])
        return {"$keyed": items}
    if "ModifiedKeys" in delta or "RemovedKeys" in delta:  # dictionary
        out = dict(base) if isinstance(base, dict) else {}
        for k in delta.get("RemovedKeys") or []:
            out.pop(k, None)
        for kv in delta.get("ModifiedKeys") or []:
            out[kv["$Key"]] = _merge(out.get(kv["$Key"]), kv["$Value"])
        return out
    if "Items" in delta:
        return delta["Items"]
    return {k: v for k, v in delta.items() if k != "$DeltaEncoded"}


def _occupancy(content: Path) -> dict[str, dict]:
    doc = load_vrb(content / "contentcache.vrb")
    j = to_json(doc.model, doc.root_schema, doc.root)
    for type_ref, info in j["BlobData"]:
        if type_ref.get("$typeref", "").endswith("GeneratedBlockData"):
            return {handle: data["Occupancy"] for handle, data in info["Data"]["$value"]}
    return {}


def _game_version(content: Path) -> str | None:
    try:
        raw = read_archive((content / "contentcache.vrb").read_bytes(), verify=False)
        for b in raw.bundles:
            if b.name == "Game2":
                return ".".join(str(x) for x in b.version)
    except Exception:
        return None
    return None


def build_catalog(content: Path) -> dict[str, Any]:
    defs = _Definitions(content)
    occupancy = _occupancy(content)
    blocks: dict[str, dict] = {}
    block_definitions: dict[str, str] = {}
    kinds: dict[str, dict] = {}

    for guid, (rel, typ, _v) in defs.files.items():
        if typ.endswith("BlockKindDefinitionObjectBuilder"):
            v = defs.resolved(guid)
            kinds[guid] = asdict(BlockKind(guid, v.get("Name") or "", rel.rsplit("/", 1)[0]))

    for guid, (rel, typ, _v) in defs.files.items():
        if not typ.endswith("EntityCompositeDefinitionObjectBuilder") or not rel.endswith("_ServerComposition.def"):
            continue
        comp = defs.resolved(guid)
        tags = comp.get("TagSlots") if isinstance(comp.get("TagSlots"), dict) else {}
        components = []
        for key, val in (comp.get("Components") or {}).get("$keyed", []):
            val = val or {}
            components.append([key, val.get("Type"), val.get("Definition")])
        if not components:
            continue
        by_key = {c[0]: c for c in components}
        block_key = tags.get("GridBlockComponent")
        block_def_guid = by_key.get(block_key, [None, None, None])[2] if block_key else None
        if not block_def_guid:
            # Fall back to the component whose definition is a cube block definition.
            for c in components:
                if c[2] and "BlockDefinition" in defs.type_of(c[2]) and "Breakable" not in defs.type_of(c[2]):
                    block_def_guid = c[2]
                    break
        if not block_def_guid:
            continue  # not a cube block (characters, grids, items, ...)
        bdef = defs.resolved(block_def_guid)
        ui = bdef.get("UIData") or {}
        model_handle = None
        thrust = None
        for _k, ctype, cdef in components:
            if not ctype or not cdef:
                continue
            if ctype.endswith(".BlockModelComponent"):
                model_handle = defs.resolved(cdef).get("Model")
            elif ctype.endswith(".ThrusterComponent"):
                thrust = defs.resolved(cdef).get("ThrustDirection", "Forward")
                if isinstance(thrust, int):
                    thrust = BASE6[thrust]
        occ = occupancy.get(model_handle) if model_handle else None
        cell_groups = []
        size = bdef.get("DisplaySizeOverride")
        if occ:
            for box in occ.get("CellGroups") or []:
                cell_groups.append([[box["Min"][a] for a in "XYZ"], [box["Max"][a] for a in "XYZ"]])
            b = occ.get("Bounds")
            if size is None and b and b["Max"]["X"] >= b["Min"]["X"]:
                size = max(b["Max"][a] - b["Min"][a] + 1 for a in "XYZ") * 0.25
        path = rel[: -len("_ServerComposition.def")]
        blocks[guid] = asdict(BlockType(
            composite=guid, path=path, name_key=ui.get("Name"), block_definition=block_def_guid,
            kind=bdef.get("BlockKind"), icon=ui.get("Icon"), size=size, pcu=bdef.get("PCU"),
            components=components, cell_groups=cell_groups, thrust_direction=thrust,
        ))
        block_definitions.setdefault(block_def_guid, guid)

    return {
        "format": CATALOG_FORMAT,
        "game_version": _game_version(content),
        "blocks": blocks,
        "block_definitions": block_definitions,
        "kinds": kinds,
    }


# ---------------------------------------------------------------------------------------------
# geometry helpers (mirror CubeGridCoords / IntegerOrientation / BoundingBoxI)
# ---------------------------------------------------------------------------------------------

CELL_SIZE = 0.25


def quat_rotate(q: tuple[float, float, float, float], v: Iterable[float]) -> tuple[float, float, float]:
    x, y, z, w = q
    vx, vy, vz = v
    # t = 2 * cross(q.xyz, v); v' = v + w * t + cross(q.xyz, t)
    tx = 2 * (y * vz - z * vy)
    ty = 2 * (z * vx - x * vz)
    tz = 2 * (x * vy - y * vx)
    return (vx + w * tx + (y * tz - z * ty), vy + w * ty + (z * tx - x * tz), vz + w * tz + (x * ty - y * tx))


def snap_direction(v: Iterable[float]) -> str:
    v = tuple(v)
    best, score = "Forward", -2.0
    for name, d in BASE6_VECTORS.items():
        s = sum(a * b for a, b in zip(v, d))
        if s > score:
            best, score = name, s
    return best


def _round_half_even(x: float) -> int:
    return int(round(x))  # .NET Vector3I.Round uses MathF.Round (banker's rounding), same as Python round()


def local_to_grid(position: Iterable[float]) -> tuple[int, int, int]:
    return tuple(_round_half_even(p / CELL_SIZE) for p in position)  # type: ignore[return-value]


def transformed_cell_groups(block: BlockType, position, orientation) -> list[tuple[tuple[int, ...], tuple[int, ...]]]:
    origin = local_to_grid(position)
    out = []
    for mn, mx in block.cell_groups:
        a = [_round_half_even(c) for c in quat_rotate(orientation, mn)]
        b = [_round_half_even(c) for c in quat_rotate(orientation, mx)]
        lo = tuple(min(a[i], b[i]) + origin[i] for i in range(3))
        hi = tuple(max(a[i], b[i]) + origin[i] for i in range(3))
        out.append((lo, hi))
    return out


def first_occupied_cell(block: BlockType | None, position, orientation) -> tuple[int, int, int]:
    """``CubeBlockComponent.GetFirstOccupiedCell``: min corner of the first transformed cell group."""
    if block and block.cell_groups:
        return transformed_cell_groups(block, position, orientation)[0][0]  # type: ignore[return-value]
    return local_to_grid(position)
