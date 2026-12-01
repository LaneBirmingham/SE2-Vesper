using System.Text.Json;
using SE2Vesper.Holo;
using SE2Vesper.Link;
using SE2Vesper.Math;
using SE2Vesper.Missions;
using SE2Vesper.Ships;
using SE2Vesper.Tests.Sim;

namespace SE2Vesper.Tests;

/// <summary>
/// Vesper knows asteroids only within 20 km of a holo table (its scan), or where a table scanned before; planets,
/// stations and grids broadcasting by antenna are known anywhere. Plans can go anywhere: uncharted space is a warning.
/// </summary>
public class KnowledgeTests
{
    private sealed class Rig : IDisposable
    {
        public readonly Scenario Sc;
        public readonly SimGame Game;
        public readonly LinkHost Host = new("test", _ => { });

        public Rig(bool docked = false)
        {
            Sc = new Scenario(docked);
            Game = new SimGame(Sc);
        }

        public void Ticks(int n)
        {
            for (int i = 0; i < n; i++)
            {
                Host.Tick(Game);
                Sc.World.Step();
            }
        }

        public async Task<JsonElement> Call(string method, string json)
        {
            var t = Host.Handle(method, new Params(JsonDocument.Parse(json).RootElement.Clone()), default);
            for (int i = 0; i < 400 && !t.IsCompleted; i++)
            {
                Host.Tick(Game);
                Sc.World.Step();
                await Task.Yield();
            }
            return JsonSerializer.SerializeToElement(await t, Protocol.Json);
        }

        public Task<JsonElement> Check(string steps, string drone = "Scout") =>
            Call("mission.check", "{\"spec\": {\"name\": \"Hop\", \"drone\": \"" + drone + "\", \"steps\": " + steps + "}}");

        public void Dispose() => Host.Dispose();
    }

    private static List<string> Strings(JsonElement report, string key) => report.GetProperty(key).EnumerateArray().Select(e => e.GetString()!).ToList();

    private static List<string> Rocks(JsonElement list) => list.GetProperty("asteroids").EnumerateArray().Select(a => a.GetProperty("id").GetString()!).ToList();

    [Fact]
    public async Task A_plan_can_go_anywhere_but_warns_about_uncharted_space()
    {
        using var rig = new Rig();
        var near = await rig.Check("""[{"do": "goto", "to": [15000, 0, 0]}]""");
        Assert.True(near.GetProperty("ok").GetBoolean(), string.Join("\n", Strings(near, "errors")));
        Assert.Equal("the holo table on Base, 20 km", near.GetProperty("scan").GetString());
        Assert.DoesNotContain(Strings(near, "warnings"), w => w.Contains("uncharted"));

        // 60 km out: no distance limit any more, but 40 km of it is through space nothing has scanned
        var far = await rig.Check("""[{"do": "goto", "to": [60000, 0, 0]}]""");
        Assert.True(far.GetProperty("ok").GetBoolean(), string.Join("\n", Strings(far, "errors")));
        Assert.Contains(Strings(far, "warnings"), w => w.StartsWith("step 1 (goto): 40") && w.Contains("km of it is through uncharted space"));
        Assert.InRange(far.GetProperty("uncharted").GetDouble(), 39_000, 41_000);
        Assert.DoesNotContain(Strings(far, "warnings"), w => w.Contains("own holo table"));

        // a ship carrying its own table is told it charts as it goes
        rig.Game.Tables.Add(SimGame.BaseTable with { Id = "emitter-2", GridId = rig.Sc.Drone.Id, GridName = "Scout", GridPosition = rig.Sc.Drone.Position });
        var carried = await rig.Check("""[{"do": "goto", "to": [60000, 0, 0]}]""");
        Assert.Contains(Strings(carried, "warnings"), w => w.Contains("Scout's own holo table scans as it flies"));
        rig.Game.Tables.RemoveAt(1);

        // and it can be flown
        var start = await rig.Call("mission.start", """{"spec": {"name": "Far", "drone": "Scout", "steps": [{"do": "goto", "to": [60000, 0, 0]}]}}""");
        Assert.Equal("running", start.GetProperty("state").GetString());
    }

