using SE2Vesper.Flight;
using SE2Vesper.Math;
using SE2Vesper.Planning;
using SE2Vesper.Ships;

namespace SE2Vesper.Missions;

public enum EventLevel { Info, Warning, Error }

public sealed record MissionEvent(long Seq, double Time, EventLevel Level, string Message, int? Step);

/// <summary>Where the drone goes back to.</summary>
public sealed record ResolvedHome
{
    public required V3 Position { get; init; }
    /// <summary>The connector to dock to at home, when home is a dock.</summary>
    public ConnectorInfo? Connector { get; init; }
    /// <summary>The drone connector that was docked at the start (preferred for docking back).</summary>
    public string? DroneConnectorId { get; init; }
    public required string Description { get; init; }
}

/// <summary>Shared state and world lookups for the steps of one mission.</summary>
internal sealed class MissionContext
{
    private const int MaxEvents = 1000;
    private readonly List<MissionEvent> _events = [];
    private long _seq;
    /// <summary>Things raycasts ran into that the bounding spheres did not cover, avoided on later legs.</summary>
    private readonly List<Obstacle> _learned = [];

    public required MissionSpec Spec { get; init; }
    public required IDrone Drone { get; init; }
    public required IWorld World { get; init; }
    public required FlightController Flight { get; init; }
    public OreLedger Ledger { get; } = new();
    public ResolvedHome? Home { get; set; }
    public int? CurrentStep { get; set; }
    /// <summary>Whether the current step flies with the game's inertial dampeners (see MissionSpec.DampenersFor).</summary>
    public bool Dampeners { get; set; } = true;
    public double StartTime { get; set; }
    /// <summary>Where the mission started and its heading (relative targets are measured in it).</summary>
    public (V3 Origin, Q Frame)? Heading { get; set; }

    /// <summary>
    /// The frame "ahead" means: forward along the way the ship moves (above 2 m/s), else its nose; up as close to the
    /// ship's up as that allows.
    /// </summary>
    public static (V3 Origin, Q Frame) HeadingFrame(ShipState s)
    {
        V3 v = s.LinearVelocity;
        V3 fwd = v.Length > 2 ? v.Normalized() : s.Orientation.Forward;
        V3 up = s.Orientation.Up.RejectFrom(fwd).LengthSquared > 1e-4 ? s.Orientation.Up : s.Orientation.Right;
        return (s.Position, Q.FromForwardUp(fwd, up));
    }
    public MissionLimits Limits => Spec.Limits;
    public double Elapsed => World.Time - StartTime;

    public IReadOnlyList<MissionEvent> Events => _events;
    public long LastSeq => _seq;

    public void Log(EventLevel level, string message)
    {
        _events.Add(new MissionEvent(++_seq, World.Time, level, message, CurrentStep));
        if (_events.Count > MaxEvents)
            _events.RemoveRange(0, _events.Count - MaxEvents);
    }

    public void Info(string message) => Log(EventLevel.Info, message);
    public void Warn(string message) => Log(EventLevel.Warning, message);

    /// <summary>Clearance to keep from obstacles: the drone's own size plus the mission's safe distance.</summary>
    public double Clearance(ShipState s) => s.Radius + Limits.SafeDistance;

    /// <summary>A step's speed: what it asks for, within limits.max_speed and the game's top speed.</summary>
    public double CruiseSpeed(double? requested) =>
        System.Math.Min(System.Math.Min(requested ?? Limits.MaxSpeed, Limits.MaxSpeed), World.MaxSpeed);

    public IReadOnlyList<Obstacle> ObstaclesAround(V3 a, V3 b)
    {
        V3 mid = (a + b) / 2;
        double radius = V3.Distance(a, b) / 2 + 5000;
        var list = World.Obstacles(mid, radius, Drone.Id)
            // Near a planet's surface its sphere means nothing (the terrain is far below the max hills): the raycasts
            // guard that leg. Whole planets in the way are still flown round.
            .Where(o => o.Kind != ObstacleKind.Planet || V3.Distance(a, o.Center) > o.Radius && V3.Distance(b, o.Center) > o.Radius)
            .ToList();
        list.AddRange(_learned);
        return list;
    }

    /// <summary>Obstacles around a whole curve (and what the raycasts taught this mission).</summary>
    public IReadOnlyList<Obstacle> ObstaclesNear(Curve curve)
    {
        V3 lo = curve[0], hi = curve[0];
        foreach (var p in curve.Samples)
        {
            lo = V3.Min(lo, p);
            hi = V3.Max(hi, p);
        }
        V3 mid = (lo + hi) / 2;
        var list = World.Obstacles(mid, (hi - lo).Length / 2 + 5000, Drone.Id)
            // Planets: as for legs, only whole planets count (the raycasts guard flights near their surface).
            .Where(o => o.Kind != ObstacleKind.Planet || V3.Distance(curve.Start, o.Center) > o.Radius && V3.Distance(curve.End, o.Center) > o.Radius)
            .ToList();
        list.AddRange(_learned);
        return list;
    }

