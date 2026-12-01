using System.Collections.Concurrent;
using SE2Vesper.Link;
using SE2Vesper.Math;
using SE2Vesper.Missions;
using SE2Vesper.Ships;

namespace SE2Vesper.Holo;

/// <summary>One table's latest scene, with where the table was when it was composed (the render thread's fallback).</summary>
public sealed record HoloTableFrame(HoloTableInfo Table, HoloScene Scene, V3 AnchorLocal);

/// <summary>Feedback for a press of the table's controls, until <see cref="Until"/> (UTC).</summary>
public sealed record HoloToast(string Text, DateTime Until);

/// <summary>What the render thread draws: replaced as a whole, never mutated.</summary>
public sealed record HoloBoard(IReadOnlyList<HoloTableFrame> Tables, HoloStyle Style, long Version)
{
    public static readonly HoloBoard Empty = new([], new HoloStyle(), 0);
}

/// <summary>
/// Runs the holo tables on the simulation thread: finds the tables, composes their scenes a few times a second,
/// keeps the proposed plan and the drones' trails, writes the emitter screens, and publishes a <see cref="HoloBoard"/>
/// that the game's render thread reads every frame.
/// </summary>
public sealed class HoloHost
{
    public const int ComposeEvery = 12;   // ticks: 5 Hz at 60 ticks/s
    public const int DiscoverEvery = 120; // ticks: tables are looked up every 2 s
    public const int TrailEvery = 30;
    public const int TrailLength = 240;
    public const double ProposalLifetime = 15 * 60;
    public const double ScreenEvery = 1.0;
    public const double FinishedShownFor = 180;

    private volatile HoloBoard _board = HoloBoard.Empty;
    private volatile HoloStyle _style = new();
    private readonly Action<string> _log;
    private readonly GridModelCache _models = new();
    private readonly Dictionary<string, List<V3>> _trails = [];
    private readonly Dictionary<string, (string Text, double At)> _screens = [];
    private List<HoloTableInfo> _tables = [];
    private readonly HashSet<string> _attached = [];
    private long _ticks;
    private long _version;
    private string? _lastError;
    private double _composeMs;

    // Render thread statistics (written by the game binding from the render thread).
    private long _frames;
    private long _lastFrameUtcTicks;
    private int _lastFrameLines;
    private volatile string? _renderError;
    private volatile string? _renderBinding;

    public HoloHost(Action<string>? log = null)
    {
        _log = log ?? (_ => { });
    }

    public HoloBoard Board => _board;

    // ------------------------------------------------------------------ in-game controls (any thread)

    private readonly ConcurrentQueue<HoloControl> _presses = new();
    private volatile HoloToast? _toast;

    /// <summary>A button of the table's control panel was pressed (render thread); applied on the next tick.</summary>
    public void Press(HoloControl control) => _presses.Enqueue(control);

    /// <summary>A short line shown over the panel after a press ("ZOOM 2x", "GO: Scout survey").</summary>
    public HoloToast? Toast => _toast is { } t && DateTime.UtcNow < t.Until ? t : null;

    /// <summary>Flies the proposed plan (the GO button); set by the link host. Returns what to show.</summary>
    public Func<string>? Go { get; set; }

    /// <summary>The proposal was cleared from the table (the CLEAR button).</summary>
    public event Action? ProposalCleared;

    private void Show(string text) => _toast = new HoloToast(text, DateTime.UtcNow.AddSeconds(2.5));

    /// <summary>Applies the presses since the last tick (simulation thread).</summary>
    private void ApplyPresses()
    {
        while (_presses.TryDequeue(out var c))
        {
            try
            {
                Apply(c);
            }
            catch (Exception e)
            {
                Show($"{c}: {e.Message}");
            }
        }
    }

