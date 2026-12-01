using SE2Vesper.Math;
using SE2Vesper.Ships;

namespace SE2Vesper.Flight;

public enum FaceMode
{
    /// <summary>Keep the orientation the ship had when the leg started.</summary>
    Keep,
    /// <summary>Point the ship's forward along the direction of travel on long legs.</summary>
    Travel,
    /// <summary>Point forward at <see cref="FlightTarget.FacePoint"/>.</summary>
    Point,
    /// <summary>Hold exactly <see cref="FlightTarget.Orientation"/>.</summary>
    Exact,
}

/// <summary>Where the autopilot should put the ship this tick.</summary>
public sealed record FlightTarget
{
    /// <summary>Where <see cref="ReferenceOffset"/> (a point on the ship) should end up.</summary>
    public required V3 Position { get; init; }
    /// <summary>Velocity to match at the target (a moving dock); usually zero.</summary>
    public V3 Velocity { get; init; }
    public double MaxSpeed { get; init; } = 50;
    /// <summary>Within this distance (and slow) the target counts as reached.</summary>
    public double ArriveRadius { get; init; } = 2;
    /// <summary>Speed below which an arrival counts.</summary>
    public double ArriveSpeed { get; init; } = 0.5;
    /// <summary>World offset from the grid origin to the point that should reach <see cref="Position"/>.</summary>
    public V3 ReferenceOffset { get; init; }
    public FaceMode Face { get; init; } = FaceMode.Travel;
    public V3? FacePoint { get; init; }
    public Q? Orientation { get; init; }
    /// <summary>Preferred up direction for Travel/Point (defaults to against gravity, else the ship's up).</summary>
    public V3? Up { get; init; }
    /// <summary>
    /// Fly with the game's inertial dampeners on (they brake idle axes and hold the ship against gravity) or off (the
    /// controller does both itself, and a zero input coasts).
    /// </summary>
    public bool Dampeners { get; init; } = true;
    /// <summary>Speed (m/s, relative to <see cref="Velocity"/>) to still have when reaching the target; 0 stops there.</summary>
    public double EndSpeed { get; init; }
}

public readonly record struct FlightStatus(double Distance, double Speed, double AngleError, bool Arrived, bool Aligned);

/// <summary>Autopilot tuning. Defaults are conservative: the game's dampeners do the fine braking.</summary>
public sealed record FlightTuning
{
    /// <summary>Velocity loop gain (1/s): acceleration asked per m/s of velocity error.</summary>
    public double VelocityGain { get; init; } = 2.0;
    /// <summary>Close to the target the desired speed is this gain (1/s) times the distance.</summary>
    public double PositionGain { get; init; } = 0.8;
    /// <summary>Fraction of the estimated braking acceleration the speed profile plans with.</summary>
    public double BrakingMargin { get; init; } = 0.55;
    /// <summary>An axis whose desired speed is below this (m/s) is left to the dampeners when its input is small.</summary>
    public double StopSpeed { get; init; } = 0.02;
    /// <summary>Inputs smaller than this on an axis that should stop are dropped, so dampeners hold the axis.</summary>
    public double HoldDeadband { get; init; } = 0.02;
    /// <summary>
    /// Smallest input that keeps the game's dampeners off an axis while coasting. The game treats inputs below 0.001
    /// as zero (ThrustComponent: Vector3.Sign(controlData.Movement, 0.001f)).
    /// </summary>
    public double CoastInput { get; init; } = 0.002;
    /// <summary>Above this distance a Travel leg turns the ship to face its heading.</summary>
    public double FaceTravelDistance { get; init; } = 60;
    public double MaxAngularSpeed { get; init; } = 0.8;
    public double AngularGain { get; init; } = 1.6;
    /// <summary>Orientation error (radians) that counts as aligned.</summary>
    public double AlignTolerance { get; init; } = 0.035;
    /// <summary>Do not fly faster than this fraction of max speed until roughly facing the heading (Travel mode).</summary>
    public double UnalignedSpeedFraction { get; init; } = 0.25;
}

/// <summary>
/// Turns a target into the inputs a pilot would give: a translation input per local axis (-1..1) and a target
/// angular velocity, which the game's thrust and gyro systems carry out (with their own dampening).
/// Stateless apart from the orientation held for <see cref="FaceMode.Keep"/>.
/// </summary>
public sealed class FlightController
{
    private readonly FlightTuning _t;
    private Q? _keep;

