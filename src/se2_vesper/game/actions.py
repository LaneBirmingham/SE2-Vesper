"""Toolbar actions available per block, from ``data/game_metadata.json``.

``game_metadata.json`` is produced by ``tools/GameMetadataExtractor`` (reads the game assemblies, no execution) and
mirrors the game's own rules (``ToolbarActionInfo``):

* ``toggle`` - public bool property with a public setter and ``[SyncFromClients]`` -> DetailModelToggleToolbarAction
* ``set``    - any such property, with a fixed value                               -> DetailModelSetToolbarAction
* ``button`` - public method with ``[Button]`` or ``[Label]``                         -> DetailModelButtonToolbarAction

A detail model applies to a block when every ``[Component]`` it requires is present on the block (matching the
component class or one of its base classes / interfaces).
"""

from __future__ import annotations

import json
from dataclasses import dataclass
from functools import lru_cache
from importlib import resources
from pathlib import Path
from typing import Any, Iterable

DETAIL_NS = "Keen.Game2.Simulation.StreamedUI.Terminal.ControlPanel.BlockDetails."


@dataclass(frozen=True)
class Action:
    kind: str  # "toggle" | "set" | "button"
    member: str  # property / method name
    detail_model: str  # full type name stored in the tile (DetailModelType)
    label: str  # localization key or member name
    value_type: str | None = None  # for "set"
    enum: tuple[tuple[str, int], ...] | None = None
    range: tuple[Any, Any] | None = None

    @property
    def model_short(self) -> str:
        return self.detail_model.rsplit(".", 1)[-1].removesuffix("BlockDetailModel").removesuffix("DetailModel")

    @property
    def key(self) -> str:
        """Human/agent friendly identifier, e.g. ``Powerable.Enabled`` (unique per block)."""
        return f"{self.model_short}.{self.member}"


@dataclass
class DetailModel:
    server: str
    model: str | None
    requires: tuple[str, ...]
    actions: tuple[Action, ...]


class GameMetadata:
    def __init__(self, data: dict[str, Any]):
        self.data = data
        self.version = data.get("assemblyVersion")
        self.components: dict[str, dict] = data.get("components", {})
        models = []
        for m in data.get("detailModels", []):
            acts = []
            for a in m["actions"]:
                kinds = ["toggle", "set"] if a["kind"] == "toggle+set" else [a["kind"]]
                enum = tuple((k, v) for k, v in a["enum"].items()) if a.get("enum") else None
                rng = tuple(a["range"]) if a.get("range") else None
                for k in kinds:
                    acts.append(Action(k, a["member"], a["detailModelType"], a.get("label") or a["member"],
                                       a.get("valueType"), enum, rng))
            models.append(DetailModel(m["server"], m.get("model"), tuple(m["requires"]), tuple(acts)))
        self.detail_models = models
        self.tool_actions = data.get("toolActions", [])

    def satisfies(self, component_types: Iterable[str], requirement: str) -> bool:
        for t in component_types:
            if t == requirement:
                return True
            info = self.components.get(t)
            if info and (requirement in info.get("bases", ()) or requirement in info.get("interfaces", ())):
                return True
        return False

    def models_for(self, component_types: Iterable[str]) -> list[DetailModel]:
        comps = list(component_types)
        return [m for m in self.detail_models if m.requires and all(self.satisfies(comps, r) for r in m.requires)]

    def actions_for_model(self, detail_model: str | None) -> list[Action]:
        return [a for m in self.detail_models for a in m.actions if a.detail_model == detail_model]

    def actions_for(self, component_types: Iterable[str]) -> list[Action]:
        seen: dict[tuple, Action] = {}
        for m in self.models_for(component_types):
            for a in m.actions:
                seen.setdefault((a.kind, a.detail_model, a.member), a)
        return list(seen.values())


def _metadata_path() -> Path:
    return Path(str(resources.files("se2_vesper") / "data" / "game_metadata.json"))


@lru_cache(maxsize=1)
def load_metadata(path: str | None = None) -> GameMetadata:
    p = Path(path) if path else _metadata_path()
    return GameMetadata(json.loads(p.read_text(encoding="utf-8")))


def match_action(actions: list[Action], spec: str, kind: str | None = None) -> list[Action]:
    """Find actions by ``Member``, ``Model.Member`` or label (case-insensitive), optionally restricted by kind."""
    s = spec.strip().lower()
    out = []
    for a in actions:
        if kind and a.kind != kind:
            continue
        if s in (a.member.lower(), a.key.lower(), a.label.lower(), f"{a.detail_model.lower()}.{a.member.lower()}"):
            out.append(a)
    return out
