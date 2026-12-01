using SE2Vesper.Flight;
using SE2Vesper.Math;
using SE2Vesper.Ships;

namespace SE2Vesper.Missions;

/// <summary>
/// Docks to a connector: fly to a point on the base connector's axis, turn so the drone's connector faces it, slide in
/// along the axis, lock. Retries the final approach twice.
/// </summary>
internal sealed class DockStep(StepSpec.Dock spec) : StepRunner
{
    private enum Phase { Approach, Align, Final, Lock }
    private const int MaxAttempts = 3;

    private Phase _phase;
    private ConnectorInfo _base = null!;
    private string _droneConnectorId = "";
    private V3 _localOffset, _localForward, _localUp;
    private Leg? _leg;
    private double _phaseStart;
    private double _lastConnectTry;
    private double _lockStart;
    private int _attempt;
    private bool _skip;

    public override string Describe => _skip ? "dock (no dock at home)" : $"dock to {(_base is null ? spec.Target ?? "home" : $"{_base.GridName}/{_base.Name}")}";
    public override string? Progress => _phase.ToString().ToLowerInvariant() + (_attempt > 1 ? $" (attempt {_attempt})" : "");

    public override string? Start(MissionContext ctx, ShipState s)
    {
        _skip = false;
        if (spec.Target is null && ctx.Home?.Connector is null)
        {
            // Home is a position: return_home already brought the drone there.
            ctx.Info("home is not a dock, nothing to dock to");
            _skip = true;
            return null;
        }
        ConnectorInfo? target = spec.Target is { } t ? ctx.World.FindConnector(t) : ctx.World.FindConnector(ctx.Home!.Connector!.Id) ?? ctx.Home.Connector;
        if (target is null)
            return $"connector \"{spec.Target}\" not found";
        if (target.Status == ConnectorStatus.Connected && target.OtherGridId != ctx.Drone.Id)
            return $"connector \"{target.Name}\" is occupied";
        _base = target;

        var mine = ctx.Drone.Connectors();
        if (mine.Count == 0)
            return $"{s.Name} has no connector";
        if (mine.FirstOrDefault(c => c.Status == ConnectorStatus.Connected && c.OtherId == target.Id) is { } docked)
        {
            _droneConnectorId = docked.Id; // Tick reports it docked straight away
            return null;
        }
        ConnectorInfo? own = spec.Connector is { } name
            ? mine.FirstOrDefault(c => c.Id == name || Names.Same(c.Name, name))
            : ctx.Home?.DroneConnectorId is { } hid && spec.Target is null ? mine.FirstOrDefault(c => c.Id == hid) : null;
        own ??= Docking.BestDroneConnector(mine, target, s);
        if (own is null)
            return spec.Connector is null ? "no free connector on the drone" : $"connector \"{spec.Connector}\" not found on {s.Name}";
        _droneConnectorId = own.Id;
        (_localOffset, _localForward, _localUp) = Docking.Local(own, s);
        _attempt = 0;
        BeginApproach(ctx, s);
        return null;
    }

    private void BeginApproach(MissionContext ctx, ShipState s)
    {
        _attempt++;
        V3 approach = Docking.ApproachPoint(_base, s);
        _leg = new Leg(approach, ctx.CruiseSpeed(null), 2, FaceMode.Travel, _base.Forward);
        _leg.Start(ctx, s);
        _phase = Phase.Approach;
        _phaseStart = ctx.World.Time;
    }

