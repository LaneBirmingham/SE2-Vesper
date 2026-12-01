# Live game and drone missions (Vesper Link)

Vesper Link is the SE2 Vesper game plugin (`SE2Vesper/` in the SE2-Vesper repo, `SE2Vesper.dll` in the release zip)
that runs inside Space Engineers 2. It gives `vesper` a live view of the running world and flies autonomous drone
missions on the game's simulation thread. You (the agent) plan and supervise; the plugin does the flying. You never
steer in real time.

## Setup (once, game closed)

- `vesper link status` says what is missing: plugin built, enabled, game running, link connected, mission states,
  and where its logs are (`%APPDATA%\SpaceEngineers2\Vesper`: `Vesper_<time>_<pid>.log`, the newest is the running
  game; `loader.log` when it did not load; `status.json`).
- The game loads `SE2Vesper.Loader.dll` from the first `-plugins:` launch argument: the release zip's `launch.cmd`,
  `SE2Vesper/run-game.ps1` in a checkout, the SE2 Launcher app (`vesper launcher`) or the SE2 Prototype Hub. Never open
  any of them or launch the game without asking.
- In a checkout, `vesper link install` builds the plugin against the installed game (needs the .NET 9+ SDK),
  deploys it to `SE2Vesper/bin/Deploy` and enables it in `DEV_PLUGINS` of `Game2/SpaceEngineers2.runtimeconfig.json`
  (backup kept next to it), so it loads however the game is started. **The game must be closed.** `--no-enable`
  deploys only. A game update or Steam "verify files" turns DEV_PLUGINS off again: `vesper link enable`. The release
  zip is prebuilt: nothing to install there.
- `vesper link check`: offline load check of the deployed plugin against the installed game (no game start). Run it
  after a game update. The plugin is made of features ("Vesper Link", "Holo tables", "Vesper HUD"): a game change
  turns off only the feature that needs what changed (logged, and listed under `bindings` in `vesper link status`),
  and a loader keeps the game's start safe.
- `vesper link disable` (or `--soft` for the kill switch file), `vesper link uninstall`.
- Single player only for now (the plugin hooks the in-process server).

## Reading the live game (world loaded)

- `vesper live world`: player position and the ship they sit in.
- `vesper live grids [--near "x y z"|<grid>] [--radius m] [--ships-only]`: ships and stations, nearest first.
- `vesper live grid <name|id>`: position, speed, mass, thrust per direction, gyro torque, battery/hydrogen/cargo,
  connectors (status, what they are locked to), ore detectors (range, working).
- `vesper live asteroids [--near ...]`: asteroids by surface distance (id, radius of the bounding sphere, center).
- `vesper live ore <grid> [--seconds 60]`: what the grid's ore detectors see right now. The first call starts the
  scan; ask again a few seconds later.
- `vesper live mark "<name>" x y z`: GPS marker. `vesper live stop <grid>`: emergency stop (aborts its missions,
  releases the controls, dampeners hold it).
- Errors like "no world is loaded" or "the game is not simulating" mean the main menu, a loading screen or the pause
  menu: tell the player, do not retry in a loop.

## Missions

A mission is a JSON spec (`vesper mission help` prints the format, `vesper mission example` an example). The
plugin validates it, plans it against the live world and flies it step by step:

- `undock`: unlock the connector, back straight out along its axis.
- `goto`: fly to a point, "home", an asteroid or a grid (`{"asteroid": "nearest", "distance": 300}`), routing around
  the bounding spheres of asteroids and grids and raycasting ahead; it stops and re-routes when something is in the
  way. It stops at the target: for flights that should keep their speed use `path` or `orbit`. `"face"` can hold the
  nose on something while flying: `[x,y,z]`, `{"asteroid": ..}`, `{"grid": ..}`.
- `path`: one smooth curve through `points`, flown without stopping at them (no point-to-point stops). The speed only
  drops where the curve is too tight for the ship's thrust, and to stop at the end. Lead-in is blended from the
  ship's current motion. The whole curve is checked against every known obstacle up front (the check fails with
  "too close" otherwise) and raycast ahead while flying; it stops when something is in the way.
- `orbit`: circle an asteroid (or `center` + `radius`) at `radius` from its center or `altitude` above it, `loops`
  times. `turn` turns the orbit plane by that many degrees every loop (each loop crosses the entry point on a new
  axis: an atom pattern); `axis` sets the first loop's plane. Nose on the center by default (`face`), so the main
  engines hold the ship on the circle: speed defaults to `max_speed` and is capped by thrust (the check says the
  top speed it will hold). Fastest dramatic orbit: high `max_speed`, `turn` 30-60, orbit radius well clear of the
  rock and anything built on it.
