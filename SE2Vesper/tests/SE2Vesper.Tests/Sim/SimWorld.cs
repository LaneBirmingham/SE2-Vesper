using SE2Vesper.Math;
using SE2Vesper.Ships;

namespace SE2Vesper.Tests.Sim;

/// <summary>A rock: the real body is a sphere of <see cref="Radius"/>; the game reports a looser bounding box.</summary>
public sealed record SimAsteroid(string Id, V3 Center, double Radius, double BoundingRadius);

public sealed class SimStation
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required V3 Center { get; init; }
    public required double Radius { get; init; }
    public List<SimConnector> Connectors { get; } = [];

    /// <summary>A connector on the station surface facing <paramref name="normal"/>.</summary>
    public SimConnector AddConnector(string name, V3 normal)
    {
        V3 n = normal.Normalized();
        var c = new SimConnector { Id = $"{Id}-c{Connectors.Count + 1}", Name = name, LocalPivot = n * Radius, LocalForward = n, LocalUp = n.AnyPerpendicular() };
        Connectors.Add(c);
        return c;
    }
}

public sealed class SimWorld : IWorld
{
    public double Time { get; private set; }
    public double MaxSpeed { get; set; } = IWorld.GameMaxSpeed;
    public V3 Gravity { get; set; }
    public bool Raycasts { get; set; } = true;
    public List<SimAsteroid> Asteroids { get; } = [];
    public List<SimStation> Stations { get; } = [];
    public List<SimDrone> Drones { get; } = [];
    public List<OreDeposit> Deposits { get; } = [];
    public List<(string Name, V3 Position)> Markers { get; } = [];
    public int RaycastCount { get; private set; }
    /// <summary>Deepest the drone got into a rock or station (m), and when.</summary>
    public double WorstPenetration { get; private set; }

    public SimDrone AddDrone(V3 position, string name = "Scout")
    {
        var d = new SimDrone(this, $"drone-{Drones.Count + 1}", name) { Position = position };
        Drones.Add(d);
        return d;
    }

    public void Step(double dt = 1.0 / 60)
    {
        Time += dt;
        foreach (var d in Drones)
        {
            d.Step(dt);
            foreach (var a in Asteroids)
                WorstPenetration = System.Math.Max(WorstPenetration, d.Radius - (V3.Distance(d.Position, a.Center) - a.Radius));
            if (!d.Docked)
            {
                foreach (var s in Stations)
                    WorstPenetration = System.Math.Max(WorstPenetration, d.Radius - (V3.Distance(d.Position, s.Center) - s.Radius) - 0.5);
            }
        }
    }

    public IReadOnlyList<Obstacle> Obstacles(V3 near, double radius, string? excludeGridId)
    {
        var list = new List<Obstacle>();
        foreach (var a in Asteroids)
        {
            if (V3.Distance(near, a.Center) - a.BoundingRadius <= radius)
                list.Add(new Obstacle { Id = a.Id, Kind = ObstacleKind.Asteroid, Center = a.Center, Radius = a.BoundingRadius, Name = a.Id });
        }
        foreach (var s in Stations)
        {
            if (V3.Distance(near, s.Center) - s.Radius <= radius)
                list.Add(new Obstacle { Id = s.Id, Kind = ObstacleKind.Grid, Center = s.Center, Radius = s.Radius, Name = s.Name, IsStatic = true });
        }
        foreach (var d in Drones)
        {
            if (d.Id != excludeGridId && V3.Distance(near, d.Position) <= radius)
                list.Add(new Obstacle { Id = d.Id, Kind = ObstacleKind.Grid, Center = d.Position, Radius = d.Radius, Name = d.Name });
        }
        return list;
    }

    public bool CanRaycast => Raycasts;

    public RayHit? CastRay(V3 from, V3 to, string? ignoreGridId)
    {
        RaycastCount++;
        if (!Raycasts)
            return null;
        double best = double.PositiveInfinity;
        string? hitId = null;
        V3 d = to - from;
        double len = d.Length;
        if (len < 1e-9)
            return null;
        V3 dir = d / len;
        void Test(V3 c, double r, string id)
        {
            V3 m = from - c;
            double b = V3.Dot(m, dir);
            double cc = m.LengthSquared - r * r;
            if (cc < 0)
            {
                best = 0;
                hitId = id;
                return;
            }
            double disc = b * b - cc;
            if (disc < 0)
                return;
            double t = -b - System.Math.Sqrt(disc);
            if (t >= 0 && t <= len && t < best)
            {
                best = t;
                hitId = id;
            }
        }
        foreach (var a in Asteroids)
            Test(a.Center, a.Radius, a.Id);
        foreach (var s in Stations)
            Test(s.Center, s.Radius, s.Id);
        return hitId is null ? null : new RayHit(from + dir * best, best, hitId);
    }

