using SE2Vesper.Math;
using SE2Vesper.Missions;
using SE2Vesper.Ships;

namespace SE2Vesper.Tests.Sim;

/// <summary>A station with a dock, a drone docked to it, and an asteroid with ore 1.6 km away.</summary>
public sealed class Scenario
{
    public SimWorld World { get; } = new();
    public SimStation Station { get; }
    public SimConnector Dock { get; }
    public SimDrone Drone { get; }
    public SimConnector DroneConnector { get; }
    public SimAsteroid Asteroid { get; }

    public Scenario(bool docked = true, V3? gravity = null)
    {
        World.Gravity = gravity ?? V3.Zero;
        Station = new SimStation { Id = "station-1", Name = "Base", Center = V3.Zero, Radius = 40 };
        Dock = Station.AddConnector("Dock", new V3(1, 0, 0));
        World.Stations.Add(Station);

        Drone = World.AddDrone(new V3(200, 0, 0));
        // Connector on the drone's nose.
        DroneConnector = new SimConnector { Id = "drone-1-c1", Name = "Connector", LocalPivot = new V3(0, 0, -Drone.Radius), LocalForward = V3.Forward, LocalUp = V3.Up };
        Drone.ConnectorList.Add(DroneConnector);
        if (docked)
            World.DockAt(Drone, DroneConnector, Station, Dock);

        Asteroid = new SimAsteroid("asteroid-1", new V3(1500, 200, -600), 250, 380);
        World.Asteroids.Add(Asteroid);
        var rng = new Random(7);
        string[] ores = ["Iron", "Nickel", "Silicon", "Iron", "Cobalt", "Gold"];
        for (int i = 0; i < ores.Length; i++)
        {
            V3 dir = new V3(rng.NextDouble() * 2 - 1, rng.NextDouble() * 2 - 1, rng.NextDouble() * 2 - 1).Normalized();
            World.Deposits.Add(new OreDeposit { Ore = ores[i], MaterialId = ores[i] + "Ore", Center = Asteroid.Center + dir * (Asteroid.Radius - 10), Size = 8 });
        }
    }

    public static MissionSpec Spec(string json)
    {
        var spec = MissionSpec.Parse(json, out var errors);
        Assert.True(spec is not null, string.Join("\n", errors));
        return spec!;
    }

    /// <summary>Ticks the mission and the world until the mission ends (or the time runs out). Returns sim seconds.</summary>
    public double Run(MissionRunner runner, double maxSeconds = 3600, Action<double>? everyTick = null)
    {
        double start = World.Time;
        while (runner.Active && World.Time - start < maxSeconds)
        {
            runner.Tick();
            World.Step();
            everyTick?.Invoke(World.Time - start);
        }
        return World.Time - start;
    }

    public string Trace(MissionRunner runner) =>
        string.Join("\n", runner.Events.Select(e => $"{e.Time,8:0.0} [{e.Level}] {e.Message}"));
}
