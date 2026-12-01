using SE2Vesper.Math;
using SE2Vesper.Ships;

namespace SE2Vesper.Tests.Sim;

/// <summary>A local connector on the simulated drone (or station).</summary>
public sealed class SimConnector
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    /// <summary>Pivot in the owner's local frame.</summary>
    public required V3 LocalPivot { get; init; }
    public required V3 LocalForward { get; init; }
    public V3 LocalUp { get; init; } = V3.Up;
    public SimConnector? LockedTo { get; set; }
}

/// <summary>
/// A rigid ship driven like the game drives a grid: ControlData.Movement per local axis with the game's inertia and
/// gravity dampening rules (Game2.Simulation ThrustComponent.ComputeThrust) and gyros chasing a target angular
/// velocity (GridGyroscopesComponent.ComputeTorqueAngular), integrated at 60 Hz.
/// </summary>
public sealed class SimDrone : IDrone
{
    private readonly SimWorld _world;
    private FlightCommand _cmd = FlightCommand.Hold;
    private bool _scanning;

    public SimDrone(SimWorld world, string id = "drone-1", string name = "Scout")
    {
        _world = world;
        Id = id;
        Name = name;
    }

    public string Id { get; }
    public string Name { get; }
    public V3 Position { get; set; }
    public Q Orientation { get; set; } = Q.Identity;
    public V3 Velocity { get; set; }
    /// <summary>World angular velocity.</summary>
    public V3 Angular { get; set; }
    public double Mass { get; set; } = 8000;
    public double Radius { get; set; } = 6;
    /// <summary>Real inertia is lower than the controller's solid-sphere guess (ships are mostly hollow).</summary>
    public double InertiaFactor { get; set; } = 0.25;
    public Thrust6 Thrust { get; set; } = new(new V3(60000, 90000, 60000), new V3(60000, 60000, 120000));
    public double Torque { get; set; } = 400000;
    public bool Dampeners { get; set; } = true;
    public bool Piloted { get; set; }
    public bool Alive { get; set; } = true;
    public double Battery { get; set; } = 1;
    /// <summary>Battery used per second at full thrust on one axis.</summary>
    public double BatteryDrain { get; set; } = 0.0002;
    public List<SimConnector> ConnectorList { get; } = [];
    public List<(string Id, double Range)> Detectors { get; } = [("det-1", 350)];
    public bool DetectorsWorking { get; set; } = true;
    public int Commands { get; private set; }
    public int CommandsWhilePiloted { get; private set; }
    public double MaxSpeedSeen { get; private set; }

    public bool Docked => ConnectorList.Any(c => c.LockedTo is not null);

    public bool Exists => Alive;

    public ShipState Read() => new()
    {
        Id = Id, Name = Name, Position = Position, Orientation = Orientation, LinearVelocity = Velocity,
        AngularVelocity = Angular, Mass = Mass, Gravity = _world.Gravity, MaxThrust = Thrust, MaxTorque = Torque,
        Dampeners = Dampeners, Piloted = Piloted, BlockCount = 60, Radius = Radius, Battery = Battery,
        SpeedLimit = SpeedLimit,
    };

    /// <summary>The cockpit speed limiter, as the game reports it (the simulator does not apply it).</summary>
    public double? SpeedLimit { get; set; }

    public void Command(in FlightCommand command)
    {
        Commands++;
        if (Piloted)
            CommandsWhilePiloted++;
        _cmd = command;
        Dampeners = command.Dampeners;
    }

    public void Release(bool dampeners = true)
    {
        _cmd = new FlightCommand(V3.Zero, V3.Zero, dampeners);
        Dampeners = dampeners;
    }

    public IReadOnlyList<ConnectorInfo> Connectors() => ConnectorList.Select(c => _world.Info(c, this)).ToList();

    public bool SetConnector(string connectorId, bool connect, out string? error)
    {
        error = null;
        var c = ConnectorList.FirstOrDefault(x => x.Id == connectorId);
        if (c is null)
        {
            error = "no such connector";
            return false;
        }
        if (!connect)
        {
            if (c.LockedTo is { } other)
                other.LockedTo = null;
            c.LockedTo = null;
            return true;
        }
        var near = _world.ReadyPartner(c, this);
        if (near is null)
        {
            error = "nothing in range";
            return false;
        }
        c.LockedTo = near;
        near.LockedTo = c;
        Velocity = V3.Zero;
        Angular = V3.Zero;
        return true;
    }

