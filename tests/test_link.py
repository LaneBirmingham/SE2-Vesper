"""Vesper Link client, plugin install/enable and the live/mission commands, without the game."""

from __future__ import annotations

import json
import sys
import threading

import pytest

from se2_vesper import cli
from se2_vesper.link import plugin
from se2_vesper.link.client import LinkClient, LinkError, NotConnected


class FakeTransport:
    """Answers requests like the plugin does, from a table of method -> result (or exception text)."""

    def __init__(self, answers: dict):
        self.answers = answers
        self.requests: list[dict] = []

    def request(self, line: str, timeout: float) -> str:
        req = json.loads(line)
        self.requests.append(req)
        ans = self.answers.get(req["method"])
        if callable(ans):
            ans = ans(req.get("params", {}))
        if isinstance(ans, Exception):
            return json.dumps({"id": req["id"], "ok": False, "error": str(ans)})
        return json.dumps({"id": req["id"], "ok": True, "result": ans})

    def close(self) -> None:
        pass


@pytest.fixture
def fake_link(monkeypatch):
    def install(answers: dict) -> FakeTransport:
        t = FakeTransport(answers)
        monkeypatch.setattr("se2_vesper.link.commands._client", lambda: LinkClient(t))
        return t
    return install


def test_client_sends_params_and_raises_link_errors():
    t = FakeTransport({"grids.list": {"count": 0, "grids": []}, "mission.start": LinkError("invalid mission:\n  drone: is required")})
    c = LinkClient(t)
    assert c.call("grids.list", radius=500, near=None) == {"count": 0, "grids": []}
    assert t.requests[0]["params"] == {"radius": 500}  # None params are left out
    with pytest.raises(LinkError, match="drone: is required"):
        c.call("mission.start", spec={})


@pytest.mark.skipif(sys.platform != "win32", reason="named pipes are Windows only")
def test_client_reports_a_missing_plugin(monkeypatch):
    monkeypatch.setenv("SE2_VESPER_PIPE", "se2-vesper-test-nobody-listens")
    with pytest.raises(NotConnected, match="not running"):
        LinkClient().call("link.ping")


@pytest.mark.skipif(sys.platform != "win32", reason="named pipes are Windows only")
def test_client_talks_over_a_real_named_pipe(monkeypatch):
    import ctypes
    from ctypes import wintypes

    k32 = ctypes.WinDLL("kernel32", use_last_error=True)
    k32.CreateNamedPipeW.restype = wintypes.HANDLE
    k32.CreateNamedPipeW.argtypes = [wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD, wintypes.DWORD, wintypes.DWORD,
                                     wintypes.DWORD, wintypes.DWORD, wintypes.LPVOID]
    name = f"se2-vesper-test-{threading.get_ident()}"
    h = k32.CreateNamedPipeW(rf"\\.\pipe\{name}", 3, 0, 1, 65536, 65536, 0, None)  # duplex, byte mode
    assert h != wintypes.HANDLE(-1).value

    def serve():
        k32.ConnectNamedPipe(wintypes.HANDLE(h), None)
        buf = ctypes.create_string_buffer(65536)
        n = wintypes.DWORD()
        k32.ReadFile(wintypes.HANDLE(h), buf, 65536, ctypes.byref(n), None)
        req = json.loads(buf.raw[:n.value].decode())
        reply = (json.dumps({"id": req["id"], "ok": True, "result": {"pong": True, "method": req["method"]}}) + "\n").encode()
        k32.WriteFile(wintypes.HANDLE(h), reply, len(reply), ctypes.byref(n), None)
        k32.FlushFileBuffers(wintypes.HANDLE(h))

    th = threading.Thread(target=serve, daemon=True)
    th.start()
    monkeypatch.setenv("SE2_VESPER_PIPE", name)
    try:
        with LinkClient() as c:
            assert c.call("link.ping") == {"pong": True, "method": "link.ping"}
    finally:
        th.join(5)
        k32.CloseHandle(wintypes.HANDLE(h))


# ------------------------------------------------------------------ enable / disable


@pytest.fixture
def game(tmp_path, monkeypatch):
    """A fake install with the game's runtimeconfig, and a deployed plugin in its own folder."""
    install = tmp_path / "SpaceEngineers2"
    (install / "GameData").mkdir(parents=True)
    (install / "Game2").mkdir()
    cfg = install / "Game2" / plugin.RUNTIMECONFIG
    cfg.write_text(json.dumps({"runtimeOptions": {"tfm": "net9.0", "configProperties": {
        "DEV_PLUGINS": "..\\Game2.ContentBuilder\\Game2.ContentBuilder.csproj", "System.GC.Server": True}}}, indent=2))
    monkeypatch.setenv("SE2_INSTALL_DIR", str(install))
    monkeypatch.setenv("SE2_VESPER_LINK", str(tmp_path / "runtime"))
    deploy = tmp_path / "Deploy"
    deploy.mkdir()
    monkeypatch.setenv("SE2_VESPER_PLUGIN", str(deploy))
    monkeypatch.setattr("se2_vesper.link.plugin.game_pids", lambda: [])  # the real game may be running
    for f in plugin.PLUGIN_FILES:
        (deploy / f).write_bytes(b"MZ")
    return cfg


