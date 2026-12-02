using Vesper.Core.Game;
using Vesper.Core.Model;
using Vesper.Core.Vrb;

namespace Vesper.Core.Tests;

/// <summary>Blueprint model: grids, blocks, selectors, groups, toolbars, save/reload (Python: tests/test_blueprint.py).</summary>
[Collection("Model")]
public class BlueprintTests : ModelTestBase
{
    private static Blueprint Reopen(Blueprint bp, string name = "Copy")
    {
        bp.Save(name);
        return Blueprint.Open(name, Catalog);
    }

    private static List<Block> Select(Blueprint bp, string q, Grid? grid = null) => Selectors.SelectBlocks(bp, q, grid);

    private static BlockAction Act(IEnumerable<BlockAction> actions, string spec, string kind) => GameMetadata.MatchAction(actions, spec, kind)[0];

    [CatalogFact]
    public void Structure()
    {
        var bullfrog = Bullfrog();
        Assert.Equal(["Bullfrog SG-31 Grinder", "Salvage Yard"], bullfrog.Grids.Select(g => g.Name));
        Assert.Equal(324, bullfrog.Blocks().Count);
        var mc = bullfrog.MainController()!;
        Assert.Equal("0:108", mc.Ref);
        Assert.Equal("Cockpit 1.5 m", mc.TypeName);
        Assert.Equal((9, 10), mc.Toolbar!.Shape);
    }

    /// <summary>Push directions relative to the cockpit, checked against the ship's layout (rear main engine pushes forward).</summary>
    [CatalogFact]
    public void ThrustDirections()
    {
        var bullfrog = Bullfrog();
        List<string> Refs(string q) => Select(bullfrog, q).Select(b => b.Ref).ToList();
        Assert.Equal(["0:110"], Refs("thrust=forward"));
        Assert.Equal(["0:43"], Refs("thrust=backward"));
        Assert.Equal(6, Refs("thrust=up").Count);
        Assert.Equal(6, Refs("thrust=down").Count);
        Assert.Equal(3, Refs("thrust=left").Count);
        Assert.Equal(3, Refs("thrust=right").Count);
    }

    [CatalogFact]
    public void Selectors_()
    {
        var bullfrog = Bullfrog();
        Assert.Equal(["Lights"], Select(bullfrog, "family=Lights").Select(b => b.Family).Distinct());
        Assert.Equal(2, Select(bullfrog, "family=Lights grid=0").Count);
        Assert.Equal(5, Select(bullfrog, "family=Lights !grid=0").Count);
        Assert.Equal(["0:108", "0:109"], Select(bullfrog, "0:108,0:109").Select(b => b.Ref));
        Assert.All(Select(bullfrog, "terminal"), b => Assert.True(b.IsTerminal));
        Assert.Equal(["0:128"], Select(bullfrog, "tool").Select(b => b.Ref));
        Assert.NotEmpty(Select(bullfrog, "type=\"cargo container\" grid=1"));
        var e = Assert.Throws<BlueprintException>(() => Select(bullfrog, "colour=red"));
        Assert.Contains("unknown selector", e.Message);
    }

    [CatalogFact]
    public void BlockInOneGroupOnly()
    {
        var bullfrog = Bullfrog();
        var grid = bullfrog.GetGrid(0);
        var a = grid.EnsureGroup("A");
        var b = grid.EnsureGroup("B");
        var thrusters = Select(bullfrog, "family=Thrusters", grid);
        a.Add(thrusters);
        var res = b.Add(thrusters.Take(3));
        Assert.Equal(3, res.Moved.Count);
        Assert.Equal(thrusters.Count - 3, a.Blocks.Count);
        Assert.Equal(3, b.Blocks.Count);
        Assert.Equal(b, grid.GroupOf(thrusters[0]));
        Assert.Empty(bullfrog.Validate());
    }

    [CatalogFact]
    public void GroupNestingLimit()
    {
        var grid = Bullfrog().GetGrid(0);
        grid.EnsureGroup("Thrusters/Up");
        var e = Assert.Throws<BlueprintException>(() => grid.EnsureGroup("Thrusters/Up/Deep"));
        Assert.Contains("two levels", e.Message);
    }

    [CatalogFact]
    public void GroupsHoldBlocksOfTheirGrid()
    {
        var bullfrog = Bullfrog();
        var g = bullfrog.GetGrid(0).EnsureGroup("X");
        var e = Assert.Throws<BlueprintException>(() => g.Add(Select(bullfrog, "grid=1 terminal").Take(1)));
        Assert.Matches("another grid|on grid", e.Message);
    }

    [CatalogFact]
    public void EmptyGroupsDroppedOnSave()
    {
        var bullfrog = Bullfrog();
        var grid = bullfrog.GetGrid(0);
        grid.EnsureGroup("Empty");
        grid.EnsureGroup("Full").Add(Select(bullfrog, "type=battery grid=0"));
        var res = bullfrog.Save("Pruned");
        Assert.Equal(["Empty"], (List<object?>)res["pruned_empty_groups"]!);
        var again = Blueprint.Open("Pruned", Catalog);
        Assert.Equal(["Full"], again.GetGrid(0).AllGroups().Select(g => g.PathStr));
    }

