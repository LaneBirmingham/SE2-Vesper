using Vesper.Cli.Commands;
using Vesper.Core.Game;
using Vesper.Core.Json;
using Vesper.Core.Link;
using static Vesper.Cli.Tests.CliRunner;

namespace Vesper.Cli.Tests;

/// <summary>The SE2 Launcher sources and publishing.</summary>
public class LauncherTests
{
    [Fact]
    public void LauncherSourcesAreFound()
    {
        var src = Launcher.SourceDir();
        Assert.NotNull(src);
        Assert.True(Directory.Exists(Path.Combine(src, "src", "SE2Launcher.Core")));
    }

    [Fact]
    public void NeedsPublishFollowsSourceTimes()
    {
        using var tmp = new TempDir();
        var src = tmp["launcher"];
        var cs = Path.Combine(src, "src", "App", "A.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(cs)!);
        File.WriteAllText(cs, "x");
        Assert.True(Launcher.NeedsPublish(src)); // nothing published yet

        var exe = Path.Combine(Launcher.DistDir(src), Launcher.Exe);
        Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
        File.WriteAllText(exe, "x");
        var later = DateTime.UtcNow.AddSeconds(10);
        File.SetLastWriteTimeUtc(exe, later);
        Assert.False(Launcher.NeedsPublish(src));

        var bin = Path.Combine(src, "src", "App", "bin", "B.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(bin)!);
        File.WriteAllText(bin, "build output is ignored");
        File.SetLastWriteTimeUtc(bin, later.AddSeconds(10));
        Assert.False(Launcher.NeedsPublish(src));

        File.SetLastWriteTimeUtc(cs, later.AddSeconds(10));
        Assert.True(Launcher.NeedsPublish(src));
    }
}

/// <summary>The agent skill: packaged source, repo copies in sync, installer.</summary>
public class SkillTests
{
    static string Root => Install.RepoRoot()!;
    static string Src => Path.Combine(Root, "skill", "se2-vesper");

    static Dictionary<string, string> Files(string d) =>
        Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories)
            .ToDictionary(p => Path.GetRelativePath(d, p), p => Convert.ToHexString(File.ReadAllBytes(p)));

    [Fact]
    public void SkillFrontmatter()
    {
        var text = File.ReadAllText(Path.Combine(Src, "SKILL.md")).ReplaceLineEndings("\n");
        Assert.StartsWith("---\nname: se2-vesper\ndescription: ", text);
        foreach (var r in new[] { "references/layouts.md", "references/internals.md", "references/live-missions.md" })
        {
            Assert.Contains(r, text);
            Assert.True(File.Exists(Path.Combine(Src, r)));
        }
    }

    [Fact]
    public void RepoCopiesInSync()
    {
        // run `vesper.cmd install-skill --project` after editing skill/se2-vesper
        foreach (var copy in new[] { Path.Combine(Root, ".claude", "skills", "se2-vesper"), Path.Combine(Root, ".agents", "skills", "se2-vesper") })
            Assert.Equal(Files(Src), Files(copy));
    }

    [Fact]
    public void InstallWritesCommandNote()
    {
        using var tmp = new TempDir();
        var dest = SkillCommands.InstallTo(tmp.Path, "On this machine run it as: `x`");
        var text = File.ReadAllText(Path.Combine(dest, "SKILL.md"));
        Assert.Contains("On this machine run it as: `x`", text);
        Assert.DoesNotContain("<!-- vesper-command -->", text);
    }

    [Fact]
    public void TheBuiltInCopyIsTheSource()
    {
        // vesper.exe carries the skill for installs outside a checkout
        var asm = typeof(SkillCommands).Assembly;
        var names = asm.GetManifestResourceNames().Where(n => n.StartsWith("skill/", StringComparison.Ordinal))
            .Select(n => n["skill/".Length..].Replace('\\', '/')).Order(StringComparer.Ordinal);
        Assert.Equal(SkillCommands.Files().Select(f => f.Path), names);
    }
}

/// <summary><c>vesper companion setup</c> says how she talks and where her background jobs run.</summary>
[Collection("env")]
public class SetupTests
{
    [Fact]
    public void JobsAreFoundNextToVesperExeAsInTheReleaseZip()
    {
        using var home = new TempDir();
        using var zip = new TempDir();
        File.WriteAllText(zip["vesper.exe"], "");
        Directory.CreateDirectory(zip["workspace"]);
        File.WriteAllText(Path.Combine(zip["workspace"], "AGENTS.md"), "");
        using var env = new EnvScope().Set("SE2_VESPER_HOME", home.Path).Set("VESPER_API_KEY", "test");
        using var at = Install.UseBase(zip.Path);
        var r = Run(["companion", "setup", "--json"]);
        Assert.Equal(0, r.Code);
        var jobs = (JsonDict)((JsonDict)PyJson.Loads(r.Out)!)["jobs"]!;
        Assert.Equal(zip["workspace"], jobs["workspace"]);
        Assert.Equal(zip["vesper.exe"], jobs["cli"]);
        Assert.False(File.Exists(home["companion.json"])); // showing the settings writes nothing

        var text = Run(["companion", "setup"]).Out;
        Assert.Contains($"settings: {home["companion.json"]}", text);
    }
}

/// <summary><c>vesper companion window</c> opens the settings page of the companion running in the game.</summary>
[Collection("env")]
public class WindowTests
{
    static void Page(TempDir home, string url, int pid) =>
        File.WriteAllText(home["settings_page.json"], PyJson.Dumps(D(("url", url), ("pid", (long)pid), ("started", "2026-12-02T08:00:00"))));

