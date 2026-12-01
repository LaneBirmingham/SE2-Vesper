using SE2Vesper.Flight;
using SE2Vesper.Math;
using SE2Vesper.Planning;
using SE2Vesper.Ships;

namespace SE2Vesper.Missions;

/// <summary>
/// Flies a <see cref="Curve"/> without stopping: pure pursuit of a point a little ahead on the curve, at the curve's
/// planned speed (which only drops where the curve is tight or near its end), with the same look-ahead raycasts and
/// stuck detection as a routed leg. Stops at the end, or leaves it at <see cref="EndSpeed"/> along the curve.
/// </summary>
internal sealed class CurveFollower
{
    /// <summary>Farther than this off the curve the follower gives up (something pushed the ship off).</summary>
    public const double MaxOffPath = 80;
    private readonly Curve _curve;
    private readonly double _cruise;
    private readonly double _finalRadius;
    private readonly Func<ShipState, double, Q?> _orientation;
    private double _s;
    private double _bestS = -1;
    private double _bestTime;
    private int _ticks;

    /// <param name="orientation">Wanted orientation for the ship at arc length s (null: keep the current one).</param>
    public CurveFollower(Curve curve, double cruise, double finalRadius, Func<ShipState, double, Q?> orientation, double startArc = 0)
    {
        _curve = curve;
        _cruise = cruise;
        _finalRadius = finalRadius;
        _orientation = orientation;
        _s = startArc;
    }

    public Curve Curve => _curve;
    /// <summary>How far along the curve the ship is (m).</summary>
    public double Arc => _s;
    public RayHit? LastHit { get; private set; }
    public double OffPath { get; private set; }
    public double StuckAfter { get; init; } = 30;
    /// <summary>Speed (m/s) to leave the end of the curve at, along its last direction; 0 stops at the end.</summary>
    public double EndSpeed { get; init; }
    /// <summary>Fly with the game's inertial dampeners (off: the controller brakes and holds against gravity).</summary>
    public bool Dampeners { get; init; } = true;

    /// <summary>The point <paramref name="s"/> meters along the curve, carried on straight past its end when it is left at speed.</summary>
    private V3 Ahead(double s) => EndSpeed > 0 && s > _curve.Length
        ? _curve.End + _curve.Tangent(_curve.Length) * (s - _curve.Length)
        : _curve.At(s);

    /// <summary>Forget progress timing (after a pause): the stuck clock starts again.</summary>
    public void Restart(double arc)
    {
        _s = arc;
        _bestS = -1;
    }

    public NavResult Tick(MissionContext ctx, ShipState s, out FlightCommand command)
    {
        _ticks++;
        double v = s.LinearVelocity.Length;
        _s = _curve.Nearest(s.Position, _s, System.Math.Max(60, v * 2 + 30));
        double remaining = _curve.Length - _s;
        OffPath = V3.Distance(s.Position, _curve.At(_s));
        Q? want = _orientation(s, _s);
        double now = ctx.World.Time;

        if (EndSpeed > 0 && remaining < System.Math.Max(1, v / 30))
        {
            // At the end at speed: carry straight on along the curve's last direction (the next step or a coast
            // takes it from here).
            command = ctx.Flight.FlyVelocity(s, _curve.Tangent(_curve.Length) * EndSpeed, V3.Zero, want, Dampeners);
            return NavResult.Arrived;
        }
        if (EndSpeed <= 0 && remaining < 12)
        {
            var target = new FlightTarget
            {
                Position = _curve.End, MaxSpeed = System.Math.Max(2, _curve.Limit(_curve.Count - 1) + 3), ArriveRadius = _finalRadius,
                Face = want is null ? FaceMode.Keep : FaceMode.Exact, Orientation = want, Dampeners = Dampeners,
                ArriveSpeed = Dampeners ? 0.5 : Navigator.UndampedArriveSpeed,
            };
            command = ctx.Flight.Compute(s, target, out var st);
            if (st.Arrived)
            {
                command = ctx.Flight.Hold(s, Dampeners);
                return NavResult.Arrived;
            }
        }
        else
        {
            double look = System.Math.Clamp(15 + v * 1.2, 15, 150);
            V3 aim = Ahead(_s + look) - s.Position;
            double limit = _cruise;
            for (int i = _curve.Index(_s), end = _curve.Index(_s + look); i <= end; i++)
                limit = System.Math.Min(limit, _curve.Limit(i));
            // Far off the curve, come back slower (the aim point is then mostly sideways).
            if (OffPath > 20)
                limit = System.Math.Min(limit, System.Math.Max(5, _cruise * 20 / OffPath));
            command = ctx.Flight.FlyVelocity(s, aim.Normalized() * System.Math.Max(1, limit), V3.Zero, want, Dampeners);
        }

        if (OffPath > MaxOffPath)
            return NavResult.Stuck;
        if (_bestS < 0 || _s > _bestS + 2)
        {
            _bestS = _s;
            _bestTime = now;
        }
        else if (now - _bestTime > StuckAfter)
            return NavResult.Stuck;

        if (_ticks % 15 == 0 && v > 1.5 && ctx.World.CanRaycast)
        {
            double look = ctx.Flight.StoppingDistance(s) * 1.5 + s.Radius + ctx.Limits.SafeDistance;
            if (EndSpeed <= 0)
                look = System.Math.Min(look, remaining + s.Radius);
            if (look > 2)
            {
                var hit = ctx.World.CastRay(s.Position, s.Position + s.LinearVelocity / v * look, ctx.Drone.Id);
                if (hit is { } h)
                {
                    LastHit = h;
                    command = FlightCommand.Hold;
                    return NavResult.Blocked;
                }
            }
        }
        return NavResult.Running;
    }
}

