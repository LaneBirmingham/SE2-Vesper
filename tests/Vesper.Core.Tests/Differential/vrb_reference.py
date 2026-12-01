"""What the Python Vesper makes of .vrb files, for the C# port's differential tests (DifferentialTests.cs).

Run from the repository root with `uv run python <this file> <list file> <out.jsonl> [--dumps DIR] [--imports]`.
The list file holds one .vrb path per line. Per file it writes one JSON line:

  path, ok, stage, error_type, error   did it all work, else where it failed (no stage: in `decode`)
  input_sha256                  the file as read (the game may save over it between the Python and the C# run)
  dump_sha256, dump_len         the bytes `vesper vrb dump <file> -o <out>` writes (run through cli.main; Path.write_text
                                ends lines with os.linesep, so CRLF on Windows)
  encode_sha256                 the whole archive `Document.encode()` writes
  main_sha256                   the main chunk payload of that encode
  imports_sha256                (--imports) the type table after importing the toolbar/group types blueprint.py
                                uses from the shipped schema library

Files are only read. With --dumps the dump texts are kept in DIR (named by line number) for a text diff.
"""
import hashlib
import json
import os
import sys
import tempfile
import traceback
from pathlib import Path

from se2_vesper.cli import main as cli_main
from se2_vesper.vrb import decode, read_archive

IMPORT_TYPES = [
    "Game2:Keen.Game2.Simulation.GameSystems.Toolbars.Actions.ToolbarActionTile",
    "Game2:Keen.Game2.Simulation.GameSystems.Toolbars.Targets.ToolbarActionBlock",
    "Game2:Keen.Game2.Simulation.GameSystems.Toolbars.Targets.ToolbarActionGroup",
    "Game2:Keen.Game2.Simulation.GameSystems.Toolbars.Actions.DetailModelToggleToolbarAction",
    "Game2:Keen.Game2.Simulation.GameSystems.Toolbars.Actions.DetailModelButtonToolbarAction",
    "Game2:Keen.Game2.Simulation.GameSystems.Toolbars.Actions.DetailModelSetToolbarAction",
    "Game2:Keen.Game2.Simulation.WorldObjects.CubeBlocks.GridGroup",
    "Game2:Keen.Game2.Simulation.GameSystems.Toolbars.Targets.ToolbarActionTargetKind",
    "Game2:Keen.Game2.Simulation.WorldObjects.CubeBlocks.Tools.DrillBlockToolAction",
]


def sha(b: bytes) -> str:
    return hashlib.sha256(b).hexdigest()


def imports_digest(doc) -> str:
    from se2_vesper.schemas import SchemaLibrary, _data
    from se2_vesper.vrb.typemodel import TypeModel

    lib = SchemaLibrary([("shipped", TypeModel.parse(_data("schema_library.typetable").read_bytes()))])
    for t in IMPORT_TYPES:
        try:
            lib.ensure(doc.model, t)
        except KeyError:
            pass
    return sha(doc.model.serialize())


def main() -> None:
    list_file, out_file = sys.argv[1], sys.argv[2]
    dumps_dir = sys.argv[sys.argv.index("--dumps") + 1] if "--dumps" in sys.argv else None
    want_imports = "--imports" in sys.argv
    paths = [p for p in Path(list_file).read_text(encoding="utf-8").splitlines() if p.strip()]
    tmp = Path(tempfile.mkdtemp(prefix="vrbref-"))
    with open(out_file, "w", encoding="utf-8", newline="\n") as out:
        for i, p in enumerate(paths):
            rec = {"path": p, "ok": False}
            try:
                raw_bytes = Path(p).read_bytes()
                rec["input_sha256"] = sha(raw_bytes)  # the game may save over a file between the two runs
                doc = decode(raw_bytes)
                rec["stage"] = "encode"
                data = doc.encode()
                rec.update(stage="dump", encode_sha256=sha(data), main_sha256=sha(read_archive(data).main.data))
                dump = Path(dumps_dir) / f"{i}.json" if dumps_dir else tmp / "dump.json"
                rc = cli_main(["vrb", "dump", p, "-o", str(dump)])
                if rc not in (0, None):
                    raise RuntimeError(f"vesper vrb dump exited {rc}")
                text = dump.read_bytes()
                rec.update(stage="imports", dump_sha256=sha(text), dump_len=len(text))
                if want_imports:
                    rec["imports_sha256"] = imports_digest(doc)
                rec.update(ok=True)
                del rec["stage"]
            except Exception as e:  # noqa: BLE001 - the C# side must fail on the same files
                rec.update(error_type=type(e).__name__, error=str(e)[:500])
                if os.environ.get("VRBREF_TRACE"):
                    traceback.print_exc()
            out.write(json.dumps(rec) + "\n")
            out.flush()


if __name__ == "__main__":
    main()
