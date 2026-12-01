using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using SE2Vesper.Holo;
using SE2Vesper.Link;
using SE2Vesper.Math;
using SE2Vesper.Missions;
using SE2Vesper.Ships;
using SE2Vesper.Tests.Sim;

namespace SE2Vesper.Tests;

/// <summary>IGameApi over the simulator.</summary>
internal sealed class SimGame(Scenario sc) : IGameApi
{
    public bool Loaded { get; set; } = true;
    public bool WorldLoaded => Loaded;
    public bool Paused => false;
    public IWorld World => sc.World;

    /// <summary>Where the player stands (a receiver for antenna broadcasts).</summary>
    public V3 Player { get; set; } = new(50, 0, 0);

    public WorldInfo Info() => new() { Loaded = Loaded, Name = "Sim", Time = sc.World.Time, PlayerPosition = Player };

    public IReadOnlyList<GridSummary> Grids(V3 near, double radius) =>
    [
        .. sc.World.Drones.Select(d => new GridSummary { Id = d.Id, Name = d.Name, Position = d.Position, Distance = V3.Distance(near, d.Position), Radius = d.Radius, Mass = d.Mass }),
        .. sc.World.Stations.Select(s => new GridSummary { Id = s.Id, Name = s.Name, Position = s.Center, Distance = V3.Distance(near, s.Center), IsStatic = true, Radius = s.Radius }),
    ];

    public IDrone? Drone(string reference, out string? error)
    {
        error = null;
        var d = sc.World.Drones.FirstOrDefault(x => x.Id == reference || x.Name.Equals(reference, StringComparison.OrdinalIgnoreCase));
        if (d is null)
            error = $"no grid \"{reference}\"";
        return d;
    }

    public void Tick() { }

    public IReadOnlyDictionary<string, string> Diagnostics { get; } = new Dictionary<string, string> { ["sim"] = "ok" };

    /// <summary>The holo tables: one on the station (Base) by default, scanning 20 km around it.</summary>
    public List<HoloTableInfo> Tables { get; } = [BaseTable];

    public static HoloTableInfo BaseTable => new()
    {
        Id = "emitter-1", Name = "Holo Table", GridId = "station-1", GridName = "Base", GridPosition = V3.Zero, GridOrientation = Q.Identity,
        TopLocal = new V3(0, 1, 0), TableLocal = Q.Identity, SizeHint = 0.6, OnTable = true, HasScreen = true,
    };
    public Dictionary<string, string> Screens { get; } = [];

    /// <summary>Working antennas (grid id, position, broadcast range).</summary>
    public List<Broadcaster> Broadcasters { get; } = [];

    public IReadOnlyList<Broadcaster> Antennas() => Broadcasters;

    public IReadOnlyList<HoloTableInfo> HoloTables(IReadOnlyCollection<string> attached) => Tables;

    /// <summary>Drones are a 3 x 2 x 6 m hull with a 1 m nose block.</summary>
    public GridShape? Shape(string gridId) =>
        sc.World.Drones.Any(d => d.Id == gridId) ? new GridShape(1, [new LocalBox(new V3(-1.5, -1, -3), new V3(1.5, 1, 3)), new LocalBox(new V3(-0.5, -0.5, -4), new V3(0.5, 0.5, -3))]) : null;

    public void ShowHoloStatus(string tableId, string markdown) => Screens[tableId] = markdown;
}

public class LinkTests
{
    private static JsonElement P(string json) => JsonDocument.Parse(json).RootElement.Clone();

    /// <summary>Runs the game loop on a background thread, as the game would.</summary>
    private sealed class Loop : IDisposable
    {
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _task;

        public Loop(LinkHost host, SimGame game, Scenario sc, int ticksPerSlice = 60)
        {
            _task = Task.Run(() =>
            {
                while (!_cts.IsCancellationRequested)
                {
                    lock (sc)
                    {
                        for (int i = 0; i < ticksPerSlice; i++)
                        {
                            host.Tick(game);
                            sc.World.Step();
                        }
                    }
                    Thread.Sleep(1);
                }
            });
        }

        public void Dispose()
        {
            _cts.Cancel();
            _task.Wait();
        }
    }

    [Fact]
    public async Task Answers_game_requests_through_the_tick_queue()
    {
        var sc = new Scenario();
        var game = new SimGame(sc);
        using var host = new LinkHost("test", _ => { });
        using var loop = new Loop(host, game, sc);

        var grids = JsonSerializer.SerializeToElement(await host.Handle("grids.list", new Params(P("{}")), default), Protocol.Json);
        Assert.Equal(2, grids.GetProperty("count").GetInt32());
        Assert.Equal("Scout", grids.GetProperty("grids")[0].GetProperty("name").GetString());

        var info = JsonSerializer.SerializeToElement(await host.Handle("grid.info", new Params(P("""{"grid": "Scout"}""")), default), Protocol.Json);
        Assert.Equal("connected", info.GetProperty("connectors")[0].GetProperty("status").GetString());
        Assert.Equal(3, info.GetProperty("ship").GetProperty("position").GetArrayLength());

        var err = await Assert.ThrowsAsync<LinkException>(() => host.Handle("grid.info", new Params(P("""{"grid": "Nope"}""")), default));
        Assert.Contains("Nope", err.Message);
        await Assert.ThrowsAsync<LinkException>(() => host.Handle("warp.drive", new Params(P("{}")), default));
    }