- `survey`: ore survey of an asteroid. Approaches the near side, raycasts to find the real surface, plans rings of
  waypoints at `standoff` height (default 40% of the detector range) so the detector sweeps the whole surface (or a
  `cap` of N degrees around `facing`), follows the surface at each waypoint and holds `dwell` seconds. Finds merge
  per deposit and get GPS markers (`mark_finds`).
- `scan`, `wait`, `mark`, `return_home`, `dock` (approach on the connector axis, align, slide in, lock).
- Relative flights, no coordinates needed: `goto` with `"to": {"ahead": m, "right": m, "up": m}` (measured from
  where the mission starts, along its heading: the way the ship moves above 2 m/s, else its nose);
  `{"do": "coast", "distance": m}` (or `"seconds"`) carries on at the speed the step before left (`end_speed` +
  `"dampeners": false`) with the engines idle; `{"do": "stop"}` turns the strongest thrusters against the motion
  and brakes to a halt (`"face": "keep"` brakes without turning). "Go the way I'm heading, full speed, coast 30 km,
  then stop": limits.max_speed 300, goto ahead 3000 with speed 300, end_speed 300, dampeners false; coast 30000;
  stop. The check estimates the stopping distance.

Speed: the game's top speed is 300 m/s in SE2 (`vesper live world` prints it; SE1 was 100). "Full speed" means
300: set `limits.max_speed` 300 (the default is 40) and the step's `speed`. `vesper live grid <drone>` prints how
long and how far a burn to 300 takes with its forward thrust. A cockpit speed limiter on the drone (20 m/s by
default in SE2) is lifted while the mission flies and put back after; the check mentions it.

Dampeners and coasting: `"dampeners": false` (mission level, or per `goto`, `path`, `orbit`, `return_home`,
`wait`) flies with the inertial dampeners off: the autopilot brakes and holds against gravity with its own thrust.
`"end_speed"` on a `goto` or `path` passes the target / leaves the last point at that speed (along the last leg or
the curve's end) instead of stopping; it must not exceed the step's speed (raise `limits.max_speed`). A `wait` with
dampeners off coasts for its seconds. A mission that completes on a dampeners-off step leaves them off with no
input, so the drone coasts on ("go out there and let it drift at 50 m/s": path + `end_speed` 50 + dampeners off as
the last step). Failed or aborted missions always release with dampeners on. Undock, dock, survey and scan always
fly with dampeners on. The check reports "too short to reach end_speed", what a final coast runs into (and in how
many seconds), and that coasting in gravity falls; the holo table draws the coast as a fine dashed line. Tell the
player when a mission ends coasting: nothing steers or stops the ship after that.

Safety, always on: a pilot sitting in the drone pauses the mission (`on_pilot`) and it never resumes by itself:
after they leave it waits (state paused, "waiting for mission resume") until `vesper mission resume`, which first
flies a routed, obstacle-checked leg back to where the pilot took over, then carries on. Ask the pilot before
resuming. Low battery/hydrogen, the time
limit or leaving `max_range` (only when the spec sets one: there is no distance limit by default) turn it home and dock (`on_low_resources`), a failed step holds position
(`on_failure: "stop"`) or tries home (`"return"`). The drone's own ore detectors are the only ore source (no world
data cheats).

### Workflow

1. Find the drone and its surroundings: `vesper live grids`, `vesper live grid <drone>` (it needs thrust in all six
   directions, gyros, power, an ore detector for surveys, a connector to dock), `vesper live asteroids`.
2. Plan: for the common case `vesper mission survey <drone> [--asteroid id] [--cap 120] [--standoff 120]` builds
   undock, survey, return_home, dock and runs the check. For anything else write a spec file and
   `vesper mission check <file>`.
3. Present the check to the pilot compactly: target, waypoints, distance, time, warnings. Ask before starting unless
   they already said go.
4. Start: `vesper mission survey ... --start` or `vesper mission start <file>`.
5. Supervise: `vesper mission watch` streams events until it ends (run it in the background and summarise when it
   finishes or when something notable happens: a find, a warning, a pause). `vesper mission status` for a snapshot,
   `vesper mission finds` for the ore list.
6. Stop if asked: `vesper mission abort` (holds position) or `vesper mission abort --return` (flies home, docks).
7. Pilot took over: the mission is paused. When they are out of the seat and say carry on, `vesper mission resume`;
   if they would rather not, `mission abort` (or `--return`).

## Holo table

A stylized hologram of the space around a table: asteroids as low poly rocks, ships and stations as wireframe scale
models, the player's own ship in the middle, and the plans on top. It is drawn by the plugin with the game's own
in-world line renderer (like block placement outlines), so it is visible only on the player's screen.

