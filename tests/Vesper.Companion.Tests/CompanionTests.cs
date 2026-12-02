using System.Diagnostics;
using System.Text.Json.Nodes;
using Vesper.Companion.Brains;
using Vesper.Companion.Input;
using Vesper.Companion.Jobs;
using Vesper.Companion.Link;
using Vesper.Companion.Speech;

namespace Vesper.Companion.Tests;

public class SituationTests
{
    [Fact]
    public void Ship_line_for_jobs()
    {
        var r = JsonNode.Parse("""
            {"ship": {"name": "Red Ship", "id": "g1", "mass": 3258000, "radius": 20, "linear_velocity": [0, 0, 3],
                      "dampeners": true, "battery": 0.8, "hydrogen": null, "max_torque": 5e6, "speed_limit": 20,
                      "max_thrust": {"positive": [1e6, 2e6, 4e6], "negative": [1e6, 2e6, 30e6]}},
             "connectors": [{"name": "Dock", "status": "Connected"}], "ore_detectors": [], "max_speed": 300}
            """);
        var text = Situation.ShipLine(r);
        Assert.Contains("3258 t", text);
        Assert.Contains("fwd 30000", text);
        Assert.Contains("battery 80%", text);
        Assert.Contains("hydrogen -", text);
        Assert.Contains("full speed 300 m/s: 33 s and 4.9 km", text);
        Assert.Contains("limiter on at 20 m/s", text);
        Assert.Contains("'Dock' connected", text);
    }

    [Fact]
    public async Task The_job_situation_gives_distances_to_the_scanning_table()
    {
        var answers = new Dictionary<string, string>
        {
            ["world.info"] = """{"name": "W", "player_position": [0, 0, 0]}""",
            ["grids.list"] = """
                {"grids": [{"name": "Near", "id": "g1", "distance": 500, "position": [500, 0, 0]},
                           {"name": "Far", "id": "g2", "distance": 30000, "position": [0, 0, 30000], "known_by": "antenna"}]}
                """,
            ["asteroids.list"] = """
                {"asteroids": [{"id": "rock-1", "kind": "Asteroid", "center": [12000, 0, 0], "radius": 300},
                               {"id": "rock-2", "kind": "Asteroid", "center": [40000, 0, 0], "radius": 300, "known_by": "charted"}]}
                """,
            ["holo.status"] = """{"tables": [{"name": "Holo Table", "grid": "Base", "position": [0, 1, 0]}]}""",
            ["mission.status"] = """{"missions": []}""",
        };
        var link = new FakeLink((m, _) => m == "grid.info" ? throw new LinkException("skip") : JsonNode.Parse(answers[m]));
        var text = await Situation.DescribeAsync(link);
        Assert.Contains("each scans 20 km", text);
        Assert.Contains("'Near' 500 m from the table;", text);
        Assert.Contains("'Far' 30.0 km from the table (beyond its scan)", text);
        Assert.Contains("(known by antenna)", text);
        Assert.Contains("rock-2 asteroid [40000, 0, 0] 300 0 (charted earlier, out of scan now)", text);
        Assert.Contains("rock-1 12.0 km from the table", text);
        Assert.Contains("missions flying: none", text);
        Assert.Equal(2, link.Calls.Count(c => c.Method == "grid.info")); // the ships in detail, nearest first
    }

