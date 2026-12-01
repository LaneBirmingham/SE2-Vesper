using SE2Vesper.Holo;
using SE2Vesper.Math;
using SE2Vesper.Missions;
using SE2Vesper.Ships;

namespace SE2Vesper.Link;

public sealed record GridSummary
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required V3 Position { get; init; }
    public Q Orientation { get; init; } = Q.Identity;
    public double Distance { get; init; }
    public int Blocks { get; init; }
    public bool IsStatic { get; init; }
    public bool Piloted { get; init; }
    public double Mass { get; init; }
    public double Speed { get; init; }
    public double Radius { get; init; }
    /// <summary>The player sits in this grid.</summary>
    public bool Controlled { get; init; }
    /// <summary>How Vesper knows of it (grids.list): "scan", "station", "antenna", "own" or "unknown".</summary>
    public string? KnownBy { get; init; }
}

/// <summary>A block found near a point.</summary>
public sealed record BlockRef
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    /// <summary>The block's type, e.g. "Table250".</summary>
    public required string Type { get; init; }
    public required string GridId { get; init; }
    public required string GridName { get; init; }
    public required V3 Position { get; init; }
    public double Distance { get; init; }
    public bool IsTable { get; init; }
}

public sealed record WorldInfo
{
    public bool Loaded { get; init; }
    public string? Name { get; init; }
    public double Time { get; init; }
    public V3? PlayerPosition { get; init; }
    public string? PlayerGridId { get; init; }
    public string? PlayerGridName { get; init; }
    /// <summary>The game's top speed for ships (m/s).</summary>
    public double MaxSpeed { get; init; } = IWorld.GameMaxSpeed;
}

/// <summary>
/// What the link needs from the running game. Implemented by SE2Vesper.Game over the game's entities and by fakes
/// in tests. Every member is called on the game's simulation thread.
/// </summary>
public interface IGameApi
{
    bool WorldLoaded { get; }
    /// <summary>The world is loaded but the game is paused: requests are answered, missions wait.</summary>
    bool Paused { get; }
    WorldInfo Info();
    IWorld World { get; }
    IReadOnlyList<GridSummary> Grids(V3 near, double radius);
    /// <summary>A grid to fly, by id or by (unique) name. Null with a reason when it does not resolve.</summary>
    IDrone? Drone(string reference, out string? error);
    /// <summary>Per tick upkeep, before the link runs requests and missions.</summary>
    void Tick();
    /// <summary>Which game bindings work (for link.status), e.g. "raycast": "ok".</summary>
    IReadOnlyDictionary<string, string> Diagnostics { get; }

    /// <summary>
    /// Blocks named "...holo..." that project a hologram (see <see cref="HoloTableInfo"/>), plus the blocks
    /// <paramref name="attached"/> by id (holo.attach: a Table or any block made a holo table for this session).
    /// </summary>
    IReadOnlyList<HoloTableInfo> HoloTables(IReadOnlyCollection<string> attached) => [];

    /// <summary>Working antenna blocks on grids: a grid is known wherever its broadcast reaches the player or a table.</summary>
    IReadOnlyList<Broadcaster> Antennas() => [];

    /// <summary>Blocks within <paramref name="radius"/> of a point, nearest first (holo.attach picks one).</summary>
    IReadOnlyList<BlockRef> BlocksNear(V3 near, double radius) => [];

    /// <summary>A grid's blocks as local boxes, for its hologram model. Null when unknown.</summary>
    GridShape? Shape(string gridId) => null;

    /// <summary>Show the hologram's status board (markdown) on the emitter block's screen.</summary>
    void ShowHoloStatus(string tableId, string markdown) { }
}
