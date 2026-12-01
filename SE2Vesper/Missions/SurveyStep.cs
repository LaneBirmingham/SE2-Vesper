using SE2Vesper.Flight;
using SE2Vesper.Math;
using SE2Vesper.Planning;
using SE2Vesper.Ships;

namespace SE2Vesper.Missions;

/// <summary>
/// Flies an ore survey around an asteroid: approach the near side outside its bounding sphere, measure the real
/// surface with a raycast, plan rings of waypoints at the standoff height, then visit them, following the surface
/// with a raycast at each waypoint and holding while the detectors scan. Without raycasts the drone stays outside
/// the bounding sphere.
/// </summary>
internal sealed class SurveyStep(StepSpec.Survey spec) : StepRunner
{
    private enum Phase { Approach, Transit, Settle, Dwell }

    private Phase _phase;
    private V3 _center;
    private double _boundRadius;
    private double _surface;
    private double _standoff;
    private double _range;
    private double _speed;
    private SurveyPattern? _pattern;
    private int _k;
    private Leg? _leg;
    private double _dwellUntil;
    private int _skipped;
    private int _settles;
    private string? _bodyName;

    public override string Describe => $"survey {_bodyName ?? spec.Asteroid ?? "area"}";
    public override string? Progress => _pattern is null ? "approaching" : $"waypoint {System.Math.Min(_k + 1, _pattern.Directions.Count)}/{_pattern.Directions.Count}";

    internal SurveyPattern? Pattern => _pattern;

    /// <summary>Resolve the body and the detector, shared with the mission check.</summary>
    internal static string? Resolve(MissionContext ctx, StepSpec.Survey spec, ShipState s, out V3 center, out double radius, out double range, out double standoff, out string name)
    {
        center = default;
        radius = 0;
        range = 0;
        standoff = 0;
        name = spec.Asteroid ?? "area";
        if (spec.Center is { } c)
        {
            center = c;
            radius = spec.Radius!.Value;
            name = $"area at {c}";
        }
        else
        {
            var o = ctx.FindAsteroid(spec.Asteroid ?? "nearest", s.Position);
            if (o is null)
                return spec.Asteroid is null or "nearest" ? "no asteroid nearby" : $"asteroid \"{spec.Asteroid}\" not found";
            center = o.Center;
            radius = o.Radius;
            name = o.Name ?? o.Id;
        }
        var detectors = ctx.Drone.OreDetectors();
        if (detectors.Count == 0)
            return $"{s.Name} has no ore detector";
        var working = detectors.Where(d => d.Working).ToList();
        if (working.Count == 0)
            return $"{s.Name}'s ore detectors are not working (off or unpowered)";
        range = working.Max(d => d.Range);
        standoff = spec.Standoff ?? System.Math.Clamp(range * 0.4, 20, range * 0.8);
        return null;
    }

    public override string? Start(MissionContext ctx, ShipState s)
    {
        string? err = Resolve(ctx, spec, s, out _center, out _boundRadius, out _range, out _standoff, out var name);
        if (err is not null)
            return err;
        _bodyName = name;
        if (_standoff < s.Radius + 5)
        {
            ctx.Warn($"standoff {_standoff:0} m is too close for a {s.Radius * 2:0} m drone, using {s.Radius + 5:0} m");
            _standoff = s.Radius + 5;
        }
        _speed = ctx.CruiseSpeed(spec.Speed ?? 20);
        _surface = _boundRadius;
        _pattern = null;
        _k = 0;
        _skipped = 0;
        // First stop: above the near side (or the side facing the chosen point), outside the bounding sphere.
        V3 pole = (spec.Facing ?? s.Position) - _center;
        if (pole.LengthSquared < 1)
            pole = V3.Up;
        V3 approach = _center + pole.Normalized() * SafeShell(s);
        _leg = new Leg(approach, ctx.CruiseSpeed(null), 5, FaceMode.Travel);
        _leg.Start(ctx, s);
        _phase = Phase.Approach;
        ctx.Info($"survey of {name}: approaching ({V3.Distance(s.Position, approach):0} m), detector range {_range:0} m, standoff {_standoff:0} m");
        return null;
    }

