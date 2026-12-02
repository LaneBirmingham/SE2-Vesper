"""Building, deploying and enabling the SE2 Vesper game plugin (``SE2Vesper/``, laid out like the PrototypeEngineers
prototypes).

Files the game loads (``install_dir()``)::

    SE2Vesper.Loader.dll   the entry (-plugins: or DEV_PLUGINS): loads SE2Vesper.dll inside a try/catch
    SE2Vesper.dll          the plugin; 0Harmony.dll next to it
    Vesper.Companion.dll   Vesper herself (she runs inside the plugin), with Vesper.Voice.dll, Vesper.Core.dll, NAudio
                           and sherpa-onnx
    VesperHolo/            the Vesper Holo Table block (a content project the plugin adds at startup)

Where they are: the release zip's folder (``launch.cmd`` starts the game with them), or ``SE2Vesper/bin/Deploy`` in a
source checkout (``SE2Vesper/run-game.ps1``, ``vesper link install``); ``SE2_VESPER_PLUGIN`` overrides both.

Files the running plugin writes (``paths.link_dir()``, ``%APPDATA%/SpaceEngineers2/Vesper``, the folder every
prototype logs to): ``Vesper_<time>_<pid>.log`` (one per game process), ``status.json``, ``features.json``, and the
switches read at game start: ``disabled`` (kill switch), ``autoload`` (testing), ``no-holo-block``, ``no-companion``
(Vesper herself stays off), and ``Vesper.url`` (her settings page, while she runs).

Loading: the game loads the plugins in the first ``-plugins:`` launch argument (``launch.cmd``, the SE2 Launcher,
the Prototype Hub) and in ``DEV_PLUGINS`` of ``Game2/SpaceEngineers2.runtimeconfig.json``
(Keen.VRage.Core.Plugins.PluginHost). ``enable`` appends the plugin to DEV_PLUGINS (keeping what is there, with a
backup), so it loads however the game is started. A game update or "verify files" restores the original file, which
simply leaves it off. A DEV_PLUGINS entry pointing at a missing file makes the game show an error and exit, so
``uninstall`` always disables first.

Before 0.2 the plugin was installed as ``<SE2 install>/VesperLink/VesperLink.dll``: ``enable``/``disable`` drop those
DEV_PLUGINS entries too and ``uninstall`` removes the old files.
"""

from __future__ import annotations

import json
import os
import shutil
import subprocess
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any

from .. import paths
from ..game.running import game_pids

ENTRY_DLL = "SE2Vesper.Loader.dll"
PLUGIN_DLL = "SE2Vesper.dll"
# Vesper herself runs inside the plugin: her assemblies, NAudio (sound) and sherpa-onnx (speech, with its natives)
# deploy next to it. Without them the link still loads and she stays off.
COMPANION_FILES = ("Vesper.Companion.dll", "Vesper.Voice.dll", "Vesper.Core.dll", "NAudio.Core.dll",
                   "NAudio.Wasapi.dll", "System.Numerics.Tensors.dll", "sherpa-onnx.dll", "sherpa-onnx-c-api.dll",
                   "onnxruntime.dll")
PLUGIN_FILES = (ENTRY_DLL, PLUGIN_DLL, "0Harmony.dll") + COMPANION_FILES
PDB_FILES = ("SE2Vesper.pdb", "SE2Vesper.Loader.pdb")
HOLO_PROJECT = "VesperHolo"  # SE2Vesper/content/VesperHolo: the Vesper Holo Table block
RUNTIMECONFIG = "SpaceEngineers2.runtimeconfig.json"
BACKUP_SUFFIX = ".vesper-backup"
LEGACY_DIR = "VesperLink"  # <SE2 install>/VesperLink, before 0.2
LEGACY_FILES = ("VesperLink.dll", "VesperLink.Game.dll", "VesperLink.Core.dll", "0Harmony.dll", "VesperLink.pdb",
                "VesperLink.Game.pdb", "VesperLink.Core.pdb", "status.json", "disabled")


class PluginError(Exception):
    pass


def _root() -> Path:
    """The folder holding ``pyproject.toml``: the repo, or ``companion/`` inside the release zip."""
    return Path(__file__).resolve().parents[3]


def source_dir() -> Path | None:
    """``SE2Vesper/`` of a source checkout, if vesper runs from one."""
    d = _root() / "SE2Vesper"
    return d if (d / "SE2Vesper.slnx").exists() else None


