"""Locating the Space Engineers 2 installation and user data folders.

Overrides (environment variables):
  SE2_INSTALL_DIR   game install folder (contains Game2/ and GameData/)
  SE2_DATA_DIR      user data folder (default %APPDATA%/SpaceEngineers2)
  SE2_VESPER_CACHE cache folder for generated catalogs
  SE2_VESPER_LINK  the running plugin's folder: logs, status.json, switches
                    (default %APPDATA%/SpaceEngineers2/Vesper)
  SE2_VESPER_PLUGIN folder of the plugin DLLs the game loads (default: the release zip's folder, or
                    SE2Vesper/bin/Deploy in a source checkout)
"""

from __future__ import annotations

import os
import re
import sys
from pathlib import Path

STEAM_APP_ID = "1133870"
INSTALL_DIR_NAME = "SpaceEngineers2"


class NotFound(Exception):
    pass


def data_dir() -> Path:
    if os.environ.get("SE2_DATA_DIR"):
        return Path(os.environ["SE2_DATA_DIR"])
    if sys.platform == "win32" and os.environ.get("APPDATA"):
        return Path(os.environ["APPDATA"]) / "SpaceEngineers2"
    # Proton/Wine prefixes on Linux
    compat = Path.home() / ".steam/steam/steamapps/compatdata" / STEAM_APP_ID / "pfx/drive_c/users/steamuser/AppData/Roaming/SpaceEngineers2"
    return compat


def blueprints_dir() -> Path:
    return data_dir() / "AppData" / "Blueprints"


def saves_dir() -> Path:
    return data_dir() / "AppData" / "SaveGames"


def _steam_roots() -> list[Path]:
    roots: list[Path] = []
    if sys.platform == "win32":
        try:
            import winreg

            for hive, key in ((winreg.HKEY_CURRENT_USER, r"Software\Valve\Steam"),
                              (winreg.HKEY_LOCAL_MACHINE, r"SOFTWARE\WOW6432Node\Valve\Steam")):
                try:
                    with winreg.OpenKey(hive, key) as k:
                        for name in ("SteamPath", "InstallPath"):
                            try:
                                roots.append(Path(winreg.QueryValueEx(k, name)[0]))
                            except OSError:
                                pass
                except OSError:
                    pass
        except ImportError:
            pass
        roots.append(Path(r"C:\Program Files (x86)\Steam"))
    else:
        roots += [Path.home() / ".steam/steam", Path.home() / ".local/share/Steam"]
    return roots


def _library_folders(steam_root: Path) -> list[Path]:
    libs = [steam_root]
    vdf = steam_root / "steamapps" / "libraryfolders.vdf"
    try:
        text = vdf.read_text(encoding="utf-8", errors="replace")
    except OSError:
        return libs
    for m in re.finditer(r'"path"\s+"([^"]+)"', text):
        libs.append(Path(m.group(1).replace("\\\\", "\\")))
    return libs


def install_dir() -> Path:
    if os.environ.get("SE2_INSTALL_DIR"):
        p = Path(os.environ["SE2_INSTALL_DIR"])
        if (p / "GameData").is_dir():
            return p
        raise NotFound(f"SE2_INSTALL_DIR={p} does not look like a Space Engineers 2 install (no GameData/)")
    seen = set()
    for root in _steam_roots():
        for lib in _library_folders(root):
            cand = lib / "steamapps" / "common" / INSTALL_DIR_NAME
            if cand in seen:
                continue
            seen.add(cand)
            if (cand / "GameData").is_dir():
                return cand
    raise NotFound("Space Engineers 2 install not found; set SE2_INSTALL_DIR")


def content_dir(install: Path | None = None) -> Path:
    return (install or install_dir()) / "GameData" / "Vanilla" / "Content"


def cache_dir() -> Path:
    if os.environ.get("SE2_VESPER_CACHE"):
        p = Path(os.environ["SE2_VESPER_CACHE"])
    elif sys.platform == "win32" and os.environ.get("LOCALAPPDATA"):
        p = Path(os.environ["LOCALAPPDATA"]) / "se2-vesper" / "cache"
    else:
        p = Path(os.environ.get("XDG_CACHE_HOME", Path.home() / ".cache")) / "se2-vesper"
    p.mkdir(parents=True, exist_ok=True)
    return p


def link_dir() -> Path:
    """The running plugin's folder: its logs (``Vesper_<time>_<pid>.log``), ``status.json``, ``features.json`` and the
    switches it reads at game start (``disabled``, ``autoload``, ``no-holo-block``).

    ``%APPDATA%/SpaceEngineers2/Vesper``, where every PrototypeEngineers plugin logs (the plugin's
    ``Link/RuntimeDir.cs``), whatever folder the plugin DLLs are in; not ``SE2_DATA_DIR``, which may point at a copy
    of the saves. Writes from Microsoft Store Python land in its private copy of AppData, where the game cannot see
    them: the release zip runs uv's own Python, and ``link.plugin`` checks before writing a switch.
    """
    if os.environ.get("SE2_VESPER_LINK"):
        return Path(os.environ["SE2_VESPER_LINK"])
    if sys.platform == "win32" and os.environ.get("APPDATA"):
        return Path(os.environ["APPDATA"]) / "SpaceEngineers2" / "Vesper"
    return data_dir() / "Vesper"
