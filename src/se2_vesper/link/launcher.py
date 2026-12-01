"""The SE2 Launcher desktop app (``launcher/`` in a source checkout).

It starts the game through Steam with the chosen plugins on the game's own ``-plugins:`` launch argument (Vesper Link
plus VBind's Kontrol adapter), so nothing in the game folder changes. ``vesper launcher`` publishes it to
``launcher/dist`` when the sources are newer than the last publish, then opens it.
"""

from __future__ import annotations

import shutil
import subprocess
import sys
from pathlib import Path

from .plugin import PluginError

EXE = "SE2Launcher.exe"


def source_dir() -> Path | None:
    root = Path(__file__).resolve().parents[3]
    d = root / "launcher"
    return d if (d / "SE2Launcher.slnx").exists() else None


def dist_dir(src: Path) -> Path:
    return src / "dist"


def _newest_source(src: Path) -> float:
    newest = 0.0
    for p in (src / "src").rglob("*"):
        if p.suffix in (".cs", ".xaml", ".csproj", ".manifest", ".ico") and "bin" not in p.parts and "obj" not in p.parts:
            newest = max(newest, p.stat().st_mtime)
    props = src / "Directory.Build.props"
    return max(newest, props.stat().st_mtime) if props.exists() else newest


def needs_publish(src: Path) -> bool:
    exe = dist_dir(src) / EXE
    return not exe.exists() or exe.stat().st_mtime < _newest_source(src)


def publish(log=print) -> Path:
    src = source_dir()
    if src is None:
        raise PluginError("the launcher needs a source checkout of SE2-Vesper (launcher/SE2Launcher.slnx)")
    if shutil.which("dotnet") is None:
        raise PluginError("the .NET SDK (9 or newer) is needed to build the launcher: https://dotnet.microsoft.com/download")
    out = dist_dir(src)
    cmd = ["dotnet", "publish", str(src / "src" / "SE2Launcher" / "SE2Launcher.csproj"), "-c", "Release", "-o", str(out),
           "-nologo", "-v", "q"]
    log("publishing: " + " ".join(cmd))
    r = subprocess.run(cmd, capture_output=True, text=True)
    if r.returncode != 0:
        tail = "\n".join((r.stdout + r.stderr).strip().splitlines()[-30:])
        if "being used by another process" in tail:
            raise PluginError("the launcher is open: close it, then run this again")
        raise PluginError(f"launcher build failed:\n{tail}")
    exe = out / EXE
    exe.touch()  # newer than every source, so the next run skips the publish
    return exe


def cmd_launcher(args, out) -> None:
    src = source_dir()
    if src is None:
        raise PluginError("the launcher needs a source checkout of SE2-Vesper (launcher/SE2Launcher.slnx)")
    exe = dist_dir(src) / EXE
    built = False
    if args.rebuild or needs_publish(src):
        exe = publish(log=lambda m: print(m, file=sys.stderr))
        built = True
    if args.build_only:
        out.emit({"exe": str(exe), "built": built}, f"{'built' if built else 'up to date'}: {exe}")
        return
    flags = getattr(subprocess, "DETACHED_PROCESS", 0) | getattr(subprocess, "CREATE_NEW_PROCESS_GROUP", 0)
    subprocess.Popen([str(exe)], cwd=str(exe.parent), creationflags=flags, close_fds=True)
    out.emit({"exe": str(exe), "built": built, "opened": True}, f"opened {exe}")
