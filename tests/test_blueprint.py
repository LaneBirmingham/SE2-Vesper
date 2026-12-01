"""Blueprint model: grids, blocks, selectors, groups, toolbars, save/reload."""
import pytest

from se2_vesper.blueprint import Blueprint, BlueprintError, select_blocks
from se2_vesper.game.actions import match_action


def reopen(bp, data_dir, catalog, name="Copy"):
    bp.save(name)
    return Blueprint.open(name, catalog=catalog)


def test_structure(bullfrog):
    assert [g.name for g in bullfrog.grids] == ["Bullfrog SG-31 Grinder", "Salvage Yard"]
    assert len(bullfrog.blocks()) == 324
    mc = bullfrog.main_controller()
    assert mc.ref == "0:108" and mc.type_name == "Cockpit 1.5 m"
    assert mc.toolbar.shape == (9, 10)


def test_thrust_directions(bullfrog):
    """Push directions relative to the cockpit, checked against the ship's layout (rear main engine pushes forward)."""
    def refs(q):
        return [b.ref for b in select_blocks(bullfrog, q)]

    assert refs("thrust=forward") == ["0:110"]
    assert refs("thrust=backward") == ["0:43"]
    assert len(refs("thrust=up")) == 6 and len(refs("thrust=down")) == 6
    assert len(refs("thrust=left")) == 3 and len(refs("thrust=right")) == 3


def test_selectors(bullfrog):
    assert {b.family for b in select_blocks(bullfrog, "family=Lights")} == {"Lights"}
    assert len(select_blocks(bullfrog, "family=Lights grid=0")) == 2
    assert len(select_blocks(bullfrog, "family=Lights !grid=0")) == 5
    assert [b.ref for b in select_blocks(bullfrog, "0:108,0:109")] == ["0:108", "0:109"]
    assert all(b.is_terminal for b in select_blocks(bullfrog, "terminal"))
    assert [b.ref for b in select_blocks(bullfrog, "tool")] == ["0:128"]
    assert select_blocks(bullfrog, 'type="cargo container" grid=1')
    with pytest.raises(BlueprintError, match="unknown selector"):
        select_blocks(bullfrog, "colour=red")


def test_block_in_one_group_only(bullfrog):
    grid = bullfrog.grid(0)
    a = grid.ensure_group("A")
    b = grid.ensure_group("B")
    thrusters = select_blocks(bullfrog, "family=Thrusters", grid)
    a.add(thrusters)
    res = b.add(thrusters[:3])
    assert len(res["moved"]) == 3
    assert len(a.blocks) == len(thrusters) - 3 and len(b.blocks) == 3
    assert grid.group_of(thrusters[0]) == b
    assert bullfrog.validate() == []


def test_group_nesting_limit(bullfrog):
    grid = bullfrog.grid(0)
    grid.ensure_group("Thrusters/Up")
    with pytest.raises(BlueprintError, match="two levels"):
        grid.ensure_group("Thrusters/Up/Deep")


def test_groups_hold_blocks_of_their_grid(bullfrog):
    g = bullfrog.grid(0).ensure_group("X")
    with pytest.raises(BlueprintError, match="another grid|on grid"):
        g.add(select_blocks(bullfrog, "grid=1 terminal")[:1])


def test_empty_groups_dropped_on_save(bullfrog, data_dir, catalog):
    grid = bullfrog.grid(0)
    grid.ensure_group("Empty")
    grid.ensure_group("Full").add(select_blocks(bullfrog, "type=battery grid=0"))
    res = bullfrog.save("Pruned")
    assert res["pruned_empty_groups"] == ["Empty"]
    again = Blueprint.open("Pruned", catalog=catalog)
    assert [g.path_str for g in again.grid(0).all_groups()] == ["Full"]


def test_toolbar_tiles_roundtrip(bullfrog, data_dir, catalog):
    grid = bullfrog.grid(0)
    lights = grid.ensure_group("Lights")
    lights.add(select_blocks(bullfrog, "type=spotlight", grid))
    tb = bullfrog.main_controller().toolbar
    act = match_action(lights.all_blocks()[0].actions(), "Powerable.Enabled", "toggle")[0]
    tb.set(1, 2, lights, act)
    con = select_blocks(bullfrog, "type=connector grid=0")[0]
    tb.set(1, 3, con, match_action(con.actions(), "Connect", "button")[0])
    bat = select_blocks(bullfrog, "type=battery grid=0")[0]
    tb.set(1, 4, bat, match_action(bat.actions(), "Mode", "set")[0], "Fill")
    tb.set_tool(1, 5, select_blocks(bullfrog, "tool")[0])

    again = reopen(bullfrog, data_dir, catalog)
    views = {f"{v.page}.{v.slot}": v.describe() for v in again.main_controller().toolbar.view() if v.target_kind != "empty"}
    assert views["1.2"] == "toggle Powerable.Enabled -> group Lights"
    assert views["1.3"] == "button Connector.Connect -> block 0:42 Connector 1.5 m"
    assert views["1.4"] == "set ResourceContainer.Mode = 'Charge (Fill)' -> block 0:109 Battery 1.5 m"
    assert views["1.5"] == "tool Integrity -> kind Grinder"
    assert again.validate() == []


def test_tile_fields_match_game_layout(bullfrog):
    """Tiles carry what the game writes itself: target icon, occupied cell, label, composite."""
    bat = select_blocks(bullfrog, "type=battery grid=0")[0]
    tb = bullfrog.main_controller().toolbar
    tb.set(1, 2, bat, match_action(bat.actions(), "Powerable.Enabled", "toggle")[0])
    tile = tb.pages[0][1]
    ref = tile["Reference"]
    assert tile["Icon"] == bat.type.icon and tile["Overlays"] == []
    assert ref["Label"]["RawText"] == bat.raw_name
    assert (ref["OccupiedCell"]["X"], ref["OccupiedCell"]["Y"], ref["OccupiedCell"]["Z"]) == bat.occupied_cell
    assert str(ref["Composite"].value) == bat.composite
    assert ref["Valid"] is True


def test_group_rename_retargets_tiles(bullfrog):
    grid = bullfrog.grid(0)
    g = grid.ensure_group("Lamps")
    g.add(select_blocks(bullfrog, "type=spotlight", grid))
    tb = bullfrog.main_controller().toolbar
    tb.set(1, 2, g, match_action(g.blocks[0].actions(), "Powerable.Enabled", "toggle")[0])
    g.rename("Lights")
    assert tb.view()[1].target == "Lights"
    assert bullfrog.validate() == []


def test_value_validation(bullfrog):
    th = select_blocks(bullfrog, "thrust=forward")[0]
    act = match_action(th.actions(), "ControlPanelThrustOverride", "set")[0]
    with pytest.raises(BlueprintError, match="within 0..1"):
        bullfrog.box_value(act, 50)
    assert bullfrog.box_value(act, "50%").value == pytest.approx(0.5)


def test_rename_and_title(bullfrog, data_dir, catalog):
    bat = select_blocks(bullfrog, "type=battery grid=0")[0]
    bat.rename("Main Battery")
    bullfrog.grid(0).rename("Bullfrog Mk2")
    bullfrog.save()
    again = Blueprint.open("Bullfrog SG-31 Grinder", catalog=catalog)
    assert again.block("0:109").name == "Main Battery"
    assert again.name == "Bullfrog Mk2"  # the game names the pasted root grid after the blueprint title
    assert (data_dir / "VesperBackups").exists()


def test_invalid_existing_tiles_reported(hopper):
    issues = hopper.validate()
    assert len(issues) == 3 and all("target block not found" in i for i in issues)