    [CatalogFact]
    public void ToolbarTilesRoundtrip()
    {
        var bullfrog = Bullfrog();
        var grid = bullfrog.GetGrid(0);
        var lights = grid.EnsureGroup("Lights");
        lights.Add(Select(bullfrog, "type=spotlight", grid));
        var tb = bullfrog.MainController()!.Toolbar!;
        tb.Set(1, 2, lights, Act(lights.AllBlocks()[0].Actions(), "Powerable.Enabled", "toggle"));
        var con = Select(bullfrog, "type=connector grid=0")[0];
        tb.Set(1, 3, con, Act(con.Actions(), "Connect", "button"));
        var bat = Select(bullfrog, "type=battery grid=0")[0];
        tb.Set(1, 4, bat, Act(bat.Actions(), "Mode", "set"), "Fill");
        tb.SetTool(1, 5, Select(bullfrog, "tool")[0]);

        var again = Reopen(bullfrog);
        var views = again.MainController()!.Toolbar!.View().Where(v => v.TargetKind != "empty").ToDictionary(v => $"{v.Page}.{v.Slot}", v => v.Describe());
        Assert.Equal("toggle Powerable.Enabled -> group Lights", views["1.2"]);
        Assert.Equal("button Connector.Connect -> block 0:42 Connector 1.5 m", views["1.3"]);
        Assert.Equal("set ResourceContainer.Mode = 'Charge (Fill)' -> block 0:109 Battery 1.5 m", views["1.4"]);
        Assert.Equal("tool Integrity -> kind Grinder", views["1.5"]);
        Assert.Empty(again.Validate());
    }

    /// <summary>Tiles carry what the game writes itself: target icon, occupied cell, label, composite.</summary>
    [CatalogFact]
    public void TileFieldsMatchGameLayout()
    {
        var bullfrog = Bullfrog();
        var bat = Select(bullfrog, "type=battery grid=0")[0];
        var tb = bullfrog.MainController()!.Toolbar!;
        tb.Set(1, 2, bat, Act(bat.Actions(), "Powerable.Enabled", "toggle"));
        var tile = (Obj)tb.Pages[0][1]!;
        var r = (Obj)tile["Reference"]!;
        Assert.Equal(bat.Type!.Icon, tile["Icon"]);
        Assert.Empty((List<object?>)tile["Overlays"]!);
        Assert.Equal(bat.RawName, ((IDictionary<string, object?>)r["Label"]!)["RawText"]);
        var cell = (IDictionary<string, object?>)r["OccupiedCell"]!;
        Assert.Equal(bat.OccupiedCell, ((int)cell["X"]!, (int)cell["Y"]!, (int)cell["Z"]!));
        Assert.Equal(bat.Composite, ((Name)r["Composite"]!).Value!.ToString());
        Assert.Equal(true, r["Valid"]);
    }

    [CatalogFact]
    public void GroupRenameRetargetsTiles()
    {
        var bullfrog = Bullfrog();
        var grid = bullfrog.GetGrid(0);
        var g = grid.EnsureGroup("Lamps");
        g.Add(Select(bullfrog, "type=spotlight", grid));
        var tb = bullfrog.MainController()!.Toolbar!;
        tb.Set(1, 2, g, Act(g.Blocks[0].Actions(), "Powerable.Enabled", "toggle"));
        g.Rename("Lights");
        Assert.Equal("Lights", tb.View()[1].Target);
        Assert.Empty(bullfrog.Validate());
    }

    [CatalogFact]
    public void ValueValidation()
    {
        var bullfrog = Bullfrog();
        var th = Select(bullfrog, "thrust=forward")[0];
        var act = Act(th.Actions(), "ControlPanelThrustOverride", "set");
        var e = Assert.Throws<BlueprintException>(() => bullfrog.BoxValue(act, 50L));
        Assert.Contains("within 0..1", e.Message);
        Assert.Equal($"{act.Key} must be within 0..1, got 50 (did you mean 0.5, i.e. \"50%\"?)", e.Message);
        Assert.Equal(0.5, (double)bullfrog.BoxValue(act, "50%").Value!, 9);
    }

    [CatalogFact]
    public void RenameAndTitle()
    {
        var bullfrog = Bullfrog();
        var bat = Select(bullfrog, "type=battery grid=0")[0];
        bat.Rename("Main Battery");
        bullfrog.GetGrid(0).Rename("Bullfrog Mk2");
        bullfrog.Save();
        var again = Blueprint.Open("Bullfrog SG-31 Grinder", Catalog);
        Assert.Equal("Main Battery", again.GetBlock("0:109").Name);
        Assert.Equal("Bullfrog Mk2", again.Name); // the game names the pasted root grid after the blueprint title
        Assert.True(Directory.Exists(Path.Combine(DataDir, "VesperBackups")));
    }

    [CatalogFact]
    public void InvalidExistingTilesReported()
    {
        var issues = Hopper().Validate();
        Assert.Equal(3, issues.Count);
        Assert.All(issues, i => Assert.Contains("target block not found", i));
    }

    [Fact]
    public void ListAndResolveWithoutCatalog()
    {
        var bps = Blueprint.ListBlueprints();
        Assert.Equal(["Bullfrog SG-31 Grinder", "Grasshopper"], bps.Select(b => (string)b["name"]!));
        Assert.Equal(["name", "path", "modified", "blocks", "pcu", "game_build"], bps[0].Keys);
        Assert.Equal(PyPath.Join(DataDir, "AppData", "Blueprints", "Grasshopper 1"), Blueprint.ResolveFolder("grasshopper"));
        var e = Assert.Throws<BlueprintException>(() => Blueprint.ResolveFolder("nothing"));
        Assert.StartsWith("blueprint 'nothing' not found in ", e.Message);
        // without a catalog the model still works, with raw names
        var bp = Blueprint.Open("Grasshopper 1");
        Assert.Equal("Grasshopper", bp.Name);
        Assert.NotEmpty(bp.Blocks());
        Assert.NotNull(bp.MainController());
    }
}
