using SE2Vesper;
using System.Reflection;
using SE2Vesper.Holo;
using SE2Vesper.Link;
using SE2Vesper.Math;
using SE2Vesper.Missions;
using Keen.Game2.Simulation.GameSystems.Antennas;
using SE2Vesper.Ships;
using HarmonyLib;
using Keen.Game2.Simulation.GameSystems.Control;
using Keen.Game2.Simulation.GameSystems.Identities;
using Keen.Game2.Simulation.GameSystems.Player;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.Game2.Simulation.WorldObjects.Shared;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Builders;
using Keen.VRage.DCS.Components;

namespace SE2Vesper.Game;

/// <summary>
/// The live game behind <see cref="IGameApi"/>. Reached through the server's world tick component (internal in
/// SpaceEngineers2.dll), so its members are read by reflection: <c>Session</c> (public), <c>Pause</c> (public),
/// <c>_elapsedTime</c> (game time, stops while paused) and <c>_world</c> (WorldSessionComponent: the world name).
/// Every member runs on the server's simulation thread (the scene's DCS thread during the tick).
/// </summary>
internal sealed class GameApi : IGameApi
{
    private readonly LinkLog _log;
    private readonly Dictionary<string, string> _diag;
    private readonly Dictionary<Entity, GameDrone> _drones = [];
    private readonly Dictionary<string, GameDrone> _dronesById = [];
    private readonly Dictionary<string, Entity> _emitters = [];
    private PropertyInfo? _sessionProp;
    private PropertyInfo? _pauseProp;
    private FieldInfo? _elapsedField;
    private FieldInfo? _worldField;
    private object? _tick;
    private Session? _session;
    private bool _paused;
    private double _time;
    private long _tickCount;

    public GameApi(LinkLog log, Dictionary<string, string> diag)
    {
        _log = log;
        _diag = diag;
        World = new GameWorld(this, log);
    }

    internal Session? Session => _session;
    internal long TickCount => _tickCount;
    internal LinkLog Log => _log;
    internal Dictionary<string, string> Diag => _diag;

    public GameWorld World { get; }
    IWorld IGameApi.World => World;
    public IReadOnlyDictionary<string, string> Diagnostics => _diag;
    public bool WorldLoaded => _session is not null;
    public bool Paused => _paused;
    public double Time => _time;

    public void BindTickComponent(Type tickType)
    {
        _sessionProp = AccessTools.Property(tickType, "Session") ?? throw new MissingMemberException(tickType.FullName, "Session");
        _pauseProp = AccessTools.Property(tickType, "Pause");
        _elapsedField = AccessTools.Field(tickType, "_elapsedTime");
        _worldField = AccessTools.Field(tickType, "_world");
        _diag["tick"] = "ok";
        _diag["pause"] = _pauseProp is null ? "missing (missions run while paused)" : "ok";
        _diag["game_time"] = _elapsedField is null ? "missing (counting ticks)" : "ok";
    }

    /// <summary>Start of a tick. Returns true when the session differs from the last tick's (a world change).</summary>
    public bool BeginTick(object tickComponent)
    {
        _tick = tickComponent;
        Session? s = null;
        try
        {
            s = _sessionProp!.GetValue(tickComponent) as Session;
        }
        catch (TargetInvocationException)
        {
            // no world session (the weak dependency is null between worlds)
        }
        bool changed = _session is not null && !ReferenceEquals(s, _session);
        if (changed || s is null)
            ResetSession();
        _session = s;
        _tickCount++;
        try
        {
            _paused = _pauseProp?.GetValue(tickComponent) is true;
        }
        catch
        {
            _paused = false;
        }
        if (_elapsedField?.GetValue(tickComponent) is TimeSpan elapsed)
            _time = elapsed.TotalSeconds;
        else if (!_paused)
            _time += 1.0 / 60;
        return changed;
    }

    public void EndTick()
    {
        _tick = null;
    }

    private void ResetSession()
    {
        _holoBlockChecked = false;
        _sweep.Clear();
        _sweepAt = 0;
        _drones.Clear();
        _dronesById.Clear();
        _emitters.Clear();
        World.Reset();
    }

    /// <summary>Stop commanding every grid (the hook is shutting itself off).</summary>
    public void ReleaseAll()
    {
        foreach (var d in _drones.Values)
        {
            if (d.Exists)
                d.Release();
        }
    }

    private readonly List<Entity> _sweep = [];
    private int _sweepAt;

    private bool _holoBlockChecked;