    [Fact]
    public async Task Vesper_knows_what_she_cannot_see()
    {
        Assert.Contains("I'm blind, Commander", Prompts.Persona);
        Assert.Contains("not \"nothing there\"", Prompts.Persona);
        var holo = JsonNode.Parse("""{"tables": [{"name": "Holo Table", "grid": "Base", "position": [0, 0, 0]}], "proposals": []}""");
        var rocks = JsonNode.Parse("""
            {"asteroids": [{"id": "rock-1", "kind": "Asteroid", "surface_distance": 4200, "known_by": "scan"},
                           {"id": "rock-9", "kind": "Asteroid", "surface_distance": 31000, "known_by": "charted"}],
             "scan": {"range": 20000, "tables": 1, "charted": 7}}
            """);
        var world = JsonNode.Parse("""{"name": "W", "player_position": [25000, 0, 0], "time": 5}""");
        var line = Situation.Knowing(world, holo, rocks);
        Assert.Contains("1 holo table(s) scanning 20 km each", line);
        Assert.Contains("the player is 25.0 km from the nearest table (OUTSIDE every scan", line);
        Assert.Contains("rock-1 4.2 km (scan), rock-9 31.0 km (charted)", line);
        var close = JsonNode.Parse("""{"asteroids": [{"id": "rock-3", "kind": "Asteroid", "surface_distance": 31.6, "known_by": "scan"}]}""");
        Assert.Contains("rock-3 32 m (scan)", Situation.Knowing(world, holo, close)); // not "0.0 km": she said "about 0 km"
        Assert.Equal("1.0 km", Situation.Distance(999.6));
        Assert.Contains("7 charted this session", line);
        Assert.Contains("unknown, not empty", line);
        Assert.Contains("no holo table: nothing is scanned", Situation.Knowing(world, JsonNode.Parse("""{"tables": []}"""), JsonNode.Parse("""{"asteroids": []}""")));

        var link = new FakeLink((m, _) => m switch
        {
            "world.info" => world, "mission.status" => JsonNode.Parse("""{"missions": []}"""), "holo.status" => holo,
            "asteroids.list" => rocks, _ => throw new LinkException(m),
        });
        using var d = new TempDir();
        using var c = TestEnv.NewCompanion(d, link);
        var snap = await c.SnapshotAsync();
        Assert.Contains("what you know now (your sensors):", snap);
        Assert.Contains("OUTSIDE every scan", snap);
        Assert.Contains("game: world 'W' loaded, game time 5 s, player at [25000, 0, 0], on foot", snap);
        Assert.Contains("your voice: volume 100%, speed +8%; HUD stays up 12 s", snap);
        Assert.Contains("background jobs: none", snap);
        var looked = (await c.LookAsync("asteroids"))!;
        Assert.Equal("charted", (string)looked["known_asteroids"]![1]!["known_by"]!);
        Assert.Contains("unknown, not empty", (string)looked["note"]!);
        Assert.Contains(link.Calls, x => x.Method == "asteroids.list" && PyJson.Dumps(x.Args) == """{"radius": 1000000, "limit": 8}""");
    }

    [Fact]
    public async Task Without_the_game_she_says_so_in_her_snapshot()
    {
        using var d = new TempDir();
        using var c = TestEnv.NewCompanion(d, new FakeLink());
        Assert.Contains("game: Vesper Link not answering (Vesper Link is not running)", await c.SnapshotAsync());
        Assert.Contains("Vesper Link not answering (Vesper Link is not running): read the game with the CLI",
            await Situation.DescribeAsync(new FakeLink()));
    }
}

public class CompanionTests
{
    [Fact]
    public void First_clause_goes_to_the_voice_early()
    {
        Assert.Equal("[] | Hi.", Split("Hi.", true));
        Assert.Equal("[Hi.] | There", Split("Hi. There", true));
        const string longer = "Orbit plan is on the table, two laps at forty meters per";
        Assert.Equal("[Orbit plan is on the table,] | two laps at forty meters per", Split(longer, true));
        Assert.Equal("[] | " + longer, Split(longer, false)); // later pieces wait for whole sentences
        Assert.Equal("[] | Yes, on it", Split("Yes, on it", true)); // too short to split

        static string Split(string s, bool first)
        {
            var (ready, rest) = SpeechSplit.Split(s, first);
            return $"[{string.Join("|", ready)}] | {rest}";
        }
    }

    [Fact]
    public void Skip_mutes_the_rest_of_the_reply()
    {
        using var d = new TempDir();
        using var c = TestEnv.NewCompanion(d);
        var sp = new FakeSpeaker();
        c.Speaker = sp;
        c.OnText("First sentence. Second ");
        Assert.Equal(["First sentence."], sp.Said);
        c.Skip();
        c.OnText("part. Third one. ");
        Assert.Equal(["First sentence."], sp.Said);
        Assert.Equal(1, sp.Stops);
        Assert.EndsWith("Third one. ", c.Hud.State.Reply); // the text keeps coming
        c.SayLine("vesper", "done");
        Assert.Equal(new Hud.TranscriptLine("vesper", "done"), c.Hud.State.Transcript[^1]);
    }

    [Fact]
    public async Task Go_starts_every_proposed_plan_or_one_ship()
    {
        var link = new FakeLink((_, _) => JsonNode.Parse("""
            {"missions": [{"id": "m1", "name": "Scout run", "drone": "Scout", "state": "starting"},
                          {"id": "m2", "name": "Miner run", "drone": "Miner", "state": "starting"}],
             "errors": ["Hauler: battery too low"]}
            """));
        using var d = new TempDir();
        using var c = TestEnv.NewCompanion(d, link);
        var r = (await c.GoAsync())!;
        Assert.Equal(("mission.start", """{"proposed": true}"""), (link.Calls[^1].Method, PyJson.Dumps(link.Calls[^1].Args)));
        Assert.Equal(["Scout", "Miner"], r["started"]!.AsArray().Select(m => (string)m!["drone"]!));
        Assert.Equal("""["Hauler: battery too low"]""", PyJson.Dumps(r["not_started"]));
        await c.GoAsync(ship: "Miner");
        Assert.Equal("""{"proposed": true, "drone": "Miner"}""", PyJson.Dumps(link.Calls[^1].Args));
    }

