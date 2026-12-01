using SE2Vesper.Math;
using SE2Vesper.Missions;
using SE2Vesper.Planning;
using SE2Vesper.Tests.Sim;
using Xunit.Abstractions;

namespace SE2Vesper.Tests;

/// <summary>Continuous flight: paths through points, orbits, and taking back over from a pilot.</summary>
public class CurveTests(ITestOutputHelper output)
{
    private static MissionRunner Start(Scenario sc, string json) => new("m1", Scenario.Spec(json), sc.Drone, sc.World);

    private void Dump(Scenario sc, MissionRunner r, double seconds)
    {
        output.WriteLine($"{r.State} after {seconds:0} s: {r.Reason}; top speed {sc.Drone.MaxSpeedSeen:0.0} m/s, penetration {sc.World.WorstPenetration:0.00} m");
        output.WriteLine(sc.Trace(r));
    }

    [Fact]
    public void Curve_through_points_passes_each_point_and_is_smooth()
    {
        V3[] pts = [new(0, 0, 0), new(300, 0, 0), new(300, 300, 0), new(0, 300, 100)];
        var c = Curve.Through(pts);
        foreach (var p in pts)
            Assert.True(Enumerable.Range(0, c.Count).Min(i => V3.Distance(c[i], p)) < Curve.Spacing, $"passes {p}");
        // No kinks: consecutive samples never turn more than a few degrees.
        for (int i = 1; i < c.Count - 1; i++)
        {
            double cos = V3.Dot((c[i] - c[i - 1]).Normalized(), (c[i + 1] - c[i]).Normalized());
            Assert.True(cos > System.Math.Cos(10 * System.Math.PI / 180), $"kink at {i}");
        }
        c.PlanSpeeds(cruise: 50, lateral: 4, brake: 3);
        Assert.Equal(0, c.Limit(c.Count - 1), 3);
        var line = Curve.Through([new V3(0, 0, 0), new V3(1000, 0, 0)]);
        line.PlanSpeeds(cruise: 50, lateral: 4, brake: 3);
        Assert.Equal(50, line.Limit(line.Index(400)), 6);
        Assert.InRange(line.Limit(line.Index(1000 - 150)), 29, 31); // braking: sqrt(2 * 3 * 150)
    }

    [Fact]
    public void Orbit_shape_turns_its_plane_each_loop_through_the_entry_point()
    {
        var o = OrbitShape.Create(V3.Zero, 500, new V3(1000, 0, 0), V3.Up, loops: 3, turnPerLoopDeg: 60);
        for (int k = 0; k <= 3; k++)
            Assert.True(V3.Distance(o.At(k * 2 * System.Math.PI), o.EntryPoint) < 1e-6, "every loop passes the entry point");
        double tilt = System.Math.Acos(V3.Dot(o.Normal(0), o.Normal(2 * System.Math.PI))) * 180 / System.Math.PI;
        Assert.Equal(60, tilt, 1);
        var c = o.ToCurve();
        Assert.All(c.Samples, p => Assert.Equal(500, p.Length, 0));
        // A little longer than three circles: the turning plane adds some sideways travel.
        Assert.InRange(c.Length, 3 * 2 * System.Math.PI * 500, 3 * 2 * System.Math.PI * 500 * 1.02);
    }

