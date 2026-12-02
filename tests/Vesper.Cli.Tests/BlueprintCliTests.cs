using Vesper.Core;
using Vesper.Core.Game;
using Vesper.Core.Json;
using Vesper.Core.Link;
using Vesper.Core.Model;
using static Vesper.Cli.Tests.CliRunner;

namespace Vesper.Cli.Tests;

/// <summary>Skipped without a Space Engineers 2 install (the Python tests' <c>catalog</c> fixture skips too).</summary>
public sealed class CatalogFactAttribute : FactAttribute
{
    static readonly Lazy<string?> Missing = new(() =>
    {
        try
        {
            Catalog.Load();
            return null;
        }
        catch (Exception e) when (e is NotFoundException or FileNotFoundException or DirectoryNotFoundException)
        {
            return $"SE2 install not available: {e.Message}";
        }
    });

    public CatalogFactAttribute()
    {
        if (Missing.Value is { } why) Skip = why;
    }
}

/// <summary>The blueprint and world commands end to end, on copies of the fixture blueprints (Python: the CLI tests
/// of tests/test_spec_cli.py and tests/test_world.py).</summary>
[Collection("env")]
public sealed class BlueprintCliTests : IDisposable
{
    static string Fixtures => Path.Combine(Install.RepoRoot()!, "tests", "fixtures");

    readonly TempDir _tmp = new();
    readonly EnvScope _env = new();
    readonly IDisposable _pids = Running.FakeGamePids(); // the real game may be running
    readonly string _data;

    public BlueprintCliTests()
    {
        _data = _tmp["SpaceEngineers2"];
        CopyDir(Path.Combine(Fixtures, "blueprints"), Path.Combine(_data, "AppData", "Blueprints"));
        _env.Set("SE2_DATA_DIR", _data);
    }

    public void Dispose()
    {
        _pids.Dispose();
        _env.Dispose();
        _tmp.Dispose();
    }