    [Fact]
    public async Task Asteroids_past_the_scan_are_unknown_until_a_table_scans_them_and_then_stay_charted()
    {
        using var rig = new Rig();
        rig.Sc.World.Asteroids.Add(new SimAsteroid("far-rock", new V3(0, 0, 40_000), 300, 350));

        var list = await rig.Call("asteroids.list", """{"radius": 100000}""");
        Assert.DoesNotContain("far-rock", Rocks(list));
        Assert.Contains("asteroid-1", Rocks(list));
        var all = await rig.Call("asteroids.list", """{"radius": 100000, "include_unknown": true}""");
        Assert.Equal("unknown", all.GetProperty("asteroids").EnumerateArray().Single(a => a.GetProperty("id").GetString() == "far-rock").GetProperty("known_by").GetString());

        var r = await rig.Check("""[{"do": "goto", "to": {"asteroid": "far-rock"}}]""");
        Assert.Contains(Strings(r, "errors"), e => e.Contains("asteroid \"far-rock\" not found"));

        // a carrier with a table drives up to it: now it is scanned
        rig.Game.Tables.Add(SimGame.BaseTable with { Id = "emitter-2", GridId = "carrier", GridName = "Carrier", GridPosition = new V3(0, 0, 30_000) });
        var ok = await rig.Check("""[{"do": "goto", "to": {"asteroid": "far-rock"}}]""");
        Assert.True(ok.GetProperty("ok").GetBoolean(), string.Join("\n", Strings(ok, "errors")));

        // the carrier leaves again: the rock stays charted
        rig.Game.Tables.RemoveAt(1);
        rig.Ticks(HoloHost.DiscoverEvery + 1);
        var later = await rig.Call("asteroids.list", """{"radius": 100000}""");
        var rock = later.GetProperty("asteroids").EnumerateArray().Single(a => a.GetProperty("id").GetString() == "far-rock");
        Assert.Equal("charted", rock.GetProperty("known_by").GetString());
        var again = await rig.Check("""[{"do": "goto", "to": {"asteroid": "far-rock"}}]""");
        Assert.True(again.GetProperty("ok").GetBoolean(), string.Join("\n", Strings(again, "errors")));
        // and the space the carrier scanned counts as charted: no uncharted warning on the way
        Assert.InRange(again.GetProperty("uncharted").GetDouble(), 0, 1);
    }

    [Fact]
    public async Task Routes_steer_round_known_rocks_but_not_unknown_ones()
    {
        using var rig = new Rig();
        rig.Sc.World.Asteroids.Add(new SimAsteroid("near-rock", new V3(8000, 0, 0), 400, 450));
        rig.Sc.World.Asteroids.Add(new SimAsteroid("far-rock", new V3(40_000, 0, 0), 400, 450));

        var near = await rig.Check("""[{"do": "goto", "to": [16000, 0, 0]}]""");
        Assert.Contains("detour", near.GetProperty("steps")[0].GetProperty("summary").GetString());

        var far = await rig.Check("""[{"do": "goto", "to": [36000, 0, 0]}, {"do": "goto", "to": [48000, 0, 0]}]""");
        Assert.DoesNotContain("detour", far.GetProperty("steps")[1].GetProperty("summary").GetString());
        Assert.Contains(Strings(far, "warnings"), w => w.StartsWith("step 2 (goto): 12 km of it is through uncharted space") && w.Contains("could hit an asteroid"));
    }

    [Fact]
    public async Task Stations_are_always_known_and_other_grids_when_their_antenna_reaches_us()
    {
        using var rig = new Rig();
        rig.Sc.World.Stations.Add(new SimStation { Id = "station-2", Name = "Outpost", Center = new V3(0, 0, 60_000), Radius = 50 });
        var far = rig.Sc.World.AddDrone(new V3(0, 0, 70_000), "Freighter");

        async Task<Dictionary<string, string>> Grids()
        {
            rig.Ticks(40);
            var g = await rig.Call("grids.list", """{"radius": 200000}""");
            return g.GetProperty("grids").EnumerateArray().ToDictionary(x => x.GetProperty("name").GetString()!, x => x.GetProperty("known_by").GetString()!);
        }

        var known = await Grids();
        Assert.Equal("station", known["Outpost"]);
        Assert.Equal("scan", known["Scout"]);
        Assert.False(known.ContainsKey("Freighter"), "a ship 70 km out with no antenna reaching us is unknown");

        // its 10 km antenna does not reach the player at the base...
        rig.Game.Broadcasters.Add(new Broadcaster(far.Id, far.Position, 10_000));
        Assert.False((await Grids()).ContainsKey("Freighter"));
        // ...until the player flies within its range
        rig.Game.Player = new V3(0, 0, 62_000);
        Assert.Equal("antenna", (await Grids())["Freighter"]);
        // and then plans steer round it like anything known
        var r = await rig.Check("""[{"do": "goto", "to": {"grid": "Freighter", "distance": 200}}]""");
        Assert.True(r.GetProperty("ok").GetBoolean(), string.Join("\n", Strings(r, "errors")));
    }

