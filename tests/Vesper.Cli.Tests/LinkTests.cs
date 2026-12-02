using System.IO.Pipes;
using System.Text;
using Vesper.Cli.Commands;
using Vesper.Core;
using Vesper.Core.Game;
using Vesper.Core.Json;
using Vesper.Core.Link;
using static Vesper.Cli.Tests.CliRunner;

namespace Vesper.Cli.Tests;

/// <summary>Vesper Link client, plugin install/enable and the live/mission commands, without the game.</summary>
[Collection("env")]
public class LinkTests
{
    [Fact]
    public void ClientSendsParamsAndRaisesLinkErrors()
    {
        var t = new FakeTransport(new()
        {
            ["grids.list"] = D(("count", 0L), ("grids", L())),
            ["mission.start"] = new LinkException("invalid mission:\n  drone: is required"),
        });
        using var c = new LinkClient(t);
        Assert.Equal("{\"count\": 0, \"grids\": []}", PyJson.Dumps(c.Call("grids.list", ("radius", 500L), ("near", null))));
        Assert.Equal("{\"radius\": 500}", PyJson.Dumps(t.Requests[0]["params"])); // None params are left out
        var e = Assert.Throws<LinkException>(() => c.Call("mission.start", ("spec", new JsonDict())));
        Assert.Contains("drone: is required", e.Message);
    }

