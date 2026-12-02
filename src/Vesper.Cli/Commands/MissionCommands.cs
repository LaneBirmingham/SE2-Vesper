using Vesper.Cli.Args;
using Vesper.Core.Json;
using Vesper.Core.Link;
using static Vesper.Cli.Commands.LinkText;

namespace Vesper.Cli.Commands;

/// <summary><c>vesper mission</c>: autonomous drone missions flown by Vesper Link (Python: link/commands.py).</summary>
public static class MissionCommands
{
    /// <summary>The example of <c>vesper mission example</c>.</summary>
    public static JsonDict Example() => new()
    {
        ["name"] = "Survey the nearest asteroid",
        ["drone"] = "Scout",
        ["limits"] = new JsonDict { ["max_speed"] = 40L, ["min_battery"] = 0.25, ["safe_distance"] = 30L },
        ["steps"] = new List<object?>
        {
            new JsonDict { ["do"] = "undock" },
            new JsonDict { ["do"] = "survey", ["asteroid"] = "nearest", ["cap"] = 180L, ["dwell"] = 2L },
            new JsonDict { ["do"] = "return_home" },
            new JsonDict { ["do"] = "dock" },
        },
    };

    static readonly string[] Active = ["starting", "running", "paused", "returning"];

    internal static void Register(SubParsers sub)
    {
        var g = Cli.Group(sub, "mission", "autonomous drone missions (ore surveys...) flown by Vesper Link");
        Cli.Action(g, "help", Help, "the mission spec format");
        var sp = Cli.Action(g, "example", ExampleCmd, "print (or write) an example mission");
        sp.Add("-o", "--output");
        sp = Cli.Action(g, "survey", Survey, "plan an ore survey (undock, survey, return, dock); --start flies it");
        sp.Add("drone");
        sp.Add("--asteroid", @default: "nearest", help: "asteroid id or 'nearest' (default)");
        sp.Add("--standoff", type: ArgType.Float, help: "height above the surface (default 40%% of the detector range)");
        sp.Add("--cap", type: ArgType.Float, help: "degrees of surface to cover around the near side (default 180 = all)");
        sp.Add("--dwell", type: ArgType.Float, help: "seconds to hold at each waypoint (default 2)");
        sp.Add("--max-waypoints", type: ArgType.Int);
        sp.Add("--speed", type: ArgType.Float, help: "survey speed (default 20 m/s)");
        sp.Add("--max-speed", type: ArgType.Float, help: "cruise speed limit (default 40 m/s)");
        sp.Add("-o", "--output", help: "also write the spec to a file");
        sp.Add("--start", kind: ArgKind.StoreTrue, help: "start it when the check passes");
        sp = Cli.Action(g, "check", Check, "dry run: resolve targets, plan routes, estimate distance and time");
        sp.Add("spec", help: "mission JSON file, or - for stdin");
        sp = Cli.Action(g, "start", Start, "check and start a mission");
        sp.Add("spec", help: "mission JSON file, or - for stdin");
        sp.Add("--skip-check", kind: ArgKind.StoreTrue, help: ArgParser.Suppress);
        sp = Cli.Action(g, "status", Status, "state of one mission (default: all recent)");
        sp.Add("id", nargs: Nargs.Optional);
        sp = Cli.Action(g, "abort", Abort, "stop a mission (holds position), or --return to fly home and dock");
        sp.Add("id", nargs: Nargs.Optional, help: "default: the running mission");
        sp.Add("--return", dest: "return_home", kind: ArgKind.StoreTrue);
        sp = Cli.Action(g, "resume", Resume, "continue a mission a pilot paused: flies back to where they took over (checked route), then on");
        sp.Add("id", nargs: Nargs.Optional, help: "default: the paused mission");
        sp = Cli.Action(g, "events", Events, "a mission's event log");
        sp.Add("id", nargs: Nargs.Optional);
        sp.Add("--since", type: ArgType.Int, @default: 0L);
        sp = Cli.Action(g, "finds", Finds, "ore found by a mission");
        sp.Add("id", nargs: Nargs.Optional);
        sp = Cli.Action(g, "watch", Watch, "stream events until the mission ends (default: the running one)");
        sp.Add("id", nargs: Nargs.Optional);
        sp.Add("--all", kind: ArgKind.StoreTrue, help: "follow every link event, even with no mission running");
        sp.Add("--poll", type: ArgType.Float, @default: 20.0, help: ArgParser.Suppress);
    }

