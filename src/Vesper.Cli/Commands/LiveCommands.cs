using Vesper.Cli.Args;
using Vesper.Core.Json;
using static Vesper.Cli.Commands.LinkText;

namespace Vesper.Cli.Commands;

/// <summary><c>vesper live</c>: read the running game through Vesper Link (Python: link/commands.py).</summary>
internal static class LiveCommands
{
    public static void Register(SubParsers sub)
    {
        var g = Cli.Group(sub, "live", "read the running game through Vesper Link");
        Cli.Action(g, "status", Status, "raw link status (version, world, bindings, missions)");
        Cli.Action(g, "world", World, "loaded world, player position and ship");
        var sp = Cli.Action(g, "grids", Grids, "ships and stations near the player (or --near)");
        sp.Add("--near", help: "'x y z', a grid name, or 'player' (default)");
        sp.Add("--radius", type: ArgType.Float, @default: 50000.0);
        sp.Add("--ships-only", kind: ArgKind.StoreTrue);
        sp.Add("--include-unknown", kind: ArgKind.StoreTrue, help: "debug: also grids Vesper does not know of");
        sp = Cli.Action(g, "grid", Grid, "one grid: position, speed, thrust, power, connectors, ore detectors");
        sp.Add("grid", help: "grid name or id");
        sp = Cli.Action(g, "asteroids", Asteroids, "known asteroids (and planets) near the player, nearest surface first");
        sp.Add("--near");
        sp.Add("--radius", type: ArgType.Float, @default: 50000.0);
        sp.Add("--include-unknown", kind: ArgKind.StoreTrue, help: "debug: also asteroids no holo table has scanned");
        sp = Cli.Action(g, "ore", Ore, "what a grid's ore detectors see (turns scanning on for --seconds)");
        sp.Add("grid");
        sp.Add("--seconds", type: ArgType.Float, @default: 60.0);
        sp = Cli.Action(g, "mark", Mark, "add a GPS marker");
        sp.Add("name");
        sp.Add("x", type: ArgType.Float);
        sp.Add("y", type: ArgType.Float);
        sp.Add("z", type: ArgType.Float);
        sp.Add("--description");
        sp = Cli.Action(g, "stop", Stop, "emergency stop: abort the grid's missions and release its controls");
        sp.Add("grid");
        sp = Cli.Action(g, "call", CallMethod, "call a link method directly (JSON params)");
        sp.Add("method");
        sp.Add("params", nargs: Nargs.Optional);
    }

    static void Status(ArgValues a, Cli cli)
    {
        var st = Call(cli, "link.status");
        cli.Emit(st, PyJson.Dumps(st, indent: 1));
    }

    static void World(ArgValues a, Cli cli)
    {
        var w = Call(cli, "world.info");
        var text = $"world: {Py.Str(Py.Or(Py.Opt(w, "name"), "-"))}  time {Py.F(Py.Opt(w, "time", 0L))} s\n"
                   + $"player at {V(Py.Opt(w, "player_position"))}"
                   + (Py.Truthy(Py.Opt(w, "player_grid_name")) ? $", in {Py.Str(Py.Opt(w, "player_grid_name"))}" : "")
                   + $"\ngame top speed {Py.F(Py.Opt(w, "max_speed", 300L))} m/s";
        cli.Emit(w, text);
    }

    static void Grids(ArgValues a, Cli cli)
    {
        var r = Call(cli, "grids.list", ("near", Near(a.Str("near"))), ("radius", a["radius"]), ("include_static", !a.Flag("ships_only")),
            ("include_unknown", a.Flag("include_unknown")));
        var rows = Py.Items(Py.Get(r, "grids")).Select(g => new List<object?>
        {
            Py.Get(g, "name"), Py.Get(g, "id"), Py.F(Py.Get(g, "distance")), Py.Opt(g, "blocks", ""),
            Py.Truthy(Py.Opt(g, "is_static")) ? "station" : "ship",
            (Py.Truthy(Py.Opt(g, "piloted")) ? "pilot" : "") + (Py.Truthy(Py.Opt(g, "controlled")) ? " (you)" : ""),
            Py.F(Py.Opt(g, "speed", 0L), 1),
            Py.Or(Py.Opt(g, "known_by"), ""),
        }).ToList();
        cli.Emit(r, rows.Count > 0 ? Tables.Link(rows, ["name", "id", "dist m", "blocks", "kind", "", "m/s", "known by"]) : "no known grids in range");
    }