def packaged_dir() -> Path | None:
    """The release zip's folder (the plugin DLLs next to ``companion/``), if vesper runs from one."""
    d = _root().parent
    return d if (d / ENTRY_DLL).exists() and (d / "launch.cmd").exists() else None


def install_dir() -> Path:
    """Where the plugin files the game loads are."""
    if os.environ.get("SE2_VESPER_PLUGIN"):
        return Path(os.environ["SE2_VESPER_PLUGIN"])
    if (d := packaged_dir()) is not None:
        return d
    if (src := source_dir()) is not None:
        return src / "bin" / "Deploy"
    raise PluginError("no plugin here: run vesper from the release zip's folder or a source checkout, "
                      "or set SE2_VESPER_PLUGIN to the folder holding SE2Vesper.Loader.dll")


def entry_path() -> Path:
    return install_dir() / ENTRY_DLL


def game2_dir() -> Path:
    return paths.install_dir() / "Game2"


def runtimeconfig_path() -> Path:
    return game2_dir() / RUNTIMECONFIG


def legacy_dir() -> Path | None:
    """The pre-0.2 install folder, when it still holds the old plugin."""
    try:
        d = paths.install_dir() / LEGACY_DIR
    except paths.NotFound:
        return None
    return d if (d / "VesperLink.dll").exists() else None


# ------------------------------------------------------------------ enable / disable


def _read_config(path: Path) -> dict[str, Any]:
    try:
        return json.loads(path.read_text(encoding="utf-8-sig"))
    except FileNotFoundError:
        raise PluginError(f"{path} not found (is the game installed there?)") from None
    except json.JSONDecodeError as e:
        raise PluginError(f"{path} is not valid JSON ({e}); restore it with Steam 'verify files'") from None


def _entries(value: str | None) -> list[str]:
    return [e for e in (value or "").split(";") if e.strip()]


def _same(a: str, b: Path) -> bool:
    try:
        return Path(a).resolve() == b.resolve()
    except OSError:
        return False


def _ours(entry: str) -> bool:
    """A DEV_PLUGINS entry of this plugin, wherever it was installed (this version's loader or the old shim)."""
    name = Path(entry.strip()).name.lower()
    return name in (ENTRY_DLL.lower(), PLUGIN_DLL.lower(), "vesperlink.dll")


def is_enabled(config: Path | None = None) -> bool:
    cfg = _read_config(config or runtimeconfig_path())
    dev = cfg.get("runtimeOptions", {}).get("configProperties", {}).get("DEV_PLUGINS")
    return any(_same(e, entry_path()) for e in _entries(dev))


def set_enabled(on: bool, config: Path | None = None) -> str:
    """Add or remove the plugin in DEV_PLUGINS (dropping entries of older installs). Returns what happened."""
    path = config or runtimeconfig_path()
    cfg = _read_config(path)
    props = cfg.setdefault("runtimeOptions", {}).setdefault("configProperties", {})
    entries = _entries(props.get("DEV_PLUGINS"))
    ours = [e for e in entries if _ours(e)]
    if on:
        if not entry_path().exists():
            raise PluginError(f"{entry_path()} is not installed (run `vesper link install` first)")
        if len(ours) == 1 and _same(ours[0], entry_path()):
            return "already enabled"
        entries = [e for e in entries if e not in ours] + [str(entry_path())]
    else:
        if not ours:
            return "already disabled"
        entries = [e for e in entries if e not in ours]
    _write_dev_plugins(path, cfg, entries)
    return "enabled" if on else "disabled"


def _write_dev_plugins(path: Path, cfg: dict[str, Any], entries: list[str]) -> None:
    props = cfg["runtimeOptions"]["configProperties"]
    backup = path.with_name(path.name + BACKUP_SUFFIX)
    if not backup.exists():
        shutil.copy2(path, backup)
    if entries:
        props["DEV_PLUGINS"] = ";".join(entries)
    else:
        props.pop("DEV_PLUGINS", None)
    text = json.dumps(cfg, indent=2) + "\n"
    json.loads(text)  # never write something the runtime cannot parse
    tmp = path.with_name(path.name + ".tmp")
    tmp.write_text(text, encoding="utf-8")
    tmp.replace(path)


