using System.Reflection;
using SE2Vesper.Holo;
using SE2Vesper.Link;
using SE2Vesper.Math;
using SE2Vesper.Ships;
using HarmonyLib;
using Keen.Game2.Simulation.StreamedUI;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.Detectors;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.Lcd;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.Pilotable;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.ResourceDistribution.Resources;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.Game2.Simulation.WorldObjects.CubeGrids.Physicss;
using Keen.Game2.Simulation.WorldObjects.Items;
using Keen.Game2.Simulation.WorldObjects.Movement;
using Keen.Game2.Simulation.WorldObjects.Shared.Movement;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.GameSystems.Gravity;
using Keen.VRage.DCS.Builders;
using Keen.VRage.DCS.Components;
using Keen.VRage.Library.Definitions;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Utils;
using Keen.VRage.Physics.Data;
using Keen.VRage.Voxels.Components;

namespace SE2Vesper.Game;

/// <summary>
/// A grid as the autopilot sees it. Flies it like a pilot: ControlData.Movement + AngularControlData on the grid
/// entity, dampeners on, TargetControlData removed (it would override the gyros). Server thread only.
/// </summary>
internal sealed class GameDrone : IDrone
{
    private readonly Entity _grid;
    private readonly GameApi _api;
    private Blocks? _blocks;
    private long _blocksTick = long.MinValue;
    private readonly Dictionary<Entity, OreDetectorComponent> _subscribed = [];
    private readonly Dictionary<string, OreDeposit> _seen = [];
    private readonly Dictionary<Entity, (OreDetectorComponent.OreDetectionAddedSignal.ExternalApi Added, OreDetectorComponent.OreDetectionRemovedSignal.ExternalApi Removed)> _handlers = [];

    public GameDrone(Entity grid, GameApi api)
    {
        _grid = grid;
        _api = api;
        Id = GameIds.Of(grid);
    }

    public string Id { get; }

    private readonly int _stagger = Random.Shared.Next(0, 300);

    public bool Exists => Alive.InScene(_api.Session, _grid);

    public static string GridName(Entity grid)
    {
        try
        {
            return grid.TryGet<CubeGridComponent>()?.DisplayName.ToString() ?? grid.DebugName;
        }
        catch
        {
            return grid.DebugName;
        }
    }

    // ------------------------------------------------------------------ blocks (cached, refreshed every 2 s)

    private sealed class Blocks
    {
        public int Count;
        public readonly List<SeatComponent> Seats = [];
        public readonly List<(Entity Entity, ConnectorComponent Connector)> Connectors = [];
        public readonly List<(Entity Entity, OreDetectorBlockServerComponent Block)> Detectors = [];
        public readonly List<ResourceContainerComponent> Resources = [];
        public readonly List<InventoryComponent> Inventories = [];
        /// <summary>Every block's bounds in grid local meters (the hologram model).</summary>
        public readonly List<LocalBox> Boxes = [];
        /// <summary>Blocks named "...holo...": hologram emitters.</summary>
        public readonly List<Entity> Emitters = [];
        public readonly List<(Entity Entity, LocalBox Box)> Tables = [];
        public readonly List<(Entity Entity, CubeBlockComponent Block)> All = [];
        public long Version;
    }

