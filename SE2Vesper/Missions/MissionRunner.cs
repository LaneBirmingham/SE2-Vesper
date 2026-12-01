using SE2Vesper.Flight;
using SE2Vesper.Math;
using SE2Vesper.Planning;
using SE2Vesper.Ships;

namespace SE2Vesper.Missions;

public enum MissionState { Starting, Running, Paused, Returning, Completed, Aborted, Failed }

public sealed record MissionStatus
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Drone { get; init; }
    public required string DroneId { get; init; }
    public required MissionState State { get; init; }
    public string? Reason { get; init; }
    public int Step { get; init; }
    public int StepCount { get; init; }
    public string? StepKind { get; init; }
    public string? StepLabel { get; init; }
    public string? Activity { get; init; }
    public string? Progress { get; init; }
    public double Elapsed { get; init; }
    public V3? Position { get; init; }
    public double Speed { get; init; }
    public double? Battery { get; init; }
    public double? Hydrogen { get; init; }
    public string? Home { get; init; }
    public double? DistanceHome { get; init; }
    public int Finds { get; init; }
    public IReadOnlyDictionary<string, int>? Ores { get; init; }
    public MissionEvent? LastEvent { get; init; }

    public bool Active => State is MissionState.Starting or MissionState.Running or MissionState.Paused or MissionState.Returning;
}

/// <summary>
/// Runs one mission on one drone. <see cref="Tick"/> is called every game tick on the game thread; it reads the
/// drone, checks the safety monitors, advances the current step and sends the step's flight command.
/// </summary>
public sealed class MissionRunner
{
    private readonly MissionContext _ctx;
    private readonly List<StepSpec> _plan;
    private StepRunner? _step;
    private int _index = -1;
    private long _ticks;
    private bool _scanning;
    private string? _returnReason;

    public MissionRunner(string id, MissionSpec spec, IDrone drone, IWorld world, FlightTuning? tuning = null)
    {
        Id = id;
        _ctx = new MissionContext { Spec = spec, Drone = drone, World = world, Flight = new FlightController(tuning) };
        _plan = [.. spec.Steps];
    }

    public string Id { get; }
    public MissionSpec Spec => _ctx.Spec;
    public string DroneId => _ctx.Drone.Id;
    public MissionState State { get; private set; } = MissionState.Starting;
    public string? Reason { get; private set; }
    public OreLedger Ledger => _ctx.Ledger;
    public ResolvedHome? Home => _ctx.Home;
    public bool Active => State is MissionState.Starting or MissionState.Running or MissionState.Paused or MissionState.Returning;
    public IReadOnlyList<MissionEvent> Events => _ctx.Events;
    /// <summary>Called for every new ore find (after merging), e.g. to tell the player.</summary>
    public event Action<MissionRunner, OreFind>? FindAdded;

    public event Action<MissionRunner, MissionEvent>? EventLogged;

    public IEnumerable<MissionEvent> EventsSince(long seq) => _ctx.Events.Where(e => e.Seq > seq);

    public void Tick()
    {
        if (!Active)
            return;
        _ticks++;
        try
        {
            TickCore();
        }
        catch (Exception e)
        {
            Finish(MissionState.Failed, $"internal error: {e.GetType().Name}: {e.Message}");
        }
    }

    /// <summary>Stop the mission. With <paramref name="returnHome"/> the drone flies home (and docks) first.</summary>
    public void Abort(bool returnHome, string reason = "aborted by request")
    {
        if (!Active)
            return;
        _rejoin = null;
        _rejoinAt = null;
        if (returnHome && _ctx.Home is not null && State != MissionState.Returning)
            BeginReturn(reason);
        else
            Finish(MissionState.Aborted, reason);
    }

