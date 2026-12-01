using System.Text.Json;
using SE2Vesper.Flight;
using SE2Vesper.Math;

namespace SE2Vesper.Missions;

/*
  A mission is JSON. Positions are world coordinates in meters, [x, y, z]. Only "drone" and "steps" are required.

  {
    "name": "Survey the nearest asteroid",
    "drone": "Scout",                          ship name or grid id
    "home": "auto",                            "auto" (default): the connector the drone starts docked to, else where
                                               it starts | {"connector": "Base/Dock Connector"} | {"position": [x,y,z]}
    "limits": {"max_speed": 40, "min_battery": 0.2, "min_hydrogen": 0.15, "max_duration": 3600,
               "safe_distance": 25},                optional "max_range": m from home (no limit by default)
    "on_pilot": "pause",                       a pilot takes the seat: "pause" (hand over; after they leave the drone
                                               waits for mission.resume, then flies a checked route back to where
                                               they took over and carries on) | "abort"
    "on_low_resources": "return",              "return" (fly home and dock) | "abort" (stop where it is)
    "on_failure": "stop",                      a step that fails: "stop" (hold where it is) | "return" (try going home)
    "mark_finds": true,                        add a GPS marker for every new ore find
    "dampeners": true,                         inertial dampeners for the flying steps (goto, path, orbit,
                                               return_home, wait); each of those takes its own "dampeners" too.
                                               Off: the autopilot brakes and holds against gravity itself, and a
                                               zero input coasts. Undock, dock, survey and scan always fly with them on
    "steps": [
      {"do": "undock"},
      {"do": "goto", "to": [x,y,z]},           or {"asteroid": "nearest"|id, "distance": 150} | {"grid": name|id,
                                               "distance": 100} | "home" | {"ahead": m, "right": m, "up": m} (from
                                               where the mission starts, along its heading: the way the ship moves,
                                               or its nose when still); options "speed", "radius", "face" ("travel",
                                               "keep", [x,y,z], {"asteroid": ...} or {"grid": ...}: nose on it),
                                               "end_speed" (m/s still flown at the target instead of stopping)
      {"do": "path", "points": [[x,y,z], ...]}, a smooth curve through the points flown without stopping (slower
                                               only where it is tight); options "speed", "radius", "face",
                                               "end_speed" (leave the last point at this speed along the curve)
      {"do": "orbit", "asteroid": "nearest"},  circle it ("center" + "radius" for a point): options "radius" (from
                                               the center), "altitude" (above the rock, default 150), "loops" (1),
                                               "turn" (degrees the orbit plane turns per loop), "axis", "speed",
                                               "face" ("center" default, "travel", "keep" or a target)
      {"do": "survey", "asteroid": "nearest"}, or "center" + "radius"; options "standoff", "cap", "facing",
                                               "max_waypoints", "dwell", "speed"
      {"do": "scan", "seconds": 10},           hold still and collect detections
      {"do": "wait", "seconds": 5},            with "dampeners": false it coasts instead of holding still
      {"do": "coast", "distance": 20000},      dampeners off, no input: carry on at the speed the step before left
                                               (its "end_speed"), for "distance" m or "seconds"
      {"do": "stop"},                          brake to a halt; "face": "retrograde" (default: turn the strongest
                                               thrusters against the motion, a flip and burn) or "keep"
      {"do": "mark", "name": "Ore field"},     GPS marker at the drone (or "at": [x,y,z])
      {"do": "return_home"},
      {"do": "dock"}                           options "connector" (the drone's), "target" (default: home connector)
    ]
  }

  Coasting: a mission whose last flying step has dampeners off ends with them still off and no input, so a path with
  "end_speed": 50 and "dampeners": false leaves the drone coasting at 50 m/s. Failed and aborted missions always
  release with dampeners on.
*/

/// <summary>What a pilot taking the seat does to a mission. Pause never resumes by itself: see MissionRunner.Resume.</summary>
public enum PilotPolicy { Pause, Abort }
public enum LowResourcePolicy { Return, Abort }
public enum FailurePolicy { Stop, Return }

