using SE2Vesper.Flight;
using SE2Vesper.Math;
using SE2Vesper.Planning;
using SE2Vesper.Ships;

namespace SE2Vesper.Missions;

internal enum StepState { Running, Done, Failed }

internal readonly record struct StepTick(StepState State, FlightCommand Command, string? Error = null)
{
    public static StepTick Run(FlightCommand c) => new(StepState.Running, c);
    public static StepTick Done(FlightCommand c) => new(StepState.Done, c);
    public static StepTick Fail(string error) => new(StepState.Failed, FlightCommand.Hold, error);
}

internal abstract class StepRunner
{
    public abstract string Describe { get; }
    public virtual string? Progress => null;
    /// <summary>Prepare the step. Returns an error when it cannot run.</summary>
    public abstract string? Start(MissionContext ctx, ShipState s);
    public abstract StepTick Tick(MissionContext ctx, ShipState s);
    /// <summary>Continue after a pause (the pilot flew the ship meanwhile): plan again from where it is now.</summary>
    public virtual string? Resume(MissionContext ctx, ShipState s) => Start(ctx, s);

    public static string Relative(TargetSpec.Relative r)
    {
        var parts = new List<string>();
        if (r.Ahead != 0)
            parts.Add($"{Knowledge.Km(System.Math.Abs(r.Ahead))} {(r.Ahead > 0 ? "ahead" : "back")}");
        if (r.Right != 0)
            parts.Add($"{Knowledge.Km(System.Math.Abs(r.Right))} {(r.Right > 0 ? "right" : "left")}");
        if (r.Up != 0)
            parts.Add($"{Knowledge.Km(System.Math.Abs(r.Up))} {(r.Up > 0 ? "up" : "down")}");
        return parts.Count == 0 ? "nowhere (0 m)" : string.Join(", ", parts) + " of the start";
    }

    public static StepRunner Create(StepSpec spec) => spec switch
    {
        StepSpec.Undock u => new UndockStep(u),
        StepSpec.Goto g => new GotoStep(g.To, g.Speed, g.Radius, g.Face) { FaceAt = g.FaceAt, EndSpeed = g.EndSpeed },
        StepSpec.Path p => new PathStep(p),
        StepSpec.Orbit o => new OrbitStep(o),
        StepSpec.Survey v => new SurveyStep(v),
        StepSpec.Scan c => new HoldStep(c.Seconds, "scan"),
        StepSpec.Wait w => new HoldStep(w.Seconds, w.Dampeners == false ? "coast" : "wait"),
        StepSpec.Coast c => new CoastStep(c),
        StepSpec.Stop st => new StopStep(st),
        StepSpec.Mark m => new MarkStep(m),
        StepSpec.ReturnHome r => new GotoStep(new TargetSpec.Home(), r.Speed, 10, FaceMode.Travel) { IsReturn = true },
        StepSpec.Dock d => new DockStep(d),
        _ => throw new ArgumentOutOfRangeException(nameof(spec), spec.Kind),
    };
}

/// <summary>A planned flight to one point that retries around what the look-ahead raycasts find.</summary>
internal sealed class Leg
{
    private const int MaxBlocks = 3;
    private readonly V3 _to;
    private readonly double _speed;
    private readonly double _radius;
    private readonly FaceMode _face;
    private readonly V3? _approach;
    private readonly IReadOnlyList<V3>? _fixedRoute;
    private readonly V3? _facePoint;
    private readonly double _endSpeed;
    private Navigator? _nav;
    private int _blocks;
    private double _holdUntil = double.NegativeInfinity;
    private bool _replan;

    public Leg(V3 to, double speed, double radius, FaceMode face, V3? approachDir = null, IReadOnlyList<V3>? route = null, V3? facePoint = null, double endSpeed = 0)
    {
        _facePoint = facePoint;
        _endSpeed = endSpeed;
        _to = to;
        _speed = speed;
        _radius = radius;
        _face = face;
        _approach = approachDir;
        _fixedRoute = route;
    }

    public V3 To => _to;
    public Navigator? Navigator => _nav;

