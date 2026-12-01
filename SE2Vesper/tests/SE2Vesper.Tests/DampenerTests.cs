using SE2Vesper.Math;
using SE2Vesper.Missions;
using SE2Vesper.Tests.Sim;
using Xunit.Abstractions;

namespace SE2Vesper.Tests;

/// <summary>Missions flown with the inertial dampeners off: stopping by our own thrust, passing points at speed, coasting.</summary>
public class DampenerTests(ITestOutputHelper output)
{
    private const string CoastPath = """
        {"drone": "Scout", "limits": {"max_speed": 60}, "dampeners": false,
         "steps": [{"do": "path", "points": [[200, 0, 400], [500, 0, 1200], [700, 0, 2400]], "speed": 60, "end_speed": 50}]}
        """;

    private static MissionRunner Start(Scenario sc, string json) => new("m1", Scenario.Spec(json), sc.Drone, sc.World);

    private void Dump(Scenario sc, MissionRunner r, double seconds)
    {
        output.WriteLine($"{r.State} after {seconds:0.0} s: {r.Reason}; at {sc.Drone.Position}, {sc.Drone.Velocity.Length:0.00} m/s, dampeners {sc.Drone.Dampeners}");
        output.WriteLine(sc.Trace(r));
    }

    /// <summary>Runs the mission, counting the ticks it flew with dampeners on.</summary>
    private static (double Seconds, int DampedTicks) Fly(Scenario sc, MissionRunner r, double max = 600)
    {
        int damped = 0;
        double t = sc.Run(r, max, _ => { if (r.Active && sc.Drone.Dampeners) damped++; });
        return (t, damped);
    }

    [Fact]
    public void Dampeners_off_goto_stops_at_the_target_by_its_own_thrust()
    {
        var sc = new Scenario(docked: false);
        V3 target = new(200, 0, 1500);
        var r = Start(sc, """{"drone": "Scout", "steps": [{"do": "goto", "to": [200, 0, 1500], "radius": 3, "dampeners": false}]}""");
        var (t, damped) = Fly(sc, r);
        Dump(sc, r, t);
        Assert.Equal(MissionState.Completed, r.State);
        Assert.True(damped <= 1, $"flew {damped} ticks with dampeners on");
        Assert.True(V3.Distance(sc.Drone.Position, target) < 3, $"ended {V3.Distance(sc.Drone.Position, target):0.0} m off");
        Assert.True(sc.Drone.Velocity.Length < 0.15, $"still moving at {sc.Drone.Velocity.Length:0.00} m/s (it drifts on with dampeners off)");
        Assert.False(sc.Drone.Dampeners, "a mission that ends on a dampeners-off step leaves them off");
    }

    [Fact]
    public void Dampeners_off_in_gravity_holds_the_ship_up_itself()
    {
        var sc = new Scenario(docked: false, gravity: new V3(0, -3, 0));
        V3 target = new(200, 0, 1200);
        var r = Start(sc, """{"drone": "Scout", "steps": [{"do": "goto", "to": [200, 0, 1200], "radius": 3, "dampeners": false}, {"do": "wait", "seconds": 10, "dampeners": false}]}""");
        double lowest = 0, fell = 0;
        double t = sc.Run(r, 600, _ =>
        {
            if (r.Status().Step == 1)
                lowest = System.Math.Min(lowest, sc.Drone.Position.Y);
            else
                fell = -sc.Drone.Position.Y;
        });
        Dump(sc, r, t);
        Assert.Equal(MissionState.Completed, r.State);
        Assert.True(lowest > -15, $"sagged {-lowest:0.0} m under gravity");
        Assert.True(V3.Distance(sc.Drone.Position with { Y = 0 }, target) < 40, "stopped at the target before the coast");
        // A dampeners-off wait coasts: in gravity nothing holds it up, and the check says so.
        Assert.True(fell > 100, $"fell only {fell:0} m");
        var check = MissionCheck.Run(Scenario.Spec("""{"drone": "Scout", "steps": [{"do": "wait", "seconds": 10, "dampeners": false}]}"""), sc.Drone, sc.World);
        Assert.Contains(check.Warnings, w => w.Contains("gravity") && w.Contains("falls"));
    }