    private void Apply(HoloControl c)
    {
        var s = _style;
        double r = s.Radius > 0 ? s.Radius : _tables.Count > 0 ? _tables[0].SizeHint : 0.5;
        double b = s.Height > 0 ? s.Height : r * 0.5 + 0.05;
        switch (c)
        {
            case HoloControl.ZoomIn:
            case HoloControl.ZoomOut:
                double z = System.Math.Clamp(c == HoloControl.ZoomIn ? s.Zoom * 2 : s.Zoom / 2, 1.0 / 32, 512);
                Style = s with { Zoom = z };
                Show(z >= 1 ? $"ZOOM {z:0.##}x" : $"ZOOM 1/{1 / z:0.##}");
                break;
            case HoloControl.Bigger:
            case HoloControl.Smaller:
                double nr = System.Math.Clamp(c == HoloControl.Bigger ? r * 1.25 : r / 1.25, 0.15, 5);
                Style = s with { Radius = nr, Height = s.Height > 0 ? s.Height : nr * 0.5 + 0.05 };
                Show($"SIZE {nr * 2:0.##} m");
                break;
            case HoloControl.Raise:
            case HoloControl.Lower:
                double step = System.Math.Max(0.05, r * 0.15);
                double nb = System.Math.Clamp(c == HoloControl.Raise ? b + step : b - step, 0.05, 5);
                Style = s with { Height = nb };
                Show($"HEIGHT {nb:0.##} m");
                break;
            case HoloControl.Focus:
                // AUTO -> own ship close up -> the whole scan range -> AUTO
                if (Focus is null && _tables.Count > 0)
                {
                    var t = _tables[0];
                    Focus = new HoloFocus(t.Top, ShipFocusRadius, $"{t.GridName} close up") { OnTable = true };
                    Show("FOCUS: OWN SHIP");
                }
                else if (Focus is { OnTable: true, Radius: ShipFocusRadius } && _tables.Count > 0)
                {
                    Focus = RangeFocus(_tables[0]);
                    Show($"FOCUS: SCAN RANGE {HoloComposer.Distance(ScanRange).ToUpperInvariant()}");
                }
                else
                {
                    Focus = null;
                    Show("FOCUS: AUTO");
                }
                break;
            case HoloControl.Labels:
                Style = s with { Labels = !s.Labels };
                Show(s.Labels ? "LABELS OFF" : "LABELS ON");
                break;
            case HoloControl.Go:
                Show(Go?.Invoke() ?? "nothing to fly");
                break;
            case HoloControl.Clear:
                int n = ClearProposals();
                if (n == 0)
                {
                    Show("no plan to clear");
                    break;
                }
                ProposalCleared?.Invoke();
                Show(n == 1 ? "PLAN CLEARED" : $"{n} PLANS CLEARED");
                break;
        }
    }

    /// <summary>The FOCUS button's close up: this far around the table's own ship.</summary>
    public const double ShipFocusRadius = 300;

    /// <summary>What Vesper knows (set by the link host): the map shows only that. Null: everything.</summary>
    public Knowledge? Knowledge { get; set; }

    /// <summary>Called on the simulation thread right after the tables were looked up (every 2 s).</summary>
    public Action<IGameApi, IReadOnlyList<HoloTableInfo>>? TablesFound { get; set; }

    /// <summary>How far a table scans (what is known around it).</summary>
    public double ScanRange => Knowledge?.ScanRange ?? Missions.Knowledge.DefaultScanRange;

    /// <summary>The whole scan range around a table, with a little room past its edge.</summary>
    public HoloFocus RangeFocus(HoloTableInfo t) => new(t.Top, ScanRange * 1.08, "scan range") { OnTable = true };
    private readonly List<HoloProposal> _proposals = [];

    /// <summary>Plans waiting for the go, at most one per drone, in the order they were proposed.</summary>
    public IReadOnlyList<HoloProposal> Proposals => _proposals;

    public HoloFocus? Focus { get; set; }
    public IReadOnlyList<HoloTableInfo> Tables => _tables;

    public HoloStyle Style
    {
        get => _style;
        set
        {
            _style = value;
            _board = _board with { Style = value };
        }
    }

    public void Propose(MissionSpec spec, MissionCheckReport report, double now)
    {
        if (report.Geometry is null)
            return;
        // One plan per ship: a new check for a drone replaces its earlier plan, other drones' plans stay.
        var proposal = new HoloProposal { Name = spec.Name == "Mission" ? $"{report.Drone} mission" : spec.Name, Plan = report.Geometry, Report = report, Created = now };
        int i = _proposals.FindIndex(p => p.Plan.DroneId == proposal.Plan.DroneId);
        if (i >= 0)
            _proposals[i] = proposal;
        else
            _proposals.Add(proposal);
    }

    /// <summary>Takes the proposals down: one drone's, or all of them.</summary>
    public int ClearProposals(string? droneId = null) =>
        _proposals.RemoveAll(p => droneId is null || p.Plan.DroneId == droneId);

    /// <summary>A mission took off: its drone's proposal (if any) became the mission.</summary>
    public void OnMissionStarted(string droneId)
    {
        ClearProposals(droneId);
        _trails.Remove(droneId);
    }