    [Fact]
    public async Task Without_a_holo_table_plans_still_work_but_know_no_asteroids()
    {
        using var rig = new Rig();
        rig.Game.Tables.Clear();
        var r = await rig.Check("""[{"do": "goto", "to": [500, 0, 0]}]""");
        Assert.True(r.GetProperty("ok").GetBoolean(), string.Join("\n", Strings(r, "errors")));
        Assert.Contains(Strings(r, "warnings"), w => w.StartsWith("no holo table is scanning"));
        var rock = await rig.Check("""[{"do": "survey", "asteroid": "nearest"}]""");
        Assert.Contains(Strings(rock, "errors"), e => e.Contains("no asteroid"));
    }

    [Fact]
    public async Task Ahead_then_coast_then_turn_around_and_stop()
    {
        using var rig = new Rig();
        // The drone sits still, nose along -Z: "ahead" is along its nose. Accelerate to 80 m/s over 1 km, coast 3 km,
        // then flip and burn to a stop.
        string steps = """[{"do": "goto", "to": {"ahead": 1000}, "speed": 80, "end_speed": 80, "dampeners": false}, {"do": "coast", "distance": 3000}, {"do": "stop"}]""";
        string spec = """{"spec": {"name": "Run", "drone": "Scout", "limits": {"max_speed": 80}, "steps": """ + steps + "}}";
        var r = await rig.Call("mission.check", spec);
        Assert.True(r.GetProperty("ok").GetBoolean(), string.Join("\n", Strings(r, "errors")));
        var plan = r.GetProperty("steps");
        Assert.StartsWith("coast 3 km at 80 m/s", plan[1].GetProperty("summary").GetString());
        Assert.StartsWith("turn around and brake from 80 m/s", plan[2].GetProperty("summary").GetString());
        double plannedEnd = -plan[2].GetProperty("ends_at")[2].GetDouble();

        var start = await rig.Call("mission.start", spec);
        string id = start.GetProperty("id").GetString()!;
        double top = 0;
        bool flipped = false;
        for (int i = 0; i < 60 * 240; i++)
        {
            rig.Ticks(1);
            var d = rig.Sc.Drone;
            top = System.Math.Max(top, d.Velocity.Length);
            // braking with the main thrusters (they push along the nose): the nose turns back the way it came while
            // the other thrusters already brake
            if (d.Velocity.Length > 5 && d.Orientation.Forward.Z > 0.4)
                flipped = true;
        }
        var status = await rig.Call("mission.status", $$"""{"id": "{{id}}"}""");
        Assert.Equal("completed", status.GetProperty("state").GetString());
        Assert.InRange(top, 75, 82);
        Assert.True(flipped, "it turned around to brake");
        Assert.True(rig.Sc.Drone.Velocity.Length < 0.5);
        double flown = -(rig.Sc.Drone.Position.Z);
        Assert.InRange(flown, 4000, plannedEnd * 1.3);
        Assert.InRange(rig.Sc.Drone.Position.X, 150, 260);
    }

    [Fact]
    public void Coast_and_stop_steps_parse()
    {
        var bad = MissionSpec.Parse("""{"drone": "Scout", "steps": [{"do": "coast"}, {"do": "stop", "face": "sideways"}]}""", out var errors);
        Assert.Null(bad);
        Assert.Contains(errors, e => e.Contains("coast needs \"distance\""));
        Assert.Contains(errors, e => e.Contains("\"retrograde\" or \"keep\""));
        var ok = Scenario.Spec("""{"drone": "Scout", "steps": [{"do": "goto", "to": {"ahead": 500, "up": 20}}, {"do": "coast", "seconds": 5}, {"do": "stop", "face": "keep"}]}""");
        Assert.Equal(new TargetSpec.Relative(500, 0, 20), ((StepSpec.Goto)ok.Steps[0]).To);
        Assert.False(((StepSpec.Stop)ok.Steps[2]).Retrograde);
        Assert.Null(ok.Limits.MaxRange);
    }