    [Fact]
    public void Path_ends_at_speed_and_the_drone_coasts_on()
    {
        var sc = new Scenario(docked: false);
        var r = Start(sc, CoastPath);
        var (t, damped) = Fly(sc, r);
        Dump(sc, r, t);
        Assert.Equal(MissionState.Completed, r.State);
        Assert.True(damped <= 1, $"flew {damped} ticks with dampeners on");
        Assert.True(V3.Distance(sc.Drone.Position, new V3(700, 0, 2400)) < 10, "ended at the last point");
        double v0 = sc.Drone.Velocity.Length;
        Assert.InRange(v0, 46, 53);
        Assert.False(sc.Drone.Dampeners);

        // Nothing flies it any more: it keeps its speed and heading.
        V3 vel = sc.Drone.Velocity;
        for (int i = 0; i < 60 * 20; i++)
            sc.World.Step();
        Assert.True((sc.Drone.Velocity - vel).Length < 0.01, $"velocity changed by {(sc.Drone.Velocity - vel).Length:0.000} m/s while coasting");
        // Along the curve's last direction (the last segment heads mostly +Z).
        Assert.True(vel.Normalized().Z > 0.9, $"heading {vel.Normalized()}");
    }

    [Fact]
    public void End_speed_with_dampeners_on_is_braked_when_the_mission_ends()
    {
        var sc = new Scenario(docked: false);
        var r = Start(sc, CoastPath.Replace("\"dampeners\": false", "\"dampeners\": true"));
        double t = sc.Run(r);
        Dump(sc, r, t);
        Assert.Equal(MissionState.Completed, r.State);
        Assert.True(sc.Drone.Dampeners);
        for (int i = 0; i < 60 * 30; i++)
            sc.World.Step();
        Assert.True(sc.Drone.Velocity.Length < 1, $"still {sc.Drone.Velocity.Length:0.0} m/s");
    }

    [Fact]
    public void Coast_wait_carries_on_at_the_speed_the_path_left()
    {
        var sc = new Scenario(docked: false);
        var r = Start(sc, """
            {"drone": "Scout", "limits": {"max_speed": 60},
             "steps": [{"do": "path", "points": [[200, 0, 400], [200, 0, 1400]], "speed": 40, "end_speed": 40, "dampeners": false},
                       {"do": "wait", "seconds": 10, "dampeners": false},
                       {"do": "goto", "to": [200, 0, 2200], "radius": 3}]}
            """);
        V3? coastStart = null, coastEnd = null;
        double t = sc.Run(r, 600, _ =>
        {
            if (r.Status().Step == 2)
            {
                coastStart ??= sc.Drone.Position;
                coastEnd = sc.Drone.Position;
            }
        });
        Dump(sc, r, t);
        Assert.Equal(MissionState.Completed, r.State);
        double coasted = V3.Distance(coastStart!.Value, coastEnd!.Value);
        Assert.InRange(coasted, 370, 410);
        Assert.True(sc.Drone.Dampeners, "the last goto flew with dampeners on");
        Assert.True(V3.Distance(sc.Drone.Position, new V3(200, 0, 2200)) < 3);
    }

    [Fact]
    public void Failures_release_with_dampeners_on()
    {
        var sc = new Scenario(docked: false);
        var r = Start(sc, CoastPath);
        sc.Run(r, everyTick: s => { if (s is > 20 and < 20.02) r.Abort(false, "test"); });
        Assert.Equal(MissionState.Aborted, r.State);
        Assert.True(sc.Drone.Dampeners);
    }

