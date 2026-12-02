using System.Text.Json;
using SE2Vesper.Holo;
using SE2Vesper.Link;
using SE2Vesper.Math;
using SE2Vesper.Tests.Sim;

namespace SE2Vesper.Tests;

/// <summary>The holo table's in-game control panel: layout, aiming, and what the buttons do.</summary>
public class HoloControlsTests
{
    private static readonly HoloScene Scene = new() { Radius = 0.6, Base = 0.35 };
    private static readonly HoloPose Pose = new(new V3(0, 1.35, 0), Q.Identity, Q.Identity); // table top at y = 1

    [Fact]
    public void Panel_shows_only_within_reach_and_faces_the_viewer()
    {
        Assert.Empty(HoloControls.Layout(Scene, Pose, new V3(0, 1.7, 20), proposal: false));
        var cam = new V3(0, 1.7, 2.5);
        var buttons = HoloControls.Layout(Scene, Pose, cam, proposal: false);
        Assert.Equal(8, buttons.Count); // six view buttons, focus and labels
        Assert.All(buttons, b => Assert.True(b.Center.Z > 0.5, "on the viewer's side of the table"));
        Assert.All(buttons, b => Assert.True(b.Center.Y > 1 && b.Center.Y < 1.5, "just above the table top"));
        // the viewer's left to right reads ZOOM - ... RAISE
        var row1 = buttons.Take(6).ToList();
        Assert.True(row1.Zip(row1.Skip(1)).All(p => p.First.Center.X < p.Second.Center.X));
        Assert.Equal(10, HoloControls.Layout(Scene, Pose, cam, proposal: true).Count); // GO and CLEAR join
    }

    [Fact]
    public void Panel_keeps_an_arms_length_from_a_viewer_leaning_over_a_big_hologram()
    {
        var big = new HoloScene { Radius = 1.0, Base = 0.55 };
        var pose = new HoloPose(new V3(0, 1.55, 0), Q.Identity, Q.Identity);
        var cam = new V3(0, 1.7, 1.1); // at the table edge, inside the hologram's footprint
        var buttons = HoloControls.Layout(big, pose, cam, proposal: false);
        Assert.All(buttons, b => Assert.True(cam.Z - b.Center.Z >= HoloControls.ArmLength - 0.06, $"{b.Text} at {b.Center}"));
        double width = buttons.Take(6).Max(b => b.Center.X + b.HalfWidth) - buttons.Take(6).Min(b => b.Center.X - b.HalfWidth);
        Assert.InRange(width, 0.8, 1.6); // fits along a 2.5 m table, the same at any hologram size
    }

    [Fact]
    public void The_crosshair_ray_picks_the_button_it_points_at()
    {
        var cam = new V3(0, 1.7, 2.5);
        var buttons = HoloControls.Layout(Scene, Pose, cam, proposal: true);
        foreach (var b in buttons)
            Assert.Equal(b.Control, HoloControls.Hit(buttons, cam, b.Center - cam)?.Control);
        Assert.Null(HoloControls.Hit(buttons, cam, new V3(0, 1, 0))); // looking up
        Assert.True(HoloControls.Aims(Scene, Pose, cam, Pose.Anchor - cam));
        Assert.False(HoloControls.Aims(Scene, Pose, cam, new V3(1, 0, 0)));
    }

    [Fact]
    public void Panel_draws_buttons_hover_and_the_hint()
    {
        var buttons = HoloControls.Layout(Scene, Pose, new V3(0, 1.7, 2.5), proposal: false);
        var sink = new Recorder();
        int plain = HoloControls.Draw(buttons, null, null, 1, sink);
        Assert.Equal(buttons.Count * 4, plain);
        Assert.Contains(sink.Labels, l => l == HoloControls.Hint);
        Assert.True(HoloControls.Draw(buttons, HoloControl.ZoomIn, null, 1, new Recorder()) > plain, "the hovered button is filled");
        // every button sits on a backing drawn before its outline, so the hologram behind it does not show through
        Assert.Equal(buttons.Count, sink.Order.Count(o => o == "fill"));
        Assert.All(sink.Order.Select((o, i) => (o, i)).Where(x => x.o == "fill"), x => Assert.Equal("line", sink.Order[x.i + 1]));
    }