    [Fact]
    public async Task Runs_a_mission_from_request_to_completion()
    {
        var sc = new Scenario();
        var game = new SimGame(sc);
        using var host = new LinkHost("test", _ => { });
        using var loop = new Loop(host, game, sc, ticksPerSlice: 600);
        string spec = """{"drone": "Scout", "steps": [{"do": "undock"}, {"do": "survey"}, {"do": "return_home"}, {"do": "dock"}]}""";

        var check = JsonSerializer.SerializeToElement(await host.Handle("mission.check", new Params(P($$"""{"spec": {{spec}}}""")), default), Protocol.Json);
        Assert.True(check.GetProperty("ok").GetBoolean(), check.ToString());

        var started = JsonSerializer.SerializeToElement(await host.Handle("mission.start", new Params(P($$"""{"spec": {{spec}}}""")), default), Protocol.Json);
        Assert.Equal("m1", started.GetProperty("id").GetString());
        Assert.Equal("running", started.GetProperty("state").GetString());

        var busy = await Assert.ThrowsAsync<LinkException>(() => host.Handle("mission.start", new Params(P($$"""{"spec": {{spec}}}""")), default));
        Assert.Contains("already flying", busy.Message);

        // Follow the events like an agent would until the mission ends.
        long since = 0;
        string state = "running";
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (state is "running" or "returning" && DateTime.UtcNow < deadline)
        {
            var ev = JsonSerializer.SerializeToElement(await host.Handle("events.wait", new Params(P($$"""{"since": {{since}}, "timeout": 2}""")), default), Protocol.Json);
            since = ev.GetProperty("last").GetInt64();
            var st = JsonSerializer.SerializeToElement(await host.Handle("mission.status", new Params(P("""{"id": "m1"}""")), default), Protocol.Json);
            state = st.GetProperty("state").GetString()!;
        }
        Assert.Equal("completed", state);
        var finds = JsonSerializer.SerializeToElement(await host.Handle("mission.finds", new Params(P("""{"id": "m1"}""")), default), Protocol.Json);
        Assert.Equal(sc.World.Deposits.Count, finds.GetProperty("count").GetInt32());
        var events = JsonSerializer.SerializeToElement(await host.Handle("mission.events", new Params(P("""{"id": "m1"}""")), default), Protocol.Json);
        Assert.Contains(events.GetProperty("events").EnumerateArray(), e => e.GetProperty("message").GetString()!.Contains("docked to Base/Dock"));
    }

    [Fact]
    public async Task Times_out_when_the_game_does_not_tick()
    {
        using var host = new LinkHost("test", _ => { });
        var task = host.Handle("world.info", new Params(P("{}")), default);
        var e = await Assert.ThrowsAsync<LinkException>(() => task);
        Assert.Contains("not simulating", e.Message);
    }

    [Fact]
    public async Task Fails_requests_while_no_world_is_loaded_and_aborts_missions_on_unload()
    {
        var sc = new Scenario();
        var game = new SimGame(sc) { Loaded = true };
        using var host = new LinkHost("test", _ => { });
        using (new Loop(host, game, sc))
        {
            await host.Handle("mission.start", new Params(P("""{"spec": {"drone": "Scout", "steps": [{"do": "undock"}, {"do": "goto", "to": [3000, 0, 0]}]}}""")), default);
            game.Loaded = false;
            var e = await Assert.ThrowsAsync<LinkException>(() => host.Handle("world.info", new Params(P("{}")), default));
            Assert.Contains("no world", e.Message);
        }
        Assert.True(sc.Drone.Commands > 0);
    }

    [Fact]
    public async Task Serves_the_protocol_over_a_named_pipe()
    {
        var sc = new Scenario();
        var game = new SimGame(sc);
        using var host = new LinkHost("test", _ => { });
        string name = $"se2-vesper-test-{Guid.NewGuid():N}";
        using var server = new PipeServer(name, host.Handle, _ => { });
        server.Start();
        using var loop = new Loop(host, game, sc);

        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(5000);
        using var reader = new StreamReader(client, new UTF8Encoding(false), false, 4096, leaveOpen: true);
        using var writer = new StreamWriter(client, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };

        async Task<JsonElement> Call(string line)
        {
            await writer.WriteLineAsync(line);
            return JsonDocument.Parse((await reader.ReadLineAsync())!).RootElement.Clone();
        }

        var pong = await Call("""{"id": 1, "method": "link.ping"}""");
        Assert.True(pong.GetProperty("ok").GetBoolean());
        Assert.Equal(1, pong.GetProperty("id").GetInt32());

        var grids = await Call("""{"id": "a", "method": "grids.list", "params": {"radius": 1000}}""");
        Assert.True(grids.GetProperty("ok").GetBoolean(), grids.ToString());
        Assert.Equal("a", grids.GetProperty("id").GetString());

        var bad = await Call("""{"id": 3, "method": "mission.start", "params": {"spec": {"drone": "Scout", "steps": [{"do": "fly"}]}}}""");
        Assert.False(bad.GetProperty("ok").GetBoolean());
        Assert.Contains("unknown step", bad.GetProperty("error").GetString());

        var junk = await Call("not json");
        Assert.False(junk.GetProperty("ok").GetBoolean());

        var status = await Call("""{"method": "link.status"}""");
        Assert.True(status.GetProperty("result").GetProperty("simulating").GetBoolean());
    }
}