    private void TickCore()
    {
        if (!_ctx.Drone.Exists)
        {
            Finish(MissionState.Failed, "the drone is gone (destroyed, merged or unloaded)");
            return;
        }
        ShipState s = _ctx.Drone.Read();

        if (State == MissionState.Starting)
        {
            if (!StartMission(s))
                return;
        }

        // A pilot takes over: never fight a player for the controls, and never take them back by surprise. The
        // mission stays paused after they leave until it is resumed on purpose.
        if (s.Piloted)
        {
            if (!_pilotSeated)
            {
                _pilotSeated = true;
                _ctx.Drone.Release();
                if (_ctx.Spec.OnPilot == PilotPolicy.Abort)
                {
                    Finish(MissionState.Aborted, "a pilot took the controls", release: false);
                    return;
                }
                if (State != MissionState.Paused)
                {
                    _resumeState = State;
                    State = MissionState.Paused;
                    // Where the mission left off; resuming flies back here first (on a checked route).
                    _rejoinAt = _step is null && _index < 0 ? null : s.Position;
                    _resumeRequested = false;
                    Reason = "a pilot has the controls";
                    Log(EventLevel.Warning, "a pilot took the controls: mission paused (it will not resume by itself)");
                }
            }
            return;
        }
        if (_pilotSeated)
        {
            _pilotSeated = false;
            if (State == MissionState.Paused)
            {
                Reason = "paused: waiting for mission resume";
                Log(EventLevel.Info, "pilot left the seat: mission stays paused until resumed");
            }
        }
        if (State == MissionState.Paused)
        {
            if (!_resumeRequested)
                return;
            _resumeRequested = false;
            State = _resumeState;
            Reason = null;
            _rejoin = null;
            if (_rejoinAt is { } back && V3.Distance(back, s.Position) > RejoinSkip)
            {
                _rejoin = new Leg(back, System.Math.Min(RejoinSpeed, _ctx.CruiseSpeed(null)), 10, Flight.FaceMode.Travel);
                _rejoin.Start(_ctx, s);
                Log(EventLevel.Info, $"resuming: flying {PathPlanner.Length(s.Position, _rejoin.Navigator!.Route):0} m back to where the pilot took over ({_rejoin.Navigator.Route.Count} legs, checked for obstacles)");
            }
            else
            {
                Log(EventLevel.Info, "resuming");
                if (_step is not null && _step.Resume(_ctx, s) is { } err)
                {
                    StepFailed(err);
                    return;
                }
            }
            _rejoinAt = null;
        }

        if (_rejoin is not null)
        {
            switch (_rejoin.Tick(_ctx, s, out var cmd))
            {
                case NavResult.Running:
                    _ctx.Drone.Command(cmd);
                    return;
                case NavResult.Arrived:
                    _ctx.Drone.Command(cmd);
                    _rejoin = null;
                    Log(EventLevel.Info, "back where the pilot took over: carrying on");
                    if (_step is not null && _step.Resume(_ctx, s) is { } err)
                    {
                        StepFailed(err);
                        return;
                    }
                    break;
                case NavResult.Stuck:
                    _rejoin = null;
                    StepFailed("no progress for 30 s on the way back to the mission");
                    return;
                default:
                    _rejoin = null;
                    StepFailed("the way back to the mission is blocked");
                    return;
            }
        }

        if (s.IsStatic)
        {
            Finish(MissionState.Failed, "the drone is static (converted to a station or locked)");
            return;
        }

        CheckLimits(s);
        if (!Active)
            return;

        if (_scanning && _ticks % 30 == 0)
            CollectOre(s);

        if (_step is null && !Advance(s))
            return;

        var tick = _step!.Tick(_ctx, s);
        switch (tick.State)
        {
            case StepState.Running:
                _ctx.Drone.Command(tick.Command);
                break;
            case StepState.Done:
                _ctx.Drone.Command(tick.Command);
                _step = null;
                if (!Advance(s))
                    return;
                break;
            case StepState.Failed:
                StepFailed(tick.Error ?? "failed");
                break;
        }
    }

    private MissionState _resumeState = MissionState.Running;
    private bool _pilotSeated;
    private bool _resumeRequested;
    private V3? _rejoinAt;
    private Leg? _rejoin;

    /// <summary>Speed of the flight back to where a pilot took over (m/s).</summary>
    public const double RejoinSpeed = 20;
    /// <summary>Closer than this to where the pilot took over, the mission carries on from where it is.</summary>
    public const double RejoinSkip = 25;

    /// <summary>
    /// Continue a mission a pilot paused. It first flies back to where they took over, on a route planned around
    /// every known obstacle (with look-ahead raycasts), then carries on with the step it was on. Returns why it
    /// cannot (null when it will resume on the next tick).
    /// </summary>
    public string? Resume()
    {
        if (State != MissionState.Paused)
            return $"mission {Id} is not paused ({State.ToString().ToLowerInvariant()})";
        if (_pilotSeated)
            return "a pilot is still in the seat: leave it first";
        _resumeRequested = true;
        return null;
    }