    [Fact]
    public async Task Stop_aborts_the_flying_missions_and_attach_looks_further()
    {
        var link = new FakeLink((m, a) => m switch
        {
            "mission.status" => JsonNode.Parse("""{"missions": [{"id": "m1", "drone": "Scout One", "active": true}, {"id": "m2", "drone": "Miner", "active": true}, {"id": "m3", "drone": "Scout", "active": false}]}"""),
            "mission.abort" => new JsonObject { ["id"] = a["id"]?.DeepClone(), ["state"] = "aborted", ["reason"] = "" },
            "drone.stop" => new JsonObject { ["held"] = true },
            "holo.attach" when !a.ContainsKey("radius") => throw new LinkException("no Table within 15 m"),
            "holo.attach" => new JsonObject { ["table"] = "Holo Table" },
            _ => throw new LinkException(m),
        });
        using var d = new TempDir();
        using var c = TestEnv.NewCompanion(d, link);
        Assert.Equal("""{"held": true}""", PyJson.Dumps(await c.StopShipAsync("Scout", false)));
        var all = await c.StopShipAsync(null, true);
        Assert.Equal("""{"stopped": [{"id": "m1", "state": "aborted"}, {"id": "m2", "state": "aborted"}]}""", PyJson.Dumps(all));
        Assert.Contains(link.Calls, x => x.Method == "mission.abort" && PyJson.Dumps(x.Args) == """{"id": "m1", "return_home": true}""");
        Assert.Equal("""{"table": "Holo Table"}""", PyJson.Dumps(await c.HoloAttachAsync(null)));
        Assert.Equal("""{"radius": 150}""", PyJson.Dumps(link.Calls[^1].Args));
    }

    [Fact]
    public void Typing_line_edits_like_a_chat_box()
    {
        var e = new LineEditor(closeVk: 0x91, paste: () => "go to\r\nthe rock");
        foreach (var ch in "fly ")
            Assert.Equal("edit", e.Key(ch == ' ' ? 0x20 : char.ToUpperInvariant(ch), ch.ToString()));
        Assert.Equal("edit", e.Key('V', "", ctrl: true));
        Assert.Equal("fly go to the rock", e.Text); // paste on one line
        Assert.Equal("edit", e.Key(LineEditor.VkBack, ctrl: true));
        Assert.Equal("fly go to the ", e.Text); // a word at a time
        Assert.Equal("edit", e.Key(LineEditor.VkBack));
        Assert.Equal("fly go to the", e.Text);
        Assert.Equal("", e.Key('W', "", ctrl: true)); // other ctrl keys do nothing (and never reach the game)
        Assert.Equal("edit", e.Key(LineEditor.VkTab));
        Assert.EndsWith(" ", e.Text);
        Assert.Equal("submit", e.Key(LineEditor.VkReturn));
        Assert.Equal("cancel", e.Key(LineEditor.VkEscape));
        Assert.Equal("cancel", e.Key(0x91)); // Esc or the chat key again
        Assert.Equal("edit", e.Key('U', ctrl: true));
        Assert.Equal("", e.Text);
        Assert.Equal("", e.Key(LineEditor.VkBack));
        e.Insert(new string('x', 900));
        Assert.Equal(LineEditor.MaxChars, e.Text.Length);
    }

    [Fact]
    public async Task Typed_commands_and_her_voice_tool_change_settings_live()
    {
        using var d = new TempDir();
        using var c = TestEnv.NewCompanion(d);
        var sp = new FakeSpeaker();
        c.Speaker = sp;
        Assert.Null(c.Typed("submit", "/volume 70"));
        Assert.Equal(0.7f, sp.Volume);
        Assert.Contains("volume 70%", c.Hud.State.Note);
        Assert.Null(c.Typed("submit", "/speed -10"));
        Assert.Equal(["-10%"], sp.Rates);
        Assert.Contains("/volume", c.Command("/nonsense"));
        Assert.Equal("""{"voice_volume": 0.7, "voice_rate": "-10%"}""", PyJson.Dumps(JsonNode.Parse(File.ReadAllText(d.File("companion.json")))));
        Assert.Equal("what's out there?", c.Typed("submit", "  what's out there?  "));
        Assert.Null(c.Typed("cancel", "never mind"));
        Assert.Null(c.Typed("submit", "   "));

        Assert.Contains("voice_settings", BrainTools.Names);
        var r = (JsonObject)(await c.Tools()["voice_settings"](new JsonObject { ["volume"] = 40, ["muted"] = true }, default))!;
        Assert.Equal(40, (int)r["volume_percent"]!);
        Assert.True((bool)r["muted"]!);
        Assert.Equal(1, sp.Stops); // muting cuts her off now
        c.OnText("Muted words. More ");
        Assert.Empty(sp.Said);
        Assert.EndsWith("More ", c.Hud.State.Reply); // the HUD still gets the text
        Assert.Equal("volume 40%  \x00b7  speed -10%  \x00b7  muted  \x00b7  HUD 12 s", c.Command("/settings"));
    }