/// <summary>
/// A step that flies one continuous curve: built from where the ship is (blended into its motion), checked against
/// every known obstacle, entered by a routed leg when the direct blend would pass too close to something.
/// </summary>
internal abstract class CurveStep : StepRunner
{
    private Leg? _entry;
    private CurveFollower? _follow;
    private double _cruise;

    protected abstract double? RequestedSpeed { get; }
    protected abstract double FinalRadius { get; }
    /// <summary>Speed to leave the end of the curve at (0: stop there).</summary>
    protected virtual double EndSpeed => 0;

    /// <summary>
    /// The curve, from <paramref name="s"/>'s position when <paramref name="blend"/> (null when the ship already is
    /// where it starts), else from its first point. <paramref name="entry"/> is where a routed entry leg goes.
    /// </summary>
    protected abstract string? Build(MissionContext ctx, ShipState s, bool blend, out Curve? curve, out V3 entry);

    /// <summary>Wanted orientation at arc length <paramref name="arc"/> (null: keep).</summary>
    protected abstract Q? Orientation(ShipState s, double arc);

    /// <summary>Sideways acceleration the curve's speeds are planned with (m/s², before the safety margin).</summary>
    protected virtual double LateralAccel(ShipState s) => Thrusts.Lateral(s);

    public Curve? Curve => _follow?.Curve;
    public double Arc => _follow?.Arc ?? 0;
    public bool Entering => _entry is not null;
    /// <summary>Where the routed entry leg goes, when the curve is not entered straight from the ship.</summary>
    public V3? EntryPoint { get; private set; }

    public override string? Progress => _follow is { } f && _entry is null ? $"{f.Arc:0}/{f.Curve.Length:0} m" : _entry is not null ? "entering" : null;

    public override string? Start(MissionContext ctx, ShipState s)
    {
        _cruise = ctx.CruiseSpeed(RequestedSpeed);
        var err = Plan(ctx, s, out var curve, out var entry);
        if (err is not null)
            return err;
        _follow = new CurveFollower(curve!, _cruise, FinalRadius, Orientation) { EndSpeed = System.Math.Min(EndSpeed, _cruise), Dampeners = ctx.Dampeners };
        _entry = entry is { } e ? new Leg(e, _cruise, 15, FaceMode.Travel) : null;
        EntryPoint = entry;
        ctx.Flight.ResetLeg();
        ctx.Info($"{Describe}: {curve!.Length:0} m continuous{(entry is not null ? ", entered by a routed leg" : "")}");
        return null;
    }