def remove_legacy() -> list[str]:
    """Removes the pre-0.2 install (``<SE2 install>/VesperLink``): its DEV_PLUGINS entry first (an entry whose file
    is gone stops the game at startup), then its files. Its old logs stay. Returns what happened."""
    old = legacy_dir()
    if old is None:
        return []
    if game_pids():
        return [f"the old install in {old} stays until the game is closed"]
    try:
        path = runtimeconfig_path()
        cfg = _read_config(path)
        props = cfg.setdefault("runtimeOptions", {}).setdefault("configProperties", {})
        entries = _entries(props.get("DEV_PLUGINS"))
        keep = [e for e in entries if Path(e.strip()).name.lower() != "vesperlink.dll"]
        if keep != entries:
            _write_dev_plugins(path, cfg, keep)
    except (PluginError, paths.NotFound) as e:
        return [f"the old install in {old} stays: could not check the game config ({e})"]
    removed = [f for f in LEGACY_FILES if (old / f).exists()]
    for f in removed:
        (old / f).unlink()
    if (old / HOLO_PROJECT).exists():
        shutil.rmtree(old / HOLO_PROJECT)
        removed.append(HOLO_PROJECT)
    return [f"removed the old Vesper Link install from {old} ({', '.join(removed)}; its logs stay)"]


def set_kill_switch(on: bool) -> None:
    flag = paths.link_dir() / "disabled"
    if on:
        flag.parent.mkdir(parents=True, exist_ok=True)
        _check_visible(flag.parent)
        flag.write_text("Vesper stays off at game start while this file exists.\n", encoding="utf-8")
    elif flag.exists():
        flag.unlink()


# ------------------------------------------------------------------ build / install


def build(configuration: str = "Release", log=print) -> Path:
    """Build the plugin and its loader from the source checkout against the installed game. Returns the folder that
    holds every file the game loads (``SE2Vesper/bin/<configuration>``)."""
    src = source_dir()
    if src is None:
        raise PluginError("building needs a source checkout of SE2-Vesper (SE2Vesper/SE2Vesper.slnx)")
    if shutil.which("dotnet") is None:
        raise PluginError("the .NET SDK (9 or newer) is needed to build the plugin: https://dotnet.microsoft.com/download")
    game = game2_dir()
    if not (game / "SpaceEngineers2.dll").exists():
        raise PluginError(f"{game} does not look like the game's Game2 folder")
    for project in (src / "SE2Vesper.csproj", src / "Loader" / "SE2Vesper.Loader.csproj"):
        cmd = ["dotnet", "build", str(project), "-c", configuration, f"-p:Game2Dir={game}", "-nologo", "-v", "q"]
        log("building: " + " ".join(cmd))
        r = subprocess.run(cmd, capture_output=True, text=True)
        if r.returncode != 0:
            tail = "\n".join((r.stdout + r.stderr).strip().splitlines()[-30:])
            raise PluginError(f"build failed:\n{tail}")
    out = src / "bin" / configuration
    shutil.copy2(src / "Loader" / "bin" / configuration / ENTRY_DLL, out / ENTRY_DLL)
    missing = [f for f in PLUGIN_FILES if not (out / f).exists()]
    if missing:
        raise PluginError(f"build output {out} lacks {', '.join(missing)}")
    return out


def load_check(plugin_dir: Path | None = None, log=print) -> tuple[bool, str]:
    """Load the built (or installed) plugin the way the game does, without the game: the loader, the feature checks
    and patches against the installed game's assemblies, the pipe. Returns (passed, report)."""
    src = source_dir()
    if src is None:
        raise PluginError("the load check needs a source checkout of SE2-Vesper")
    if game_pids():
        raise PluginError("close the game first: the check opens the same pipe the running plugin uses")
    target = plugin_dir or install_dir()
    if not (target / ENTRY_DLL).exists():
        raise PluginError(f"no {ENTRY_DLL} in {target} (build or install first)")
    project = src / "tools" / "LoadCheck" / "LoadCheck.csproj"
    r = subprocess.run(["dotnet", "build", str(project), "-c", "Release", "-nologo", "-v", "q"], capture_output=True, text=True)
    if r.returncode != 0:
        tail = "\n".join((r.stdout + r.stderr).strip().splitlines()[-20:])
        raise PluginError(f"building the load check failed:\n{tail}")
    exe = src / "tools" / "LoadCheck" / "bin" / "Release" / "net9.0" / "VesperLink.LoadCheck.dll"
    log(f"loading {target} against {game2_dir()}")
    r = subprocess.run(["dotnet", str(exe), str(target), str(game2_dir())], capture_output=True, text=True, timeout=120)
    report = (r.stdout + r.stderr).strip()
    return r.returncode == 0, report