public sealed record MissionLimits
{
    public double MaxSpeed { get; init; } = 40;
    public double MinBattery { get; init; } = 0.2;
    public double MinHydrogen { get; init; } = 0.15;
    public double MaxDuration { get; init; } = 3600;
    /// <summary>Farthest from home the drone may go (null: no limit).</summary>
    public double? MaxRange { get; init; }
    public double SafeDistance { get; init; } = 25;
}

public abstract record HomeSpec
{
    public sealed record Auto : HomeSpec;
    public sealed record Connector(string Reference) : HomeSpec;
    public sealed record Position(V3 Point) : HomeSpec;
}

/// <summary>Where a goto flies.</summary>
public abstract record TargetSpec
{
    public sealed record Point(V3 Position) : TargetSpec;
    /// <summary>The closest point <see cref="Distance"/> meters outside the asteroid's bounding sphere.</summary>
    public sealed record Asteroid(string Reference, double Distance) : TargetSpec;
    public sealed record Grid(string Reference, double Distance) : TargetSpec;
    public sealed record Home : TargetSpec;
    /// <summary>Meters from where the mission starts, in its heading frame (see MissionContext.Heading).</summary>
    public sealed record Relative(double Ahead, double Right, double Up) : TargetSpec;
}

/// <summary>What the nose points at while flying (beyond the plain travel and keep modes).</summary>
public abstract record FaceSpec
{
    public sealed record Point(V3 Position) : FaceSpec;
    public sealed record Asteroid(string Reference) : FaceSpec;
    public sealed record Grid(string Reference) : FaceSpec;
    /// <summary>The center of an orbit.</summary>
    public sealed record Center : FaceSpec;
}

public abstract record StepSpec
{
    public string? Label { get; init; }
    public abstract string Kind { get; }

    public sealed record Undock : StepSpec
    {
        public override string Kind => "undock";
        /// <summary>Meters to back away from the connector (default: drone radius + 10).</summary>
        public double? Clearance { get; init; }
    }

    public sealed record Goto : StepSpec
    {
        public override string Kind => "goto";
        public required TargetSpec To { get; init; }
        public double? Speed { get; init; }
        public double Radius { get; init; } = 5;
        public FaceMode Face { get; init; } = FaceMode.Travel;
        /// <summary>With <see cref="FaceMode.Point"/>: what to point at.</summary>
        public FaceSpec? FaceAt { get; init; }
        /// <summary>Speed (m/s) still flown when reaching the target, along the last leg; 0 stops there.</summary>
        public double EndSpeed { get; init; }
        public bool? Dampeners { get; init; }
    }

    /// <summary>A continuous flight through points: a smooth curve, no stop at the points.</summary>
    public sealed record Path : StepSpec
    {
        public override string Kind => "path";
        public required IReadOnlyList<V3> Points { get; init; }
        public double? Speed { get; init; }
        /// <summary>Arrival radius at the last point.</summary>
        public double Radius { get; init; } = 5;
        public FaceMode Face { get; init; } = FaceMode.Travel;
        public FaceSpec? FaceAt { get; init; }
        /// <summary>Speed (m/s) at the last point, along the curve's end; 0 stops there.</summary>
        public double EndSpeed { get; init; }
        public bool? Dampeners { get; init; }
    }

    /// <summary>Circling a point or an asteroid, the orbit plane turning by <see cref="Turn"/> degrees every loop.</summary>
    public sealed record Orbit : StepSpec
    {
        public override string Kind => "orbit";
        /// <summary>"nearest" or an asteroid id or name; null when <see cref="Center"/> is given.</summary>
        public string? Asteroid { get; init; }
        public V3? Center { get; init; }
        /// <summary>Orbit radius from the center (default for an asteroid: its radius + <see cref="Altitude"/>).</summary>
        public double? Radius { get; init; }
        public double Altitude { get; init; } = 150;
        public double Loops { get; init; } = 1;
        public double Turn { get; init; }
        /// <summary>Normal of the first loop's plane (default: against gravity, else world up).</summary>
        public V3? Axis { get; init; }
        public double? Speed { get; init; }
        /// <summary>Point (default, at <see cref="FaceAt"/> or the center), travel or keep.</summary>
        public FaceMode Face { get; init; } = FaceMode.Point;
        public FaceSpec? FaceAt { get; init; }
        public bool? Dampeners { get; init; }
    }