    /// <summary>The point a face target means (looked up once, at the start of the step).</summary>
    public V3? ResolveFace(FaceSpec face, V3 from, V3? center, out string? error)
    {
        error = null;
        switch (face)
        {
            case FaceSpec.Point p:
                return p.Position;
            case FaceSpec.Center:
                if (center is null)
                    error = "\"face\": \"center\" only works on an orbit";
                return center;
            case FaceSpec.Asteroid a:
            {
                var o = FindAsteroid(a.Reference, from);
                if (o is null)
                    error = $"face: asteroid \"{a.Reference}\" not found";
                return o?.Center;
            }
            case FaceSpec.Grid g:
            {
                var o = FindGrid(g.Reference, from);
                if (o is null)
                    error = $"face: grid \"{g.Reference}\" not found";
                return o?.Center;
            }
            default:
                error = "unknown face target";
                return null;
        }
    }

    public void Learn(V3 point, double radius)
    {
        _learned.Add(new Obstacle { Id = $"learned-{_learned.Count + 1}", Kind = ObstacleKind.Grid, Center = point, Radius = radius, Name = "obstacle seen by raycast" });
    }

    public Obstacle? FindAsteroid(string reference, V3 near)
    {
        var all = World.Obstacles(near, 100_000, Drone.Id).Where(o => o.Kind == ObstacleKind.Asteroid).ToList();
        if (string.Equals(reference, "nearest", StringComparison.OrdinalIgnoreCase))
            return all.OrderBy(o => V3.Distance(near, o.Center) - o.Radius).FirstOrDefault();
        return all.FirstOrDefault(o => o.Id == reference)
               ?? all.FirstOrDefault(o => Names.Same(o.Name, reference));
    }

    public Obstacle? FindGrid(string reference, V3 near)
    {
        var all = World.Obstacles(near, 1_000_000, Drone.Id).Where(o => o.Kind == ObstacleKind.Grid).ToList();
        return all.FirstOrDefault(o => o.Id == reference)
               ?? all.Where(o => Names.Same(o.Name, reference)).OrderBy(o => V3.Distance(near, o.Center)).FirstOrDefault();
    }

    /// <summary>The point a goto target means, seen from <paramref name="from"/>. Null with an error when it does not resolve.</summary>
    public V3? ResolveTarget(TargetSpec target, V3 from, out string? error, out V3? approachDir)
    {
        error = null;
        approachDir = null;
        switch (target)
        {
            case TargetSpec.Point p:
                return p.Position;
            case TargetSpec.Relative r:
            {
                var (o, q) = Heading ?? HeadingFrame(Drone.Read());
                return o + q.Forward * r.Ahead + q.Right * r.Right + q.Up * r.Up;
            }
            case TargetSpec.Home:
                if (Home is null)
                {
                    error = "home is not known";
                    return null;
                }
                if (Home.Connector is { } hc)
                {
                    approachDir = hc.Forward;
                    return Docking.ApproachPoint(hc, Drone.Read());
                }
                return Home.Position;
            case TargetSpec.Asteroid a:
            {
                var o = FindAsteroid(a.Reference, from);
                if (o is null)
                {
                    error = a.Reference == "nearest" ? "no asteroid nearby" : $"asteroid \"{a.Reference}\" not found";
                    return null;
                }
                V3 dir = (from - o.Center).Normalized();
                return o.Center + (dir.LengthSquared > 0.5 ? dir : V3.Up) * (o.Radius + a.Distance);
            }
            case TargetSpec.Grid g:
            {
                var o = FindGrid(g.Reference, from);
                if (o is null)
                {
                    error = $"grid \"{g.Reference}\" not found";
                    return null;
                }
                V3 dir = (from - o.Center).Normalized();
                return o.Center + (dir.LengthSquared > 0.5 ? dir : V3.Up) * (o.Radius + g.Distance);
            }
            default:
                error = "unknown target";
                return null;
        }
    }
}

internal enum NavResult { Running, Arrived, Blocked, Stuck }