    [Fact]
    public async Task The_settings_page_reaches_her_through_files()
    {
        using var d = new TempDir();
        using var c = TestEnv.NewCompanion(d);
        File.WriteAllText(d.File("inbox.jsonl"), "{\"text\": \"old line\"}\n");
        File.WriteAllText(d.File("companion.json"), "{}");
        using var cts = new CancellationTokenSource();
        var watch = c.WatchFilesAsync(cts.Token);
        await Task.Delay(100);
        CompanionFiles.SendToInbox(c.Paths, "hello from the window");
        File.WriteAllText(d.File("companion.json"), """{"voice_volume": 0.5, "voice_muted": true}""");
        File.SetLastWriteTimeUtc(d.File("companion.json"), DateTime.UtcNow.AddSeconds(5));
        var got = await c.Inputs.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
        await Task.Delay(600);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => watch);
        Assert.Equal(("typed", (object?)("submit", "hello from the window")), got); // not the old line
        Assert.Equal(0.5, c.Cfg.VoiceVolume);
        Assert.True(c.Cfg.VoiceMuted);

        c.SayLine("you", "hi");
        c.SayLine("system", "loading");
        c.SayLine("vesper", "Hello, Commander.");
        var (lines, offset) = CompanionFiles.RecentLines(c.Paths.LogFile);
        Assert.Equal([("you", "hi"), ("vesper", "Hello, Commander.")],
            lines.TakeLast(2).Select(e => ((string)e["who"]!, (string)e["text"]!)));
        Assert.Equal(new FileInfo(c.Paths.LogFile).Length, offset);
    }

    [Fact]
    public async Task Vesper_switches_off_and_on_for_a_performance_test()
    {
        var link = new FakeLink((_, a) => new JsonObject { ["holo"] = a["holo"]?.DeepClone(), ["hud"] = a["hud"]?.DeepClone() });
        using var d = new TempDir();
        using var c = TestEnv.NewCompanion(d, link);
        var sp = new FakeSpeaker();
        c.Speaker = sp;
        Assert.Equal("/off", c.Typed("submit", "/off")); // the loop switches it (it talks to the game)
        var note = await c.SwitchAllAsync(false);
        Assert.Equal([("link.features", """{"holo": false, "hud": false}""")], link.Calls.Select(x => (x.Method, PyJson.Dumps(x.Args))));
        Assert.Contains("Vesper off", note);
        Assert.True(c.Cfg.Paused && c.Hud.Paused);
        Assert.Equal(1, sp.Stops);
        Assert.True((bool)JsonNode.Parse(File.ReadAllText(d.File("companion.json")))!["paused"]!);
        c.OnText("Nothing spoken. ");
        Assert.Empty(sp.Said);
        await c.SwitchAllAsync(true);
        Assert.False(c.Cfg.Paused || c.Hud.Paused);
        Assert.Equal("""{"holo": true, "hud": true}""", PyJson.Dumps(link.Calls[^1].Args));
        Assert.True(Config.Load(d.File("companion.json")).Paused == false);
    }

    [Fact]
    public void Instance_pid_file()
    {
        using var d = new TempDir();
        var pid = d.File("companion.pid");
        using (CompanionInstance.Claim(pid))
            Assert.Equal(Environment.ProcessId, (int)JsonNode.Parse(File.ReadAllText(pid))!["pid"]!);
        Assert.False(File.Exists(pid));

        // a live other process blocks a second instance; a dead one is ignored
        var fake = TestEnv.FakeClaude;
        var psi = new ProcessStartInfo(fake[0]) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in fake.Skip(1)) psi.ArgumentList.Add(a);
        psi.ArgumentList.Add("sleep-child");
        using var child = Process.Start(psi)!;
        try
        {
            File.WriteAllText(pid, $"{{\"pid\": {child.Id}}}");
            Assert.Equal(child.Id, CompanionInstance.Running(pid));
            Assert.Throws<AlreadyRunningException>(() => CompanionInstance.Claim(pid));
            // written after the process started: that process wrote it
            File.WriteAllText(pid, $"{{\"pid\": {child.Id}, \"started\": {DateTimeOffset.UtcNow.ToUnixTimeSeconds()}}}");
            Assert.Equal(child.Id, CompanionInstance.Running(pid));
            // written an hour before the process started: a game that exited (the game leaves the file) and a new
            // process that got its pid
            File.WriteAllText(pid, $"{{\"pid\": {child.Id}, \"started\": {DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 3600}}}");
            Assert.Null(CompanionInstance.Running(pid));
            using (CompanionInstance.Claim(pid))
                Assert.Equal(Environment.ProcessId, (int)JsonNode.Parse(File.ReadAllText(pid))!["pid"]!);
        }
        finally
        {
            child.Kill();
            child.WaitForExit();
        }
        Assert.Null(CompanionInstance.Running(pid));
        using (CompanionInstance.Claim(pid))
        {
        }
    }
}