    public sealed record Survey : StepSpec
    {
        public override string Kind => "survey";
        /// <summary>"nearest" or an asteroid id; null when <see cref="Center"/> is given.</summary>
        public string? Asteroid { get; init; }
        public V3? Center { get; init; }
        public double? Radius { get; init; }
        /// <summary>Height above the surface to fly at (default: 40% of the detector range).</summary>
        public double? Standoff { get; init; }
        /// <summary>Angular size (degrees) of the surface cap to cover, centered on <see cref="Facing"/>; 180 = all.</summary>
        public double Cap { get; init; } = 180;
        /// <summary>Point whose direction from the asteroid centers the cap (default: where the drone is).</summary>
        public V3? Facing { get; init; }
        public int MaxWaypoints { get; init; } = 80;
        /// <summary>Seconds to hold at each waypoint while the detectors scan.</summary>
        public double Dwell { get; init; } = 2;
        public double? Speed { get; init; }
    }

    public sealed record Scan : StepSpec
    {
        public override string Kind => "scan";
        public double Seconds { get; init; } = 10;
    }

    public sealed record Wait : StepSpec
    {
        public override string Kind => "wait";
        public required double Seconds { get; init; }
        /// <summary>False: coast (no input, no dampening) for the time instead of holding still.</summary>
        public bool? Dampeners { get; init; }
    }

    /// <summary>Carry on at the speed the step before left, dampeners off, for a distance or a time.</summary>
    public sealed record Coast : StepSpec
    {
        public override string Kind => "coast";
        public double? Distance { get; init; }
        public double? Seconds { get; init; }
    }

    /// <summary>Brake to a halt, turned so the strongest thrusters push against the motion (or keeping the attitude).</summary>
    public sealed record Stop : StepSpec
    {
        public override string Kind => "stop";
        public bool Retrograde { get; init; } = true;
    }

    public sealed record Mark : StepSpec
    {
        public override string Kind => "mark";
        public required string Name { get; init; }
        public V3? At { get; init; }
        public string? Description { get; init; }
    }

    public sealed record ReturnHome : StepSpec
    {
        public override string Kind => "return_home";
        public double? Speed { get; init; }
        public bool? Dampeners { get; init; }
    }

    public sealed record Dock : StepSpec
    {
        public override string Kind => "dock";
        /// <summary>The drone's connector (name or id); default: the one that fits best.</summary>
        public string? Connector { get; init; }
        /// <summary>Connector to dock to ("ship/connector" or id); default: the home connector.</summary>
        public string? Target { get; init; }
        public double ApproachSpeed { get; init; } = 1.5;
    }
}

public sealed record MissionSpec
{
    public string Name { get; init; } = "Mission";
    public required string Drone { get; init; }
    public HomeSpec Home { get; init; } = new HomeSpec.Auto();
    public MissionLimits Limits { get; init; } = new();
    public PilotPolicy OnPilot { get; init; } = PilotPolicy.Pause;
    public LowResourcePolicy OnLowResources { get; init; } = LowResourcePolicy.Return;
    public FailurePolicy OnFailure { get; init; } = FailurePolicy.Stop;
    public bool MarkFinds { get; init; } = true;
    /// <summary>Inertial dampeners for the flying steps that do not say (see the format above).</summary>
    public bool Dampeners { get; init; } = true;
    public required IReadOnlyList<StepSpec> Steps { get; init; }

