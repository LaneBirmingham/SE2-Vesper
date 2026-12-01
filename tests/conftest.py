import shutil
from pathlib import Path

import pytest

FIXTURES = Path(__file__).parent / "fixtures"
BLUEPRINTS = FIXTURES / "blueprints"


@pytest.fixture(scope="session")
def catalog():
    from se2_vesper import paths
    from se2_vesper.game.catalog import load_catalog

    try:
        return load_catalog()
    except (paths.NotFound, FileNotFoundError) as e:  # needs a Space Engineers 2 install
        pytest.skip(f"SE2 install not available: {e}")


@pytest.fixture
def data_dir(tmp_path, monkeypatch):
    """An isolated SE2 user data folder holding copies of the fixture blueprints."""
    root = tmp_path / "SpaceEngineers2"
    shutil.copytree(BLUEPRINTS, root / "AppData" / "Blueprints")
    monkeypatch.setenv("SE2_DATA_DIR", str(root))
    return root


@pytest.fixture(autouse=True)
def no_running_game(monkeypatch):
    """Tests never look at the real machine's processes; tests that need a running game patch this again."""
    monkeypatch.setattr("se2_vesper.game.running.game_pids", lambda: [])


TICKS_2026 = 639310174531147591  # 2026-11-23 07:57 UTC in .NET ticks


def make_world(data_dir: Path, name: str = "Test World", source: str = "Bullfrog SG-31 Grinder",
               autosaves: dict[int, int] | None = None, main_ticks: int = TICKS_2026) -> Path:
    """A world save built from a fixture blueprint (an EntityBundle like savegame.vrb), plus autosave slots
    ``{slot: ticks}`` holding copies."""
    import json

    def info(ticks: int, kind: str) -> str:
        return json.dumps({"$Type": "VRage:Keen.VRage.Library.Filesystem.StorageManagers.ContainerInfo`1<...>",
                           "$Value": {"Meta": {"DisplayName": name, "SaveGameCreationTimeInTicks": ticks,
                                               "SaveKind": kind}, "AdditionalData": {}}})

    world = data_dir / "AppData" / "SaveGames" / name
    world.mkdir(parents=True)
    shutil.copy2(BLUEPRINTS / source / "grid.json.vrb", world / "savegame.vrb")
    (world / ".container-info").write_text(info(main_ticks, "Manual"), encoding="utf-8")
    for slot, ticks in (autosaves or {}).items():
        d = world / ".autosaves" / str(slot)
        d.mkdir(parents=True)
        shutil.copy2(world / "savegame.vrb", d / "savegame.vrb")
        (d / ".container-info").write_text(info(ticks, "Autosave"), encoding="utf-8")
    (data_dir / "Temp" / "Logs").mkdir(parents=True, exist_ok=True)
    return world


@pytest.fixture
def world(data_dir):
    return make_world(data_dir)


@pytest.fixture
def bullfrog(data_dir, catalog):
    from se2_vesper.blueprint import Blueprint

    return Blueprint.open("Bullfrog SG-31 Grinder", catalog=catalog)


@pytest.fixture
def hopper(data_dir, catalog):
    from se2_vesper.blueprint import Blueprint

    return Blueprint.open("Grasshopper 1", catalog=catalog)