    static void Help(ArgValues a, Cli cli) =>
        cli.Emit(new JsonDict { ["doc"] = HelpTexts.MissionDoc, ["example"] = Example() }, HelpTexts.MissionDoc);

    static void ExampleCmd(ArgValues a, Cli cli)
    {
        var text = PyJson.Dumps(Example(), indent: 2);
        if (a.Str("output") is { } output)
        {
            PyPath.WriteText(output, text + "\n");
            cli.Emit(new JsonDict { ["written"] = output }, $"wrote {output}");
        }
        else
        {
            cli.Emit(Example(), text);
        }
    }

    /// <summary>An ore survey: undock, survey, return home, dock (only the options given go in the spec).</summary>
    public static JsonDict SurveySpec(string drone, string asteroid = "nearest", double? standoff = null, double? cap = null,
        double? dwell = null, long? maxWaypoints = null, double? speed = null, double? maxSpeed = null)
    {
        var survey = new JsonDict { ["do"] = "survey", ["asteroid"] = asteroid };
        foreach (var (k, v) in new (string, object?)[] { ("standoff", standoff), ("cap", cap), ("dwell", dwell), ("max_waypoints", maxWaypoints), ("speed", speed) })
            if (v is not null) survey[k] = v;
        var spec = new JsonDict
        {
            ["name"] = asteroid == "nearest" ? $"Ore survey ({asteroid} asteroid)" : $"Ore survey of {asteroid}",
            ["drone"] = drone,
            ["steps"] = new List<object?> { new JsonDict { ["do"] = "undock" }, survey, new JsonDict { ["do"] = "return_home" }, new JsonDict { ["do"] = "dock" } },
        };
        if (maxSpeed is not null) spec["limits"] = new JsonDict { ["max_speed"] = maxSpeed };
        return spec;
    }

    static void Survey(ArgValues a, Cli cli)
    {
        var spec = SurveySpec(a.Str("drone")!, a.Str("asteroid")!, a.Float("standoff"), a.Float("cap"), a.Float("dwell"),
            a.Int("max_waypoints"), a.Float("speed"), a.Float("max_speed"));
        if (a.Str("output") is { } output) PyPath.WriteText(output, PyJson.Dumps(spec, indent: 2) + "\n");
        object? check, started;
        using (var c = cli.NewLink())
        {
            check = c.Call("mission.check", ("spec", spec));
            if (!a.Flag("start") || !Py.Truthy(Py.Item(check, "ok")))
            {
                cli.Emit(new JsonDict { ["spec"] = spec, ["check"] = check },
                    PyJson.Dumps(spec, indent: 2) + "\n" + CheckText(check) + (a.Flag("start") ? "" : "\n(add --start to fly it)"));
                return;
            }
            started = c.Call("mission.start", ("spec", spec));
        }
        cli.Emit(new JsonDict { ["spec"] = spec, ["check"] = check, ["mission"] = started },
            CheckText(check) + "\nstarted:\n" + StatusText(started));
    }

    static void Check(ArgValues a, Cli cli)
    {
        var r = Call(cli, "mission.check", ("spec", LoadSpec(cli, a.Str("spec")!)));
        cli.Emit(r, CheckText(r));
    }

    static void Start(ArgValues a, Cli cli)
    {
        var r = Call(cli, "mission.start", ("spec", LoadSpec(cli, a.Str("spec")!)), ("skip_check", a.Flag("skip_check") ? true : null));
        cli.Emit(r, StatusText(r));
    }