    /// <summary>Whether the world has the Vesper Holo Table block (the VesperHolo content project loaded).</summary>
    private void CheckHoloBlock()
    {
        _holoBlockChecked = true;
        try
        {
            bool found = Keen.VRage.Library.Utils.Singleton<Keen.VRage.Library.Definitions.DefinitionManager>.Instance.TryGetDefinition(GameDrone.HoloBlockDefinition, out Keen.VRage.Library.Definitions.Definition? _);
            Diag["holo_block"] = found ? "ok (Vesper Holo Table in the build menu)" : "missing (the VesperHolo project did not load: see the plugin log)";
        }
        catch (Exception e)
        {
            Diag["holo_block"] = $"unknown: {e.GetType().Name}: {e.Message}";
        }
    }

    public void Tick()
    {
        if (!_holoBlockChecked && _session is not null)
            CheckHoloBlock();
        // Forget drones whose grids are gone: a few per tick, never the whole list in one tick.
        if (_sweepAt >= _sweep.Count)
        {
            if (_tickCount % 120 != 0)
                return;
            _sweep.Clear();
            _sweep.AddRange(_drones.Keys);
            _sweepAt = 0;
        }
        for (int n = 0; n < 4 && _sweepAt < _sweep.Count; n++)
        {
            var e = _sweep[_sweepAt++];
            if (_drones.TryGetValue(e, out var d) && !d.Exists)
            {
                _dronesById.Remove(d.Id);
                _drones.Remove(e);
            }
        }
    }

    public WorldInfo Info()
    {
        var s = _session;
        if (s is null)
            return new WorldInfo { Loaded = false };
        string? name = null;
        try
        {
            if (_worldField?.GetValue(_tick) is { } world)
                name = AccessTools.Property(world.GetType(), "DisplayName")?.GetValue(world) as string;
        }
        catch
        {
            // name is optional
        }
        var (pos, grid) = Player();
        return new WorldInfo
        {
            Loaded = true, Name = name, Time = _time, PlayerPosition = pos,
            PlayerGridId = grid is null ? null : GameIds.Of(grid), PlayerGridName = grid is null ? null : GameDrone.GridName(grid),
            MaxSpeed = GameWorld.ReadMaxSpeed(),
        };
    }

    /// <summary>The local player's position and the grid they sit in.</summary>
    internal (V3? Position, Entity? Grid) Player()
    {
        var s = _session;
        if (s is null)
            return (null, null);
        try
        {
            var ids = s.Get<IdentitiesSessionComponent>();
            var me = ids.LocalIdentity;
            if (!me.IsValid() && ids.TryGetDefaultPlayerIdentity() is { } def)
                me = def;
            var body = s.Get<IPerPlayerData>().GetPerPlayerData<ControlPerPlayerData>(me).LastControlledEntity;
            if (body is null)
                return (null, null);
            V3 pos = body.Data.GetWorldTransform().Position.ToV3();
            var seat = body.TryGet<SeatableComponent>()?.CurrentSeat;
            Entity? grid = seat?.Parent;
            grid ??= body.TryGet<CubeBlockComponent>()?.Grid?.Entity;
            if (grid is not null && grid.TryGet<CubeGridComponent>() is null)
                grid = null;
            return (pos, grid);
        }
        catch (Exception e)
        {
            Note("player", $"unavailable: {e.GetType().Name}: {e.Message}");
            return (null, null);
        }
    }

    internal void Note(string key, string value)
    {
        if (!_diag.TryGetValue(key, out var old) || old != value)
        {
            _diag[key] = value;
            _log.Warn($"binding {key}: {value}");
        }
    }

    internal IEnumerable<Entity> GridEntities() =>
        _session is null ? [] : _session.GetEntitiesOfType<CubeGridComponent>();

    public IReadOnlyList<GridSummary> Grids(V3 near, double radius)
    {
        var (_, playerGrid) = Player();
        var list = new List<GridSummary>();
        foreach (var e in GridEntities())
        {
            var d = DroneFor(e);
            ShipState s;
            try
            {
                s = d.Read();
            }
            catch (Exception ex)
            {
                Note("grids", $"read failed: {ex.GetType().Name}: {ex.Message}");
                continue;
            }
            double dist = V3.Distance(near, s.Position);
            if (dist - s.Radius > radius)
                continue;
            list.Add(new GridSummary
            {
                Id = s.Id, Name = s.Name, Position = s.Position, Orientation = s.Orientation, Distance = dist, Blocks = s.BlockCount, IsStatic = s.IsStatic,
                Piloted = s.Piloted, Mass = s.Mass, Speed = s.LinearVelocity.Length, Radius = s.Radius,
                Controlled = ReferenceEquals(e, playerGrid),
            });
        }
        return list;
    }

    internal GameDrone DroneFor(Entity grid)
    {
        if (!_drones.TryGetValue(grid, out var d))
        {
            _drones[grid] = d = new GameDrone(grid, this);
            _dronesById[d.Id] = d;
        }
        return d;
    }

    // ------------------------------------------------------------------ hologram

