using SE2Vesper;
using SE2Vesper.Math;
using SE2Vesper.Ships;
using Keen.Game2.Simulation.GameSystems.GPS;
using Keen.Game2.Simulation.GameSystems.Physicss;
using Keen.Game2.Simulation.GameSystems.Identities;
using Keen.Game2.Simulation.GameSystems.Player;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.GameSystems.Queries;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks;
using Keen.VRage.DCS.Accessors;
using Keen.VRage.DCS.Builders;
using Keen.VRage.DCS.Components;
using Keen.VRage.Library.Definitions;
using Keen.VRage.Library.Memory;
using Keen.VRage.Library.Utils;
using Keen.VRage.Physics;
using Keen.VRage.Physics.Queries;
using Keen.VRage.Voxels.Components;

namespace SE2Vesper.Game;

/// <summary>World queries over the live session: voxel bodies and grids as spheres, raycasts, connectors, GPS.</summary>
internal sealed class GameWorld : IWorld
{
    private readonly GameApi _api;
    private readonly LinkLog _log;
    private List<Obstacle>? _voxels;
    private long _voxelsTick = long.MinValue;
    private IPhysics? _physics;
    private int _markers;

    public GameWorld(GameApi api, LinkLog log)
    {
        _api = api;
        _log = log;
    }

    public double Time => _api.Time;

    private static double? _maxSpeed;

    /// <summary>From the game's PhysicsSessionConfiguration (read once; the vanilla value when it cannot be read).</summary>
    public double MaxSpeed => _maxSpeed ??= ReadMaxSpeed();

    internal static double ReadMaxSpeed()
    {
        try
        {
            double v = Singleton<DefinitionManager>.Instance.GetConfiguration<PhysicsSessionConfiguration>().MaximumSpeedLinear;
            return double.IsFinite(v) && v > 0 ? v : IWorld.GameMaxSpeed;
        }
        catch
        {
            return IWorld.GameMaxSpeed;
        }
    }

    public void Reset()
    {
        _voxels = null;
        _physics = null;
        _connectors.Clear();
    }

    // ------------------------------------------------------------------ obstacles

    /// <summary>Asteroids and planets. Voxel bodies do not move, so the list is rebuilt every 10 s.</summary>
    private List<Obstacle> Voxels()
    {
        if (_voxels is not null && _api.TickCount - _voxelsTick < 600)
            return _voxels;
        var list = new List<Obstacle>();
        var s = _api.Session;
        if (s is not null)
        {
            foreach (var e in s.GetEntitiesOfType<VoxelStorageComponentBase>())
            {
                try
                {
                    if (e.TryGet<PlanetEntityComponent>() is not null)
                        continue; // boulders on a planet: part of the planet
                    V3 center = e.Data.GetWorldTransform().Position.ToV3();
                    if (e.TryGet<VoxelPlanetComponent>() is { } planet)
                    {
                        list.Add(new Obstacle
                        {
                            Id = GameIds.Of(e), Kind = ObstacleKind.Planet, Center = center, Radius = planet.RadiusWithMaxHills,
                            Name = planet.Name,
                        });
                        continue;
                    }
                    var vox = e.Get<VoxelStorageComponentBase>();
                    var size = vox.Storage.Size;
                    // The entity origin is the storage center (StorageOffset = -Size / 2).
                    V3 half = new V3(size.X, size.Y, size.Z) * (0.5 * vox.VoxelSize);
                    list.Add(new Obstacle
                    {
                        Id = GameIds.Of(e), Kind = ObstacleKind.Asteroid, Center = center, Radius = half.Length, HalfExtents = half,
                        Name = string.IsNullOrEmpty(e.DebugName) ? GameIds.Of(e) : e.DebugName,
                    });
                }
                catch (Exception ex)
                {
                    _api.Note("voxels", $"skipped a voxel body: {ex.GetType().Name}: {ex.Message}");
                }
            }
            _api.Diag["voxels"] = $"ok ({list.Count})";
        }
        _voxels = list;
        _voxelsTick = _api.TickCount;
        return list;
    }

    public IReadOnlyList<Obstacle> Obstacles(V3 near, double radius, string? excludeGridId)
    {
        var list = Voxels().Where(o => V3.Distance(near, o.Center) - o.Radius <= radius).ToList();
        var own = ShipGrids(excludeGridId).Select(GameIds.Of).ToHashSet();
        foreach (var g in _api.GridEntities())
        {
            string id = GameIds.Of(g);
            if (own.Contains(id))
                continue;
            try
            {
                var box = BoundingBoxData.GetWorldAABB(g);
                V3 min = box.Min.ToV3(), max = box.Max.ToV3();
                V3 c = (min + max) / 2;
                double r = V3.Distance(min, max) / 2;
                if (!c.IsFinite || V3.Distance(near, c) - r > radius)
                    continue;
                list.Add(new Obstacle { Id = id, Kind = ObstacleKind.Grid, Center = c, Radius = System.Math.Max(r, 2), Name = GameDrone.GridName(g), IsStatic = GameDrone.IsStaticGrid(g) });
            }
            catch (Exception ex)
            {
                _api.Note("grids", $"no bounds: {ex.GetType().Name}: {ex.Message}");
            }
        }
        return list;
    }