    private Blocks GetBlocks()
    {
        var grid = _grid.Get<CubeGridComponent>();
        int count = grid.CubeBlockStorage.CubeBlockCount;
        // Rebuilt when the block count changes, else every ~10 s (staggered per grid, so big worlds never rebuild every
        // grid in the same tick: that is a visible hitch with thousands of blocks).
        if (_blocks is not null && _blocks.Count == count && _api.TickCount - _blocksTick < 600 + _stagger)
            return _blocks;
        var b = new Blocks { Count = count };
        var all = new List<CubeBlockComponent>();
        foreach (var block in grid.CubeBlockStorage.GetAllCubeBlocks())
        {
            if (block is not null)
                all.Add(block);
        }
        long version = count;
        foreach (var block in all)
        {
            var e = block.Entity;
            b.All.Add((e, block));
            try
            {
                var lb = CubeGridCoords.GridToLocal(block.AABB);
                var box = new LocalBox(lb.Min.ToV3(), lb.Max.ToV3());
                b.Boxes.Add(box);
                version = version * 31 + block.AABB.Min.X * 7 + block.AABB.Max.Y * 13 + block.AABB.Max.Z;
                bool holoBlock = IsHoloBlock(block); // the Vesper Holo Table: table and emitter in one
                if (holoBlock || IsTable(block))
                    b.Tables.Add((e, box));
                if (holoBlock || (e.TryGet<FunctionalBlockComponent>() is { } fb && IsHoloName(fb.DisplayName.ToString())))
                    b.Emitters.Add(e);
            }
            catch (Exception ex)
            {
                _api.Note("holo_blocks", $"block shape unreadable: {ex.GetType().Name}: {ex.Message}");
            }
            if (e.TryGet<SeatComponent>() is { } seat)
                b.Seats.Add(seat);
            if (e.TryGet<ConnectorComponent>() is { } conn)
                b.Connectors.Add((e, conn));
            if (e.TryGet<OreDetectorBlockServerComponent>() is { } det)
                b.Detectors.Add((e, det));
            if (e.TryGet<ResourceContainerComponent>() is { } res)
                b.Resources.Add(res);
            foreach (var inv in e.All<InventoryComponent>())
                b.Inventories.Add(inv);
        }
        b.Version = version;
        _blocks = b;
        _blocksTick = _api.TickCount;
        return b;
    }

    // ------------------------------------------------------------------ hologram

    /// <summary>A hologram emitter: any nameable block whose name has "holo" in it ("Holo Table", "Vesper Holotable").</summary>
    internal static bool IsHoloName(string? name) => name is not null && name.Contains("holo", StringComparison.OrdinalIgnoreCase);

    /// <summary>The Vesper Holo Table block (SE2Vesper/content/VesperHolo): its cube block definition.</summary>
    internal static readonly Guid HoloBlockDefinition = new("c20781dd-db8f-4a62-b51c-26f8b4dfe85e");

    /// <summary>A static grid (a station): its physics motion is static (or, without physics, it has no DynamicTag).</summary>
    internal static bool IsStaticGrid(Entity grid) =>
        grid.TryGet<GridPhysicsComponent>() is { } phys ? phys.GridMotionType == BodyArgs.Motion.Static : !grid.Data.Has<DynamicTag>();

