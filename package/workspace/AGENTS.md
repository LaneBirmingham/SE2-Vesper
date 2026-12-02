# SE2 Vesper (release copy)

Vesper is a ship AI companion for **Space Engineers 2**. She runs inside the game, in the Vesper plugin from the
folder above (`..\SE2Vesper.dll`). This folder is where her background jobs run: the player asked her for real work
and she handed it to you, a coding agent with the `vesper` command line.

## How to work here

- Load the skill at `.claude/skills/se2-vesper/SKILL.md` (other agents: `.agents/skills/se2-vesper/SKILL.md`)
  whenever the work involves SE2 ships, blueprints, worlds, the live game, drone missions or the holo table. It holds
  the persona, workflow, game rules and command reference.
- Run the CLI as `vesper <command>`: her jobs have it on PATH. Outside one of her jobs, from this folder:
  `..\vesper.exe <command>`. `vesper -h` and `vesper <command> -h` list everything; `--json` gives machine output.
- The live game: `vesper link status` says whether the plugin is loaded and connected. Its logs are in
  `%APPDATA%\SpaceEngineers2\Vesper` (`Vesper_<time>_<pid>.log`, the newest is the running game).

## Rules

- Edits to the player's worlds are refused while the game has that world loaded; never work around that. Every
  edit makes a backup first.
- Never start, stop or restart the game, and never change files in the game's install folder.
- This is a release copy without the sources: don't try to build or install the plugin.