    /// <summary>The grid and everything mechanically attached to it (rotor heads, pistons...): never an obstacle to itself.</summary>
    private IEnumerable<Entity> ShipGrids(string? gridId)
    {
        if (gridId is null)
            yield break;
        var g = _api.GridEntities().FirstOrDefault(x => GameIds.Of(x) == gridId);
        if (g is null)
            yield break;
        yield return g;
        IEnumerable<Entity> attached;
        try
        {
            attached = g.Get<CubeGridComponent>().GetAllGridsInShip().ToList();
        }
        catch
        {
            yield break;
        }
        foreach (var a in attached)
        {
            if (!ReferenceEquals(a, g))
                yield return a;
        }
    }

    // ------------------------------------------------------------------ raycasts

    public bool CanRaycast
    {
        get
        {
            if (_physics is not null)
                return true;
            try
            {
                _physics = _api.Session?.SessionComponents.Single<IPhysics>();
                _api.Diag["raycast"] = _physics is null ? "missing" : "ok";
            }
            catch (Exception e)
            {
                _api.Note("raycast", $"unavailable: {e.GetType().Name}: {e.Message}");
            }
            return _physics is not null;
        }
    }

    public RayHit? CastRay(V3 from, V3 to, string? ignoreGridId)
    {
        if (!CanRaycast || _api.Session is null)
            return null;
        try
        {
            using Buffer<DEntity> ignored = default;
            foreach (var g in ShipGrids(ignoreGridId))
                ignored.Add(g.DEntity);
            using Buffer<SweepQueryHit> hits = default;
            var args = new RayCastArgs { Position = from.ToD(), Direction = (to - from).ToF(), IgnoredEntities = ignored };
            _physics!.CastRay(hits, in args, CollisionPreset.Closest);
            if (hits.Count == 0)
                return null;
            var h = hits[0];
            V3 p = h.Position.ToV3();
            var entity = Entity.TryGetFromDataEntity((Scene: _api.Session.Scene, Entity: h.Body));
            return new RayHit(p, V3.Distance(from, p), entity is null ? null : GameIds.Of(entity));
        }
        catch (Exception e)
        {
            _api.Note("raycast", $"failed: {e.GetType().Name}: {e.Message}");
            return null;
        }
    }

    // ------------------------------------------------------------------ connectors

    /// <summary>Connector id -> (block, grid), so the dock lookup every tick of a docking is cheap.</summary>
    private readonly Dictionary<string, (Entity Block, ConnectorComponent Connector, Entity Grid)> _connectors = [];

    public ConnectorInfo? FindConnector(string reference)
    {
        if (_connectors.TryGetValue(reference, out var hit))
        {
            if (Alive.InScene(_api.Session, hit.Block))
                return GameDrone.ConnectorInfoOf(hit.Block, hit.Connector, hit.Grid, detectReady: false);
            _connectors.Remove(reference);
        }
        string? gridPart = null, namePart = reference;
        int slash = reference.LastIndexOf('/');
        if (slash > 0)
        {
            gridPart = reference[..slash];
            namePart = reference[(slash + 1)..];
        }
        (Entity Block, ConnectorComponent Connector, Entity Grid)? byName = null;
        foreach (var g in _api.GridEntities())
        {
            var drone = _api.DroneFor(g);
            if (!drone.Exists)
                continue;
            string gridName = GameDrone.GridName(g), gridId = GameIds.Of(g);
            foreach (var (block, conn) in drone.ConnectorBlocks())
            {
                string id = GameIds.Of(block);
                _connectors[id] = (block, conn, g);
                if (id == reference)
                    return GameDrone.ConnectorInfoOf(block, conn, g, detectReady: false);
                bool gridOk = gridPart is null || Names.Same(gridName, gridPart) || gridId == gridPart;
                if (gridOk && byName is null && Names.Same(GameDrone.BlockName(block), namePart))
                    byName = (block, conn, g);
            }
        }
        return byName is { } b ? GameDrone.ConnectorInfoOf(b.Block, b.Connector, b.Grid, detectReady: false) : null;
    }

    // ------------------------------------------------------------------ GPS

    public bool AddMarker(string name, string description, V3 position)
    {
        var s = _api.Session;
        if (s is null)
            return false;
        try
        {
            var cfg = Singleton<DefinitionManager>.Instance.GetConfiguration<GPSMarkersConfiguration>();
            var ids = s.Get<IdentitiesSessionComponent>();
            var me = ids.LocalIdentity;
            if (!me.IsValid() && ids.TryGetDefaultPlayerIdentity() is { } def)
                me = def;
            var gps = s.Get<IPerPlayerData>().GetPerPlayerData<GPSMarkersServerData>(me);
            name = name.Length > cfg.NameMaxLength ? name[..cfg.NameMaxLength] : name;
            description = description.Length > cfg.DescriptionMaxLength ? description[..cfg.DescriptionMaxLength] : description;
            gps.GPSMarkers.Add(new GPSMarker(cfg.PlayerMadeMarkerType, name, description, position.ToD(), cfg.PlayerCreatedMarkerIcon,
                cfg.DefaultColor, alwaysShow: true, hidden: false, identifier: $"vesper-{Environment.ProcessId}-{++_markers}"));
            _api.Diag["gps"] = "ok";
            return true;
        }
        catch (Exception e)
        {
            _api.Note("gps", $"unavailable: {e.GetType().Name}: {e.Message}");
            return false;
        }
    }
}
