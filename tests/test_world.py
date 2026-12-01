"""Ships in world saves: game detection, which save version gets edited, ship discovery, safe writes."""
import json
import os
from pathlib import Path

import pytest

from se2_vesper.blueprint import BlueprintError, _bundle_entity_ids
from se2_vesper.cli import main
from se2_vesper.game import running
from se2_vesper.spec import apply_spec
from se2_vesper.vrb import Name, Obj, load, read_archive
from se2_vesper.world import World, WorldShip, find_ships, open_target, restore_world, world_backups

from conftest import TICKS_2026, make_world

SPEC = {
    "groups": [{"path": "Batteries", "select": "family=Batteries grid=0"}],
    "toolbars": [{"controller": "main", "slots": [
        {"slot": "2.1", "group": "Batteries", "action": "ResourceContainer.Mode", "value": "Charge"}]}],
}

LOG_HEAD = "2026-11-23 19:00:40.476 - Main Thread ->  "


def log(*lines: str) -> str:
    return "\n".join(LOG_HEAD + x for x in lines) + "\n"


STARTUP = ("GameAppComponent.TransitionToMainMenu() - START",
           "TransitionToMenu listener activated: WorldLoadedNotifierComponent")
LOAD = ("LoadGameAsync  save:Test World saveBackup: mods:", "Loading save Test World - version: 4.0.0.3169 ")
LEAVE = ("InGameMenu - player requested return to main menu", "GameAppComponent.Disconnect() - BEGIN",
         "GameAppComponent.TransitionToMainMenu() - START")


# ---------------------------------------------------------------------------------------------
# game detection

@pytest.mark.parametrize("lines, state, worlds", [
    ((), "starting", set()),
    (STARTUP, "menu", set()),
    (STARTUP + LOAD, "world", {"test world"}),
    (STARTUP + LOAD + LEAVE, "leaving", {"test world"}),
    (STARTUP + LOAD + LEAVE + STARTUP[1:], "menu", set()),
    (STARTUP + LOAD + ("[Saving] Finished save Renamed World: Success",), "world", {"test world", "renamed world"}),
    (STARTUP + ("LoadGameAsync  save:Test World saveBackup:.autosaves\\3 mods:",
                "Loading save Test World_0 - version: 4.0.0.3169 "), "world", {"test world", "test world_0"}),
    (STARTUP + ("LoadGameAsync ScenarioNameCRF save:$Content:CRF saveBackup: mods:",
                "[Saving] Starting autosave Concordia 1"), "world", {"$content:crf", "concordia 1"}),
    (STARTUP + LOAD + ("LOADING_TIME|ApplicationExit|2133.6",), "exiting", {"test world"}),
])
def test_parse_log(lines, state, worlds):
    got_state, got_worlds = running.parse_log(log(*lines))
    assert got_state == state
    assert worlds <= got_worlds


def test_launcher_process_is_not_a_game_client():
    # Steam starts SpaceEngineers2.exe, which starts the real client as a child and stays alive without a log
    assert running.client_pids([(4804, 14068), (22776, 4804)]) == [22776]
    assert running.client_pids([(22776, 1)]) == [22776]  # started directly
    assert running.client_pids([]) == []
    assert all(isinstance(pid, int) for pid, _ in running.game_processes())  # the OS listing works here


def _game(monkeypatch, data_dir, text: str | None, pid: int = 4242):
    monkeypatch.setattr("se2_vesper.game.running.game_pids", lambda: [pid])
    logs = data_dir / "Temp" / "Logs"
    logs.mkdir(parents=True, exist_ok=True)
    if text is not None:
        (logs / f"SpaceEngineers2_261123_190031_431_{pid}.log").write_text(text, encoding="utf-8")


def test_check_world_not_loaded(monkeypatch, data_dir):
    names = {"Test World"}
    assert running.check_world_not_loaded(names).ok  # not running
    _game(monkeypatch, data_dir, log(*STARTUP))
    assert running.check_world_not_loaded(names).ok  # main menu
    _game(monkeypatch, data_dir, log(*STARTUP, *LOAD))
    chk = running.check_world_not_loaded(names)
    assert not chk.ok and "loaded" in chk.message
    assert running.check_world_not_loaded({"Other World"}).ok  # playing another world is fine
    _game(monkeypatch, data_dir, log(*STARTUP, *LOAD, *LEAVE))
    assert not running.check_world_not_loaded(names).ok  # still finishing its last save
    _game(monkeypatch, data_dir, log(*STARTUP, *LOAD, *LEAVE, STARTUP[1]))
    assert running.check_world_not_loaded(names).ok