    /// <summary>How long and how far a straight forward burn takes to reach the game's top speed (no gravity, no
    /// drag), or null when the ship cannot tell.</summary>
    public static string? TopSpeedRun(object? ship, double top = 300)
    {
        var mass = Py.Num(Py.Or(Py.Opt(ship, "mass"), 0L));
        var fwd = Py.Num(Py.At(Py.Opt(Py.Or(Py.Opt(ship, "max_thrust"), new JsonDict()), "negative", new List<object?> { 0L, 0L, 0L }), 2));
        if (mass <= 0 || fwd <= 0) return null;
        var acc = fwd / mass;
        var line = $"full speed {Py.Fixed(top, 0)} m/s: {Py.Fixed(top / acc, 0)} s and {Py.Fixed(top * top / (2 * acc) / 1000, 1)} km of forward burn ({Py.Fixed(acc, 1)} m/s²)";
        if (Py.Opt(ship, "speed_limit") is { } lim && Py.Truthy(lim))
            line += $"; cockpit speed limiter on at {Py.F(lim)} m/s (missions lift it while they fly)";
        return line;
    }

    static void Grid(ArgValues a, Cli cli)
    {
        var r = Call(cli, "grid.info", ("grid", a.Str("grid")));
        var s = Py.Get(r, "ship");
        var t = Py.Get(s, "max_thrust");
        double Th(string side, int i) => Py.Num(Py.At(Py.Get(t, side), i)) / 1000;
        var lines = new List<string>
        {
            $"{Py.Str(Py.Get(s, "name"))} ({Py.Str(Py.Get(s, "id"))}): {Py.Str(Py.Opt(s, "block_count", "?"))} blocks, {Py.F(Py.Get(s, "mass"))} kg, radius {Py.F(Py.Opt(s, "radius", 0L), 1)} m",
            $"at {V(Py.Get(s, "position"))}, speed {Py.Fixed(Norm(Py.Get(s, "linear_velocity")), 1)} m/s, dampeners {(Py.Truthy(Py.Opt(s, "dampeners")) ? "on" : "off")}"
            + (Py.Truthy(Py.Opt(s, "piloted")) ? ", piloted" : "") + (Py.Truthy(Py.Opt(s, "is_static")) ? ", static" : ""),
            $"battery {Pct(Py.Opt(s, "battery"))}, hydrogen {Pct(Py.Opt(s, "hydrogen"))}, cargo {Pct(Py.Opt(s, "cargo"))}",
            $"thrust kN  fwd {Py.Fixed(Th("negative", 2), 0)}  back {Py.Fixed(Th("positive", 2), 0)}  up {Py.Fixed(Th("positive", 1), 0)}  " +
            $"down {Py.Fixed(Th("negative", 1), 0)}  left {Py.Fixed(Th("negative", 0), 0)}  right {Py.Fixed(Th("positive", 0), 0)}",
            $"gyro torque {Py.Fixed(Py.Num(Py.Opt(s, "max_torque", 0L)) / 1000, 0)} kNm",
        };
        if (TopSpeedRun(s, Py.Num(Py.Or(Py.Opt(r, "max_speed"), 300L))) is { } run) lines.Add(run);
        foreach (var c in Py.Items(Py.Or(Py.Opt(r, "connectors"), new List<object?>())))
            lines.Add($"connector {Py.Str(Py.Get(c, "name"))}: {Py.Str(Py.Opt(c, "status"))}"
                      + (Py.Truthy(Py.Opt(c, "other_grid_id")) ? $" -> {Py.Str(Py.Opt(c, "other_grid_id"))}" : ""));
        foreach (var d in Py.Items(Py.Or(Py.Opt(r, "ore_detectors"), new List<object?>())))
            lines.Add($"ore detector {Py.Str(Py.Get(d, "name"))}: range {Py.F(Py.Get(d, "range"))} m{(Py.Truthy(Py.Opt(d, "working")) ? "" : " (not working)")}");
        cli.Emit(r, string.Join("\n", lines));
    }

