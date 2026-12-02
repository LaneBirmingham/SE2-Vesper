using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using SE2Vesper.Holo;
using SE2Vesper.Hud;
using SE2Vesper.Math;
using SE2Vesper.Missions;
using SE2Vesper.Ships;

namespace SE2Vesper.Link;

/// <summary>
/// The link's brain: answers requests from the pipe, runs missions, keeps the status file. Requests that touch the
/// game wait in a queue the game thread drains every tick, so all game access happens on the simulation thread.
/// </summary>
public sealed class LinkHost : IDisposable
{
    public const int MaxRequestsPerTick = 16;
    public static readonly TimeSpan GameTimeout = TimeSpan.FromSeconds(5);

    private readonly ConcurrentQueue<Pending> _queue = new();
    private readonly Dictionary<string, MissionRunner> _missions = [];
    private readonly List<string> _missionOrder = [];
    private readonly Dictionary<string, (IDrone Drone, double Until)> _adHocScans = [];
    private readonly Dictionary<string, PlanGeometry> _plans = [];
    private readonly object _eventLock = new();
    private readonly List<LinkEvent> _events = [];
    private long _eventSeq;
    private readonly string _version;
    private readonly Action<string> _log;
    private readonly string? _statusFile;
    private int _missionCounter;
    private long _ticks;
    private volatile StatusSnapshot _snapshot;
    private DateTime _lastTickUtc = DateTime.MinValue;
    private Task _statusWrite = Task.CompletedTask;
    private bool _worldWasLoaded;

    public LinkHost(string version, Action<string> log, string? statusFile = null)
    {
        _version = version;
        _log = log;
        _statusFile = statusFile;
        Features = new LinkFeatures(statusFile is null ? null : Path.Combine(Path.GetDirectoryName(statusFile) ?? ".", "features.json"));
        Hud.Off = !Features.Hud;
        _snapshot = new StatusSnapshot { Version = version, Pid = Environment.ProcessId };
        Holo = new HoloHost(log);
        Holo.Go = GoFromTable;
        Holo.Knowledge = Knowledge;
        Holo.TablesFound = RefreshKnowledge;
        Holo.ProposalCleared += () => _proposed.Clear();
    }

    private IGameApi? _tickGame;

    /// <summary>The GO button on a holo table: flies every proposed plan (simulation thread, inside Holo.Tick).</summary>
    private string GoFromTable()
    {
        if (_tickGame is not { } game)
            return "no world";
        if (_proposed.Count == 0)
            return "no plan is proposed";
        var r = StartProposed(null, game, "the holo table");
        if (r.Errors.Count > 0 && r.Started.Count == 0)
            return r.Errors[0].Split('\n')[0];
        string names = string.Join(", ", r.Started.Select(s => s.Name));
        return r.Errors.Count == 0 ? $"GO: {names}" : $"GO: {names} ({r.Errors.Count} failed)";
    }

    /// <summary>What starting the proposed plans did: the missions that took off and the ones that did not.</summary>
    private sealed record ProposedStart(List<MissionStatus> Started, List<string> Errors);

    /// <summary>Starts the proposed plans: one drone's (by name or id), or all of them in the order proposed.</summary>
    private ProposedStart StartProposed(string? drone, IGameApi game, string by)
    {
        var picks = _proposed.ToList();
        if (drone is not null)
        {
            var d = game.Drone(drone, out var err) ?? throw new LinkException(err ?? $"drone \"{drone}\" not found");
            picks = picks.Where(kv => kv.Key == d.Id).ToList();
            if (picks.Count == 0)
                throw new LinkException($"no plan is proposed for {drone} (run mission.check first)");
        }
        if (picks.Count == 0)
            throw new LinkException("no plan is proposed (run mission.check first)");
        var started = new List<MissionStatus>();
        var errors = new List<string>();
        foreach (var (droneId, spec) in picks)
        {
            try
            {
                var status = StartMission(spec, game, skipCheck: false);
                AddEvent(status.Id, EventLevel.Info, $"started from {by}: {spec.Name}");
                started.Add(status);
            }
            catch (LinkException e)
            {
                errors.Add($"{spec.Drone}: {e.Message}");
            }
        }
        return new ProposedStart(started, errors);
    }

    public long Ticks => _ticks;

    /// <summary>The holo tables (read by the game's render thread through <see cref="HoloHost.Board"/>).</summary>
    public HoloHost Holo { get; }

