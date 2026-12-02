using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Vesper.Companion.Jobs;

/// <summary>
/// One background job: real work handed to a coding agent (Claude Code, headless) that drives the vesper CLI. A
/// short label for the HUD ("Orbit the base rock"), a live one-line activity from the agent's stream ("vesper
/// mission check"), and a final report that goes back to Vesper to relay in her own words.
/// </summary>
public sealed class Job(int id, string label, string task, string ship = "", string situation = "")
{
    public int Id { get; } = id;
    public string Label { get; } = label;
    public string Task { get; } = task;
    /// <summary>The one ship this job plans or flies (one job per ship), "" when it is not about one ship.</summary>
    public string Ship { get; } = ship;
    /// <summary>queued | running | done | failed | cancelled</summary>
    public string State { get; internal set; } = "queued";
    public string Activity { get; internal set; } = "starting";
    public string Report { get; internal set; } = "";
    /// <summary>The live game as Vesper saw it when she started the job.</summary>
    public string Situation { get; } = situation;
    public double SituationTime { get; internal set; } = Py.Now();
    public double Started { get; } = Py.Now();
    public double? Ended { get; internal set; }
    public double? CostUsd { get; internal set; }
    internal Process? Proc { get; set; }

    public bool Active => State is "queued" or "running";

    public double Elapsed => (Ended ?? Py.Now()) - Started;

    public JsonObject View() => new()
    {
        ["id"] = Id, ["label"] = Label, ["ship"] = Ship, ["state"] = State, ["activity"] = Activity,
        ["elapsed"] = (int)Py.Round(Elapsed), ["report"] = Py.Head(Report, 2000),
    };
}

/// <summary>The agent's stream-json events as HUD lines.</summary>
public static class JobEvents
{
    static readonly Regex Separators = new(@"&&|\|\||;|\|");

    // vesper.exe or vesper.cmd called by path ("C:/x/vesper.exe" mission ...) reads as plain vesper
    static readonly Regex VesperFile = new(@"vesper\.(?:exe|cmd)[""']?(?= )", RegexOptions.IgnoreCase);

    /// <summary>A shell command as a HUD line: the vesper part of it ("vesper mission check"), else its start.</summary>
    public static string ShortCommand(string cmd)
    {
        var all = Separators.Split(VesperFile.Replace(Py.Squash(cmd), "vesper")).Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
        var segments = all.Where(s => !s.StartsWith("cd ", StringComparison.Ordinal)).ToList();
        if (segments.Count == 0) segments = all.Count > 0 ? all : [""];
        var seg = segments.FirstOrDefault(s => s.Contains("vesper ")) ?? segments[0];
        if (seg.Contains("vesper "))
        {
            var words = seg[seg.IndexOf("vesper ", StringComparison.Ordinal)..]
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Where(w => !w.StartsWith('-')).Take(4);
            string[] skip = ["C:", "E:", "/", "\"", "'", "{", "["];
            return string.Join(" ", words.Where(w => !skip.Any(p => w.StartsWith(p, StringComparison.Ordinal))));
        }
        return Py.Head(seg, 48);
    }

    /// <summary>One HUD line from a stream-json event of the agent, or null.</summary>
    public static string? Describe(JsonNode? ev)
    {
        if (Py.Str(ev.Get("type")) != "assistant") return null;
        var content = ev.Get("message").Get("content") as JsonArray ?? [];
        for (var i = content.Count - 1; i >= 0; i--)
        {
            var part = content[i];
            var type = Py.Str(part.Get("type"));
            if (type == "tool_use")
            {
                var name = part.Get("name") is { } n ? Py.Str(n) : "";
                var inp = part.Get("input");
                switch (name)
                {
                    case "Bash": return ShortCommand(inp.Get("command") is { } c ? Py.Str(c) : "");
                    case "Read" or "Write" or "Edit": return $"{name.ToLowerInvariant()} {FileName(inp.Get("file_path") is { } f ? Py.Str(f) : "")}";
                    case "Grep" or "Glob": return "searching";
                    case "Skill": return "loading the ship skill";
                    default: return name;
                }
            }
            if (type == "text" && part.Get("text") is { } t && Py.Str(t).Trim().Length > 0)
                return Py.Head(Py.Str(t).Trim().Split('\n')[0].TrimEnd('\r'), 70);
        }
        return null;
    }

    // Path(p).name: the last part, Windows or POSIX separators, a trailing separator ignored.
    static string FileName(string p)
    {
        var t = p.TrimEnd('/', '\\');
        var i = t.LastIndexOfAny(['/', '\\']);
        return i >= 0 ? t[(i + 1)..] : t;
    }
}

/// <summary>What a job brief carries besides the job: the mission reference and the ship facts, shared with the
/// CLI's <c>vesper mission help</c> and <c>vesper live grid</c>.</summary>
public static class ShipFacts
{
    /// <summary>How long and how far a straight forward burn takes to reach the game's top speed (no gravity, no
    /// drag), or null without mass or forward thrust.</summary>
    public static string? TopSpeedRun(JsonNode? ship, double top = 300)
    {
        var mass = Py.Truthy(ship.Get("mass")) ? ship.GetNum("mass") : 0;
        var neg = ship.Get("max_thrust") is JsonObject mt && Py.Truthy(mt) ? mt.Get("negative") : null;
        var fwd = neg is JsonArray { Count: > 2 } a ? Py.Float(a[2]) : 0;
        if (mass <= 0 || fwd <= 0) return null;
        var acc = fwd / mass;
        var line = $"full speed {Py.F(top)} m/s: {Py.F(top / acc)} s and {Py.F(top * top / (2 * acc) / 1000, 1)} km of forward burn ({Py.F(acc, 1)} m/s\u00B2)";
        if (ship.Get("speed_limit") is { } lim && Py.Truthy(lim))
            line += $"; cockpit speed limiter on at {Py.F(Py.Float(lim))} m/s (missions lift it while they fly)";
        return line;
    }
}