    [Fact]
    public void OpensTheRunningPage()
    {
        using var home = new TempDir();
        using var env = new EnvScope().Set("SE2_VESPER_HOME", home.Path);
        Page(home, "http://127.0.0.1:41987/?t=abc", Environment.ProcessId);
        var opened = new List<string>();
        var r = Run(["companion", "window"], openUrl: opened.Add);
        Assert.Equal(0, r.Code);
        Assert.Equal("Vesper's settings page: http://127.0.0.1:41987/?t=abc\n", r.Out);
        Assert.Equal(["http://127.0.0.1:41987/?t=abc"], opened);
    }

    [Fact]
    public void SaysSheIsNotRunningWithoutALivePage()
    {
        using var home = new TempDir();
        using var env = new EnvScope().Set("SE2_VESPER_HOME", home.Path);
        var r = Run(["companion", "window"]);
        Assert.Equal(1, r.Code);
        Assert.StartsWith("Vesper is not running in the game", r.Err);

        Page(home, "http://127.0.0.1:41987/", int.MaxValue); // the process that served it is gone
        Assert.Equal(1, Run(["companion", "window"]).Code);

        Page(home, "https://example.com/", Environment.ProcessId); // only a page on this PC is opened
        Assert.Equal(1, Run(["companion", "window"]).Code);
    }
}

/// <summary><c>vesper perf</c> (Python: the perf tests in tests/test_companion.py).</summary>
public class PerfTests
{
    [Fact]
    public void SwitchesExplainAnOldPlugin()
    {
        using var tmp = new TempDir();
        var sent = new List<(string, string)>();
        var problems = PerfCommands.Switch(false, ["hud", "voice"], (m, p) =>
        {
            sent.Add((m, PyJson.Dumps(p.ToDictionary(x => x.Item1, x => x.Item2))));
            throw new LinkException("unknown method \"link.features\"");
        }, tmp["companion.json"]);
        Assert.Equal([("link.features", "{\"hud\": false}")], sent);
        Assert.Contains("older than this switch", problems[0]);
        Assert.True(Vesper.Companion.Config.Load(tmp["companion.json"]).Paused);
    }

    [Fact]
    public void DescribesTheGamesPace()
    {
        var st = D(("link", D(("features", D(("holo", false), ("hud", true))),
                ("pace", D(("frame", D(("beats", 590L), ("per_second", 59.2), ("avg_ms", 16.9), ("max_ms", 140.0), ("over50_ms", 3L), ("over100_ms", 1L))))),
                ("perf", D(("tick", D(("count", 600L), ("avg_ms", 0.02), ("max_ms", 3.2), ("over2_ms", 1L), ("over8_ms", 0L))))),
                ("gc", D(("gen0", 4L), ("gen1", 1L), ("gen2", 0L), ("pause_ms", 12.5), ("max_pause_ms", 6.1))))),
            ("companion", D(("pid", 42L), ("cpu_percent", 3.0), ("paused", true))));
        var text = PerfCommands.Describe(st);
        foreach (var s in new[] { "holo OFF, HUD on", "59.2/s", "worst  140.0 ms", ">100 ms 1", "per tick avg 0.020 ms", "clean-ups (.NET GC, last 10 s): 5 (0 full), 12.5 ms paused", "companion: OFF (paused), 3% of one core" })
            Assert.Contains(s, text);
    }

    [Fact]
    public void UnknownPartsExitWithAMessage()
    {
        var r = Run(["perf", "on", "holo", "lasers"]);
        Assert.Equal(1, r.Code);
        Assert.Equal("unknown part 'lasers': one of holo, hud, voice, all\n", r.Err);
    }
}

/// <summary>Is the game running and which world it has loaded (Python: the game detection tests in tests/test_world.py).</summary>
[Collection("env")]
public class RunningTests
{
    const string LogHead = "2026-11-23 19:00:40.476 - Main Thread ->  ";