    public FlightController(FlightTuning? tuning = null) => _t = tuning ?? new FlightTuning();

    public FlightTuning Tuning => _t;

    /// <summary>Forget the orientation held by Keep (call when a new leg starts).</summary>
    public void ResetLeg() => _keep = null;

    public FlightCommand Compute(ShipState s, FlightTarget target, out FlightStatus status)
    {
        double mass = System.Math.Max(s.Mass, 1);
        V3 toTarget = target.Position - (s.Position + target.ReferenceOffset);
        double dist = toTarget.Length;
        double speed = (s.LinearVelocity - target.Velocity).Length;

        Q desired = DesiredOrientation(s, target, toTarget, dist);
        V3 rotWorld = Q.RotationVector(s.Orientation, desired);
        double angle = rotWorld.Length;
        V3 angular = AngularCommand(s, rotWorld, angle);

        V3 dir = dist > 1e-6 ? toTarget / dist : V3.Zero;
        double brake = BrakingAccel(s, dir, mass);
        double planned = System.Math.Max(0, dist - target.ArriveRadius * 0.1);
        double end = System.Math.Max(0, target.EndSpeed);
        double vDes = System.Math.Min(System.Math.Sqrt(end * end + 2 * brake * _t.BrakingMargin * planned), _t.PositionGain * planned + end);
        double vMax = target.MaxSpeed;
        if (target.Face == FaceMode.Travel && dist > _t.FaceTravelDistance && angle > 0.35)
            vMax = System.Math.Min(vMax, target.MaxSpeed * _t.UnalignedSpeedFraction);
        vDes = System.Math.Min(vDes, vMax);

        V3 move = Translate(s, dir * vDes, target.Velocity, mass, target.Dampeners);
        // Passing through at speed: being there is enough (the speed is what was asked for).
        bool arrived = dist <= target.ArriveRadius && (end > 0 || speed <= target.ArriveSpeed);
        status = new FlightStatus(dist, speed, angle, arrived, angle <= _t.AlignTolerance);
        return new FlightCommand(move, angular, target.Dampeners);
    }

    /// <summary>Fly at a velocity (relative to <paramref name="frameVelocity"/>) instead of to a point.</summary>
    public FlightCommand FlyVelocity(ShipState s, V3 velocity, V3 frameVelocity, Q? orientation = null, bool dampeners = true)
    {
        _keep ??= s.Orientation;
        Q desired = orientation ?? _keep.Value;
        V3 rot = Q.RotationVector(s.Orientation, desired);
        return new FlightCommand(Translate(s, velocity, frameVelocity, System.Math.Max(s.Mass, 1), dampeners), AngularCommand(s, rot, rot.Length), dampeners);
    }

    /// <summary>
    /// Hold still, keep orientation. With dampeners on there is no translation input (the dampeners stop the ship);
    /// without them the controller brakes to zero velocity and holds against gravity itself.
    /// </summary>
    public FlightCommand Hold(ShipState s, bool dampeners = true)
    {
        if (!dampeners)
            return FlyVelocity(s, V3.Zero, V3.Zero, null, dampeners: false);
        _keep ??= s.Orientation;
        V3 rot = Q.RotationVector(s.Orientation, _keep.Value);
        return new FlightCommand(V3.Zero, AngularCommand(s, rot, rot.Length), true);
    }

    /// <summary>Coast: dampeners off and no translation input, so the ship keeps its velocity; keep orientation.</summary>
    public FlightCommand Coast(ShipState s, Q? orientation = null)
    {
        _keep ??= s.Orientation;
        V3 rot = Q.RotationVector(s.Orientation, orientation ?? _keep.Value);
        return new FlightCommand(V3.Zero, AngularCommand(s, rot, rot.Length), false);
    }

