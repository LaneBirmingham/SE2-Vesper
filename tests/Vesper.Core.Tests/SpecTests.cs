using Vesper.Core.Json;
using Vesper.Core.Model;

namespace Vesper.Core.Tests;

/// <summary>Setup specs and the suggester (Python: the library parts of tests/test_spec_cli.py).</summary>
[Collection("Model")]
public class SpecTests : ModelTestBase
{
    private static JsonDict J(string json) => (JsonDict)PyJson.Loads(json)!;

    private static string FixtureSpec => Path.Combine(TestPaths.Output, "fixtures", "grasshopper_spec.json");

    [CatalogFact]
    public void SuggestThenApply()
    {
        var bullfrog = Bullfrog();
        var spec = Spec.SuggestSpec(bullfrog);
        var paths = ((List<object?>)spec["groups"]!).Select(g => (string)((JsonDict)g!)["path"]!).ToList();
        Assert.Contains("Thrusters/Up", paths);
        Assert.Contains("Lights", paths);
        Assert.Contains("Batteries", paths);
        var slots = (List<object?>)((JsonDict)((List<object?>)spec["toolbars"]!)[0]!)["slots"]!;
        Assert.All(slots, s => Assert.StartsWith("1.", (string)((JsonDict)s!)["slot"]!));
        var rep = Spec.ApplySpec(bullfrog, spec);
        Assert.DoesNotContain(rep.Warnings, w => w.Contains("other grids"));
        bullfrog.Save("Suggested");
        var again = Blueprint.Open("Suggested", Catalog);
        Assert.Empty(again.Validate());
        var used = again.MainController()!.Toolbar!.View().Where(v => v.TargetKind != "empty").ToList();
        Assert.Equal(1 + slots.Count, used.Count);
    }

    [CatalogFact]
    public void RenameNumberingPerName()
    {
        var bullfrog = Bullfrog();
        var rep = Spec.ApplySpec(bullfrog, J("""{"renames": [{"select": "family=Thrusters grid=0", "name": "Thruster {thrust} {n}"}]}"""));
        var names = bullfrog.GetGrid(0).Blocks.Where(b => b.Family == "Thrusters").Select(b => b.Name).ToList();
        Assert.Contains("Thruster Up 6", names);
        Assert.Contains("Thruster Forward 1", names);
        Assert.DoesNotContain("Thruster Up 7", names);
        Assert.Equal(20, rep.Changes.Count);
    }

    [CatalogFact]
    public void AmbiguousActionIsAnError()
    {
        var e = Assert.Throws<BlueprintException>(() => Spec.ApplySpec(Bullfrog(),
            J("""{"toolbars": [{"slots": [{"slot": "1.2", "block": "type=connector grid=0", "action": "Enabled"}]}]}""")));
        Assert.Contains("ambiguous", e.Message);
    }

    [CatalogFact]
    public void BlockSlotNeedsOneBlock()
    {
        var e = Assert.Throws<BlueprintException>(() => Spec.ApplySpec(Bullfrog(),
            J("""{"toolbars": [{"slots": [{"slot": "1.2", "block": "family=Thrusters", "action": "Powerable.Enabled"}]}]}""")));
        Assert.Contains("exactly one", e.Message);
    }

    [CatalogFact]
    public void UnknownSpecKey()
    {
        var e = Assert.Throws<BlueprintException>(() => Spec.ApplySpec(Bullfrog(), J("""{"group": []}""")));
        Assert.Equal("unknown spec key 'group'; expected ['$schema', 'description', 'grid', 'groups', 'rename_blueprint', " +
                     "'rename_grids', 'renames', 'toolbars']", e.Message);
    }

    /// <summary>The spec that was pasted and checked in the running game (all tiles valid, groups intact).</summary>
    [CatalogFact]
    public void InGameVerifiedSpec()
    {
        var hopper = Hopper();
        Spec.ApplySpec(hopper, J(File.ReadAllText(FixtureSpec)));
        hopper.Save("Hopper");
        var again = Blueprint.Open("Hopper", Catalog);
        Assert.Equal(["Lights", "Lights/Spot", "Power"], again.GetGrid(0).AllGroups().Select(g => g.PathStr));
        Assert.Equal("Vesper Hopper", again.Name);
        var tiles = again.MainController()!.Toolbar!.View().Where(v => v.TargetKind != "empty").ToDictionary(v => $"{v.Page}.{v.Slot}");
        Assert.Equal("set ResourceContainer.Mode = 'Charge (Fill)' -> group Power", tiles["1.6"].Describe());
        Assert.Equal("toggle Cockpit.SpeedLimitEnabled -> block 0:55 Cockpit 1.5 m", tiles["2.1"].Describe());
    }