    /// <summary>Vesper's HUD (state from the companion, drawn by the game's UI thread).</summary>
    public HudHost Hud { get; } = new();

    /// <summary>Called on the game thread every simulation tick.</summary>
    /// <summary>Timings of the plugin's work (ticks, requests, missions, hologram, HUD), shown by link.status.</summary>
    public PerfMeter Perf { get; } = PerfMeter.Shared;

    /// <summary>What can be switched off live to test what costs the game frames (link.features).</summary>
    public LinkFeatures Features { get; }

    public void Tick(IGameApi game)
    {
        Perf.Beat("tick");
        using var whole = Perf.Time("tick");
        _ticks++;
        _lastTickUtc = DateTime.UtcNow;
        using (Perf.Time("tick.game"))
            game.Tick();
        bool loaded = game.WorldLoaded;
        if (!loaded)
        {
            if (_worldWasLoaded)
                OnWorldUnloaded();
            _worldWasLoaded = false;
            FailQueued("no world is loaded");
            if (_ticks % 60 == 0)
                UpdateSnapshot(game, loaded);
            return;
        }
        _worldWasLoaded = true;
        _tickGame = game;

        var sw = Stopwatch.StartNew();
        for (int i = 0; i < MaxRequestsPerTick && sw.ElapsedMilliseconds < 4 && _queue.TryDequeue(out var p); i++)
        {
            long t0 = Stopwatch.GetTimestamp();
            Execute(p, game);
            Perf.Record("request." + p.Method, Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
        }

        if (!game.Paused && _missionOrder.Count > 0)
        {
            using (Perf.Time("tick.missions"))
            {
                foreach (var id in _missionOrder)
                    _missions[id].Tick();
            }
        }

        if (_adHocScans.Count > 0 && _ticks % 60 == 0)
            ExpireScans(game.World.Time);

        // The hologram never stops the link: its own failures are logged and it carries on.
        try
        {
            if (Features.Holo)
            {
                using (Perf.Time("tick.holo"))
                    Holo.Tick(game, _missionOrder.Select(id => _missions[id]).ToList(), _plans);
            }
            else
                Holo.Hide();
        }
        catch (Exception e)
        {
            if (_ticks % 600 == 0)
                _log($"hologram: {e.Message}");
        }

        if (_ticks % 60 == 0)
            UpdateSnapshot(game, loaded);
    }

    /// <summary>
    /// The world went away (or another one was loaded): missions cannot continue, their grids no longer exist. The
    /// game binding calls this when it sees a new session, since no tick runs between two worlds.
    /// </summary>
    public void OnWorldUnloaded()
    {
        _worldWasLoaded = false;
        foreach (var m in _missions.Values.Where(m => m.Active))
        {
            try
            {
                m.Abort(false, "the world was unloaded");
            }
            catch (Exception e)
            {
                _log($"abort on unload: {e.Message}");
            }
        }
        _missions.Clear();
        _missionOrder.Clear();
        _adHocScans.Clear();
        _plans.Clear();
        _proposed.Clear();
        Holo.Reset();
        Knowledge.Reset();
        AddEvent(null, EventLevel.Warning, "world unloaded");
    }

    // ------------------------------------------------------------------ requests

    /// <summary>Pipe entry point (any thread).</summary>
    public async Task<object?> Handle(string method, Params p, CancellationToken ct)
    {
        switch (method)
        {
            case "link.ping":
                return new { pong = true, version = _version };
            case "link.status":
                return Status();
            case "events.wait":
                return await WaitEvents(p, ct).ConfigureAwait(false);
            case "hud.set":
                return Hud.Set(p, DateTime.UtcNow);
            case "hud.status":
                return Hud.Status(DateTime.UtcNow);
            case "link.features":
                var f = Features.Set(p.Has("holo") ? p.Bool("holo", true) : null, p.Has("hud") ? p.Bool("hud", true) : null);
                Hud.Off = !Features.Hud;
                return f;
        }
        if (!GameMethods.Contains(method))
            throw new LinkException($"unknown method \"{method}\" (try link.status; methods: {string.Join(", ", GameMethods.Order())})");
        var pending = new Pending(method, p);
        _queue.Enqueue(pending);
        var done = await Task.WhenAny(pending.Result.Task, Task.Delay(GameTimeout, ct)).ConfigureAwait(false);
        if (done != pending.Result.Task)
        {
            if (Interlocked.CompareExchange(ref pending.State, Pending.Cancelled, Pending.Waiting) == Pending.Waiting)
            {
                ct.ThrowIfCancellationRequested();
                throw new LinkException(_lastTickUtc < DateTime.UtcNow.AddSeconds(-2)
                    ? "the game is not simulating (main menu, loading screen or paused)"
                    : "the game did not answer in time");
            }
        }
        return await pending.Result.Task.ConfigureAwait(false);
    }

    private static readonly HashSet<string> GameMethods =
    [
        "world.info", "grids.list", "grid.info", "asteroids.list", "ore.detect", "marker.add", "drone.stop",
        "mission.check", "mission.start", "mission.status", "mission.abort", "mission.resume", "mission.events", "mission.finds",
        "holo.status", "holo.clear", "holo.style", "holo.focus", "holo.attach", "holo.detach", "blocks.near",
    ];

    private void Execute(Pending p, IGameApi game)
    {
        if (Interlocked.CompareExchange(ref p.State, Pending.Running, Pending.Waiting) != Pending.Waiting)
            return; // the client gave up
        try
        {
            p.Result.TrySetResult(Run(p.Method, p.Params, game));
        }
        catch (Exception e)
        {
            p.Result.TrySetException(e is LinkException ? e : new LinkException($"{e.GetType().Name}: {e.Message}"));
            if (e is not LinkException)
                _log($"{p.Method} failed: {e}");
        }
    }

    private void FailQueued(string why)
    {
        while (_queue.TryDequeue(out var p))
        {
            if (Interlocked.CompareExchange(ref p.State, Pending.Running, Pending.Waiting) == Pending.Waiting)
                p.Result.TrySetException(new LinkException(why));
        }
    }

    private object? Run(string method, Params p, IGameApi game) => method switch
    {
        "world.info" => game.Info(),
        "grids.list" => GridsList(p, game),
        "grid.info" => GridInfo(p, game),
        "asteroids.list" => AsteroidsList(p, game),
        "ore.detect" => OreDetect(p, game),
        "marker.add" => game.World.AddMarker(p.Str("name"), p.OptStr("description") ?? "", p.Vec("position") ?? throw new LinkException("missing param \"position\""))
            ? new { added = true }
            : throw new LinkException("markers are not available"),
        "drone.stop" => DroneStop(p, game),
        "mission.check" => MissionCheckRequest(p, game),
        "mission.start" => MissionStart(p, game),
        "mission.status" => MissionStatusRequest(p),
        "mission.abort" => MissionAbort(p),
        "mission.resume" => MissionResume(p),
        "mission.events" => MissionEvents(p),
        "mission.finds" => MissionFinds(p),
        "holo.status" => Holo.Status(),
        "holo.clear" => HoloClear(p, game),
        "holo.style" => HoloStyleRequest(p),
        "holo.focus" => HoloFocusRequest(p, game),
        "holo.attach" => HoloAttach(p, game),
        "holo.detach" => HoloDetach(p),
        "blocks.near" => BlocksNear(p, game),
        _ => throw new LinkException($"unknown method \"{method}\""),
    };

    private static V3 Near(Params p, IGameApi game)
    {
        if (p.Vec("near") is { } v)
            return v;
        if (p.OptStr("near") is { } g && !string.Equals(g, "player", StringComparison.OrdinalIgnoreCase))
        {
            var d = game.Drone(g, out var err) ?? throw new LinkException(err ?? $"grid \"{g}\" not found");
            return d.Read().Position;
        }
        return game.Info().PlayerPosition ?? V3.Zero;
    }

    private object GridsList(Params p, IGameApi game)
    {
        V3 near = Near(p, game);
        double radius = p.Num("radius", 50_000);
        bool stations = p.Bool("include_static", true);
        bool unknown = p.Bool("include_unknown", false);
        FreshKnowledge(game);
        var grids = game.Grids(near, radius).Where(g => stations || !g.IsStatic)
            .Select(g => (g, k: Knowledge.KnowsGrid(g.Id, g.Position, g.Radius, g.IsStatic)))
            .Where(x => unknown || x.k != KnownBy.Unknown)
            .OrderBy(x => x.g.Distance).Take((int)p.Num("limit", 100))
            .Select(x => x.g with { KnownBy = Knowledge.Label(x.k) }).ToList();
        return new { near, radius, count = grids.Count, grids };
    }

    private static IDrone ResolveDrone(Params p, IGameApi game, string param = "grid")
    {
        string reference = p.Str(param);
        return game.Drone(reference, out var err) ?? throw new LinkException(err ?? $"grid \"{reference}\" not found");
    }

    private static object GridInfo(Params p, IGameApi game)
    {
        var d = ResolveDrone(p, game);
        var s = d.Read();
        return new { ship = s, connectors = d.Connectors(), ore_detectors = d.OreDetectors(), max_speed = game.World.MaxSpeed };
    }

    private object AsteroidsList(Params p, IGameApi game)
    {
        V3 near = Near(p, game);
        double radius = p.Num("radius", 50_000);
        FreshKnowledge(game);
        IWorld world = p.Bool("include_unknown", false) ? game.World : Known(game);
        var list = world.Obstacles(near, radius, null)
            .Where(o => o.Kind is ObstacleKind.Asteroid or ObstacleKind.Planet)
            .Select(o => new
            {
                o.Id, o.Name, o.Kind, o.Center, o.Radius, o.HalfExtents, known_by = Knowledge.Label(Knowledge.Knows(o)),
                distance = V3.Distance(near, o.Center),
                surface_distance = System.Math.Max(0, V3.Distance(near, o.Center) - o.Radius),
            })
            .OrderBy(o => o.surface_distance)
            .Take((int)p.Num("limit", 50))
            .ToList();
        return new
        {
            near, radius, count = list.Count, asteroids = list,
            scan = new { range = Knowledge.ScanRange, tables = Knowledge.Scanners.Count, charted = Knowledge.ChartedAsteroids },
        };
    }

    private object OreDetect(Params p, IGameApi game)
    {
        var d = ResolveDrone(p, game);
        var detectors = d.OreDetectors();
        if (detectors.Count == 0)
            throw new LinkException("that grid has no ore detector");
        double seconds = System.Math.Clamp(p.Num("seconds", 60), 5, 3600);
        bool fresh = !_adHocScans.ContainsKey(d.Id) && !_missions.Values.Any(m => m.Active && m.DroneId == d.Id);
        d.SetOreScanning(true);
        _adHocScans[d.Id] = (d, game.World.Time + seconds);
        var s = d.Read();
        var deposits = d.DetectedOre().Select(o => new { o.Ore, o.MaterialId, o.Center, o.Size, distance = V3.Distance(s.Position, o.Center) }).OrderBy(o => o.distance).ToList();
        return new
        {
            grid = s.Name,
            scanning_until = game.World.Time + seconds,
            note = fresh ? "scanning just started: detections arrive over the next seconds, ask again shortly" : null,
            detectors,
            count = deposits.Count,
            deposits,
        };
    }

    private void ExpireScans(double now)
    {
        foreach (var (id, (drone, until)) in _adHocScans.ToList())
        {
            if (now < until)
                continue;
            _adHocScans.Remove(id);
            if (!_missions.Values.Any(m => m.Active && m.DroneId == id) && drone.Exists)
                drone.SetOreScanning(false);
        }
    }

    private object DroneStop(Params p, IGameApi game)
    {
        var d = ResolveDrone(p, game);
        var stopped = new List<string>();
        foreach (var m in _missions.Values.Where(m => m.Active && m.DroneId == d.Id))
        {
            m.Abort(false, "stopped by request");
            stopped.Add(m.Id);
        }
        d.Release();
        return new { stopped = true, missions = stopped };
    }

    /// <summary>
    /// The plans shown on the holo tables by mission.check, one per drone (keyed by drone id, in the order proposed):
    /// <c>mission.start {"proposed": true}</c> flies them.
    /// </summary>
    private readonly List<KeyValuePair<string, MissionSpec>> _proposed = [];

    private void SetProposed(string droneId, MissionSpec? spec)
    {
        int i = _proposed.FindIndex(kv => kv.Key == droneId);
        if (spec is null)
        {
            if (i >= 0)
                _proposed.RemoveAt(i);
        }
        else if (i >= 0)
        {
            _proposed[i] = new(droneId, spec);
        }
        else
        {
            _proposed.Add(new(droneId, spec));
        }
    }

    private static MissionSpec ParseSpec(Params p)
    {
        var raw = p.Raw("spec") ?? throw new LinkException("missing param \"spec\" (the mission JSON)");
        var errors = new List<string>();
        MissionSpec? spec = raw.ValueKind == JsonValueKind.String
            ? MissionSpec.Parse(raw.GetString()!, out errors)
            : MissionSpec.Parse(raw, errors);
        if (spec is null)
            throw new LinkException("invalid mission:\n  " + string.Join("\n  ", errors));
        return spec;
    }

    private object MissionCheckRequest(Params p, IGameApi game)
    {
        var raw = p.Raw("spec") ?? throw new LinkException("missing param \"spec\" (the mission JSON)");
        var errors = new List<string>();
        MissionSpec? spec = raw.ValueKind == JsonValueKind.String ? MissionSpec.Parse(raw.GetString()!, out errors) : MissionSpec.Parse(raw, errors);
        if (spec is null)
            return new MissionCheckReport { Ok = false, Errors = errors, Warnings = [] };
        var drone = game.Drone(spec.Drone, out var err);
        if (drone is null)
            return new MissionCheckReport { Ok = false, Errors = [err ?? $"drone \"{spec.Drone}\" not found"], Warnings = [] };
        RefreshKnowledge(game, game.HoloTables(Holo.Attached));
        var report = MissionCheck.Run(spec, drone, Known(game), Knowledge);
        if (_missions.Values.FirstOrDefault(m => m.Active && m.DroneId == drone.Id) is { } busy)
            report = report with { Ok = false, Errors = [.. report.Errors, $"{report.Drone} is already flying mission {busy.Id}"] };
        // The plan goes up on the holo tables until it is started, cleared or replaced.
        if (p.Bool("preview", true))
        {
            Holo.Propose(spec, report, game.World.Time);
            SetProposed(drone.Id, report.Ok ? spec : null);
        }
        return report;
    }

    private object MissionStart(Params p, IGameApi game)
    {
        if (!p.Bool("proposed", false))
            return StartMission(ParseSpec(p), game, p.Bool("skip_check", false));
        // The proposed plans: all of them (several ships planned for the same go), or one drone's.
        var r = StartProposed(p.OptStr("drone"), game, "the go");
        if (r.Started.Count == 0)
            throw new LinkException(string.Join("\n", r.Errors));
        return new { missions = r.Started, errors = r.Errors };
    }

    private MissionStatus StartMission(MissionSpec spec, IGameApi game, bool skipCheck)
    {
        var drone = game.Drone(spec.Drone, out var err) ?? throw new LinkException(err ?? $"drone \"{spec.Drone}\" not found");
        if (_missions.Values.FirstOrDefault(m => m.Active && m.DroneId == drone.Id) is { } busy)
            throw new LinkException($"that drone is already flying mission {busy.Id} (abort it first)");
        bool skip = skipCheck;
        MissionCheckReport? report = null;
        RefreshKnowledge(game, game.HoloTables(Holo.Attached));
        try
        {
            report = MissionCheck.Run(spec, drone, Known(game), Knowledge);
        }
        catch (Exception e) when (skip)
        {
            _log($"mission check (skipped): {e.Message}");
        }
        if (!skip && report is { Ok: false })
            throw new LinkException("mission check failed:\n  " + string.Join("\n  ", report.Errors));
        string id = $"m{++_missionCounter}";
        if (report?.Geometry is { } geo)
            _plans[id] = geo;
        Holo.OnMissionStarted(drone.Id);
        SetProposed(drone.Id, null);
        var runner = new MissionRunner(id, spec, drone, Known(game));
        runner.EventLogged += (r, e) => AddEvent(r.Id, e.Level, e.Message);
        runner.FindAdded += (r, f) => AddEvent(r.Id, EventLevel.Info, $"ore: {f.Ore} at {f.Center}", f);
        _missions[id] = runner;
        _missionOrder.Add(id);
        Prune();
        runner.Tick(); // resolve home and start right away, so the answer says whether it took off
        return runner.Status();
    }

    /// <summary>What Vesper knows of the world: the holo tables scan, antennas broadcast (see <see cref="Knowledge"/>).</summary>
    public Knowledge Knowledge { get; } = new();
    private long _knowledgeTick = long.MinValue;

    /// <summary>The world as Vesper knows it: missions plan and fly round only this.</summary>
    private IWorld Known(IGameApi game) => new KnownWorld(game.World, Knowledge);

    private void RefreshKnowledge(IGameApi game, IReadOnlyList<HoloTableInfo> tables)
    {
        var info = game.Info();
        var own = tables.Select(t => t.GridId).Concat(_missions.Values.Where(m => m.Active).Select(m => m.DroneId)).ToList();
        if (info.PlayerGridId is { } pg)
            own.Add(pg);
        IReadOnlyList<Broadcaster> antennas;
        try
        {
            antennas = game.Antennas();
        }
        catch (Exception e)
        {
            _log($"antennas: {e.Message}");
            antennas = [];
        }
        Knowledge.Update(game.World, tables.Select(t => new Scanner(t.Top, $"the holo table on {t.GridName}", t.GridId)).ToList(),
            info.PlayerPosition is { } pp ? [pp] : [], antennas, own);
        _knowledgeTick = _ticks;
    }

    /// <summary>Knowledge at most half a second old (requests between the hologram's 2 s lookups).</summary>
    private void FreshKnowledge(IGameApi game)
    {
        if (_knowledgeTick == long.MinValue || _ticks - _knowledgeTick > 30)
            RefreshKnowledge(game, game.HoloTables(Holo.Attached));
    }

    private void Prune()
    {
        // Keep the 20 most recent finished missions for status/finds queries.
        var finished = _missionOrder.Where(id => !_missions[id].Active).ToList();
        foreach (var id in finished.Take(System.Math.Max(0, finished.Count - 20)))
        {
            _missions.Remove(id);
            _missionOrder.Remove(id);
            _plans.Remove(id);
        }
    }

    private MissionRunner Mission(Params p)
    {
        string? id = p.OptStr("id");
        if (id is null)
        {
            return _missionOrder.Select(x => _missions[x]).LastOrDefault(m => m.Active)
                   ?? (_missionOrder.Count > 0 ? _missions[_missionOrder[^1]] : throw new LinkException("no missions yet"));
        }
        return _missions.TryGetValue(id, out var m) ? m : throw new LinkException($"no mission \"{id}\"");
    }

    private object MissionStatusRequest(Params p)
    {
        if (p.Has("id"))
            return Mission(p).Status();
        return new { missions = _missionOrder.Select(id => _missions[id].Status()).Reverse().ToList() };
    }

    private object MissionAbort(Params p)
    {
        var m = Mission(p);
        if (!m.Active)
            throw new LinkException($"mission {m.Id} is not running ({m.State.ToString().ToLowerInvariant()})");
        m.Abort(p.Bool("return_home", false), p.OptStr("reason") ?? "aborted by request");
        return m.Status();
    }

    private object MissionResume(Params p)
    {
        string? id = p.OptStr("id");
        var m = id is null
            ? _missionOrder.Select(x => _missions[x]).LastOrDefault(x => x.State == MissionState.Paused) ?? throw new LinkException("no paused mission")
            : Mission(p);
        if (m.Resume() is { } why)
            throw new LinkException(why);
        return m.Status();
    }

    private object MissionEvents(Params p)
    {
        var m = Mission(p);
        long since = (long)p.Num("since", 0);
        var events = m.EventsSince(since).TakeLast((int)p.Num("limit", 200)).ToList();
        return new { id = m.Id, state = m.State, events };
    }

    private object MissionFinds(Params p)
    {
        var m = Mission(p);
        return new { id = m.Id, state = m.State, count = m.Ledger.Finds.Count, ores = m.Ledger.Summary(), finds = m.Ledger.Finds };
    }

    // ------------------------------------------------------------------ holo tables

    private object HoloClear(Params p, IGameApi game)
    {
        string? drone = null;
        if (p.OptStr("drone") is { } name)
            drone = (game.Drone(name, out var err) ?? throw new LinkException(err ?? $"drone \"{name}\" not found")).Id;
        int n = Holo.ClearProposals(drone);
        if (drone is null)
            _proposed.Clear();
        else
            SetProposed(drone, null);
        if (drone is null && p.Bool("focus", true))
            Holo.Focus = null;
        return new { cleared = n > 0, count = n };
    }

    private object HoloStyleRequest(Params p)
    {
        var s = p.Bool("reset", false) ? new HoloStyle() : Holo.Style;
        s = s with
        {
            Width = System.Math.Clamp(p.Num("width", s.Width), 0.05, 20),
            Opacity = System.Math.Clamp(p.Num("opacity", s.Opacity), 0, 1),
            Flicker = System.Math.Clamp(p.Num("flicker", s.Flicker), 0, 1),
            LabelScale = System.Math.Clamp(p.Num("label_scale", s.LabelScale), 0.05, 20),
            Labels = p.Bool("labels", s.Labels),
            Scan = p.Bool("scan", s.Scan),
            ScanPeriod = System.Math.Clamp(p.Num("scan_period", s.ScanPeriod), 0.5, 60),
            Radius = System.Math.Clamp(p.Num("radius", s.Radius), 0, 10),
            Height = System.Math.Clamp(p.Num("height", s.Height), 0, 10),
            XRay = p.Bool("xray", s.XRay),
        };
        Holo.Style = s;
        return s;
    }

    /// <summary>
    /// Makes a block a holo table for this session: the nearest Table to the player by default, or the nearest block
    /// whose name contains <c>block</c>. Naming a block "Holo Table" does the same and survives a reload.
    /// </summary>
    private object HoloAttach(Params p, IGameApi game)
    {
        V3 near = p.Vec("near") ?? game.Info().PlayerPosition ?? throw new LinkException("no player position: give \"near\"");
        double radius = p.Num("radius", 15);
        string? name = p.OptStr("block");
        var blocks = game.BlocksNear(near, radius);
        // Default: the nearest Table, else the nearest LCD panel (the hologram then stands on top of the screen).
        var pick = name is null
            ? blocks.FirstOrDefault(b => b.IsTable) ?? blocks.FirstOrDefault(b => Names.Contains(b.Type, "LCD"))
            : blocks.FirstOrDefault(b => b.Id == name || Names.Same(b.Name, name)) ?? blocks.FirstOrDefault(b => Names.Contains(b.Name, name) || Names.Contains(b.Type, name));
        if (pick is null)
            throw new LinkException(name is null
                ? $"no Table or LCD within {radius:0} m (build one, or give \"block\": a block name)"
                : $"no block like \"{name}\" within {radius:0} m");
        Holo.Attach(pick.Id);
        return new { attached = pick, note = "a holo table until the world is reloaded; name a block \"Holo Table\" to keep one" };
    }

    private static object BlocksNear(Params p, IGameApi game)
    {
        V3 near = p.Vec("near") ?? game.Info().PlayerPosition ?? throw new LinkException("no player position: give \"near\"");
        var blocks = game.BlocksNear(near, System.Math.Clamp(p.Num("radius", 10), 0.5, 200)).Take((int)p.Num("limit", 40)).ToList();
        return new { near, count = blocks.Count, blocks };
    }

    private object HoloDetach(Params p)
    {
        string? id = p.OptStr("block");
        var ids = id is null ? Holo.Attached.ToList() : [id];
        int n = ids.Count(Holo.Detach);
        return new { detached = n };
    }

    /// <summary>Point the holo tables at something: an asteroid or grid by name, a position, or "auto".</summary>
    private object HoloFocusRequest(Params p, IGameApi game)
    {
        string? target = p.OptStr("target");
        V3? at = p.Vec("position");
        if (at is null && target is not null && (Names.Same(target, "range") || Names.Same(target, "scan range") || Names.Same(target, "scan")))
        {
            var table = Holo.Tables.FirstOrDefault() ?? throw new LinkException("no holo table found");
            Holo.Focus = Holo.RangeFocus(table);
            return Holo.Focus;
        }
        if (at is null && (target is null || string.Equals(target, "auto", StringComparison.OrdinalIgnoreCase)))
        {
            Holo.Focus = null;
            return new { focus = "auto" };
        }
        string label;
        V3 center;
        double size;
        if (at is { } pos)
        {
            center = pos;
            size = 0;
            label = target ?? pos.ToString();
        }
        else
        {
            V3 near = game.Info().PlayerPosition ?? V3.Zero;
            var body = game.World.Obstacles(near, 1e7, null)
                .Where(o => o.Kind != ObstacleKind.Grid && (o.Id == target || Names.Same(o.Name, target) || Names.Contains(o.Name, target)))
                .OrderBy(o => V3.Distance(near, o.Center)).FirstOrDefault();
            if (body is not null)
            {
                center = body.Center;
                size = body.Radius;
                label = body.Name ?? body.Id;
            }
            else
            {
                var d = game.Drone(target!, out var err) ?? throw new LinkException(err ?? $"nothing named \"{target}\" (see asteroids.list, grids.list)");
                var st = d.Read();
                center = st.Position;
                size = st.Radius;
                label = st.Name;
            }
        }
        double radius = p.Num("radius", System.Math.Max(HoloComposer.MinRange, size * 2.5));
        Holo.Focus = new HoloFocus(center, HoloComposer.Nice(radius), label);
        return Holo.Focus;
    }

    // ------------------------------------------------------------------ events (any thread)

    public sealed record LinkEvent(long Seq, DateTime Utc, string? Mission, EventLevel Level, string Message, object? Data = null);

    private void AddEvent(string? mission, EventLevel level, string message, object? data = null)
    {
        lock (_eventLock)
        {
            _events.Add(new LinkEvent(++_eventSeq, DateTime.UtcNow, mission, level, message, data));
            if (_events.Count > 2000)
                _events.RemoveRange(0, 500);
            Monitor.PulseAll(_eventLock);
        }
    }

    /// <summary>Long poll: events after <c>since</c>, waiting up to <c>timeout</c> seconds for the first one.</summary>
    private async Task<object> WaitEvents(Params p, CancellationToken ct)
    {
        long since = (long)p.Num("since", -1);
        double timeout = System.Math.Clamp(p.Num("timeout", 20), 0, 120);
        var until = DateTime.UtcNow.AddSeconds(timeout);
        while (true)
        {
            lock (_eventLock)
            {
                if (since < 0)
                    since = _eventSeq; // start from now
                var fresh = _events.Where(e => e.Seq > since).ToList();
                if (fresh.Count > 0 || DateTime.UtcNow >= until)
                    return new { last = fresh.Count > 0 ? fresh[^1].Seq : since, events = fresh };
            }
            await Task.Delay(100, ct).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------ status

    public sealed record StatusSnapshot
    {
        public int Protocol { get; init; } = Link.Protocol.Version;
        public required string Version { get; init; }
        public int Pid { get; init; }
        public DateTime Updated { get; init; } = DateTime.UtcNow;
        public bool WorldLoaded { get; init; }
        public string? World { get; init; }
        public long Ticks { get; init; }
        public IReadOnlyDictionary<string, string>? Bindings { get; init; }
        public IReadOnlyList<MissionStatus> Missions { get; init; } = [];
    }

    private object Status()
    {
        var s = _snapshot;
        return new
        {
            s.Protocol, s.Version, s.Pid, s.WorldLoaded, s.World,
            Simulating = _lastTickUtc > DateTime.UtcNow.AddSeconds(-2),
            Ticks = _ticks,
            s.Bindings, s.Missions,
            Perf = Perf.Snapshot(),
            Pace = Perf.PaceSnapshot(),
            Gc = Perf.LastGc,
            Features = Features.Snapshot(),
        };
    }

    private void UpdateSnapshot(IGameApi game, bool loaded)
    {
        WorldInfo? info = null;
        try
        {
            info = loaded ? game.Info() : null;
        }
        catch (Exception e)
        {
            _log($"world.info: {e.Message}");
        }
        _snapshot = new StatusSnapshot
        {
            Version = _version,
            Pid = Environment.ProcessId,
            WorldLoaded = loaded,
            World = info?.Name,
            Ticks = _ticks,
            Bindings = game.Diagnostics,
            Missions = _missionOrder.Select(id => _missions[id].Status()).Reverse().Take(10).ToList(),
        };
        WriteStatusFile();
    }

    private void WriteStatusFile()
    {
        if (_statusFile is null || !_statusWrite.IsCompleted)
            return;
        var snap = _snapshot;
        _statusWrite = Task.Run(() =>
        {
            try
            {
                string json = JsonSerializer.Serialize(snap, Link.Protocol.Json);
                string tmp = _statusFile + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, _statusFile, true);
            }
            catch (Exception e)
            {
                try
                {
                    _log($"status file: {e.Message}");
                }
                catch (Exception)
                {
                    // a throw here would fault a task nobody awaits: fatal in the game
                }
            }
        });
    }

    public void Dispose()
    {
        FailQueued("the link is shutting down");
        try
        {
            if (_statusFile is not null)
                File.Delete(_statusFile);
        }
        catch
        {
            // not important
        }
    }

    private sealed class Pending(string method, Params p)
    {
        public const int Waiting = 0, Running = 1, Cancelled = 2;
        public int State;
        public string Method { get; } = method;
        public Params Params { get; } = p;
        public TaskCompletionSource<object?> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
