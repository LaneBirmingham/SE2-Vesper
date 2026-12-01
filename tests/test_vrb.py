"""VR3B archive + reflected type model codec: byte-exact round trips."""
import json

import pytest

from se2_vesper.vrb import decode, load, read_archive, write_archive
from se2_vesper.vrb.jsonview import from_json, to_json
from se2_vesper.vrb.typemodel import TypeModel

from conftest import BLUEPRINTS

FILES = sorted(BLUEPRINTS.glob("*/grid.json.vrb"))


@pytest.mark.parametrize("path", FILES, ids=lambda p: p.parent.name)
def test_archive_roundtrip(path):
    data = path.read_bytes()
    raw = read_archive(data)
    again = read_archive(write_archive(raw))
    assert again.main == raw.main
    assert again.type_table == raw.type_table
    assert [b.name for b in again.bundles] == [b.name for b in raw.bundles]


@pytest.mark.parametrize("path", FILES, ids=lambda p: p.parent.name)
def test_type_table_roundtrip(path):
    raw = read_archive(path.read_bytes())
    assert TypeModel.parse(raw.type_table).serialize() == raw.type_table


@pytest.mark.parametrize("path", FILES, ids=lambda p: p.parent.name)
def test_value_roundtrip_is_byte_exact(path):
    doc = load(path)
    raw = read_archive(path.read_bytes())
    assert read_archive(doc.encode()).main == raw.main


@pytest.mark.parametrize("path", FILES, ids=lambda p: p.parent.name)
def test_json_view_roundtrip(path):
    doc = load(path)
    j = to_json(doc.model, doc.root_schema, doc.root)
    j = json.loads(json.dumps(j))  # must be plain JSON
    doc.root = from_json(doc.model, doc.root_schema, j)
    assert read_archive(doc.encode()).main == read_archive(path.read_bytes()).main


def test_json_view_rejects_unknown_members():
    doc = load(FILES[0])
    j = to_json(doc.model, doc.root_schema, doc.root)
    j["NotAMember"] = 1
    with pytest.raises(Exception, match="NotAMember"):
        from_json(doc.model, doc.root_schema, j)


def test_corrupt_archive_detected():
    data = bytearray(FILES[0].read_bytes())
    data[-5] ^= 0xFF
    with pytest.raises(Exception):
        decode(bytes(data))


@pytest.mark.parametrize("flag", [[], ["--json"]], ids=["plain", "json"])
def test_cli_dump_then_pack_keeps_the_value(tmp_path, capsys, flag):
    # The global --json flag must not take the place of pack's dump argument.
    from se2_vesper.cli import main

    src = FILES[0]
    dump = tmp_path / "dump.json"
    out = tmp_path / "out.vrb"
    assert main(["vrb", "dump", str(src), "-o", str(dump)]) in (0, None)
    assert main([*flag, "vrb", "pack", str(src), str(dump), str(out)]) in (0, None)
    assert read_archive(out.read_bytes()).main == read_archive(src.read_bytes()).main