    [Fact]
    public void ClientReportsAMissingPlugin()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var env = new EnvScope().Set("SE2_VESPER_PIPE", "se2-vesper-test-nobody-listens");
        using var c = new LinkClient();
        var e = Assert.Throws<LinkNotConnectedException>(() => c.Call("link.ping"));
        Assert.Contains("not running", e.Message);
    }

    [Fact]
    public async Task ClientTalksOverARealNamedPipe()
    {
        if (!OperatingSystem.IsWindows()) return;
        var name = $"se2-vesper-test-{Guid.NewGuid():N}";
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var serve = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync();
            var reader = new StreamReader(server, new UTF8Encoding(false));
            var req = (JsonDict)PyJson.Loads((await reader.ReadLineAsync())!)!;
            var reply = PyJson.Dumps(D(("id", req["id"]), ("ok", true), ("result", D(("pong", true), ("method", req["method"]))))) + "\n";
            await server.WriteAsync(Encoding.UTF8.GetBytes(reply));
            await server.FlushAsync();
        });
        using var env = new EnvScope().Set("SE2_VESPER_PIPE", name);
        using (var c = new LinkClient())
            Assert.Equal("{\"pong\": true, \"method\": \"link.ping\"}", PyJson.Dumps(c.Call("link.ping")));
        await serve.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task PipeLinkServesTheCompanion()
    {
        if (!OperatingSystem.IsWindows()) return;
        var t = new FakeTransport(new() { ["hud.set"] = D(("shown", true)), ["mission.status"] = new LinkException("no world loaded") });
        using var link = new PipeLink(() => new LinkClient(t));
        var r = await link.CallAsync("hud.set", new System.Text.Json.Nodes.JsonObject { ["state"] = new System.Text.Json.Nodes.JsonObject { ["visible"] = false }, ["x"] = null });
        Assert.Equal("{\"shown\":true}", r!.ToJsonString());
        Assert.Equal("{\"state\": {\"visible\": false}}", PyJson.Dumps(t.Requests[0]["params"]));
        var e = await Assert.ThrowsAsync<Vesper.Companion.Link.LinkException>(() => link.CallAsync("mission.status"));
        Assert.Equal("no world loaded", e.Message);
        using var nobody = new EnvScope().Set("SE2_VESPER_PIPE", "se2-vesper-test-nobody-listens");
        using var real = new PipeLink();
        await Assert.ThrowsAsync<Vesper.Companion.Link.LinkNotConnectedException>(() => real.CallAsync("link.status"));
    }

    // ------------------------------------------------------------------ enable / disable

    /// <summary>A fake install with the game's runtimeconfig, and a deployed plugin in its own folder.</summary>
    sealed class Game : IDisposable
    {
        readonly TempDir _tmp = new();
        readonly EnvScope _env = new();
        readonly IDisposable _pids;

        public Game()
        {
            Root = _tmp.Path;
            var install = _tmp["SpaceEngineers2"];
            Directory.CreateDirectory(Path.Combine(install, "GameData"));
            Directory.CreateDirectory(Path.Combine(install, "Game2"));
            Config = Path.Combine(install, "Game2", Plugin.RuntimeConfig);
            File.WriteAllText(Config, PyJson.Dumps(D(("runtimeOptions", D(("tfm", "net9.0"), ("configProperties", D(
                ("DEV_PLUGINS", "..\\Game2.ContentBuilder\\Game2.ContentBuilder.csproj"), ("System.GC.Server", true)))))), indent: 2));
            _env.Set("SE2_INSTALL_DIR", install).Set("SE2_VESPER_LINK", _tmp["runtime"]);
            Deploy = _tmp["Deploy"];
            Directory.CreateDirectory(Deploy);
            _env.Set("SE2_VESPER_PLUGIN", Deploy);
            _pids = Running.FakeGamePids(); // the real game may be running
            foreach (var f in Plugin.PluginFiles) File.WriteAllBytes(Path.Combine(Deploy, f), "MZ"u8.ToArray());
        }

        public string Root { get; }
        public string Config { get; }
        public string Deploy { get; }
        public string Text => File.ReadAllText(Config);

        public List<string> DevPlugins() =>
            ((string)((JsonDict)((JsonDict)((JsonDict)PyJson.Loads(Text)!)["runtimeOptions"]!)["configProperties"]!)["DEV_PLUGINS"]!).Split(';').ToList();

        public void Dispose()
        {
            _pids.Dispose();
            _env.Dispose();
            _tmp.Dispose();
        }
    }

    [Fact]
    public void EnableAppendsToDevPluginsAndDisableRestores()
    {
        using var game = new Game();
        var original = PyJson.Dumps(PyJson.Loads(game.Text));
        Assert.False(Plugin.IsEnabled());
        Assert.Equal("enabled", Plugin.SetEnabled(true));
        var entries = game.DevPlugins();
        Assert.Equal("..\\Game2.ContentBuilder\\Game2.ContentBuilder.csproj", entries[0]); // the game's own entry stays first
        Assert.Equal(Plugin.EntryPath(), entries[1]);
        Assert.Equal("SE2Vesper.Loader.dll", Path.GetFileName(Plugin.EntryPath())); // the guarded loader, never SE2Vesper.dll
        Assert.Contains("\"System.GC.Server\": true", game.Text);
        Assert.True(Plugin.IsEnabled());
        Assert.Equal("already enabled", Plugin.SetEnabled(true));
        Assert.True(File.Exists(game.Config + Plugin.BackupSuffix));
        Assert.Equal("disabled", Plugin.SetEnabled(false));
        Assert.Equal(original, PyJson.Dumps(PyJson.Loads(game.Text)));
    }

    [Fact]
    public void EnableReplacesThePre02Entry()
    {
        using var game = new Game();
        // an old <SE2>/VesperLink/VesperLink.dll entry would load the old plugin next to the new one: it goes
        var old = Path.Combine(game.Root, "SpaceEngineers2", "VesperLink", "VesperLink.dll");
        File.WriteAllText(game.Config, game.Text.Replace("Game2.ContentBuilder.csproj\"", "Game2.ContentBuilder.csproj;" + old.Replace("\\", "\\\\") + "\""));
        Assert.Contains(old, game.DevPlugins());
        Assert.Equal("enabled", Plugin.SetEnabled(true));
        var entries = game.DevPlugins();
        Assert.DoesNotContain(old, entries);
        Assert.Equal(Plugin.EntryPath(), entries[^1]);
        Plugin.SetEnabled(false);
        Assert.DoesNotContain("VesperLink", game.Text);
        Assert.DoesNotContain("SE2Vesper", game.Text);
    }

    [Fact]
    public void EnableRefusesWithoutThePluginFiles()
    {
        using var game = new Game();
        File.Delete(Path.Combine(Plugin.InstallDir(), Plugin.EntryDll));
        var e = Assert.Throws<PluginException>(() => Plugin.SetEnabled(true));
        Assert.Contains("not installed", e.Message);
    }

    [Fact]
    public void UninstallDisablesBeforeRemovingAndClearsTheOldInstall()
    {
        using var game = new Game();
        var old = Path.Combine(game.Root, "SpaceEngineers2", "VesperLink");
        Directory.CreateDirectory(old);
        foreach (var f in new[] { "VesperLink.dll", "VesperLink.Game.dll", "link.log" }) File.WriteAllBytes(Path.Combine(old, f), "MZ"u8.ToArray());
        Plugin.SetEnabled(true);
        var done = Plugin.Uninstall();
        Assert.Contains("disabled", done);
        Assert.False(File.Exists(Plugin.EntryPath()));
        Assert.DoesNotContain(Plugin.PluginFiles, f => File.Exists(Path.Combine(Plugin.InstallDir(), f)));
        Assert.DoesNotContain("SE2Vesper", game.Text);
        Assert.False(File.Exists(Path.Combine(old, "VesperLink.dll")));
        Assert.True(File.Exists(Path.Combine(old, "link.log"))); // old logs stay
        Assert.Null(Plugin.LegacyFolder());
    }

    [Fact]
    public void RemovingTheOldInstallDropsItsDevPluginsEntryFirst()
    {
        // a DEV_PLUGINS entry whose file is gone stops the game at startup: never leave one behind
        using var game = new Game();
        var old = Path.Combine(game.Root, "SpaceEngineers2", "VesperLink");
        Directory.CreateDirectory(old);
        File.WriteAllBytes(Path.Combine(old, "VesperLink.dll"), "MZ"u8.ToArray());
        File.WriteAllText(Path.Combine(old, "link.log"), "old log");
        var oldDll = Path.Combine(old, "VesperLink.dll");
        File.WriteAllText(game.Config, game.Text.Replace("Game2.ContentBuilder.csproj\"", "Game2.ContentBuilder.csproj;" + oldDll.Replace("\\", "\\\\") + "\""));
        var done = Plugin.RemoveLegacy();
        Assert.Contains("removed the old Vesper Link install", done[0]);
        Assert.Equal(["..\\Game2.ContentBuilder\\Game2.ContentBuilder.csproj"], game.DevPlugins());
        Assert.False(File.Exists(oldDll));
        Assert.True(File.Exists(Path.Combine(old, "link.log")));
        Assert.Empty(Plugin.RemoveLegacy());
    }

    [Fact]
    public void RuntimeFilesLiveInThePrototypesAppdataFolder()
    {
        // logs, status.json and switches: %APPDATA%/SpaceEngineers2/Vesper wherever the DLLs are, never SE2_DATA_DIR
        if (!OperatingSystem.IsWindows()) return;
        using var tmp = new TempDir();
        using var env = new EnvScope().Set("SE2_VESPER_LINK", null).Set("APPDATA", tmp["Roaming"]).Set("SE2_DATA_DIR", tmp["copy-of-saves"]);
        Assert.Equal(Path.Combine(tmp["Roaming"], "SpaceEngineers2", "Vesper"), Paths.LinkDir());
    }

    [Fact]
    public void ASourceCheckoutDeploysToPluginBinDeploy()
    {
        using var env = new EnvScope().Set("SE2_VESPER_PLUGIN", null);
        Assert.NotNull(Plugin.SourceDir()); // the tests run from the repo
        Assert.Equal(Path.Combine(Plugin.SourceDir()!, "bin", "Deploy"), Plugin.InstallDir());
    }

    [Fact]
    public void InstallCopiesThePluginAndTheHoloBlock()
    {
        using var game = new Game();
        var build = Path.Combine(game.Root, "build");
        Directory.CreateDirectory(build);
        foreach (var f in Plugin.PluginFiles) File.WriteAllBytes(Path.Combine(build, f), "new"u8.ToArray());
        File.WriteAllBytes(Path.Combine(Plugin.InstallDir(), "SE2Vesper.pdb"), "stale"u8.ToArray());
        var copied = Plugin.InstallFrom(build);
        // the plugin files, then the Vesper Holo Table block's content project (from SE2Vesper/content)
        Assert.Equal(Plugin.PluginFiles.Length + 1, copied.Count);
        Assert.True(File.Exists(Path.Combine(Plugin.InstallDir(), Plugin.HoloProject, "VesperHolo.vrgproj")));
        Assert.Equal("new", File.ReadAllText(Path.Combine(Plugin.InstallDir(), Plugin.EntryDll)));
        Assert.False(File.Exists(Path.Combine(Plugin.InstallDir(), "SE2Vesper.pdb"))); // a pdb from another build would not match
    }

    [Fact]
    public void InstallRefusesWhileTheGameRuns()
    {
        using var game = new Game();
        using var pids = Running.FakeGamePids(1234);
        var e = Assert.Throws<PluginException>(() => Plugin.InstallFrom(game.Root));
        Assert.Contains("running", e.Message);
    }

    [Fact]
    public void LinkStatusExplainsWhatIsMissing()
    {
        using var game = new Game();
        using var nobody = new EnvScope().Set("SE2_VESPER_PIPE", "se2-vesper-test-nobody-listens");
        File.Delete(Path.Combine(Plugin.InstallDir(), Plugin.EntryDll));
        var r = Run(["link", "status"]);
        Assert.Equal(0, r.Code);
        Assert.Contains("not built", r.Out);
        Assert.Contains("vesper link install", r.Out);
        Assert.Contains("runtime files and logs:", r.Out);
    }

    [Fact]
    public void LinkStatusFromTheReleaseZipNamesItsFolder()
    {
        using var game = new Game();
        using var zip = new TempDir();
        foreach (var f in Plugin.PluginFiles) File.WriteAllBytes(zip[f], "MZ"u8.ToArray());
        File.WriteAllText(zip["launch.cmd"], "");
        using var env = new EnvScope().Set("SE2_VESPER_PLUGIN", null).Set("SE2_VESPER_PIPE", "se2-vesper-test-nobody-listens");
        // vesper.exe's folder as .NET gives it, with a trailing separator
        using var at = Install.UseBase(zip.Path + Path.DirectorySeparatorChar);
        var r = Run(["--json", "link", "status"]);
        Assert.Equal(0, r.Code);
        var status = (JsonDict)PyJson.Loads(r.Out)!;
        Assert.Equal(true, status["installed"]);
        Assert.Equal(zip.Path, status["install_dir"]);
    }

    [Fact]
    public void LinkInstallEnableAndAutoloadAgainstTempFolders()
    {
        using var game = new Game();
        var build = Path.Combine(game.Root, "build");
        Directory.CreateDirectory(build);
        foreach (var f in Plugin.PluginFiles) File.WriteAllBytes(Path.Combine(build, f), "new"u8.ToArray());
        var r = Run(["link", "install", "--from-dir", build]);
        Assert.Equal(0, r.Code);
        Assert.Contains($"installed {Plugin.PluginFiles.Length + 1} files to {game.Deploy}", r.Out); // + the holo block
        Assert.Contains("enabled in", r.Out);
        Assert.True(Plugin.IsEnabled());
        r = Run(["link", "disable", "--soft"]);
        Assert.True(File.Exists(Path.Combine(game.Root, "runtime", "disabled")));
        r = Run(["link", "enable"]);
        Assert.StartsWith("already enabled", r.Out);
        Assert.False(File.Exists(Path.Combine(game.Root, "runtime", "disabled")));
        r = Run(["--json", "link", "autoload"]);
        Assert.Equal("continue\r\n", File.ReadAllText(Path.Combine(game.Root, "runtime", "autoload")).Replace("\r\n", "\r\n"));
        Assert.Contains("\"file\":", r.Out);
    }

    // ------------------------------------------------------------------ live and mission commands

    static readonly JsonDict Grid = D(
        ("ship", D(("id", "144115188075855873"), ("name", "Scout"), ("position", L(10L, 20L, 30L)), ("orientation", L(0L, 0L, 0L, 1L)),
            ("linear_velocity", L(0L, 0L, 0L)), ("angular_velocity", L(0L, 0L, 0L)), ("mass", 8000L),
            ("max_thrust", D(("positive", L(6e4, 9e4, 6e4)), ("negative", L(6e4, 6e4, 1.2e5)))), ("max_torque", 4e5),
            ("dampeners", true), ("battery", 0.8), ("radius", 6L), ("block_count", 60L))),
        ("connectors", L(D(("id", "1"), ("name", "Connector"), ("status", "connected"), ("other_grid_id", "2")))),
        ("ore_detectors", L(D(("id", "3"), ("name", "Ore Detector"), ("range", 350L), ("working", true)))));

    [Fact]
    public void LiveGridSummarisesAShip()
    {
        var r = Run(["live", "grid", "Scout"], new FakeTransport(new() { ["grid.info"] = Grid }));
        Assert.Equal(0, r.Code);
        Assert.Contains("Scout", r.Out);
        Assert.Contains("battery 80%", r.Out);
        Assert.Contains("fwd 120  back 60  up 90", r.Out);
        Assert.Contains("ore detector Ore Detector: range 350 m", r.Out);
        Assert.Contains("full speed 300 m/s: 20 s and 3.0 km of forward burn (15.0 m/s²)", r.Out);
    }

    [Fact]
    public void MissionSurveyBuildsChecksAndStarts()
    {
        var check = D(("ok", true), ("errors", L()), ("warnings", L("the mission does not end docked")), ("drone", "Scout"), ("home", "dock Base/Dock"),
            ("steps", L(D(("step", 1L), ("kind", "undock"), ("summary", "unlock and back out 16 m"), ("distance", 16L), ("seconds", 8L)),
                D(("step", 2L), ("kind", "survey"), ("summary", "survey asteroid-1: 12 waypoints"), ("distance", 5400L), ("seconds", 400L), ("waypoints", 12L)))),
            ("distance", 5416L), ("seconds", 408L));
        var status = D(("id", "m1"), ("name", "Ore survey"), ("drone", "Scout"), ("state", "running"), ("step", 1L), ("step_count", 4L),
            ("activity", "undock"), ("elapsed", 0L), ("speed", 0L), ("battery", 0.8), ("finds", 0L));
        var t = new FakeTransport(new() { ["mission.check"] = check, ["mission.start"] = status });
        var r = Run(["mission", "survey", "Scout", "--cap", "120", "--start"], t);
        Assert.Equal(0, r.Code);
        Assert.Contains("OK: Scout", r.Out);
        Assert.Contains("12 waypoints", r.Out);
        Assert.Contains("m1 Ore survey on Scout: running", r.Out);
        var spec = (JsonDict)((JsonDict)t.Requests[0]["params"]!)["spec"]!;
        Assert.Equal(["undock", "survey", "return_home", "dock"], ((List<object?>)spec["steps"]!).Select(s => (string)((JsonDict)s!)["do"]!));
        Assert.Equal("{\"do\": \"survey\", \"asteroid\": \"nearest\", \"cap\": 120.0}", PyJson.Dumps(((List<object?>)spec["steps"]!)[1]));
        Assert.Equal(["mission.check", "mission.start"], t.Requests.Select(x => (string)x["method"]!));
    }

    [Fact]
    public void MissionSurveyDoesNotStartAFailingCheck()
    {
        var t = new FakeTransport(new() { ["mission.check"] = D(("ok", false), ("errors", L("step 2 (survey): Scout has no ore detector")), ("warnings", L()), ("steps", L())) });
        var r = Run(["mission", "survey", "Scout", "--start"], t);
        Assert.Equal(0, r.Code);
        Assert.Contains("no ore detector", r.Out);
        Assert.Equal(["mission.check"], t.Requests.Select(x => (string)x["method"]!));
    }

    [Fact]
    public void LinkErrorsBecomeCliErrors()
    {
        var t = new FakeTransport(new() { ["mission.status"] = new LinkException("no missions yet") });
        var r = Run(["mission", "status", "m9"], t);
        Assert.Equal(1, r.Code);
        Assert.Contains("no missions yet", r.Err);
        r = Run(["--json", "mission", "status", "m9"], t);
        Assert.Equal(1, r.Code);
        Assert.Equal("{\"error\": \"no missions yet\", \"type\": \"LinkError\"}\n", r.Out);
    }

    [Fact]
    public void MissionExampleIsAValidSpecShape()
    {
        foreach (var spec in new[] { MissionCommands.Example(), MissionCommands.SurveySpec("Scout") })
        {
            Assert.True(Py.Truthy(spec["drone"]) && Py.Truthy(spec["steps"]));
            Assert.All((List<object?>)spec["steps"]!, s => Assert.True(((JsonDict)s!).ContainsKey("do")));
        }
    }
}