    /// <summary>The curve to fly (and the entry point of a routed leg first, when the blend is not clear).</summary>
    internal string? Plan(MissionContext ctx, ShipState s, out Curve? curve, out V3? entry)
    {
        entry = null;
        double clearance = ctx.Clearance(s);
        var err = Build(ctx, s, blend: true, out curve, out var first);
        if (err is not null)
            return err;
        var obstacles = ctx.ObstaclesNear(curve!);
        if (curve!.FirstConflict(obstacles, clearance, leaving: V3.Distance(curve.Start, s.Position) < 5) is not null)
        {
            // Maybe only the lead-in from where the ship is: fly there on a routed leg, then the curve.
            err = Build(ctx, s, blend: false, out var direct, out _);
            if (err is not null)
                return err;
            if (direct!.FirstConflict(obstacles, clearance, leaving: V3.Distance(direct.Start, s.Position) < 5) is { } hit2)
                return Conflict(hit2);
            if (V3.Distance(s.Position, first) > 5)
                entry = first;
            curve = direct;
        }
        double mass = System.Math.Max(s.Mass, 1);
        double g = s.Gravity.Length;
        double brake = System.Math.Max(0.1, s.MaxThrust.Weakest / mass - g) * 0.55;
        double cruise = _cruise > 0 ? _cruise : ctx.CruiseSpeed(RequestedSpeed);
        curve.PlanSpeeds(cruise, System.Math.Max(0.1, LateralAccel(s) - g) * 0.5, brake, System.Math.Min(EndSpeed, cruise));
        return null;
    }

    private static string Conflict((Obstacle Obstacle, V3 Point, double Distance) c) =>
        $"the path passes {System.Math.Max(0, c.Distance):0} m from {c.Obstacle.Name ?? c.Obstacle.Id} at {c.Point} (too close; move it out or lower safe_distance)";

    /// <summary>After a pause: pick the curve up where the ship left it (a routed leg back to it when it is off).</summary>
    public override string? Resume(MissionContext ctx, ShipState s)
    {
        if (_follow is null)
            return Start(ctx, s);
        double arc = _follow.Curve.Nearest(s.Position, _follow.Arc, 200);
        V3 on = _follow.Curve.At(arc);
        _follow.Restart(arc);
        ctx.Flight.ResetLeg();
        _entry = V3.Distance(on, s.Position) > 30 ? new Leg(on, _cruise, 15, FaceMode.Travel) : null;
        return null;
    }

    public override StepTick Tick(MissionContext ctx, ShipState s)
    {
        if (_entry is not null)
        {
            var r = _entry.Tick(ctx, s, out var c);
            switch (r)
            {
                case NavResult.Arrived:
                    _entry = null;
                    _follow!.Restart(_follow.Curve.Nearest(s.Position, _follow.Arc, 200));
                    ctx.Flight.ResetLeg();
                    return StepTick.Run(c);
                case NavResult.Running:
                    return StepTick.Run(c);
                case NavResult.Stuck:
                    return StepTick.Fail("no progress for 30 s on the way to the path");
                default:
                    return StepTick.Fail("the way to the path is blocked");
            }
        }
        var nav = _follow!.Tick(ctx, s, out var cmd);
        switch (nav)
        {
            case NavResult.Arrived:
                return StepTick.Done(cmd);
            case NavResult.Running:
                return StepTick.Run(cmd);
            case NavResult.Blocked:
                var hit = _follow.LastHit!.Value;
                ctx.Learn(hit.Position, ctx.Clearance(s) + 10);
                return StepTick.Fail($"obstacle {hit.Distance:0} m ahead on the path (stopped)");
            default:
                return StepTick.Fail(_follow.OffPath > CurveFollower.MaxOffPath
                    ? $"pushed {_follow.OffPath:0} m off the path"
                    : "no progress for 30 s (out of thrust or power, or held by something?)");
        }
    }

    /// <summary>Up for a ship that faces along or at something: against gravity, else its own up.</summary>
    protected static V3 UpOf(ShipState s) => s.Gravity.LengthSquared > 0.01 ? -s.Gravity : s.Orientation.Up;