    public void Start(MissionContext ctx, ShipState s)
    {
        ctx.Flight.ResetLeg();
        _nav = _fixedRoute is not null && _blocks == 0
            ? new Navigator(_fixedRoute, _speed, _radius, _face, facePoint: _facePoint) { EndSpeed = _endSpeed }
            : Navigator.Plan(ctx, s, _to, _speed, _radius, _face, _approach, _facePoint, _endSpeed);
    }

    public NavResult Tick(MissionContext ctx, ShipState s, out FlightCommand cmd)
    {
        if (_nav is null)
            Start(ctx, s);
        if (ctx.World.Time < _holdUntil)
        {
            cmd = ctx.Flight.Hold(s);
            return NavResult.Running;
        }
        if (_replan)
        {
            _replan = false;
            Start(ctx, s);
        }
        var r = _nav!.Tick(ctx, s, out cmd);
        if (r == NavResult.Blocked)
        {
            var hit = _nav.LastHit!.Value;
            if (++_blocks > MaxBlocks)
                return NavResult.Blocked;
            ctx.Warn($"obstacle {hit.Distance:0} m ahead, stopping and re-routing ({_blocks}/{MaxBlocks})");
            ctx.Learn(hit.Position, ctx.Clearance(s) + 10);
            _holdUntil = ctx.World.Time + 2;
            _replan = true;
            cmd = FlightCommand.Hold;
            return NavResult.Running;
        }
        return r;
    }
}

internal sealed class UndockStep(StepSpec.Undock spec) : StepRunner
{
    private enum Phase { Release, Back }
    private Phase _phase;
    private string? _connectorId;
    private double _since;
    private Leg? _leg;

    public override string Describe => "undock";

    public override string? Start(MissionContext ctx, ShipState s)
    {
        var docked = ctx.Drone.Connectors().FirstOrDefault(c => c.Status == ConnectorStatus.Connected);
        _connectorId = docked?.Id;
        _phase = Phase.Release;
        _since = ctx.World.Time;
        _leg = null;
        if (docked is null)
            ctx.Info("not docked, nothing to undock");
        else if (!ctx.Drone.SetConnector(docked.Id, false, out var err))
            return $"could not unlock connector \"{docked.Name}\": {err}";
        return null;
    }

    public override string? Resume(MissionContext ctx, ShipState s) => Start(ctx, s);

    public override StepTick Tick(MissionContext ctx, ShipState s)
    {
        if (_connectorId is null)
            return StepTick.Done(ctx.Flight.Hold(s));
        var c = ctx.Drone.Connectors().FirstOrDefault(x => x.Id == _connectorId);
        if (c is null)
            return StepTick.Fail("the docked connector disappeared");
        if (_phase == Phase.Release)
        {
            if (c.Status == ConnectorStatus.Connected)
            {
                if (ctx.World.Time - _since > 5)
                    return StepTick.Fail($"connector \"{c.Name}\" did not unlock");
                return StepTick.Run(FlightCommand.Hold);
            }
            // Back straight out along the connector axis: away from where our connector faces.
            double clearance = spec.Clearance ?? s.Radius + 10;
            V3 to = s.Position - c.Forward.Normalized() * clearance;
            _leg = new Leg(to, System.Math.Min(5, ctx.Limits.MaxSpeed), 1.5, FaceMode.Keep, route: [to]);
            _phase = Phase.Back;
            ctx.Info($"unlocked \"{c.Name}\", backing out {clearance:0} m");
        }
        var r = _leg!.Tick(ctx, s, out var cmd);
        return r switch
        {
            NavResult.Arrived => StepTick.Done(cmd),
            NavResult.Running => StepTick.Run(cmd),
            NavResult.Stuck => StepTick.Fail("could not back away from the dock"),
            _ => StepTick.Fail("blocked while backing away from the dock"),
        };
    }
}

