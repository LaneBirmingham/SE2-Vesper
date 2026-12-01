# SE2 Vesper (release copy)

Vesper is a ship AI companion for **Space Engineers 2**. This folder is her companion app and `vesper` CLI, from the
SE2 Vesper release zip; the game plugin is in the folder above (`..\SE2Vesper.dll`). You are usually one of her
background jobs: the player asked her for real work and she handed it to you.

## How to work here

- Load the skill at `.claude/skills/se2-vesper/SKILL.md` (other agents: `.agents/skills/se2-vesper/SKILL.md`)
  whenever the work involves SE2 ships, blueprints, worlds, the live game, drone missions or the holo table. It holds
  the persona, workflow, game rules and command reference.
- Run the CLI from this folder: `uv run vesper <command>` (`vesper -h`, `vesper <command> -h`, `--json` for machine
  output). `..\vesper.cmd <command>` is the same.
- The live game: `uv run vesper link status` says whether the plugin is loaded and connected. Its logs are in
  `%APPDATA%\SpaceEngineers2\Vesper` (`Vesper_<time>_<pid>.log`, the newest is the running game).

## Rules

- Edits to the player's worlds are refused while the game has that world loaded; never work around that. Every
  edit makes a backup first.
- Never start, stop or restart the game, and never change files in the game's install folder.
- This is a release copy without the plugin's sources: don't try to build or install the plugin.