    static void Status(ArgValues a, Cli cli)
    {
        var r = Call(cli, "mission.status", ("id", a.Str("id")));
        if (a.Str("id") is { Length: > 0 }) cli.Emit(r, StatusText(r));
        else
        {
            var ms = Py.Items(Py.Item(r, "missions"));
            cli.Emit(r, ms.Count > 0 ? string.Join("\n", ms.Select(StatusText)) : "no missions");
        }
    }

    static void Resume(ArgValues a, Cli cli)
    {
        var r = Call(cli, "mission.resume", ("id", a.Str("id")));
        cli.Emit(r, StatusText(r));
    }

    static void Abort(ArgValues a, Cli cli)
    {
        var r = Call(cli, "mission.abort", ("id", a.Str("id")), ("return_home", a.Flag("return_home") ? true : null));
        cli.Emit(r, StatusText(r));
    }

    static void Events(ArgValues a, Cli cli)
    {
        var r = Call(cli, "mission.events", ("id", a.Str("id")), ("since", a["since"]));
        var text = string.Join("\n", Py.Items(Py.Item(r, "events")).Select(EventLine));
        cli.Emit(r, text.Length > 0 ? text : "no events");
    }

    static void Finds(ArgValues a, Cli cli)
    {
        var r = Call(cli, "mission.finds", ("id", a.Str("id")));
        var lines = new List<string> { $"{Py.Str(Py.Item(r, "id"))} ({Py.Str(Py.Item(r, "state"))}): {Py.Str(Py.Item(r, "count"))} finds" };
        foreach (var f in Py.Items(Py.Item(r, "finds")))
            lines.Add($"  #{Py.FormatValue(Py.Item(f, "number"), "<3")} {Py.FormatValue(Py.Item(f, "ore"), "<10")} at {V(Py.Item(f, "center"))}  seen {Py.Str(Py.Item(f, "detections"))}x");
        cli.Emit(r, string.Join("\n", lines));
    }

    /// <summary>Streams link events until the mission ends (Ctrl+C stops watching, not the mission).</summary>
    static void Watch(ArgValues a, Cli cli)
    {
        // Ctrl+C ends the watch with exit code 0, as Python's KeyboardInterrupt handler does (a pending
        // events.wait cannot be interrupted any other way)
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            Environment.Exit(0);
        };
        Console.CancelKeyPress += onCancel;
        try
        {
            using var c = cli.NewLink();
            object? mid;
            if (a.Str("id") is { Length: > 0 } id)
            {
                mid = Py.Item(c.Call("mission.status", ("id", id)), "id");
            }
            else
            {
                var active = Py.Items(Py.Item(c.Call("mission.status"), "missions"))
                    .Where(m => Active.Contains(Py.Get(m, "state") as string)).ToList();
                if (active.Count == 0 && !a.Flag("all"))
                {
                    cli.Emit(new JsonDict { ["missions"] = new List<object?>() },
                        "no running mission (give an id, or --all to follow every link event)");
                    return;
                }
                mid = active.Count > 0 ? Py.Item(active[0], "id") : null;
            }
            object? since = -1L;
            var poll = a.Float("poll") ?? 20;
            while (true)
            {
                // The plugin holds events.wait open up to "timeout" seconds (Python's client swallowed it as the
                // call's own timeout keyword, so the plugin always used its default 20 s).
                var r = c.Call("events.wait", ("since", since), ("timeout", poll));
                since = Py.Item(r, "last");
                foreach (var e in Py.Items(Py.Item(r, "events")))
                {
                    var em = Py.Get(e, "mission");
                    if (mid is null || em is null || Equals(em, mid))
                    {
                        if (cli.Json) cli.Print(PyJson.Dumps(e, ensureAscii: false));
                        else cli.Print($"[{Py.Str(Py.Or(em, "link"))}] {EventLine(e)}");
                    }
                }
                if (mid is not null)
                {
                    var st = c.Call("mission.status", ("id", mid));
                    if (!Active.Contains(Py.Item(st, "state") as string))
                    {
                        if (!cli.Json) cli.Print(StatusText(st));
                        return;
                    }
                }
            }
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }
    }
}