    static string Log(params string[] lines) => string.Concat(lines.Select(x => LogHead + x + "\n"));

    static readonly string[] Startup = ["GameAppComponent.TransitionToMainMenu() - START", "TransitionToMenu listener activated: WorldLoadedNotifierComponent"];
    static readonly string[] Load = ["LoadGameAsync  save:Test World saveBackup: mods:", "Loading save Test World - version: 4.0.0.3169 "];
    static readonly string[] Leave = ["InGameMenu - player requested return to main menu", "GameAppComponent.Disconnect() - BEGIN", "GameAppComponent.TransitionToMainMenu() - START"];

    public static IEnumerable<object[]> Cases() =>
    [
        [Array.Empty<string>(), "starting", Array.Empty<string>()],
        [Startup, "menu", Array.Empty<string>()],
        [Startup.Concat(Load).ToArray(), "world", new[] { "test world" }],
        [Startup.Concat(Load).Concat(Leave).ToArray(), "leaving", new[] { "test world" }],
        [Startup.Concat(Load).Concat(Leave).Concat(Startup[1..]).ToArray(), "menu", Array.Empty<string>()],
        [Startup.Concat(Load).Append("[Saving] Finished save Renamed World: Success").ToArray(), "world", new[] { "test world", "renamed world" }],
        [Startup.Concat(["LoadGameAsync  save:Test World saveBackup:.autosaves\\3 mods:", "Loading save Test World_0 - version: 4.0.0.3169 "]).ToArray(),
            "world", new[] { "test world", "test world_0" }],
        [Startup.Concat(["LoadGameAsync ScenarioNameCRF save:$Content:CRF saveBackup: mods:", "[Saving] Starting autosave Concordia 1"]).ToArray(),
            "world", new[] { "$content:crf", "concordia 1" }],
        [Startup.Concat(Load).Append("LOADING_TIME|ApplicationExit|2133.6").ToArray(), "exiting", new[] { "test world" }],
    ];

    [Theory]
    [MemberData(nameof(Cases))]
    public void ParseLog(string[] lines, string state, string[] worlds)
    {
        var (gotState, gotWorlds) = Running.ParseLog(Log(lines));
        Assert.Equal(state, gotState);
        Assert.Subset(gotWorlds, worlds.ToHashSet());
    }

    [Fact]
    public void LauncherProcessIsNotAGameClient()
    {
        // Steam starts SpaceEngineers2.exe, which starts the real client as a child and stays alive without a log
        Assert.Equal([22776], Running.ClientPids([(4804, 14068), (22776, 4804)]));
        Assert.Equal([22776], Running.ClientPids([(22776, 1)])); // started directly
        Assert.Empty(Running.ClientPids([]));
        Assert.All(Running.GameProcesses(), p => Assert.True(p.Pid > 0)); // the OS listing works here
    }

    sealed class FakeGame : IDisposable
    {
        readonly TempDir _tmp = new();
        readonly EnvScope _env = new();
        IDisposable? _pids;

        public FakeGame() => _env.Set("SE2_DATA_DIR", _tmp.Path);

        public void Run(string? text, int pid = 4242)
        {
            _pids?.Dispose();
            _pids = Running.FakeGamePids(pid);
            var logs = Path.Combine(_tmp.Path, "Temp", "Logs");
            Directory.CreateDirectory(logs);
            if (text is not null) File.WriteAllText(Path.Combine(logs, $"SpaceEngineers2_261123_190031_431_{pid}.log"), text);
        }

        public void Dispose()
        {
            _pids?.Dispose();
            _env.Dispose();
            _tmp.Dispose();
        }
    }

    [Fact]
    public void CheckWorldNotLoaded()
    {
        string[] names = ["Test World"];
        using var none = Running.FakeGamePids();
        Assert.True(Running.CheckWorldNotLoaded(names).Ok); // not running
        using var game = new FakeGame();
        game.Run(Log(Startup));
        Assert.True(Running.CheckWorldNotLoaded(names).Ok); // main menu
        game.Run(Log([.. Startup, .. Load]));
        var chk = Running.CheckWorldNotLoaded(names);
        Assert.False(chk.Ok);
        Assert.Contains("loaded", chk.Message);
        Assert.True(Running.CheckWorldNotLoaded(["Other World"]).Ok); // playing another world is fine
        game.Run(Log([.. Startup, .. Load, .. Leave]));
        Assert.False(Running.CheckWorldNotLoaded(names).Ok); // still finishing its last save
        game.Run(Log([.. Startup, .. Load, .. Leave, Startup[1]]));
        Assert.True(Running.CheckWorldNotLoaded(names).Ok);
    }