internal sealed class GotoStep(TargetSpec target, double? speed, double radius, FaceMode face) : StepRunner
{
    private Leg? _leg;
    public bool IsReturn { get; init; }
    /// <summary>Point the nose at this while flying (instead of <paramref name="face"/>).</summary>
    public FaceSpec? FaceAt { get; init; }
    /// <summary>Speed to reach the target at (along the last leg) instead of stopping.</summary>
    public double EndSpeed { get; init; }

    public override string Describe => IsReturn ? "return home" : target switch
    {
        TargetSpec.Point p => $"go to {p.Position}",
        TargetSpec.Asteroid a => $"go to {a.Distance:0} m from asteroid {a.Reference}",
        TargetSpec.Grid g => $"go to {g.Distance:0} m from {g.Reference}",
        TargetSpec.Relative r => $"go {Relative(r)}",
        _ => "go home",
    };

    public override string? Progress => _leg?.Navigator is { } n ? $"leg {n.Index + 1}/{n.Route.Count}" : null;

    public override string? Start(MissionContext ctx, ShipState s)
    {
        V3? to = ctx.ResolveTarget(target, s.Position, out var error, out var approach);
        if (to is null)
            return error;
        if (ctx.Home is { } home && ctx.Limits.MaxRange is { } mr && V3.Distance(home.Position, to.Value) > mr)
            return $"target is {V3.Distance(home.Position, to.Value):0} m from home, beyond max_range {mr:0} m";
        V3? facePoint = null;
        if (FaceAt is { } f && (facePoint = ctx.ResolveFace(f, s.Position, null, out var faceError)) is null)
            return faceError;
        _leg = new Leg(to.Value, ctx.CruiseSpeed(speed), radius, facePoint is null ? face : FaceMode.Point, approach, facePoint: facePoint, endSpeed: EndSpeed);
        _leg.Start(ctx, s);
        ctx.Info($"{Describe}: {PathPlanner.Length(s.Position, _leg.Navigator!.Route):0} m over {_leg.Navigator.Route.Count} legs");
        return null;
    }

    public override StepTick Tick(MissionContext ctx, ShipState s)
    {
        var r = _leg!.Tick(ctx, s, out var cmd);
        return r switch
        {
            NavResult.Arrived => StepTick.Done(cmd),
            NavResult.Running => StepTick.Run(cmd),
            NavResult.Stuck => StepTick.Fail("no progress for 30 s (out of thrust or power, or held by something?)"),
            _ => StepTick.Fail("path blocked; could not find a way round"),
        };
    }
}

/// <summary>Dampeners off, no input: the ship carries on at the velocity it has, for a distance or a time.</summary>
internal sealed class CoastStep(StepSpec.Coast spec) : StepRunner
{
    private V3 _from;
    private double _start;
    private double _travelled;

    public override string Describe => spec.Distance is { } d ? $"coast {Knowledge.Km(d)}" : $"coast {spec.Seconds:0} s";
    public override string? Progress => spec.Distance is { } d ? $"{Knowledge.Km(_travelled)} of {Knowledge.Km(d)}" : null;

    public override string? Start(MissionContext ctx, ShipState s)
    {
        if (s.LinearVelocity.Length < 0.5)
            return "nothing to coast with: the ship is not moving (give the step before an \"end_speed\")";
        _from = s.Position;
        _start = ctx.World.Time;
        ctx.Flight.ResetLeg();
        ctx.Info($"{Describe} at {s.LinearVelocity.Length:0} m/s, dampeners off");
        return null;
    }

    // A pause flown by the pilot: carry on counting from where it was left (the distance flown so far stays).
    public override string? Resume(MissionContext ctx, ShipState s)
    {
        double done = _travelled;
        var err = Start(ctx, s);
        _travelled = done;
        _from = s.Position;
        return err;
    }

    public override StepTick Tick(MissionContext ctx, ShipState s)
    {
        _travelled += V3.Distance(_from, s.Position);
        _from = s.Position;
        var cmd = ctx.Flight.Coast(s);
        bool done = spec.Distance is { } d ? _travelled >= d : ctx.World.Time - _start >= spec.Seconds;
        return done ? StepTick.Done(cmd) : StepTick.Run(cmd);
    }
}

