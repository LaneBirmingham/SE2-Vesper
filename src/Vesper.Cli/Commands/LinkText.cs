using Vesper.Cli.Args;
using Vesper.Core.Json;
using Vesper.Core.Link;

namespace Vesper.Cli.Commands;

/// <summary>The text pieces link/commands.py shares between live, mission and holo (<c>_v</c>, <c>_pct</c>,
/// <c>_dur</c>, <c>_check_text</c>, <c>_status_text</c>, <c>_event_line</c>...).</summary>
internal static class LinkText
{
    /// <summary><c>_call</c>: one call on a connection of its own.</summary>
    public static object? Call(Cli cli, string method, params (string, object?)[] args)
    {
        using var c = cli.NewLink();
        return c.Call(method, args);
    }

    /// <summary><c>_v</c>: a position as [x, y, z] in whole meters.</summary>
    public static string V(object? v) =>
        v is List<object?> { Count: 3 } l ? "[" + string.Join(", ", l.Select(x => Py.F(x))) + "]" : Py.Str(v);

    /// <summary><c>_pct</c>: 0.8 -> "80%", None -> "-".</summary>
    public static string Pct(object? v) => v is null ? "-" : Py.F(Py.AsDouble(v) * 100) + "%";

    /// <summary><c>_dur</c>: seconds as "45 s", "12 min" or "2.5 h".</summary>
    public static string Dur(object? s)
    {
        var seconds = s is long l ? l : Py.Round(Py.AsDouble(s));
        if (seconds < 90) return $"{seconds} s";
        if (seconds < 5400) return $"{Py.F(seconds / 60.0, 0)} min";
        return $"{Py.F(seconds / 3600.0, 1)} h";
    }

    /// <summary><c>_norm</c>: the length of a vector.</summary>
    public static double Norm(object? v) => Math.Pow(Py.Items(v).Sum(x => Py.AsDouble(x) * Py.AsDouble(x)), 0.5);

    /// <summary><c>_load_spec</c>: a JSON file, or "-" for stdin.</summary>
    public static object? LoadSpec(Cli cli, string arg)
    {
        var text = arg == "-" ? cli.ReadStdin() : PyPath.ReadText(arg);
        try
        {
            return PyJson.Loads(text);
        }
        catch (PyJsonDecodeException e)
        {
            throw new PyValueError($"{arg}: not valid JSON: {e.Message}");
        }
    }

    /// <summary><c>_near</c>: "x y z" (or "x,y,z") as a position, else the text as is (a grid name, "player").</summary>
    public static object? Near(string? near)
    {
        if (string.IsNullOrEmpty(near)) return null;
        var parts = near.Replace(",", " ").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 3)
        {
            try
            {
                return parts.Select(p => (object?)Py.ParseFloat(p)).ToList();
            }
            catch (PyValueError)
            {
            }
        }
        return near;
    }

    public static string CheckText(object? r)
    {
        var head = $"{(Py.Truthy(Py.Item(r, "ok")) ? "OK" : "NOT OK")}: {Py.Str(Py.Get(r, "drone", "?"))}, home {Py.Str(Py.Or(Py.Get(r, "home"), "?"))}"
                   + (Py.Truthy(Py.Get(r, "scan")) ? $", scanned by {Py.Str(Py.Item(r, "scan"))}" : ", nothing scanning (no holo table)")
                   + (Py.AsDouble(Py.Get(r, "uncharted", 0L)) >= 50 ? $", {Py.F(Py.AsDouble(Py.Item(r, "uncharted")) / 1000, 1)} km through uncharted space" : "");
        var lines = new List<string> { head };
        foreach (var s in Py.Items(Py.Get(r, "steps", new List<object?>())))
        {
            var extra = new List<string>();
            if (Py.Truthy(Py.Get(s, "distance"))) extra.Add($"{Py.F(Py.Item(s, "distance"))} m");
            if (Py.Truthy(Py.Get(s, "seconds"))) extra.Add(Dur(Py.Item(s, "seconds")));
            lines.Add($"  {Py.Str(Py.Item(s, "step"))}. {Py.Str(Py.Item(s, "kind"))}: {Py.Str(Py.Item(s, "summary"))}"
                      + (extra.Count > 0 ? $"  ({string.Join(", ", extra)})" : ""));
        }
        if (Py.Truthy(Py.Get(r, "steps")))
            lines.Add($"  total ~{Py.F(Py.AsDouble(Py.Get(r, "distance", 0L)) / 1000, 1)} km, ~{Dur(Py.Get(r, "seconds", 0L))}");
        lines.AddRange(Py.Items(Py.Get(r, "errors", new List<object?>())).Select(e => $"error: {Py.Str(e)}"));
        lines.AddRange(Py.Items(Py.Get(r, "warnings", new List<object?>())).Select(w => $"warning: {Py.Str(w)}"));
        return string.Join("\n", lines);
    }

    public static string StatusText(object? m)
    {
        var state = Py.Item(m, "state");
        var head = $"{Py.Str(Py.Item(m, "id"))} {Py.Str(Py.Item(m, "name"))} on {Py.Str(Py.Item(m, "drone"))}: {Py.Str(state)}";
        if (Py.Truthy(Py.Get(m, "reason")) && state is not ("running" or "starting")) head += $" ({Py.Str(Py.Item(m, "reason"))})";
        var lines = new List<string> { head };
        if (Py.Truthy(Py.Get(m, "activity")))
            lines.Add($"  step {Py.Str(Py.Item(m, "step"))}/{Py.Str(Py.Item(m, "step_count"))}: {Py.Str(Py.Item(m, "activity"))}"
                      + (Py.Truthy(Py.Get(m, "progress")) ? $", {Py.Str(Py.Item(m, "progress"))}" : ""));
        lines.Add($"  {Dur(Py.Get(m, "elapsed", 0L))} elapsed, {Py.F(Py.Get(m, "speed", 0L), 1)} m/s, battery {Pct(Py.Get(m, "battery"))}, "
                  + $"hydrogen {Pct(Py.Get(m, "hydrogen"))}, {Py.F(Py.Or(Py.Get(m, "distance_home"), 0L))} m from home");
        var ores = Py.Or(Py.Get(m, "ores"), new JsonDict());
        lines.Add($"  finds: {Py.Str(Py.Get(m, "finds", 0L))}"
                  + (Py.Truthy(ores) ? " (" + string.Join(", ", Py.Pairs(ores).Select(kv => $"{kv.Key} {Py.Str(kv.Value)}")) + ")" : ""));
        if (Py.Truthy(Py.Get(m, "last_event"))) lines.Add($"  last: {Py.Str(Py.Item(Py.Item(m, "last_event"), "message"))}");
        return string.Join("\n", lines);
    }

    public static string EventLine(object? e)
    {
        var t = Py.Get(e, "time");
        string when;
        if (Py.IsNumber(t)) when = Py.F(t, 7, 1);
        else
        {
            var utc = Py.Str(Py.Get(e, "utc", ""));
            when = utc.Length > 11 ? utc.Substring(11, Math.Min(8, utc.Length - 11)) : "";
        }
        var level = Py.Str(Py.Get(e, "level", "info"));
        return $"{when} {(level.Length > 0 ? char.ToUpperInvariant(level[0]).ToString() : throw new PyIndexError("string index out of range"))} {Py.Str(Py.Get(e, "message", ""))}";
    }
}