    [Fact]
    public void Orbits_an_asteroid_nose_on_it_without_stopping()
    {
        var sc = new Scenario();
        var r = Start(sc, """
            {"drone": "Scout", "limits": {"max_speed": 60},
             "steps": [{"do": "undock"}, {"do": "orbit", "asteroid": "nearest", "loops": 2, "turn": 60}, {"do": "return_home"}, {"do": "dock"}]}
            """);
        V3 center = sc.Asteroid.Center;
        double R = sc.Asteroid.BoundingRadius + 150;
        int orbitTicks = 0, facing = 0;
        double minSpeed = double.PositiveInfinity, maxOff = 0;
        double t = sc.Run(r, everyTick: _ =>
        {
            if (r.Status().StepKind != "orbit" || r.Status().Activity is null)
                return;
            double d = V3.Distance(sc.Drone.Position, center);
            // Once on the orbit (past the blend in), and not near the end where it brakes.
            if (r.Status().Progress is { } p && p.StartsWith("loop ") && double.Parse(p[5..p.IndexOf('/')], System.Globalization.CultureInfo.InvariantCulture) is > 0.3 and < 1.8)
            {
                orbitTicks++;
                maxOff = System.Math.Max(maxOff, System.Math.Abs(d - R));
                minSpeed = System.Math.Min(minSpeed, sc.Drone.Velocity.Length);
                double cos = V3.Dot(sc.Drone.Orientation.Forward, (center - sc.Drone.Position).Normalized());
                if (cos > System.Math.Cos(10 * System.Math.PI / 180))
                    facing++;
            }
        });
        Dump(sc, r, t);
        output.WriteLine($"on orbit {orbitTicks / 60.0:0} s, min speed {minSpeed:0.0}, off radius {maxOff:0.0} m, facing {100.0 * facing / System.Math.Max(1, orbitTicks):0}%");
        Assert.Equal(MissionState.Completed, r.State);
        Assert.True(sc.Drone.Docked);
        Assert.True(sc.World.WorstPenetration <= 0);
        Assert.True(orbitTicks > 60 * 60, "flew the orbit");
        Assert.True(minSpeed > 40, $"kept its speed round the orbit (min {minSpeed:0.0} m/s)");
        Assert.True(maxOff < 25, $"stayed on the orbit ({maxOff:0.0} m off)");
        Assert.True(facing > orbitTicks * 0.95, "nose on the asteroid");
    }

    [Fact]
    public void Path_flies_through_its_points_without_stopping()
    {
        var sc = new Scenario(docked: false);
        sc.Drone.Position = new V3(200, 0, 300);
        V3[] pts = [new(600, 0, 600), new(1000, 100, 900), new(600, 300, 1300), new(200, 0, 1000)];
        var r = Start(sc, """
            {"drone": "Scout", "home": {"position": [200, 0, 300]}, "limits": {"max_speed": 50},
             "steps": [{"do": "path", "points": [[600, 0, 600], [1000, 100, 900], [600, 300, 1300], [200, 0, 1000]]}]}
            """);
        var slowest = new double[pts.Length - 1];
        Array.Fill(slowest, double.PositiveInfinity);
        double t = sc.Run(r, everyTick: _ =>
        {
            for (int i = 0; i < pts.Length - 1; i++)
            {
                if (V3.Distance(sc.Drone.Position, pts[i]) < 30)
                    slowest[i] = System.Math.Min(slowest[i], sc.Drone.Velocity.Length);
            }
        });
        Dump(sc, r, t);
        Assert.Equal(MissionState.Completed, r.State);
        Assert.True(V3.Distance(sc.Drone.Position, pts[^1]) < 6);
        for (int i = 0; i < slowest.Length; i++)
            Assert.True(slowest[i] > 15, $"point {i + 1} passed at {slowest[i]:0.0} m/s (should not stop)");
    }

    [Fact]
    public void Check_rejects_an_orbit_through_the_rock()
    {
        var sc = new Scenario();
        var spec = Scenario.Spec("""{"drone": "Scout", "steps": [{"do": "undock"}, {"do": "orbit", "asteroid": "nearest", "radius": 300}]}""");
        var report = MissionCheck.Run(spec, sc.Drone, sc.World);
        output.WriteLine(string.Join("\n", report.Errors));
        Assert.False(report.Ok);
        Assert.Contains(report.Errors, e => e.Contains("too close"));
    }

    [Fact]
    public void Check_plans_an_orbit_with_geometry_and_time()
    {
        var sc = new Scenario();
        var spec = Scenario.Spec("""{"drone": "Scout", "steps": [{"do": "undock"}, {"do": "orbit", "asteroid": "nearest", "loops": 3, "turn": 45, "speed": 40}, {"do": "return_home"}, {"do": "dock"}]}""");
        var report = MissionCheck.Run(spec, sc.Drone, sc.World);
        output.WriteLine(string.Join("\n", report.Steps.Select(x => $"{x.Step} {x.Kind}: {x.Summary} ({x.Distance:0} m, {x.Seconds:0} s)")));
        Assert.True(report.Ok, string.Join("\n", report.Errors));
        var orbit = report.Steps.Single(x => x.Kind == "orbit");
        double R = sc.Asteroid.BoundingRadius + 150;
        Assert.InRange(orbit.Distance, 3 * 2 * System.Math.PI * R * 0.95, 3 * 2 * System.Math.PI * R * 1.3);
        Assert.InRange(orbit.Seconds, orbit.Distance / 40, orbit.Distance / 40 * 1.4);
        Assert.Contains(report.Geometry!.Bodies, b => b.Step == 2);
    }