    /// <summary>What `vesper apply --out` writes: a new blueprint whose title follows the spec (test_cli_dry_run_and_copy).</summary>
    [CatalogFact]
    public void CopyGetsTheSpecTitle()
    {
        var hopper = Blueprint.Open("Grasshopper 1", Catalog);
        Spec.ApplySpec(hopper, J(File.ReadAllText(FixtureSpec)));
        var res = hopper.Save("Hopper 2");
        Assert.Equal(PyPath.Join(DataDir, "AppData", "Blueprints", "Hopper 2"), res["path"]);
        Assert.True(File.Exists(Path.Combine(DataDir, "AppData", "Blueprints", "Hopper 2", "grid.json.vrb")));
        var info = J(File.ReadAllText(Path.Combine(DataDir, "AppData", "Blueprints", "Hopper 2", ".container-info")));
        var meta = (JsonDict)((JsonDict)info["$Value"]!)["Meta"]!;
        Assert.Equal("Vesper Hopper", ((JsonDict)meta["BaseMetadata"]!)["Title"]);
        Assert.Null(((JsonDict)meta["BaseMetadata"]!)["Id"]);
        Assert.Equal(false, ((JsonDict)meta["BaseMetadata"]!)["IsSubscribed"]);
        var again = Spec.ApplySpec(Blueprint.Open("Grasshopper 1", Catalog), J(File.ReadAllText(FixtureSpec)));
        Assert.NotEmpty(again.Changes);
    }

    /// <summary>The edit flow of test_cli_edit_flow, through the specs the CLI builds.</summary>
    [CatalogFact]
    public void EditFlowThroughSpecs()
    {
        var bp = Blueprint.Open("bullfrog", Catalog);
        Spec.ApplySpec(bp, J("""{"groups": [{"path": "Lift", "select": "thrust=up", "mode": "set"}]}"""));
        var res = bp.Save();
        Assert.True(Directory.Exists((string)res["backup"]!));
        bp = Blueprint.Open("bullfrog", Catalog);
        Spec.ApplySpec(bp, J("""{"toolbars": [{"controller": "main", "slots": [{"slot": "1.2", "group": "Lift", "action": "Powerable.Enabled"}]}]}"""));
        bp.Save();
        bp = Blueprint.Open("bullfrog", Catalog);
        var e = Assert.Throws<BlueprintException>(() => Spec.ApplySpec(bp, J(
            """{"toolbars": [{"controller": "main", "slots": [{"slot": "1.3", "group": "Lift", "action": "ControlPanelThrustOverride", "value": "150"}]}]}""")));
        Assert.Contains("within 0..1", e.Message);
        var shown = bp.MainController()!.Toolbar!.View().Where(v => v.TargetKind != "empty").Select(v => $"{v.Page}.{v.Slot}");
        Assert.Equal(["1.1", "1.2"], shown);
        Spec.ApplySpec(bp, J("""{"groups": [{"path": "Lift", "rename": "Lift Thrusters"}]}"""));
        bp.Save();
        bp = Blueprint.Open("bullfrog", Catalog);
        Assert.Equal("Lift Thrusters", bp.MainController()!.Toolbar!.View()[1].Target);
    }

    [CatalogFact]
    public void StripNotesAndHelp()
    {
        var spec = Spec.SuggestSpec(Bullfrog());
        var text = PyJson.Dumps(Spec.StripNotes(spec), indent: 2, ensureAscii: false);
        Assert.DoesNotContain("\"note\"", text);
        Assert.Contains("\"note\"", PyJson.Dumps(spec));
        Assert.StartsWith("Declarative blueprint edits (\"setup specs\")", Spec.Help);
        Assert.EndsWith("groups the player made.\n", Spec.Help);
        Assert.DoesNotContain("\r", Spec.Help);
        Assert.EndsWith("  all               every block\n", Selectors.Help);
    }

    [CatalogFact]
    public void BadNamePatternsAndSlots()
    {
        var bp = Bullfrog();
        var e = Assert.Throws<BlueprintException>(() => Spec.ApplySpec(bp, J("""{"renames": [{"select": "0:109", "name": "X {nope}"}]}""")));
        Assert.Equal("bad name pattern 'X {nope}' ('nope'); placeholders: {n} {name} {type} {thrust} {nozzle} {facing}", e.Message);
        e = Assert.Throws<BlueprintException>(() => Spec.ApplySpec(bp, J("""{"renames": [{"select": "0:109", "name": "X {"}]}""")));
        Assert.Contains("Single '{' encountered in format string", e.Message);
        Spec.ApplySpec(bp, J("""{"renames": [{"select": "0:109", "name": "{type:>12}|{n:03}"}]}"""));
        Assert.Equal("Battery 1.5 m|000", bp.GetBlock("0:109").Name); // {n:03} is not {n}: it formats 0, as in Python
        Assert.Equal((1L, 3L), Spec.ParseSlot("1.3"));
        Assert.Equal((2L, 4L), Spec.ParseSlot("2:4"));
        Assert.Equal((1L, 7L), Spec.ParseSlot(7L));
        Assert.Equal((3L, 2L), Spec.ParseSlot(2L, 3L));
        var ve = Assert.Throws<PyValueError>(() => Spec.ParseSlot("a.b"));
        Assert.Equal("invalid literal for int() with base 10: 'a'", ve.Message);
    }
}