    /// <summary>
    /// Dampeners a step flies with: its own or the mission's for the flying steps, on for the precise ones, and
    /// <paramref name="current"/> (unchanged) for a mark.
    /// </summary>
    public bool DampenersFor(StepSpec step, bool current) => step switch
    {
        StepSpec.Goto g => g.Dampeners ?? Dampeners,
        StepSpec.Path p => p.Dampeners ?? Dampeners,
        StepSpec.Orbit o => o.Dampeners ?? Dampeners,
        StepSpec.ReturnHome r => r.Dampeners ?? Dampeners,
        StepSpec.Wait w => w.Dampeners ?? Dampeners,
        StepSpec.Mark => current,
        StepSpec.Coast => false,
        _ => true,
    };

    public const int MaxSteps = 200;

    public static readonly IReadOnlyList<string> StepKinds = ["undock", "goto", "path", "orbit", "survey", "scan", "wait", "coast", "stop", "mark", "return_home", "dock"];

    private static readonly Dictionary<string, FaceMode> FaceModes = new()
    {
        ["travel"] = FaceMode.Travel, ["keep"] = FaceMode.Keep,
    };

    public static MissionSpec? Parse(string json, out List<string> errors)
    {
        errors = [];
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        }
        catch (JsonException e)
        {
            errors.Add($"not valid JSON: {e.Message}");
            return null;
        }
        using (doc)
            return Parse(doc.RootElement, errors);
    }

    public static MissionSpec? Parse(JsonElement root, List<string> errors)
    {
        int before = errors.Count;
        var r = SpecReader.Open(root, "", errors);
        if (r is null)
            return null;

        string name = r.Str("name") ?? "Mission";
        string? drone = r.Str("drone", required: true);
        HomeSpec home = ParseHome(r);
        MissionLimits limits = ParseLimits(r);
        var onPilot = r.Enum("on_pilot", new Dictionary<string, PilotPolicy> { ["pause"] = PilotPolicy.Pause, ["abort"] = PilotPolicy.Abort }) ?? PilotPolicy.Pause;
        var onLow = r.Enum("on_low_resources", new Dictionary<string, LowResourcePolicy> { ["return"] = LowResourcePolicy.Return, ["abort"] = LowResourcePolicy.Abort }) ?? LowResourcePolicy.Return;
        var onFailure = r.Enum("on_failure", new Dictionary<string, FailurePolicy> { ["stop"] = FailurePolicy.Stop, ["return"] = FailurePolicy.Return }) ?? FailurePolicy.Stop;
        bool markFinds = r.Bool("mark_finds") ?? true;
        bool dampeners = r.Bool("dampeners") ?? true;

        var steps = new List<StepSpec>();
        if (!r.TryGet("steps", out var stepsEl))
            r.Error("steps", "is required");
        else if (stepsEl.ValueKind != JsonValueKind.Array || stepsEl.GetArrayLength() == 0)
            r.Error("steps", "must be a non-empty list");
        else if (stepsEl.GetArrayLength() > MaxSteps)
            r.Error("steps", $"at most {MaxSteps} steps");
        else
        {
            int i = 0;
            foreach (var el in stepsEl.EnumerateArray())
            {
                var step = ParseStep(el, $"steps[{i}]", errors);
                if (step is not null)
                    steps.Add(step);
                i++;
            }
        }
        r.RejectUnknown("$schema", "comment");

        if (errors.Count > before || drone is null)
            return null;
        return new MissionSpec
        {
            Name = name, Drone = drone, Home = home, Limits = limits, OnPilot = onPilot, OnLowResources = onLow, OnFailure = onFailure,
            MarkFinds = markFinds, Dampeners = dampeners, Steps = steps,
        };
    }

    private static HomeSpec ParseHome(SpecReader r)
    {
        if (!r.TryGet("home", out var el))
            return new HomeSpec.Auto();
        if (el.ValueKind == JsonValueKind.String)
        {
            if (string.Equals(el.GetString(), "auto", StringComparison.OrdinalIgnoreCase))
                return new HomeSpec.Auto();
            r.Error("home", "must be \"auto\", {\"connector\": ...} or {\"position\": [x, y, z]}");
            return new HomeSpec.Auto();
        }
        var h = SpecReader.Open(el, r.At("home"), r.Errors);
        if (h is null)
            return new HomeSpec.Auto();
        HomeSpec result = new HomeSpec.Auto();
        if (h.Has("connector"))
            result = h.Str("connector") is { } c ? new HomeSpec.Connector(c) : result;
        else if (h.Has("position"))
            result = h.Vec("position") is { } p ? new HomeSpec.Position(p) : result;
        else
            r.Error("home", "needs \"connector\" or \"position\"");
        h.RejectUnknown();
        return result;
    }

    private static MissionLimits ParseLimits(SpecReader r)
    {
        var limits = new MissionLimits();
        if (!r.TryGet("limits", out var el))
            return limits;
        var l = SpecReader.Open(el, r.At("limits"), r.Errors);
        if (l is null)
            return limits;
        limits = new MissionLimits
        {
            MaxSpeed = l.Num("max_speed", 1, 500) ?? limits.MaxSpeed,
            MinBattery = l.Num("min_battery", 0, 0.95) ?? limits.MinBattery,
            MinHydrogen = l.Num("min_hydrogen", 0, 0.95) ?? limits.MinHydrogen,
            MaxDuration = l.Num("max_duration", 10, 7 * 24 * 3600) ?? limits.MaxDuration,
            MaxRange = l.Num("max_range", 50, 1e9) ?? limits.MaxRange,
            SafeDistance = l.Num("safe_distance", 2, 1000) ?? limits.SafeDistance,
        };
        l.RejectUnknown();
        return limits;
    }

    private static StepSpec? ParseStep(JsonElement el, string path, List<string> errors)
    {
        int before = errors.Count;
        var s = SpecReader.Open(el, path, errors);
        if (s is null)
            return null;
        string? kind = s.Str("do", required: true)?.ToLowerInvariant();
        string? label = s.Str("label");
        StepSpec? step = kind switch
        {
            null => null,
            "undock" => new StepSpec.Undock { Clearance = s.Num("clearance", 1, 1000) },
            "goto" => ParseGoto(s),
            "path" => ParsePath(s),
            "orbit" => ParseOrbit(s),
            "survey" => ParseSurvey(s),
            "scan" => new StepSpec.Scan { Seconds = s.Num("seconds", 0, 3600) ?? 10 },
            "wait" => s.Num("seconds", 0, 24 * 3600, required: true) is { } w ? new StepSpec.Wait { Seconds = w, Dampeners = s.Bool("dampeners") } : null,
            "coast" => ParseCoast(s),
            "stop" => ParseStop(s),
            "mark" => s.Str("name", required: true) is { } n ? new StepSpec.Mark { Name = n, At = s.Vec("at"), Description = s.Str("description") } : null,
            "return_home" => new StepSpec.ReturnHome { Speed = s.Num("speed", 0.5, 500, exclusiveMin: true), Dampeners = s.Bool("dampeners") },
            "dock" => new StepSpec.Dock
            {
                Connector = s.Str("connector"),
                Target = s.Str("target"),
                ApproachSpeed = s.Num("approach_speed", 0.1, 10) ?? 1.5,
            },
            _ => Unknown(s, kind),
        };
        if (kind is not null && StepKinds.Contains(kind))
            s.RejectUnknown();
        if (errors.Count > before || step is null)
            return null;
        return step with { Label = label };

        static StepSpec? Unknown(SpecReader s, string kind)
        {
            s.Error("do", $"unknown step \"{kind}\" ({string.Join(", ", StepKinds)})");
            return null;
        }
    }

    private static StepSpec? ParseCoast(SpecReader s)
    {
        var d = s.Num("distance", 1, 1e9);
        var t = s.Num("seconds", 0.1, 7 * 24 * 3600);
        if (d is null && t is null)
        {
            s.Error("distance", "coast needs \"distance\" (m) or \"seconds\"");
            return null;
        }
        return new StepSpec.Coast { Distance = d, Seconds = t };
    }

    private static StepSpec? ParseStop(SpecReader s)
    {
        string? face = s.Str("face")?.ToLowerInvariant();
        if (face is not (null or "retrograde" or "keep"))
        {
            s.Error("face", "must be \"retrograde\" or \"keep\"");
            return null;
        }
        return new StepSpec.Stop { Retrograde = face != "keep" };
    }

    private static StepSpec? ParseGoto(SpecReader s)
    {
        TargetSpec? to = null;
        if (!s.TryGet("to", out var el))
            s.Error("to", "is required");
        else if (el.ValueKind == JsonValueKind.String && string.Equals(el.GetString(), "home", StringComparison.OrdinalIgnoreCase))
            to = new TargetSpec.Home();
        else if (el.ValueKind == JsonValueKind.Array)
            to = SpecReader.ReadVec(el, s.At("to"), s.Errors) is { } p ? new TargetSpec.Point(p) : null;
        else if (SpecReader.Open(el, s.At("to"), s.Errors) is { } t)
        {
            double dist = t.Num("distance", 0, 100000) ?? 150;
            if (t.Has("asteroid"))
                to = t.Str("asteroid") is { } a ? new TargetSpec.Asteroid(a, dist) : null;
            else if (t.Has("grid"))
                to = t.Str("grid") is { } g ? new TargetSpec.Grid(g, dist) : null;
            else if (t.Has("position"))
                to = t.Vec("position") is { } p ? new TargetSpec.Point(p) : null;
            else if (t.Has("ahead") || t.Has("right") || t.Has("up"))
                to = new TargetSpec.Relative(t.Num("ahead", -1e8, 1e8) ?? 0, t.Num("right", -1e8, 1e8) ?? 0, t.Num("up", -1e8, 1e8) ?? 0);
            else
                s.Error("to", "needs [x, y, z], \"home\", {\"asteroid\": ...}, {\"grid\": ...}, {\"position\": ...} or {\"ahead\": m, \"right\": m, \"up\": m}");
            t.RejectUnknown();
        }
        var speed = s.Num("speed", 0.5, 500, exclusiveMin: true);
        var radius = s.Num("radius", 0.5, 10000) ?? 5;
        var (face, faceAt) = ParseFace(s, FaceMode.Travel, orbit: false);
        double endSpeed = s.Num("end_speed", 0, 500) ?? 0;
        return to is null ? null : new StepSpec.Goto
        {
            To = to, Speed = speed, Radius = radius, Face = face, FaceAt = faceAt, EndSpeed = endSpeed, Dampeners = s.Bool("dampeners"),
        };
    }

    /// <summary>"face": "travel" | "keep" | ("center" on an orbit) | [x, y, z] | {"asteroid": ...} | {"grid": ...} | {"position": [...]}.</summary>
    private static (FaceMode, FaceSpec?) ParseFace(SpecReader s, FaceMode fallback, bool orbit)
    {
        if (!s.TryGet("face", out var el))
            return (fallback, null);
        string expected = orbit
            ? "must be \"center\", \"travel\", \"keep\", [x, y, z], {\"asteroid\": ...} or {\"grid\": ...}"
            : "must be \"travel\", \"keep\", [x, y, z], {\"asteroid\": ...} or {\"grid\": ...}";
        switch (el.ValueKind)
        {
            case JsonValueKind.String:
            {
                string v = el.GetString()!.ToLowerInvariant();
                if (FaceModes.TryGetValue(v, out var m))
                    return (m, null);
                if (orbit && v == "center")
                    return (FaceMode.Point, null);
                s.Error("face", expected);
                return (fallback, null);
            }
            case JsonValueKind.Array:
                return SpecReader.ReadVec(el, s.At("face"), s.Errors) is { } p ? (FaceMode.Point, new FaceSpec.Point(p)) : (fallback, null);
            case JsonValueKind.Object:
            {
                var f = SpecReader.Open(el, s.At("face"), s.Errors);
                if (f is null)
                    return (fallback, null);
                FaceSpec? spec = null;
                if (f.Has("asteroid"))
                    spec = f.Str("asteroid") is { } a ? new FaceSpec.Asteroid(a) : null;
                else if (f.Has("grid"))
                    spec = f.Str("grid") is { } g ? new FaceSpec.Grid(g) : null;
                else if (f.Has("position"))
                    spec = f.Vec("position") is { } pos ? new FaceSpec.Point(pos) : null;
                else
                    s.Error("face", expected);
                f.RejectUnknown();
                return spec is null ? (fallback, null) : (FaceMode.Point, spec);
            }
            default:
                s.Error("face", expected);
                return (fallback, null);
        }
    }

    private static StepSpec? ParsePath(SpecReader s)
    {
        var points = new List<V3>();
        if (!s.TryGet("points", out var el))
            s.Error("points", "is required");
        else if (el.ValueKind != JsonValueKind.Array || el.GetArrayLength() == 0)
            s.Error("points", "must be a non-empty list of [x, y, z]");
        else if (el.GetArrayLength() > 500)
            s.Error("points", "at most 500 points");
        else
        {
            int i = 0;
            foreach (var p in el.EnumerateArray())
            {
                if (SpecReader.ReadVec(p, $"{s.At("points")}[{i}]", s.Errors) is { } v)
                    points.Add(v);
                i++;
            }
        }
        var speed = s.Num("speed", 0.5, 500, exclusiveMin: true);
        var radius = s.Num("radius", 0.5, 10000) ?? 5;
        var (face, faceAt) = ParseFace(s, FaceMode.Travel, orbit: false);
        double endSpeed = s.Num("end_speed", 0, 500) ?? 0;
        return points.Count == 0 ? null : new StepSpec.Path
        {
            Points = points, Speed = speed, Radius = radius, Face = face, FaceAt = faceAt, EndSpeed = endSpeed, Dampeners = s.Bool("dampeners"),
        };
    }

    private static StepSpec? ParseOrbit(SpecReader s)
    {
        string? asteroid = s.Str("asteroid");
        V3? center = s.Vec("center");
        double? radius = s.Num("radius", 5, 1e6);
        if (asteroid is not null && center is not null)
            s.Error("center", "give either \"asteroid\" or \"center\" + \"radius\", not both");
        if (center is not null && radius is null)
            s.Error("radius", "is required with \"center\" (the orbit radius in meters)");
        var (face, faceAt) = ParseFace(s, FaceMode.Point, orbit: true);
        return new StepSpec.Orbit
        {
            Asteroid = center is null ? asteroid ?? "nearest" : null,
            Center = center,
            Radius = radius,
            Altitude = s.Num("altitude", 5, 100000) ?? 150,
            Loops = s.Num("loops", 0.05, 100) ?? 1,
            Turn = s.Num("turn", -180, 180) ?? 0,
            Axis = s.Vec("axis") is { } a && a.LengthSquared > 1e-9 ? a : null,
            Speed = s.Num("speed", 0.5, 500, exclusiveMin: true),
            Face = face,
            FaceAt = faceAt,
            Dampeners = s.Bool("dampeners"),
        };
    }

    private static StepSpec? ParseSurvey(SpecReader s)
    {
        string? asteroid = s.Str("asteroid");
        V3? center = s.Vec("center");
        double? radius = s.Num("radius", 1, 1e6, exclusiveMin: true);
        if (asteroid is null && center is null)
            asteroid = "nearest";
        if (asteroid is not null && center is not null)
            s.Error("center", "give either \"asteroid\" or \"center\" + \"radius\", not both");
        if (center is not null && radius is null)
            s.Error("radius", "is required with \"center\" (the body's radius in meters)");
        return new StepSpec.Survey
        {
            Asteroid = center is null ? asteroid : null,
            Center = center,
            Radius = radius,
            Standoff = s.Num("standoff", 5, 5000),
            Cap = s.Num("cap", 5, 180) ?? 180,
            Facing = s.Vec("facing"),
            MaxWaypoints = s.Int("max_waypoints", 1, 2000) ?? 80,
            Dwell = s.Num("dwell", 0, 600) ?? 2,
            Speed = s.Num("speed", 0.5, 500, exclusiveMin: true),
        };
    }
}
