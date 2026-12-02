# SE2 Launcher

A small desktop app that starts Space Engineers 2 with the game plugins you choose:

- **Vesper** (this repo's `SE2Vesper/`, with Vesper herself inside it), built and deployed to `SE2Vesper/bin/Deploy`
  by `.\vesper.cmd link install` (or `SE2Vesper/run-game.ps1`). The release zip does not need the launcher: its
  `launch.cmd` does the same for Vesper.
- **VBind controllers**: the Kontrol adapter that VBind installs into `Game2/` for its Space Engineers 2 integration.

Open it with `.\vesper.cmd launcher` (publishes to `launcher/dist/SE2Launcher.exe` first when the sources changed),
or from a Start menu shortcut pointing at that exe.

<img src="images/launcher.png" alt="The SE2 Launcher, drawn with --render --sample" width="480">

`SE2Launcher.exe --render out.png --sample` draws that window (with made-up states) without opening it.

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
  even when switched off here. "Remove from game config" runs `vesper.cmd link disable`.
- A Vesper deploy without her DLLs (`Vesper.Companion.dll`, NAudio, sherpa-onnx...): the plugin loads, she stays off.
- Steam launch options for the game that set `-plugins:` too: the game uses only the first one.
- The Kontrol adapter installed for an older game build, or not in the integration's `tested_builds`.

## What it shows

- Each plugin: installed or not, version, newer build ready (the plugin's build output newer than the deployed copy),
  kill switch, VBind running and its active profile.
- While the game runs, live status from inside the game: Vesper Link's `status.json` (world, running missions; only
  trusted when its `pid` is alive) and the adapter's status channel (shared memory named in VBind's
  `integration.json`).
- Vesper herself: while she is up in the game, "Her settings page" opens it (the URL in `settings_page.json` in her
  data folder, `~/.se2-vesper` or `SE2_VESPER_HOME`, trusted only while its `pid` is alive and only for a page on
  127.0.0.1). A companion running outside the game (`vesper companion run`, its pid in `companion.pid`) is pointed
  out: she stays off in game while it runs.
- Actions: Build / Update / Rebuild (`vesper.cmd link install --no-enable` in this checkout: builds vesper.exe if
  needed, builds the plugin with dotnet, deploys it with her DLLs and the holo block, and removes the pre-0.2
  install), Install adapter (`vbind integration install`), Start VBind. Launching starts VBind first when its plugin
  is on. Vesper needs nothing started next to the game: she runs inside the plugin.

Switch positions are saved in `%LOCALAPPDATA%\SE2Launcher\settings.json`.

## Code

```
launcher/src/SE2Launcher.Core/   Steam and game discovery (Vdf, Steam, GameInstall), plugin checks
                                 (Plugins/VesperLinkPlugin, Plugins/VBindPlugin), LaunchPlan, settings.
launcher/src/SE2Launcher/        WPF view: Theme.xaml, MainWindow.xaml, ViewModels.cs.
launcher/tests/SE2Launcher.Tests xunit against a fake PC (FakeMachine + a temp Steam library).
```

`dotnet test launcher\SE2Launcher.slnx` runs the tests. Every read of the PC goes through `IMachine`, so the tests
never touch the real Steam, game or VBind. To check the look without opening a window: `SE2Launcher.exe --render
out.png` (real, read-only checks) or `--render out.png --sample` (made-up running-game states).