    internal static bool IsHoloBlock(CubeBlockComponent block)
    {
        var def = block.Definition;
        return def.Guid == HoloBlockDefinition || (def.DebugNameShort ?? "").Contains("VesperHoloTable", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The vanilla Table block (decorative, cannot be named: the emitter next to it names it).</summary>
    internal static bool IsTable(CubeBlockComponent block)
    {
        string n = block.Definition.DebugNameShort ?? "";
        return n.StartsWith("Table", StringComparison.OrdinalIgnoreCase) || n.Contains("/Table/", StringComparison.OrdinalIgnoreCase);
    }

    public GridShape Shape()
    {
        var b = GetBlocks();
        return new GridShape(b.Version, b.Boxes);
    }

    /// <summary>The emitters of this grid as holo tables, each on the Table block it stands on or next to.</summary>
    internal IEnumerable<BlockRef> BlocksNear(V3 near, double radius)
    {
        foreach (var (e, block) in GetBlocks().All)
        {
            V3 p = e.Data.GetWorldTransform().Position.ToV3();
            double d = V3.Distance(p, near);
            if (d > radius)
                continue;
            yield return new BlockRef
            {
                Id = GameIds.Of(e), Name = BlockName(e), Type = block.Definition.DebugNameShort ?? "", GridId = Id, GridName = GridName(_grid),
                Position = p, Distance = d, IsTable = IsTable(block) || IsHoloBlock(block),
            };
        }
    }

    internal IEnumerable<(HoloTableInfo Info, Entity Emitter)> HoloTables(IReadOnlyCollection<string> attached)
    {
        var b = GetBlocks();
        var emitters = b.Emitters.ToList();
        if (attached.Count > 0)
            emitters.AddRange(b.All.Where(x => attached.Contains(GameIds.Of(x.Entity)) && !emitters.Contains(x.Entity)).Select(x => x.Entity));
        if (emitters.Count == 0)
            yield break;
        var gt = _grid.Data.GetWorldTransform();
        V3 gp = gt.Position.ToV3();
        Q gq = gt.Orientation.ToQ(), inv = gq.Inverse();
        foreach (var e in emitters)
        {
            HoloTableInfo? info = null;
            try
            {
                var et = e.Data.GetWorldTransform();
                V3 local = inv * (et.Position.ToV3() - gp);
                Q eq = inv * et.Orientation.ToQ();
                // The nearest Table within 3 m of the emitter.
                (Entity Entity, LocalBox Box)? table = null;
                double best = 3;
                foreach (var t in b.Tables)
                {
                    double d = DistanceToBox(local, t.Box);
                    if (d < best)
                    {
                        best = d;
                        table = t;
                    }
                }
                V3 top;
                Q frame;
                double size;
                if (table is { } tb)
                {
                    var tt = tb.Entity.Data.GetWorldTransform();
                    frame = inv * tt.Orientation.ToQ();
                    V3 up = frame * V3.UnitY;
                    V3 half = (tb.Box.Max - tb.Box.Min) / 2;
                    double along = System.Math.Abs(up.X) * half.X + System.Math.Abs(up.Y) * half.Y + System.Math.Abs(up.Z) * half.Z;
                    top = tb.Box.Center + up * along;
                    // The table's smaller horizontal half size.
                    double hxx = System.Math.Abs((frame * V3.UnitX).X) * half.X + System.Math.Abs((frame * V3.UnitX).Y) * half.Y + System.Math.Abs((frame * V3.UnitX).Z) * half.Z;
                    double hzz = System.Math.Abs((frame * V3.UnitZ).X) * half.X + System.Math.Abs((frame * V3.UnitZ).Y) * half.Y + System.Math.Abs((frame * V3.UnitZ).Z) * half.Z;
                    size = System.Math.Clamp(System.Math.Min(hxx, hzz) * 0.8, 0.3, 0.75);
                    // The Vesper Holo Table is made for it: the hologram spans most of its length.
                    if (tb.Entity.TryGet<CubeBlockComponent>() is { } tcb && IsHoloBlock(tcb))
                        size = System.Math.Clamp(System.Math.Max(hxx, hzz) * 0.6, 0.3, 1.0);
                }
                else
                {
                    // No table: upright in the grid's frame (ships and bases are built with the grid's Y up), on
                    // top of the emitter block.
                    frame = Q.Identity;
                    top = local;
                    if (e.TryGet<CubeBlockComponent>() is { } eb)
                    {
                        var lb = CubeGridCoords.GridToLocal(eb.AABB);
                        top = new V3((lb.Min.X + lb.Max.X) / 2, lb.Max.Y, (lb.Min.Z + lb.Max.Z) / 2);
                    }
                    size = 0.5;
                    _ = eq;
                }
                info = new HoloTableInfo
                {
                    Id = GameIds.Of(e), Name = BlockName(e), GridId = Id, GridName = GridName(_grid), GridPosition = gp, GridOrientation = gq,
                    TopLocal = top, TableLocal = frame, SizeHint = size, OnTable = table is not null,
                    HasScreen = e.TryGet<LcdMultiPanelComponent>() is not null,
                };
            }
            catch (Exception ex)
            {
                _api.Note("holo_tables", $"emitter unreadable: {ex.GetType().Name}: {ex.Message}");
            }
            if (info is not null)
                yield return (info, e);
        }
    }

    private static double DistanceToBox(V3 p, LocalBox b)
    {
        V3 q = V3.Max(b.Min, V3.Min(b.Max, p));
        return V3.Distance(p, q);
    }

    private static readonly ColorSRGB ScreenBackground = new(2, 10, 18, 255);
    private static readonly ColorSRGB ScreenText = new(110, 220, 255, 255);

    /// <summary>The status board on the emitter's first screen (markdown).</summary>
    internal static void ShowStatus(Entity emitter, string markdown)
    {
        var lcd = emitter.TryGet<LcdMultiPanelComponent>();
        if (lcd is null || lcd.SurfaceCount == 0)
            return;
        ref readonly var st = ref lcd.GetSurfaceState(0);
        if (st.Content != LcdPanelContent.TextAndImage)
            lcd.SetSurfaceContent(0, LcdPanelContent.TextAndImage);
        if (st.BackgroundColor.PackedValue != ScreenBackground.PackedValue)
            lcd.SetSurfaceBackgroundColor(0, ScreenBackground);
        if (st.TextColor.PackedValue != ScreenText.PackedValue)
            lcd.SetSurfaceTextColor(0, ScreenText);
        if (st.Text != markdown)
            lcd.SetSurfaceText(0, markdown);
    }

    // ------------------------------------------------------------------ state

    public ShipState Read()
    {
        var d = _grid.Data;
        var grid = _grid.Get<CubeGridComponent>();
        var wt = d.GetWorldTransform();
        var body = d.TryGet<RigidBodyData>(out var rb) ? rb : default;
        double mass = d.TryGet<RigidBodyMassProperties>(out var mp) ? mp.Mass : 0;
        var thrust = d.TryGet<MaxThrustData>(out var mt)
            ? new Thrust6(mt.Regular.Positive.ToV3(), mt.Regular.Negative.ToV3())
            : Thrust6.None;
        double torque = d.TryGet<MaxTorqueData>(out var tq) ? tq.MaxTorque : 0;
        V3 gravity = d.TryGet<GravityEffectData>(out var g) ? g.GravitySum.ToV3() : V3.Zero;
        bool isStatic = IsStaticGrid(_grid);
        var blocks = GetBlocks();
        var (battery, hydrogen) = Resources(blocks);
        return new ShipState
        {
            Id = Id,
            Name = GridName(_grid),
            Position = wt.Position.ToV3(),
            Orientation = wt.Orientation.ToQ(),
            LinearVelocity = body.LinearVelocity.ToV3().Finite(),
            AngularVelocity = body.AngularVelocity.ToV3().Finite(),
            Mass = double.IsFinite(mass) ? mass : 0,
            Gravity = gravity.Finite(),
            MaxThrust = thrust,
            MaxTorque = torque,
            Dampeners = d.Has<DampeningData>(),
            IsStatic = isStatic,
            Piloted = blocks.Seats.Any(s => s.HasPilot),
            BlockCount = blocks.Count,
            Radius = Radius(),
            Battery = battery,
            Hydrogen = hydrogen,
            Cargo = Cargo(blocks),
            SpeedLimit = _suspendedLimit?.Speed ?? (d.TryGet<SoftSpeedLimitData>(out var sl) ? sl.Speed : null),
        };
    }

    /// <summary>The cockpit speed limiter taken off while the autopilot flies (put back by <see cref="Release"/>).</summary>
    private SoftSpeedLimitData? _suspendedLimit;

    /// <summary>Bounding sphere radius around the grid origin, from the grid's local bounding box.</summary>
    private double Radius()
    {
        try
        {
            var box = BoundingBoxData.Get(_grid);
            double x = System.Math.Max(System.Math.Abs(box.Min.X), System.Math.Abs(box.Max.X));
            double y = System.Math.Max(System.Math.Abs(box.Min.Y), System.Math.Abs(box.Max.Y));
            double z = System.Math.Max(System.Math.Abs(box.Min.Z), System.Math.Abs(box.Max.Z));
            double r = System.Math.Sqrt(x * x + y * y + z * z);
            return double.IsFinite(r) && r > 0 ? r : 5;
        }
        catch
        {
            return 5;
        }
    }

    private static GridHUDStatusConfiguration? _hud;

    private (double? Battery, double? Hydrogen) Resources(Blocks blocks)
    {
        if (blocks.Resources.Count == 0)
            return (null, null);
        try
        {
            _hud ??= Singleton<DefinitionManager>.Instance.GetConfiguration<GridHUDStatusConfiguration>();
        }
        catch (Exception e)
        {
            _api.Note("resources", $"no HUD configuration: {e.Message}");
            return (null, null);
        }
        double eCur = 0, eMax = 0, hCur = 0, hMax = 0;
        foreach (var r in blocks.Resources)
        {
            double cur = (double)(float)r.CurrentChargeValue, max = (double)(float)r.MaxChargeValue;
            if (r.ResourceType == _hud.EnergyResourceType)
            {
                eCur += cur;
                eMax += max;
            }
            else if (r.ResourceType == _hud.HydrogenResourceType)
            {
                hCur += cur;
                hMax += max;
            }
        }
        return (eMax > 0 ? eCur / eMax : null, hMax > 0 ? hCur / hMax : null);
    }

    private static double? Cargo(Blocks blocks)
    {
        double cur = 0, max = 0;
        foreach (var inv in blocks.Inventories)
        {
            var (m, c) = inv.Mass;
            cur += (float)c;
            max += (float)m;
        }
        return max > 0 ? cur / max : null;
    }

    // ------------------------------------------------------------------ control

    public void Command(in FlightCommand command)
    {
        var d = _grid.Data;
        d.TryRemove<TargetControlData>();
        d.TryRemove<RelativeDampeningData>();
        // The limiter trims thrust above its speed while dampeners are on; the mission flies its own planned speeds.
        // GridSpeedLimitComponent sets it again when the pilot changes it or a cockpit is added, so look every tick.
        if (d.TryGet<SoftSpeedLimitData>(out var limit))
        {
            _suspendedLimit ??= limit;
            d.TryRemove<SoftSpeedLimitData>();
        }
        if (command.Dampeners)
        {
            if (!d.Has<DampeningData>())
                d.Set<DampeningData>(default);
        }
        else
            d.TryRemove<DampeningData>();
        V3 move = command.Move.Clamp(-1, 1).Finite();
        V3 rot = command.AngularVelocity.Finite().ClampLength(3);
        d.Set(new ControlData { Movement = move.ToF(), Rotation = Vector3.Zero });
        d.Set(new AngularControlData { TargetAngularVelocity = rot.ToF() });
    }

    public void Release(bool dampeners = true)
    {
        var d = _grid.Data;
        d.Set(new ControlData { Movement = Vector3.Zero, Rotation = Vector3.Zero });
        d.Set(new AngularControlData { TargetAngularVelocity = Vector3.Zero });
        if (!dampeners)
            d.TryRemove<DampeningData>(); // coast: no dampening, no inputs, the ship keeps its velocity
        else if (!d.Has<DampeningData>())
            d.Set<DampeningData>(default);
        if (_suspendedLimit is { } limit)
        {
            _suspendedLimit = null;
            if (!d.Has<SoftSpeedLimitData>())
                d.Set(limit);
        }
    }

    // ------------------------------------------------------------------ connectors

    public IReadOnlyList<ConnectorInfo> Connectors() =>
        GetBlocks().Connectors.Select(c => ConnectorInfoOf(c.Entity, c.Connector, _grid, detectReady: true)).ToList();

    /// <summary>Connectors without the (possibly expensive) counterpart search: "ready" is never reported.</summary>
    internal IEnumerable<(Entity Entity, ConnectorComponent Connector)> ConnectorBlocks() => GetBlocks().Connectors;

    internal Entity Grid => _grid;

    internal static ConnectorInfo ConnectorInfoOf(Entity block, ConnectorComponent c, Entity grid, bool detectReady)
    {
        var pivot = c.WorldSpacePivotTransform;
        Entity? other = null;
        var status = ConnectorStatus.Unconnected;
        if (c.IsConnected)
        {
            status = ConnectorStatus.Connected;
            other = c.ConnectedEntity;
        }
        else if (detectReady)
        {
            try
            {
                var counterpart = block.FirstOrDefault<IMechanicalBlockCounterpartProvider>()?.TryGetCounterpart();
                if (counterpart is not null)
                {
                    status = ConnectorStatus.Ready;
                    other = counterpart.Entity;
                }
            }
            catch
            {
                // counterpart detection is server side and optional for the status
            }
        }
        bool enabled = block.TryGet<PowerableBlockComponent>()?.Enabled ?? true;
        Entity? otherGrid = other?.TryGet<CubeBlockComponent>()?.Grid?.Entity;
        return new ConnectorInfo
        {
            Id = GameIds.Of(block),
            Name = BlockName(block),
            GridId = GameIds.Of(grid),
            GridName = GridName(grid),
            Position = pivot.Position.ToV3(),
            Forward = pivot.Orientation.GetForward().ToV3(),
            Up = pivot.Orientation.GetUp().ToV3(),
            Status = status,
            Enabled = enabled,
            OtherId = other is null ? null : GameIds.Of(other),
            OtherGridId = otherGrid is null ? null : GameIds.Of(otherGrid),
        };
    }

    internal static string BlockName(Entity block)
    {
        try
        {
            if (block.TryGet<FunctionalBlockComponent>() is { } f)
                return f.DisplayName.ToString();
            if (block.TryGet<CubeBlockComponent>() is not { } cb)
                return block.DebugName;
            // Blocks without a terminal name (tables, armor): the name the build menu shows ("Table 2.5 m").
            string? shown = null;
            try
            {
                shown = cb.Definition.LocalizableBlockTypeDisplayName.EvaluateText();
            }
            catch
            {
            }
            return string.IsNullOrWhiteSpace(shown) || shown.StartsWith('#') ? cb.Definition.DebugNameShort ?? block.DebugName : shown;
        }
        catch
        {
            return block.DebugName;
        }
    }

    public bool SetConnector(string connectorId, bool connect, out string? error)
    {
        error = null;
        var c = GetBlocks().Connectors.FirstOrDefault(x => GameIds.Of(x.Entity) == connectorId);
        if (c.Connector is null)
        {
            error = "no such connector on this grid";
            return false;
        }
        if (connect)
        {
            if (c.Connector.IsConnected)
                return true;
            c.Connector.RequestConnect();
            if (!c.Connector.IsConnected)
            {
                error = "not locked yet (out of range or not aligned)";
                return false;
            }
            return true;
        }
        if (!c.Connector.IsConnected)
            return true;
        c.Connector.RequestDisconnect();
        return true;
    }

    // ------------------------------------------------------------------ ore detection

    private static FieldInfo? _depositsField;
    private static bool _depositsLooked;

    public IReadOnlyList<OreDetectorInfo> OreDetectors()
    {
        var list = new List<OreDetectorInfo>();
        foreach (var (e, block) in GetBlocks().Detectors)
        {
            var det = block.Detector;
            bool working = e.TryGet<FunctionalBlockComponent>()?.Working ?? true;
            list.Add(new OreDetectorInfo
            {
                Id = GameIds.Of(e), Name = BlockName(e), Position = e.Data.GetWorldTransform().Position.ToV3(),
                Range = det.Range, Working = working,
            });
        }
        return list;
    }

    public void SetOreScanning(bool on)
    {
        if (on)
        {
            foreach (var (e, block) in GetBlocks().Detectors)
            {
                if (_subscribed.ContainsKey(e))
                    continue;
                var det = block.Detector;
                det.AddSubscriber(); // the server detector only scans while it has subscribers
                _subscribed[e] = det;
                OreDetectorComponent.OreDetectionAddedSignal.ExternalApi added = (_, id, deposit) => Seen(id.ToString(), deposit);
                OreDetectorComponent.OreDetectionRemovedSignal.ExternalApi removed = (_, id, _) => _seen.Remove(id.ToString());
                try
                {
                    OreDetectorComponent.OreDetectionAddedSignal.Subscribe(e, added);
                    OreDetectorComponent.OreDetectionRemovedSignal.Subscribe(e, removed);
                    _handlers[e] = (added, removed);
                }
                catch (Exception ex)
                {
                    _api.Note("ore_signals", $"unavailable ({ex.GetType().Name}: {ex.Message}), reading the detector state instead");
                }
            }
        }
        else
        {
            foreach (var (e, det) in _subscribed)
            {
                try
                {
                    if (_handlers.TryGetValue(e, out var h))
                    {
                        OreDetectorComponent.OreDetectionAddedSignal.Unsubscribe(e, h.Added);
                        OreDetectorComponent.OreDetectionRemovedSignal.Unsubscribe(e, h.Removed);
                    }
                    if (!EntityAllocator.IsStub(e) && det.SubscriberCount > 0)
                        det.RemoveSubscriber();
                }
                catch (Exception ex)
                {
                    _api.Log.Warn($"ore detector unsubscribe: {ex.Message}");
                }
            }
            _subscribed.Clear();
            _handlers.Clear();
            _seen.Clear();
        }
    }

    private void Seen(string id, VoxelMaterialDeposit deposit)
    {
        if (ToDeposit(deposit) is { } d)
            _seen[id] = d;
    }

    private static OreDeposit? ToDeposit(VoxelMaterialDeposit deposit)
    {
        if (deposit.Material is null)
            return null;
        var b = deposit.Bounds;
        V3 min = b.Min.ToV3(), max = b.Max.ToV3();
        string name;
        try
        {
            name = deposit.Material.Name.EvaluateText();
        }
        catch
        {
            name = deposit.Material.DebugNameShort;
        }
        if (string.IsNullOrWhiteSpace(name))
            name = deposit.Material.DebugNameShort;
        return new OreDeposit { Ore = name, MaterialId = deposit.Material.DebugNameShort, Center = (min + max) / 2, Size = V3.Distance(min, max) / 2 };
    }

    public IReadOnlyList<OreDeposit> DetectedOre()
    {
        var result = new Dictionary<string, OreDeposit>(_seen);
        // The detector's own list covers deposits that were in range before we subscribed (no Added signal then).
        if (!_depositsLooked)
        {
            _depositsLooked = true;
            _depositsField = AccessTools.Field(typeof(OreDetectorComponent), "_deposits");
            _api.Diag["ore_state"] = _depositsField is null ? "missing (signals only)" : "ok";
        }
        if (_depositsField is not null)
        {
            foreach (var det in _subscribed.Values)
            {
                try
                {
                    if (_depositsField.GetValue(det) is not System.Collections.IDictionary dict)
                        continue;
                    foreach (System.Collections.DictionaryEntry kv in dict)
                    {
                        var detection = kv.Value!;
                        var t = detection.GetType();
                        if (AccessTools.Property(t, "InRange")?.GetValue(detection) is not true)
                            continue;
                        if (AccessTools.Property(t, "Deposit")?.GetValue(detection) is VoxelMaterialDeposit dep && ToDeposit(dep) is { } d)
                            result[kv.Key.ToString()!] = d;
                    }
                }
                catch (Exception ex)
                {
                    _api.Note("ore_state", $"unreadable: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }
        return result.Values.ToList();
    }
}