/// <summary>Brake to a halt, turned so the strongest thrusters push against the motion ("turn around and burn").</summary>
internal sealed class StopStep(StepSpec.Stop spec) : StepRunner
{
    private Q? _brake;
    private double _ticks;

    public override string Describe => spec.Retrograde ? "turn around and brake to a stop" : "brake to a stop";

    public override string? Start(MissionContext ctx, ShipState s)
    {
        ctx.Flight.ResetLeg();
        _brake = null;
        _ticks = 0;
        ctx.Info($"{Describe} from {s.LinearVelocity.Length:0} m/s");
        return null;
    }

    public override StepTick Tick(MissionContext ctx, ShipState s)
    {
        V3 v = s.LinearVelocity;
        if (v.Length < 0.3)
            return StepTick.Done(ctx.Flight.Hold(s));
        // Re-aim now and then: the direction of motion barely changes while braking.
        if (spec.Retrograde && (_brake is null || _ticks++ % 30 == 0))
            _brake = BrakeAttitude(s, v);
        return StepTick.Run(ctx.Flight.FlyVelocity(s, V3.Zero, V3.Zero, spec.Retrograde ? _brake : null, dampeners: true));
    }

    /// <summary>The local direction the ship pushes hardest in (its main thrusters' push).</summary>
    internal static V3 StrongestPush(Thrust6 t)
    {
        V3 best = V3.Forward;
        double f = -1;
        for (int i = 0; i < 3; i++)
        {
            foreach (double sign in new[] { 1.0, -1.0 })
            {
                double x = t.Along(i, sign);
                if (x > f)
                {
                    f = x;
                    var axis = new double[3];
                    axis[i] = sign;
                    best = new V3(axis[0], axis[1], axis[2]);
                }
            }
        }
        return best;
    }

    /// <summary>The attitude nearest the current one whose strongest push points against <paramref name="velocity"/>.</summary>
    internal static Q BrakeAttitude(ShipState s, V3 velocity)
    {
        V3 push = s.ToWorld(StrongestPush(s.MaxThrust)).Normalized();
        V3 want = (-velocity).Normalized();
        double dot = System.Math.Clamp(V3.Dot(push, want), -1, 1);
        if (dot > 0.99999)
            return s.Orientation;
        V3 axis = V3.Cross(push, want);
        if (axis.LengthSquared < 1e-10)
            axis = push.AnyPerpendicular();
        return (Q.FromAxisAngle(axis, System.Math.Acos(dot)) * s.Orientation).Normalized();
    }
}

internal sealed class HoldStep(double seconds, string kind) : StepRunner
{
    private double _until;
    public override string Describe => $"{kind} {seconds:0} s";
    public override string? Progress => null;

    public override string? Start(MissionContext ctx, ShipState s)
    {
        _until = ctx.World.Time + seconds;
        ctx.Flight.ResetLeg();
        return null;
    }

    public override StepTick Tick(MissionContext ctx, ShipState s)
    {
        // Without dampeners a wait coasts: no input, the ship keeps the velocity it has.
        var cmd = ctx.Dampeners ? ctx.Flight.Hold(s) : ctx.Flight.Coast(s);
        return ctx.World.Time >= _until ? StepTick.Done(cmd) : StepTick.Run(cmd);
    }
}

internal sealed class MarkStep(StepSpec.Mark spec) : StepRunner
{
    public override string Describe => $"mark \"{spec.Name}\"";
    public override string? Start(MissionContext ctx, ShipState s) => null;

    public override StepTick Tick(MissionContext ctx, ShipState s)
    {
        V3 at = spec.At ?? s.Position;
        if (!ctx.World.AddMarker(spec.Name, spec.Description ?? $"Marked by {ctx.Spec.Name}", at))
            ctx.Warn($"could not add marker \"{spec.Name}\"");
        else
            ctx.Info($"marker \"{spec.Name}\" at {at}");
        // Keep the motion the step before left: a hold with dampeners, a coast without.
        return StepTick.Done(ctx.Dampeners ? ctx.Flight.Hold(s) : ctx.Flight.Coast(s));
    }
}
