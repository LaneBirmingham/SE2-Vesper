using Vesper.Core.Json;
using Vesper.Core.Model;
using Vesper.Core.Vrb;

namespace Vesper.Core.Tests;

/// <summary>Ships in world saves: which save version gets edited, ship discovery, safe writes (Python: the library
/// parts of tests/test_world.py; game detection belongs to Game.Running).</summary>
[Collection("Model")]
public class WorldTests : ModelTestBase
{
    private static JsonDict Spec1 => (JsonDict)PyJson.Loads("""
        {"groups": [{"path": "Batteries", "select": "family=Batteries grid=0"}],
         "toolbars": [{"controller": "main", "slots": [
            {"slot": "2.1", "group": "Batteries", "action": "ResourceContainer.Mode", "value": "Charge"}]}]}
        """)!;

    private void Options(string? latest, string? backup)
    {
        var p = Path.Combine(DataDir, "AppData", "EngineOptions", "GameOptions");
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        var value = new JsonDict
        {
            ["LatestGame"] = latest is not null ? new JsonDict { ["Name"] = latest } : null,
            ["LatestBackup"] = backup is not null ? new JsonDict { ["Id"] = backup, ["ContainerId"] = new JsonDict { ["Name"] = latest } } : null,
        };
        File.WriteAllText(p, PyJson.Dumps(new JsonDict { ["$Type"] = "Game2:Keen.Game2.Client.RuntimeSystems.GameOptions", ["$Value"] = value }));
    }

    [Fact]
    public void VersionToLoad()
    {
        var w = new World(ModelEnv.MakeWorld(DataDir, autosaves: new Dictionary<int, long>
        {
            [1] = ModelEnv.Ticks2026 - 1_000_000_000, [2] = ModelEnv.Ticks2026 + 1_000_000_000,
        }));
        var (v, why) = w.VersionToLoad();
        Assert.Equal("autosave", v.Kind);
        Assert.Equal("2", PyPath.Name(v.Folder));
        Assert.Contains("newest", why);
        Options("Test World", null); // Continue loads the main save after a manual save
        Assert.Equal("main", w.VersionToLoad().Version.Kind);
        Options("Test World", ".autosaves\\1"); // ... or the autosave it last saved or loaded
        (v, why) = w.VersionToLoad();
        Assert.Equal("1", PyPath.Name(v.Folder));
        Assert.Contains("Continue", why);
        Options("Test World", ".autosaves\\9"); // gone: the game falls back to the main save
        Assert.Equal("main", w.VersionToLoad().Version.Kind);
        Assert.StartsWith("autosave 1 from 2026-11-2", w.Versions()[1].Label);
    }

    [CatalogFact]
    public void ShipsSplitAtConnectors()
    {
        ModelEnv.MakeWorld(DataDir);
        var ship = Assert.IsType<WorldShip>(Worlds.OpenTarget("Test World/Bullfrog", Catalog));
        var ships = Worlds.FindShips(ship);
        Assert.Equal(["Bullfrog SG-31 Grinder", "Salvage Yard"], ships.Select(s => s.Name).Order(StringComparer.Ordinal)); // docked, not one ship
        Assert.Equal(["Bullfrog SG-31 Grinder"], ship.Grids.Select(g => g.Name));
        Assert.Equal(0, ship.Grids[0].Index);
        Assert.All(ship.Blocks(), b => Assert.Equal(0, b.Grid.Index));
        var other = Worlds.OpenTarget("Test World/Salvage Yard", Catalog);
        Assert.Equal(0, other.Grids[0].Index);
        Assert.Equal(1, other.Grids[0].RootIndex);
        Assert.Equal(["name", "ref", "grids", "blocks", "controllers", "groups", "owner", "npc"], ships[0].ToDict().Keys);
        Assert.True(ships[0].Npc); // the fixture's grids belong to the game's NPC identity 1
    }