    public ConnectorInfo? FindConnector(string reference)
    {
        foreach (var s in Stations)
        {
            foreach (var c in s.Connectors)
            {
                if (c.Id == reference || $"{s.Name}/{c.Name}".Equals(reference, StringComparison.OrdinalIgnoreCase))
                    return StationInfo(s, c);
            }
        }
        foreach (var d in Drones)
        {
            foreach (var c in d.ConnectorList)
            {
                if (c.Id == reference || $"{d.Name}/{c.Name}".Equals(reference, StringComparison.OrdinalIgnoreCase))
                    return Info(c, d);
            }
        }
        return null;
    }

    public bool AddMarker(string name, string description, V3 position)
    {
        Markers.Add((name, position));
        return true;
    }

    private ConnectorInfo StationInfo(SimStation s, SimConnector c) => new()
    {
        Id = c.Id, Name = c.Name, GridId = s.Id, GridName = s.Name, Position = s.Center + c.LocalPivot, Forward = c.LocalForward,
        Up = c.LocalUp, Enabled = true,
        Status = c.LockedTo is not null ? ConnectorStatus.Connected : ConnectorStatus.Unconnected,
        OtherId = c.LockedTo?.Id, OtherGridId = c.LockedTo is { } o ? Drones.FirstOrDefault(d => d.ConnectorList.Contains(o))?.Id : null,
    };

    public ConnectorInfo Info(SimConnector c, SimDrone d)
    {
        var partner = c.LockedTo ?? ReadyPartner(c, d);
        return new ConnectorInfo
        {
            Id = c.Id, Name = c.Name, GridId = d.Id, GridName = d.Name, Position = d.WorldPivot(c), Forward = d.Orientation * c.LocalForward,
            Up = d.Orientation * c.LocalUp, Enabled = true,
            Status = c.LockedTo is not null ? ConnectorStatus.Connected : partner is not null ? ConnectorStatus.Ready : ConnectorStatus.Unconnected,
            OtherId = partner?.Id, OtherGridId = partner is null ? null : Stations.FirstOrDefault(s => s.Connectors.Contains(partner))?.Id,
        };
    }

    /// <summary>A station connector within lock range (0.1 m, facing within 5 degrees).</summary>
    public SimConnector? ReadyPartner(SimConnector c, SimDrone d)
    {
        V3 p = d.WorldPivot(c);
        V3 f = d.Orientation * c.LocalForward;
        foreach (var s in Stations)
        {
            foreach (var sc in s.Connectors)
            {
                if (sc.LockedTo is not null && sc.LockedTo != c)
                    continue;
                V3 sp = s.Center + sc.LocalPivot;
                if (V3.Distance(p, sp) <= 0.1 && V3.Dot(f, -sc.LocalForward) >= System.Math.Cos(5 * System.Math.PI / 180))
                    return sc;
            }
        }
        return null;
    }

    /// <summary>Put a drone docked at a station connector: its connector pivot on the station's, facing it.</summary>
    public void DockAt(SimDrone d, SimConnector droneConnector, SimStation s, SimConnector stationConnector)
    {
        V3 f = stationConnector.LocalForward;
        // Drone orientation: its connector forward faces -f.
        Q worldFrame = Q.FromForwardUp(-f, stationConnector.LocalUp);
        Q localFrame = Q.FromForwardUp(droneConnector.LocalForward, droneConnector.LocalUp);
        d.Orientation = (worldFrame * localFrame.Inverse()).Normalized();
        V3 pivot = s.Center + stationConnector.LocalPivot;
        d.Position = pivot - d.Orientation * droneConnector.LocalPivot;
        droneConnector.LockedTo = stationConnector;
        stationConnector.LockedTo = droneConnector;
    }
}
