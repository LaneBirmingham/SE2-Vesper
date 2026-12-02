using System.Text.Json.Nodes;
using Vesper.Companion.Jobs;
using Vesper.Companion.Link;

namespace Vesper.Companion;

/// <summary>
/// What she and her jobs know of the live game, as text: the snapshot that
/// goes with every turn, the fuller situation a background job gets in its brief, and the small pieces of both.
/// </summary>
public static class Situation
{
    /// <summary>Calls one Vesper Link method: null arguments are left out.</summary>
    public static Task<JsonNode?> CallMethodAsync(this ILink link, string method, double timeout = 4.0, CancellationToken ct = default,
        params (string Key, JsonNode? Value)[] args)
    {
        var o = new JsonObject();
        foreach (var (k, v) in args)
            if (v is not null) o[k] = v;
        return link.CallAsync(method, o, TimeSpan.FromSeconds(timeout), ct);
    }

    /// <summary>A mission as she needs it.</summary>
    public static JsonObject CompactMission(JsonNode? m)
    {
        string[] keep = ["id", "name", "drone", "state", "reason", "step", "step_count", "step_kind", "activity", "progress",
            "speed", "battery", "distance_home", "finds"];
        var o = new JsonObject();
        if (m is not JsonObject mo) return o;
        foreach (var k in keep)
        {
            if (!mo.TryGetPropertyValue(k, out var v) || v is null) continue;
            if (v is JsonValue s && s.GetValueKind() == System.Text.Json.JsonValueKind.String && s.GetValue<string>().Length == 0) continue;
            if (v is JsonObject { Count: 0 }) continue;
            o[k] = v.DeepClone();
        }
        if (JsonNodeExt.IsFloat(o["speed"])) o["speed"] = Py.Round(Py.Float(o["speed"]), 1);
        if (JsonNodeExt.IsFloat(o["distance_home"])) o["distance_home"] = Py.Round(Py.Float(o["distance_home"]));
        return o;
    }

    /// <summary>The distance between two positions ([x, y, z] or {"x", "y", "z"}).</summary>
    public static double Dist(JsonNode? a, JsonNode? b)
    {
        var pa = Vec(a);
        var pb = Vec(b);
        var sum = 0.0;
        for (var i = 0; i < Math.Min(pa.Length, pb.Length); i++) sum += (pa[i] - pb[i]) * (pa[i] - pb[i]);
        return Math.Sqrt(sum);
    }

    static double[] Vec(JsonNode? p) =>
        p is JsonObject ? new[] { "x", "y", "z" }.Select(k => p.GetNum(k)).ToArray() : JsonNodeExt.Vec(p) ?? [];

    /// <summary>[x, y, z] rounded to meters, or "?".</summary>
    public static string Xyz(JsonNode? v) =>
        v is JsonArray { Count: 3 } a ? "[" + string.Join(", ", a.Select(x => Py.F(Py.Float(x)))) + "]" : "?";

    /// <summary>One line on what she knows right now: her scan, where the player is in it, the nearest known
    /// rocks.</summary>
    /// <summary>A distance as she should read it: metres under a kilometre ("0.0 km" for a rock 30 m off came out
    /// as "about 0 km"), kilometres with one decimal past that.</summary>
    public static string Distance(double metres) =>
        metres < 999.5 ? $"{Py.F(metres)} m" : $"{Py.F(metres / 1000, 1)} km";

    public static string Knowing(JsonNode? w, JsonNode? h, JsonNode? a)
    {
        var scan = Py.Truthy(a.Get("scan")) ? a.Get("scan") : new JsonObject();
        var rng = Py.Truthy(scan.Get("range")) ? Py.Float(scan.Get("range")) : 20000;
        var tops = h.Items("tables").Where(t => Py.Truthy(t.Get("position"))).Select(t => t.Get("position")).ToList();
        List<string> parts;
        if (tops.Count > 0)
        {
            parts = [$"{tops.Count} holo table(s) scanning {Py.F(rng / 1000)} km each"];
            if (Py.Truthy(w.Get("player_position")))
            {
                var d = tops.Min(t => Dist(w.Get("player_position"), t));
                parts.Add($"the player is {Distance(d)} from the nearest table ("
                          + (d <= rng ? "inside its scan" : "OUTSIDE every scan: blind to rocks around them") + ")");
            }
        }
        else
        {
            parts = ["no holo table: nothing is scanned"];
        }
        var bodies = a.Items("asteroids").ToList();
        var rocks = bodies.Where(r => Py.Str(r.Get("kind")).ToLowerInvariant() == "asteroid").ToList();
        parts.Add(rocks.Count > 0
            ? "nearest known asteroids to the player: " + string.Join(", ", rocks.Select(r =>
                $"{Py.Str(r.Get("id"))} {Distance(r.GetNum("surface_distance"))} ({Py.Str(r.Get("known_by"))})"))
            : "no asteroids known");
        parts.Add($"{(long)(Py.Truthy(scan.Get("charted")) ? Py.Float(scan.Get("charted")) : 0)} charted this session");
        var planets = bodies.Where(r => Py.Str(r.Get("kind")).ToLowerInvariant() == "planet")
            .Select(r => Py.Str(Py.Truthy(r.Get("name")) ? r.Get("name") : r.Get("id"))).ToList();
        if (planets.Count > 0) parts.Add("planets: " + string.Join(", ", planets));
        return "what you know now (your sensors): " + string.Join("; ", parts)
               + ". Past the scan only planets, stations, antenna ships and your own are known: the rest is unknown, not empty.";
    }

