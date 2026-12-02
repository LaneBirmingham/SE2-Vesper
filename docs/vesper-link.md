# Vesper Link (game plugin)

Vesper Link runs inside Space Engineers 2 and connects the game to `vesper` (and so to the coding agent) and to
Vesper herself, who runs inside the same plugin (`docs/companion.md`). It reads the live world and flies autonomous
drone missions on the game's simulation thread. Missions are tested offline against a simulator and flown in game
(the README's showcase); the "Unknowns to verify in game" below are notes from the first cut.

## Pieces

The plugin is laid out like the PrototypeEngineers prototypes (Keen's skill and SE2 Prototype Hub: one project, game
code only in `Game/`, the shared `SE2Core/`, features that switch off on their own after a game update).

```
SE2Vesper/
  SE2Vesper.slnx
  SE2Vesper.csproj      the plugin (SE2Vesper.dll); Game2Dir.targets finds the game through Steam (Game2Dir.local.props)
  VesperPlugin.cs       entry (IPlugin): logs, registers the holo block's content project, then a 1 s pump installs
                        the features once the engine is up and starts the link (Game/VesperLink.cs)
  PluginKeys.cs         rebindable keys: keybinds.json (the Prototype Hub's file) or keys.json next to the DLL
  Game/                 the only code that touches the game: Hooks.cs (the features), VesperLink.cs (the running link,
                        the tick postfix), the game's entities behind IGameApi/IDrone/IWorld, HoloRender, VesperHud
  Flight/ Holo/ Hud/ Link/ Math/ Missions/ Planning/ Ships/
                        game independent: math, flight controller, planners, mission spec + runner, link host, pipe
  Hosting/              Vesper herself in the plugin: GameCompanion (start, switches, stop), InProcessLink
  SE2Core/              vendored from the skill (Log, Feature, Bind, References, Compat...); never edit
  Loader/               SE2Vesper.Loader.dll: what the game loads (see Load path)
  content/VesperHolo/   the Vesper Holo Table block
  tests/SE2Vesper.Tests/  xunit: compiles the logic folders, flies against Sim/ (a ship model from the game's code)
  tools/LoadCheck/      offline load check; tools/find-game.ps1 (the skill's)
  run-game.ps1, deploy.cmd   build, deploy to bin/Deploy, launch (the prototype dev loop)
src/Vesper.Core/Link/    the pipe client (LinkClient) and build/deploy/enable (Plugin); the `vesper link|live|mission|
                         holo|launcher` commands are in src/Vesper.Cli/Commands/.
package/, package.ps1    the release zip (plugin with Vesper inside, vesper.exe, her jobs' workspace), see the README.
launcher/                 SE2 Launcher (WPF): starts the game with chosen plugins on -plugins:, see docs/launcher.md.
```

Features (`Game/Hooks.cs`, SE2Core's `Feature`): "Vesper Link (world, missions, pipe)" (the world tick postfix, the
binding self-check: every binding method JIT-compiled against the running game), "Holo tables" (the UI3D render
hooks), "Vesper HUD" (the in-game UI session hooks), "Vesper chat line (typing in game)" (the game window's
procedure in SharpDX's `MessageFilterHook` and the DirectInput keyboard's update: her chat line takes the keys while
open), "Clean stop at exit" (`VRageCore.Dispose`: the game never disposes its plugins, and with Harmony loaded its
crash reporter ends the process at exit before `ProcessExit`) and "Test autoload". Each is checked completely before anything
is patched and logged ON or OFF with the reason; the others need the link. A game update that removed something
turns off the feature that needed it, and `link.status` reports each feature's state (`bindings`).

Load path: `PluginHost` (VRage.Core) loads the first `-plugins:` launch argument (`launch.cmd`, `run-game.ps1`, the
SE2 Launcher, the Prototype Hub) and `DEV_PLUGINS` in `Game2/SpaceEngineers2.runtimeconfig.json`; it calls
`GetTypes()` and the constructor without a try/catch, so an exception there stops the game. The entry is therefore
`SE2Vesper.Loader.dll`, which references only `IPlugin`/`PluginHost`: it checks the kill switch (`disabled` in the
runtime folder), loads `SE2Vesper.dll` and creates `SE2Vesper.VesperPlugin` inside a try/catch, and writes failures
to `loader.log`. A game update that breaks a type Vesper derives from (the HUD screen's base classes) means "Vesper
off", never "game crashes". Loading `SE2Vesper.dll` directly works too, without that guard.

Runtime folder: `%APPDATA%\SpaceEngineers2\Vesper` (`SE2_VESPER_LINK` overrides), wherever the DLLs are: the
plugin's log, one per game process (`Vesper_<time>_<pid>.log`, SE2Core's `Log`; the newest 20 are kept),
`status.json`, `features.json`, `loader.log`, `Vesper.url` (her settings page while she runs), and the switches read
at game start (`disabled`, `autoload`, `no-holo-block`, `no-companion`).
Threads: the pipe server runs on thread pool threads. Requests that touch the game are queued; a Harmony postfix on
`Keen.Game2.InProcessServerWorldTickComponent.TickServerInternal` (the in-process server's world tick, single
player) drains the queue (at most 16 requests or 4 ms per tick), ticks the missions and refreshes `status.json`.
A circuit breaker disables the hook after repeated exceptions.

Vesper herself (the companion, `src/Vesper.Companion`) runs inside the plugin once the link is up (`Hosting/`,
see docs/companion.md "Inside the game"). She talks to the link in process (`InProcessLink`: the same methods and JSON
as the pipe, straight into `LinkHost.Handle`), on her own threads: never the game thread. Her DLLs (Vesper.Companion,
Vesper.Voice, Vesper.Core, NAudio, sherpa-onnx and its natives) deploy next to SE2Vesper.dll; anything wrong with them
leaves her off with "the companion is off this session: <why>" in the log, and the link runs on.

## Protocol

Named pipe `\\.\pipe\se2-vesper-link`, current Windows user only, one JSON object per line each way:
`{"id": 1, "method": "...", "params": {...}}` -> `{"id": 1, "ok": true, "result": ...}` | `{"id": 1, "ok": false, "error": "..."}`.
Vectors are `[x, y, z]` (world meters), names are snake_case.

| method | params | result |
| --- | --- | --- |
| `link.ping`, `link.status` | | version, world loaded, simulating, bindings, recent missions |
| `events.wait` | `since` (-1 = from now), `timeout` s | events after `since` (long poll) |
| `world.info` | | world name, time, player position, player grid |
| `grids.list` | `near` (vector, grid, "player"), `radius`, `include_static`, `limit` | grids with distance |
| `grid.info` | `grid` | ship state, connectors, ore detectors |
| `asteroids.list` | `near`, `radius`, `limit` | voxel bodies with bounding spheres |
| `ore.detect` | `grid`, `seconds` | the grid's detector hits (keeps scanning for `seconds`) |
| `marker.add` | `name`, `position`, `description` | |
| `drone.stop` | `grid` | aborts the grid's missions, releases controls |
| `mission.check` | `spec` | plan, distance, time, errors, warnings (dry run) |
| `mission.start` | `spec`, or `proposed: true` (the plans checks put on the holo tables: all, or one with `drone`) | mission status (checks first); for `proposed`: `missions` started and `errors` for the ones that did not |
| `mission.status` / `.abort` / `.events` / `.finds` | `id` (default: running or latest), `return_home`, `since` | |
| `mission.resume` | `id` (default: the paused one) | continue after a pilot pause: fly back to where they took over, then on |
| `hud.set` / `hud.status` | `state` (the whole HUD, see `docs/companion.md`) | Vesper's in-game HUD (no game thread needed) |
| `blocks.near` | `near` (default: player), `radius`, `limit` | blocks nearest first (name, type, grid, table?) |
| `holo.status` | | tables, what they show, proposals, focus, style, render stats |
| `holo.attach` / `.detach` | `block` (name/id; default: nearest Table), `radius` | a block made a holo table until reload |
| `holo.focus` | `target` (asteroid, grid, "range" for the whole scan range, "auto") or `position`, `radius` | the fixed view |
| `holo.clear` | `drone` (default: all) | takes proposals down; `count` cleared |
| `holo.style` | `width`, `opacity`, `flicker`, `label_scale`, `labels`, `scan`, `scan_period`, `radius`, `lift`, `xray`, `reset` | the style |

Knowledge (`Knowledge`, `KnownWorld`): the holo tables are Vesper's sensors. Asteroids are known within 20 km of
a table (`Knowledge.ScanRange`) and stay charted once scanned (for the session); planets, static grids, grids whose
working antenna (`IGameApi.Antennas`, the game's `AntennaComponent` with `MaxBroadcastRange`, 10 km) reaches the
player or a table, and own grids (the player's, the tables', drones in flight) are known anywhere. Missions plan and
fly against the `KnownWorld` (obstacles filtered by that; raycasts pass through: a drone's look-ahead is its own
sensor). `asteroids.list` and `grids.list` answer only what is known, with `known_by` (`include_unknown: true` for the
true world, for debugging). There is no distance limit: `mission.check` warns per step about the meters flown
through uncharted space (outside every table's scan, now and earlier) and reports `scan` (the table nearest the ship)
and `uncharted` (m). Without a table it warns that nothing is scanned.

`mission.check` also puts its plan on the holo tables as a proposal (`preview: false` to skip). Proposals are kept
one per drone: a new check for a drone replaces its plan, other drones' plans stay, so several ships can be planned
(by parallel jobs) and flown on one go. The table titles them "PROPOSED: 2 PLANS" and lists each on its screen.

Requests time out after 5 s when the game does not tick (main menu, loading). While paused requests are answered
and missions wait.

## Speed limits

- The game's top speed for grids is `PhysicsSessionConfiguration.MaximumSpeedLinear`: 300 m/s in vanilla
  (`GameData/Vanilla/Content/System/Configurations/PhysicsSessionConfiguration.def`; the class default of 100 is
  replaced by that file). `world.info` and `grid.info` report it as `max_speed`; `IWorld.MaxSpeed` caps every step's
  speed (`MissionContext.CruiseSpeed`), and the check warns when `limits.max_speed` asks for more.
- The cockpit speed limiter: `GridSpeedLimitComponent` (per grid, `SpeedLimit` 20 m/s and `SpeedLimitEnabled` by
  default, active with a cockpit and no boost) puts `SoftSpeedLimitData` on the grid; `ThrustComponent.ComputeThrust`
  trims input thrust above that speed while dampeners are on. `GameDrone.Command` takes the data off while it flies
  (every tick: the component sets it again on changes) and `Release` puts it back. `ShipState.SpeedLimit` reports
  it; the check says when a mission lifts it.

## Performance

`link.status` returns `perf`: per section (`tick`, `tick.game`, `tick.missions`, `tick.holo`, `request.<method>`,
`hud.frame`, `holo.frame`) the calls, average, worst and spikes over 2 and 8 ms in the last 10 s window
(`PerfMeter`). `vesper link status` prints them. HUD animation moves only render transforms (no layout per frame).

It also returns `pace`: the game's own rhythm, beat by beat. `frame` is the HUD view model's per-frame `Update`
(the game's UI frame), `tick` the world tick: beats per second, average and longest gap, and hitches (gaps over 50
and 100 ms) in the last window; gaps of a second or more (menus, loading, Alt+Tab) are skipped.

`link.features {"holo": bool, "hud": bool}` switches parts off and on live (`LinkFeatures`): holo off skips the
holo tick (discovery, scans, composing) and empties the board, so the render hook draws nothing; HUD off makes
`HudHost.Current` hidden whatever the companion sends. The link, requests and flying missions stay on. The switches
are kept in `features.json` in the runtime folder and returned by `link.status` as `features`.

`vesper perf [on|off] [holo|hud|voice]` drives them together with the companion's `paused` setting and prints the
pace, Vesper's own cost and the companion's CPU (`--watch`: every 10 s). In game, `/off` and `/on` typed on the chat
line do the same.

## Testing aid: autoload

`vesper link autoload` writes `autoload` in the runtime folder; the next time the main menu opens the plugin presses Continue
(the world in `EngineOptions/GameOptions` `LatestGame`) and deletes the file. Point `LatestGame` at a copy of a world
to test without touching the player's saves.

## Checking a build without the game

`vesper link check` (or `dotnet run --project SE2Vesper/tools/LoadCheck -- <plugin dir> <Game2 dir>`) loads the plugin
the way `PluginHost` does but without starting the game: the loader's `GetTypes()` and constructor, then what the
pump does once the engine is up: every feature declared, checked (the binding self-check JIT-compiles every binding
method against the installed game's assemblies, so a game update that changed something we use shows up here) and
patched on the real methods, and the link started on its pipe; Vesper herself stays off there (her switch) but every
DLL she needs, the native speech libraries too, must load from the plugin's folder. `--built` checks a fresh build
instead of the deployed copy, `--dir` any folder (`package.ps1 -Test` runs it on the unzipped release). After a game
update the skill's `compat-check.ps1 -Project SE2Vesper` also reports, per feature, what
still passes as shipped and rebuilt. The same checks run at game start and leave a feature off (logged) when they
fail.

## Flying

The plugin flies a grid the way a pilot does: it writes `ControlData.Movement` (grid-local -1..1 per axis) and
`AngularControlData.TargetAngularVelocity` (grid-local rad/s) on the grid entity every tick, keeps `DampeningData`
(dampeners on) and removes `TargetControlData`, which would override the gyros. The game's own systems then do the
physics: `ThrustComponent.ComputeThrust` turns inputs into thrust, compensates gravity while dampeners are on and
brakes any axis whose input is zero (inputs under 0.001 count as zero); `GridGyroscopesComponent` chases the target
angular velocity within the gyro torque. The controller exploits that: it plans a braking-limited speed profile,
asks for the velocity change per axis, and leaves an axis at exactly zero once it should stop so the dampeners do
the precise stopping. A pilot in a seat always wins: the mission pauses and stops writing, and stays paused after
they leave until `mission.resume`, which flies a routed leg back to where they took over before carrying on.

Dampeners off (`"dampeners": false` per mission or step, `FlightTarget.Dampeners`, `FlightCommand.Dampeners`): the
plugin removes `DampeningData`. ComputeThrust then adds no inertia dampening and no gravity compensation (unless the
world sets `GameFeatureConfig.ThrustAlwaysDampensGravity`, false by default), and input thrust is plain
`input * available thrust` (the braking multiplier still applies against the motion). So the controller does both
itself: the velocity loop asks for `-gravity` on top of the velocity change, never drops small inputs (a zero input
simply coasts), and a hold is an active brake to zero velocity. A dampeners-off stop arrives below 0.1 m/s, since
whatever is left drifts on. `end_speed` (goto, path) raises the braking profile to `sqrt(v_end^2 + 2 a d)`, plans the
curve's last sample at `v_end` and, on arrival, keeps flying along the last leg (or the curve's end tangent; the aim
point is carried straight past the end). `IDrone.Release(dampeners)`: a mission that completes on a dampeners-off
step releases with zero input and dampeners off, so it coasts; everything else releases with dampeners on. Steps
that need precision (undock, dock, survey, scan) and safety returns (low resources, `on_failure: "return"`) always
fly with dampeners on, and a raycast hit always brakes with them on.

Continuous flight (`path`, `orbit` steps, `Planning/Curve.cs`, `Missions/CurveSteps.cs`): the route is a smooth curve
(centripetal Catmull-Rom through the points, or a generated orbit whose plane turns every loop) sampled every 2.5 m,
with a speed limit per sample: `sqrt(a_lat / curvature)` with half the ship's sideways thrust (forward thrust when the
nose faces the orbit center), and a backward pass so it brakes in time for tight parts and the end. The follower
aims at a point `15 + 1.2 v` meters ahead on the curve and asks for that velocity, so the ship never stops at the
points. The curve is checked against every obstacle sphere before flying and raycast ahead in flight.

Collision avoidance: routes go round the bounding spheres of asteroids and grids (inflated by drone radius plus
`safe_distance`), entering an obstacle only along an approach line (a dock's connector axis, or radially to a survey
point). In flight a raycast along the velocity (stopping distance plus margin) stops the drone and re-routes around
what it hit. Survey legs between waypoints are checked with five parallel raycasts across the drone's width and
lifted until clear.

Survey pattern: rings of latitude around a pole pointing at the drone, flown as a snake. Ring spacing comes from the
surface patch the detector reaches from `standoff` height (`acos((rs^2 + R^2 - D^2) / (2 rs R))` with D = 90% of
the range), so neighbouring patches overlap. The surface radius is measured with a raycast from the approach point,
and at each waypoint the drone raycasts down and moves to the standoff height before dwelling.

## Holo tables

A stylized hologram of the space around a table, with mission plans on it (`SE2Vesper/Holo/`,
`SE2Vesper/Game/HoloRender.cs`).

- Which tables: the **Vesper Holo Table 2.5 m** block (a Table250 clone added by the plugin, see
  `tools/HoloBlock/README.md`) is a table and emitter in one. Vanilla tables have no name, so otherwise the emitter is
  any nameable block with "holo" in its name (an LCD on or next to a `Table250` block), or any block made one with
  `holo.attach` (kept in memory until the world reloads).
  With a Table within 3 m the hologram stands on the table top in the table's frame; otherwise on top of the emitter,
  upright in the grid's frame. An LCD emitter gets the status board as markdown on its first surface
  (`LcdMultiPanelComponent.SetSurfaceText`, server side, so it syncs and saves).
- Simulation thread (`HoloHost`, 5 Hz): finds the tables every 2 s, fits the view (the own ship, the proposals, the
  running missions; rounded to 1/1.5/2/3/5/7.5 x 10^n m so it does not breathe), and composes a `HoloScene` per table:
  asteroids as noisy icosphere rocks, grids as voxel crease wireframes of their blocks (`GridModel`: block AABBs
  rasterized to at most 32 voxels per axis, edges where the surface turns, collinear runs merged), plan legs, survey
  arcs, trails, ore finds, frame (emitter rings, beams, glass) and titles. The scene is published as an immutable
  `HoloBoard`.
- Scan range on the map: where its edge crosses the view, a faint sphere 20 km around the table (globe lines
  plus a brighter equator, "SCAN RANGE 20 KM"). Only what Vesper knows is drawn; rocks charted earlier but out of
  every table's scan now are dimmed. Zoomed out to it (FOCUS's
  third step, `holo.focus range`), small far rocks and grids merge per hologram cell (3.5% of its radius) into one
  marker sized by count ("5 GRIDS"), so a busy 40 km field stays readable and inside the line budget. The nearest
  40 grids get models, up to 400 more are markers.
- Render thread (`HoloRender`): a postfix on `UI3DSessionComponent.UpdateTransform` (fallback: prefix on `Draw`)
  draws every frame with the game's in-world UI renderer (`DrawLine` quads at constant screen thickness, `AddText`),
  which is on in release builds; the global debug draw is not (`GlobalDebugSettings.EnabledDebugDraw` is false).
  Client and server are separate scenes even in single player, so the table's grid is looked up again in the client
  scene (same name, nearest) and the hologram is placed on it every frame: no lag on a moving ship. Layers: the map
  is world aligned (a scale copy of the surroundings), the own ship model uses the grid's live orientation, the frame
  and titles the table's. Dash flow, flicker and the scan ring are computed per frame from the scene.
- Text from `AddText` has a constant screen size; labels are scaled by camera distance (`_tanFov`, `_resolutionY`
  of the UI3D component) and dropped when they would be unreadably small.
- In-game controls (`HoloControls` in Core, `HoloInput` in Game): within 7 m of a table a strip of holographic
  buttons lies at its near edge, facing the viewer (fixed size, kept an arm's length away): ZOOM -/+, SIZE -/+,
  LOWER/RAISE, FOCUS (own ship close up / auto), LABELS, and GO/CLEAR while a plan is proposed. Aim with the
  crosshair (the camera ray, from `UI3DSessionComponent._renderContracts` camera settings) and press Insert;
  PageUp/PageDown zoom while the panel shows. None of the three keys is bound by the game; keys count only while the
  game window is in front. Presses queue to the simulation thread (`HoloHost.Press`), apply on the next tick with an
  immediate recompose, and show a short toast over the panel. GO runs every proposed plan like `mission.start
  proposed: true`; CLEAR takes them all down. Zoom divides the fitted view radius (1/32x to 512x); the style changes are the same as `holo.style`.
- Failures stay contained: the render hooks are installed and JIT-checked separately (`holo_render` in the
  bindings; the link stays on without them), compose errors are logged once, a frame that keeps failing turns the
  drawing off for the session.

Verified in game (4.0.0.3169) on a station catwalk with `holo.attach`: rings, beams, rocks, grid models, labels,
proposal route and titles render and follow distance. Also verified: the Vesper Holo Table placed from the build
menu (found after a reload without naming, 1.5 m hologram), its panel, Insert on an aimed button and PageUp zoom. Not yet seen in game: a real Table block's frame (its +Y is
assumed up), an LCD emitter's status board, a ship-mounted table in flight, a running mission's trail.

## Safety rules

- Never fight the player: piloted drone = pause (or abort). Never take the ship back by surprise: a paused mission
  waits for an explicit `mission.resume`.
- Low battery/hydrogen, time limit, leaving `max_range` (when the spec sets one): return home and dock (or stop,
  per spec).
- A failed step holds position by default; nothing flies on after an unexpected failure unless the spec says
  `on_failure: "return"`.
- World unload aborts every mission; the controls are released with dampeners on whenever a mission ends, except a
  mission that completes on a dampeners-off step (it coasts on, as planned; the check warns about the coast).
- Ore comes only from the drone's own detectors.

## Unknowns to verify in game

1. How far from the player a drone can fly. On the server every grid in the scene is simulated (GridMovementCollector
   sets `IsSimulated` at init, ThrustComponent is `[WhenSimulated]`), so the limit is streaming: a grid streamed out
   of the scene ends its mission with "the drone is gone".
2. Connector lock: does `RequestConnect` lock from "ready" range, and does the magnet pull complete the last
   centimeters; actual pivot positions vs the block center.
3. Raycast filter: does it see voxels and grids as expected; ignore-own-grid behaviour.
4. GPS markers added server side show up for the local player.
5. Ore detector subscription from code produces detections without the block's own UI toggle.
6. Gyro behaviour with `TargetAngularVelocity` far above what the gyros can do (the controller caps at 0.8 rad/s).
7. Dampeners off: removing `DampeningData` from code turns the ship's dampeners off as the cockpit toggle does (the
   cockpit HUD shows them off), no gravity compensation on that world (`ThrustAlwaysDampensGravity` false), and the
   ship keeps its velocity after `Release(dampeners: false)` (no SoftSpeedLimit or other system slowing it).

The plan for the first in-game session: a fresh creative test world (never a player's save), a small drone with a
connector and ore detector docked to a static base, an asteroid within 2 km; `vesper link status`, `live grid`,
`live ore`, a `goto` of 200 m, then the survey mission, watching `vesper mission watch`.