    [Fact]
    public void Check_validates_end_speed_and_warns_about_the_coast()
    {
        var sc = new Scenario(docked: false);
        var ok = MissionCheck.Run(Scenario.Spec(CoastPath), sc.Drone, sc.World);
        Assert.True(ok.Ok, string.Join("; ", ok.Errors));
        Assert.Contains(ok.Warnings, w => w.Contains("ends coasting at 50 m/s"));
        Assert.Contains("leaving it at 50 m/s, dampeners off", ok.Steps[0].Summary);
        Assert.Contains(ok.Geometry!.Legs, l => l.Kind == PlanLegKind.Coast);
        Assert.DoesNotContain(ok.Warnings, w => w.Contains("does not end docked"));

        // Faster than the step may fly.
        var tooFast = MissionCheck.Run(Scenario.Spec(CoastPath.Replace("\"end_speed\": 50", "\"end_speed\": 70")), sc.Drone, sc.World);
        Assert.False(tooFast.Ok);
        Assert.Contains(tooFast.Errors, e => e.Contains("end_speed 70 m/s is above"));

        // Too short to get up to speed.
        var shortPath = MissionCheck.Run(Scenario.Spec("""
            {"drone": "Scout", "limits": {"max_speed": 60}, "dampeners": false,
             "steps": [{"do": "path", "points": [[200, 0, 20], [200, 0, 60]], "speed": 60, "end_speed": 60}]}
            """), sc.Drone, sc.World);
        Assert.Contains(shortPath.Warnings, w => w.Contains("too short to reach end_speed"));

        // Coasting straight at the asteroid.
        var atRock = MissionCheck.Run(Scenario.Spec("""
            {"drone": "Scout", "limits": {"max_speed": 60}, "dampeners": false,
             "steps": [{"do": "goto", "to": [700, 80, -200], "end_speed": 30}]}
            """), sc.Drone, sc.World);
        Assert.Contains(atRock.Warnings, w => w.Contains("reaches asteroid-1"));

        // Dampeners on at the end brake it.
        var braked = MissionCheck.Run(Scenario.Spec(CoastPath.Replace("\"dampeners\": false", "\"dampeners\": true")), sc.Drone, sc.World);
        Assert.Contains(braked.Warnings, w => w.Contains("they brake the ship to a stop"));
    }

    [Fact]
    public void Spec_reads_dampeners_and_end_speed()
    {
        var spec = Scenario.Spec("""
            {"drone": "Scout", "dampeners": false,
             "steps": [{"do": "goto", "to": [0, 0, 100], "end_speed": 20}, {"do": "path", "points": [[0, 0, 200]], "dampeners": true},
                       {"do": "mark", "name": "x"}, {"do": "wait", "seconds": 3}, {"do": "scan"}, {"do": "dock"}]}
            """);
        Assert.False(spec.Dampeners);
        Assert.Equal(20, ((StepSpec.Goto)spec.Steps[0]).EndSpeed);
        Assert.False(spec.DampenersFor(spec.Steps[0], true));
        Assert.True(spec.DampenersFor(spec.Steps[1], false));
        Assert.True(spec.DampenersFor(spec.Steps[2], true), "a mark keeps what the step before had");
        Assert.False(spec.DampenersFor(spec.Steps[2], false));
        Assert.False(spec.DampenersFor(spec.Steps[3], true));
        Assert.True(spec.DampenersFor(spec.Steps[4], false), "scan always holds with dampeners");
        Assert.True(spec.DampenersFor(spec.Steps[5], false), "dock always flies with dampeners");

        Assert.Null(MissionSpec.Parse("""{"drone": "x", "steps": [{"do": "goto", "to": [0, 0, 1], "end_speed": -1}]}""", out var errors));
        Assert.Contains(errors, e => e.Contains("end_speed"));
        Assert.Null(MissionSpec.Parse("""{"drone": "x", "steps": [{"do": "scan", "dampeners": false}]}""", out errors));
        Assert.Contains(errors, e => e.Contains("dampeners"));
    }
}
