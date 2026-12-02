using Vesper.Cli.Args;
using Vesper.Core.Json;
using static Vesper.Cli.Commands.LinkText;

namespace Vesper.Cli.Commands;

/// <summary><c>vesper holo</c>: the holo table, a stylized hologram of the space around it with plans and missions
/// on it (Python: link/commands.py).</summary>
internal static class HoloCommands
{
    static readonly string[] StyleKeys = ["width", "opacity", "flicker", "label_scale", "scan_period", "radius", "height"];

    public static void Register(SubParsers sub)
    {
        var g = Cli.Group(sub, "holo", "the holo table: a stylized hologram of the space around it, with plans and missions on it");
        Cli.Action(g, "status", Status, "holo tables found, what they show, render state");
        var sp = Cli.Action(g, "attach", Attach, "make the Table nearest to you (or a named block) a holo table until the world reloads");
        sp.Add("block", nargs: Nargs.Optional, help: "block name (default: the nearest Table block)");
        sp.Add("--radius", type: ArgType.Float, @default: 15.0, help: "search radius around you in meters");
        sp = Cli.Action(g, "blocks", Blocks, "blocks around you (to pick one for attach or to name \"Holo Table\")");
        sp.Add("--radius", type: ArgType.Float, @default: 10.0);
        sp.Add("--limit", type: ArgType.Int, @default: 40L);
        sp = Cli.Action(g, "detach", Detach, "undo attach (default: all attached tables)");
        sp.Add("block", nargs: Nargs.Optional, help: "block id");
        sp = Cli.Action(g, "clear", Clear, "take the proposed plans (from mission check) off the table");
        sp.Add("--drone", help: "only this ship's plan (default: all of them)");
        sp = Cli.Action(g, "focus", Focus, "show an asteroid, a grid or 'x y z' (or 'auto': follow plans and missions)");
        sp.Add("target", nargs: Nargs.OneOrMore);
        sp.Add("--radius", type: ArgType.Float, help: "meters from the target to the edge of the hologram");
        sp = Cli.Action(g, "style", Style, "tune the look live (no args: show it)");
        foreach (var k in StyleKeys) sp.Add("--" + k.Replace('_', '-'), dest: k, type: ArgType.Float);
        foreach (var k in new[] { "labels", "scan", "xray" }) sp.Add("--" + k, choices: ["on", "off"]);
        sp.Add("--reset", kind: ArgKind.StoreTrue);
    }

    static string HoloText(object? r)
    {
        var tables = Py.Items(Py.Or(Py.Get(r, "tables"), new List<object?>()));
        var lines = new List<string>();
        if (tables.Count == 0)
            lines.Add("no holo table: name a block \"Holo Table\" (an LCD on or next to a Table), or `vesper holo attach` at a table");
        foreach (var t in tables)
        {
            var where = Py.Truthy(Py.Get(t, "on_table")) ? "on a table" : "above the block";
            lines.Add($"{Py.Str(Py.Item(t, "name"))} on {Py.Str(Py.Item(t, "grid"))} ({where}{(Py.Truthy(Py.Get(t, "screen")) ? ", with screen" : "")}): "
                      + $"radius {Py.F(Py.Item(t, "radius"), 2)} m, showing {Py.F(Py.AsDouble(Py.Item(t, "range")) / 1000, 1)} km, {Py.Str(Py.Item(t, "lines"))} lines");
            lines.Add($"  {Py.Str(Py.Item(t, "summary"))}");
        }
        foreach (var p in Py.Items(Py.Or(Py.Get(r, "proposals"), new List<object?>())))
            lines.Add($"proposal: {Py.Str(Py.Item(p, "name"))} ({Py.Str(Py.Item(p, "drone"))}), {(Py.Truthy(Py.Item(p, "ok")) ? "ok" : "BLOCKED")}, "
                      + $"{Py.F(Py.AsDouble(Py.Item(p, "distance")) / 1000, 1)} km, ~{Dur(Py.Item(p, "seconds"))} (start it, or `vesper holo clear --drone {Py.Str(Py.Item(p, "drone"))}`)");
        if (Py.Get(r, "focus") is { } f && Py.Truthy(f))
            lines.Add($"focus: {Py.Str(Py.Item(f, "label"))}, {Py.F(Py.Item(f, "radius"))} m (`vesper holo focus auto` to follow the action)");
        var rd = Py.Or(Py.Get(r, "render"), new JsonDict());
        var age = Py.Get(rd, "last_frame_age_s");
        lines.Add($"render: {Py.Str(Py.Get(rd, "binding"))}, {Py.Str(Py.Get(rd, "frames", 0L))} frames"
                  + (age is not null ? $", last {Py.F(age, 1)} s ago ({Py.Str(Py.Get(rd, "last_frame_lines", 0L))} lines)" : "")
                  + (Py.Truthy(Py.Get(rd, "error")) ? $", error: {Py.Str(Py.Item(rd, "error"))}" : ""));
        if (Py.Truthy(Py.Get(r, "compose_error"))) lines.Add($"compose error: {Py.Str(Py.Item(r, "compose_error"))}");
        return string.Join("\n", lines);
    }

