using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Vesper.Companion.Brains;
using Vesper.Companion.Hud;
using Vesper.Companion.Input;
using Vesper.Companion.Jobs;
using Vesper.Companion.Link;
using Vesper.Companion.Processes;
using Vesper.Companion.Speech;

namespace Vesper.Companion;

/// <summary>What a host gives her when it starts her.</summary>
public sealed class CompanionOptions
{
    /// <summary>Her settings (she changes the live ones as the player asks, and saves them).</summary>
    public required Config Config { get; init; }

    /// <summary>How she reaches Vesper Link: in-process in the game, the pipe in <c>vesper companion run</c>.</summary>
    public required ILink Link { get; init; }

    /// <summary>Microphone, speech to text and her voice; null: text only.</summary>
    public IVoiceFactory? Voice { get; init; }

    /// <summary>Her voice (needs <see cref="Voice"/>; the settings may still say "off").</summary>
    public bool UseVoice { get; init; } = true;

    /// <summary>Push-to-talk speech (needs <see cref="Voice"/>).</summary>
    public bool UseMicrophone { get; init; } = true;

    /// <summary>The push-to-talk, HUD and chat keys (GetAsyncKeyState, the chat line's keyboard hook).</summary>
    public bool UseKeys { get; init; } = true;

    /// <summary>Typed lines from this process's standard input (a terminal host only).</summary>
    public bool ReadConsole { get; init; }

    /// <summary>Settings, the log, typed lines from the settings page, job transcripts.</summary>
    public string DataDir { get; init; } = CompanionPaths.DefaultDataDir();

    /// <summary>Where background jobs run and how they call the vesper CLI.</summary>
    public required JobCli Jobs { get; init; }

    /// <summary>Every conversation and system line as she writes it to companion.log.jsonl: (who, text), who being
    /// you, vesper, job, tool, system or error. Called on her thread; keep it quick.</summary>
    public Action<string, string>? Log { get; init; }

    /// <summary>Where endpoint keys are read (default: the Windows Credential Manager, service se2-vesper).</summary>
    public ICredentialStore? Credentials { get; init; }

    /// <summary>Claim companion.pid (one companion at a time); <see cref="Companion.Start"/> then throws
    /// <see cref="AlreadyRunningException"/> when another one runs.</summary>
    public bool ClaimInstance { get; init; }

    /// <summary>Opens her settings page in the browser (the typed /settings); false when there is none. Called off
    /// her thread.</summary>
    public Func<bool>? OpenSettings { get; init; }

    /// <summary>When neither chat backend can run, stay up anyway (HUD, models, keys, the settings page) and answer
    /// every line with how to set her up (<see cref="UnavailableBrain"/>), instead of stopping with
    /// <see cref="BrainUnavailableException"/>. The game's host does: the player fixes it on the settings page.</summary>
    public bool KeepRunningWithoutBrain { get; init; }

    /// <summary>The endpoint a key in the environment (VESPER_API_KEY) is for; null: the settings' api_base now.
    /// A host that restarts her with changed settings keeps the one it started with (<see cref="Config.ApiKey"/>).</summary>
    public string? EnvKeyBase { get; init; }

    /// <summary>Tests: a chat backend instead of the one the settings pick.</summary>
    internal IBrain? Brain { get; init; }

    /// <summary>Makes the chat line: given where its events go (edit, submit, cancel, lost; any thread) and the key that
    /// closes it. Default: a <see cref="TypeCapture"/> (a keyboard hook, for a host outside the game); the game plugin
    /// gives one on the game's own input.</summary>
    public Func<Action<string, string>, int?, ITypingLine>? ChatLine { get; init; }

    /// <summary>Whether her keys count now (default: always). The game plugin: only while the game's window is in
    /// front, as the game's own keys.</summary>
    public Func<bool>? KeysActive { get; init; }
}

/// <summary>
/// Vesper herself: keys -> microphone -> speech to text -> her chat -> voice and HUD,
/// and background jobs. A host creates her with <see cref="CompanionOptions"/> and calls <see cref="Start"/>, which
/// returns at once: she runs on a thread of her own (<see cref="AsyncLoop"/>) and never on the caller's.
/// <see cref="StopAsync"/> (or Dispose) shuts her down and ends every process she started.
/// </summary>
public sealed class Companion : IAsyncDisposable, IDisposable
{
    public const string DefaultVoice = "af_heart";

    readonly CompanionOptions _o;
    readonly ILink _link;
    readonly Channel<(string Kind, object? Val)> _inputs = Channel.CreateUnbounded<(string, object?)>();
    readonly AsyncLoop _loop;
    readonly ChildProcesses _children = new();
    readonly CancellationTokenSource _stop = new();
    readonly StreamWriter _log;
    readonly object _logGate = new();
    readonly Dictionary<string, (ModelStage Stage, string Note, ModelProgress Last)> _progress = [];
    IBrain? _brain;
    Task? _main;
    CompanionInstance? _instance;
    KeyWatcher? _keys;
    IMicrophone? _mic;
    ITranscriber? _stt;
    (double At, string Text) _snapCache = (0, "");
    string _pending = "";
    bool _muted; // the skip key: nothing more of this reply is spoken
    bool _spoke; // some of this reply went to the voice (the first clause goes early)
    ITypingLine? _typing; // the open chat line
    double _typingClosed;
    DateTime? _cfgMtime;
    long _inboxAt;
    bool _graceful;
    int _disposed;