- Holo tables are Vesper's sensors. What is known: asteroids within **20 km** of a table (its scan) and those a
  table scanned earlier this session (charted: rocks do not move); planets and moons, stations (static grids),
  grids whose working antenna (10 km in SE2) reaches the player or a table, and Vesper's own ships: anywhere.
  `vesper live asteroids` / `live grids` list only what is known, each with `known_by` (scan, charted, planet,
  station, antenna, own). Do not use `--include-unknown` (a debug view of the true world) to plan or to tell the
  player what is out there.
- Plans may go anywhere (no distance limit), but routes steer round known things only. The check warns per step:
  "step 2 (goto): 32 km of it is through uncharted space ...: nothing there is known, so it avoids nothing and could
  hit an asteroid", and the report says how many km are uncharted. Tell the player plainly and let them decide; to
  know more, they bring a table closer (drive the ship carrying it) and the space it passes is charted.
- Before planning a flight, check `vesper holo status`: with no table nothing is scanned (the check warns "no holo
  table is scanning"). Ask them to set one up (or `vesper holo attach` the Table nearest them, with their OK), or plan
  anyway if they want.
- Setting one up: the easiest is the **Vesper Holo Table 2.5 m** block (build menu, search "vesper"; added by the
  plugin): place it and it is a holo table, nothing to name. Vanilla tables cannot be named, so otherwise a holo
  table is any nameable block with "holo" in its name
  ("Holo Table"), usually an LCD placed on or next to a Table block. With a Table within 3 m the hologram stands on
  the table top; otherwise it stands on top of the named block, upright in its grid's frame. An LCD emitter also
  shows the status board (plan steps, ETA, warnings) as text. Naming survives saves and reloads.
- Quick setup without naming: `vesper holo attach` makes the Table nearest to the player a holo table until the
  world reloads (`vesper holo attach "<block name>"` for another block; `vesper holo blocks` lists what is near).
- `vesper holo status`: tables found, what they show, whether frames are being drawn.
- The player can drive the table themselves: standing within 7 m, a strip of buttons shows at its edge (ZOOM, SIZE,
  LOWER/RAISE, FOCUS, LABELS, and GO/CLEAR while a plan is proposed). FOCUS steps AUTO, their ship close up (300 m),
  the whole 20 km scan. Aim at one and press Insert; PageUp/PageDown
  zoom. GO flies every proposed plan, as if you started them. Tell them this when a plan is up:
  "Look it over on the table and hit GO when you're happy." 
- Plans preview themselves: every `vesper mission check` / `vesper mission survey` (without `--start`) puts the
  plan on the tables as an amber, flowing dashed route with its waypoints and target highlighted, titled
  "PROPOSED ... AWAITING YOUR GO" (red "PLAN BLOCKED" when the check fails). Ask the pilot to look at the table and
  confirm; `mission start` turns it into the live mission (green route, completed legs dim, drone trail, ore finds
  as gold gems). `vesper holo clear` takes the proposals down (`--drone <ship>`: just that ship's).
- Several ships: the table keeps one proposed plan per ship, so check each ship's mission and they stand side by
  side ("PROPOSED: 2 PLANS"); checking a ship again replaces only its plan. One go flies them all. When the
  player asks for several ships, plan every one of them before reporting, not just the first.
- `vesper holo focus range` shows the whole scan (a faint sphere 20 km around the table, "SCAN RANGE 20 KM"; only
  known things are drawn, rocks charted earlier but out of scan now dimmed, crowded far rocks and grids merged into
  one marker each with a count).
- `vesper holo focus <asteroid|grid|"x y z">` [--radius m] shows something specific; `vesper holo focus auto`
  goes back to following the plan and missions (by default the view fits the own ship, the plan and the drones).
- `vesper holo style` tunes the look live: `--radius` (meters), `--height` (center above the table top; default half the radius so you look down onto it), `--width`, `--opacity`, `--label-scale`,
  `--scan on|off`, `--labels on|off`, `--xray on|off` (draw through walls), `--reset`.

Report finds in game terms: "Iron and nickel on the near side, a gold deposit about 120 m below the north face,
marked as GPS Gold #3."

### Known limits (first version, not yet flown in game)

- A drone that the game streams out (far from the player) leaves the scene and its mission ends ("the drone is
  gone"). The distance is unverified: keep surveys within a few km of the player until proven.
- Docking relies on the connector's magnetic pull over the last few centimeters; a failed lock retries twice and
  then holds near the dock (the player can finish docking by hand).
- Bounding spheres of asteroids are loose; without raycasts (`vesper link status` bindings) the drone stays outside
  them and detections may be sparse.