    public override StepTick Tick(MissionContext ctx, ShipState s)
    {
        if (_skip)
            return StepTick.Done(ctx.Flight.Hold(s));
        var baseNow = ctx.World.FindConnector(_base.Id);
        if (baseNow is null)
            return StepTick.Fail("the dock connector is gone");
        _base = baseNow;
        var own = ctx.Drone.Connectors().FirstOrDefault(c => c.Id == _droneConnectorId);
        if (own is null)
            return StepTick.Fail("the drone's connector is gone");
        if (own.Status == ConnectorStatus.Connected)
        {
            ctx.Info($"docked to {_base.GridName}/{_base.Name}");
            return StepTick.Done(FlightCommand.Hold);
        }

        Q want = Docking.DockOrientation(_base, s, _localForward, _localUp);
        V3 axis = _base.Forward.Normalized();
        double approachDist = Docking.ApproachDistance(s);
        switch (_phase)
        {
            case Phase.Approach:
            {
                var r = _leg!.Tick(ctx, s, out var cmd);
                if (r == NavResult.Running)
                    return StepTick.Run(cmd);
                if (r != NavResult.Arrived)
                    return StepTick.Fail("could not reach the dock approach point");
                _phase = Phase.Align;
                _phaseStart = ctx.World.Time;
                ctx.Flight.ResetLeg();
                return StepTick.Run(cmd);
            }
            case Phase.Align:
            {
                // Hold the connector pivot on the axis while turning to face the dock.
                var target = new FlightTarget
                {
                    Position = _base.Position + axis * approachDist,
                    ReferenceOffset = s.ToWorld(_localOffset),
                    Face = FaceMode.Exact,
                    Orientation = want,
                    MaxSpeed = 3,
                    ArriveRadius = 0.5,
                    ArriveSpeed = 0.2,
                };
                var cmd = ctx.Flight.Compute(s, target, out var st);
                if (st.Aligned && st.Arrived && s.AngularVelocity.Length < 0.02)
                {
                    _phase = Phase.Final;
                    _phaseStart = ctx.World.Time;
                    ctx.Info("aligned with the dock, final approach");
                }
                else if (ctx.World.Time - _phaseStart > 60)
                    return StepTick.Fail("could not line up with the dock connector (enough gyros?)");
                return StepTick.Run(cmd);
            }
            case Phase.Final:
            case Phase.Lock:
            {
                V3 pivot = s.Position + s.ToWorld(_localOffset);
                double along = V3.Dot(pivot - _base.Position, axis); // distance in front of the base connector
                V3 lateral = (pivot - _base.Position).RejectFrom(axis);
                double speed = System.Math.Clamp(along * 0.3, 0.15, spec.ApproachSpeed);
                // Stay on the axis: aim a little ahead along it, never sideways into the base.
                double aim = lateral.Length > 0.3 ? along : System.Math.Max(0, along - 2);
                var target = new FlightTarget
                {
                    Position = _base.Position + axis * aim,
                    ReferenceOffset = s.ToWorld(_localOffset),
                    Face = FaceMode.Exact,
                    Orientation = want,
                    MaxSpeed = speed,
                    ArriveRadius = 0.05,
                    ArriveSpeed = 0.05,
                };
                var cmd = ctx.Flight.Compute(s, target, out _);
                bool close = along < 0.3 && lateral.Length < 0.15;
                if (own.Status == ConnectorStatus.Ready || close)
                {
                    // In lock range: ask the connector to lock once a second, keep pushing gently onto the pivot.
                    if (_phase != Phase.Lock)
                    {
                        _phase = Phase.Lock;
                        _lockStart = ctx.World.Time;
                        _lastConnectTry = double.NegativeInfinity;
                    }
                    if (ctx.World.Time - _lastConnectTry > 1)
                    {
                        _lastConnectTry = ctx.World.Time;
                        if (!ctx.Drone.SetConnector(_droneConnectorId, true, out var err) && err is not null && ctx.World.Time - _lockStart > 4)
                            ctx.Warn($"connect: {err}");
                    }
                    if (ctx.World.Time - _lockStart > 10)
                        return Retry(ctx, s, "connector did not lock");
                }
                else if (ctx.World.Time - _phaseStart > 120 || along < -0.5)
                    return Retry(ctx, s, "missed the dock");
                return StepTick.Run(cmd);
            }
        }
        return StepTick.Fail("bad dock state");
    }

    private StepTick Retry(MissionContext ctx, ShipState s, string why)
    {
        if (_attempt >= MaxAttempts)
            return StepTick.Fail($"{why} after {MaxAttempts} attempts");
        ctx.Warn($"{why}, backing off to try again");
        BeginApproach(ctx, s);
        return StepTick.Run(ctx.Flight.Hold(s));
    }
}