def test_enable_appends_to_dev_plugins_and_disable_restores(game):
    original = json.loads(game.read_text())
    assert not plugin.is_enabled()
    assert plugin.set_enabled(True) == "enabled"
    props = json.loads(game.read_text())["runtimeOptions"]["configProperties"]
    entries = props["DEV_PLUGINS"].split(";")
    assert entries[0] == "..\\Game2.ContentBuilder\\Game2.ContentBuilder.csproj"  # the game's own entry stays first
    assert entries[1] == str(plugin.entry_path())
    assert plugin.entry_path().name == "SE2Vesper.Loader.dll"  # the guarded loader, never SE2Vesper.dll itself
    assert props["System.GC.Server"] is True
    assert plugin.is_enabled()
    assert plugin.set_enabled(True) == "already enabled"
    assert game.with_name(game.name + plugin.BACKUP_SUFFIX).exists()
    assert plugin.set_enabled(False) == "disabled"
    assert json.loads(game.read_text()) == original


def test_enable_replaces_the_pre_0_2_entry(game):
    """An old <SE2>/VesperLink/VesperLink.dll entry would load the old plugin next to the new one: it goes."""
    old = str(game.parent.parent / "VesperLink" / "VesperLink.dll")
    cfg = json.loads(game.read_text())
    cfg["runtimeOptions"]["configProperties"]["DEV_PLUGINS"] += ";" + old
    game.write_text(json.dumps(cfg))
    assert plugin.set_enabled(True) == "enabled"
    entries = json.loads(game.read_text())["runtimeOptions"]["configProperties"]["DEV_PLUGINS"].split(";")
    assert old not in entries and entries[-1] == str(plugin.entry_path())
    plugin.set_enabled(False)
    assert "VesperLink" not in game.read_text() and "SE2Vesper" not in game.read_text()


def test_enable_refuses_without_the_plugin_files(game):
    (plugin.install_dir() / plugin.ENTRY_DLL).unlink()
    with pytest.raises(plugin.PluginError, match="not installed"):
        plugin.set_enabled(True)


def test_uninstall_disables_before_removing_and_clears_the_old_install(game):
    old = game.parent.parent / "VesperLink"
    old.mkdir()
    for f in ("VesperLink.dll", "VesperLink.Game.dll", "link.log"):
        (old / f).write_bytes(b"MZ")
    plugin.set_enabled(True)
    done = plugin.uninstall()
    assert "disabled" in done
    assert not plugin.entry_path().exists()
    assert not any((plugin.install_dir() / f).exists() for f in plugin.PLUGIN_FILES)
    assert "SE2Vesper" not in game.read_text()
    assert not (old / "VesperLink.dll").exists() and (old / "link.log").exists()  # old logs stay
    assert plugin.legacy_dir() is None


def test_removing_the_old_install_drops_its_dev_plugins_entry_first(game):
    """A DEV_PLUGINS entry whose file is gone stops the game at startup: never leave one behind."""
    old = game.parent.parent / "VesperLink"
    old.mkdir()
    (old / "VesperLink.dll").write_bytes(b"MZ")
    (old / "link.log").write_text("old log")
    cfg = json.loads(game.read_text())
    cfg["runtimeOptions"]["configProperties"]["DEV_PLUGINS"] += ";" + str(old / "VesperLink.dll")
    game.write_text(json.dumps(cfg))
    done = plugin.remove_legacy()
    assert "removed the old Vesper Link install" in done[0]
    dev = json.loads(game.read_text())["runtimeOptions"]["configProperties"]["DEV_PLUGINS"]
    assert dev == "..\\Game2.ContentBuilder\\Game2.ContentBuilder.csproj"
    assert not (old / "VesperLink.dll").exists() and (old / "link.log").exists()
    assert plugin.remove_legacy() == []


def test_runtime_files_live_in_the_prototypes_appdata_folder(monkeypatch, tmp_path):
    """Logs, status.json and switches: %APPDATA%/SpaceEngineers2/Vesper wherever the DLLs are, never SE2_DATA_DIR."""
    from se2_vesper import paths
    monkeypatch.delenv("SE2_VESPER_LINK", raising=False)
    monkeypatch.setenv("APPDATA", str(tmp_path / "Roaming"))
    monkeypatch.setenv("SE2_DATA_DIR", str(tmp_path / "copy-of-saves"))
    monkeypatch.setattr(sys, "platform", "win32")
    assert paths.link_dir() == tmp_path / "Roaming" / "SpaceEngineers2" / "Vesper"


def test_a_source_checkout_deploys_to_plugin_bin_deploy(monkeypatch):
    monkeypatch.delenv("SE2_VESPER_PLUGIN", raising=False)
    assert plugin.source_dir() is not None  # the tests run from the repo
    assert plugin.install_dir() == plugin.source_dir() / "bin" / "Deploy"