    [Fact]
    public async Task A_coast_needs_speed_from_the_step_before()
    {
        using var rig = new Rig();
        var r = await rig.Check("""[{"do": "goto", "to": [1000, 0, 0]}, {"do": "coast", "distance": 500}]""");
        Assert.Contains(Strings(r, "errors"), e => e.StartsWith("step 2 (coast): nothing to coast with"));
    }

    // ------------------------------------------------------------------ the table's view of it

    [Fact]
    public void The_range_view_shows_the_scan_sphere_merges_crowded_rocks_and_dims_old_charts()
    {
        var table = SimGame.BaseTable;
        var host = new HoloHost();
        var view = HoloComposer.View(table, [], [], host.RangeFocus(table));
        Assert.True(view.Radius > 20_000 && view.Radius < 25_000);

        var rng = new Random(3);
        var bodies = new List<Obstacle>();
        for (int i = 0; i < 300; i++)
        {
            V3 p = new V3(8000, 0, 0) + new V3(rng.NextDouble(), rng.NextDouble(), rng.NextDouble()) * 2000;
            bodies.Add(new Obstacle { Id = $"rock-{i}", Kind = ObstacleKind.Asteroid, Center = p, Radius = 60 });
        }
        bodies.Add(new Obstacle { Id = "old", Kind = ObstacleKind.Asteroid, Center = new V3(0, 0, -21_500), Radius = 60 });
        var input = new HoloInput { Table = table, Bodies = bodies, Zone = new ScanZone(table.Top, "this table"), Stale = new HashSet<string> { "old" } };
        var scene = HoloComposer.Compose(input, view, new HoloStyle());

        Assert.Contains(scene.Labels, l => l.Text == "SCAN RANGE 20 KM");
        Assert.Contains(scene.Lines, l => l.Color.R == HoloPalette.Range.R && l.Color.B == HoloPalette.Range.B && l.Layer == HoloLayer.Map);
        int crosses = scene.Lines.Count(l => l.Color.R == HoloPalette.Rock.R && l.Layer == HoloLayer.Map && l.Color.A >= HoloPalette.RockFar.A * 0.4 - 1);
        Assert.True(crosses < 300 * 3 / 4, $"{crosses} rock lines: crowded rocks merge");
        // the rock charted earlier but out of scan now is drawn faint
        Assert.Contains(scene.Lines, l => l.Layer == HoloLayer.Map && l.Color.A == HoloPalette.RockFar.Fade(0.4).A && l.A.Z < -0.5 * scene.Radius);
        Assert.Contains("Scan range 20 km", scene.Status);
    }

    [Fact]
    public async Task The_table_shows_only_what_is_known()
    {
        using var rig = new Rig();
        rig.Sc.World.Asteroids.Add(new SimAsteroid("far-rock", new V3(0, 0, 25_000), 3000, 3200));
        rig.Host.Holo.Focus = rig.Host.Holo.RangeFocus(SimGame.BaseTable) with { Radius = 40_000 };
        rig.Ticks(HoloHost.DiscoverEvery + HoloHost.ComposeEvery + 2);
        var known = rig.Host.Knowledge;
        Assert.Equal(KnownBy.Unknown, known.Knows(new Obstacle { Id = "far-rock", Kind = ObstacleKind.Asteroid, Center = new V3(0, 0, 25_000), Radius = 3200 }));
        Assert.Equal(KnownBy.Scan, known.Knows(new Obstacle { Id = "asteroid-1", Kind = ObstacleKind.Asteroid, Center = rig.Sc.Asteroid.Center, Radius = 380 }));
        // a 3 km rock at 25 km would be a big globe on the map: nothing is drawn out there
        var scene = rig.Host.Holo.Board.Tables[0].Scene;
        double s = scene.Radius / 40_000;
        Assert.DoesNotContain(scene.Lines, l => l.Layer == HoloLayer.Map && l.Color.R == HoloPalette.Rock.R && l.A.Z > 20_000 * s);
        await Task.CompletedTask;
    }
}
