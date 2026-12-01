using SE2Vesper.Math;
using SE2Vesper.Missions;
using SE2Vesper.Tests.Sim;
using Xunit.Abstractions;

namespace SE2Vesper.Tests;

public class MissionTests(ITestOutputHelper output)
{
    private const string SurveyAndBack = """
        {"name": "Ore survey", "drone": "Scout",
         "steps": [{"do": "undock"}, {"do": "survey", "asteroid": "nearest"}, {"do": "return_home"}, {"do": "dock"}]}
        """;

    private MissionRunner Start(Scenario sc, string json)
    {
        var runner = new MissionRunner("m1", Scenario.Spec(json), sc.Drone, sc.World);
        return runner;
    }

    private void Dump(Scenario sc, MissionRunner r, double seconds)
    {
        output.WriteLine($"{r.State} after {seconds:0} s: {r.Reason}");
        output.WriteLine($"finds {r.Ledger.Finds.Count}, penetration {sc.World.WorstPenetration:0.00} m, raycasts {sc.World.RaycastCount}");
        output.WriteLine(sc.Trace(r));
    }

    [Fact]
    public void Undocks_surveys_the_asteroid_returns_and_docks()
    {
        var sc = new Scenario();
        var r = Start(sc, SurveyAndBack);
        double t = sc.Run(r);
        Dump(sc, r, t);
        Assert.Equal(MissionState.Completed, r.State);
        Assert.True(sc.Drone.Docked, "docked at the end");
        Assert.True(sc.World.WorstPenetration <= 0, $"touched something ({sc.World.WorstPenetration:0.00} m)");
        Assert.Equal(sc.World.Deposits.Count, r.Ledger.Finds.Count);
        Assert.Equal(sc.World.Deposits.Count, sc.World.Markers.Count);
        Assert.False(sc.Drone.Scanning, "scanning switched off at the end");
        // Every find is reported where the deposit really is.
        foreach (var d in sc.World.Deposits)
            Assert.Contains(r.Ledger.Finds, f => f.Ore == d.Ore && V3.Distance(f.Center, d.Center) < 1);
    }

    [Fact]
    public void Without_raycasts_it_stays_outside_the_bounding_sphere()
    {
        var sc = new Scenario();
        sc.World.Raycasts = false;
        var r = Start(sc, SurveyAndBack);
        double t = sc.Run(r);
        Dump(sc, r, t);
        Assert.Equal(MissionState.Completed, r.State);
        Assert.True(sc.World.WorstPenetration <= 0);
        Assert.Contains(r.Events, e => e.Message.Contains("raycasts unavailable"));
    }

    [Fact]
    public void Low_battery_sends_it_home_to_dock()
    {
        var sc = new Scenario();
        sc.Drone.Battery = 0.3;
        sc.Drone.BatteryDrain = 0.004;
        var r = Start(sc, SurveyAndBack);
        double t = sc.Run(r);
        Dump(sc, r, t);
        Assert.Equal(MissionState.Aborted, r.State);
        Assert.Contains("battery", r.Reason);
        Assert.True(sc.Drone.Docked);
    }

    [Fact]
    public void Pauses_while_a_pilot_flies_and_resumes_only_when_asked()
    {
        var sc = new Scenario();
        var r = Start(sc, SurveyAndBack);
        bool pausedSeen = false, stillPausedAfterLeaving = false;
        double t = sc.Run(r, everyTick: s =>
        {
            if (s > 60 && s < 90)
            {
                sc.Drone.Piloted = true;
                pausedSeen |= r.State == MissionState.Paused;
            }
            else
            {
                sc.Drone.Piloted = false;
                if (s > 100 && s < 100.02)
                {
                    stillPausedAfterLeaving = r.State == MissionState.Paused;
                    Assert.Null(r.Resume());
                }
            }
        });
        Dump(sc, r, t);
        Assert.True(pausedSeen);
        Assert.True(stillPausedAfterLeaving, "did not resume by itself");
        Assert.Equal(0, sc.Drone.CommandsWhilePiloted);
        Assert.Equal(MissionState.Completed, r.State);
        Assert.True(sc.Drone.Docked);
    }

    [Fact]
    public void Abort_on_pilot_policy_stops_the_mission()
    {
        var sc = new Scenario();
        var r = Start(sc, """{"drone": "Scout", "on_pilot": "abort", "steps": [{"do": "undock"}, {"do": "goto", "to": [3000, 0, 0]}]}""");
        double t = sc.Run(r, everyTick: s => sc.Drone.Piloted = s > 20);
        Dump(sc, r, t);
        Assert.Equal(MissionState.Aborted, r.State);
        Assert.Contains("pilot", r.Reason);
    }

    [Fact]
    public void Abort_with_return_flies_home()
    {
        var sc = new Scenario();
        var r = Start(sc, SurveyAndBack);
        double t = sc.Run(r, everyTick: s =>
        {
            if (s is > 120 and < 120.02)
                r.Abort(true, "player asked");
        });
        Dump(sc, r, t);
        Assert.Equal(MissionState.Aborted, r.State);
        Assert.Contains("player asked", r.Reason);
        Assert.True(sc.Drone.Docked);
    }