    static string Pct(JsonNode? x) => x is null ? "-" : Py.F(Py.Float(x) * 100) + "%";

    /// <summary>One ship in detail for a job: mass, thrust, speed, resources, connectors, ore detectors, the run to
    /// top speed.</summary>
    public static string ShipLine(JsonNode? r)
    {
        var s = Py.Truthy(r.Get("ship")) ? r.Get("ship") : new JsonObject();
        var t = Py.Truthy(s.Get("max_thrust")) ? s.Get("max_thrust") : JsonNode.Parse("""{"positive": [0, 0, 0], "negative": [0, 0, 0]}""");
        var v = JsonNodeExt.Vec(Py.Truthy(s.Get("linear_velocity")) ? s.Get("linear_velocity") : new JsonArray(0, 0, 0)) ?? [0, 0, 0];
        var speed = Math.Sqrt(v.Sum(x => x * x));
        var pos = JsonNodeExt.Vec(t.Get("positive")) ?? [0, 0, 0];
        var neg = JsonNodeExt.Vec(t.Get("negative")) ?? [0, 0, 0];
        var parts = new List<string>
        {
            $"ship {Py.Repr(s.Get("name"))} ({Py.Str(s.Get("id"))}): {Py.F(s.GetNum("mass") / 1000)} t, radius {Py.F(s.GetNum("radius"))} m, "
            + $"speed {Py.F(speed, 1)} m/s, dampeners {(Py.Truthy(s.Get("dampeners")) ? "on" : "off")}"
            + (Py.Truthy(s.Get("piloted")) ? ", PILOTED" : "") + $"; battery {Pct(s.Get("battery"))}, hydrogen {Pct(s.Get("hydrogen"))}",
            $"    thrust kN fwd {Py.F(neg[2] / 1000)} back {Py.F(pos[2] / 1000)} up {Py.F(pos[1] / 1000)} down {Py.F(neg[1] / 1000)} "
            + $"left {Py.F(neg[0] / 1000)} right {Py.F(pos[0] / 1000)}; gyros {Py.F(s.GetNum("max_torque") / 1000)} kNm",
        };
        var top = Py.Truthy(r.Get("max_speed")) ? Py.Float(r.Get("max_speed")) : 300;
        if (ShipFacts.TopSpeedRun(s, top) is { } run) parts.Add("    " + run);
        var cons = r.Items("connectors").Take(4).ToList();
        if (cons.Count > 0)
            parts.Add("    connectors: " + string.Join(", ", cons.Select(c => $"{Py.Repr(c.Get("name"))} {Py.Str(c.Get("status")).ToLowerInvariant()}")));
        var dets = r.Items("ore_detectors").Take(3).ToList();
        if (dets.Count > 0)
            parts.Add("    ore detectors: " + string.Join(", ", dets.Select(d => $"{Py.F(d.GetNum("range"))} m")));
        return string.Join("\n", parts);
    }

