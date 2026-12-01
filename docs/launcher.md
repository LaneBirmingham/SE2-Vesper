# SE2 Launcher

A small desktop app that starts Space Engineers 2 with the game plugins you choose:

- **Vesper** (this repo's `SE2Vesper/`), built and deployed to `SE2Vesper/bin/Deploy` by `vesper link install` (or
  `SE2Vesper/run-game.ps1`). The release zip does not need the launcher: its `launch.cmd` does the same for Vesper.
- **VBind controllers**: the Kontrol adapter that VBind installs into `Game2/` for its Space Engineers 2 integration.

Open it with `uv run vesper launcher` (publishes to `launcher/dist/SE2Launcher.exe` first when the sources changed),
or from the Start menu shortcut pointing at that exe.

## How it loads plugins

`Keen.VRage.Core.Plugins.PluginHost` loads plugins from two places: `DEV_PLUGINS` in
`Game2/SpaceEngineers2.runtimeconfig.json`, and the first `-plugins:` launch argument, split on `;`
(`LoadPluginsFromArgs`). The launcher uses only the second:

```
steam.exe -applaunch 1133870 -plugins:<repo>\SE2Vesper\bin\Deploy\SE2Vesper.Loader.dll;<SE2>\Game2\Kontrol.Adapters.SpaceEngineers2.dll
```

Nothing in the game folder changes, so starting the game from Steam as usual runs it without plugins. Both plugins
ship Harmony 2.4.2 (the same build), and they patch different game methods.

Things it warns about:

- Vesper also listed in `DEV_PLUGINS` (from `vesper link enable`, or the pre-0.2 `VesperLink.dll`): it then loads
  even when switched off here.
  "Remove from game config" runs `vesper link disable`.
- Steam launch options for the game that set `-plugins:` too: the game uses only the first one.
- The Kontrol adapter installed for an older game build, or not in the integration's `tested_builds`.

## What it shows

- Each plugin: installed or not, version, newer build ready (Vesper Link build output newer than the installed copy),
  kill switch, VBind running and its active profile.
- While the game runs, live status from inside the game: Vesper Link's `status.json` (world, running missions; only
  trusted when its `pid` is alive) and the adapter's status channel (shared memory named in VBind's
  `integration.json`).
- Actions: Build / Update / Rebuild (`uv run vesper link install --no-enable` in this checkout; it also removes the
  pre-0.2 install), Install adapter
  (`vbind integration install`), Start VBind, Start Vesper. Launching starts VBind first when its plugin is on, and
  the Vesper companion (`uv run vesper companion run`, in its own console window) when Vesper Link is on and she is
  not running yet. The companion writes its pid to `~/.se2-vesper/companion.pid` (or `SE2_VESPER_HOME`); that file
  is how the launcher knows she is up, and it stops a second companion from starting.

Switch positions are saved in `%LOCALAPPDATA%\SE2Launcher\settings.json`.

## Code

```
launcher/src/SE2Launcher.Core/   Steam and game discovery (Vdf, Steam, GameInstall), plugin checks
                                 (Plugins/VesperLinkPlugin, Plugins/VBindPlugin), LaunchPlan, settings.
launcher/src/SE2Launcher/        WPF view: Theme.xaml, MainWindow.xaml, ViewModels.cs.
launcher/tests/SE2Launcher.Tests xunit against a fake PC (FakeMachine + a temp Steam library).
```

Every read of the PC goes through `IMachine`, so the tests never touch the real Steam, game or VBind. To check the
look without opening a window: `SE2Launcher.exe --render out.png` (real, read-only checks) or `--render out.png
--sample` (made-up running-game states).