    private sealed class Recorder : IHoloSink
    {
        public readonly List<string> Labels = [];
        public readonly List<string> Order = [];

        public void Line(V3 a, HoloColor colorA, V3 b, HoloColor colorB, float width) => Order.Add("line");

        public void Fill(V3 p0, V3 p1, V3 p2, V3 p3, HoloColor color) => Order.Add("fill");

        public void Label(V3 position, string text, HoloColor color, double height) => Labels.Add(text);
    }

    [Fact]
    public async Task Buttons_zoom_resize_focus_and_fly_the_proposed_plan()
    {
        var sc = new Scenario();
        var game = new SimGame(sc);
        game.Tables.Clear();
        game.Tables.Add(new HoloTableInfo
        {
            Id = "emitter-1", Name = "Holo Table", GridId = "station-1", GridName = "Base", GridPosition = V3.Zero, GridOrientation = Q.Identity,
            TopLocal = new V3(0, 1, 0), TableLocal = Q.Identity, SizeHint = 0.6, OnTable = true,
        });
        using var host = new LinkHost("test", _ => { });
        void Ticks(int n)
        {
            for (int i = 0; i < n; i++)
            {
                host.Tick(game);
                sc.World.Step();
            }
        }
        async Task<JsonElement> Call(string method, string json)
        {
            var t = host.Handle(method, new Params(JsonDocument.Parse(json).RootElement.Clone()), default);
            for (int i = 0; i < 400 && !t.IsCompleted; i++)
            {
                host.Tick(game);
                sc.World.Step();
                await Task.Yield();
            }
            return JsonSerializer.SerializeToElement(await t, Protocol.Json);
        }

        Ticks(HoloHost.DiscoverEvery + HoloHost.ComposeEvery);
        double range = host.Holo.Board.Tables[0].Scene.ViewRadius;
        host.Holo.Press(HoloControl.ZoomIn);
        Ticks(1);
        Assert.Equal(2, host.Holo.Style.Zoom);
        Assert.True(host.Holo.Board.Tables[0].Scene.ViewRadius < range, "zoomed in at once");
        Assert.Equal("ZOOM 2x", host.Holo.Toast?.Text);

        host.Holo.Press(HoloControl.Bigger);
        host.Holo.Press(HoloControl.Raise);
        host.Holo.Press(HoloControl.Labels);
        Ticks(1);
        Assert.Equal(0.75, host.Holo.Style.Radius, 3);
        Assert.True(host.Holo.Style.Height > 0.75 * 0.5);
        Assert.False(host.Holo.Style.Labels);

        host.Holo.Press(HoloControl.Focus);
        Ticks(1);
        Assert.Equal(HoloHost.ShipFocusRadius, host.Holo.Focus?.Radius);
        host.Holo.Press(HoloControl.Focus);
        Ticks(1);
        Assert.Equal("FOCUS: SCAN RANGE 20 KM", host.Holo.Toast?.Text);
        Assert.True(host.Holo.Focus?.Radius > 20_000, "the whole scan range in view (at zoom 1)");
        host.Holo.Press(HoloControl.Focus);
        Ticks(1);
        Assert.Null(host.Holo.Focus);

        // GO flies what mission.check proposed, from the table
        host.Holo.Press(HoloControl.Go);
        Ticks(1);
        Assert.Equal("no plan is proposed", host.Holo.Toast?.Text);
        await Call("mission.check", """{"spec": {"name": "Hop", "drone": "Scout", "steps": [{"do": "undock"}, {"do": "goto", "to": [300, 0, 600]}]}}""");
        Assert.Single(host.Holo.Proposals);
        host.Holo.Press(HoloControl.Go);
        Ticks(2);
        Assert.Equal("GO: Hop", host.Holo.Toast?.Text);
        var missions = await Call("mission.status", "{}");
        Assert.Contains(missions.GetProperty("missions").EnumerateArray(), m => m.GetProperty("name").GetString() == "Hop");

        // CLEAR takes a proposal down (and mission.start proposed has nothing to fly then)
        await Call("mission.check", """{"spec": {"name": "Hop 2", "drone": "Scout", "steps": [{"do": "goto", "to": [0, 0, 900]}]}}""");
        host.Holo.Press(HoloControl.Clear);
        Ticks(1);
        Assert.Empty(host.Holo.Proposals);
        await Assert.ThrowsAsync<LinkException>(() => Call("mission.start", """{"proposed": true}"""));
    }
    [Fact]
    public async Task Two_ships_planned_together_go_up_side_by_side_and_fly_on_one_go()
    {
        var sc = new Scenario(docked: false);
        sc.World.AddDrone(new V3(-200, 0, 0), "Miner");
        var game = new SimGame(sc);
        game.Tables.Clear();
        game.Tables.Add(new HoloTableInfo
        {
            Id = "emitter-1", Name = "Holo Table", GridId = "station-1", GridName = "Base", GridPosition = V3.Zero, GridOrientation = Q.Identity,
            TopLocal = new V3(0, 1, 0), TableLocal = Q.Identity, SizeHint = 0.6, OnTable = true, HasScreen = true,
        });
        using var host = new LinkHost("test", _ => { });
        async Task<JsonElement> Call(string method, string json)
        {
            var t = host.Handle(method, new Params(JsonDocument.Parse(json).RootElement.Clone()), default);
            for (int i = 0; i < 400 && !t.IsCompleted; i++)
            {
                host.Tick(game);
                sc.World.Step();
                await Task.Yield();
            }
            return JsonSerializer.SerializeToElement(await t, Protocol.Json);
        }

        await Call("mission.check", """{"spec": {"name": "Scout run", "drone": "Scout", "steps": [{"do": "goto", "to": [300, 0, 600]}]}}""");
        await Call("mission.check", """{"spec": {"name": "Miner run", "drone": "Miner", "steps": [{"do": "goto", "to": [-300, 0, 600]}]}}""");
        // a second plan for the same ship replaces its first: one plan per ship
        await Call("mission.check", """{"spec": {"name": "Scout run 2", "drone": "Scout", "steps": [{"do": "goto", "to": [300, 0, 700]}]}}""");
        Assert.Equal(["Scout run 2", "Miner run"], host.Holo.Proposals.Select(p => p.Name));
        for (int i = 0; i < HoloHost.DiscoverEvery + HoloHost.ComposeEvery; i++)
        {
            host.Tick(game);
            sc.World.Step();
        }
        var status = await Call("holo.status", "{}");
        Assert.Equal(2, status.GetProperty("proposals").GetArrayLength());
        Assert.Equal("PROPOSED: 2 PLANS", status.GetProperty("tables")[0].GetProperty("summary").GetString()!.Split(" | ")[0]);
        Assert.Contains("GO flies them all", game.Screens["emitter-1"]);

        var started = await Call("mission.start", """{"proposed": true}""");
        Assert.Equal(["Scout run 2", "Miner run"], started.GetProperty("missions").EnumerateArray().Select(m => m.GetProperty("name").GetString()));
        Assert.Equal(0, started.GetProperty("errors").GetArrayLength());
        Assert.Empty(host.Holo.Proposals);

        // one ship's plan can be started (or cleared) alone
        var c1 = await Call("mission.check", """{"spec": {"name": "Later", "drone": "Miner", "steps": [{"do": "wait", "seconds": 1}]}}""");
        Assert.False(c1.GetProperty("ok").GetBoolean()); // Miner is busy flying: blocked, shown, not startable
        await Assert.ThrowsAsync<LinkException>(() => Call("mission.start", """{"proposed": true, "drone": "Miner"}"""));
        var cleared = await Call("holo.clear", """{"drone": "Miner"}""");
        Assert.Equal(1, cleared.GetProperty("count").GetInt32());
    }
}