    [Fact]
    public void Goto_can_keep_the_nose_on_a_point()
    {
        var sc = new Scenario(docked: false);
        sc.Drone.Position = new V3(200, 0, 300);
        V3 look = new(200, 0, -2000);
        var r = Start(sc, """{"drone": "Scout", "home": {"position": [200, 0, 300]}, "steps": [{"do": "goto", "to": [900, 0, 300], "face": [200, 0, -2000]}]}""");
        double worst = 0;
        double t = sc.Run(r, everyTick: s =>
        {
            if (s > 8)
                worst = System.Math.Max(worst, System.Math.Acos(System.Math.Clamp(V3.Dot(sc.Drone.Orientation.Forward, (look - sc.Drone.Position).Normalized()), -1, 1)));
        });
        Dump(sc, r, t);
        Assert.Equal(MissionState.Completed, r.State);
        Assert.True(worst < 5 * System.Math.PI / 180, $"nose {worst * 180 / System.Math.PI:0.0} deg off");
    }

    [Fact]
    public void A_pilot_pause_waits_for_resume_then_flies_back_safely()
    {
        var sc = new Scenario();
        var r = Start(sc, """
            {"drone": "Scout", "steps": [{"do": "undock"}, {"do": "orbit", "asteroid": "nearest", "loops": 1}, {"do": "return_home"}, {"do": "dock"}]}
            """);
        V3? takeover = null;
        int commandsAtLeave = -1, commandsBeforeResume = -1;
        double leftAt = -1;
        string? early = null;
        bool resumed = false, movedWhileWaiting = false;
        double t = sc.Run(r, everyTick: s =>
        {
            if (takeover is null)
            {
                if (r.Status().Progress is { } p && p.StartsWith("loop 0.3"))
                {
                    sc.Drone.Piloted = true;
                    takeover = sc.Drone.Position;
                }
                return;
            }
            if (resumed)
                return;
            if (sc.Drone.Piloted)
            {
                // The pilot flies off: 300 m out from the rock, then leaves the seat and the ship sits there.
                early ??= r.Resume(); // refused while they are in the seat
                sc.Drone.Position += (sc.Drone.Position - sc.Asteroid.Center).Normalized() * 1.5;
                sc.Drone.Velocity = V3.Zero;
                if (V3.Distance(sc.Drone.Position, takeover.Value) > 300)
                {
                    sc.Drone.Piloted = false;
                    commandsAtLeave = sc.Drone.Commands;
                    leftAt = s;
                }
                return;
            }
            // Left alone for 30 s: nothing moves, nothing is commanded, then resume.
            movedWhileWaiting |= sc.Drone.Velocity.Length > 0.1;
            if (s - leftAt > 30)
            {
                commandsBeforeResume = sc.Drone.Commands;
                Assert.Equal(MissionState.Paused, r.State);
                Assert.True(r.WaitingForResume);
                Assert.Null(r.Resume());
                resumed = true;
            }
        });
        Dump(sc, r, t);
        Assert.NotNull(early);
        Assert.Contains("seat", early);
        Assert.True(resumed, "resumed");
        Assert.False(movedWhileWaiting, "sat still until resumed");
        Assert.Equal(commandsAtLeave, commandsBeforeResume);
        Assert.Equal(0, sc.Drone.CommandsWhilePiloted);
        Assert.Contains(r.Events, e => e.Message.Contains("back to where the pilot took over"));
        Assert.Contains(r.Events, e => e.Message.Contains("carrying on"));
        Assert.Equal(MissionState.Completed, r.State);
        Assert.True(sc.Drone.Docked);
        Assert.True(sc.World.WorstPenetration <= 0);
    }
}