    public IReadOnlyList<HoloTableInfo> HoloTables(IReadOnlyCollection<string> attached)
    {
        var list = new List<HoloTableInfo>();
        _emitters.Clear();
        foreach (var g in GridEntities())
        {
            try
            {
                foreach (var (info, emitter) in DroneFor(g).HoloTables(attached))
                {
                    list.Add(info);
                    _emitters[info.Id] = emitter;
                }
            }
            catch (Exception e)
            {
                Note("holo_tables", $"grid skipped: {e.GetType().Name}: {e.Message}");
            }
        }
        _diag["holo_tables"] = list.Count == 0 ? "none (name a block \"Holo Table\")" : $"ok ({list.Count})";
        return list;
    }

    private List<Broadcaster>? _antennas;
    private long _antennasTick = long.MinValue;

    /// <summary>
    /// Working antenna blocks on grids (characters carry a 100 m one without a HUD marker: skipped). An antenna that
    /// is off or broken carries the game's DisabledTag (AntennaConnectionsSessionComponent skips those too). Cached 2 s.
    /// </summary>
    public IReadOnlyList<Broadcaster> Antennas()
    {
        if (_antennas is not null && _tickCount - _antennasTick < 120)
            return _antennas;
        var list = new List<Broadcaster>();
        if (_session is not null)
        {
            try
            {
                foreach (var e in _session.GetEntitiesOfType<AntennaComponent>())
                {
                    if (e.TryGet<CubeBlockComponent>()?.Grid?.Entity is not { } grid || e.Data.Has<DisabledTag>())
                        continue;
                    if (e.TryGet<FunctionalBlockComponent>() is { Working: false })
                        continue;
                    var antenna = e.Get<AntennaComponent>();
                    list.Add(new Broadcaster(GameIds.Of(grid), e.Data.GetWorldTransform().Position.ToV3(), antenna.Definition.MaxBroadcastRange));
                }
                Diag["antennas"] = $"ok ({list.Count})";
            }
            catch (Exception ex)
            {
                Note("antennas", $"unavailable: {ex.GetType().Name}: {ex.Message}");
            }
        }
        _antennas = list;
        _antennasTick = _tickCount;
        return list;
    }

    public IReadOnlyList<BlockRef> BlocksNear(V3 near, double radius)
    {
        var list = new List<BlockRef>();
        foreach (var g in GridEntities())
        {
            try
            {
                var box = BoundingBoxData.GetWorldAABB(g);
                V3 c = V3.Max(box.Min.ToV3(), V3.Min(box.Max.ToV3(), near));
                if (V3.Distance(c, near) > radius)
                    continue;
                list.AddRange(DroneFor(g).BlocksNear(near, radius));
            }
            catch (Exception e)
            {
                Note("blocks_near", $"grid skipped: {e.GetType().Name}: {e.Message}");
            }
        }
        return list.OrderBy(b => b.Distance).ToList();
    }

    public GridShape? Shape(string gridId)
    {
        if (!_dronesById.TryGetValue(gridId, out var d))
        {
            var g = GridEntities().FirstOrDefault(x => GameIds.Of(x) == gridId);
            if (g is null)
                return null;
            d = DroneFor(g);
        }
        return d.Exists ? d.Shape() : null;
    }

    public void ShowHoloStatus(string tableId, string markdown)
    {
        if (_emitters.TryGetValue(tableId, out var e) && Alive.InScene(_session, e))
            GameDrone.ShowStatus(e, markdown);
    }

    public IDrone? Drone(string reference, out string? error)
    {
        error = null;
        var grids = GridEntities().ToList();
        var byId = grids.FirstOrDefault(g => GameIds.Of(g) == reference);
        if (byId is not null)
            return DroneFor(byId);
        var named = grids.Where(g => Names.Same(GameDrone.GridName(g), reference)).ToList();
        if (named.Count == 0)
            named = grids.Where(g => Names.Contains(GameDrone.GridName(g), reference)).ToList();
        if (named.Count == 1)
            return DroneFor(named[0]);
        if (named.Count == 0)
        {
            error = $"no grid named \"{reference}\" (see grids.list)";
            return null;
        }
        // Several: prefer the only non-static one (a ship named like its station is common).
        var ships = named.Where(g => !DroneFor(g).Read().IsStatic).ToList();
        if (ships.Count == 1)
            return DroneFor(ships[0]);
        error = $"{named.Count} grids match \"{reference}\": {string.Join(", ", named.Select(g => $"{GameDrone.GridName(g)} ({GameIds.Of(g)})"))}; use the id";
        return null;
    }
}

/// <summary>Session-local ids: the game has no persistent entity id at run time, DEntity "index:version" is unique per run.</summary>
internal static class GameIds
{
    public static string Of(Entity e) => e.DEntity.ToString();
}