def install(from_dir: Path) -> list[str]:
    """Copy the plugin files (and the holo block's content project) into ``install_dir()``."""
    if game_pids():
        raise PluginError("the game is running and holds the plugin files open: close it first")
    dest = install_dir()
    dest.mkdir(parents=True, exist_ok=True)
    copied = []
    for f in PLUGIN_FILES:
        shutil.copy2(from_dir / f, dest / f)
        copied.append(str(dest / f))
    for extra in PDB_FILES:
        if (from_dir / extra).exists():
            shutil.copy2(from_dir / extra, dest / extra)
        elif (dest / extra).exists():
            (dest / extra).unlink()  # a stale pdb from a debug build would not match
    holo = from_dir / HOLO_PROJECT
    if not holo.exists() and (src := source_dir()) is not None:
        holo = src / "content" / HOLO_PROJECT
    if holo.exists() and holo.resolve() != (dest / HOLO_PROJECT).resolve():
        shutil.rmtree(dest / HOLO_PROJECT, ignore_errors=True)
        shutil.copytree(holo, dest / HOLO_PROJECT)
        copied.append(str(dest / HOLO_PROJECT))
    return copied


def _check_visible(folder: Path) -> None:
    """Refuse folders this Python sees differently from other processes (packaged-app file virtualization)."""
    probe = folder / ".vesper-probe"
    probe.write_text("x", encoding="utf-8")
    try:
        r = subprocess.run(["cmd", "/c", "if", "exist", str(probe), "echo", "yes"], capture_output=True, text=True)
        if "yes" not in r.stdout:
            raise PluginError(f"{folder} is redirected for this Python (Microsoft Store Python virtualizes AppData), so "
                              "the game would not see files written there: run vesper with another Python (uv's own: "
                              "`uv python install 3.13`), or set SE2_VESPER_LINK to a folder outside AppData")
    except FileNotFoundError:
        pass  # no cmd (not Windows): nothing virtualizes there
    finally:
        probe.unlink(missing_ok=True)


def uninstall() -> list[str]:
    """Disable, then remove the deployed files (a source checkout's deploy and the pre-0.2 install; the release zip's
    folder is left alone: delete it yourself)."""
    if game_pids():
        raise PluginError("the game is running: close it first")
    done = []
    try:
        done.append(set_enabled(False))
    except (PluginError, paths.NotFound) as e:
        done.append(f"could not check the game config: {e}")
    targets: list[tuple[Path, tuple[str, ...]]] = []
    try:
        if packaged_dir() is None:
            targets.append((install_dir(), PLUGIN_FILES + PDB_FILES))
    except PluginError:
        pass
    done += remove_legacy()
    for d, files in targets:
        removed = [f for f in files if (d / f).exists()]
        for f in removed:
            (d / f).unlink()
        if (d / HOLO_PROJECT).exists():
            shutil.rmtree(d / HOLO_PROJECT)
            removed.append(HOLO_PROJECT)
        if removed:
            done.append(f"removed {', '.join(removed)} from {d}")
    return done


# ------------------------------------------------------------------ status


@dataclass
class PluginStatus:
    installed: bool
    install_dir: str
    runtime_dir: str
    enabled: bool | None
    config: str | None
    kill_switch: bool
    game_running: bool
    status_file: dict[str, Any] | None
    problems: list[str] = field(default_factory=list)

    def to_dict(self) -> dict[str, Any]:
        return self.__dict__.copy()


def status() -> PluginStatus:
    problems = []
    enabled: bool | None = None
    config: str | None = None
    try:
        where = install_dir()
        installed = (where / ENTRY_DLL).exists()
    except PluginError as e:
        where, installed = None, False
        problems.append(str(e))
    try:
        config = str(runtimeconfig_path())
        enabled = is_enabled() if where is not None else False
    except (PluginError, paths.NotFound) as e:
        problems.append(str(e))
    st = None
    sf = paths.link_dir() / "status.json"
    if sf.exists():
        try:
            st = json.loads(sf.read_text(encoding="utf-8"))
        except (OSError, json.JSONDecodeError):
            st = None
    if where is not None and not installed:
        problems.append("not built yet: run `vesper link install` (or SE2Vesper/run-game.ps1)")
    kill = (paths.link_dir() / "disabled").exists()
    if kill:
        problems.append("kill switch on: delete it with `vesper link enable`")
    if (old := legacy_dir()) is not None:
        problems.append(f"an old Vesper Link install is still in {old} (not used any more): `vesper link uninstall` "
                        "removes it")
    return PluginStatus(installed=installed, install_dir=str(where or ""), runtime_dir=str(paths.link_dir()),
                        enabled=enabled, config=config, kill_switch=kill, game_running=bool(game_pids()),
                        status_file=st, problems=problems)