def test_unknown_game_state_blocks(monkeypatch, data_dir):
    _game(monkeypatch, data_dir, None)  # running, but no log for its pid
    chk = running.check_world_not_loaded({"Test World"})
    assert not chk.ok and "unknown" in chk.message
    _game(monkeypatch, data_dir, log("Info: something the parser does not know"))
    assert not running.check_world_not_loaded({"Test World"}).ok  # still starting up


# ---------------------------------------------------------------------------------------------
# save versions

def _options(data_dir, latest: str | None, backup: str | None):
    p = data_dir / "AppData" / "EngineOptions" / "GameOptions"
    p.parent.mkdir(parents=True, exist_ok=True)
    value = {"LatestGame": {"Name": latest} if latest else None,
             "LatestBackup": {"Id": backup, "ContainerId": {"Name": latest}} if backup else None}
    p.write_text(json.dumps({"$Type": "Game2:Keen.Game2.Client.RuntimeSystems.GameOptions", "$Value": value}))


def test_version_to_load(data_dir):
    w = World(make_world(data_dir, autosaves={1: TICKS_2026 - 10**9, 2: TICKS_2026 + 10**9}))
    v, why = w.version_to_load()
    assert v.kind == "autosave" and v.folder.name == "2" and "newest" in why
    _options(data_dir, "Test World", None)  # Continue loads the main save after a manual save
    assert w.version_to_load()[0].kind == "main"
    _options(data_dir, "Test World", ".autosaves\\1")  # ... or the autosave it last saved or loaded
    v, why = w.version_to_load()
    assert v.folder.name == "1" and "Continue" in why
    _options(data_dir, "Test World", ".autosaves\\9")  # gone: the game falls back to the main save
    assert w.version_to_load()[0].kind == "main"


# ---------------------------------------------------------------------------------------------
# ships

def test_ships_split_at_connectors(world, catalog):
    ship = open_target("Test World/Bullfrog", catalog)
    assert isinstance(ship, WorldShip)
    ships = find_ships(ship)
    assert sorted(s.name for s in ships) == ["Bullfrog SG-31 Grinder", "Salvage Yard"]  # docked, not one ship
    assert [g.name for g in ship.grids] == ["Bullfrog SG-31 Grinder"]
    assert ship.grids[0].index == 0 and all(b.grid.index == 0 for b in ship.blocks())
    other = open_target("Test World/Salvage Yard", catalog)
    assert other.grids[0].index == 0 and other.grids[0].root_index == 1


def test_edit_ship_in_world(world, data_dir, catalog):
    before = (world / "savegame.vrb").read_bytes()
    ship = open_target("Test World/Bullfrog", catalog)
    top = max(_bundle_entity_ids(ship.doc))
    apply_spec(ship, SPEC)
    res = ship.save()
    assert res["version"].startswith("main save") and Path(res["backup"]).is_dir()
    again = open_target("Test World/Bullfrog", catalog)
    assert again.validate() == []
    assert again.grids[0].find_group("Batteries") is not None
    tile = next(v for v in again.main_controller().toolbar.view() if (v.page, v.slot) == (2, 1))
    assert tile.in_game() == "Batteries: Set Mode to Fill"
    original = load(Path(res["backup"]) / "savegame.vrb")
    added = again.root["Entities"][len(original.root["Entities"]):]
    assert added and min(e.value for e in added) > top  # new entity ids never reuse one the file knows
    assert original.root["Builders"][1] == again.doc.root["Builders"][1]  # the docked station is untouched
    assert restore_world(again.world)["to"].endswith("savegame.vrb")
    assert (world / "savegame.vrb").read_bytes() == before
    assert len(world_backups(again.world)) == 2  # the edit's backup and the one taken before restoring