    /// <summary>Makes a block a holo table for this session (found again at the next discovery, within 2 s).</summary>
    public void Attach(string blockId)
    {
        _attached.Add(blockId);
        _ticks = DiscoverEvery * (_ticks / DiscoverEvery + 1); // discover on the next tick
    }

    public bool Detach(string blockId) => _attached.Remove(blockId);

    public IReadOnlyCollection<string> Attached => _attached;

    /// <summary>Switched off (link.features): the hologram goes away; tables, plans and scans wait as they are.</summary>
    public void Hide()
    {
        if (_board.Tables.Count > 0)
            _board = new HoloBoard([], _style, ++_version);
    }

    public void Reset()
    {
        _proposals.Clear();
        _attached.Clear();
        Focus = null;
        _tables = [];
        _trails.Clear();
        _screens.Clear();
        _models.Clear();
        _board = HoloBoard.Empty with { Style = _style };
    }

    // ------------------------------------------------------------------ render thread side

    public void ReportFrame(int lines)
    {
        Interlocked.Increment(ref _frames);
        Interlocked.Exchange(ref _lastFrameUtcTicks, DateTime.UtcNow.Ticks);
        _lastFrameLines = lines;
    }

    public void ReportRenderError(string error) => _renderError = error;

    public void ReportRenderBinding(string state) => _renderBinding = state;

    // ------------------------------------------------------------------ simulation thread

