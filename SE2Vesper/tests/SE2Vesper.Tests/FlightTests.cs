using SE2Vesper.Flight;
using SE2Vesper.Math;
using SE2Vesper.Tests.Sim;

namespace SE2Vesper.Tests;

public class FlightTests
{
    private static (double Seconds, double Overshoot) Fly(SimWorld world, SimDrone drone, FlightTarget target, double maxSeconds = 600)
    {
        var fc = new FlightController();
        V3 start = drone.Position;
        V3 path = (target.Position - start).Normalized();
        double total = V3.Distance(start, target.Position);
        double overshoot = 0;
        while (world.Time < maxSeconds)
        {
            var cmd = fc.Compute(drone.Read(), target, out var st);
            if (st.Arrived && st.Aligned | target.Face != FaceMode.Exact)
                return (world.Time, overshoot);
            drone.Command(cmd);
            world.Step();
            overshoot = System.Math.Max(overshoot, V3.Dot(drone.Position + target.ReferenceOffset - start, path) - total);
        }
        throw new Xunit.Sdk.XunitException($"did not arrive: at {drone.Position}, {V3.Distance(drone.Position + target.ReferenceOffset, target.Position):0.0} m off, v {drone.Velocity.Length:0.0}");
    }

    [Fact]
    public void Flies_to_a_point_in_space_and_stops_there()
    {
        var world = new SimWorld();
        var drone = world.AddDrone(V3.Zero);
        var target = new FlightTarget { Position = new V3(2000, 300, -1500), MaxSpeed = 50, ArriveRadius = 2 };
        var (t, overshoot) = Fly(world, drone, target);
        Assert.InRange(t, 30, 160);
        Assert.InRange(overshoot, -1, 3);
        Assert.True(drone.MaxSpeedSeen <= 51, $"max speed {drone.MaxSpeedSeen}");
        Assert.True(V3.Distance(drone.Position, target.Position) <= 2);
    }

    [Fact]
    public void Faces_the_direction_of_travel_on_long_legs()
    {
        var world = new SimWorld();
        var drone = world.AddDrone(V3.Zero);
        var fc = new FlightController();
        var target = new FlightTarget { Position = new V3(0, 0, 3000), MaxSpeed = 60 }; // behind the drone
        for (int i = 0; i < 60 * 40; i++)
        {
            drone.Command(fc.Compute(drone.Read(), target, out _));
            world.Step();
        }
        double facing = V3.Dot(drone.Orientation.Forward, V3.UnitZ);
        Assert.True(facing > 0.97, $"forward·heading = {facing:0.00}");
    }

    [Fact]
    public void Moves_and_hovers_in_gravity()
    {
        var world = new SimWorld { Gravity = new V3(0, -9.81, 0) };
        var drone = world.AddDrone(V3.Zero);
        var target = new FlightTarget { Position = new V3(150, 60, -80), MaxSpeed = 30, ArriveRadius = 1, Face = FaceMode.Keep };
        Fly(world, drone, target);
        // Then hold: the dampeners keep it up.
        var fc = new FlightController();
        for (int i = 0; i < 60 * 20; i++)
        {
            drone.Command(fc.Hold(drone.Read()));
            world.Step();
        }
        Assert.True(V3.Distance(drone.Position, target.Position) < 3, $"drifted to {drone.Position}");
    }

    [Fact]
    public void Turns_to_an_exact_orientation()
    {
        var world = new SimWorld();
        var drone = world.AddDrone(V3.Zero);
        Q want = Q.FromAxisAngle(new V3(0.3, 1, 0.2), 2.2);
        var target = new FlightTarget { Position = V3.Zero, Face = FaceMode.Exact, Orientation = want, ArriveRadius = 1 };
        var (t, _) = Fly(world, drone, target, 120);
        Assert.True(t < 30, $"took {t:0} s");
        Assert.True(Q.Angle(drone.Orientation, want) < 0.035);
    }

    [Fact]
    public void Puts_an_offset_point_within_centimeters()
    {
        var world = new SimWorld();
        var drone = world.AddDrone(new V3(5, -3, 8));
        var fc = new FlightController();
        V3 goal = new(0, 0, 0);
        for (int i = 0; i < 60 * 90; i++)
        {
            var s = drone.Read();
            var target = new FlightTarget { Position = goal, ReferenceOffset = s.ToWorld(new V3(0, 0, -6)), MaxSpeed = 1.5, ArriveRadius = 0.03, ArriveSpeed = 0.02, Face = FaceMode.Keep };
            drone.Command(fc.Compute(s, target, out _));
            world.Step();
        }
        V3 pivot = drone.Position + drone.Orientation * new V3(0, 0, -6);
        Assert.True(V3.Distance(pivot, goal) < 0.05, $"pivot {V3.Distance(pivot, goal):0.000} m off");
    }

    [Fact]
    public void Quaternion_helpers_agree_with_each_other()
    {
        Q q = Q.FromForwardUp(new V3(1, 0, 0), V3.Up);
        Assert.True(V3.Distance(q.Forward, new V3(1, 0, 0)) < 1e-9);
        Assert.True(V3.Distance(q.Up, V3.Up) < 1e-9);
        Assert.True(V3.Distance(q.Right, new V3(0, 0, 1)) < 1e-9);
        Q a = Q.FromAxisAngle(V3.UnitY, 0.5);
        Q b = Q.FromAxisAngle(V3.UnitY, 1.2);
        V3 rv = Q.RotationVector(a, b);
        Assert.True(V3.Distance(rv, new V3(0, 0.7, 0)) < 1e-9);
    }
}
