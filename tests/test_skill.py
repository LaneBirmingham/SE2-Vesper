"""The agent skill: packaged source, repo copies in sync, installer."""
from pathlib import Path

from se2_vesper.cli import install_skill

ROOT = Path(__file__).resolve().parents[1]
SRC = ROOT / "src" / "se2_vesper" / "skill"


def files(d: Path) -> dict[str, bytes]:
    return {str(p.relative_to(d)): p.read_bytes() for p in sorted(d.rglob("*")) if p.is_file()}


def test_skill_frontmatter():
    text = (SRC / "SKILL.md").read_text(encoding="utf-8")
    assert text.startswith("---\nname: se2-vesper\ndescription: ")
    for ref in ("references/layouts.md", "references/internals.md", "references/live-missions.md"):
        assert ref in text and (SRC / ref).exists()


def test_repo_copies_in_sync():
    """Run `uv run vesper install-skill --project` after editing src/se2_vesper/skill."""
    for copy in (ROOT / ".claude" / "skills" / "se2-vesper", ROOT / ".agents" / "skills" / "se2-vesper"):
        assert files(copy) == files(SRC), f"{copy} is stale"


def test_install_writes_command_note(tmp_path):
    dest = install_skill(tmp_path, "On this machine run it as: `x`")
    text = (dest / "SKILL.md").read_text(encoding="utf-8")
    assert "On this machine run it as: `x`" in text and "<!-- vesper-command -->" not in text
