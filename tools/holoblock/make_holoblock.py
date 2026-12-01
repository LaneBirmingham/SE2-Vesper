"""Builds the Vesper Holo Table content project (SE2Vesper/content/VesperHolo) from the installed game.

The block is a clone of the vanilla Table 2.5 m (Table250) under new GUIDs: model, breakable, placement, effects and
recipe stay shared with vanilla, only the block's own definitions are copied. The plugin finds it by its cube block
GUID (GameDrone.HoloBlockDefinition) and treats it as a table and a holo emitter in one.

    uv run python tools/holoblock/make_holoblock.py [--game <SE2 install>] [--out SE2Vesper/content]

Writes VesperHolo/VesperHolo.vrgproj, Content/Blocks/VesperHoloTable/*.def, and the two binary indexes the game
needs to load a content project: Content/definitionsets.vrb (which definitions exist, with their template bases)
and Content/contentcache.vrb (definition GUID -> file). Both are encoded with the vanilla files' type tables and
checked by decoding them again. Read-only on the game. See tools/holoblock/README.md.
"""

from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path

from se2_vesper import paths
from se2_vesper.vrb import decode, load
from se2_vesper.vrb.jsonview import from_json, to_json

PROJECT = "VesperHolo"
REL = "Blocks\\VesperHoloTable\\"

G = {
    "project": "cdfd5481-c4ac-40af-ba46-fe6249d459b7",
    "binding": "1c516ca5-6e29-4f09-8c9b-21571e3ede55",
    "server": "51fbe388-19c9-4efc-bff2-ced00f1f0e94",
    "client": "e76692a4-f182-4dce-a57c-e60d5e1bed32",
    "servercomp": "89fc6d82-1189-4137-a266-5056f9e8485c",
    "clientcomp": "927edb6c-8181-4bf6-bef5-3c9403d88794",
    "cubeblock": "c20781dd-db8f-4a62-b51c-26f8b4dfe85e",  # GameDrone.HoloBlockDefinition
    "blockkind": "cfc6407d-fd63-4bb0-ac43-0808d3de2bac",
}
# vanilla Table250 guid -> clone guid
REMAP = {
    "139a9186-48a6-4e36-947b-ad6527ae1e65": G["binding"],
    "0a5464dd-6b26-44ef-a59f-e141c73869b0": G["server"],
    "14d567da-f57c-4ad0-925a-23a89c22109f": G["client"],
    "25ddd4d8-737b-412c-ab63-3b8870059a5b": G["servercomp"],
    "5cc41587-f9dd-4a08-b32c-469ea40325d3": G["clientcomp"],
    "2e6fa024-1ae5-4d97-be3d-77054bdb658d": G["cubeblock"],
}
FILES = {  # vanilla file -> clone file
    "Table250.def": "VesperHoloTable.def",
    "Table250_Server.def": "VesperHoloTable_Server.def",
    "Table250_Client.def": "VesperHoloTable_Client.def",
    "Table250_ServerComposition.def": "VesperHoloTable_ServerComposition.def",
    "Table250_ClientComposition.def": "VesperHoloTable_ClientComposition.def",
    "Table250_StructuralCubeBlockDefinition.def": "VesperHoloTable_CubeBlockDefinition.def",
}
VANILLA_PROJECT = "56dacb76-e25e-468a-9432-21964a9a0569"
VANILLA_BLOCKKIND = "0526d425-dafa-47be-80bd-d52499eef9ec"  # a vanilla BlockKind entry, the template for ours
TABLE_GROUP = {"Key": "59af1d86-77de-4d8b-bbd3-1d8ed1876b4a", "Value": "697037e5-dc57-4d54-a85a-f469ffe8c36f"}


def write_json(path: Path, doc: dict) -> None:
    path.write_text(json.dumps(doc, indent=2), encoding="utf-8")


def block_defs(vanilla: Path, blocks: Path) -> None:
    table = vanilla / "Blocks" / "Table" / "250"
    for src, dst in FILES.items():
        text = (table / src).read_text(encoding="utf-8")
        for old, new in REMAP.items():
            text = text.replace(old, new)
        doc = json.loads(text)
        if dst.endswith("CubeBlockDefinition.def"):
            v = doc["$Value"]
            v["UIData"]["Name"] = "Vesper Holo Table"  # a LocKey; a missing key evaluates to the key itself
            v["BlockKind"] = G["blockkind"]
        write_json(blocks / dst, doc)
    write_json(blocks / "VesperHoloTable_BlockKindDefinition.def", {
        "$Bundles": {"Game2": "2.0.1.1811", "System.Runtime": "1.0.0.0", "VRage": "2.0.1.1811"},
        "$Type": "Game2:Keen.Game2.Simulation.StreamedUI.Categories.BlockKindDefinitionObjectBuilder",
        "$Value": {
            "Guid": G["blockkind"],
            "Name": "Vesper Holo Table",
            "Description": "Vesper Holo Table",
            "OrderingPriority": 1,
            # the vanilla Table block group (Decor > Interior), which the initial survival unlocks already cover
            "BlockGroups": [TABLE_GROUP],
        },
    })