    [Fact]
    public void Lost_drone_fails_the_mission()
    {
        var sc = new Scenario();
        var r = Start(sc, SurveyAndBack);
        double t = sc.Run(r, everyTick: s => sc.Drone.Alive = s < 30);
        Assert.Equal(MissionState.Failed, r.State);
        Assert.Contains("gone", r.Reason);
    }

    [Fact]
    public void Goto_routes_round_an_asteroid_in_the_way()
    {
        var sc = new Scenario(docked: false);
        sc.Drone.Position = new V3(1500, 200, 600); // the asteroid sits between here and the target
        var r = Start(sc, """{"drone": "Scout", "home": {"position": [1500, 200, 600]}, "steps": [{"do": "goto", "to": [1500, 200, -1900], "radius": 3}]}""");
        double t = sc.Run(r);
        Dump(sc, r, t);
        Assert.Equal(MissionState.Completed, r.State);
        Assert.True(V3.Distance(sc.Drone.Position, new V3(1500, 200, -1900)) < 3);
        Assert.True(sc.World.WorstPenetration <= 0);
    }

    [Fact]
    public void Undocked_start_returns_to_the_start_position_and_skips_docking()
    {
        var sc = new Scenario(docked: false);
        V3 start = sc.Drone.Position;
        var r = Start(sc, SurveyAndBack);
        double t = sc.Run(r);
        Dump(sc, r, t);
        Assert.Equal(MissionState.Completed, r.State);
        Assert.True(V3.Distance(sc.Drone.Position, start) < 12, $"ended {V3.Distance(sc.Drone.Position, start):0} m from the start");
        Assert.Contains(r.Events, e => e.Message.Contains("not docked"));
        Assert.Contains(r.Events, e => e.Message.Contains("nothing to dock to"));
        Assert.True(sc.World.WorstPenetration <= 0);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Crosses_a_random_asteroid_field_without_touching_anything(int seed)
    {
        var sc = new Scenario(docked: false);
        sc.World.Asteroids.Clear();
        sc.World.Deposits.Clear();
        var rng = new Random(seed);
        V3 from = new(0, 0, 3000), to = new(200, -100, -3000);
        sc.Drone.Position = from;
        for (int i = 0; i < 9; i++)
        {
            double r = 80 + rng.NextDouble() * 300;
            // Rocks along the line, loose bounding spheres, some with a real body much smaller than the bound.
            V3 c = V3.Lerp(from, to, 0.15 + 0.7 * rng.NextDouble()) + new V3(rng.NextDouble() * 600 - 300, rng.NextDouble() * 600 - 300, 0);
            if (sc.World.Asteroids.Any(a => V3.Distance(a.Center, c) < a.BoundingRadius + r * 1.4 + 60))
                continue;
            sc.World.Asteroids.Add(new SimAsteroid($"rock-{i}", c, r, r * (1.1 + rng.NextDouble() * 0.5)));
        }
        var r2 = Start(sc, $$"""{"drone": "Scout", "home": {"position": [0, 0, 3000]}, "steps": [{"do": "goto", "to": [200, -100, -3000], "radius": 5}]}""");
        double t = sc.Run(r2, maxSeconds: 1200);
        Dump(sc, r2, t);
        Assert.Equal(MissionState.Completed, r2.State);
        Assert.True(sc.World.WorstPenetration <= 0, $"touched a rock ({sc.World.WorstPenetration:0.0} m)");
    }

    [Fact]
    public void Check_reports_a_plan_and_problems()
    {
        var sc = new Scenario();
        var ok = MissionCheck.Run(Scenario.Spec(SurveyAndBack), sc.Drone, sc.World);
        Assert.True(ok.Ok, string.Join("; ", ok.Errors));
        Assert.Equal(4, ok.Steps.Count);
        Assert.True(ok.Steps[1].Waypoints > 3);
        Assert.Contains("Base/Dock", ok.Home);
        Assert.True(ok.Seconds > 60);

        sc.Drone.Detectors.Clear();
        var bad = MissionCheck.Run(Scenario.Spec("""{"drone": "Scout", "limits": {"max_range": 500}, "steps": [{"do": "survey"}, {"do": "dock", "target": "Nowhere/Dock"}]}"""), sc.Drone, sc.World);
        Assert.False(bad.Ok);
        Assert.Contains(bad.Errors, e => e.Contains("no ore detector"));
        Assert.Contains(bad.Errors, e => e.Contains("\"Nowhere/Dock\" not found"));
    }

    [Fact]
    public void Survey_in_gravity_free_space_finds_everything_with_a_small_detector()
    {
        var sc = new Scenario();
        sc.Drone.Detectors.Clear();
        sc.Drone.Detectors.Add(("small", 200));
        var r = Start(sc, SurveyAndBack);
        double t = sc.Run(r);
        Dump(sc, r, t);
        Assert.Equal(MissionState.Completed, r.State);
        Assert.Equal(sc.World.Deposits.Count, r.Ledger.Finds.Count);
        Assert.True(sc.World.WorstPenetration <= 0);
    }
}