    public IReadOnlyList<OreDetectorInfo> OreDetectors() =>
        Detectors.Select(d => new OreDetectorInfo { Id = d.Id, Name = "Ore Detector", Position = Position, Range = d.Range, Working = DetectorsWorking }).ToList();

    public void SetOreScanning(bool on) => _scanning = on;
    public bool Scanning => _scanning;

    public IReadOnlyList<OreDeposit> DetectedOre()
    {
        if (!_scanning || !DetectorsWorking || Detectors.Count == 0)
            return [];
        double range = Detectors.Max(d => d.Range);
        return _world.Deposits.Where(d => V3.Distance(d.Center, Position) <= range).ToList();
    }

    public V3 WorldPivot(SimConnector c) => Position + Orientation * c.LocalPivot;

    /// <summary>One 1/60 s step.</summary>
    public void Step(double dt)
    {
        if (!Alive)
            return;
        if (Docked)
        {
            Velocity = V3.Zero;
            Angular = V3.Zero;
            return;
        }
        FlightCommand cmd = Piloted ? FlightCommand.Hold : _cmd;
        V3 vLocal = Orientation.Inverse() * Velocity;
        V3 gLocal = Orientation.Inverse() * _world.Gravity;
        V3 input = cmd.Move.Clamp(-1, 1);

        var force = new double[3];
        double thrustUse = 0;
        for (int i = 0; i < 3; i++)
        {
            double u = System.Math.Abs(input[i]) < 0.001 ? 0 : input[i];
            double v = vLocal[i];
            // Braking (thrust against the motion) is stronger in game (ThrusterBrakingPowerMultiplierMin = 2).
            double availPos = Thrust.Positive[i] * (v < 0 ? 2 : 1);
            double availNeg = Thrust.Negative[i] * (v > 0 ? 2 : 1);
            double f = 0;
            if (Dampeners)
            {
                double gravComp = -gLocal[i] * Mass;
                if (u != 0 && System.Math.Sign(u) == -System.Math.Sign(gravComp))
                    gravComp *= 1 - System.Math.Abs(u);
                f += gravComp;
                if (u == 0)
                    f += InertiaDampening(vLocal)[i];
            }
            // Input thrust from what is left after holding against gravity.
            double leftPos = System.Math.Max(0, availPos - System.Math.Max(0, f));
            double leftNeg = System.Math.Max(0, availNeg - System.Math.Max(0, -f));
            f += u >= 0 ? u * leftPos : u * leftNeg;
            f = System.Math.Clamp(f, -availNeg, availPos);
            force[i] = f;
            thrustUse += System.Math.Abs(f) / System.Math.Max(1, f >= 0 ? Thrust.Positive[i] : Thrust.Negative[i]);
        }
        V3 accel = Orientation * new V3(force[0], force[1], force[2]) / Mass + _world.Gravity;
        Velocity += accel * dt;
        Position += Velocity * dt;
        MaxSpeedSeen = System.Math.Max(MaxSpeedSeen, Velocity.Length);
        Battery = System.Math.Max(0, Battery - BatteryDrain * thrustUse * dt - 0.00001 * dt);

        // Gyros: chase the target angular velocity (local), limited by torque / inertia.
        if (Torque > 0)
        {
            double inertia = 0.4 * Mass * Radius * Radius * InertiaFactor;
            double alpha = Torque / inertia;
            V3 wLocal = Orientation.Inverse() * Angular;
            V3 target = Piloted ? V3.Zero : cmd.AngularVelocity;
            V3 delta = target - wLocal;
            double maxStep = System.Math.Min(alpha, 6.28) * dt;
            wLocal += delta.ClampLength(maxStep);
            Angular = Orientation * wLocal;
        }
        double wl = Angular.Length;
        if (wl > 1e-9)
            Orientation = (Q.FromAxisAngle(Angular / wl, wl * dt) * Orientation).Normalized();
    }

    private V3 InertiaDampening(V3 vLocal)
    {
        double speed = vLocal.Length;
        if (speed < 1e-9)
            return V3.Zero;
        double magnitude = speed > 0.01
            ? Mass * 0.0001 * 65 * (speed + 1.75) * (speed + 1.75) / 2 * 60
            : Mass * speed * 60;
        return -vLocal / speed * magnitude;
    }
}