    /// <summary>The live game for a background job, so its agent can plan without re-reading it: the world, the ships
    /// near the player (the player's own ship and the nearest ones in detail), asteroids, holo tables,
    /// missions.</summary>
    public static async Task<string> DescribeAsync(ILink link, CancellationToken ct = default)
    {
        var o = new List<string>();
        try
        {
            var w = await link.CallMethodAsync("world.info", 2.5, ct);
            o.Add($"world {Py.Repr(w.Get("name"))}, player at {Xyz(w.Get("player_position"))}"
                  + (Py.Truthy(w.Get("player_grid_name")) ? $", aboard {Py.Repr(w.Get("player_grid_name"))}" : ", on foot")
                  + $"; game top speed {Py.F(w.GetNum("max_speed", 300))} m/s");
            var g = await link.CallMethodAsync("grids.list", 2.5, ct, ("radius", 6000), ("limit", 12));
            var grids = g.Items("grids").ToList();
            if (grids.Count > 0)
            {
                o.Add("grids near the player (name, id, kind, distance m, speed m/s, position):");
                o.AddRange(grids.Select(x =>
                    $"  {Py.Repr(x.Get("name"))} {Py.Str(x.Get("id"))} {(Py.Truthy(x.Get("is_static")) ? "station" : "ship")}"
                    + (Py.Truthy(x.Get("controlled")) ? " (player aboard)" : Py.Truthy(x.Get("piloted")) ? " (piloted)" : "")
                    + (Py.Str(x.Get("known_by")) == "antenna" ? " (known by antenna)" : "")
                    + $" {Py.F(x.GetNum("distance"))} {Py.F(x.GetNum("speed"), 1)} {Xyz(x.Get("position"))}"));
            }
            var ships = grids.Where(x => !Py.Truthy(x.Get("is_static")));
            var detail = ships.OrderBy(x => !Py.Truthy(x.Get("controlled"))).ThenBy(x => x.GetNum("distance")).Take(3);
            foreach (var x in detail)
            {
                try
                {
                    o.Add(ShipLine(await link.CallMethodAsync("grid.info", 2.5, ct, ("grid", x.Get("id")?.DeepClone()))));
                }
                catch (LinkException)
                {
                    // that one is not readable now: the rest still helps
                }
            }
            var a = await link.CallMethodAsync("asteroids.list", 2.5, ct, ("radius", 60000), ("limit", 8));
            var rocks = a.Items("asteroids").ToList();
            if (rocks.Count > 0)
            {
                o.Add("known asteroids/planets nearest the player (id, kind, center, radius m, surface distance m):");
                o.AddRange(rocks.Select(r =>
                    $"  {Py.Str(r.Get("id"))} {Py.Str(r.Get("kind")).ToLowerInvariant()}{(Py.Truthy(r.Get("name")) ? " " + Py.Repr(r.Get("name")) : "")} "
                    + $"{Xyz(r.Get("center"))} {Py.F(r.GetNum("radius"))} {Py.F(r.GetNum("surface_distance"))}"
                    + (Py.Str(r.Get("known_by")) == "charted" ? " (charted earlier, out of scan now)" : "")));
            }
            var h = await link.CallMethodAsync("holo.status", 2.5, ct);
            var tables = h.Items("tables").Select(t =>
                $"{Py.Repr(t.Get("name"))} on {Py.Repr(t.Get("grid"))} at {Xyz(t.Get("position"))}").ToList();
            o.Add("holo tables (each scans 20 km: asteroids are known only there or where one scanned before; "
                  + "plans may go farther but steer round nothing unknown): "
                  + (tables.Count > 0 ? string.Join(", ", tables) : "NONE: nothing is scanned, no asteroids are known"));
            var tops = h.Items("tables").Where(t => Py.Truthy(t.Get("position"))).Select(t => t.Get("position")).ToList();
            if (tops.Count > 0)
            {
                string ToTable(JsonNode? p)
                {
                    if (!Py.Truthy(p)) return "";
                    var d = tops.Min(t => Dist(p, t));
                    return $"{Distance(d)} from the table" + (d > 20000 ? " (beyond its scan)" : "");
                }
                var dists = grids.Select(x => $"{Py.Repr(x.Get("name"))} {ToTable(x.Get("position"))}")
                    .Concat(rocks.Select(r => $"{Py.Str(r.Get("id"))} {ToTable(r.Get("center"))}")).ToList();
                if (dists.Count > 0) o.Add("distance to the nearest holo table: " + string.Join("; ", dists));
            }
            var ms = (await link.CallMethodAsync("mission.status", 2.5, ct)).Items("missions");
            var active = ms.Where(m => Py.Truthy(m.Get("active"))).Select(m => (JsonNode?)CompactMission(m)).ToArray();
            o.Add("missions flying: " + (active.Length > 0 ? PyJson.Dumps(new JsonArray(active)) : "none"));
        }
        catch (LinkException e)
        {
            o.Add($"Vesper Link not answering ({e.Message}): read the game with the CLI");
        }
        return string.Join("\n", o);
    }
}