    public override string? Resume(MissionContext ctx, ShipState s)
    {
        if (_pattern is null)
            return Start(ctx, s);
        // Pick up at the current waypoint, coming in from wherever the pilot left the drone.
        BeginTransit(ctx, s, fromSafeShell: true);
        return null;
    }

    private double SafeShell(ShipState s) => _boundRadius + s.Radius + 5 + System.Math.Max(5, _standoff * 0.25);

    public override StepTick Tick(MissionContext ctx, ShipState s)
    {
        switch (_phase)
        {
            case Phase.Approach:
            {
                var r = _leg!.Tick(ctx, s, out var cmd);
                if (r == NavResult.Running)
                    return StepTick.Run(cmd);
                if (r != NavResult.Arrived)
                    return StepTick.Fail("could not reach the asteroid");
                PlanPattern(ctx, s);
                BeginTransit(ctx, s, fromSafeShell: false);
                return StepTick.Run(ctx.Flight.Hold(s));
            }
            case Phase.Transit:
            {
                var r = _leg!.Tick(ctx, s, out var cmd);
                if (r == NavResult.Running)
                    return StepTick.Run(cmd);
                if (r == NavResult.Arrived)
                {
                    _phase = Phase.Settle;
                    return StepTick.Run(cmd);
                }
                ctx.Warn($"skipping waypoint {_k + 1}: {(r == NavResult.Stuck ? "no progress" : "blocked")}");
                _skipped++;
                return Next(ctx, s);
            }
            case Phase.Settle:
            {
                // Follow the surface: measure the height straight down and move to the standoff height.
                if (ctx.World.CanRaycast && _settles < 2)
                {
                    var hit = ctx.World.CastRay(s.Position, _center, ctx.Drone.Id);
                    if (hit is { } h)
                    {
                        _surface = System.Math.Min(V3.Distance(h.Position, _center), _boundRadius);
                        if (System.Math.Abs(h.Distance - _standoff) > System.Math.Max(5, _standoff * 0.25))
                        {
                            _settles++;
                            V3 up = (s.Position - _center).Normalized();
                            V3 to = _center + up * (_surface + _standoff);
                            _leg = new Leg(to, System.Math.Min(_speed, 10), 3, FaceMode.Keep, route: [to]);
                            _leg.Start(ctx, s);
                            _phase = Phase.Transit; // arriving leads back here
                            return StepTick.Run(ctx.Flight.Hold(s));
                        }
                    }
                }
                _dwellUntil = ctx.World.Time + spec.Dwell;
                _phase = Phase.Dwell;
                return StepTick.Run(ctx.Flight.Hold(s));
            }
            case Phase.Dwell:
                if (ctx.World.Time < _dwellUntil)
                    return StepTick.Run(ctx.Flight.Hold(s));
                return Next(ctx, s);
        }
        return StepTick.Fail("bad survey state");
    }

    private StepTick Next(MissionContext ctx, ShipState s)
    {
        _k++;
        if (_k >= _pattern!.Directions.Count)
        {
            int finds = ctx.Ledger.Finds.Count;
            ctx.Info($"survey of {_bodyName} done: {_pattern.Directions.Count - _skipped}/{_pattern.Directions.Count} waypoints, {finds} ore finds so far");
            return StepTick.Done(ctx.Flight.Hold(s));
        }
        BeginTransit(ctx, s, fromSafeShell: false);
        return StepTick.Run(ctx.Flight.Hold(s));
    }

