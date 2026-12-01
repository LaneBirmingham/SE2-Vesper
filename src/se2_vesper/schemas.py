"""Schema library: type layouts harvested from real game archives.

A VR3B archive only contains schemas for the types it actually serialized. When an edit introduces a type that
the blueprint never used (say, its first group toolbar tile), the schema is imported from this library, which
holds layouts written by the game itself:

1. ``data/schema_library.typetable`` shipped with the package (harvested from game version ``LIBRARY_VERSION``)
2. archives found locally (saves and blueprints), newest game version first
"""

from __future__ import annotations

import json
from functools import lru_cache
from importlib import resources
from pathlib import Path
from typing import Iterable

from . import paths
from .vrb.archive import read_archive
from .vrb.typemodel import TypeModel

RELEVANT = ("Toolbar", "GridGroup", "CubeGridGroups", "DetailModel", "ToolAction", "BlockTool", "Localization")


def _data(name: str) -> Path:
    return Path(str(resources.files("se2_vesper") / "data" / name))


def _version_key(v: str | None) -> tuple[int, ...]:
    try:
        return tuple(int(x) for x in (v or "0").split("."))
    except ValueError:
        return (0,)


class SchemaLibrary:
    def __init__(self, models: list[tuple[str, TypeModel]]):
        self.models = models  # (source description, model), most preferred first

    def find(self, display_name: str) -> tuple[TypeModel, int] | None:
        for _src, m in self.models:
            idx = m.find_schema(display_name)
            if idx is not None:
                return m, idx
        return None

    def ensure(self, target: TypeModel, display_name: str) -> int:
        """Schema index of ``display_name`` in ``target``, importing it (and dependencies) when missing."""
        idx = target.find_schema(display_name)
        if idx is not None:
            return idx
        hit = self.find(display_name)
        if hit is None:
            raise KeyError(f"no schema for {display_name} in the blueprint or the schema library; "
                           f"save a world in-game that uses it, or regenerate the library")
        src, sidx = hit
        return target.import_schema(src, sidx)


def _harvest_local(limit: int = 12) -> list[tuple[str, TypeModel]]:
    found = []
    for root in (paths.saves_dir(), paths.blueprints_dir()):
        if not root.exists():
            continue
        for f in list(root.rglob("savegame.vrb")) + list(root.rglob("grid.json.vrb")):
            try:
                raw = read_archive(f.read_bytes(), verify=False)
            except Exception:
                continue
            ver = next((".".join(map(str, b.version)) for b in raw.bundles if b.name == "Game2"), None)
            found.append((_version_key(ver), str(f), raw.type_table))
    found.sort(key=lambda x: x[0], reverse=True)
    out = []
    for _v, src, table in found[:limit]:
        try:
            out.append((src, TypeModel.parse(table)))
        except Exception:
            continue
    return out


@lru_cache(maxsize=1)
def default_library(include_local: bool = True) -> SchemaLibrary:
    models: list[tuple[str, TypeModel]] = []
    shipped = _data("schema_library.typetable")
    if shipped.exists():
        models.append(("shipped", TypeModel.parse(shipped.read_bytes())))
    if include_local:
        models.extend(_harvest_local())
    return SchemaLibrary(models)


def build_library(sources: Iterable[Path], out_dir: Path, relevant: tuple[str, ...] = RELEVANT) -> dict:
    """Merge relevant schemas from ``sources`` (newest game version first) into one type table."""
    items = []
    for f in sources:
        raw = read_archive(Path(f).read_bytes(), verify=False)
        ver = next((".".join(map(str, b.version)) for b in raw.bundles if b.name == "Game2"), None)
        items.append((_version_key(ver), ver, f, TypeModel.parse(raw.type_table)))
    items.sort(key=lambda x: x[0], reverse=True)
    lib = TypeModel()
    for _k, _ver, _f, model in items:
        for s in model.schemas:
            name = model.display_name(s.name)
            if any(r in name for r in relevant) or ".Blueprints" in str(_f) or "grid.json" in str(_f):
                lib.import_schema(model, s.index)
    out_dir.mkdir(parents=True, exist_ok=True)
    (out_dir / "schema_library.typetable").write_bytes(lib.serialize())
    meta = {"game_versions": sorted({v for _k, v, _f, _m in items if v}), "schemas": len(lib.schemas)}
    (out_dir / "schema_library.json").write_text(json.dumps(meta, indent=1), encoding="utf-8")
    return meta
