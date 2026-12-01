using System.Globalization;
using SE2Vesper.Math;
using SE2Vesper.Ships;

namespace SE2Vesper.Missions;

/// <summary>Why Vesper knows about something (or that it does not).</summary>
public enum KnownBy
{
    Unknown,
    /// <summary>Planets and moons: always known.</summary>
    Planet,
    /// <summary>Static grids (stations): always known.</summary>
    Station,
    /// <summary>Inside a holo table's scan range right now.</summary>
    Scan,
    /// <summary>An asteroid a table scanned earlier (voxel bodies do not move, so it stays known).</summary>
    Charted,
    /// <summary>A grid whose working antenna reaches the player or a holo table.</summary>
    Antenna,
    /// <summary>The player's grid, a holo table's grid, or a drone Vesper is flying.</summary>
    Own,
}

/// <summary>A working antenna block: its grid is known wherever its broadcast reaches a receiver.</summary>
public sealed record Broadcaster(string GridId, V3 Position, double Range);

/// <summary>A holo table scanning the space around it (on grid <see cref="GridId"/>).</summary>
public sealed record Scanner(V3 Center, string Name, string? GridId = null);

/// <summary>A table's scan sphere, as the hologram draws it.</summary>
public sealed record ScanZone(V3 Center, string Name, double Radius = Knowledge.DefaultScanRange)
{
    public double Distance(V3 p) => V3.Distance(Center, p);

    public bool Contains(V3 p, double r = 0) => Distance(p) - r <= Radius;
}

/// <summary>
/// What Vesper knows of the world. Holo tables are its sensors: everything within <see cref="ScanRange"/> of a table
/// is known, and asteroids scanned once stay charted for the session. Beyond that only planets, stations, grids
/// broadcasting by antenna to the player or a table, and Vesper's own grids are known. Plans can go anywhere, but they
/// only avoid what is known: flying through uncharted space is a warning ("nothing known out there, it may hit
/// something"), never a block.
/// </summary>
public sealed class Knowledge
{
    public const double DefaultScanRange = 20_000;
    /// <summary>Places scanned from (a table's ship moves): bounded, oldest dropped first.</summary>
    public const int MaxChartPoints = 4000;
    /// <summary>A new chart point is kept once the table is this fraction of the range from every earlier one.</summary>
    private const double ChartSpacing = 0.1;

    private readonly Dictionary<string, Obstacle> _charted = [];
    private readonly List<V3> _chartedAt = [];
    private Dictionary<string, List<Broadcaster>> _antennas = [];
    private HashSet<string> _own = [];

    public double ScanRange { get; set; } = DefaultScanRange;

    public IReadOnlyList<Scanner> Scanners { get; private set; } = [];

    /// <summary>Where broadcasts are heard: the player and the holo tables.</summary>
    public IReadOnlyList<V3> Receivers { get; private set; } = [];

    public int ChartedAsteroids => _charted.Count;

    public IReadOnlyList<V3> ChartedAt => _chartedAt;

    /// <summary>Game time of the last <see cref="Update"/> (NaN before the first).</summary>
    public double UpdatedAt { get; private set; } = double.NaN;

    /// <summary>Takes what the sensors see now and charts the asteroids in scan range.</summary>
    public void Update(IWorld world, IReadOnlyList<Scanner> scanners, IEnumerable<V3> receivers, IEnumerable<Broadcaster> antennas, IEnumerable<string> own)
    {
        Scanners = scanners;
        Receivers = [.. scanners.Select(t => t.Center), .. receivers];
        _antennas = antennas.GroupBy(a => a.GridId).ToDictionary(g => g.Key, g => g.ToList());
        _own = own.ToHashSet();
        foreach (var t in scanners)
        {
            if (!_chartedAt.Any(c => V3.Distance(c, t.Center) < ScanRange * ChartSpacing))
            {
                _chartedAt.Add(t.Center);
                if (_chartedAt.Count > MaxChartPoints)
                    _chartedAt.RemoveAt(0);
            }
            foreach (var o in world.Obstacles(t.Center, ScanRange, null))
            {
                if (o.Kind == ObstacleKind.Asteroid && V3.Distance(t.Center, o.Center) - o.Radius <= ScanRange)
                    _charted[o.Id] = o;
            }
        }
        UpdatedAt = world.Time;
    }

    /// <summary>Forget everything (another world was loaded).</summary>
    public void Reset()
    {
        _charted.Clear();
        _chartedAt.Clear();
        _antennas = [];
        _own = [];
        Scanners = [];
        Receivers = [];
        UpdatedAt = double.NaN;
    }