    private void PlanPattern(MissionContext ctx, ShipState s)
    {
        if (ctx.World.CanRaycast)
        {
            var hit = ctx.World.CastRay(s.Position, _center, ctx.Drone.Id);
            if (hit is { } h)
                _surface = System.Math.Min(V3.Distance(h.Position, _center), _boundRadius);
            else
                ctx.Warn("the probe raycast found no surface below; planning on the bounding sphere");
        }
        else
            ctx.Warn("raycasts unavailable: surveying outside the bounding sphere, detections may be sparse");
        double standoff = ctx.World.CanRaycast ? _standoff : SafeShell(s) - _surface;
        V3 pole = (spec.Facing ?? s.Position) - _center;
        _pattern = SurveyPlanner.Plan(_center, _surface, standoff, _range, _center + pole, spec.Cap, spec.MaxWaypoints);
        if (_pattern.Warning is { } w)
            ctx.Warn(w);
        ctx.Info($"survey plan: {_pattern.Directions.Count} waypoints, surface radius {_surface:0} m, tour {SurveyPlanner.TourLength(_pattern):0} m");
        _k = 0;
    }

    /// <summary>Route to waypoint k along an arc at a height that clears the surface, checked with raycasts.</summary>
    private void BeginTransit(MissionContext ctx, ShipState s, bool fromSafeShell)
    {
        var p = _pattern!;
        V3 dir = p.Directions[_k];
        double safe = SafeShell(s);
        double targetR = ctx.World.CanRaycast ? _surface + _standoff : safe;
        V3 target = _center + dir * targetR;
        double startR = V3.Distance(s.Position, _center);
        List<V3>? route = null;
        if (!fromSafeShell && ctx.World.CanRaycast)
        {
            // Arc between the current height and the target height; lift it until every segment is clear.
            double lift = 0;
            for (int attempt = 0; attempt < 5 && route is null; attempt++)
            {
                var arc = Arc(s.Position, target, startR + lift, targetR + lift);
                if (lift > 0)
                    arc.Add(target);
                if (Clear(ctx, s, s.Position, arc))
                    route = arc;
                lift = lift == 0 ? _standoff : lift * 2;
                if (startR + lift > safe && targetR + lift > safe)
                    break;
            }
        }
        if (route is null)
        {
            // Over the top: climb to the safe shell, cross on it, come down where the target is.
            route = [];
            if (startR < safe)
                route.Add(_center + (s.Position - _center).Normalized() * safe);
            route.AddRange(Arc(route.Count > 0 ? route[^1] : s.Position, _center + dir * safe, safe, safe));
            if (targetR < safe)
                route.Add(target);
        }
        _leg = new Leg(target, _speed, 3, FaceMode.Keep, route: route);
        _leg.Start(ctx, s);
        _phase = Phase.Transit;
        _settles = 0;
    }

    /// <summary>Points along the great circle from a to b, radius interpolated, every ~0.2 rad, ending at b's direction.</summary>
    private List<V3> Arc(V3 a, V3 b, double ra, double rb)
    {
        V3 ua = (a - _center).Normalized();
        V3 ub = (b - _center).Normalized();
        double angle = System.Math.Acos(System.Math.Clamp(V3.Dot(ua, ub), -1, 1));
        int n = System.Math.Max(1, (int)System.Math.Ceiling(angle / 0.2));
        var pts = new List<V3>(n);
        V3 axis = V3.Cross(ua, ub);
        if (axis.LengthSquared < 1e-12)
            axis = ua.AnyPerpendicular();
        for (int i = 1; i <= n; i++)
        {
            double t = (double)i / n;
            V3 u = Q.FromAxisAngle(axis, angle * t) * ua;
            pts.Add(_center + u * (ra + (rb - ra) * t));
        }
        return pts;
    }

    /// <summary>True when the drone's whole width fits along every segment of the route.</summary>
    private static bool Clear(MissionContext ctx, ShipState s, V3 from, IReadOnlyList<V3> route)
    {
        V3 a = from;
        foreach (var b in route)
        {
            V3 d = b - a;
            double len = d.Length;
            if (len > 0.5)
            {
                V3 f = d / len;
                V3 e1 = f.AnyPerpendicular() * s.Radius;
                V3 e2 = V3.Cross(f, e1.Normalized()) * s.Radius;
                foreach (V3 o in (ReadOnlySpan<V3>)[V3.Zero, e1, -e1, e2, -e2])
                {
                    if (ctx.World.CastRay(a + o, b + o + f * s.Radius, ctx.Drone.Id) is not null)
                        return false;
                }
            }
            a = b;
        }
        return true;
    }
}