def test_install_copies_the_plugin_and_the_holo_block(game, tmp_path):
    build = tmp_path / "build"
    build.mkdir()
    for f in plugin.PLUGIN_FILES:
        (build / f).write_bytes(b"new")
    (plugin.install_dir() / "SE2Vesper.pdb").write_bytes(b"stale")
    copied = plugin.install(build)
    # the plugin files, then the Vesper Holo Table block's content project (from SE2Vesper/content)
    assert len(copied) == len(plugin.PLUGIN_FILES) + 1
    assert (plugin.install_dir() / plugin.HOLO_PROJECT / "VesperHolo.vrgproj").exists()
    assert (plugin.install_dir() / plugin.ENTRY_DLL).read_bytes() == b"new"
    assert not (plugin.install_dir() / "SE2Vesper.pdb").exists()  # a pdb from another build would not match


def test_install_refuses_while_the_game_runs(game, monkeypatch, tmp_path):
    monkeypatch.setattr("se2_vesper.link.plugin.game_pids", lambda: [1234])
    with pytest.raises(plugin.PluginError, match="running"):
        plugin.install(tmp_path)


def test_link_status_explains_what_is_missing(game, capsys):
    (plugin.install_dir() / plugin.ENTRY_DLL).unlink()
    assert cli.main(["link", "status"]) == 0
    text = capsys.readouterr().out
    assert "not built" in text
    assert "vesper link install" in text
    assert "runtime files and logs:" in text


# ------------------------------------------------------------------ live and mission commands


GRID = {"ship": {"id": "144115188075855873", "name": "Scout", "position": [10, 20, 30], "orientation": [0, 0, 0, 1],
                 "linear_velocity": [0, 0, 0], "angular_velocity": [0, 0, 0], "mass": 8000,
                 "max_thrust": {"positive": [6e4, 9e4, 6e4], "negative": [6e4, 6e4, 1.2e5]}, "max_torque": 4e5,
                 "dampeners": True, "battery": 0.8, "radius": 6, "block_count": 60},
        "connectors": [{"id": "1", "name": "Connector", "status": "connected", "other_grid_id": "2"}],
        "ore_detectors": [{"id": "3", "name": "Ore Detector", "range": 350, "working": True}]}


def test_live_grid_summarises_a_ship(fake_link, capsys):
    fake_link({"grid.info": GRID})
    assert cli.main(["live", "grid", "Scout"]) == 0
    text = capsys.readouterr().out
    assert "Scout" in text and "battery 80%" in text
    assert "fwd 120  back 60  up 90" in text
    assert "ore detector Ore Detector: range 350 m" in text


def test_mission_survey_builds_checks_and_starts(fake_link, capsys):
    check = {"ok": True, "errors": [], "warnings": ["the mission does not end docked"], "drone": "Scout", "home": "dock Base/Dock",
             "steps": [{"step": 1, "kind": "undock", "summary": "unlock and back out 16 m", "distance": 16, "seconds": 8},
                       {"step": 2, "kind": "survey", "summary": "survey asteroid-1: 12 waypoints", "distance": 5400, "seconds": 400, "waypoints": 12}],
             "distance": 5416, "seconds": 408}
    status = {"id": "m1", "name": "Ore survey", "drone": "Scout", "state": "running", "step": 1, "step_count": 4,
              "activity": "undock", "elapsed": 0, "speed": 0, "battery": 0.8, "finds": 0}
    t = fake_link({"mission.check": check, "mission.start": status})
    assert cli.main(["mission", "survey", "Scout", "--cap", "120", "--start"]) == 0
    text = capsys.readouterr().out
    assert "OK: Scout" in text and "12 waypoints" in text and "m1 Ore survey on Scout: running" in text
    spec = t.requests[0]["params"]["spec"]
    assert [s["do"] for s in spec["steps"]] == ["undock", "survey", "return_home", "dock"]
    assert spec["steps"][1] == {"do": "survey", "asteroid": "nearest", "cap": 120}
    assert [r["method"] for r in t.requests] == ["mission.check", "mission.start"]


def test_mission_survey_does_not_start_a_failing_check(fake_link, capsys):
    t = fake_link({"mission.check": {"ok": False, "errors": ["step 2 (survey): Scout has no ore detector"], "warnings": [], "steps": []}})
    assert cli.main(["mission", "survey", "Scout", "--start"]) == 0
    assert "no ore detector" in capsys.readouterr().out
    assert [r["method"] for r in t.requests] == ["mission.check"]


def test_link_errors_become_cli_errors(fake_link, capsys):
    fake_link({"mission.status": LinkError("no missions yet")})
    assert cli.main(["mission", "status", "m9"]) == 1
    assert "no missions yet" in capsys.readouterr().err


def test_mission_example_is_a_valid_spec_shape():
    from se2_vesper.link.commands import EXAMPLE, survey_spec

    for spec in (EXAMPLE, survey_spec("Scout")):
        assert spec["drone"] and spec["steps"]
        assert all("do" in s for s in spec["steps"])