/// <summary>Her whole loop, started the way a host starts her.</summary>
[Collection("fake agent jobs")]
public class HostingTests
{
    /// <summary>A chat backend that echoes and can call her tools.</summary>
    sealed class EchoBrain(IReadOnlyDictionary<string, ToolFn>? tools = null) : IBrain
    {
        public List<string> Heard { get; } = [];
        public int TurnThreads;
        public bool Closed;
        public string Label => "an echo";
        public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;

        public async Task<string> TurnAsync(string text, Action<string> onText, Action<string, JsonObject> onTool, CancellationToken ct = default)
        {
            lock (Heard) Heard.Add(text);
            TurnThreads = Environment.CurrentManagedThreadId;
            if (text.Contains("start a job") && tools is not null)
            {
                var args = new JsonObject { ["label"] = "Ship Setup", ["task"] = "FAIL please" };
                onTool("start_job", args);
                await tools["start_job"](args, ct);
            }
            await Task.Delay(10, ct);
            var reply = text.StartsWith("[job") ? "The job failed: it broke." : $"You said: {text}.";
            onText(reply);
            return reply;
        }

        public Task CloseAsync()
        {
            Closed = true;
            return Task.CompletedTask;
        }
    }

    sealed class SlowVoice : IVoiceFactory
    {
        public readonly TaskCompletionSource Release = new();
        public FakeSpeaker Speaker { get; } = new();
        public IMicrophone OpenMicrophone(string device) => throw new ArgumentException("no microphone in tests");
        public IReadOnlyList<string> Microphones() => [];
        public Task<ITranscriber> LoadTranscriberAsync(string path, IProgress<ModelProgress>? progress, CancellationToken ct) =>
            Task.FromException<ITranscriber>(new InvalidOperationException("no speech to text in tests"));

        public async Task<ISpeaker> LoadSpeakerAsync(string voice, string rate, float volume, IProgress<ModelProgress>? progress, CancellationToken ct)
        {
            if (voice != "af_heart") throw new ArgumentException($"unknown voice {voice}");
            progress?.Report(new ModelProgress("voice", ModelStage.Download, 50, 100));
            await Release.Task.WaitAsync(ct);
            progress?.Report(new ModelProgress("voice", ModelStage.Ready));
            return Speaker;
        }

        public IReadOnlyList<VoiceInfo> Voices() => [new("af_heart", "American English, female")];
        public bool TranscriberDownloaded => false;
        public bool VoiceDownloaded => false;
    }

    [Fact]
    public async Task She_starts_at_once_works_in_text_while_her_voice_loads_and_stops_cleanly()
    {
        using var d = new TempDir();
        var hud = new List<JsonObject>();
        var link = new FakeLink((m, a) =>
        {
            if (m == "hud.set") lock (hud) hud.Add((JsonObject)a["state"]!.DeepClone());
            if (m == "hud.set") return null;
            throw new LinkNotConnectedException("no game");
        });
        var lines = new List<(string, string)>();
        var brain = new EchoBrain();
        var voice = new SlowVoice();
        var c = new Companion(new CompanionOptions
        {
            Config = new Config { Voice = "en-US-AvaNeural" }, // an edge-tts voice: Kokoro's default stands in
            Link = link, Voice = voice, DataDir = d.Path, Jobs = new JobCli(d.Path), UseKeys = false,
            Credentials = new MemoryCredentials(), Brain = brain, ClaimInstance = true,
            Log = (who, text) => { lock (lines) lines.Add((who, text)); },
        });
        var sw = Stopwatch.StartNew();
        c.Start();
        Assert.True(sw.ElapsedMilliseconds < 500); // never holds the caller (the game thread)
        Assert.Equal(Environment.ProcessId, (int)JsonNode.Parse(File.ReadAllText(c.Paths.PidFile))!["pid"]!); // claimed
        Assert.True(await TestEnv.Eventually(() => { lock (hud) return hud.Any(h => (string?)h["note"] == "voice model: downloading 50%"); }));

        c.Send("hello there"); // in text while the voice loads
        Assert.True(await TestEnv.Eventually(() => { lock (lines) return lines.Contains(("vesper", "You said: hello there.")); }));
        Assert.NotEqual(Environment.CurrentManagedThreadId, brain.TurnThreads);

        voice.Release.SetResult();
        Assert.True(await TestEnv.Eventually(() => c.Speaker is not null));
        c.Send("again");
        Assert.True(await TestEnv.Eventually(() => voice.Speaker.Said.Contains("You said: again.")));
        lock (lines)
        {
            Assert.Contains(("system", "talking through an echo"), lines);
            Assert.Contains(("system", "voice en-US-AvaNeural is not available here: using af_heart"), lines);
            Assert.Contains(lines, l => l.Item1 == "system" && l.Item2.StartsWith("speech to text unavailable"));
        }

        await c.StopAsync();
        Assert.True(c.Completion.IsCompletedSuccessfully);
        Assert.True(brain.Closed && voice.Speaker.Disposed);
        Assert.False(File.Exists(c.Paths.PidFile));
        lock (hud) Assert.False((bool)hud[^1]["visible"]!); // the HUD comes down with her
        var log = CompanionFiles.RecentLines(c.Paths.LogFile).Lines;
        Assert.Contains(log, e => (string)e["who"]! == "you" && (string)e["text"]! == "hello there");
        c.Dispose();
    }