def project_file(root: Path) -> None:
    """A Mod project depending on Vanilla (and through it Engine)."""
    write_json(root / f"{PROJECT}.vrgproj", {
        "$Bundles": {"System.Runtime": "1.0.0.0", "VRage": "0.12.9.606"},
        "$Type": "VRage:Keen.VRage.Core.Project.VRageProjectData",
        "$Value": {
            "Name": PROJECT,
            "Version": None,
            "Type": "Mod",
            "ProjectID": {"Guid": G["project"], "ModId": None, "ServiceId": ""},
            "ModSetup": None,
            "ProjectDependencies": [{"Guid": VANILLA_PROJECT, "ModId": None, "ServiceId": ""}],
            "ProjectDirectories": [],
            "UsedBuildStream": "",
            "DefinitionSetNames": ["World"],
            "GameExecutable": "",
            "GameExecutableSearchPaths": [],
            "ReferencedAssemblies": [],
            "ReferencedAssembliesSearchPaths": [],
            "EditorExtensionAssemblies": [],
            "EditorExtensionAssembliesSearchPaths": [],
            "SkipContentMounting": False,
            "EnableIgnoreProcessingErrorFlags": False,
        },
    })


def encode_like(original: Path, value: dict, out: Path) -> None:
    """Encodes `value` with the type table and bundles of a vanilla archive, checks it decodes, writes it."""
    doc = load(original)
    doc.root = from_json(doc.model, doc.root_schema, value)
    data = doc.encode()
    decode(data)
    out.write_bytes(data)


def definition_sets(vanilla: Path, out: Path) -> int:
    """Our clones use the same template bases as vanilla Table250. The bases are repeated as stubs (same type, flags,
    kind and base as in vanilla) listing our partials, which DefinitionList.Merge appends to vanilla's."""
    doc = load(vanilla / "definitionsets.vrb")
    sets = to_json(doc.model, doc.root_schema, doc.root)
    world = dict((k, v) for k, v in sets["DefinitionSets"][0][1]["_definitions"])
    entries: dict[str, dict] = {}
    for old, new in REMAP.items():
        v = world[old]
        entries[new] = {**v, "Guid": new, "PartialDefinitions": [], "PriorityOverrides": []}
        base = v["BaseGuid"]
        stub = entries.setdefault(base, {**world[base], "PartialDefinitions": [], "PriorityOverrides": []})
        stub["PartialDefinitions"].append(new)
    entries[G["blockkind"]] = {**world[VANILLA_BLOCKKIND], "Guid": G["blockkind"]}
    value = {"DefinitionSets": [["World", {"_definitions": [[k, v] for k, v in entries.items()]}]]}
    encode_like(vanilla / "definitionsets.vrb", value, out)
    return len(entries)


def content_cache(vanilla: Path, blocks: Path, out: Path) -> list[dict]:
    doc = load(vanilla / "contentcache.vrb")
    cache = to_json(doc.model, doc.root_schema, doc.root)
    mapping = [{"ResourceHandle": "{G}" + json.loads((blocks / f).read_text(encoding="utf-8"))["$Value"]["Guid"],
                "FileHandle": REL + f}
               for f in sorted(p.name for p in blocks.glob("*.def"))]
    encode_like(vanilla / "contentcache.vrb", {**cache, "BlobData": [], "Mapping": mapping}, out)
    return mapping


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--game", type=Path, help="SE2 install folder (default: found through Steam)")
    ap.add_argument("--out", type=Path, default=Path(__file__).resolve().parents[2] / "SE2Vesper" / "content")
    args = ap.parse_args(argv)
    vanilla = paths.content_dir(args.game)
    root = args.out / PROJECT
    content = root / "Content"
    blocks = content / "Blocks" / "VesperHoloTable"
    blocks.mkdir(parents=True, exist_ok=True)
    block_defs(vanilla, blocks)
    project_file(root)
    n = definition_sets(vanilla, content / "definitionsets.vrb")
    mapping = content_cache(vanilla, blocks, content / "contentcache.vrb")
    print("\n".join(f"{m['ResourceHandle']}  {m['FileHandle']}" for m in mapping))
    print(f"{n} definition entries; wrote {root}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