/// <summary>Flies a route of waypoints: path following, look-ahead raycasts and stuck detection.</summary>
internal sealed class Navigator
{
    private readonly List<V3> _route;
    private int _index;
    private readonly double _speed;
    private readonly double _finalRadius;
    private readonly double _finalSpeed;
    private readonly FaceMode _face;
    private readonly V3? _facePoint;
    private double _bestRemaining = double.PositiveInfinity;
    private double _bestTime;
    private int _ticks;

    public Navigator(IReadOnlyList<V3> route, double speed, double finalRadius, FaceMode face, double finalSpeed = 0.5, V3? facePoint = null)
    {
        _facePoint = facePoint;
        _route = [.. route];
        _speed = speed;
        _finalRadius = finalRadius;
        _finalSpeed = finalSpeed;
        _face = face;
    }

    public RayHit? LastHit { get; private set; }
    public IReadOnlyList<V3> Route => _route;
    public int Index => _index;
    public V3 Destination => _route[^1];

    /// <summary>Seconds without 2 m of progress before the leg counts as stuck.</summary>
    public double StuckAfter { get; init; } = 30;

    /// <summary>Arrival speed with dampeners off: what is left keeps drifting after the step.</summary>
    public const double UndampedArriveSpeed = 0.1;

    /// <summary>Speed (m/s) to pass the destination at, along the last leg, instead of stopping there.</summary>
    public double EndSpeed { get; init; }

    public static Navigator Plan(MissionContext ctx, ShipState s, V3 to, double speed, double finalRadius, FaceMode face, V3? approachDir = null, V3? facePoint = null, double endSpeed = 0)
    {
        var obstacles = ctx.ObstaclesAround(s.Position, to);
        var route = PathPlanner.Plan(s.Position, to, obstacles, ctx.Clearance(s), approachDir);
        return new Navigator(route, speed, finalRadius, face, facePoint: facePoint) { EndSpeed = endSpeed };
    }

    /// <summary>Direction of the last leg (from the waypoint before the destination, else from the ship).</summary>
    private V3 FinalDirection(ShipState s)
    {
        V3 from = _route.Count > 1 ? _route[^2] : _legStart ?? s.Position;
        V3 d = _route[^1] - from;
        return d.LengthSquared > 1e-6 ? d.Normalized() : s.LinearVelocity.Normalized();
    }

    private V3? _legStart;

    public NavResult Tick(MissionContext ctx, ShipState s, out FlightCommand command)
    {
        _ticks++;
        _legStart ??= s.Position;
        bool last = _index == _route.Count - 1;
        V3 wp = _route[_index];
        double endSpeed = last ? System.Math.Min(EndSpeed, _speed) : 0;
        var target = new FlightTarget
        {
            Position = wp,
            MaxSpeed = _speed,
            ArriveRadius = last ? _finalRadius : System.Math.Max(10, _speed * 0.5),
            // Without dampeners whatever speed is left stays (a drift): stop properly.
            ArriveSpeed = !last ? double.PositiveInfinity : ctx.Dampeners ? _finalSpeed : System.Math.Min(_finalSpeed, UndampedArriveSpeed),
            Face = _face,
            FacePoint = _facePoint,
            Dampeners = ctx.Dampeners,
            EndSpeed = endSpeed,
        };
        command = ctx.Flight.Compute(s, target, out var st);
        if (st.Arrived)
        {
            if (last)
            {
                // Through at speed: keep flying along the last leg (the next step, or a coast, takes it from here).
                command = endSpeed > 0
                    ? ctx.Flight.FlyVelocity(s, FinalDirection(s) * endSpeed, V3.Zero, null, ctx.Dampeners)
                    : ctx.Flight.Hold(s, ctx.Dampeners);
                return NavResult.Arrived;
            }
            _index++;
            return NavResult.Running;
        }

        double remaining = st.Distance + PathPlanner.Length(wp, _route.Skip(_index + 1).ToList());
        double now = ctx.World.Time;
        if (remaining < _bestRemaining - 2)
        {
            _bestRemaining = remaining;
            _bestTime = now;
        }
        else if (_bestTime == 0)
            _bestTime = now;
        else if (now - _bestTime > StuckAfter)
            return NavResult.Stuck;

        // Look ahead along the velocity every quarter second.
        double speed = s.LinearVelocity.Length;
        if (_ticks % 15 == 0 && speed > 1.5 && ctx.World.CanRaycast)
        {
            double look = ctx.Flight.StoppingDistance(s) * 1.5 + s.Radius + ctx.Limits.SafeDistance;
            look = System.Math.Min(look, st.Distance + (last ? -1 : s.Radius));
            if (look > 2)
            {
                V3 dir = s.LinearVelocity / speed;
                var hit = ctx.World.CastRay(s.Position, s.Position + dir * look, ctx.Drone.Id);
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
