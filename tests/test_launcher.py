import os
import time

from se2_vesper.link import launcher


def test_launcher_sources_are_found():
    src = launcher.source_dir()
    assert src is not None and (src / "src" / "SE2Launcher.Core").is_dir()


def test_needs_publish_follows_source_times(tmp_path):
    src = tmp_path / "launcher"
    cs = src / "src" / "App" / "A.cs"
    cs.parent.mkdir(parents=True)
    cs.write_text("x")
    assert launcher.needs_publish(src)  # nothing published yet

    exe = launcher.dist_dir(src) / launcher.EXE
    exe.parent.mkdir()
    exe.write_text("x")
    later = time.time() + 10
    os.utime(exe, (later, later))
    assert not launcher.needs_publish(src)

    (src / "src" / "App" / "bin").mkdir()
    (src / "src" / "App" / "bin" / "B.cs").write_text("build output is ignored")
    os.utime(src / "src" / "App" / "bin" / "B.cs", (later + 10, later + 10))
    assert not launcher.needs_publish(src)

    os.utime(cs, (later + 10, later + 10))
    assert launcher.needs_publish(src)
