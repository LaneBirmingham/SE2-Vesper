namespace Vesper.Cli;

/// <summary>
/// Long texts the CLI prints, word for word as agents and the skill know them. Kept here with "\n" line ends whatever
/// the checkout's line ends are (git turns this file's line ends into CRLF on Windows).
/// </summary>
public static class HelpTexts
{
    static string Lf(string s) => s.ReplaceLineEndings("\n");

    /// <summary>The selector help (the epilog of every target command).</summary>
    public static readonly string SelectorHelp = Lf("""
        Block selectors. Space separated terms are ANDed, commas inside a term mean OR, a leading ! negates a term.
        Quote values with spaces: type="hydrogen tank".
          0:12 / 0:12,0:13  blocks by reference (grid:id), as shown by `vesper blocks`
          name=Thruster*    display name (glob; plain text = substring), case-insensitive
          type=thruster     block type name, catalog path or kind (substring, case-insensitive)
          family=Lights     catalog family folder: Thrusters, Lights, Batteries, Tanks, Connectors, LandingGear, ...
          thrust=up         thrusters by the direction they push the ship, relative to the main cockpit
                            (forward, backward, left, right, up, down)
          facing=forward    blocks whose front faces this way, relative to the main cockpit
          group=Lights      blocks in a group or its subgroups (path with '/')
          has=Magnetic      blocks supporting a toolbar action or detail model (has=Powerable.Enabled, has=Door)
          grid=1            blocks on this grid (index or name)
          tool              blocks usable as a tool tile (drills, grinders, welders, weapons, pistons, hinges)
          terminal          blocks with toolbar actions (not armor/decoration)
          grouped / ungrouped
          all               every block

        """);

    /// <summary>The epilog of <c>vesper -h</c> and the target commands: the selector help, slot and target syntax.</summary>
    public static readonly string Epilog = SelectorHelp + Lf("""

        Toolbar slots are PAGE.SLOT (1-based; slot 10 is the 0 key), e.g. 1.3.
        Targets: a blueprint (folder name, display name, a unique part of it, or a path) or a ship in a world save as
        "<world>/<ship>" (e.g. "Verdure/ForkLift"; see `vesper worlds`, `vesper ships <world>`). World ships are edited in
        the save the game loads next, and only while the game does not have that world loaded (main menu or closed is fine).

        """);