    public Companion(CompanionOptions options)
    {
        _o = options;
        Cfg = options.Config;
        _link = options.Link;
        Paths = new CompanionPaths(options.DataDir);
        Directory.CreateDirectory(Paths.DataDir);
        _loop = new AsyncLoop("vesper", e => Report("system", $"internal error: {ErrorNames.Of(e)}: {e.Message}"));
        Hud = new HudLink(new HudState
        {
            PttKey = string.Join("/", Cfg.Ptt), ReadKey = string.Join("/", Cfg.Read),
            SkipKey = string.Join("/", Cfg.Skip), ChatKey = string.Join("/", Cfg.Chat),
        }, _link, f => _loop.InvokeAsync(() => Task.FromResult(f())));
        Jobs = new JobManager(Cfg, options.Jobs, Paths.JobsDir, JobsChanged, JobFinishedAsync, _children,
            e => Report("system", $"job error: {ErrorNames.Of(e)}: {e.Message}"), () => Config.ClaudeKey(options.Credentials));
        Hud.State.JobsFn = () => Jobs.Recent().Select(j => j.View()).ToList();
        var fs = new FileStream(Paths.LogFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        _log = new StreamWriter(fs, new UTF8Encoding(false)) { NewLine = Environment.NewLine };
    }

    public Config Cfg { get; }
    public CompanionPaths Paths { get; }
    public HudLink Hud { get; }
    public JobManager Jobs { get; }

    /// <summary>Her voice once it is loaded (null: text only, or still loading).</summary>
    public ISpeaker? Speaker { get; internal set; }

    /// <summary>Who she talks through, once she has started ("" before).</summary>
    public string BrainLabel => _brain?.Label ?? "";

    /// <summary>Ends when she stops: faults with <see cref="BrainUnavailableException"/> when neither chat backend
    /// can run (the message says what to do), or with what else stopped her.</summary>
    public Task Completion => _main ?? Task.CompletedTask;

    internal ChannelReader<(string Kind, object? Val)> Inputs => _inputs.Reader;

    /// <summary>Her chat backend (tests set one to drive turns without starting her).</summary>
    internal IBrain? Brain
    {
        get => _brain;
        set => _brain = value;
    }

    // ------------------------------------------------------------------ hosting

    /// <summary>Starts her and returns at once.</summary>
    public void Start() => Begin(untilIdle: false);

    /// <summary>One exchange without a microphone (<c>vesper companion ask</c>): she answers
    /// <paramref name="text"/>, waits for any job it starts and her answer about it, then stops
    /// (<see cref="Completion"/>).</summary>
    public void StartAsk(string text)
    {
        _inputs.Writer.TryWrite(("text", text));
        _inputs.Writer.TryWrite(("eof", null));
        Begin(untilIdle: true);
    }

    void Begin(bool untilIdle)
    {
        if (_main is not null) throw new InvalidOperationException("Vesper is already started");
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (_o.ClaimInstance) _instance = CompanionInstance.Claim(Paths.PidFile);
        // observed from the start: a host that stops waiting for her (StopAsync's bounded wait) must not leave a
        // fault of hers unobserved, which ends the game; awaiting Completion still sees it
        _main = _loop.Start(() => MainAsync(untilIdle)).Observe();
    }

    /// <summary>Tests: a key press or release, as the key watcher reports it.</summary>
    internal void Key(string name, bool down) => _inputs.Writer.TryWrite(("key", (name, down)));

    /// <summary>A line typed to her (a settings page, a terminal): like the chat line, / commands included.</summary>
    public void Send(string text) => _inputs.Writer.TryWrite(("typed", ("submit", text)));

    /// <summary>Changes live settings (voice_volume, voice_rate, voice_muted, hud_linger_s, paused) now and keeps them
    /// in companion.json; returns what changed.</summary>
    public Task<JsonObject> ChangeSettingsAsync(JsonObject changes) =>
        _loop.InvokeAsync(() => Task.FromResult(ApplySettings(changes)));

    /// <summary>A system line in her log and on the settings page, from any thread (a host's or the voice's news).</summary>
    public void Note(string text) => Report("system", text);

    /// <summary>Her thread is still alive (it ends a moment after she stops).</summary>
    public bool LoopAlive => _loop.Alive;

    /// <summary>Stops her: the conversation, the voice, the keys, every job and the Claude Code session (their whole
    /// process trees), and takes the HUD down. Waits up to <paramref name="wait"/> (default 10 s) for her to wind
    /// down; whatever she started is ended either way.</summary>
    public async Task StopAsync(TimeSpan? wait = null)
    {
        _stop.Cancel();
        if (_main is { } main)
        {
            try
            {
                await main.WaitAsync(wait ?? TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // stopped, one way or another
            }
        }
        Release();
    }

    void Release()
    {
        _children.Dispose(); // whatever is still running ends here
        Interlocked.Exchange(ref _instance, null)?.Dispose();
        lock (_logGate)
        {
            try
            {
                _log.Dispose();
            }
            catch (Exception)
            {
                // already closed
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await StopAsync().ConfigureAwait(false);
    }

    /// <summary>Stops her (waits up to about 10 s; never on her own thread).</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_loop.OnLoop)
        {
            _stop.Cancel();
            return;
        }
        try
        {
            StopAsync().Observe().Wait(TimeSpan.FromSeconds(12));
        }
        catch (Exception)
        {
            // stopped, one way or another
        }
    }

    // ------------------------------------------------------------------ output

    /// <summary>One line of the conversation (or a system line): the log file, the host's sink, the full-text panel.</summary>
    internal void SayLine(string who, string text)
    {
        lock (_logGate)
        {
            try
            {
                _log.WriteLine(PyJson.Dumps(new JsonObject { ["t"] = Py.Now(), ["who"] = who, ["text"] = text }));
                _log.Flush();
            }
            catch (Exception)
            {
                // the log is closed (stopping) or the disk is full: the conversation goes on
            }
        }
        try
        {
            _o.Log?.Invoke(who, text);
        }
        catch (Exception)
        {
            // the host's sink failing is not her problem
        }
        if (who is "you" or "vesper" or "job" && text.Length > 0)
        {
            var t = Hud.State.Transcript;
            t.Add(new TranscriptLine(who, text));
            if (t.Count > HudState.TranscriptKeep) t.RemoveRange(0, t.Count - HudState.TranscriptKeep);
            Hud.Touch();
        }
    }

    void Report(string who, string text)
    {
        if (_loop.OnLoop || !_loop.Running) SayLine(who, text);
        else _loop.Run(() => SayLine(who, text));
    }

    internal void Set(string? mode = null, string? heard = null, string? reply = null, string? note = null,
        double? level = null, bool? pinned = null, bool? full = null, double? linger = null)
    {
        var s = Hud.State;
        if (mode is not null) s.Mode = mode;
        if (heard is not null) s.Heard = heard;
        if (reply is not null) s.Reply = reply;
        if (note is not null) s.Note = note;
        if (level is { } l) s.Level = l;
        if (pinned is { } p) s.Pinned = p;
        if (full is { } f) s.Full = f;
        Hud.Touch(linger ?? Cfg.HudLingerS);
    }

    void JobsChanged()
    {
        Hud.State.Jobs = Jobs.Recent().Select(j => j.View()).ToList();
        Hud.Touch(Cfg.HudLingerS);
    }

    async Task JobFinishedAsync(Job job)
    {
        SayLine("job", $"#{job.Id} {job.Label}: {job.State} after {Py.F(job.Elapsed)} s: {job.Report}");
        await _inputs.Writer.WriteAsync(("event", $"[job #{job.Id} \"{job.Label}\" {job.State} after {Py.F(job.Elapsed)} s] " +
                                                  $"Report from the worker:\n{job.Report}"));
    }

    // ------------------------------------------------------------------ what she sees

    /// <summary>The live snapshot that goes with every turn (cached 1.5 s).</summary>
    internal async Task<string> SnapshotAsync(CancellationToken ct = default)
    {
        if (Py.Now() - _snapCache.At < 1.5) return _snapCache.Text;
        var lines = new List<string>();
        try
        {
            // one game tick for all of them, not one after another
            var tw = _link.CallMethodAsync("world.info", 2.5, ct);
            var tm = _link.CallMethodAsync("mission.status", 2.5, ct);
            var th = _link.CallMethodAsync("holo.status", 2.5, ct);
            var ta = _link.CallMethodAsync("asteroids.list", 2.5, ct, ("radius", 1_000_000), ("limit", 3));
            await Task.WhenAll(tw, tm, th, ta);
            var (w, mst, h, a) = (tw.Result, tm.Result, th.Result, ta.Result);
            var pos = JsonNodeExt.Vec(w.Get("player_position")) ?? [];
            lines.Add($"game: world {Py.Repr(w.Get("name"))} loaded, game time {Py.F(w.GetNum("time"))} s, player at "
                      + "[" + string.Join(", ", pos.Select(x => Py.Round(x).ToString(System.Globalization.CultureInfo.InvariantCulture))) + "]"
                      + (Py.Truthy(w.Get("player_grid_name")) ? $", aboard {Py.Repr(w.Get("player_grid_name"))}" : ", on foot"));
            var ms = mst.Items("missions").ToList();
            var active = ms.Where(m => Py.Truthy(m.Get("active"))).Select(m => (JsonNode?)Situation.CompactMission(m)).ToArray();
            var last = ms.Where(m => !Py.Truthy(m.Get("active"))).Select(m => (JsonNode?)Situation.CompactMission(m)).TakeLast(2).ToArray();
            lines.Add("missions flying: " + (active.Length > 0 ? PyJson.Dumps(new JsonArray(active)) : "none"));
            if (last.Length > 0) lines.Add("recent missions: " + PyJson.Dumps(new JsonArray(last)));
            var tables = h.Items("tables").Select(t => Py.Repr(t.Get("name"))).ToList();
            lines.Add("holo tables: " + (tables.Count > 0 ? string.Join(", ", tables)
                : "NONE (plans cannot be shown: see 'Before planning a flight')"));
            lines.Add(Situation.Knowing(w, h, a));
            var props = h.Items("proposals").Select(p =>
            {
                var o = new JsonObject();
                foreach (var k in new[] { "name", "drone", "ok", "distance", "seconds" })
                    if (p is JsonObject po && po.TryGetPropertyValue(k, out var v)) o[k] = v?.DeepClone();
                return (JsonNode?)o;
            }).ToArray();
            lines.Add("holo table proposals (one per ship, go flies them all; distance in metres): " + (props.Length > 0 ? PyJson.Dumps(new JsonArray(props)) : "none"));
            lines.Add($"game top speed: {Py.F(w.GetNum("max_speed", 300))} m/s");
        }
        catch (LinkException e)
        {
            lines.Add($"game: Vesper Link not answering ({e.Message})");
        }
        var js = Jobs.Recent(600).Select(j => j.View()).ToList();
        var st = Settings();
        lines.Add($"your voice: volume {Py.Str(st["volume_percent"])}%, speed {Py.SignedF(Py.Float(st["speed_percent"]))}%"
                  + (Cfg.VoiceMuted ? ", MUTED (HUD text only)" : "") + $"; HUD stays up {Py.F(Cfg.HudLingerS)} s");
        if (Jobs.Unavailable is { } noJobs)
            lines.Add($"background jobs: UNAVAILABLE here ({noJobs}): say so, never promise one");
        else lines.Add("background jobs: " + (js.Count > 0
            ? PyJson.Dumps(new JsonArray(js.Select(j => (JsonNode?)new JsonObject
            {
                ["id"] = j["id"]!.DeepClone(), ["label"] = j["label"]!.DeepClone(), ["state"] = j["state"]!.DeepClone(),
                ["activity"] = j["activity"]!.DeepClone(), ["elapsed"] = j["elapsed"]!.DeepClone(),
            }).ToArray()))
            : "none"));
        var s = string.Join("\n", lines);
        _snapCache = (Py.Now(), s);
        return s;
    }

    // ------------------------------------------------------------------ her tools

    /// <summary>Her tools, each run on her thread.</summary>
    internal Dictionary<string, ToolFn> Tools()
    {
        ToolFn OnLoop(Func<JsonObject, CancellationToken, Task<JsonNode?>> f) =>
            (args, ct) => _loop.InvokeAsync(() => f(args, ct));
        static string Required(JsonObject a, string key) =>
            a.Str(key) ?? throw new ArgumentException($"{key} must not be null");
        return new Dictionary<string, ToolFn>
        {
            ["start_job"] = OnLoop(async (a, ct) => await StartJobAsync(Required(a, "label"), Required(a, "task"), a.Str("ship"), ct)),
            ["cancel_job"] = OnLoop(async (a, _) => new JsonObject { ["cancelled"] = await Jobs.CancelAsync((int)(a.Num("id") ?? throw new ArgumentException("id must not be null"))) }),
            ["stop_ship"] = OnLoop((a, ct) => StopShipAsync(a.Str("grid"), a.Flag("return_home") ?? false, ct)),
            ["go"] = OnLoop((a, ct) => GoAsync(a.Str("ship"), ct)),
            ["resume_mission"] = OnLoop(async (_, ct) => (JsonNode?)Situation.CompactMission(await _link.CallMethodAsync("mission.resume", 8, ct))),
            ["look"] = OnLoop((a, ct) => LookAsync(Required(a, "what"), a.Str("name"), ct)),
            ["holo_attach"] = OnLoop((a, ct) => HoloAttachAsync(a.Str("block"), ct)),
            ["voice_settings"] = OnLoop((a, _) => Task.FromResult<JsonNode?>(VoiceSettings(a.Num("volume"), a["speed"], a["muted"], a["hud_seconds"]))),
        };
    }

    internal async Task<JsonNode?> StartJobAsync(string label, string task, string? ship, CancellationToken ct = default)
    {
        if (Jobs.Unavailable is { } why) throw new InvalidOperationException($"background jobs are unavailable: {why}");
        var t0 = Py.Now();
        var sit = await Situation.DescribeAsync(_link, ct);
        var job = Jobs.Start(label, task, sit, t0, ship ?? "");
        SayLine("job", $"#{job.Id} {job.Label} started{(job.Ship.Length > 0 ? $" ({job.Ship})" : "")}: {task}");
        var o = new JsonObject { ["job"] = job.Id, ["label"] = job.Label };
        if (job.Ship.Length > 0) o["ship"] = job.Ship;
        o["state"] = "running";
        return o;
    }

    internal async Task<JsonNode?> StopShipAsync(string? grid, bool returnHome, CancellationToken ct = default)
    {
        if (!string.IsNullOrEmpty(grid) && !returnHome) return await _link.CallMethodAsync("drone.stop", 4, ct, ("grid", grid));
        var ms = (await _link.CallMethodAsync("mission.status", 4, ct)).Items("missions");
        var stopped = new JsonArray();
        foreach (var m in ms.ToList())
        {
            if (!Py.Truthy(m.Get("active"))) continue;
            if (!string.IsNullOrEmpty(grid)
                && !(m.Get("drone") is { } d ? Py.Str(d) : "").ToLowerInvariant().Contains(grid.ToLowerInvariant())) continue;
            var r = await _link.CallMethodAsync("mission.abort", 4, ct, ("id", m.Get("id")?.DeepClone()),
                ("return_home", returnHome ? true : null));
            stopped.Add(Situation.CompactMission(r));
        }
        return stopped.Count > 0 ? new JsonObject { ["stopped"] = stopped }
            : new JsonObject { ["stopped"] = new JsonArray(), ["note"] = "no mission was flying" };
    }

    /// <summary>Makes a holo table of the Table nearest the player, or of a named block, until the world reloads.
    /// Looks within 15 m first, then across a big ship (a pilot sits far from the table on a 100 m hull).</summary>
    internal async Task<JsonNode?> HoloAttachAsync(string? block, CancellationToken ct = default)
    {
        JsonNode? b = string.IsNullOrEmpty(block) ? null : block;
        try
        {
            return await _link.CallMethodAsync("holo.attach", 4, ct, ("block", b));
        }
        catch (LinkException e) when (e.Message.Contains("within"))
        {
            return await _link.CallMethodAsync("holo.attach", 4, ct, ("radius", 150), ("block", b?.DeepClone()));
        }
    }

    internal async Task<JsonNode?> GoAsync(string? ship = null, CancellationToken ct = default)
    {
        var r = await _link.CallMethodAsync("mission.start", 8, ct, ("proposed", true),
            ("drone", string.IsNullOrEmpty(ship) ? null : ship));
        var o = new JsonObject
        {
            ["started"] = new JsonArray(r.Items("missions").Select(m => (JsonNode?)Situation.CompactMission(m)).ToArray()),
        };
        if (Py.Truthy(r.Get("errors"))) o["not_started"] = r.Get("errors")!.DeepClone();
        return o;
    }

    internal async Task<JsonNode?> LookAsync(string what, string? name = null, CancellationToken ct = default)
    {
        static JsonObject Pick(JsonNode? x, params string[] keys)
        {
            var o = new JsonObject();
            foreach (var k in keys) o[k] = x.Get(k)?.DeepClone();
            return o;
        }
        switch (what)
        {
            case "world":
                return await _link.CallMethodAsync("world.info", 4, ct);
            case "grids":
            {
                var r = await _link.CallMethodAsync("grids.list", 4, ct, ("limit", 15));
                return new JsonObject
                {
                    ["known_grids"] = new JsonArray(r.Items("grids").Select(g =>
                        (JsonNode?)Pick(g, "name", "is_static", "distance", "blocks", "speed", "known_by")).ToArray()),
                    // without it a model reads 107 (metres) as "about 107 km"
                    ["units"] = "distance in metres from the player, speed in m/s",
                    ["note"] = "only what you know: stations, ships in a table's 20 km scan or " +
                               "broadcasting by antenna to the player or a table, your own",
                };
            }
            case "asteroids":
            {
                var r = await _link.CallMethodAsync("asteroids.list", 4, ct, ("radius", 1_000_000), ("limit", 8));
                return new JsonObject
                {
                    ["known_asteroids"] = new JsonArray(r.Items("asteroids").Select(x =>
                        (JsonNode?)Pick(x, "id", "name", "kind", "radius", "surface_distance", "known_by")).ToArray()),
                    ["scan"] = r.Get("scan")?.DeepClone(),
                    ["units"] = "radius and surface_distance in metres",
                    ["note"] = "only what you know (within 20 km of a holo table, or charted earlier); past that unknown, not empty",
                };
            }
            case "grid":
                return await _link.CallMethodAsync("grid.info", 4, ct, ("grid", name ?? ""));
            case "missions":
                return new JsonArray((await _link.CallMethodAsync("mission.status", 4, ct)).Items("missions")
                    .Select(m => (JsonNode?)Situation.CompactMission(m)).ToArray());
            case "events":
                return await _link.CallMethodAsync("mission.events", 4, ct);
            case "holo":
                return await _link.CallMethodAsync("holo.status", 4, ct);
            default:
                return new JsonObject { ["error"] = $"unknown {what}" };
        }
    }

    // ------------------------------------------------------------------ the conversation

    internal void OnText(string chunk)
    {
        Hud.State.Reply += chunk;
        var speak = Speaker is not null && !_muted && !Cfg.VoiceMuted && !Cfg.Paused;
        Hud.State.Mode = speak ? "speaking" : "idle";
        Hud.Touch(Cfg.HudLingerS);
        if (!speak) return;
        _pending += chunk;
        var (parts, rest) = SpeechSplit.Split(_pending, first: !_spoke);
        _pending = rest;
        foreach (var s in parts)
        {
            Speaker!.Say(s);
            _spoke = true;
        }
    }

    internal void OnTool(string name, JsonObject args)
    {
        var label = name switch
        {
            "start_job" => $"starting job: {(args["label"] is { } l ? Py.Str(l) : "")}",
            "stop_ship" => "stopping",
            "go" => "starting the plan",
            "look" => $"looking: {(args["what"] is { } w ? Py.Str(w) : "")}",
            "cancel_job" => "cancelling a job",
            "resume_mission" => "resuming",
            "holo_attach" => "setting up the holo table",
            "voice_settings" => "adjusting my voice",
            _ => name,
        };
        Set(note: label);
        SayLine("tool", $"{name} {PyJson.Dumps(args)}");
    }

    internal async Task ConverseAsync(string text, bool isEvent = false, CancellationToken ct = default)
    {
        if (!isEvent)
        {
            SayLine("you", text);
            Set(heard: text);
        }
        Set(mode: "thinking", reply: "", note: "");
        _pending = "";
        _muted = false;
        _spoke = false;
        try
        {
            var reply = await _brain!.TurnAsync(text,
                chunk => _loop.Run(() => OnText(chunk)),
                (name, args) => _loop.Run(() => OnTool(name, args)), ct);
            if (Speaker is not null && _pending.Trim().Length > 0 && !_muted && !Cfg.VoiceMuted) Speaker.Say(_pending);
            _pending = "";
            SayLine("vesper", reply);
            Set(reply: reply.Length > 0 ? reply : Hud.State.Reply);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            SayLine("error", $"{ErrorNames.Of(e)}: {e.Message}");
            Set(note: Py.Head($"brain error: {e.Message}", 120));
        }
        finally
        {
            if (!(Speaker?.Busy ?? false)) Set(mode: "idle");
        }
    }

    // ------------------------------------------------------------------ settings

    internal JsonObject Settings() => new()
    {
        ["volume_percent"] = (int)Py.Round(Cfg.VoiceVolume * 100),
        ["speed_percent"] = Config.RatePct(Cfg.VoiceRate),
        ["muted"] = Cfg.VoiceMuted,
        ["hud_seconds"] = Cfg.HudLingerS,
    };

    /// <summary>What she is doing now, for the settings page: who she talks through, the HUD's state, her voice,
    /// microphone and model downloads, the game link, jobs. Read on her thread.</summary>
    public Task<JsonObject> StatusAsync() => _loop.InvokeAsync(() => Task.FromResult(StatusNow()));

    JsonObject StatusNow()
    {
        var s = Hud.State;
        var models = new JsonArray();
        foreach (var (model, (stage, note, last)) in _progress)
        {
            models.Add(new JsonObject
            {
                ["model"] = model, ["stage"] = stage.ToString().ToLowerInvariant(), ["note"] = note,
                ["percent"] = stage == ModelStage.Download && last.Total > 0 ? (int)(last.Done * 100 / last.Total) : null,
            });
        }
        return new JsonObject
        {
            ["talks_through"] = _brain?.Label ?? "",
            ["not_set_up"] = _brain is UnavailableBrain u ? u.Why : null,
            ["mode"] = s.Mode, ["heard"] = s.Heard, ["reply"] = s.Reply, ["note"] = s.Note,
            ["paused"] = Cfg.Paused,
            ["voice"] = Speaker?.Voice,
            ["voice_wanted"] = _o.Voice is not null && _o.UseVoice && Cfg.Voice is not ("" or "off"),
            ["microphone"] = _mic?.Name,
            ["microphone_wanted"] = _o.Voice is not null && _o.UseMicrophone,
            ["speech_to_text"] = _stt is not null,
            ["models"] = models,
            ["hud_connected"] = Hud.Connected,
            ["hud_error"] = Hud.Error,
            ["jobs"] = new JsonArray(Jobs.Recent(600).Select(j => (JsonNode?)j.View()).ToArray()),
            ["jobs_unavailable"] = Jobs.Unavailable,
        };
    }

    /// <summary>Changes voice volume/speed/mute, HUD linger or the performance switch now, and keeps them in the
    /// settings file. Returns what changed. Throws <see cref="PyValueError"/> or <see cref="PyTypeError"/> for a value that is not a number.</summary>
    internal JsonObject ApplySettings(JsonObject changes, bool save = true)
    {
        var ch = new JsonObject();
        foreach (var (k, v) in Config.ClampLive(changes))
            if (PyJson.Dumps(Cfg.Live(k)) != PyJson.Dumps(v)) ch[k] = v?.DeepClone();
        foreach (var (k, v) in ch) Cfg.Set(k, v);
        if (Speaker is { } sp)
        {
            sp.Volume = (float)Cfg.VoiceVolume;
            if (ch.ContainsKey("voice_rate")) sp.SetRate(Cfg.VoiceRate);
            if (Py.Truthy(ch["voice_muted"]) || Py.Truthy(ch["paused"])) Skip();
        }
        if (ch.ContainsKey("paused"))
        {
            Hud.Paused = Cfg.Paused;
            if (Cfg.Paused && _mic is { Recording: true } mic)
            {
                mic.End(); // unheard; the HUD leaves "listening" with it
                Hud.State.Mode = "idle";
                Hud.State.Level = 0;
            }
            Hud.Touch();
        }
        if (ch.Count > 0 && save)
        {
            try
            {
                Config.SaveLive(ch, Paths.ConfigFile);
                _cfgMtime = File.GetLastWriteTimeUtc(Paths.ConfigFile);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                SayLine("system", $"settings not saved: {e.Message}");
            }
        }
        if (ch.Count > 0) SayLine("system", "settings: " + PyJson.Dumps(Settings()));
        return ch;
    }

    internal JsonObject VoiceSettings(double? volume = null, JsonNode? speed = null, JsonNode? muted = null, JsonNode? hudSeconds = null)
    {
        ApplySettings(new JsonObject
        {
            ["voice_volume"] = volume is { } v ? v / 100 : null,
            ["voice_rate"] = speed?.DeepClone(),
            ["voice_muted"] = muted?.DeepClone(),
            ["hud_linger_s"] = hudSeconds?.DeepClone(),
        });
        return Settings();
    }

    /// <summary>Everything of Vesper off or on at once (a performance test): her voice, HUD and keys here, the holo
    /// tables and the HUD in the game. The chat key stays, so /on can bring her back.</summary>
    internal async Task<string> SwitchAllAsync(bool on, CancellationToken ct = default)
    {
        ApplySettings(new JsonObject { ["paused"] = !on });
        string game;
        try
        {
            await _link.CallMethodAsync("link.features", 4, ct, ("holo", on), ("hud", on));
            game = "holo tables and HUD " + (on ? "on" : "off");
        }
        catch (LinkException e)
        {
            game = $"the game's part did not switch ({e.Message})";
        }
        return (on ? "Vesper on" : "Vesper off (type /on, or vesper perf on)") + $"; {game}";
    }

    /// <summary>Everything of Vesper off or on, as typing /off or /on does (the settings page's switch). Returns what
    /// switched.</summary>
    public Task<string> SwitchAsync(bool on) => _loop.InvokeAsync(async () =>
    {
        var note = await SwitchAllAsync(on, _stop.Token);
        SayLine("system", note);
        Set(note: note);
        return note;
    });

    /// <summary>A typed /command (settings without asking her). Returns what to show.</summary>
    internal string Command(string text)
    {
        var body = text[1..].Trim();
        var sp = body.IndexOf(' ');
        var name = (sp >= 0 ? body[..sp] : body).ToLowerInvariant();
        var arg = (sp >= 0 ? body[(sp + 1)..] : "").Trim().TrimEnd('%');
        try
        {
            if (name is "volume" or "vol" && arg.Length > 0) ApplySettings(new JsonObject { ["voice_volume"] = Py.Float(arg) / 100 });
            else if (name is "speed" or "rate" && arg.Length > 0) ApplySettings(new JsonObject { ["voice_rate"] = Py.Float(arg) });
            else if (name == "mute") ApplySettings(new JsonObject { ["voice_muted"] = true });
            else if (name == "unmute") ApplySettings(new JsonObject { ["voice_muted"] = false });
            else if (name is "hud" or "linger" && arg.Length > 0) ApplySettings(new JsonObject { ["hud_linger_s"] = Py.Float(arg) });
            else if (name is not ("settings" or "set")) return Prompts.CommandsHelp;
        }
        catch (Exception e) when (e is PyValueError or PyTypeError)
        {
            return Prompts.CommandsHelp;
        }
        var summary = $"volume {Py.Round(Cfg.VoiceVolume * 100)}%  \u00B7  speed {Py.SignedF(Config.RatePct(Cfg.VoiceRate))}%  \u00B7  "
                      + $"{(Cfg.VoiceMuted ? "muted" : "voice on")}  \u00B7  HUD {Py.F(Cfg.HudLingerS)} s";
        if (name == "settings" && _o.OpenSettings is { } open)
        {
            // the browser takes a moment to come up: never on her thread
            Task.Run(() =>
            {
                try
                {
                    if (!open()) Report("system", "the settings page is not running");
                }
                catch (Exception e)
                {
                    Report("system", $"could not open the settings page: {e.Message}");
                }
            }).Forget();
            summary += "  \u00B7  settings page opening in your browser";
        }
        return summary;
    }

    /// <summary>Picks up the settings page: settings it saved, lines typed in it.</summary>
    internal async Task WatchFilesAsync(CancellationToken ct)
    {
        var cp = Paths.ConfigFile;
        var ip = Paths.InboxFile;
        _cfgMtime = File.Exists(cp) ? File.GetLastWriteTimeUtc(cp) : null;
        _inboxAt = File.Exists(ip) ? new FileInfo(ip).Length : 0; // lines from before she started are old news
        while (true)
        {
            await Task.Delay(500, ct);
            try
            {
                if (File.Exists(cp))
                {
                    var m = File.GetLastWriteTimeUtc(cp);
                    if (m != _cfgMtime)
                    {
                        _cfgMtime = m;
                        if (PyJson.Parse(TextFiles.Read(cp)) is JsonObject raw)
                        {
                            var live = new JsonObject();
                            foreach (var k in Config.LiveSettings)
                                if (raw.TryGetPropertyValue(k, out var v)) live[k] = v?.DeepClone();
                            ApplySettings(live, save: false);
                        }
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or FormatException or PyValueError or PyTypeError)
            {
                // being written right now, or not JSON: the next look gets it
            }
            long size;
            try
            {
                if (!File.Exists(ip)) continue;
                size = new FileInfo(ip).Length;
            }
            catch (IOException)
            {
                continue;
            }
            if (size < _inboxAt) _inboxAt = 0;
            if (size <= _inboxAt) continue;
            byte[] data;
            try
            {
                using var f = new FileStream(ip, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                f.Seek(_inboxAt, SeekOrigin.Begin);
                using var ms = new MemoryStream();
                await f.CopyToAsync(ms, ct);
                data = ms.ToArray();
            }
            catch (IOException)
            {
                continue;
            }
            var end = Array.LastIndexOf(data, (byte)'\n') + 1; // whole lines only
            _inboxAt += end;
            foreach (var line in Encoding.UTF8.GetString(data, 0, end).Split('\n'))
            {
                string text;
                try
                {
                    if (JsonNode.Parse(line.Trim()) is not JsonObject o) continue;
                    text = o["text"] is { } t ? Py.Str(t).Trim() : "";
                }
                catch (JsonException)
                {
                    continue;
                }
                if (text.Length > 0) await _inputs.Writer.WriteAsync(("typed", ("submit", text)), ct);
            }
        }
    }

    // ------------------------------------------------------------------ typing in game

    internal void OpenTyping()
    {
        if (_typing is not null) return;
        int? closeVk = null;
        try
        {
            closeVk = Cfg.Chat.Count > 0 && !Cfg.Chat[0].Contains('+') ? KeyNames.VkCode(Cfg.Chat[0]) : null;
        }
        catch (ArgumentException)
        {
        }
        Action<string, string> onEvent = (kind, text) => _inputs.Writer.TryWrite(("typed", (kind, text)));
        var cap = _o.ChatLine?.Invoke(onEvent, closeVk) ?? new TypeCapture(onEvent, closeVk);
        _typing = cap;
        if (!cap.Start())
        {
            _typing = null;
            Set(note: _o.ChatLine is null
                ? "typing needs Windows: use the terminal or the Vesper window"
                : "typing in game is off this session: type to her on her settings page");
            return;
        }
        Hud.State.Typed = "";
        Hud.Touch(Cfg.HudLingerS);
    }

    internal void CloseTyping()
    {
        if (_typing is not null)
        {
            _typing.Stop();
            _typing = null;
            _typingClosed = Py.Now();
        }
        Hud.State.Typed = null;
        Hud.Touch(Cfg.HudLingerS);
    }

    /// <summary>A chat line event (the in-game line, the settings page, the terminal). Returns the text for her when
    /// one was sent (or "/off", "/on", which the loop switches).</summary>
    internal string? Typed(string kind, string text)
    {
        if (kind == "edit")
        {
            if (_typing is not null)
            {
                Hud.State.Typed = text;
                Hud.Touch(Cfg.HudLingerS);
            }
            return null;
        }
        if (_typing is not null) CloseTyping();
        if (kind == TypeCapture.Lost)
        {
            SayLine("system", "the chat line closed: Windows stopped passing it the keys (press the chat key to type again)");
            Set(note: "chat line closed: press the chat key again");
            return null;
        }
        text = text.Trim();
        if (kind != "submit" || text.Length == 0) return null;
        if (text.StartsWith('/'))
        {
            SayLine("you", text);
            var low = text.Trim().ToLowerInvariant();
            if (low is "/off" or "/on") return low; // switched in the loop (it talks to the game)
            var note = Command(text);
            SayLine("system", note);
            Set(heard: text, note: note);
            return null;
        }
        return text;
    }

    // ------------------------------------------------------------------ voice

    /// <summary>Stops her voice now and for the rest of the reply she is still writing (the text keeps coming).</summary>
    internal void Skip()
    {
        if (Speaker is null) return;
        _muted = true;
        _pending = "";
        Speaker.Stop();
        if (Hud.State.Mode == "speaking") Set(mode: "idle");
    }

    void Speaking(bool on)
    {
        Hud.State.Mode = on ? "speaking" : "idle";
        Hud.Touch(Cfg.HudLingerS);
    }

    sealed class LoopProgress(Action<ModelProgress> report) : IProgress<ModelProgress>
    {
        public void Report(ModelProgress value) => report(value);
    }

    IProgress<ModelProgress> Progress() => new LoopProgress(p => _loop.Run(() => ModelProgressed(p)));

    /// <summary>Model downloads and loads on the HUD's note line (she works in text meanwhile).</summary>
    void ModelProgressed(ModelProgress p)
    {
        var text = p.Stage switch
        {
            ModelStage.Download => p.Total > 0
                ? $"{p.Model} model: downloading {p.Done * 100 / p.Total}%"
                : $"{p.Model} model: downloading {p.Done / 1_000_000} MB",
            ModelStage.Verify => $"{p.Model} model: checking the download",
            ModelStage.Load => $"{p.Model} model: loading",
            ModelStage.Failed => $"{p.Model} model failed: {p.Error}",
            _ => null,
        };
        if (text is null)
        {
            if (Hud.State.Note.StartsWith($"{p.Model} model", StringComparison.Ordinal)) Set(note: "");
            _progress.Remove(p.Model);
            return;
        }
        var known = _progress.TryGetValue(p.Model, out var had);
        if (!known || had.Stage != p.Stage) SayLine("system", text); // each stage goes in the log, each percent only on the HUD
        _progress[p.Model] = (p.Stage, text, p);
        if (!known || had.Note != text) Set(note: text);
    }

    async Task LoadVoiceAsync(IVoiceFactory factory, CancellationToken ct)
    {
        ISpeaker sp;
        try
        {
            try
            {
                sp = await Task.Run(() => factory.LoadSpeakerAsync(Cfg.Voice, Cfg.VoiceRate, (float)Cfg.VoiceVolume, Progress(), ct), ct);
            }
            catch (ArgumentException) when (Cfg.Voice != DefaultVoice)
            {
                // edge-tts voices (en-US-AvaNeural...) are gone: Kokoro's default stands in
                SayLine("system", $"voice {Cfg.Voice} is not available here: using {DefaultVoice}");
                sp = await Task.Run(() => factory.LoadSpeakerAsync(DefaultVoice, Cfg.VoiceRate, (float)Cfg.VoiceVolume, Progress(), ct), ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception e)
        {
            SayLine("system", $"voice unavailable, text only: {e.Message}");
            Set(note: Py.Head($"voice unavailable: {e.Message}", 120));
            return;
        }
        if (ct.IsCancellationRequested)
        {
            sp.Dispose();
            return;
        }
        sp.Volume = (float)Cfg.VoiceVolume; // the settings may have changed while it loaded
        sp.SetRate(Cfg.VoiceRate);
        sp.SpeakingChanged += on => _loop.Run(() => Speaking(on));
        Speaker = sp;
        SayLine("system", $"voice: {sp.Voice}");
    }

    async Task LoadEarsAsync(IVoiceFactory factory, CancellationToken ct)
    {
        ITranscriber? stt = null;
        try
        {
            stt = await Task.Run(() => factory.LoadTranscriberAsync(Cfg.SttPath, Progress(), ct), ct);
            var mic = await Task.Run(() =>
            {
                var m = factory.OpenMicrophone(Cfg.Mic);
                try
                {
                    m.Start();
                    return m;
                }
                catch
                {
                    m.Dispose();
                    throw;
                }
            }, ct);
            if (ct.IsCancellationRequested)
            {
                mic.Dispose();
                stt.Dispose();
                return;
            }
            _stt = stt;
            _mic = mic;
            SayLine("system", $"microphone: {mic.Name}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            stt?.Dispose();
        }
        catch (Exception e)
        {
            stt?.Dispose();
            SayLine("system", $"speech to text unavailable, typing still works: {e.Message}");
            Set(note: Py.Head($"no speech to text: {e.Message}", 120));
        }
    }

    /// <summary>The last push-to-talk recording, for checking the microphone (last_utterance.wav).</summary>
    void SaveUtterance(float[] audio)
    {
        try
        {
            using var f = new FileStream(Paths.LastUtterance, FileMode.Create, FileAccess.Write);
            using var w = new BinaryWriter(f);
            var bytes = audio.Length * 2;
            w.Write("RIFF"u8);
            w.Write(36 + bytes);
            w.Write("WAVEfmt "u8);
            w.Write(16);
            w.Write((short)1); // PCM
            w.Write((short)1); // mono
            w.Write(IMicrophone.SampleRate);
            w.Write(IMicrophone.SampleRate * 2);
            w.Write((short)2);
            w.Write((short)16);
            w.Write("data"u8);
            w.Write(bytes);
            foreach (var s in audio) w.Write((short)(Math.Clamp(s, -1f, 1f) * 32767));
        }
        catch (Exception)
        {
            // only a check aid
        }
    }

    // ------------------------------------------------------------------ the loop

    async Task MainAsync(bool untilIdle)
    {
        var ct = _stop.Token;
        try
        {
            try
            {
                _brain ??= _o.Brain ?? BrainFactory.Make(Cfg, Tools(), SnapshotAsync, Paths, _o.Credentials, _children,
                    envKeyBase: _o.EnvKeyBase);
            }
            catch (BrainUnavailableException e) when (_o.KeepRunningWithoutBrain)
            {
                SayLine("error", e.Message);
                _brain = new UnavailableBrain(e.Message);
            }
            try
            {
                await _brain.StartAsync(ct);
            }
            catch (Exception e) when (_o.KeepRunningWithoutBrain && !ct.IsCancellationRequested && _brain is not UnavailableBrain)
            {
                var why = $"{_brain.Label} did not start: {e.Message}";
                await _brain.CloseAsync();
                SayLine("error", why);
                _brain = new UnavailableBrain(why);
            }
        }
        catch (Exception e)
        {
            if (_brain is not null) await _brain.CloseAsync(); // the tool server and a half-started session
            if (e is BrainUnavailableException) SayLine("error", e.Message);
            Release();
            throw;
        }
        try
        {
            await ServeAsync(untilIdle, ct);
        }
        finally
        {
            await _brain.CloseAsync();
            Release();
        }
    }

    void StartStdin()
    {
        var t = new Thread(() =>
        {
            // The end of stdin does not quit: a start with no console (hidden, from the launcher) has an empty one.
            try
            {
                while (Console.In.ReadLine() is { } line)
                {
                    line = line.Trim();
                    if (line.Length > 0) _inputs.Writer.TryWrite(("typed", ("submit", line)));
                }
            }
            catch (Exception)
            {
                // no console
            }
        })
        { IsBackground = true, Name = "vesper-stdin" };
        t.Start();
    }

    async Task LevelPumpAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(50, ct);
            if (_mic is { Recording: true } mic)
            {
                Hud.State.Level = Math.Min(1.0, mic.Level * 12);
                Hud.Touch(Cfg.HudLingerS);
            }
        }
    }

    static async Task Quietly(Task t)
    {
        try
        {
            await t;
        }
        catch (Exception)
        {
            // stopping: whatever it was doing is over
        }
    }

    /// <summary>What one input that failed leaves behind is put right: said in the log and on the HUD, a recording
    /// still running ended, the HUD back to idle.</summary>
    void Recover(Exception e)
    {
        SayLine("error", $"{ErrorNames.Of(e)}: {e.Message}");
        try
        {
            if (_mic is { Recording: true } m) m.End();
        }
        catch (Exception)
        {
            // the microphone is what failed: it starts over on the next press
        }
        Set(mode: "idle", level: 0.0, note: Py.Head($"that did not work: {e.Message}", 120));
    }

    async Task ServeAsync(bool untilIdle, CancellationToken ct)
    {
        SayLine("system", $"talking through {_brain!.Label}");
        if (_brain is ClaudeBrain cb) SayLine("system", $"her tools are served over {cb.ToolTransport}");
        if (Jobs.Unavailable is { } noJobs) SayLine("system", $"background jobs are unavailable: {noJobs}");
        Hud.Paused = Cfg.Paused;
        Hud.Start();
        if (_brain is UnavailableBrain)
        {
            // the first run without Claude Code or a key: say where to fix it, and keep it up a while
            var chat = Cfg.Chat.Count > 0 ? Cfg.Chat[0] : "the chat key";
            Set(mode: "idle", reply: $"Vesper is not set up yet: press {chat} and type /settings.", note: "",
                linger: Math.Max(60, Cfg.HudLingerS));
        }
        else Set(mode: "idle", reply: "Vesper online.", note: "");
        using var background = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var bg = background.Token;
        var loads = new List<Task>();
        if (_o.Voice is { } factory)
        {
            if (_o.UseVoice && Cfg.Voice is not ("" or "off")) loads.Add(LoadVoiceAsync(factory, bg));
            if (_o.UseMicrophone)
            {
                SayLine("system", "loading speech model...");
                loads.Add(LoadEarsAsync(factory, bg));
            }
        }
        if (_o.UseKeys)
        {
            _keys = new KeyWatcher(new Dictionary<string, List<string>>
            {
                ["ptt"] = Cfg.Ptt, ["hud"] = Cfg.Hud, ["read"] = Cfg.Read, ["skip"] = Cfg.Skip, ["chat"] = Cfg.Chat,
            }, (name, down) => _inputs.Writer.TryWrite(("key", (name, down))), active: _o.KeysActive);
            foreach (var p in _keys.Problems) SayLine("system", $"keys: {p}");
            _keys.Start();
            SayLine("system", $"hold {string.Join("/", Cfg.Ptt)} to talk, {string.Join("/", Cfg.Hud)} pins the HUD, "
                              + $"{string.Join("/", Cfg.Read)} shows the full text, "
                              + $"{string.Join("/", Cfg.Skip)} skips her voice, "
                              + $"{string.Join("/", Cfg.Chat)} types to her");
        }
        if (_o.ReadConsole) StartStdin();
        var pump = LevelPumpAsync(bg);
        var watch = WatchFilesAsync(bg);
        var talks = new HashSet<Task>();
        using var talkStop = CancellationTokenSource.CreateLinkedTokenSource(ct);

        void Talk(string text, bool isEvent)
        {
            var t = ConverseAsync(text, isEvent, talkStop.Token);
            talks.Add(t);
            Untrack(t).Forget();
        }

        async Task Untrack(Task t)
        {
            await Quietly(t);
            talks.Remove(t);
        }

        try
        {
            while (true)
            {
                var (kind, val) = await _inputs.Reader.ReadAsync(ct);
                try
                {
                    if (kind == "eof")
                    {
                        if (!untilIdle) break;
                        // wait for running turns and jobs, then their reports
                        while (talks.Count > 0 || Jobs.Active().Count > 0 || _inputs.Reader.Count > 0)
                        {
                            if (_inputs.Reader.TryRead(out var next) && next.Kind is "text" or "event")
                                Talk((string)next.Val!, next.Kind == "event");
                            await Task.Delay(200, ct);
                        }
                        _graceful = true;
                        break;
                    }
                    if (kind == "typed")
                    {
                        var (tk, tt) = ((string, string))val!;
                        var text = Typed(tk, tt);
                        if (text is "/off" or "/on")
                        {
                            var note = await SwitchAllAsync(text == "/on", ct);
                            SayLine("system", note);
                            Set(note: note);
                        }
                        else if (text is not null && Cfg.Paused)
                        {
                            SayLine("system", "Vesper is switched off for a performance test: /on brings her back");
                        }
                        else if (text is not null)
                        {
                            Talk(text, false);
                        }
                        continue;
                    }
                    if (kind == "key")
                    {
                        var (name, down) = ((string, bool))val!;
                        if (name == "chat")
                        {
                            // open only: the line itself takes the key that closes it (it swallows the press, but the
                            // same press may still show here just after it closed)
                            if (down && _typing is null && Py.Now() - _typingClosed > 0.5) OpenTyping();
                            continue;
                        }
                        if (name == "ptt" && !down && (_typing is not null || Cfg.Paused) && _mic is { Recording: true } held)
                        {
                            // Released while the chat line was open (or she was switched off): the recording ends
                            // unheard. Dropped instead, it would run on with the HUD on "listening", and the next
                            // press would send this old audio.
                            await Task.Run(held.End, ct);
                            Set(mode: "idle", level: 0.0);
                            continue;
                        }
                        if (_typing is not null || Cfg.Paused) continue; // the keys belong to the line (or she is off)
                        if (name == "hud" && down) Set(pinned: !Hud.State.Pinned);
                        else if (name == "read" && down) Set(full: !Hud.State.Full);
                        else if (name == "skip" && down) Skip();
                        else if (name == "ptt" && _mic is null && down && _o.Voice is not null && _o.UseMicrophone)
                            Set(note: "speech to text is still loading: type to me meanwhile");
                        else if (name == "ptt" && _mic is { } mic)
                        {
                            if (down)
                            {
                                Speaker?.Stop();
                                mic.Begin();
                                Set(mode: "listening", heard: "", reply: "", note: "");
                            }
                            else
                            {
                                var audio = await Task.Run(mic.End, ct);
                                SaveUtterance(audio);
                                Set(mode: "transcribing", level: 0.0);
                                var stt = _stt;
                                var heard = stt is null ? "" : await Task.Run(() => stt.Transcribe(audio), ct);
                                if (heard.Length == 0)
                                {
                                    Set(mode: "idle", note: "didn't catch that");
                                    continue;
                                }
                                Talk(heard, false);
                            }
                        }
                        continue;
                    }
                    if (kind is "text" or "event") Talk((string)val!, kind == "event");
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception e)
                {
                    // One bad turn costs one turn (a microphone gone, speech to text failing), not her for the session.
                    Recover(e);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // StopAsync
        }
        finally
        {
            background.Cancel();
            await Quietly(pump);
            await Quietly(watch);
            // a load deaf to the cancel still lets her stop (observed, so its late end cannot end the game)
            foreach (var l in loads) await Quietly(l.WaitOrAbandonAsync(TimeSpan.FromSeconds(3), null));
            CloseTyping();
            if (Speaker is { } sp)
            {
                if (_graceful)
                {
                    var until = Py.Now() + 60;
                    while (sp.Busy && Py.Now() < until) await Task.Delay(100, CancellationToken.None);
                }
                sp.Dispose();
                Speaker = null;
            }
            _keys?.Dispose();
            _mic?.Dispose();
            _mic = null;
            _stt?.Dispose();
            _stt = null;
            talkStop.Cancel();
            foreach (var t in talks.ToList()) await Quietly(t.WaitOrAbandonAsync(TimeSpan.FromSeconds(5), null));
            await Jobs.CancelAllAsync();
            await Hud.StopAsync();
        }
    }
}
