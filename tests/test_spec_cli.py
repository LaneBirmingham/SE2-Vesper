"""Setup specs, the suggester and the CLI (each edit command goes through apply_spec)."""
import json

import pytest

from se2_vesper.blueprint import Blueprint, BlueprintError
from se2_vesper.cli import main
from se2_vesper.spec import apply_spec, suggest_spec

from conftest import FIXTURES


def run(capsys, *argv):
    code = main(["--json", *argv])
    out = capsys.readouterr().out
    return code, json.loads(out) if out.strip() else None


def test_suggest_then_apply(bullfrog, data_dir, catalog):
    spec = suggest_spec(bullfrog)
    paths = [g["path"] for g in spec["groups"]]
    assert "Thrusters/Up" in paths and "Lights" in paths and "Batteries" in paths
    slots = spec["toolbars"][0]["slots"]
    assert all(s["slot"].startswith("1.") for s in slots)
    rep = apply_spec(bullfrog, spec)
    assert not [w for w in rep.warnings if "other grids" in w]
    bullfrog.save("Suggested")
    again = Blueprint.open("Suggested", catalog=catalog)
    assert again.validate() == []
    used = [v for v in again.main_controller().toolbar.view() if v.target_kind != "empty"]
    assert len(used) == 1 + len(slots)


def test_rename_numbering_per_name(bullfrog):
    rep = apply_spec(bullfrog, {"renames": [{"select": "family=Thrusters grid=0", "name": "Thruster {thrust} {n}"}]})
    names = sorted(b.name for b in bullfrog.grid(0).blocks if b.family == "Thrusters")
    assert "Thruster Up 6" in names and "Thruster Forward 1" in names and "Thruster Up 7" not in names
    assert len(rep.changes) == 20


def test_ambiguous_action_is_an_error(bullfrog):
    with pytest.raises(BlueprintError, match="ambiguous"):
        apply_spec(bullfrog, {"toolbars": [{"slots": [{"slot": "1.2", "block": "type=connector grid=0",
                                                       "action": "Enabled"}]}]})


def test_block_slot_needs_one_block(bullfrog):
    with pytest.raises(BlueprintError, match="exactly one"):
        apply_spec(bullfrog, {"toolbars": [{"slots": [{"slot": "1.2", "block": "family=Thrusters",
                                                       "action": "Powerable.Enabled"}]}]})


def test_unknown_spec_key(bullfrog):
    with pytest.raises(BlueprintError, match="unknown spec key"):
        apply_spec(bullfrog, {"group": []})


def test_ingame_verified_spec(hopper, data_dir, catalog):
    """The spec that was pasted and checked in the running game (all tiles valid, groups intact)."""
    spec = json.loads((FIXTURES / "grasshopper_spec.json").read_text())
    apply_spec(hopper, spec)
    hopper.save("Hopper")
    again = Blueprint.open("Hopper", catalog=catalog)
    assert [g.path_str for g in again.grid(0).all_groups()] == ["Lights", "Lights/Spot", "Power"]
    assert again.name == "Vesper Hopper"
    tiles = {f"{v.page}.{v.slot}": v for v in again.main_controller().toolbar.view() if v.target_kind != "empty"}
    assert tiles["1.6"].describe() == "set ResourceContainer.Mode = 'Charge (Fill)' -> group Power"
    assert tiles["2.1"].describe() == "toggle Cockpit.SpeedLimitEnabled -> block 0:55 Cockpit 1.5 m"


def test_cli_read_commands(data_dir, catalog, capsys):
    code, bps = run(capsys, "blueprints")
    assert code == 0 and {b["name"] for b in bps} >= {"Bullfrog SG-31 Grinder", "Grasshopper"}
    code, info = run(capsys, "info", "bullfrog")
    assert code == 0 and info["grids"][0]["thrusters_by_push_direction"]["Up"] == 6
    code, acts = run(capsys, "actions", "bullfrog", "type=landing")
    assert {"Magnetic.Lock", "Magnetic.Unlock"} <= {a["action"] for a in acts}


def test_cli_edit_flow(data_dir, catalog, capsys):
    code, rep = run(capsys, "group", "set", "bullfrog", "Lift", "thrust=up")
    assert code == 0 and rep["saved"] and rep["backup"]
    code, rep = run(capsys, "toolbar", "set", "bullfrog", "1.2", "--group", "Lift", "--action", "Powerable.Enabled")
    assert code == 0
    code, rep = run(capsys, "toolbar", "set", "bullfrog", "1.3", "--group", "Lift", "--action",
                    "ControlPanelThrustOverride", "--value", "150")
    assert code == 1 and "within 0..1" in rep["error"]
    code, shown = run(capsys, "toolbar", "show", "bullfrog")
    assert [t["slot"] for t in shown[0]["tiles"]] == ["1.1", "1.2"]
    code, rep = run(capsys, "group", "rename", "bullfrog", "Lift", "Lift Thrusters")
    assert code == 0
    code, shown = run(capsys, "toolbar", "show", "bullfrog")
    assert shown[0]["tiles"][1]["target"] == "Lift Thrusters"
    code, rep = run(capsys, "restore", "bullfrog")
    assert code == 0
    code, groups = run(capsys, "groups", "bullfrog")
    assert [g["path"] for g in groups] == ["Lift"]  # restored the state before the rename


def test_cli_dry_run_and_copy(data_dir, catalog, capsys):
    before = (data_dir / "AppData/Blueprints/Grasshopper 1/grid.json.vrb").read_bytes()
    code, rep = run(capsys, "apply", "Grasshopper 1", str(FIXTURES / "grasshopper_spec.json"), "--dry-run")
    assert code == 0 and rep["saved"] is False
    assert (data_dir / "AppData/Blueprints/Grasshopper 1/grid.json.vrb").read_bytes() == before
    code, rep = run(capsys, "apply", "Grasshopper 1", str(FIXTURES / "grasshopper_spec.json"), "--out", "Hopper 2")
    assert code == 0 and (data_dir / "AppData/Blueprints/Hopper 2/grid.json.vrb").exists()
    info = json.loads((data_dir / "AppData/Blueprints/Hopper 2/.container-info").read_text(encoding="utf-8"))
    assert info["$Value"]["Meta"]["BaseMetadata"]["Title"] == "Vesper Hopper"