    static void CopyDir(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var f in Directory.GetFiles(src)) File.Copy(f, Path.Combine(dst, Path.GetFileName(f)));
        foreach (var d in Directory.GetDirectories(src)) CopyDir(d, Path.Combine(dst, Path.GetFileName(d)));
    }

    /// <summary><c>run(capsys, *argv)</c>: the exit code and the --json output.</summary>
    static (int Code, object? Json) J(params string[] argv)
    {
        var r = Run(["--json", .. argv]);
        return (r.Code, r.Out.Trim().Length > 0 ? PyJson.Loads(r.Out) : null);
    }

    static object? At(object? v, params object[] path)
    {
        foreach (var p in path) v = p is int i ? ((List<object?>)v!)[i] : ((JsonDict)v!)[(string)p];
        return v;
    }

    /// <summary>conftest.make_world: a world save holding a fixture blueprint's bundle.</summary>
    string MakeWorld(string name = "Test World", string source = "Bullfrog SG-31 Grinder")
    {
        var world = Path.Combine(_data, "AppData", "SaveGames", name);
        Directory.CreateDirectory(world);
        File.Copy(Path.Combine(Fixtures, "blueprints", source, "grid.json.vrb"), Path.Combine(world, "savegame.vrb"));
        var info = D(("$Type", "VRage:Keen.VRage.Library.Filesystem.StorageManagers.ContainerInfo`1<...>"),
            ("$Value", D(("Meta", D(("DisplayName", name), ("SaveGameCreationTimeInTicks", 639310174531147591L), ("SaveKind", "Manual"))),
                ("AdditionalData", D()))));
        File.WriteAllText(Path.Combine(world, ".container-info"), PyJson.Dumps(info));
        Directory.CreateDirectory(Path.Combine(_data, "Temp", "Logs"));
        return world;
    }

    [CatalogFact]
    public void ReadCommands()
    {
        var (code, bps) = J("blueprints");
        Assert.Equal(0, code);
        Assert.Superset(new HashSet<string> { "Bullfrog SG-31 Grinder", "Grasshopper" }, ((List<object?>)bps!).Select(b => (string)At(b, "name")!).ToHashSet());
        var (c2, info) = J("info", "bullfrog");
        Assert.Equal(0, c2);
        Assert.Equal(6L, At(info, "grids", 0, "thrusters_by_push_direction", "Up"));
        var (c3, acts) = J("actions", "bullfrog", "type=landing");
        Assert.Equal(0, c3);
        Assert.Subset(((List<object?>)acts!).Select(a => (string)At(a, "action")!).ToHashSet(), new HashSet<string> { "Magnetic.Lock", "Magnetic.Unlock" });
    }

    [CatalogFact]
    public void EditFlow()
    {
        var (code, rep) = J("group", "set", "bullfrog", "Lift", "thrust=up");
        Assert.Equal(0, code);
        Assert.True((bool)At(rep, "saved")!);
        Assert.True(Vesper.Core.Py.Truthy(At(rep, "backup")));
        (code, _) = J("toolbar", "set", "bullfrog", "1.2", "--group", "Lift", "--action", "Powerable.Enabled");
        Assert.Equal(0, code);
        (code, rep) = J("toolbar", "set", "bullfrog", "1.3", "--group", "Lift", "--action", "ControlPanelThrustOverride", "--value", "150");
        Assert.Equal(1, code);
        Assert.Contains("within 0..1", (string)At(rep, "error")!);
        var (_, shown) = J("toolbar", "show", "bullfrog");
        Assert.Equal(["1.1", "1.2"], ((List<object?>)At(shown, 0, "tiles")!).Select(t => (string)At(t, "slot")!));
        (code, _) = J("group", "rename", "bullfrog", "Lift", "Lift Thrusters");
        Assert.Equal(0, code);
        (_, shown) = J("toolbar", "show", "bullfrog");
        Assert.Equal("Lift Thrusters", At(shown, 0, "tiles", 1, "target"));
        (code, _) = J("restore", "bullfrog");
        Assert.Equal(0, code);
        var (_, groups) = J("groups", "bullfrog");
        Assert.Equal(["Lift"], ((List<object?>)groups!).Select(g => (string)At(g, "path")!)); // the state before the rename
    }

    [Fact]
    public void RestoreRefusesABackupItCannotRead()
    {
        // never put back a file the codec cannot read: the game could not load the blueprint either
        var grid = Path.Combine(_data, "AppData", "Blueprints", "Grasshopper 1", "grid.json.vrb");
        var before = File.ReadAllBytes(grid);
        var backups = Path.Combine(_data, "VesperBackups");
        var bk = Path.Combine(backups, "Grasshopper 1-20260101-000000");
        Directory.CreateDirectory(bk);
        File.WriteAllBytes(Path.Combine(bk, "grid.json.vrb"), [.. before.Take(before.Length / 2)]);
        var (code, rep) = J("restore", "Grasshopper 1");
        Assert.Equal(1, code);
        Assert.Contains("cannot be read", (string)At(rep, "error")!);
        Assert.Equal(before, File.ReadAllBytes(grid));
        Assert.Equal([bk], Directory.GetDirectories(backups)); // not even the safety copy
    }

    [CatalogFact]
    public void DryRunAndCopy()
    {
        var grid = Path.Combine(_data, "AppData", "Blueprints", "Grasshopper 1", "grid.json.vrb");
        var before = File.ReadAllBytes(grid);
        var spec = Path.Combine(Fixtures, "grasshopper_spec.json");
        var (code, rep) = J("apply", "Grasshopper 1", spec, "--dry-run");
        Assert.Equal(0, code);
        Assert.Equal(false, At(rep, "saved"));
        Assert.Equal(before, File.ReadAllBytes(grid));
        (code, _) = J("apply", "Grasshopper 1", spec, "--out", "Hopper 2");
        Assert.Equal(0, code);
        var copy = Path.Combine(_data, "AppData", "Blueprints", "Hopper 2");
        Assert.True(File.Exists(Path.Combine(copy, "grid.json.vrb")));
        var info = PyJson.Loads(File.ReadAllText(Path.Combine(copy, ".container-info")));
        Assert.Equal("Vesper Hopper", At(info, "$Value", "Meta", "BaseMetadata", "Title"));

        var text = Run(["apply", "Grasshopper 1", spec, "--dry-run"]);
        Assert.EndsWith("dry run: nothing written\n", text.Out);
    }

    static readonly JsonDict WorldSpec = D(
        ("groups", L(D(("path", "Batteries"), ("select", "family=Batteries grid=0")))),
        ("toolbars", L(D(("controller", "main"), ("slots", L(D(("slot", "2.1"), ("group", "Batteries"), ("action", "ResourceContainer.Mode"), ("value", "Charge"))))))));

    [CatalogFact]
    public void WorldFlow()
    {
        MakeWorld();
        var (code, ws) = J("worlds");
        Assert.Equal(0, code);
        Assert.Equal("Test World", At(ws, 0, "folder"));
        var (_, ships) = J("ships", "Test World");
        Assert.Empty((List<object?>)At(ships, "ships")!); // the fixture's grids belong to the game's NPC identity 1
        (_, ships) = J("ships", "Test World", "--all");
        Assert.Equal(new HashSet<string> { "Test World/Bullfrog SG-31 Grinder", "Test World/Salvage Yard" },
            ((List<object?>)At(ships, "ships")!).Select(s => (string)At(s, "target")!).ToHashSet());
        var (_, info) = J("info", "Test World/Bullfrog");
        Assert.Equal("ship", At(info, "kind"));
        Assert.StartsWith("main save", (string)At(info, "editing")!);
        var spec = Path.Combine(_data, "spec.json");
        File.WriteAllText(spec, PyJson.Dumps(WorldSpec));
        (code, var rep) = J("apply", "Test World/Bullfrog", spec);
        Assert.Equal(0, code);
        Assert.True((bool)At(rep, "saved")!);
        Assert.StartsWith("main save", (string)At(rep, "version")!);
        (code, rep) = J("apply", "Test World/Bullfrog", spec, "--out", "Copy");
        Assert.Equal(1, code);
        Assert.Contains("does not apply", (string)At(rep, "error")!);
        var (_, bks) = J("backups", "Test World");
        Assert.Single((List<object?>)bks!);
        (code, rep) = J("restore", "Test World/Bullfrog");
        Assert.Equal(0, code);
        Assert.EndsWith("savegame.vrb", (string)At(rep, "to")!);
        var (_, game) = J("game");
        Assert.Empty((List<object?>)game!);
    }

    [CatalogFact]
    public void WorldEditsWaitForTheGameToLeaveTheWorld()
    {
        // GameGuard asks Game/Running: a game with this world loaded refuses the write, the main menu allows it
        var world = MakeWorld();
        var spec = Path.Combine(_data, "spec.json");
        File.WriteAllText(spec, PyJson.Dumps(WorldSpec));
        var before = File.ReadAllBytes(Path.Combine(world, "savegame.vrb"));
        const string head = "2026-11-23 19:00:40.476 - Main Thread ->  ";
        string[] startup = ["GameAppComponent.TransitionToMainMenu() - START", "TransitionToMenu listener activated: WorldLoadedNotifierComponent"];
        string[] load = ["LoadGameAsync  save:Test World saveBackup: mods:", "Loading save Test World - version: 4.0.0.3169 "];
        var log = Path.Combine(_data, "Temp", "Logs", "SpaceEngineers2_261123_190031_431_4242.log");
        File.WriteAllText(log, string.Concat(startup.Concat(load).Select(x => head + x + "\n")));
        using (Running.FakeGamePids(4242))
        {
            var r = Run(["apply", "Test World/Bullfrog", spec]);
            Assert.Equal(1, r.Code);
            Assert.Contains("loaded", r.Err);
            Assert.Equal(before, File.ReadAllBytes(Path.Combine(world, "savegame.vrb")));
            Assert.Contains("Test World", Run(["info", "Test World/Bullfrog"]).Out); // reading is fine

            File.WriteAllText(log, string.Concat(startup.Select(x => head + x + "\n")));
            Assert.Equal(0, Run(["apply", "Test World/Bullfrog", spec]).Code); // main menu
        }
    }

    [CatalogFact]
    public void ErrorsPrintLikePython()
    {
        var r = Run(["info", "Nowhere"]);
        Assert.Equal(1, r.Code);
        Assert.StartsWith("error: ", r.Err);
        Assert.Contains("\"type\": \"BlueprintError\"", Run(["--json", "info", "Nowhere"]).Out);
        r = Run(["toolbar", "clear", "bullfrog"]);
        Assert.Equal("error: give slots (1.3 1.4) or --page N\n", r.Err);
        r = Run(["toolbar", "set", "bullfrog", "1.2"]);
        Assert.Equal("error: give exactly one of --group, --block or --tool\n", r.Err);
        File.WriteAllText(_tmp["bad.json"], "{\"groups\": [");
        r = Run(["apply", "bullfrog", _tmp["bad.json"]]);
        Assert.StartsWith("error: spec is not valid JSON: ", r.Err);
    }

    [Fact]
    public void SpecHelpIsTheSpecDoc() => Assert.Equal(Spec.Help + "\n", Run(["spec-help"]).Out);
}