    static void Status(ArgValues a, Cli cli)
    {
        var r = Call(cli, "holo.status");
        cli.Emit(r, HoloText(r));
    }

    static void Attach(ArgValues a, Cli cli)
    {
        var r = Call(cli, "holo.attach", ("block", a.Str("block")), ("radius", a["radius"]));
        var b = Py.Item(r, "attached");
        cli.Emit(r, $"holo table: {Py.Str(Py.Item(b, "name"))} ({Py.Str(Py.Item(b, "type"))}) on {Py.Str(Py.Item(b, "grid_name"))}, "
                    + $"{Py.F(Py.Item(b, "distance"), 1)} m away\n{Py.Str(Py.Item(r, "note"))}");
    }

    static void Blocks(ArgValues a, Cli cli)
    {
        var r = Call(cli, "blocks.near", ("radius", a["radius"]), ("limit", a["limit"]));
        var rows = Py.Items(Py.Item(r, "blocks")).Select(b => new List<object?>
        {
            Py.Item(b, "name"), Py.Str(Py.Item(b, "type")).Split('_')[0], Py.Item(b, "grid_name"), Py.F(Py.Item(b, "distance"), 1),
            Py.Truthy(Py.Get(b, "is_table")) ? "table" : "",
        }).ToList();
        cli.Emit(r, rows.Count > 0 ? Tables.Link(rows, ["block", "type", "grid", "m", ""]) : "no blocks nearby");
    }

    static void Detach(ArgValues a, Cli cli)
    {
        var r = Call(cli, "holo.detach", ("block", a.Str("block")));
        cli.Emit(r, $"detached {Py.Str(Py.Item(r, "detached"))}");
    }

    static void Clear(ArgValues a, Cli cli)
    {
        var r = Call(cli, "holo.clear", ("drone", a.Str("drone")));
        var n = Py.Get(r, "count", Py.Truthy(Py.Item(r, "cleared")) ? 1L : 0L);
        cli.Emit(r, Py.Truthy(n) ? $"{Py.Str(n)} proposal{(Py.AsDouble(n) != 1 ? "s" : "")} cleared" : "no proposal was shown");
    }

    static void Focus(ArgValues a, Cli cli)
    {
        var target = string.Join(' ', a.Strs("target"));
        List<object?>? pos = null;
        var parts = target.Replace(",", " ").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 3)
        {
            try
            {
                pos = parts.Select(x => (object?)Py.ParseFloat(x)).ToList();
            }
            catch (PyValueError)
            {
                pos = null;
            }
        }
        var r = Call(cli, "holo.focus", ("target", pos is not null ? null : target), ("position", pos), ("radius", a["radius"]));
        cli.Emit(r, Equals(Py.Get(r, "focus"), "auto") ? "following the action"
            : $"showing {Py.Str(Py.Item(r, "label"))} out to {Py.F(Py.Item(r, "radius"))} m");
    }

    static void Style(ArgValues a, Cli cli)
    {
        var p = new List<(string, object?)>();
        foreach (var k in StyleKeys)
            if (a[k] is { } v) p.Add((k, v));
        foreach (var k in new[] { "labels", "scan", "xray" })
            if (a.Str(k) is { } v) p.Add((k, v == "on"));
        if (a.Flag("reset")) p.Add(("reset", true));
        var r = Call(cli, "holo.style", [.. p]);
        cli.Emit(r, string.Join("  ", Py.Pairs(r).Select(kv => $"{kv.Key}={Py.Str(kv.Value)}")));
    }
}