    static void Asteroids(ArgValues a, Cli cli)
    {
        var r = Call(cli, "asteroids.list", ("near", Near(a.Str("near"))), ("radius", a["radius"]), ("include_unknown", a.Flag("include_unknown")));
        var rows = Py.Items(Py.Get(r, "asteroids")).Select(x => new List<object?>
        {
            Py.Or(Py.Opt(x, "name"), Py.Get(x, "id")), Py.Get(x, "id"), Py.Get(x, "kind"), Py.F(Py.Get(x, "radius")),
            Py.F(Py.Get(x, "surface_distance")), V(Py.Get(x, "center")), Py.Or(Py.Opt(x, "known_by"), ""),
        }).ToList();
        var sc = Py.Or(Py.Opt(r, "scan"), new JsonDict());
        var note = Py.Truthy(sc) && !a.Flag("include_unknown")
            ? $"\nknown: within {Py.Fixed(Py.Num(Py.Opt(sc, "range", 20000L)) / 1000, 0)} km of {Py.Str(Py.Opt(sc, "tables", 0L))} holo table(s), " +
              $"{Py.Str(Py.Opt(sc, "charted", 0L))} asteroid(s) charted"
            : "";
        cli.Emit(r, (rows.Count > 0 ? Tables.Link(rows, ["name", "id", "kind", "radius m", "dist m", "center", "known by"]) : "no known asteroids in range") + note);
    }

    static void Ore(ArgValues a, Cli cli)
    {
        var r = Call(cli, "ore.detect", ("grid", a.Str("grid")), ("seconds", a["seconds"]));
        var lines = new List<string> { $"{Py.Str(Py.Get(r, "grid"))}: {Py.Str(Py.Get(r, "count"))} deposits in detector range" };
        if (Py.Truthy(Py.Opt(r, "note"))) lines.Add(Py.Str(Py.Get(r, "note")));
        foreach (var d in Py.Items(Py.Get(r, "deposits")))
            lines.Add($"  {Py.L(Py.Get(d, "ore"), 10)} {Py.F(Py.Get(d, "distance"), 6, 0)} m  at {V(Py.Get(d, "center"))}");
        cli.Emit(r, string.Join("\n", lines));
    }

    static void Mark(ArgValues a, Cli cli)
    {
        var r = Call(cli, "marker.add", ("name", a.Str("name")), ("position", new List<object?> { a["x"], a["y"], a["z"] }),
            ("description", a.Str("description")));
        cli.Emit(r, $"marker \"{a.Str("name")}\" added");
    }

    static void Stop(ArgValues a, Cli cli)
    {
        var r = Call(cli, "drone.stop", ("grid", a.Str("grid")));
        cli.Emit(r, $"{a.Str("grid")}: controls released"
                    + (Py.Truthy(Py.Opt(r, "missions")) ? $", stopped {string.Join(", ", Py.Items(Py.Get(r, "missions")).Select(Py.Str))}" : ""));
    }

    static void CallMethod(ArgValues a, Cli cli)
    {
        var raw = a.Str("params");
        var p = Py.Truthy(raw) ? PyJson.Loads(raw!) : new JsonDict();
        // Python crashed with a TypeError traceback on a list or number here; a plain error says what is wrong
        if (p is not JsonDict) throw new PyError("ValueError", "params must be a JSON object, e.g. '{\"radius\": 500}'");
        using var c = cli.NewLink();
        // Every param goes to the plugin, "timeout" too (Python's call() took that one as its own keyword and dropped
        // it, so events.wait never saw it).
        var r = c.Call(a.Str("method")!, Py.Pairs(p));
        cli.Print(PyJson.Dumps(r, indent: 1));
    }
}
