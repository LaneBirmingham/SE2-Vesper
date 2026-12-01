"""Ships in Space Engineers 2 world saves.

A world is a folder (the game calls it a container) in ``%APPDATA%/SpaceEngineers2/AppData/SaveGames/<folder>/``:

* ``savegame.vrb``     EntityBundle of the live world: grids, characters, voxels, encounters. Same format as a
                       blueprint, so the blueprint model edits the ships in it directly.
* ``sessioncomponents.vrb``, ``snapshots.vrb``, ``assetjournal.vrb``, ``modlist.vrb``: untouched by edits.
* ``Blobs/``           streamed-out data, including areas that were far from the player when the game saved. Grids
                       there are not in savegame.vrb and are not edited (``vesper`` says so when asked for one).
* ``.container-info``  metadata: DisplayName, SaveGameCreationTimeInTicks (UTC ticks), SaveKind.
* ``.autosaves/<n>/``  rotating autosave slots (5), each a full save; ``.backups/<id>/`` older copies.

Which version the game loads (MainMenuComponent, LoadMenuScreenViewModel): Continue loads GameOptions.LatestGame
with GameOptions.LatestBackup (the autosave or backup last saved or loaded; null means the main save). The load menu
preselects the same version for that world and the newest one (by save time) for any other world. Edits go to that
version so the next load shows them.

A ship is a main grid plus the grids mechanically attached to it (rotor, hinge and piston heads). Grids docked with
connectors or locked with landing gear are separate ships.
"""

from __future__ import annotations

import json
import os
import re
import shutil
from dataclasses import dataclass
from datetime import datetime, timedelta, timezone
from pathlib import Path
from typing import Any

from . import paths
from .blueprint import Blueprint, BlueprintError, _components
from .game.catalog import Catalog
from .game.running import check_world_not_loaded, describe_game
from .vrb import Document, Name, Obj, decode, is_archive, load

SAVE_FILE = "savegame.vrb"
INFO_FILE = ".container-info"
AUTOSAVES = ".autosaves"
BACKUPS = ".backups"
BACKUP_KEEP = 20  # vesper backups kept per world
# mechanical blocks whose ConnectedEntity joins two separate ships rather than parts of one
DOCKING_LINKS = {"ConnectorObjectBuilder", "MagneticBlockObjectBuilder"}
_TICKS_EPOCH = datetime(1, 1, 1, tzinfo=timezone.utc)


def _read_info(folder: Path) -> dict | None:
    try:
        return json.loads((folder / INFO_FILE).read_text(encoding="utf-8-sig"))
    except (OSError, ValueError):
        return None


def _meta(info: dict | None) -> dict:
    try:
        return info["$Value"]["Meta"] or {}  # type: ignore[index]
    except (TypeError, KeyError):
        return {}


def _norm(rel: str) -> str:
    return rel.replace("\\", "/").strip("/").lower()


def game_options() -> dict:
    try:
        return json.loads((paths.data_dir() / "AppData" / "EngineOptions" / "GameOptions")
                          .read_text(encoding="utf-8-sig"))["$Value"]
    except (OSError, ValueError, KeyError, TypeError):
        return {}


# ---------------------------------------------------------------------------------------------
# worlds and save versions
# ---------------------------------------------------------------------------------------------