    [Fact]
    public async Task Ask_waits_for_her_jobs_and_her_answer_about_them()
    {
        if (TestEnv.FakeClaude.Count > 1) return;
        using var d = new TempDir();
        var lines = new List<(string, string)>();
        EchoBrain? brain = null;
        var cfg = new Config { Agent = TestEnv.FakeClaude[0] };
        var link = new FakeLink();
        Companion? c = null;
        var tools = new Dictionary<string, ToolFn> { ["start_job"] = (a, ct) => c!.Tools()["start_job"](a, ct) };
        brain = new EchoBrain(tools);
        c = new Companion(new CompanionOptions
        {
            Config = cfg, Link = link, DataDir = d.Path, Jobs = new JobCli(d.Path), UseKeys = false,
            Credentials = new MemoryCredentials(), Brain = brain,
            Log = (who, text) => { lock (lines) lines.Add((who, text)); },
        });
        c.StartAsk("start a job please");
        await c.Completion.WaitAsync(TimeSpan.FromSeconds(60));
        lock (lines)
        {
            Assert.Contains(("vesper", "You said: start a job please."), lines);
            Assert.Contains(lines, l => l.Item1 == "job" && l.Item2.StartsWith("#1 Ship Setup started: FAIL please"));
            Assert.Contains(lines, l => l.Item1 == "job" && l.Item2.Contains("#1 Ship Setup: failed after") && l.Item2.EndsWith(": it broke"));
            Assert.Contains(("vesper", "The job failed: it broke."), lines);
            Assert.Contains(lines, l => l.Item1 == "tool" && l.Item2.StartsWith("start_job {\"label\": \"Ship Setup\""));
        }
        Assert.Contains(brain.Heard, h => h.StartsWith("[job #1 \"Ship Setup\" failed after") && h.EndsWith("Report from the worker:\nit broke"));
        await c.DisposeAsync();
    }

    [Fact]
    public async Task Claude_code_calls_her_tools_and_a_job_reports_back_to_her()
    {
        if (TestEnv.FakeClaude.Count > 1) return;
        using var d = new TempDir();
        var lines = new List<(string, string)>();
        var c = new Companion(new CompanionOptions
        {
            Config = new Config { Agent = TestEnv.FakeClaude[0] }, Link = new FakeLink(), DataDir = d.Path,
            Jobs = new JobCli(d.Path), UseKeys = false, Credentials = new MemoryCredentials(),
            Log = (who, text) => { lock (lines) lines.Add((who, text)); },
        });
        // her chat through the fake Claude Code: its tool calls come in over HTTP and run on her thread
        c.Brain = new ClaudeBrain(TestEnv.FakeClaude, "haiku", "low", c.Tools(), c.SnapshotAsync, workdir: c.Paths.PersonaDir);
        c.Start();
        c.Send("plan an orbit");
        bool Has(string who, Func<string, bool> text)
        {
            lock (lines) return lines.Any(l => l.Item1 == who && text(l.Item2));
        }
        Assert.True(await TestEnv.Eventually(() => Has("vesper", t => t == "On it. Job 1 is on it."), 30));
        Assert.True(Has("tool", t => t.StartsWith("start_job {\"label\": \"Orbit Plan\"")));
        Assert.True(Has("job", t => t == "#1 Orbit Plan started: plan it"));
        // the job's report goes back to her, and she answers it
        Assert.True(await TestEnv.Eventually(() => Has("job", t => t.StartsWith("#1 Orbit Plan: done after")), 30));
        Assert.True(await TestEnv.Eventually(() => Has("vesper", t => t == "Turn 2."), 30));
        await c.StopAsync();
        Assert.Empty(Directory.GetFiles(c.Paths.PersonaDir, "mcp-*.json"));
    }

