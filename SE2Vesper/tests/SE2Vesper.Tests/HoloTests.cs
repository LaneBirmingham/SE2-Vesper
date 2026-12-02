using System.Text.Json;
using SE2Vesper.Holo;
using SE2Vesper.Link;
using SE2Vesper.Math;
using SE2Vesper.Missions;
using SE2Vesper.Ships;
using SE2Vesper.Tests.Sim;

namespace SE2Vesper.Tests;

public class HoloTests
{
    [Theory]
    [InlineData("ProceduralAsteroidPrefabGenerator_ServerComposition", "ASTEROID")]
    [InlineData("3f2b8c1e-9a4d-4b7e-8f00-1a2b3c4d5e6f", "ASTEROID")]
    [InlineData("", "ASTEROID")]
    [InlineData("Big Iron", "BIG IRON")]
    public void Rocks_with_machine_names_are_labelled_asteroid(string name, string label) =>
        Assert.Equal(label, HoloComposer.BodyName(name));

    private sealed class RecordingSink : IHoloSink
    {
        public readonly List<(V3 A, V3 B, HoloColor C, float W)> Lines = [];
        public readonly List<(V3 P, string Text)> Labels = [];

        public void Line(V3 a, HoloColor colorA, V3 b, HoloColor colorB, float width) => Lines.Add((a, b, colorA, width));
        public void Fill(V3 p0, V3 p1, V3 p2, V3 p3, HoloColor color) { }
        public void Label(V3 position, string text, HoloColor color, double height) => Labels.Add((position, text));
    }

    /// <summary>A table on the station: top 1 m above the station origin, table frame = grid frame.</summary>
    private static HoloTableInfo Table(V3? gridPos = null, Q? gridRot = null) => new()
    {
        Id = "emitter-1", Name = "Holo Table", GridId = "station-1", GridName = "Base",
        GridPosition = gridPos ?? V3.Zero, GridOrientation = gridRot ?? Q.Identity,
        TopLocal = new V3(0, 1, 0), TableLocal = Q.Identity, SizeHint = 0.6, OnTable = true, HasScreen = true,
    };

    private static JsonElement P(string json) => JsonDocument.Parse(json).RootElement.Clone();

    // ------------------------------------------------------------------ model

    [Fact]
    public void A_single_block_is_a_box_outline()
    {
        var m = GridModel.Build([new LocalBox(new V3(-1, -1, -1), new V3(1, 1, 1))], 8);
        Assert.Equal(12, m.Edges.Count); // the collinear voxel edges merge into the 12 box edges
        Assert.All(m.Edges, e => Assert.Equal(2, (e.B - e.A).Length, 6));
    }

    [Fact]
    public void An_L_shape_gets_its_creases_and_no_interior_lines()
    {
        // Two 2 m cubes side by side plus one on top of the first: an L in the XY plane.
        var boxes = new List<LocalBox>
        {
            new(new V3(0, 0, 0), new V3(2, 2, 2)), new(new V3(2, 0, 0), new V3(4, 2, 2)), new(new V3(0, 2, 0), new V3(2, 4, 2)),
        };
        var m = GridModel.Build(boxes, 2);
        // An L prism: two L faces (6 edges each) and 6 edges along Z joining them.
        Assert.Equal(18, m.Edges.Count);
        // The seam between the two bottom cubes (x = 2 on the bottom face) is flat: no edge there.
        Assert.DoesNotContain(m.Edges, e => e.A.X == 2 && e.B.X == 2 && e.A.Y == 0 && e.B.Y == 0);
    }

    [Fact]
    public void Big_ships_stay_within_the_voxel_budget()
    {
        var boxes = new List<LocalBox>();
        for (int x = 0; x < 40; x++)
            for (int z = 0; z < 120; z++)
                boxes.Add(new LocalBox(new V3(x * 2.5, 0, z * 2.5), new V3(x * 2.5 + 2.5, 2.5, z * 2.5 + 2.5)));
        var m = GridModel.Build(boxes, 16);
        Assert.True(m.Cell >= 300.0 / 16 - 1e-9);
        Assert.Equal(12, m.Edges.Count); // a slab is a box
    }

