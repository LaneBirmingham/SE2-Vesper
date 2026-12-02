using Vesper.Core.Vrb;

namespace Vesper.Core.Tests;

public class SchemaLibraryTests
{
    private const string Tile = "Game2:Keen.Game2.Simulation.GameSystems.Toolbars.Actions.ToolbarActionTile";
    private const string GroupTarget = "Game2:Keen.Game2.Simulation.GameSystems.Toolbars.Targets.ToolbarActionGroup";

    [Fact]
    public void ShippedTableIsTheEmbeddedResource()
    {
        var shipped = SchemaLibrary.Shipped();
        Assert.Equal(153, shipped.Schemas.Count); // Data/schema_library.json says so
        Assert.NotNull(shipped.FindSchema(Tile));
        if (TestPaths.RepoRoot is { } repo)
        {
            var file = File.ReadAllBytes(Path.Combine(repo, "src", "Vesper.Core", "Data", "schema_library.typetable"));
            Assert.Equal(file, shipped.Serialize());
        }
    }

    [Fact]
    public void EnsureImportsMissingTypesAndTheFileStillRoundtrips()
    {
        var path = TestPaths.Fixture("Grasshopper 1");
        var doc = Document.Load(path);
        var lib = new SchemaLibrary([("shipped", SchemaLibrary.Shipped())]);
        int before = doc.Model.Schemas.Count;
        int tile = lib.Ensure(doc.Model, Tile); // the fixture has tiles already
        Assert.Equal(before, doc.Model.Schemas.Count);
        Assert.Equal(Tile, doc.Model.SchemaDisplay(tile));
        int group = lib.Ensure(doc.Model, GroupTarget); // but no group tile yet
        Assert.True(doc.Model.Schemas.Count > before);
        Assert.Equal(group, lib.Ensure(doc.Model, GroupTarget));
        Assert.Equal(GroupTarget, doc.Model.SchemaDisplay(group));
        var data = doc.Encode();
        var again = Document.Decode(data);
        Assert.Equal(Archive.Read(File.ReadAllBytes(path)).Main, again.Raw.Main);
        Assert.Equal(group, again.Model.FindSchema(GroupTarget));
        var e = Assert.Throws<KeyNotFoundException>(() => lib.Ensure(doc.Model, "Game2:No.Such.Type"));
        Assert.Contains("no schema for Game2:No.Such.Type", e.Message);
    }

    [Fact]
    public void HarvestFindsArchivesNewestFirst()
    {
        var found = SchemaLibrary.HarvestLocal([TestPaths.Blueprints, Path.Combine(TestPaths.Output, "no-such-folder")]);
        Assert.Equal(2, found.Count);
        Assert.All(found, f => Assert.EndsWith("grid.json.vrb", f.Source));
        var lib = SchemaLibrary.Default([TestPaths.Blueprints]);
        Assert.Same(lib, SchemaLibrary.Default([TestPaths.Blueprints]));
        Assert.Equal(3, lib.Models.Count);
        Assert.Equal("shipped", lib.Models[0].Source);
        Assert.NotSame(lib, SchemaLibrary.Default());
    }

    [Fact]
    public void VersionKeysOrderLikePythonTuples()
    {
        Assert.Equal([2, 4, 0, 77], SchemaLibrary.VersionKey("2.4.0.77"));
        Assert.Equal([0], SchemaLibrary.VersionKey(null));
        Assert.Equal([0], SchemaLibrary.VersionKey("2.x"));
        Assert.True(SchemaLibrary.CompareVersionKeys([4, 0, 0, 3169], [2, 4, 0, 77]) > 0);
        Assert.True(SchemaLibrary.CompareVersionKeys([2, 4], [2, 4, 0]) < 0);
        Assert.Equal(0, SchemaLibrary.CompareVersionKeys([1, 2], [1, 2]));
    }

    [Fact]
    public void BuildLibraryWritesATableAndSummary()
    {
        var dir = TestPaths.Temp();
        var meta = SchemaLibrary.BuildLibrary(TestPaths.FixtureFiles, dir);
        var table = TypeModel.Parse(File.ReadAllBytes(Path.Combine(dir, "schema_library.typetable")));
        Assert.Equal((long)table.Schemas.Count, meta["schemas"]);
        Assert.Equal("{\n \"game_versions\": [\n  \"2.3.0.2798\"\n ],\n \"schemas\": " + table.Schemas.Count + "\n}",
            File.ReadAllText(Path.Combine(dir, "schema_library.json")));
    }
}