    [CatalogFact]
    public void EditShipInWorld()
    {
        var world = ModelEnv.MakeWorld(DataDir);
        var before = File.ReadAllBytes(Path.Combine(world, "savegame.vrb"));
        var ship = (WorldShip)Worlds.OpenTarget("Test World/Bullfrog", Catalog);
        long top = Types.BundleEntityIds(ship.Doc.Root, ship.Doc.ExtraChunks.Values).Max();
        Spec.ApplySpec(ship, Spec1);
        var res = ship.Save();
        Assert.StartsWith("main save", (string)res["version"]!);
        Assert.True(Directory.Exists((string)res["backup"]!));
        var again = (WorldShip)Worlds.OpenTarget("Test World/Bullfrog", Catalog);
        Assert.Empty(again.Validate());
        Assert.NotNull(again.Grids[0].FindGroup("Batteries"));
        var tile = again.MainController()!.Toolbar!.View().First(v => (v.Page, v.Slot) == (2, 1));
        Assert.Equal("Batteries: Set Mode to Fill", tile.InGame());
        var original = Document.Load(Path.Combine((string)res["backup"]!, "savegame.vrb"));
        var origEntities = (List<object?>)original.RootObj["Entities"]!;
        var added = ((List<object?>)again.Root["Entities"]!).Skip(origEntities.Count).ToList();
        Assert.NotEmpty(added);
        Assert.True(added.Min(e => (long)Py.AsLong(((Name)e!).Value)!) > top); // new entity ids never reuse one the file knows
        // the docked station is untouched
        static string Station(Document d) =>
            PyJson.Dumps(((List<object?>)((JsonDict)JsonView.ToJson(d.Model, d.RootSchema, d.Root)!)["Builders"]!)[1]);
        Assert.Equal(Station(original), Station(again.Doc));
        Assert.EndsWith("savegame.vrb", (string)Worlds.RestoreWorld(again.World)["to"]!);
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(world, "savegame.vrb")));
        Assert.Equal(2, Worlds.WorldBackups(again.World).Count); // the edit's backup and the one taken before restoring
    }

    [Fact]
    public void RestoreChecksTheBackupBeforeReplacingAnything()
    {
        // A backup folder (any folder, with --backup) names the file it replaces: it must be a backup of this world, of
        // one of its save versions, and readable.
        var world = new World(ModelEnv.MakeWorld(DataDir, autosaves: new Dictionary<int, long> { [1] = ModelEnv.Ticks2026 }));
        var other = new World(ModelEnv.MakeWorld(DataDir, name: "Other World"));
        var save = Path.Combine(world.Folder, "savegame.vrb");
        var otherSave = Path.Combine(other.Folder, "savegame.vrb");
        var bk = Worlds.BackupSave(world, null, "test");
        var before = File.ReadAllBytes(save);
        var otherBefore = File.ReadAllBytes(otherSave);
        int Backups() => Worlds.WorldBackups(world).Count + Worlds.WorldBackups(other).Count;
        var count = Backups();

        void Refused(string backup, string why)
        {
            var e = Assert.Throws<BlueprintException>(() => Worlds.RestoreWorld(world, backup));
            Assert.Contains(why, e.Message);
            Assert.Equal(before, File.ReadAllBytes(save));
            Assert.Equal(otherBefore, File.ReadAllBytes(otherSave));
            Assert.Equal(count, Backups()); // not even the safety copy: nothing was started
        }

        string Forged(Action<JsonDict> change)
        {
            var dir = Path.Combine(DataDir, "forged-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            File.Copy(Path.Combine(bk, "savegame.vrb"), Path.Combine(dir, "savegame.vrb"));
            var m = (JsonDict)PyJson.Loads(File.ReadAllText(Path.Combine(bk, Worlds.Manifest)))!;
            change(m);
            File.WriteAllText(Path.Combine(dir, Worlds.Manifest), PyJson.Dumps(m));
            return dir;
        }

        var otherBk = Worlds.BackupSave(other, null, "test");
        count = Backups();
        Refused(otherBk, "not of 'Test World'");
        Refused(Forged(m => m["world"] = null), "no named world");
        foreach (var rel in new[] { @"..\Other World", @".autosaves\..\..\Other World", @".autosaves\..", @"C:\Windows", @".autosaves\1\x", "." })
            Refused(Forged(m => m["version"] = rel), "is not one of a world's");
        Assert.True(Worlds.IsVersionRel(null) && Worlds.IsVersionRel(@".autosaves\1") && Worlds.IsVersionRel(".backups/abc"));
        var broken = Forged(_ => { });
        File.WriteAllBytes(Path.Combine(broken, "savegame.vrb"), [.. before.Take(before.Length / 2)]);
        Refused(broken, "cannot be read");

        File.WriteAllBytes(save, [.. Enumerable.Reverse(before)]); // and a real backup still restores
        Assert.EndsWith("savegame.vrb", (string)Worlds.RestoreWorld(world, bk)["to"]!);
        Assert.Equal(before, File.ReadAllBytes(save));
    }

    [CatalogFact]
    public void WorldSaveRefusedWhileLoaded()
    {
        var world = ModelEnv.MakeWorld(DataDir);
        var ship = (WorldShip)Worlds.OpenTarget("Test World/Bullfrog", Catalog);
        Spec.ApplySpec(ship, Spec1);
        GameGuard.CheckWorldNotLoaded = names => names.Contains("Test World")
            ? new WorldCheck(false, "Space Engineers 2 (pid 4242) has a world loaded (test world): this world is loaded in the game")
            : new WorldCheck(true, "");
        var before = File.ReadAllBytes(Path.Combine(world, "savegame.vrb"));
        var e = Assert.Throws<BlueprintException>(() => ship.Save());
        Assert.Contains("loaded", e.Message);
        Assert.StartsWith("not saved: ", e.Message);
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(world, "savegame.vrb")));
        Assert.Empty(Worlds.WorldBackups(ship.World));
        ship.SkipGameCheck = true; // the player confirmed the game is closed
        ship.Save();
        Assert.NotEqual(before, File.ReadAllBytes(Path.Combine(world, "savegame.vrb")));
    }

    [CatalogFact]
    public void WorldSaveRefusedWhenFileChanged()
    {
        var world = ModelEnv.MakeWorld(DataDir);
        var ship = (WorldShip)Worlds.OpenTarget("Test World/Bullfrog", Catalog);
        Spec.ApplySpec(ship, Spec1);
        var f = Path.Combine(world, "savegame.vrb");
        File.SetLastWriteTimeUtc(f, File.GetLastWriteTimeUtc(f).AddSeconds(1)); // the game saved in between
        var e = Assert.Throws<BlueprintException>(() => ship.Save());
        Assert.Contains("after vesper read it", e.Message);
    }

    [CatalogFact]
    public void RenameBlueprintNotForWorldShips()
    {
        ModelEnv.MakeWorld(DataDir);
        var ship = Worlds.OpenTarget("Test World/Bullfrog", Catalog);
        var e = Assert.Throws<BlueprintException>(() => Spec.ApplySpec(ship, new JsonDict { ["rename_blueprint"] = "X" }));
        Assert.Contains("rename_grids", e.Message);
        Spec.ApplySpec(ship, new JsonDict { ["rename_grids"] = new JsonDict { ["main"] = "Bullfrog Mk2" } });
        Assert.Equal("Bullfrog Mk2", ship.Name);
        Assert.Null(ship.Title);
        Assert.Throws<BlueprintException>(() => ship.Save("Copy"));
    }

    [Fact]
    public void BundleEntityIdsIncludeNestedBundles()
    {
        var nested = new Obj(1) { ["Roots"] = 1, ["Entities"] = new List<object?> { new Name(40) }, ["Builders"] = new List<object?> { new Obj(2) } };
        var root = new Obj(3)
        {
            ["Roots"] = 1,
            ["Entities"] = new List<object?> { new Name(0), new Name(7) },
            ["Builders"] = new List<object?> { new Obj(4) { ["Data"] = nested } },
        };
        Assert.Equal([0L, 7L, 40L], Types.BundleEntityIds(root, []).Order());
    }

    [CatalogFact]
    public void BlueprintsStillResolveFirst()
    {
        ModelEnv.MakeWorld(DataDir, name: "Grasshopper 1", source: "Grasshopper 1");
        Assert.Equal("blueprint", Worlds.OpenTarget("Grasshopper 1", Catalog).Kind);
        Assert.Equal("ship", Worlds.OpenTarget("world:Grasshopper 1/Grasshopper", Catalog).Kind);
        Assert.Throws<BlueprintException>(() => Worlds.OpenTarget("Nowhere/Ship", Catalog));
    }

    [Fact]
    public void CodecStillByteExactOnWorld()
    {
        var world = ModelEnv.MakeWorld(DataDir);
        var doc = Document.Load(Path.Combine(world, "savegame.vrb"));
        Assert.Equal(Archive.Read(File.ReadAllBytes(Path.Combine(world, "savegame.vrb"))).Main, Archive.Read(doc.Encode()).Main);
    }

    [CatalogFact]
    public void ListWorldsShipsAndMatching()
    {
        ModelEnv.MakeWorld(DataDir);
        var ws = Worlds.ListWorlds();
        Assert.Equal("Test World", ws[0]["folder"]);
        Assert.Equal(["name", "folder", "path", "loads", "saved_at"], ws[0].Keys);
        var w = World.Resolve("test");
        var r = Worlds.WorldShips(w, Catalog);
        Assert.Equal(2, r.Ships.Count);
        Assert.Equal(r.Ships[0], Worlds.MatchShip(r.Ships, $"Bullfrog#{r.Ships[0].Entity}"));
        var e = Assert.Throws<BlueprintException>(() => Worlds.OpenShip(w, "Nope", Catalog));
        Assert.Equal("no ship named 'Nope' in the loaded part of the world; your ships with controllers: []", e.Message);
        e = Assert.Throws<BlueprintException>(() => Worlds.MatchShip(r.Ships, "x#999999"));
        Assert.StartsWith("no ship 'x#999999' (ship ids change", e.Message);
        e = Assert.Throws<BlueprintException>(() => Worlds.SplitTarget("world:Nowhere"));
        Assert.Equal("'world:Nowhere': expected world:<world>/<ship>", e.Message);
        Assert.Null(Worlds.SplitTarget("Nowhere/Ship"));
    }
}