    /// <summary>The mission spec reference (<c>vesper mission help</c>).</summary>
    public static readonly string MissionDoc = Lf("""
        Mission spec (JSON). Positions are world coordinates in meters, [x, y, z]. Only "drone" and "steps" are
        required; everything else has a safe default. `vesper mission example` prints a full example.

          name                 label for events and markers
          drone                ship name or grid id (see `vesper live grids`)
          home                 "auto" (default: the connector the drone starts docked to, else where it starts)
                               | {"connector": "Base/Dock Connector"} | {"position": [x, y, z]}
          limits               max_speed 40 m/s, min_battery 0.2, min_hydrogen 0.15, max_duration 3600 s,
                               safe_distance 25 m (clearance from obstacles); max_range (m from home) only if set.
                               Plans steer round known things only: asteroids within 20 km of a holo table (or
                               charted earlier), planets, stations, grids broadcasting by antenna. The check warns
                               about every step through uncharted space.
                               The game's top speed is 300 m/s (SE2; not SE1's 100): "full speed" means 300.
                               A cockpit speed limiter on the drone is lifted while the mission flies.
          on_pilot             "pause" (default: hand the ship over; after the pilot leaves it stays paused until
                               `vesper mission resume`, which first flies a checked route back to where they took
                               over) | "abort"
          on_low_resources     "return" (default: fly home and dock) | "abort" (stop where it is)
          on_failure           "stop" (default: hold where it is) | "return" (try going home)
          mark_finds           true (default): a GPS marker for every new ore find
          dampeners            true (default) | false: inertial dampeners for the flying steps (goto, path, orbit,
                               return_home, wait), each of which also takes its own "dampeners". Off: the autopilot
                               brakes and holds against gravity with its own thrust, and nothing brakes a coast.
                               Undock, dock, survey and scan always fly with dampeners on
          steps:
            {"do": "undock"}                                   unlock the connector and back out (no-op when not docked)
            {"do": "goto", "to": [x, y, z]}                    or "home", {"asteroid": "nearest"|id, "distance": 150},
                                                               {"grid": name|id, "distance": 100}; "speed", "radius",
                                                               "face": "travel"|"keep"|[x,y,z]|{"asteroid": ..}|
                                                               {"grid": ..} (nose on it while flying), "end_speed" (m/s
                                                               still flown at the target instead of stopping), "dampeners"
            {"do": "path", "points": [[x,y,z], ...]}           one smooth curve through the points, flown without stopping
                                                               (slower only where it is too tight); "speed", "radius"
                                                               (arrival at the end), "face" as for goto, "end_speed"
                                                               (leave the last point at this speed along the curve),
                                                               "dampeners"
            {"do": "orbit", "asteroid": "nearest"}             circle it (or "center": [x,y,z] + "radius"); "radius" (from
                                                               the center) or "altitude" (above the rock, default 150),
                                                               "loops" 1, "turn" (degrees the orbit plane turns per loop:
                                                               a new axis every loop), "axis" (first loop's normal),
                                                               "speed" (default max_speed, capped by the ship's thrust),
                                                               "face": "center" (default)|"travel"|"keep"|target
            {"do": "survey", "asteroid": "nearest"}            or "center": [x,y,z] + "radius"; "standoff" (height above the
                                                               surface, default 40% of the detector range), "cap" (degrees
                                                               of surface around "facing", default 180 = all),
                                                               "max_waypoints" 80, "dwell" 2 s, "speed" 20
            {"do": "scan", "seconds": 10}                      hold still while the detectors scan
            {"do": "wait", "seconds": 5}                       "dampeners": false coasts instead (no input, no braking)
            {"do": "mark", "name": "Ore field"}                GPS marker at the drone, or "at": [x, y, z]
            {"do": "return_home"}
            {"do": "dock"}                                     dock at home (no-op when home is not a dock); "target":
                                                               "Ship/Connector" to dock elsewhere, "connector": the drone's own
        Every step takes an optional "label". Unknown keys are errors, so typos never pass silently.

        Coasting: a mission that completes on a dampeners-off step leaves the dampeners off with no input, so
          {"dampeners": false, "steps": [{"do": "path", "points": [...], "speed": 60, "end_speed": 50}]}
        leaves the drone coasting at 50 m/s after the last point (limits.max_speed must allow it). Failed or aborted
        missions always release with dampeners on. The check warns about what a coast runs into, and gravity.

        """);

    /// <summary>The description of <c>vesper perf</c>.</summary>
    public static readonly string PerfDoc = Lf("""
        ``vesper perf``: is Vesper costing the game frames? Switch her parts off and on while the game runs, and watch.

        Parts:
        - ``holo``: the holo tables in game (finding them, scanning, composing and drawing the hologram),
        - ``hud``: Vesper's HUD panel in game,
        - ``voice``: the companion (her voice, HUD updates, microphone and keys; the chat key stays so ``/on`` works).

        The link itself, missions already flying and requests stay on. The game's switches are kept in the plugin's
        ``features.json`` (they hold across a game restart), the companion's in ``companion.json`` (``paused``).

        The status shows the game's own pace measured by the plugin: UI frames per second, the longest frame and hitches
        (frames over 50 and 100 ms) in the last 10 s, the world tick the same way, and what Vesper's own work costs per tick
        and frame. Compare a stuttering stretch with everything on and with everything off.

        """);

    /// <summary>The key names for push-to-talk and her other keys (<c>vesper companion keys</c>).</summary>
    public static readonly string KeysDoc = Lf("""
        Push-to-talk and HUD keys, read with ``GetAsyncKeyState`` (works while the game has the focus, takes nothing from it).

        Key names: letters and digits, ``F1``..``F24``, ``MOUSE4``/``MOUSE5`` (side buttons), ``CAPSLOCK``, ``TAB``,
        ``LALT``/``RALT``/``LCTRL``/``RCTRL``/``LSHIFT``/``RSHIFT``, ``SPACE``, ``NUMPAD0``..``NUMPAD9``, ``INSERT``, ``HOME``,
        ``PAGEUP``, ``PAGEDOWN``, ``END``, ``DELETE``, ``PAUSE``, ``SCROLLLOCK``, ``BACKTICK``, or a raw ``VK_0x..`` code.
        A binding with ``+`` (``"LCTRL+F8"``) needs all of its keys held.

        """);
}