    // ------------------------------------------------------------------ geometry

    [Fact]
    public void Lines_are_clipped_to_the_hologram_ball()
    {
        V3 a = new(-2, 0, 0), b = new(2, 0, 0);
        Assert.True(HoloShapes.ClipToBall(ref a, ref b, 1));
        Assert.Equal(-1, a.X, 6);
        Assert.Equal(1, b.X, 6);
        V3 c = new(-2, 5, 0), d = new(2, 5, 0);
        Assert.False(HoloShapes.ClipToBall(ref c, ref d, 1));
    }

    [Fact]
    public void Nice_ranges_do_not_breathe()
    {
        Assert.Equal(2000, HoloComposer.Nice(1700));
        Assert.Equal(1500, HoloComposer.Nice(1500));
        Assert.Equal(7500, HoloComposer.Nice(6000));
        Assert.Equal(10000, HoloComposer.Nice(9000));
    }

    // ------------------------------------------------------------------ rendering

    [Fact]
    public void Layers_place_the_map_world_aligned_and_the_frame_with_the_table()
    {
        var scene = new HoloScene { Radius = 1, OwnOffset = new V3(0.1, 0, 0) };
        scene.Lines.Add(new HoloLine(V3.Zero, new V3(1, 0, 0), HoloPalette.Rock, HoloLayer.Map));
        scene.Lines.Add(new HoloLine(V3.Zero, new V3(1, 0, 0), HoloPalette.Frame, HoloLayer.Frame));
        scene.Lines.Add(new HoloLine(V3.Zero, new V3(1, 0, 0), HoloPalette.Own, HoloLayer.Own));
        var quarter = Q.FromAxisAngle(V3.UnitY, System.Math.PI / 2);
        var pose = new HoloPose(new V3(10, 0, 0), quarter, quarter);
        var sink = new RecordingSink();
        HoloRenderer.Render(scene, pose, 0, new HoloStyle { Scan = false, Flicker = 0 }, sink);
        Assert.Equal(3, sink.Lines.Count);
        Assert.Equal(new V3(11, 0, 0), sink.Lines[0].B);          // map: world aligned
        Assert.Equal(-1, sink.Lines[1].B.Z, 6);                    // frame: turned with the table
        Assert.Equal(10.1, sink.Lines[2].A.X, 6);                  // own: at the ship's place
        Assert.Equal(-1, sink.Lines[2].B.Z - sink.Lines[2].A.Z, 6); // and turned with the grid
    }

    [Fact]
    public void Dashes_flow_along_the_line()
    {
        var scene = new HoloScene { Radius = 1 };
        scene.Lines.Add(new HoloLine(V3.Zero, new V3(1, 0, 0), HoloPalette.Proposed, Dash: 0.1f, Flow: 0.05f));
        var style = new HoloStyle { Scan = false, Flicker = 0 };
        var a = new RecordingSink();
        var b = new RecordingSink();
        HoloRenderer.Render(scene, new HoloPose(V3.Zero, Q.Identity, Q.Identity), 0, style, a);
        HoloRenderer.Render(scene, new HoloPose(V3.Zero, Q.Identity, Q.Identity), 0.5, style, b);
        Assert.InRange(a.Lines.Count, 10, 11);
        Assert.All(a.Lines, l => Assert.InRange((l.B - l.A).Length, 0, 0.0551));
        Assert.NotEqual(a.Lines[1].A.X, b.Lines[1].A.X, 6); // moved
        double covered = a.Lines.Sum(l => (l.B - l.A).Length);
        Assert.InRange(covered, 0.5, 0.6);
    }

    // ------------------------------------------------------------------ composing

    private static (Scenario Sc, MissionCheckReport Report, MissionSpec Spec) SurveyPlan()
    {
        var sc = new Scenario();
        var spec = Scenario.Spec("""{"name": "Ore survey", "drone": "Scout", "steps": [{"do": "undock"}, {"do": "survey"}, {"do": "return_home"}, {"do": "dock"}]}""");
        var report = MissionCheck.Run(spec, sc.Drone, sc.World);
        Assert.True(report.Ok, string.Join("; ", report.Errors));
        return (sc, report, spec);
    }