    protected Q? Facing(ShipState s, double arc, FaceMode face, V3? point, V3? up = null)
    {
        switch (face)
        {
            case FaceMode.Travel when _follow is { } f:
                return Q.FromForwardUp(f.Curve.Tangent(arc + 10), up ?? UpOf(s));
            case FaceMode.Point when point is { } p && V3.Distance(p, s.Position) > 1:
                return Q.FromForwardUp(p - s.Position, up ?? UpOf(s));
            default:
                return null;
        }
    }
}

/// <summary>A smooth curve through a list of points, flown without stopping at them.</summary>
internal sealed class PathStep(StepSpec.Path spec) : CurveStep
{
    private V3? _facePoint;

    public override string Describe => $"fly a path through {spec.Points.Count} points";
    protected override double? RequestedSpeed => spec.Speed;
    protected override double FinalRadius => spec.Radius;
    protected override double EndSpeed => spec.EndSpeed;

    protected override double LateralAccel(ShipState s) => spec.Face == FaceMode.Travel ? Thrusts.Lateral(s) : Thrusts.Weakest(s);

    public override string? Start(MissionContext ctx, ShipState s)
    {
        if (spec.FaceAt is { } f)
        {
            _facePoint = ctx.ResolveFace(f, s.Position, null, out var err);
            if (_facePoint is null)
                return err;
        }
        foreach (var p in spec.Points)
        {
            if (ctx.Home is { } home && ctx.Limits.MaxRange is { } mr && V3.Distance(home.Position, p) > mr)
                return $"path point {p} is {V3.Distance(home.Position, p):0} m from home, beyond max_range {mr:0} m";
        }
        return base.Start(ctx, s);
    }

    protected override string? Build(MissionContext ctx, ShipState s, bool blend, out Curve? curve, out V3 entry)
    {
        entry = spec.Points[0];
        var pts = new List<V3>();
        bool lead = blend && V3.Distance(s.Position, spec.Points[0]) > 5;
        if (lead)
            pts.Add(s.Position);
        pts.AddRange(spec.Points);
        if (pts.Count < 2)
        {
            curve = null;
            return "a path needs at least two points (or one away from the drone)";
        }
        V3 v = s.LinearVelocity;
        curve = Curve.Through(pts, lead && v.Length > 2 ? v : null);
        return null;
    }

    protected override Q? Orientation(ShipState s, double arc) => Facing(s, arc, spec.Face, _facePoint);
}

/// <summary>Circles a point (an asteroid), turning the orbit plane a little every loop, nose on the center by default.</summary>
internal sealed class OrbitStep(StepSpec.Orbit spec) : CurveStep
{
    /// <summary>Degrees of the orbit used to blend the ship's way in into the circle.</summary>
    private const double BlendDegrees = 50;
    private OrbitShape? _shape;
    private V3? _facePoint;
    private double _orbitStartArc;
    private string _what = "the point";

    public override string Describe => $"orbit {_what} {spec.Loops:0.##} times";
    protected override double? RequestedSpeed => spec.Speed;
    protected override double FinalRadius => 15;

    public OrbitShape? Shape => _shape;

    // Facing the center, the main thrusters (forward) hold the ship on the circle.
    protected override double LateralAccel(ShipState s) => spec.Face switch
    {
        FaceMode.Point when spec.FaceAt is null => System.Math.Max(Thrusts.Forward(s), Thrusts.Weakest(s)),
        FaceMode.Travel => Thrusts.Lateral(s),
        _ => Thrusts.Weakest(s),
    };

    public override string? Start(MissionContext ctx, ShipState s)
    {
        var err = Resolve(ctx, spec, s.Position, out var center, out var radius, out _what);
        if (err is not null)
            return err;
        if (ctx.Home is { } home && ctx.Limits.MaxRange is { } mr && V3.Distance(home.Position, center) > mr)
            return $"orbit center is {V3.Distance(home.Position, center):0} m from home, beyond max_range {mr:0} m";
        V3? axis = spec.Axis ?? (s.Gravity.LengthSquared > 0.01 ? -s.Gravity : null);
        _shape = OrbitShape.Create(center, radius, s.Position, axis, spec.Loops, spec.Turn);
        _facePoint = center;
        if (spec.FaceAt is { } f)
        {
            _facePoint = ctx.ResolveFace(f, s.Position, center, out err);
            if (_facePoint is null)
                return err;
        }
        return base.Start(ctx, s);
    }