    [Fact]
    public async Task Without_a_way_to_talk_she_says_what_is_missing()
    {
        using var d = new TempDir();
        var lines = new List<(string, string)>();
        var c = new Companion(new CompanionOptions
        {
            Config = new Config { Mode = "api", ApiBase = "https://api.example.com/v1", ApiKeyEnv = "VESPER_TEST_NO_SUCH_VAR" },
            Link = new FakeLink(), DataDir = d.Path, Jobs = new JobCli(d.Path), UseKeys = false,
            Credentials = new MemoryCredentials(), Log = (who, text) => { lock (lines) lines.Add((who, text)); },
        });
        c.Start();
        var e = await Assert.ThrowsAsync<BrainUnavailableException>(() => c.Completion.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.StartsWith("no API key for https://api.example.com/v1", e.Message);
        lock (lines) Assert.Contains(("error", e.Message), lines);
        await c.DisposeAsync();
    }
}

/// <summary>Push-to-talk and the in-game chat line, with a fake microphone and a chat line that hooks nothing.</summary>
public class InputTests
{
    sealed class FakeMic : IMicrophone
    {
        public string Name => "Fake Mic";
        public float Level => 0;
        public volatile bool On;
        public bool Recording => On;
        public int Begins, Ends;
        public volatile bool FailOnce;

        public void Start()
        {
        }

        public void Begin()
        {
            Begins++;
            On = true;
        }

        public float[] End()
        {
            Ends++;
            if (FailOnce)
            {
                FailOnce = false;
                throw new IOException("the microphone was unplugged");
            }
            On = false;
            return new float[1600];
        }

        public void Dispose()
        {
        }
    }

    sealed class Ears : ITranscriber
    {
        public string Transcribe(float[] samples) => "hello from the mic";

        public void Dispose()
        {
        }
    }

    sealed class MicVoice : IVoiceFactory
    {
        public FakeMic Mic { get; } = new();
        public FakeSpeaker Speaker { get; } = new();
        public IMicrophone OpenMicrophone(string device) => Mic;
        public IReadOnlyList<string> Microphones() => [Mic.Name];
        public Task<ITranscriber> LoadTranscriberAsync(string path, IProgress<ModelProgress>? progress, CancellationToken ct) =>
            Task.FromResult<ITranscriber>(new Ears());
        public Task<ISpeaker> LoadSpeakerAsync(string voice, string rate, float volume, IProgress<ModelProgress>? progress, CancellationToken ct) =>
            Task.FromResult<ISpeaker>(Speaker);
        public IReadOnlyList<VoiceInfo> Voices() => [new("af_heart", "American English, female")];
        public bool TranscriberDownloaded => true;
        public bool VoiceDownloaded => true;
    }

    sealed class Rig
    {
        public required Companion C { get; init; }
        public required MicVoice Voice { get; init; }
        public required TalkBrain Brain { get; init; }
        public List<(string, string)> Lines { get; } = [];
        public volatile Action<string, string>? Line;

        public bool Said(string who, Func<string, bool> text)
        {
            lock (Lines) return Lines.Any(l => l.Item1 == who && text(l.Item2));
        }

        public bool Heard(string text)
        {
            lock (Brain.Heard) return Brain.Heard.Contains(text);
        }
    }

    static Rig Make(TempDir d)
    {
        Rig? rig = null;
        var voice = new MicVoice();
        var brain = new TalkBrain();
        var c = new Companion(new CompanionOptions
        {
            Config = new Config(), Voice = voice, DataDir = d.Path, Jobs = new JobCli(d.Path), UseKeys = false,
            Link = new FakeLink((m, _) => m == "hud.set" ? null : throw new LinkNotConnectedException("no game")),
            Credentials = new MemoryCredentials(), Brain = brain,
            Log = (who, text) => { lock (rig!.Lines) rig.Lines.Add((who, text)); },
            // the line's own thread and message loop run, but no keyboard hook is installed
            ChatLine = (onEvent, closeVk) =>
            {
                rig!.Line = onEvent;
                return new TypeCapture(onEvent, closeVk) { InstallHook = _ => 1, RemoveHook = _ => { }, KeyDown = _ => false };
            },
        });
        rig = new Rig { C = c, Voice = voice, Brain = brain };
        return rig;
    }