    [Fact]
    public void Mission_check_reports_the_plan_geometry()
    {
        var (sc, report, _) = SurveyPlan();
        var g = report.Geometry!;
        Assert.Equal(sc.Drone.Id, g.DroneId);
        Assert.Contains(g.Legs, l => l.Kind == PlanLegKind.Undock);
        var survey = Assert.Single(g.Legs, l => l.Kind == PlanLegKind.Survey);
        int waypoints = g.Points.Count(p => p.Kind == PlanPointKind.Waypoint);
        Assert.Equal(report.Steps.Single(s => s.Kind == "survey").Waypoints, waypoints);
        // The tour stays on the survey shell, never through the rock.
        Assert.All(survey.Points, p => Assert.True(V3.Distance(p, sc.Asteroid.Center) > sc.Asteroid.Radius));
        var body = Assert.Single(g.Bodies);
        Assert.Equal(sc.Asteroid.Center, body.Center);
        Assert.Contains(g.Points, p => p.Kind == PlanPointKind.Dock);
        // The plan is not in the JSON answer.
        Assert.DoesNotContain("geometry", JsonSerializer.Serialize(report, Protocol.Json));
    }

    [Fact]
    public void A_proposal_fits_the_view_and_draws_dashed_and_labelled()
    {
        var (sc, report, spec) = SurveyPlan();
        var table = Table();
        var proposal = new HoloProposal { Name = spec.Name, Plan = report.Geometry!, Report = report };
        var view = HoloComposer.View(table, [proposal], [], null);
        Assert.True(V3.Distance(view.Center, sc.Asteroid.Center) + sc.Asteroid.Radius <= view.Radius);
        Assert.True(V3.Distance(view.Center, table.GridPosition) <= view.Radius);

        var input = new HoloInput
        {
            Table = table, Proposals = [proposal],
            Bodies = sc.World.Obstacles(view.Center, view.Radius, null).Where(o => o.Kind != ObstacleKind.Grid).ToList(),
            Grids = [new HoloGrid { Id = sc.Drone.Id, Name = "Scout", Position = sc.Drone.Position, Radius = sc.Drone.Radius }],
        };
        var scene = HoloComposer.Compose(input, view, new HoloStyle());
        double R = scene.Radius;
        Assert.Equal(0.6, R, 6);
        Assert.Contains(scene.Lines, l => l.Dash > 0 && l.Flow > 0 && l.Color == HoloPalette.Proposed);
        Assert.All(scene.Lines.Where(l => l.Layer == HoloLayer.Map), l => Assert.True(l.A.Length <= R + 1e-6 && l.B.Length <= R + 1e-6));
        Assert.Contains(scene.Labels, l => l.Text.StartsWith("PROPOSED: ORE SURVEY"));
        Assert.Contains(scene.Labels, l => l.Text == "ASTEROID-1");
        Assert.Contains("AWAITING YOUR GO", string.Join("\n", scene.Labels.Select(l => l.Text)));
        Assert.Contains("PROPOSED", scene.Status);
        Assert.True(scene.Lines.Count < HoloComposer.MaxLines);
        // The hologram sits low (looked down onto) and nothing of the map goes below the table top.
        double b = HoloComposer.Base(table, new HoloStyle());
        Assert.InRange(b, 0.2, R);
        Assert.All(scene.Lines.Where(l => l.Layer == HoloLayer.Map), l => Assert.True(l.A.Y >= -b && l.B.Y >= -b));
    }

    [Fact]
    public void A_blocked_plan_shows_red()
    {
        var (sc, report, spec) = SurveyPlan();
        report = report with { Ok = false, Errors = ["battery too low"] };
        var proposal = new HoloProposal { Name = spec.Name, Plan = report.Geometry!, Report = report };
        var table = Table();
        var view = HoloComposer.View(table, [proposal], [], null);
        var scene = HoloComposer.Compose(new HoloInput { Table = table, Proposals = [proposal] }, view, new HoloStyle());
        Assert.Contains(scene.Lines, l => l.Color == HoloPalette.Warning);
        Assert.Contains(scene.Labels, l => l.Text.StartsWith("PLAN BLOCKED"));
    }