    [Fact]
    public void UnknownGameStateBlocks()
    {
        using var game = new FakeGame();
        game.Run(null); // running, but no log for its pid
        var chk = Running.CheckWorldNotLoaded(["Test World"]);
        Assert.False(chk.Ok);
        Assert.Contains("unknown", chk.Message);
        game.Run(Log("Info: something the parser does not know"));
        Assert.False(Running.CheckWorldNotLoaded(["Test World"]).Ok); // still starting up
    }

    [Fact]
    public void GameCommandSaysNotRunning()
    {
        using var none = Running.FakeGamePids();
        var r = Run(["game"]);
        Assert.Equal(0, r.Code);
        Assert.Equal("Space Engineers 2 is not running\n", r.Out);
        Assert.Equal("[]\n", Run(["--json", "game"]).Out);
    }
}

/// <summary>The argparse port and the f-string formatting the output relies on.</summary>
public class ParserTests
{
    [Theory]
    [InlineData(0.5, 0, "0")]
    [InlineData(1.5, 0, "2")]
    [InlineData(2.5, 0, "2")]
    [InlineData(0.125, 2, "0.12")]
    [InlineData(0.375, 2, "0.38")]
    [InlineData(2.675, 2, "2.67")] // 2.67499999... in binary
    [InlineData(-0.4, 0, "-0")]
    [InlineData(1e22, 1, "10000000000000000000000.0")]
    [InlineData(123.456, 3, "123.456")]
    public void FixedRoundsLikePython(double x, int digits, string expected) => Assert.Equal(expected, Py.F(x, digits));

    [Fact]
    public void ParseErrorsLookLikeArgparse()
    {
        var r = Run(["live", "mark", "Base", "1", "x", "3"]);
        Assert.Equal(2, r.Code);
        Assert.Equal("usage: vesper live mark [-h] [--description DESCRIPTION] name x y z\n" +
                     "vesper live mark: error: argument y: invalid float value: 'x'\n", r.Err);
        r = Run(["holo", "focus", "1", "-2", "3", "--rad", "50"], new FakeTransport(new() { ["holo.focus"] = D(("label", "here"), ("radius", 50L)) }));
        Assert.Equal(0, r.Code); // negative numbers are positionals, --rad abbreviates --radius
        Assert.Equal("showing here out to 50 m\n", r.Out);
        r = Run(["mission", "events", "--bogus", "5"]);
        Assert.Equal(2, r.Code); // unknown flags are reported by the top parser, like argparse does
        Assert.Equal("usage: vesper [-h] [--json] [--version] COMMAND ...\nvesper: error: unrecognized arguments: --bogus\n", r.Err);
    }

    [Fact]
    public void JsonIsAcceptedAnywhere()
    {
        var t = new FakeTransport(new() { ["mission.status"] = D(("missions", L())) });
        Assert.Equal("{\n \"missions\": []\n}\n", Run(["mission", "--json", "status"], t).Out);
        Assert.Equal("no missions\n", Run(["mission", "status"], t).Out);
    }

    // the texts are CPython 3.13's
    [Theory]
    [InlineData("C3 28", "can't decode byte 0xc3 in position 0: invalid continuation byte")]
    [InlineData("E2 82 28", "can't decode bytes in position 0-1: invalid continuation byte")]
    [InlineData("E2 82", "can't decode bytes in position 0-1: unexpected end of data")]
    [InlineData("C3", "can't decode byte 0xc3 in position 0: unexpected end of data")]
    [InlineData("E0 80", "can't decode byte 0xe0 in position 0: invalid continuation byte")]
    [InlineData("ED A0 80", "can't decode byte 0xed in position 0: invalid continuation byte")]
    [InlineData("F4 90 80 80", "can't decode byte 0xf4 in position 0: invalid continuation byte")]
    [InlineData("61 62 FF", "can't decode byte 0xff in position 2: invalid start byte")]
    [InlineData("F0 9F 98", "can't decode bytes in position 0-2: unexpected end of data")]
    public void Utf8ErrorsReadLikePython(string hex, string expected)
    {
        var e = Assert.Throws<PyUnicodeDecodeError>(() => Py.DecodeUtf8(Convert.FromHexString(hex.Replace(" ", ""))));
        Assert.Equal("'utf-8' codec " + expected, e.Message);
    }

    [Fact]
    public void FileErrorsReadLikePython()
    {
        using var tmp = new TempDir();
        var e = Assert.Throws<PyFileNotFoundException>(() => PyPath.WriteText(Path.Combine(tmp.Path, "nofolder", "x.json"), "x"));
        Assert.Equal($"[Errno 2] No such file or directory: {PyJson.ReprString(Path.Combine(tmp.Path, "nofolder", "x.json"))}", e.Message);
    }
}