def test_world_save_refused_while_loaded(world, data_dir, catalog, monkeypatch):
    ship = open_target("Test World/Bullfrog", catalog)
    apply_spec(ship, SPEC)
    _game(monkeypatch, data_dir, log(*STARTUP, *LOAD))
    before = (world / "savegame.vrb").read_bytes()
    with pytest.raises(BlueprintError, match="loaded"):
        ship.save()
    assert (world / "savegame.vrb").read_bytes() == before
    assert world_backups(ship.world) == []
    ship.skip_game_check = True  # the player confirmed the game is closed
    ship.save()
    assert (world / "savegame.vrb").read_bytes() != before


def test_world_save_refused_when_file_changed(world, catalog):
    ship = open_target("Test World/Bullfrog", catalog)
    apply_spec(ship, SPEC)
    f = world / "savegame.vrb"
    os.utime(f, ns=(f.stat().st_atime_ns, f.stat().st_mtime_ns + 10**9))  # the game saved in between
    with pytest.raises(BlueprintError, match="after vesper read it"):
        ship.save()


def test_rename_blueprint_not_for_world_ships(world, catalog):
    ship = open_target("Test World/Bullfrog", catalog)
    with pytest.raises(BlueprintError, match="rename_grids"):
        apply_spec(ship, {"rename_blueprint": "X"})
    apply_spec(ship, {"rename_grids": {"main": "Bullfrog Mk2"}})
    assert ship.name == "Bullfrog Mk2" and ship.title is None


def test_bundle_entity_ids_include_nested_bundles():
    nested = Obj(1, {"Roots": 1, "Entities": [Name(40)], "Builders": [Obj(2)]})
    root = Obj(3, {"Roots": 1, "Entities": [Name(0), Name(7)], "Builders": [Obj(4, {"Data": nested})]})

    class Doc:
        extra_chunks: dict = {}

    Doc.root = root
    assert sorted(_bundle_entity_ids(Doc)) == [0, 7, 40]


# ---------------------------------------------------------------------------------------------
# CLI

def run(capsys, *argv):
    code = main(["--json", *argv])
    out = capsys.readouterr().out
    return code, json.loads(out) if out.strip() else None


def test_cli_world_flow(world, data_dir, catalog, capsys):
    code, ws = run(capsys, "worlds")
    assert code == 0 and ws[0]["folder"] == "Test World"
    code, ships = run(capsys, "ships", "Test World")
    assert code == 0 and ships["ships"] == []  # the fixture's grids belong to the game's NPC identity 1
    code, ships = run(capsys, "ships", "Test World", "--all")
    assert code == 0 and {s["target"] for s in ships["ships"]} == {"Test World/Bullfrog SG-31 Grinder",
                                                                   "Test World/Salvage Yard"}
    code, info = run(capsys, "info", "Test World/Bullfrog")
    assert code == 0 and info["kind"] == "ship" and info["editing"].startswith("main save")
    spec = data_dir / "spec.json"
    spec.write_text(json.dumps(SPEC))
    code, rep = run(capsys, "apply", "Test World/Bullfrog", str(spec))
    assert code == 0 and rep["saved"] and rep["version"].startswith("main save")
    code, rep = run(capsys, "apply", "Test World/Bullfrog", str(spec), "--out", "Copy")
    assert code == 1 and "does not apply" in rep["error"]
    code, bks = run(capsys, "backups", "Test World")
    assert code == 0 and len(bks) == 1
    code, rep = run(capsys, "restore", "Test World/Bullfrog")
    assert code == 0 and rep["to"].endswith("savegame.vrb")
    code, game = run(capsys, "game")
    assert code == 0 and game == []


def test_blueprints_still_resolve_first(data_dir, catalog):
    make_world(data_dir, name="Grasshopper 1", source="Grasshopper 1")
    assert open_target("Grasshopper 1", catalog).KIND == "blueprint"
    assert open_target("world:Grasshopper 1/Grasshopper", catalog).KIND == "ship"
    with pytest.raises(BlueprintError):
        open_target("Nowhere/Ship", catalog)


def test_codec_still_byte_exact_on_world(world):
    doc = load(world / "savegame.vrb")
    assert read_archive(doc.encode()).main == read_archive((world / "savegame.vrb").read_bytes()).main