    public void Tick(IGameApi game, IReadOnlyList<MissionRunner> missions, IReadOnlyDictionary<string, PlanGeometry> plans)
    {
        _ticks++;
        if (!_presses.IsEmpty)
        {
            ApplyPresses();
            _ticks = ComposeEvery * (_ticks / ComposeEvery + 1); // compose on this tick: the change shows at once
        }
        double now = game.World.Time;
        _proposals.RemoveAll(p => now - p.Created > ProposalLifetime);
        if (_ticks % TrailEvery == 0)
            RecordTrails(missions);
        if (_ticks % DiscoverEvery == 1)
        {
            _tables = game.HoloTables(_attached).ToList();
            TablesFound?.Invoke(game, _tables);
        }
        if (_ticks % ComposeEvery != 0)
            return;
        if (_tables.Count == 0)
        {
            if (_board.Tables.Count > 0)
                _board = new HoloBoard([], _style, ++_version);
            return;
        }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var style = _style;
            var shown = Shown(missions, plans, now);
            var frames = new List<HoloTableFrame>();
            foreach (var t in _tables)
            {
                var table = Refresh(game, t);
                var proposals = _proposals.ToList();
                var view = HoloComposer.View(table, proposals, shown, Focus);
                if (style.Zoom != 1)
                    view = view with { Radius = System.Math.Max(5, HoloComposer.Nice(view.Radius / style.Zoom)) };
                var known = Knowledge;
                IWorld world = known is null ? game.World : new KnownWorld(game.World, known);
                var bodies = world.Obstacles(view.Center, view.Radius * 1.05, null)
                    .Where(o => o.Kind != ObstacleKind.Grid).ToList();
                var stale = known is null ? null : bodies.Where(o => known.Knows(o) == KnownBy.Charted).Select(o => o.Id).ToHashSet();
                var grids = game.Grids(view.Center, view.Radius)
                    .Where(g => known is null || known.KnowsGrid(g.Id, g.Position, g.Radius, g.IsStatic) != KnownBy.Unknown)
                    .Select(g => new HoloGrid
                {
                    Id = g.Id, Name = g.Name, Position = g.Position, Orientation = g.Orientation, Radius = g.Radius, IsStatic = g.IsStatic,
                    Shape = game.Shape(g.Id),
                }).ToList();
                if (grids.All(g => g.Id != table.GridId))
                    grids.Add(new HoloGrid { Id = table.GridId, Name = table.GridName, Position = table.GridPosition, Orientation = table.GridOrientation, Shape = game.Shape(table.GridId) });
                var input = new HoloInput
                {
                    Table = table, Bodies = bodies, Grids = grids, Proposals = proposals, Missions = shown, Focus = Focus,
                    Zone = new ScanZone(table.Top, "this table", ScanRange), Stale = stale,
                };
                var scene = HoloComposer.Compose(input, view, style, _models);
                frames.Add(new HoloTableFrame(table, scene, HoloComposer.AnchorLocal(table, style)));
                if (table.HasScreen)
                    Screen(game, table, scene.Status, now);
            }
            _board = new HoloBoard(frames, style, ++_version);
            _lastError = null;
        }
        catch (Exception e)
        {
            string msg = $"{e.GetType().Name}: {e.Message}";
            if (msg != _lastError)
                _log($"hologram compose failed: {e}");
            _lastError = msg;
        }
        _composeMs = sw.Elapsed.TotalMilliseconds;
    }

    /// <summary>The table's grid moves: take its current pose (the discovery runs only every 2 s).</summary>
    private static HoloTableInfo Refresh(IGameApi game, HoloTableInfo t)
    {
        var d = game.Drone(t.GridId, out _);
        if (d is null || !d.Exists)
            return t;
        var s = d.Read();
        return t with { GridPosition = s.Position, GridOrientation = s.Orientation };
    }

    private List<HoloMission> Shown(IReadOnlyList<MissionRunner> missions, IReadOnlyDictionary<string, PlanGeometry> plans, double now)
    {
        var list = new List<HoloMission>();
        foreach (var r in missions)
        {
            var st = r.Status();
            bool active = r.Active;
            if (!active)
            {
                // Finished missions stay on the table a while, for their ore finds.
                var last = r.Events.Count > 0 ? r.Events[^1].Time : 0;
                if (now - last > FinishedShownFor)
                    continue;
            }
            list.Add(new HoloMission
            {
                Id = r.Id, Name = r.Spec.Name, DroneId = r.DroneId, State = r.State, Step = st.Step, StepCount = st.StepCount,
                Activity = st.Activity, Progress = st.Progress,
                Plan = plans.TryGetValue(r.Id, out var g) ? g : null,
                Trail = _trails.TryGetValue(r.DroneId, out var tr) ? tr.ToList() : [],
                Finds = r.Ledger.Finds.Select(f => (f.Ore, f.Center)).ToList(),
            });
        }
        return list;
    }

    private void RecordTrails(IReadOnlyList<MissionRunner> missions)
    {
        foreach (var r in missions)
        {
            if (!r.Active)
                continue;
            V3? p = null;
            try
            {
                p = r.Status().Position;
            }
            catch
            {
                // a vanishing drone
            }
            if (p is null)
                continue;
            if (!_trails.TryGetValue(r.DroneId, out var trail))
                _trails[r.DroneId] = trail = [];
            if (trail.Count > 0 && V3.Distance(trail[^1], p.Value) < 2)
                continue;
            trail.Add(p.Value);
            if (trail.Count > TrailLength)
                trail.RemoveRange(0, trail.Count - TrailLength);
        }
    }

    private void Screen(IGameApi game, HoloTableInfo table, string text, double now)
    {
        if (_screens.TryGetValue(table.Id, out var last) && (last.Text == text || now - last.At < ScreenEvery))
            return;
        _screens[table.Id] = (text, now);
        try
        {
            game.ShowHoloStatus(table.Id, text);
        }
        catch (Exception e)
        {
            _log($"holo screen {table.Name}: {e.Message}");
        }
    }

    public object Status()
    {
        var b = _board;
        long lastFrame = Interlocked.Read(ref _lastFrameUtcTicks);
        return new
        {
            tables = b.Tables.Select(f => new
            {
                f.Table.Id, f.Table.Name, grid = f.Table.GridName, on_table = f.Table.OnTable, screen = f.Table.HasScreen,
                position = f.Table.Top, radius = f.Scene.Radius, range = f.Scene.ViewRadius, center = f.Scene.Center,
                lines = f.Scene.Lines.Count, labels = f.Scene.Labels.Count, summary = f.Scene.Summary,
            }).ToList(),
            found = _tables.Count,
            attached = _attached.ToList(),
            proposals = _proposals.Select(p => new { p.Name, drone = p.Report.Drone, ok = p.Report.Ok, distance = p.Report.Distance, seconds = p.Report.Seconds }).ToList(),
            focus = Focus,
            style = _style,
            compose_ms = System.Math.Round(_composeMs, 2),
            compose_error = _lastError,
            render = new
            {
                binding = _renderBinding ?? "not started (no frame drawn yet)",
                frames = Interlocked.Read(ref _frames),
                last_frame_age_s = lastFrame == 0 ? (double?)null : System.Math.Round((DateTime.UtcNow.Ticks - lastFrame) / (double)TimeSpan.TicksPerSecond, 2),
                last_frame_lines = _lastFrameLines,
                error = _renderError,
            },
        };
    }
}