@dataclass
class SaveVersion:
    kind: str  # "main" | "autosave" | "backup"
    folder: Path  # holds savegame.vrb
    rel: str | None  # path below the world folder as the game names it (".autosaves\\50"); None for the main save
    ticks: int | None  # SaveGameCreationTimeInTicks (UTC)

    @property
    def saved_at(self) -> datetime | None:
        if not self.ticks:
            return None
        return (_TICKS_EPOCH + timedelta(microseconds=self.ticks // 10)).astimezone()

    @property
    def label(self) -> str:
        when = self.saved_at.strftime("%Y-%m-%d %H:%M") if self.saved_at else "unknown time"
        what = {"main": "main save", "autosave": f"autosave {Path(self.rel or '').name}",
                "backup": f"game backup {Path(self.rel or '').name}"}[self.kind]
        return f"{what} from {when}"

    @property
    def file(self) -> Path:
        return self.folder / SAVE_FILE


class World:
    def __init__(self, folder: Path):
        self.folder = folder
        self.info = _read_info(folder)

    @property
    def name(self) -> str:
        return self.folder.name

    @property
    def display_name(self) -> str:
        return _meta(self.info).get("DisplayName") or self.folder.name

    @property
    def names(self) -> set[str]:
        """Names the game uses for this world in its log: folder (container id) and display name."""
        return {self.name, self.display_name}

    def versions(self) -> list[SaveVersion]:
        out = []
        if (self.folder / SAVE_FILE).exists():
            out.append(SaveVersion("main", self.folder, None, _meta(self.info).get("SaveGameCreationTimeInTicks")))
        for kind, sub in (("autosave", AUTOSAVES), ("backup", BACKUPS)):
            root = self.folder / sub
            if not root.is_dir():
                continue
            for d in sorted(root.iterdir()):
                if (d / SAVE_FILE).exists():
                    ticks = _meta(_read_info(d)).get("SaveGameCreationTimeInTicks")
                    out.append(SaveVersion(kind, d, f"{sub}\\{d.name}", ticks))
        return out

    def version_to_load(self) -> tuple[SaveVersion, str]:
        """The version Continue / the load menu will pick, and why."""
        versions = self.versions()
        if not versions:
            raise BlueprintError(f"world {self.name!r} has no {SAVE_FILE}")
        opts = game_options()
        latest = ((opts.get("LatestGame") or {}).get("Name") or "")
        if latest.lower() == self.name.lower():
            backup = opts.get("LatestBackup") or {}
            bid = backup.get("Id") if isinstance(backup, dict) else None
            if bid:
                hit = next((v for v in versions if v.rel and _norm(v.rel) == _norm(bid)), None)
                if hit is not None:
                    return hit, "Continue loads it: the game last saved or loaded this version"
            main = next((v for v in versions if v.kind == "main"), None)
            if main is not None:
                return main, "Continue loads it: the game last saved the main save"
        newest = max(versions, key=lambda v: (v.ticks or 0, v.kind == "main"))
        return newest, "it is the newest version, which the load menu preselects"

    @classmethod
    def resolve(cls, ref: str | Path) -> "World":
        p = Path(ref)
        if p.is_dir() and (p / SAVE_FILE).exists():
            return cls(p)
        root = paths.saves_dir()
        cand = root / str(ref)
        if (cand / SAVE_FILE).exists():
            return cls(cand)
        worlds = [cls(d) for d in sorted(root.iterdir())] if root.is_dir() else []
        worlds = [w for w in worlds if (w.folder / SAVE_FILE).exists()]
        low = str(ref).lower()
        hits = ([w for w in worlds if low in (w.name.lower(), w.display_name.lower())]
                or [w for w in worlds if low in w.name.lower() or low in w.display_name.lower()])
        if len(hits) == 1:
            return hits[0]
        if len(hits) > 1:
            raise BlueprintError(f"world {str(ref)!r} is ambiguous: {[w.name for w in hits]}")
        raise BlueprintError(f"world {str(ref)!r} not found in {root}; worlds: {[w.name for w in worlds]}")

    def load(self, version: SaveVersion | None = None) -> tuple[SaveVersion, str, Document, tuple[int, int]]:
        v, why = (version, "requested") if version else self.version_to_load()
        st = v.file.stat()
        doc = load(v.file)
        if not doc.root_type_name.endswith("EntityBundle"):
            raise BlueprintError(f"{v.file} is not an entity bundle ({doc.root_type_name})")
        return v, why, doc, (st.st_mtime_ns, st.st_size)


def list_worlds(folder: Path | None = None) -> list[dict]:
    root = folder or paths.saves_dir()
    out: list[dict] = []
    if not root.is_dir():
        return out
    for d in sorted(root.iterdir()):
        if not (d / SAVE_FILE).exists():
            continue
        w = World(d)
        entry: dict[str, Any] = {"name": w.display_name, "folder": d.name, "path": str(d)}
        try:
            v, why = w.version_to_load()
            entry["loads"] = v.label
            entry["saved_at"] = v.saved_at.strftime("%Y-%m-%d %H:%M") if v.saved_at else None
        except BlueprintError as e:
            entry["loads"] = str(e)
        out.append(entry)
    return out


# ---------------------------------------------------------------------------------------------
# ships
# ---------------------------------------------------------------------------------------------

@dataclass
class Ship:
    name: str
    grids: list[int]  # root builder indices, main grid first
    entity: int  # entity id of the main grid (the game renumbers on every save)
    blocks: int
    controllers: int
    groups: int
    owner: int | None

    @property
    def ref(self) -> str:
        return f"{self.name}#{self.entity}"

    @property
    def npc(self) -> bool:
        # player identities are large hashes; NPC factions use small reserved ids (1, 2 in the game's own worlds)
        return self.owner is not None and abs(self.owner) < 1 << 16

    def to_dict(self) -> dict:
        return {"name": self.name, "ref": self.ref, "grids": len(self.grids), "blocks": self.blocks,
                "controllers": self.controllers, "groups": self.groups, "owner": self.owner, "npc": self.npc}


def find_ships(bp: Blueprint) -> list[Ship]:
    """Group the bundle's grids into ships (mechanical attachments join grids; docking does not)."""
    grids = bp.all_grids()
    parent = {g.root_index: g.root_index for g in grids}

    def find(x: int) -> int:
        while parent[x] != x:
            parent[x] = parent[parent[x]]
            x = parent[x]
        return x

    for b in bp.all_blocks():
        for name, ob in _components(bp.model, b.builder):
            ce = ob.get("ConnectedEntity") if name not in DOCKING_LINKS else None
            if not isinstance(ce, Name):
                continue
            other = bp.block_for_entity(ce.value)
            og = other.grid if other is not None else bp.grid_by_entity(ce.value)
            if og is not None:
                parent[find(b.grid.root_index)] = find(og.root_index)

    members: dict[int, list] = {}
    for g in grids:
        members.setdefault(find(g.root_index), []).append(g)
    ships = []
    for gs in members.values():
        info = []
        for g in gs:
            blocks = g.blocks
            ctrls = [b for b in blocks if b.component("BlockToolbarServerObjectBuilder") is not None]
            cockpit = any(b.component("CockpitObjectBuilder") is not None for b in ctrls)
            info.append((g, len(blocks), len(ctrls), cockpit))
        info.sort(key=lambda t: (not t[3], -t[1], t[0].root_index))  # cockpit grid first, then the largest
        main = info[0][0]
        own = main.component("OwnershipObjectBuilder") or {}
        owner = (own.get("Owner") or {}).get("_id") if isinstance(own.get("Owner"), dict) else None
        ships.append(Ship(main.name, [t[0].root_index for t in info], main.entity, sum(t[1] for t in info),
                          sum(t[2] for t in info), sum(len(t[0].all_groups()) for t in info), owner))
    ships.sort(key=lambda s: s.grids[0])
    return ships


def offloaded_grids(world_folder: Path, name: str) -> list[str]:
    """Blob files (streamed-out areas) holding a grid with this name."""
    hits = []
    blobs = world_folder / "Blobs"
    if not blobs.is_dir():
        return hits
    needle = name.lower()
    for f in blobs.iterdir():
        try:
            data = f.read_bytes()
        except OSError:
            continue
        if not is_archive(data):
            continue
        try:
            doc = decode(data)
        except Exception:  # noqa: BLE001 - unknown blob kinds
            continue
        if not doc.root_type_name.endswith("EntityBundle"):
            continue
        root = doc.root
        for i in range(root.get("Roots") or 0):
            b = root["Builders"][i]
            if not isinstance(b, Obj):
                continue
            for cname, ob in _components(doc.model, b):
                if cname == "CubeGridObjectBuilder":
                    if ((ob.get("DisplayName") or {}).get("RawText") or "").lower() == needle:
                        hits.append(f.name)
    return hits


class WorldShip(Blueprint):
    """One ship inside a world save, edited in the save the game will load next."""

    KIND = "ship"
    TITLE_NAMES_ROOT = False

    def __init__(self, world: World, version: SaveVersion, why: str, doc: Document, catalog: Catalog | None,
                 ship: Ship, stat: tuple[int, int]):
        super().__init__(version.folder, doc, None, catalog, scope=ship.grids)
        self.world = world
        self.version = version
        self.version_reason = why
        self.ship = ship
        self._stat = stat
        self.skip_game_check = False

    @property
    def name(self) -> str:
        return self.grids[0].name if self.grids else self.ship.name

    def game_status(self) -> str:
        return describe_game()

    def _check_writable(self) -> None:
        if not self.skip_game_check:
            chk = check_world_not_loaded(self.world.names)
            if not chk.ok:
                raise BlueprintError(f"not saved: {chk.message}")
        try:
            v, _why = self.world.version_to_load()
        except BlueprintError:
            v = None
        st = self.version.file.stat()
        if (st.st_mtime_ns, st.st_size) != self._stat or v is None or v.folder != self.version.folder:
            raise BlueprintError("not saved: the game saved this world after vesper read it; run the command again")

    def backup(self) -> Path:
        return backup_save(self.world, self.version.rel, f"before editing {self.name}")

    def save(self, out: str | Path | None = None, backup: bool = True, new_name: str | None = None) -> dict:
        if out is not None:
            raise BlueprintError("--out writes a new blueprint; it does not apply to a ship in a world")
        result: dict[str, Any] = {}
        pruned = [p for g in self.grids for p in g.prune_empty_groups()]
        if pruned:
            result["pruned_empty_groups"] = pruned
        self.refresh_tiles()
        data = self.doc.encode()
        decode(data)  # never write something we cannot read back
        self._check_writable()
        if backup:
            result["backup"] = str(self.backup())
        target = self.version.file
        tmp = target.with_name(SAVE_FILE + ".vesper-tmp")
        tmp.write_bytes(data)
        os.replace(tmp, target)
        st = target.stat()
        self._stat = (st.st_mtime_ns, st.st_size)
        result["path"] = str(target)
        result["version"] = self.version.label
        return result


MANIFEST = "vesper-backup.json"


def _version_file(world: World, rel: str | None) -> Path:
    return (world.folder / Path(rel.replace("\\", "/")) if rel else world.folder) / SAVE_FILE


def backup_save(world: World, rel: str | None, note: str) -> Path:
    """Copy one version's savegame.vrb to VesperBackups/Worlds/<world>-<stamp>/ (keeps the newest BACKUP_KEEP)."""
    src = _version_file(world, rel)
    dest_root = paths.data_dir() / "VesperBackups" / "Worlds"
    stamp = datetime.now().strftime("%Y%m%d-%H%M%S")
    dest = dest_root / f"{world.name}-{stamp}"
    n = 1
    while dest.exists():
        n += 1
        dest = dest_root / f"{world.name}-{stamp}-{n}"
    dest.mkdir(parents=True)
    shutil.copy2(src, dest / SAVE_FILE)
    (dest / MANIFEST).write_text(json.dumps({
        "world": world.name, "world_path": str(world.folder), "version": rel, "file": str(src), "note": note,
        "created": datetime.now().astimezone().isoformat(),
    }, indent=2), encoding="utf-8")
    for d in world_backups(world)[BACKUP_KEEP:]:
        shutil.rmtree(d, ignore_errors=True)
    return dest


def world_backups(world: World) -> list[Path]:
    root = paths.data_dir() / "VesperBackups" / "Worlds"
    if not root.is_dir():
        return []
    pat = re.compile(re.escape(world.name) + r"-\d{8}-\d{6}(-\d+)?")
    return sorted((d for d in root.iterdir() if d.is_dir() and pat.fullmatch(d.name) and (d / MANIFEST).exists()),
                  key=lambda d: d.name, reverse=True)


def restore_world(world: World, backup: Path | None = None, skip_game_check: bool = False) -> dict:
    bks = world_backups(world)
    src = backup or (bks[0] if bks else None)
    if src is None or not (src / SAVE_FILE).exists():
        raise BlueprintError(f"no vesper backup to restore for world {world.name!r}")
    manifest = json.loads((src / MANIFEST).read_text(encoding="utf-8"))
    rel = manifest.get("version")
    target = _version_file(world, rel)
    if not target.exists():
        raise BlueprintError(f"the save version this backup came from no longer exists ({target.parent}; autosave "
                             f"slots rotate); the backed up file is {src / SAVE_FILE}")
    if not skip_game_check:
        chk = check_world_not_loaded(world.names)
        if not chk.ok:
            raise BlueprintError(f"not restored: {chk.message}")
    safety = backup_save(world, rel, f"before restoring {src.name}")
    tmp = target.with_name(SAVE_FILE + ".vesper-tmp")
    shutil.copy2(src / SAVE_FILE, tmp)
    os.replace(tmp, target)
    res = {"restored": str(src), "to": str(target), "previous_saved_as": str(safety)}
    v, why = world.version_to_load()
    if v.file != target:
        res["warning"] = (f"the game will load the {v.label} instead ({why}); load the restored version from the "
                          "load menu's version list")
    return res


# ---------------------------------------------------------------------------------------------
# targets: "<blueprint>" or "<world>/<ship>"
# ---------------------------------------------------------------------------------------------

def world_ships(world: World, catalog: Catalog | None = None, version: SaveVersion | None = None):
    v, why, doc, stat = world.load(version)
    bp = Blueprint(v.folder, doc, None, catalog)
    return v, why, doc, stat, find_ships(bp)


def match_ship(ships: list[Ship], query: str) -> Ship:
    q = query.strip()
    name, ent = (q.rsplit("#", 1) + [""])[:2] if "#" in q else (q, "")
    if ent.isdigit():
        hit = [s for s in ships if s.entity == int(ent)]
        if hit:
            return hit[0]
        raise BlueprintError(f"no ship {q!r} (ship ids change whenever the game saves; see `vesper ships`)")
    low = name.lower()
    hits = [s for s in ships if s.name.lower() == low] or [s for s in ships if low in s.name.lower()]
    if len(hits) > 1:
        hits = [s for s in hits if s.controllers] or hits  # fragments and debris share the name
    if len(hits) > 1:
        hits = [s for s in hits if not s.npc] or hits
    if len(hits) == 1:
        return hits[0]
    if hits:
        raise BlueprintError(f"ship {query!r} is ambiguous: " + ", ".join(
            f"{s.ref} ({s.blocks} blocks, {s.controllers} controllers)" for s in hits[:10]))
    raise BlueprintError(f"no ship named {query!r} in the loaded part of the world")


def open_ship(world: World, query: str, catalog: Catalog | None = None) -> WorldShip:
    v, why, doc, stat, ships = world_ships(world, catalog)
    try:
        ship = match_ship(ships, query)
    except BlueprintError as e:
        if "no ship named" in str(e):
            off = offloaded_grids(v.folder, query)
            if off:
                raise BlueprintError(
                    f"{query!r} is in a part of the world that was streamed out when the game saved (it was far "
                    "from you). Load the world, go near the ship, save, exit to the main menu and retry") from None
            mine = [s.name for s in ships if s.controllers and not s.npc]
            raise BlueprintError(f"{e}; your ships with controllers: {sorted(set(mine))}") from None
        raise
    return WorldShip(world, v, why, doc, catalog, ship, stat)


def split_target(ref: str) -> tuple[World, str] | None:
    """``"<world>/<ship>"`` (or ``world:<world>/<ship>``) -> (World, ship query); None if no world matches."""
    explicit = ref.startswith("world:")
    body = ref[len("world:"):] if explicit else ref
    seps = [m.start() for m in re.finditer(r"[/\\]", body)]
    for i in reversed(seps):  # longest world part first (paths contain separators)
        wpart, ship = body[:i], body[i + 1:]
        if not ship.strip():
            continue
        try:
            return World.resolve(wpart), ship
        except BlueprintError:
            continue
    if explicit:
        raise BlueprintError(f"{ref!r}: expected world:<world>/<ship>")
    return None


def open_target(ref: str, catalog: Catalog | None = None) -> Blueprint:
    """A blueprint (name, folder, path) or a ship in a world (``<world>/<ship>``)."""
    if not ref.startswith("world:"):
        try:
            Blueprint.resolve_folder(ref)
        except BlueprintError as bp_err:
            target = split_target(ref)
            if target is None:
                raise bp_err from None
            return open_ship(*target, catalog=catalog)
        return Blueprint.open(ref, catalog=catalog)
    target = split_target(ref)
    assert target is not None
    return open_ship(*target, catalog=catalog)


__all__ = ["Ship", "SaveVersion", "World", "WorldShip", "find_ships", "list_worlds", "match_ship", "open_ship",
           "open_target", "restore_world", "split_target", "world_backups", "world_ships"]