    [Fact]
    public void The_own_ship_is_a_model_in_its_own_frame()
    {
        var table = Table();
        var shape = new GridShape(1, [new LocalBox(new V3(-20, -5, -20), new V3(20, 5, 20))]);
        var input = new HoloInput { Table = table, Grids = [new HoloGrid { Id = "station-1", Name = "Base", Position = V3.Zero, Radius = 30, IsStatic = true, Shape = shape }] };
        var view = new HoloView(V3.Zero, 150);
        var scene = HoloComposer.Compose(input, view, new HoloStyle());
        var own = scene.Lines.Where(l => l.Layer == HoloLayer.Own).ToList();
        Assert.Equal(12, own.Count);
        Assert.All(own, l => Assert.True(l.A.Length < 0.3));
        Assert.Contains(scene.Labels, l => l.Text == "BASE");
        Assert.Contains(scene.Labels, l => l.Text == "STANDING BY");
    }

    // ------------------------------------------------------------------ through the link

    [Fact]
    public async Task Holo_and_hud_switch_off_and_on_live_and_the_choice_is_kept()
    {
        var sc = new Scenario();
        var game = new SimGame(sc);
        game.Tables.Clear();
        game.Tables.Add(Table());
        string dir = Path.Combine(Path.GetTempPath(), "vesper-features-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using (var host = new LinkHost("test", _ => { }, Path.Combine(dir, "status.json")))
            {
                void Ticks(int n)
                {
                    for (int i = 0; i < n; i++)
                    {
                        host.Tick(game);
                        sc.World.Step();
                    }
                }
                async Task<JsonElement> Call(string method, string json) =>
                    JsonSerializer.SerializeToElement(await host.Handle(method, new Params(P(json)), default), Protocol.Json);

                Ticks(HoloHost.DiscoverEvery + HoloHost.ComposeEvery);
                Assert.Single(host.Holo.Board.Tables);
                var t0 = DateTime.UtcNow;
                host.Hud.Set(new Params(P("""{"state": {"visible": true, "reply": "hi"}}""")), t0);
                Assert.True(host.Hud.Current(t0).Visible);

                var f = await Call("link.features", """{"holo": false, "hud": false}""");
                Assert.False(f.GetProperty("holo").GetBoolean());
                Ticks(1);
                Assert.Empty(host.Holo.Board.Tables); // the hologram is gone at once
                Assert.False(host.Hud.Current(t0).Visible); // whatever the companion sends
                Ticks(HoloHost.DiscoverEvery + HoloHost.ComposeEvery);
                Assert.Empty(host.Holo.Board.Tables);
                var st = await Call("link.status", "{}");
                Assert.False(st.GetProperty("features").GetProperty("hud").GetBoolean());
                Assert.True(st.GetProperty("pace").TryGetProperty("tick", out _));

                f = await Call("link.features", """{"hud": true}"""); // one at a time
                Assert.True(f.GetProperty("hud").GetBoolean());
                Assert.False(f.GetProperty("holo").GetBoolean());
            }
            using (var again = new LinkHost("test", _ => { }, Path.Combine(dir, "status.json")))
            {
                Assert.False(again.Features.Holo); // kept for the next game session
                Assert.True(again.Features.Hud);
                again.Features.Set(true, null);
            }
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Pace_counts_beats_and_hitches()
    {
        var perf = new PerfMeter();
        long t = System.Diagnostics.Stopwatch.GetTimestamp();
        long ms(double x) => t + (long)(x * System.Diagnostics.Stopwatch.Frequency / 1000);
        double at = 0;
        perf.BeatAt("frame", ms(at));
        foreach (double gap in new[] { 16.7, 16.7, 70, 16.7, 150, 16.7, 5000, 16.7 })
            perf.BeatAt("frame", ms(at += gap));
        var p = perf.PaceSnapshot()["frame"];
        Assert.Equal(7, p.Beats); // the 5 s pause is not a hitch
        Assert.Equal(150, p.MaxMs);
        Assert.Equal(2, p.Over50Ms);
        Assert.Equal(1, p.Over100Ms);
        Assert.InRange(p.PerSecond, 22, 24); // 7 beats in 303.5 ms of running
    }

    [Fact]
    public async Task Mission_check_proposes_on_the_table_and_start_turns_it_into_the_mission()
    {
        var sc = new Scenario();
        var game = new SimGame(sc);
        game.Tables.Clear();
        game.Tables.Add(Table());
        using var host = new LinkHost("test", _ => { });
        string spec = """{"name": "Ore survey", "drone": "Scout", "steps": [{"do": "undock"}, {"do": "survey"}, {"do": "return_home"}, {"do": "dock"}]}""";

        // Drive the host by hand: requests queue, ticks run them.
        async Task<JsonElement> Call(string method, string json)
        {
            var t = host.Handle(method, new Params(P(json)), default);
            for (int i = 0; i < 400 && !t.IsCompleted; i++)
            {
                host.Tick(game);
                sc.World.Step();
                await Task.Yield();
            }
            return JsonSerializer.SerializeToElement(await t, Protocol.Json);
        }
        void Ticks(int n)
        {
            for (int i = 0; i < n; i++)
            {
                host.Tick(game);
                sc.World.Step();
            }
        }

        await Call("mission.check", $$"""{"spec": {{spec}}}""");
        Ticks(HoloHost.DiscoverEvery + HoloHost.ComposeEvery);
        var st = await Call("holo.status", "{}");
        Assert.Equal("Ore survey", st.GetProperty("proposals")[0].GetProperty("name").GetString());
        var table = st.GetProperty("tables")[0];
        Assert.Contains("PROPOSED", table.GetProperty("summary").GetString());
        Assert.True(table.GetProperty("lines").GetInt32() > 50);
        Assert.Contains("PROPOSED", game.Screens["emitter-1"]);

        await Call("mission.start", $$"""{"spec": {{spec}}}""");
        Ticks(HoloHost.ComposeEvery * 10);
        st = await Call("holo.status", "{}");
        Assert.Equal(0, st.GetProperty("proposals").GetArrayLength());
        Assert.Contains("ACTIVE: ORE SURVEY", st.GetProperty("tables")[0].GetProperty("summary").GetString());
        var board = host.Holo.Board;
        Assert.Contains(board.Tables[0].Scene.Lines, l => l.Color == HoloPalette.Trail.Fade(1) || l.Color.G == HoloPalette.Active.G);

        var style = await Call("holo.style", """{"width": 2, "scan": false}""");
        Assert.Equal(2, style.GetProperty("width").GetDouble());
        Assert.False(host.Holo.Board.Style.Scan);

        var focus = await Call("holo.focus", """{"target": "asteroid-1"}""");
        Assert.Equal("asteroid-1", focus.GetProperty("label").GetString());
        Ticks(HoloHost.ComposeEvery);
        Assert.Equal(sc.Asteroid.Center, host.Holo.Board.Tables[0].Scene.Center);
        await Call("holo.focus", """{"target": "auto"}""");
        Assert.Null(host.Holo.Focus);
    }
}

/// <summary>Offline look at the hologram: set HOLO_SVG to a file path and run this test (a perspective SVG).</summary>
public class HoloPreview
{
    private sealed class Svg : IHoloSink
    {
        public readonly System.Text.StringBuilder Body = new();
        private readonly V3 _eye = new(1.6, 1.9, 2.4);
        private readonly V3 _at = new(0, 1.4, 0);

        private (double X, double Y, double Z) P(V3 p)
        {
            V3 f = (_at - _eye).Normalized(), r = V3.Cross(f, V3.UnitY).Normalized(), u = V3.Cross(r, f);
            V3 d = p - _eye;
            double z = V3.Dot(d, f);
            return (500 + 700 * V3.Dot(d, r) / z, 400 - 700 * V3.Dot(d, u) / z, z);
        }

        private static string C(HoloColor c) => $"rgba({c.R},{c.G},{c.B},{c.A / 255.0:0.###})";

        public void Line(V3 a, HoloColor colorA, V3 b, HoloColor colorB, float width)
        {
            var (x1, y1, _) = P(a);
            var (x2, y2, _) = P(b);
            Body.Append(System.FormattableString.Invariant($"<line x1='{x1:0.#}' y1='{y1:0.#}' x2='{x2:0.#}' y2='{y2:0.#}' stroke='{C(colorA)}' stroke-width='{width * 1.4:0.##}'/>\n"));
        }

        public void Fill(V3 p0, V3 p1, V3 p2, V3 p3, HoloColor color)
        {
            var pts = string.Join(" ", new[] { p0, p1, p2, p3 }.Select(p => P(p)).Select(p => System.FormattableString.Invariant($"{p.X:0.#},{p.Y:0.#}")));
            Body.Append($"<polygon points='{pts}' fill='{C(color)}'/>\n");
        }

        public void Label(V3 position, string text, HoloColor color, double height)
        {
            var (x, y, z) = P(position);
            Body.Append(System.FormattableString.Invariant($"<text x='{x:0.#}' y='{y:0.#}' fill='{C(color)}' font-size='{700 * height / z * 1.4:0.#}' font-family='Consolas' text-anchor='middle'>{System.Security.SecurityElement.Escape(text)}</text>\n"));
        }
    }

    [Fact]
    public void Render_svg()
    {
        string? path = Environment.GetEnvironmentVariable("HOLO_SVG");
        if (string.IsNullOrEmpty(path))
            return;
        var sc = new Scenario();
        var spec = Scenario.Spec("""{"name": "Ore survey", "drone": "Scout", "steps": [{"do": "undock"}, {"do": "survey"}, {"do": "return_home"}, {"do": "dock"}]}""");
        var report = MissionCheck.Run(spec, sc.Drone, sc.World);
        var table = new HoloTableInfo
        {
            Id = "e", Name = "Holo Table", GridId = "station-1", GridName = "Base", GridPosition = V3.Zero, GridOrientation = Q.Identity,
            TopLocal = new V3(0, 0.9, 0), TableLocal = Q.Identity, SizeHint = 0.6, OnTable = true,
        };
        sc.World.Asteroids.Add(new SimAsteroid("asteroid-2", new V3(-700, -150, 500), 120, 200));
        sc.World.Asteroids.Add(new SimAsteroid("asteroid-3", new V3(400, 300, 900), 60, 100));
        var proposal = new HoloProposal { Name = spec.Name, Plan = report.Geometry!, Report = report };
        var view = HoloComposer.View(table, [proposal], [], null);
        var station = new GridShape(1, [new LocalBox(new V3(-30, -6, -12), new V3(30, 6, 12)), new LocalBox(new V3(-8, 6, -8), new V3(8, 30, 8)), new LocalBox(new V3(25, -15, -4), new V3(40, 15, 4))]);
        var drone = new GridShape(1, [new LocalBox(new V3(-1.5, -1, -3), new V3(1.5, 1, 3)), new LocalBox(new V3(-3, -0.3, 0), new V3(3, 0.3, 2))]);
        var input = new HoloInput
        {
            Table = table, Proposals = [proposal],
            Bodies = sc.World.Obstacles(view.Center, view.Radius, null).Where(o => o.Kind != ObstacleKind.Grid).Select(o => o with { HalfExtents = V3.One * o.Radius / System.Math.Sqrt(3) }).ToList(),
            Grids =
            [
                new HoloGrid { Id = "station-1", Name = "Base", Position = V3.Zero, Radius = 45, IsStatic = true, Shape = station },
                new HoloGrid { Id = sc.Drone.Id, Name = "Scout", Position = sc.Drone.Position, Radius = sc.Drone.Radius, Shape = drone },
            ],
        };
        var scene = HoloComposer.Compose(input, view, new HoloStyle());
        var svg = new Svg();
        HoloRenderer.Render(scene, new HoloPose(table.Top + V3.UnitY * HoloComposer.Base(table, new HoloStyle()), Q.Identity, Q.Identity), 1.3, new HoloStyle(), svg);
        File.WriteAllText(path, $"<svg xmlns='http://www.w3.org/2000/svg' width='1000' height='800'><rect width='1000' height='800' fill='#05080c'/>\n{svg.Body}</svg>");
    }
}