    /// <summary>Center and orbit radius of an orbit step (shared with the mission check).</summary>
    internal static string? Resolve(MissionContext ctx, StepSpec.Orbit spec, V3 from, out V3 center, out double radius, out string what)
    {
        center = default;
        radius = 0;
        what = "the point";
        if (spec.Center is { } c)
        {
            center = c;
            radius = spec.Radius ?? 0;
            what = $"{c}";
        }
        else
        {
            var o = ctx.FindAsteroid(spec.Asteroid ?? "nearest", from);
            if (o is null)
                return spec.Asteroid is null or "nearest" ? "no asteroid nearby" : $"asteroid \"{spec.Asteroid}\" not found";
            center = o.Center;
            radius = spec.Radius ?? o.Radius + spec.Altitude;
            what = $"asteroid {o.Name ?? o.Id}";
        }
        if (radius < 5)
            return "the orbit radius must be at least 5 m";
        return null;
    }

    protected override string? Build(MissionContext ctx, ShipState s, bool blend, out Curve? curve, out V3 entry)
    {
        var o = _shape!;
        entry = o.EntryPoint;
        var orbit = o.ToCurve();
        double toEntry = V3.Distance(s.Position, o.EntryPoint);
        if (!blend || toEntry < 5)
        {
            _orbitStartArc = 0;
            curve = orbit;
            return null;
        }
        // Lead in from the ship through the first part of the orbit, then follow the orbit samples from there.
        double blendRad = BlendDegrees * System.Math.PI / 180;
        var ctrl = new List<V3> { s.Position };
        for (int k = 0; k <= 5; k++)
            ctrl.Add(o.At(blendRad * k / 5));
        V3 v = s.LinearVelocity;
        var lead = Curve.Through(ctrl, v.Length > 2 ? v : null);
        var dense = new List<V3>(lead.Samples);
        double blendArc = blendRad * o.Radius;
        for (int i = orbit.Index(blendArc) + 1; i < orbit.Count; i++)
            dense.Add(orbit[i]);
        curve = Curve.FromDense(dense);
        // Where the orbit proper starts on this curve (for the orbit angle and plane at a point).
        _orbitStartArc = System.Math.Max(0, lead.Length - blendArc);
        return null;
    }

    protected override Q? Orientation(ShipState s, double arc)
    {
        var o = _shape!;
        double phi = Curve is { } c ? o.TotalAngle * System.Math.Clamp((arc - _orbitStartArc) / System.Math.Max(1, c.Length - _orbitStartArc), 0, 1) : 0;
        V3 up = o.Normal(phi);
        return spec.Face switch
        {
            FaceMode.Point => Facing(s, arc, FaceMode.Point, _facePoint, up),
            FaceMode.Travel => Facing(s, arc, FaceMode.Travel, null, up),
            _ => null,
        };
    }

    public override string? Progress => base.Progress is { } p && Curve is { } c && !Entering
        ? $"loop {System.Math.Min(spec.Loops, spec.Loops * System.Math.Max(0, Arc - _orbitStartArc) / System.Math.Max(1, c.Length - _orbitStartArc)):0.0}/{spec.Loops:0.##}, {p}"
        : base.Progress;
}

/// <summary>Thrust a ship has for steering, from its six directions.</summary>
internal static class Thrusts
{
    private static double M(ShipState s) => System.Math.Max(s.Mass, 1);

    /// <summary>The weakest of the four sideways directions (left, right, up, down) in m/s².</summary>
    public static double Lateral(ShipState s) => System.Math.Min(
        System.Math.Min(s.MaxThrust.Positive.X, s.MaxThrust.Negative.X),
        System.Math.Min(s.MaxThrust.Positive.Y, s.MaxThrust.Negative.Y)) / M(s);

    /// <summary>Pushing forward (the main engines), m/s².</summary>
    public static double Forward(ShipState s) => s.MaxThrust.Negative.Z / M(s);

    public static double Weakest(ShipState s) => s.MaxThrust.Weakest / M(s);
}