    [Fact]
    public async Task A_push_to_talk_released_while_the_chat_line_is_open_ends_the_recording()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var d = new TempDir();
        var r = Make(d);
        var c = r.C;
        c.Start();
        try
        {
            Assert.True(await TestEnv.Eventually(() => r.Said("system", t => t == "microphone: Fake Mic")));
            c.Key("ptt", true);
            Assert.True(await TestEnv.Eventually(() => r.Voice.Mic.Recording && c.Hud.State.Mode == "listening"));
            c.Key("chat", true); // the chat line opens mid-recording
            Assert.True(await TestEnv.Eventually(() => r.Line is not null && c.Hud.State.Typed is not null));
            c.Key("ptt", false); // released while typing: dropped before, the recording ran on
            Assert.True(await TestEnv.Eventually(() => !r.Voice.Mic.Recording && c.Hud.State.Mode == "idle"));
            Assert.Equal(1, r.Voice.Mic.Ends);
            r.Line!("cancel", "");
            Assert.True(await TestEnv.Eventually(() => c.Hud.State.Typed is null));
            c.Key("ptt", true);
            c.Key("ptt", false);
            Assert.True(await TestEnv.Eventually(() => r.Heard("hello from the mic")));
            Assert.Equal(2, r.Voice.Mic.Begins);
        }
        finally
        {
            await c.StopAsync();
            c.Dispose();
        }
    }

    [Fact]
    public async Task A_microphone_failing_costs_one_turn_not_her_input()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var d = new TempDir();
        var r = Make(d);
        var c = r.C;
        c.Start();
        try
        {
            Assert.True(await TestEnv.Eventually(() => r.Said("system", t => t == "microphone: Fake Mic")));
            r.Voice.Mic.FailOnce = true;
            c.Key("ptt", true);
            c.Key("ptt", false);
            Assert.True(await TestEnv.Eventually(() => r.Said("error", t => t.Contains("unplugged"))));
            Assert.True(await TestEnv.Eventually(() => !r.Voice.Mic.Recording && c.Hud.State.Mode == "idle"));
            Assert.Contains("unplugged", c.Hud.State.Note);
            c.Send("still there?"); // the loop is alive
            Assert.True(await TestEnv.Eventually(() => r.Heard("still there?")));
            Assert.False(c.Completion.IsCompleted);
        }
        finally
        {
            await c.StopAsync();
            c.Dispose();
        }
    }
}

/// <summary>The chat line's hook, with stand-ins for SetWindowsHookEx and the keyboard state.</summary>
public class ChatLineTests
{
    [Fact]
    public async Task A_hook_that_comes_after_start_gave_up_is_taken_off()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var late = new ManualResetEventSlim();
        var removed = new List<IntPtr>();
        var cap = new TypeCapture((_, _) => { })
        {
            StartWait = TimeSpan.FromMilliseconds(50),
            InstallHook = _ =>
            {
                late.Wait(TimeSpan.FromSeconds(10)); // SetWindowsHookEx slow under load
                return 42;
            },
            RemoveHook = h => { lock (removed) removed.Add(h); },
            KeyDown = _ => false,
        };
        Assert.False(cap.Start());
        late.Set();
        Assert.True(await TestEnv.Eventually(() => { lock (removed) return removed.Contains(42); }));
    }

    [Fact]
    public void A_key_press_the_hook_never_saw_closes_the_line_as_lost()
    {
        // Windows removes a low-level hook that is slow to answer, without telling: the keys go to the game again
        // while the HUD still shows the line open.
        var down = new bool[256];
        var events = new List<(string, string)>();
        var cap = new TypeCapture((k, t) => events.Add((k, t))) { KeyDown = vk => down[vk] };
        cap.HookSaw(1000);
        cap.Watch(1100);
        down['A'] = true; // pressed, and the hook saw nothing since 1000
        cap.Watch(1500);
        cap.Watch(1900);
        Assert.Empty(events); // not at once: give it the time
        cap.Watch(2000);
        Assert.Equal([(TypeCapture.Lost, "")], events);
        cap.Watch(3000);
        Assert.Single(events);
    }

    [Fact]
    public void A_press_the_hook_saw_late_is_not_lost()
    {
        var down = new bool[256];
        var events = new List<(string, string)>();
        var cap = new TypeCapture((k, t) => events.Add((k, t))) { KeyDown = vk => down[vk] };
        cap.HookSaw(1000);
        down['A'] = true;
        cap.Watch(1500); // unseen so far
        cap.HookSaw(1600); // the hook had its turn
        cap.Watch(1700);
        cap.Watch(2500);
        down['A'] = false;
        cap.Watch(2600);
        down['B'] = true;
        cap.HookSaw(2650); // and this one it saw as it went down
        cap.Watch(2700);
        cap.Watch(3300);
        Assert.Empty(events);
    }
}