    /// <summary>Per local axis input that changes the velocity towards <paramref name="desiredRel"/> + frame velocity.</summary>
    private V3 Translate(ShipState s, V3 desiredRel, V3 frameVelocity, double mass, bool dampeners)
    {
        V3 desiredVel = desiredRel + frameVelocity;
        // With dampeners on the game compensates gravity by itself (ThrustComponent.ComputeGravityDampening), so the
        // command is only the change of velocity we want. With them off it does not (unless the world turns on
        // GameFeatureConfig.ThrustAlwaysDampensGravity, false by default): hold the ship up ourselves.
        V3 accelWorld = (desiredVel - s.LinearVelocity) * _t.VelocityGain;
        if (!dampeners)
            accelWorld -= s.Gravity;
        V3 accelLocal = s.ToLocal(accelWorld);
        V3 wantLocal = s.ToLocal(desiredRel);
        Span<double> move = stackalloc double[3];
        for (int i = 0; i < 3; i++)
        {
            double a = accelLocal[i];
            double avail = s.MaxThrust.Along(i, a) / mass;
            double u = avail > 1e-6 ? a / avail : 0;
            if (!dampeners)
            {
                // No dampeners to hand an axis to: every axis is ours, a zero input simply coasts.
            }
            else if (System.Math.Abs(wantLocal[i]) < _t.StopSpeed)
            {
                if (System.Math.Abs(u) < _t.HoldDeadband)
                    u = 0; // the dampeners stop this axis better than we can
            }
            else if (System.Math.Abs(u) < _t.CoastInput)
            {
                // A zero input would let the dampeners brake an axis we want to keep moving on.
                u = _t.CoastInput * (u != 0 ? System.Math.Sign(u) : System.Math.Sign(wantLocal[i]));
            }
            move[i] = System.Math.Clamp(u, -1, 1);
        }
        return new V3(move[0], move[1], move[2]);
    }

    private Q DesiredOrientation(ShipState s, FlightTarget t, V3 toTarget, double dist)
    {
        _keep ??= s.Orientation;
        V3 up = t.Up ?? (s.Gravity.LengthSquared > 0.01 ? -s.Gravity : s.Orientation.Up);
        switch (t.Face)
        {
            case FaceMode.Exact when t.Orientation.HasValue:
                return t.Orientation.Value;
            case FaceMode.Point when t.FacePoint.HasValue:
            {
                V3 f = t.FacePoint.Value - s.Position;
                return f.LengthSquared > 1 ? Q.FromForwardUp(f, up) : _keep.Value;
            }
            case FaceMode.Travel when dist > _t.FaceTravelDistance:
                return Q.FromForwardUp(toTarget, up);
            default:
                return _keep.Value;
        }
    }

    private V3 AngularCommand(ShipState s, V3 rotWorld, double angle)
    {
        if (s.MaxTorque <= 0 || angle < 0.004)
            return V3.Zero; // nothing to turn with, or close enough: gyros hold (target 0)
        // Solid sphere inertia over the bounding radius overestimates the real inertia: a safe (slow) estimate.
        double inertia = 0.4 * System.Math.Max(s.Mass, 1) * System.Math.Max(s.Radius * s.Radius, 1);
        double alpha = System.Math.Clamp(s.MaxTorque / inertia, 0.05, 6.0);
        double w = System.Math.Min(_t.MaxAngularSpeed, System.Math.Min(_t.AngularGain * angle, System.Math.Sqrt(2 * alpha * 0.6 * angle)));
        return s.ToLocal(rotWorld / angle) * w;
    }

    /// <summary>Acceleration the ship can brake with when moving along <paramref name="dir"/> (world).</summary>
    internal static double BrakingAccel(ShipState s, V3 dir, double mass)
    {
        if (dir.LengthSquared < 0.5)
            return 1;
        double a = s.MaxThrust.InDirection(s.ToLocal(-dir)) / mass;
        // Braking against gravity: part of that thrust already holds the ship up.
        a -= System.Math.Max(0, V3.Dot(s.Gravity, dir));
        return System.Math.Max(a, 0.05);
    }

    /// <summary>Distance the ship needs to stop from its current speed (planning estimate).</summary>
    public double StoppingDistance(ShipState s)
    {
        double v = s.LinearVelocity.Length;
        if (v < 0.05)
            return 0;
        double a = BrakingAccel(s, s.LinearVelocity / v, System.Math.Max(s.Mass, 1)) * _t.BrakingMargin;
        return v * v / (2 * a);
    }
}