    /// <summary>Inside a table's scan right now (a body of radius <paramref name="r"/>: any part of it).</summary>
    public bool InScan(V3 p, double r = 0) => Scanners.Any(t => V3.Distance(t.Center, p) - r <= ScanRange);

    /// <summary>Space a table has scanned (now or earlier this session): what is in it is known.</summary>
    public bool IsCharted(V3 p) => InScan(p) || _chartedAt.Any(c => V3.Distance(c, p) <= ScanRange);

    public KnownBy Knows(Obstacle o) => o.Kind switch
    {
        ObstacleKind.Planet => KnownBy.Planet,
        ObstacleKind.Grid => KnowsGrid(o.Id, o.Center, o.Radius, o.IsStatic),
        _ => InScan(o.Center, o.Radius) ? KnownBy.Scan : _charted.ContainsKey(o.Id) ? KnownBy.Charted : KnownBy.Unknown,
    };

    public KnownBy KnowsGrid(string id, V3 center, double radius, bool isStatic)
    {
        if (_own.Contains(id))
            return KnownBy.Own;
        if (isStatic)
            return KnownBy.Station;
        if (InScan(center, radius))
            return KnownBy.Scan;
        if (_antennas.TryGetValue(id, out var list) && list.Any(a => Receivers.Any(r => V3.Distance(a.Position, r) <= a.Range)))
            return KnownBy.Antenna;
        return KnownBy.Unknown;
    }

    /// <summary>Charted asteroids the world did not list (its voxel bodies can stream out): still known.</summary>
    internal IEnumerable<Obstacle> ChartedNear(V3 near, double radius) =>
        _charted.Values.Where(o => V3.Distance(near, o.Center) - o.Radius <= radius);

    /// <summary>Meters of a polyline outside charted space (sampled every 250 m or so).</summary>
    public double UnchartedLength(IReadOnlyList<V3> points)
    {
        double total = 0;
        for (int i = 1; i < points.Count; i++)
        {
            V3 a = points[i - 1], b = points[i];
            double len = V3.Distance(a, b);
            if (len < 1e-6)
                continue;
            int n = System.Math.Clamp((int)System.Math.Ceiling(len / 250), 1, 400);
            for (int k = 0; k < n; k++)
            {
                V3 mid = V3.Lerp(a, b, (k + 0.5) / n);
                if (!IsCharted(mid))
                    total += len / n;
            }
        }
        return total;
    }

    /// <summary>The table scanning nearest a point (null: none is).</summary>
    public Scanner? NearestScanner(V3 p) => Scanners.OrderBy(t => V3.Distance(t.Center, p)).FirstOrDefault();

    public static string Km(double m) => m >= 1000
        ? (m / 1000).ToString(m >= 10_000 ? "0.#" : "0.##", CultureInfo.InvariantCulture) + " km"
        : m.ToString("0", CultureInfo.InvariantCulture) + " m";

    public static string Label(KnownBy k) => k switch
    {
        KnownBy.Planet => "planet",
        KnownBy.Station => "station",
        KnownBy.Scan => "scan",
        KnownBy.Charted => "charted",
        KnownBy.Antenna => "antenna",
        KnownBy.Own => "own",
        _ => "unknown",
    };
}

/// <summary>
/// The world as Vesper knows it: obstacles filtered by <see cref="Knowledge"/> (plus charted asteroids the game no
/// longer lists). Raycasts, connectors and markers pass through: a ship's look-ahead raycasts are its own sensors.
/// </summary>
public sealed class KnownWorld(IWorld inner, Knowledge knowledge) : IWorld
{
    public IWorld Inner => inner;
    public Knowledge Knowledge => knowledge;

    public double Time => inner.Time;
    public double MaxSpeed => inner.MaxSpeed;
    public bool CanRaycast => inner.CanRaycast;

    public IReadOnlyList<Obstacle> Obstacles(V3 near, double radius, string? excludeGridId)
    {
        var list = inner.Obstacles(near, radius, excludeGridId).Where(o => knowledge.Knows(o) != KnownBy.Unknown).ToList();
        var ids = list.Select(o => o.Id).ToHashSet();
        list.AddRange(knowledge.ChartedNear(near, radius).Where(o => !ids.Contains(o.Id)));
        return list;
    }

    public RayHit? CastRay(V3 from, V3 to, string? ignoreGridId) => inner.CastRay(from, to, ignoreGridId);
    public ConnectorInfo? FindConnector(string reference) => inner.FindConnector(reference);
    public bool AddMarker(string name, string description, V3 position) => inner.AddMarker(name, description, position);
}