    /// <summary>Paused by a pilot and waiting for <see cref="Resume"/>.</summary>
    public bool WaitingForResume => State == MissionState.Paused && !_pilotSeated && !_resumeRequested;

    private bool StartMission(ShipState s)
    {
        _ctx.StartTime = _ctx.World.Time;
        _ctx.Heading = MissionContext.HeadingFrame(s);
        var home = ResolveHome(_ctx, s, out var error);
        if (home is null)
        {
            Finish(MissionState.Failed, error ?? "home not found");
            return false;
        }
        _ctx.Home = home;
        State = MissionState.Running;
        Log(EventLevel.Info, $"mission \"{_ctx.Spec.Name}\" started on {s.Name}, home: {home.Description}");
        if (_ctx.Drone.OreDetectors().Count > 0)
        {
            _ctx.Drone.SetOreScanning(true);
            _scanning = true;
        }
        return true;
    }

    internal static ResolvedHome? ResolveHome(MissionContext ctx, ShipState s, out string? error)
    {
        error = null;
        switch (ctx.Spec.Home)
        {
            case HomeSpec.Connector c:
            {
                var conn = ctx.World.FindConnector(c.Reference);
                if (conn is null)
                {
                    error = $"home connector \"{c.Reference}\" not found";
                    return null;
                }
                if (conn.GridId == ctx.Drone.Id)
                {
                    error = $"home connector \"{c.Reference}\" is on the drone itself";
                    return null;
                }
                return new ResolvedHome { Position = conn.Position, Connector = conn, Description = $"dock {conn.GridName}/{conn.Name}" };
            }
            case HomeSpec.Position p:
                return new ResolvedHome { Position = p.Point, Description = $"position {p.Point}" };
            default:
            {
                var docked = ctx.Drone.Connectors().FirstOrDefault(x => x.Status == ConnectorStatus.Connected && x.OtherId is not null);
                if (docked is not null && ctx.World.FindConnector(docked.OtherId!) is { } other)
                    return new ResolvedHome { Position = other.Position, Connector = other, DroneConnectorId = docked.Id, Description = $"dock {other.GridName}/{other.Name}" };
                return new ResolvedHome { Position = s.Position, Description = $"start position {s.Position}" };
            }
        }
    }

    private bool Advance(ShipState s)
    {
        while (true)
        {
            _index++;
            if (_index >= _plan.Count)
            {
                Finish(State == MissionState.Returning ? MissionState.Aborted : MissionState.Completed,
                    State == MissionState.Returning ? $"returned home: {_returnReason}" : "all steps done");
                return false;
            }
            _ctx.CurrentStep = _index;
            var spec = _plan[_index];
            _ctx.Dampeners = _ctx.Spec.DampenersFor(spec, _ctx.Dampeners);
            var step = StepRunner.Create(spec);
            string? err = step.Start(_ctx, s);
            if (err is not null)
            {
                _step = step;
                StepFailed(err);
                return false;
            }
            _step = step;
            Log(EventLevel.Info, $"step {_index + 1}/{_plan.Count}: {step.Describe}");
            return true;
        }
    }

    private void StepFailed(string error)
    {
        string what = $"{_step?.Describe ?? "step"} failed: {error}";
        if (State != MissionState.Returning && _ctx.Spec.OnFailure == FailurePolicy.Return && _ctx.Home is not null)
        {
            Log(EventLevel.Error, what);
            BeginReturn(what);
            return;
        }
        Finish(MissionState.Failed, what);
    }

    private void CheckLimits(ShipState s)
    {
        if (State == MissionState.Returning)
            return;
        var l = _ctx.Limits;
        string? why = null;
        if (s.Battery is { } b && b < l.MinBattery)
            why = $"battery at {b * 100:0.#}% (below {l.MinBattery * 100:0.#}%)";
        else if (s.Hydrogen is { } h && h < l.MinHydrogen)
            why = $"hydrogen at {h * 100:0.#}% (below {l.MinHydrogen * 100:0.#}%)";
        else if (_ctx.Elapsed > l.MaxDuration)
            why = $"time limit of {l.MaxDuration / 60:0} min reached";
        else if (_ctx.Home is { } home && l.MaxRange is { } mr && V3.Distance(home.Position, s.Position) > mr * 1.1)
            why = $"{V3.Distance(home.Position, s.Position):0} m from home, beyond max_range";
        if (why is null)
            return;
        if (_ctx.Spec.OnLowResources == LowResourcePolicy.Abort)
            Finish(MissionState.Aborted, why);
        else
            BeginReturn(why);
    }

    private void BeginReturn(string reason)
    {
        _returnReason = reason;
        State = MissionState.Returning;
        Log(EventLevel.Warning, $"{reason}: returning home");
        _plan.RemoveRange(0, _plan.Count);
        // A safety return flies with dampeners on, whatever the mission asked for.
        _plan.Add(new StepSpec.ReturnHome { Dampeners = true });
        if (_ctx.Home?.Connector is not null)
            _plan.Add(new StepSpec.Dock());
        _index = -1;
        _step = null;
    }

    private void CollectOre(ShipState s)
    {
        foreach (var d in _ctx.Drone.DetectedOre())
        {
            var find = _ctx.Ledger.Add(d, _ctx.World.Time, s.Position);
            if (find is null)
                continue;
            Log(EventLevel.Info, $"found {find.Ore} at {find.Center} ({find.DetectedFrom:0} m away)");
            if (_ctx.Spec.MarkFinds)
                _ctx.World.AddMarker($"{find.Ore} #{find.Number}", $"{find.Ore} deposit found by {s.Name} ({_ctx.Spec.Name})", find.Center);
            FindAdded?.Invoke(this, find);
        }
    }

    private void Finish(MissionState state, string reason, bool release = true)
    {
        State = state;
        Reason = reason;
        // A mission that completes on a dampeners-off step leaves them off: the drone coasts on at the speed the last
        // step left it at. Anything that went wrong releases with dampeners on (they stop the ship).
        if (release)
            _ctx.Drone.Release(dampeners: state != MissionState.Completed || _ctx.Dampeners);
        if (_scanning)
        {
            try
            {
                if (_ctx.Drone.Exists)
                    CollectOre(_ctx.Drone.Read());
            }
            catch
            {
                // the drone may be gone
            }
            _ctx.Drone.SetOreScanning(false);
            _scanning = false;
        }
        Log(state == MissionState.Completed ? EventLevel.Info : state == MissionState.Failed ? EventLevel.Error : EventLevel.Warning,
            $"mission {state.ToString().ToLowerInvariant()}: {reason}");
    }

    private void Log(EventLevel level, string message)
    {
        _ctx.Log(level, message);
        EventLogged?.Invoke(this, _ctx.Events[^1]);
    }

    public MissionStatus Status()
    {
        ShipState? s = null;
        try
        {
            if (_ctx.Drone.Exists)
                s = _ctx.Drone.Read();
        }
        catch
        {
            // reading a vanishing grid
        }
        var spec = _index >= 0 && _index < _plan.Count ? _plan[_index] : null;
        return new MissionStatus
        {
            Id = Id,
            Name = _ctx.Spec.Name,
            Drone = s?.Name ?? _ctx.Spec.Drone,
            DroneId = _ctx.Drone.Id,
            State = State,
            Reason = Reason,
            Step = _index + 1,
            StepCount = _plan.Count,
            StepKind = spec?.Kind,
            StepLabel = spec?.Label,
            Activity = _rejoin is not null ? "flying back to where the pilot took over" : _step?.Describe,
            Progress = _rejoin is not null ? null : _step?.Progress,
            Elapsed = State == MissionState.Starting ? 0 : _ctx.Elapsed,
            Position = s?.Position,
            Speed = s?.LinearVelocity.Length ?? 0,
            Battery = s?.Battery,
            Hydrogen = s?.Hydrogen,
            Home = _ctx.Home?.Description,
            DistanceHome = s is not null && _ctx.Home is not null ? V3.Distance(s.Position, _ctx.Home.Position) : null,
            Finds = _ctx.Ledger.Finds.Count,
            Ores = _ctx.Ledger.Summary(),
            LastEvent = _ctx.Events.Count > 0 ? _ctx.Events[^1] : null,
        };
    }
}
