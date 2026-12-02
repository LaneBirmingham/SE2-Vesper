using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Vesper.Core.Game;
using Vesper.Core.Json;
using Vesper.Core.Model;
using Vesper.Core.Vrb;
using Xunit.Abstractions;

namespace Vesper.Core.Tests;

/// <summary>Skipped unless both the Python Vesper (a checkout and uv) and a Space Engineers 2 install are here.</summary>
public sealed class ModelPythonFactAttribute : FactAttribute
{
    public ModelPythonFactAttribute()
    {
        if (Differential.PythonMissing() is { } why) Skip = why;
        else if (ModelEnv.CatalogMissing() is { } missing) Skip = missing;
    }
}

/// <summary>Opt-in like <see cref="DataFactAttribute"/>: the variable is "1" for %APPDATA%\SpaceEngineers2 or a folder.</summary>
public sealed class ModelDataFactAttribute : FactAttribute
{
    public ModelDataFactAttribute(string variable, string what)
    {
        if (Differential.PythonMissing() is { } why) Skip = why;
        else if (ModelEnv.CatalogMissing() is { } missing) Skip = missing;
        else if (Environment.GetEnvironmentVariable(variable) is not { Length: > 0 }) Skip = $"set {variable}=1 (or a folder) to compare {what}";
    }
}

/// <summary>
/// The C# model layer (blueprints, world ships, specs, the suggester) against the Python one: the same plan runs
/// through Differential/model_reference.py and through Vesper.Core.Model, each on its own copy of the same data, and
/// every view (info, blocks, groups, toolbars, actions, selectors, suggested specs), every edit report and error, and
/// the bytes of every file the edits write must match. Paths and times are normalized (see the script).
/// </summary>
[Collection("Model")]
public class ModelDifferentialTests(ITestOutputHelper output)
{
    [ModelPythonFact]
    public void FixturesMatchPython()
    {
        var plan = ModelDiff.Plan(
            targets: ["Bullfrog SG-31 Grinder", "Grasshopper 1", "Test World/Bullfrog"],
            worlds: ["Test World", "test", "Nowhere"],
            edits: ModelDiff.FixtureEdits());
        var report = ModelDiff.Run(plan, data =>
        {
            ModelEnv.CopyDir(TestPaths.Blueprints, Path.Combine(data, "AppData", "Blueprints"));
            ModelEnv.MakeWorld(data, autosaves: new Dictionary<int, long> { [1] = ModelEnv.Ticks2026 - 1_000_000_000 });
        }, output);
        Assert.Empty(report.Mismatches);
        Assert.Empty(report.CompressedOnly); // small payloads: the brotli streams match too
        Assert.True(report.Compared > 150, $"only {report.Compared} records compared");
        Assert.True(report.EditsSaved >= 20, $"only {report.EditsSaved} edits saved");
    }

    /// <summary><c>VESPER_DIFF_MODEL=1</c>: every blueprint and world (three ships each) from copies of the player's
    /// data (blueprints, each save version's savegame.vrb and .container-info, GameOptions). The originals are only read.</summary>
    [ModelDataFact("VESPER_DIFF_MODEL", "the model layer on copies of your blueprints and worlds")]
    public void UserDataMatchesPython()
    {
        var v = Environment.GetEnvironmentVariable("VESPER_DIFF_MODEL")!;
        var src = v == "1" ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SpaceEngineers2") : v;
        var bps = Path.Combine(src, "AppData", "Blueprints");
        var saves = Path.Combine(src, "AppData", "SaveGames");
        var blueprints = Directory.Exists(bps)
            ? Directory.GetDirectories(bps).Where(d => File.Exists(Path.Combine(d, "grid.json.vrb"))).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToList()
            : [];
        var worlds = Directory.Exists(saves)
            ? Directory.GetDirectories(saves).Where(d => File.Exists(Path.Combine(d, "savegame.vrb"))).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToList()
            : [];
        output.WriteLine($"{blueprints.Count} blueprints, {worlds.Count} worlds from {src}");
        var edits = new List<object?>();
        if (blueprints.Count > 0)
            edits.Add(ModelDiff.Edit(blueprints[0]!, """{"rename_blueprint": "Vesper Diff Copy"}""", "Vesper Diff Copy"));
        var plan = ModelDiff.Plan(blueprints.Cast<object?>().ToList(), worlds.Cast<object?>().ToList(), edits);
        // a world ship takes seconds to open in Python and every view opens it again: two ships per world, fewer selectors
        plan["ships_per_world"] = 2L;
        plan["selectors"] = new List<object?> { "terminal", "ungrouped", "thrust=up,down", "facing=forward", "name=light", "group=Lights" };
        var report = ModelDiff.Run(plan, data => ModelDiff.CopyUserData(src, data), output);
        Assert.Empty(report.Mismatches);
    }

    /// <summary>The catalog built from the game files: the same cache file name (fingerprint) and the same bytes as
    /// Python's, so both implementations share %LOCALAPPDATA%\se2-vesper\cache.</summary>
    [ModelPythonFact]
    public void CatalogMatchesPython()
    {
        var work = TestPaths.Temp();
        var data = Path.Combine(work, "SpaceEngineers2");
        Directory.CreateDirectory(data);
        var outBase = Path.Combine(work, "catalog");
        var sw = Stopwatch.StartNew();
        ModelDiff.RunPython(new JsonDict { ["catalog_out"] = outBase }, data, Path.Combine(work, "py.jsonl"));
        output.WriteLine($"python: {sw.Elapsed.TotalSeconds:F1} s (catalog build and a listing)");
        var content = Paths.ContentDir();
        sw.Restart();
        var built = Encoding.UTF8.GetBytes(PyJson.Dumps(Catalog.Build(content)));
        output.WriteLine($"C# build: {sw.Elapsed.TotalSeconds:F1} s, {built.Length} bytes");
        Assert.Equal(File.ReadAllText(outBase + ".fp"), Catalog.Fingerprint(content));
        var py = File.ReadAllBytes(outBase + ".json");
        int at = ModelDiff.FirstDifference(py, built);
        Assert.True(at < 0, at < 0 ? "" : $"catalog differs at byte {at}: python ...{ModelDiff.Around(py, at)}... C# ...{ModelDiff.Around(built, at)}...");
        Directory.Delete(work, recursive: true);
    }
}

internal sealed class ModelDiffReport
{
    public int Compared, Same, Errors, EditsSaved;
    public List<string> Mismatches { get; } = [];
    /// <summary>Records alike except for the bytes of a .vrb whose content is the same (another brotli stream).</summary>
    public List<string> CompressedOnly { get; } = [];
}

internal static class ModelDiff
{
    private static readonly Regex Stamp = new(@"-\d{8}-\d{6}(-\d+)?(?=$|[\\/])");
    private static readonly Regex Times = new("\"(LastEdited|UpdatedAt|created)\": \"[^\"]*\"");

    public static readonly string[] SelectorQueries =
    [
        "terminal", "all", "tool", "grouped", "ungrouped", "family=Lights !grid=0", "thrust=up,down", "facing=forward",
        "type=\"cargo container\"", "name=Thruster*", "name=light", "has=Powerable.Enabled", "has=Door", "group=Lights",
        "grid=1", "0:108,0:109", "#5", "!terminal family=Thrusters", "colour=red", "grid=nope", "thrust=sideways",
    ];

    /// <summary>Edits run on every target in turn (each saved when it applies), errors included on purpose; the
    /// renames of the ship come last since a renamed world ship is no longer found by its old name.</summary>
    public static readonly string[] GenericEdits =
    [
        """{"renames": [{"select": "family=Thrusters", "name": "Thruster {thrust} {n}"}]}""",
        """{"renames": [{"select": "type=battery", "name": "{name} [{type}] {facing} #{n}"}]}""",
        """{"groups": [{"path": "Vesper Diff/Power", "select": "family=Batteries", "mode": "add"}, {"path": "Vesper Diff", "select": "type=light"}]}""",
        """{"groups": [{"path": "Vesper Diff", "rename": "Vesper Renamed"}]}""",
        """{"toolbars": [{"controller": "main", "slots": [{"slot": "9.10", "group": "Vesper Renamed/Power", "action": "ResourceContainer.Mode", "value": "Charge"}, {"slot": "9.9", "group": "Vesper Renamed", "action": "Powerable.Enabled"}]}]}""",
        """{"toolbars": [{"controller": "main", "clear": [1]}]}""",
        """{"toolbars": [{"controller": "main", "slots": [{"slot": "1.1", "tool": "tool"}, {"slot": "1.2", "tool": "type=drill"}]}]}""",
        """{"toolbars": [{"controller": "terminal", "slots": [{"slot": "2.3", "block": "type=connector", "action": "Connector.Connect"}]}]}""",
        """{"toolbars": [{"controller": "main", "slots": [{"slot": "3.1", "block": "type=battery", "action": "Mode", "value": "Auto"}]}]}""",
        """{"toolbars": [{"controller": "main", "slots": [{"slot": "3.2", "group": "Vesper Renamed", "action": "Enabled"}]}]}""",
        """{"groups": [{"path": "Lift", "select": "thrust=up"}], "toolbars": [{"controller": "main", "slots": [{"slot": "4.1", "group": "Lift", "action": "ControlPanelThrustOverride", "value": "25%"}, {"slot": "4.2", "group": "Lift", "action": "ControlPanelThrustOverride", "value": 0.5}]}]}""",
        """{"toolbars": [{"controller": "main", "slots": [{"slot": "4.3", "group": "Lift", "action": "ControlPanelThrustOverride", "value": 50}]}]}""",
        """{"rename_grids": {"1": "Vesper Sub"}, "renames": [{"select": "!grid=0 terminal", "name": "{type:>12}|{n}"}]}""",
        """{"groups": [{"path": "Vesper Renamed/Power", "delete": true}, {"path": "Nope", "rename": "X"}]}""",
        """{"group": []}""",
        """{"renames": [{"select": "colour=red", "name": "x"}]}""",
        """{"grid": "1", "groups": [{"path": "Sub", "select": "terminal"}], "toolbars": [{"slots": [{"slot": "5.5", "clear": true}, {"slot": "5.6", "group": "Sub", "action": "Powerable.Enabled", "kind": "toggle"}]}]}""",
        """{"rename_grids": {"main": "Vesper Main"}}""",
        """{"rename_blueprint": "Vesper Diff Ship"}""",
    ];

    private const string Spec1 = """
        {"groups": [{"path": "Batteries", "select": "family=Batteries grid=0"}],
         "toolbars": [{"controller": "main", "slots": [
            {"slot": "2.1", "group": "Batteries", "action": "ResourceContainer.Mode", "value": "Charge"}]}]}
        """;

    public static JsonDict Edit(string target, string spec, string? @out = null, string? name = null)
    {
        var e = new JsonDict { ["target"] = target, ["spec"] = PyJson.Loads(spec) };
        if (@out is not null) e["out"] = @out;
        if (name is not null) e["name"] = name;
        return e;
    }

    public static List<object?> FixtureEdits()
    {
        var hopper = File.ReadAllText(Path.Combine(TestPaths.Output, "fixtures", "grasshopper_spec.json"));
        return
        [
            Edit("Grasshopper 1", hopper, "Vesper Copy", "Vesper Copy Title"),
            Edit("Grasshopper 1", hopper, "Vesper Copy"), // exists now
            Edit("Bullfrog SG-31 Grinder", """{"rename_blueprint": "Bullfrog Renamed"}""", "Bullfrog Copy"),
            Edit("Test World/Bullfrog", Spec1, "Nope"), // --out is for blueprints
            Edit("Test World/Bullfrog", Spec1),
            Edit("Nowhere/Ship", "{}"),
            Edit("Grasshopper 1", hopper),
        ];
    }

    public static JsonDict Plan(List<object?> targets, List<object?> worlds, List<object?> edits) => new()
    {
        ["targets"] = targets,
        ["worlds"] = worlds,
        ["ships_per_world"] = 3L,
        ["edits"] = edits,
        ["generic_edits"] = GenericEdits.Select(PyJson.Loads).ToList(),
        ["selectors"] = SelectorQueries.Cast<object?>().ToList(),
    };

    /// <summary>What the model reads of the player's data: blueprints, each world's save versions (savegame.vrb and
    /// .container-info, not the streamed-out blobs) and the game options that pick the version to load.</summary>
    public static void CopyUserData(string src, string data)
    {
        var bps = Path.Combine(src, "AppData", "Blueprints");
        if (Directory.Exists(bps)) ModelEnv.CopyDir(bps, Path.Combine(data, "AppData", "Blueprints"));
        var saves = Path.Combine(src, "AppData", "SaveGames");
        void CopySave(string from, string to)
        {
            Directory.CreateDirectory(to);
            foreach (var f in (string[])["savegame.vrb", ".container-info"])
                if (File.Exists(Path.Combine(from, f))) File.Copy(Path.Combine(from, f), Path.Combine(to, f));
        }
        if (Directory.Exists(saves))
        {
            foreach (var w in Directory.GetDirectories(saves))
            {
                if (!File.Exists(Path.Combine(w, "savegame.vrb"))) continue;
                var dst = Path.Combine(data, "AppData", "SaveGames", Path.GetFileName(w));
                CopySave(w, dst);
                foreach (var sub in (string[])[".autosaves", ".backups"])
                    if (Directory.Exists(Path.Combine(w, sub)))
                        foreach (var v in Directory.GetDirectories(Path.Combine(w, sub)))
                            CopySave(v, Path.Combine(dst, sub, Path.GetFileName(v)));
            }
        }
        var options = Path.Combine(src, "AppData", "EngineOptions", "GameOptions");
        if (File.Exists(options))
        {
            Directory.CreateDirectory(Path.Combine(data, "AppData", "EngineOptions"));
            File.Copy(options, Path.Combine(data, "AppData", "EngineOptions", "GameOptions"));
        }
        Directory.CreateDirectory(Path.Combine(data, "Temp", "Logs"));
    }

    public static void RunPython(JsonDict plan, string dataDir, string outFile)
    {
        var planFile = Path.Combine(Path.GetDirectoryName(outFile)!, "plan.json");
        File.WriteAllText(planFile, PyJson.Dumps(plan, indent: 2, ensureAscii: false));
        var script = Path.Combine(TestPaths.RepoRoot!, "tests", "Vesper.Core.Tests", "Differential", "model_reference.py");
        var psi = new ProcessStartInfo(Differential.Uv()!)
        {
            WorkingDirectory = TestPaths.RepoRoot!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in (string[])["run", "--quiet", "python", script, planFile, outFile]) psi.ArgumentList.Add(a);
        psi.Environment["SE2_DATA_DIR"] = dataDir;
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEndAsync();
        var outText = p.StandardOutput.ReadToEndAsync();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new InvalidOperationException($"python reference failed ({p.ExitCode}): {err.Result}{outText.Result}");
    }

    /// <summary>Two identical copies of the data, one per implementation; the plan through each; record by record.</summary>
    public static ModelDiffReport Run(JsonDict plan, Action<string> prepare, ITestOutputHelper output)
    {
        var work = TestPaths.Temp();
        var pyData = Path.Combine(work, "py", "SpaceEngineers2");
        var csData = Path.Combine(work, "cs", "SpaceEngineers2");
        prepare(pyData);
        prepare(csData);
        var pyOut = Path.Combine(work, "py.jsonl");
        var sw = Stopwatch.StartNew();
        RunPython(plan, pyData, pyOut);
        var pyTime = sw.Elapsed;
        sw.Restart();
        var cs = new CsRunner(csData, Path.Combine(work, "cs-errors.txt")).Run(plan);
        var csTime = sw.Elapsed;
        var py = File.ReadLines(pyOut).Where(l => l.Length > 0).Select(l => PyJson.Dumps(PyJson.Loads(l), ensureAscii: false)).ToList();
        File.WriteAllLines(Path.Combine(work, "py.canon.jsonl"), py);
        File.WriteAllLines(Path.Combine(work, "cs.jsonl"), cs);

        var report = new ModelDiffReport();
        var byOp = new SortedDictionary<string, (int Same, int Diff)>(StringComparer.Ordinal);
        for (int i = 0; i < Math.Max(py.Count, cs.Count); i++)
        {
            if (i >= py.Count || i >= cs.Count)
            {
                report.Mismatches.Add($"record {i}: only {(i < py.Count ? "python" : "C#")} has it: {(i < py.Count ? py[i] : cs[i])[..Math.Min(300, (i < py.Count ? py[i] : cs[i]).Length)]}");
                continue;
            }
            report.Compared++;
            var rec = (JsonDict)PyJson.Loads(py[i])!;
            var op = ((string)rec["op"]!).Split(' ')[0];
            if (rec["result"] is JsonDict { } r && Equals(r["ok"], false)) report.Errors++;
            else if (op == "edit") report.EditsSaved++;
            var (s, d) = byOp.GetValueOrDefault(op);
            if (py[i] == cs[i])
            {
                report.Same++;
                byOp[op] = (s + 1, d);
                continue;
            }
            var (pyStrict, pyRaw) = SplitRaw(py[i]);
            var (csStrict, csRaw) = SplitRaw(cs[i]);
            if (pyStrict == csStrict)
            {
                report.CompressedOnly.Add($"record {i} {rec["op"]} {rec["target"]}: python {pyRaw}, C# {csRaw}");
                byOp[op] = (s + 1, d);
                continue;
            }
            byOp[op] = (s, d + 1);
            var a = Encoding.UTF8.GetBytes(pyStrict);
            var b = Encoding.UTF8.GetBytes(csStrict);
            int at = FirstDifference(a, b);
            report.Mismatches.Add($"record {i} {rec["op"]} {rec["target"]}: at {at}\n  python ...{Around(a, at)}...\n  C#     ...{Around(b, at)}...");
        }
        output.WriteLine($"{report.Compared} records compared ({report.Errors} of them errors, {report.EditsSaved} saved edits), {report.Same} identical, " +
                         $"{report.CompressedOnly.Count} identical but for the compressed bytes of a .vrb with the same content, " +
                         $"{report.Mismatches.Count} mismatches; python {pyTime.TotalSeconds:F1} s, C# {csTime.TotalSeconds:F1} s");
        output.WriteLine(string.Join(", ", byOp.Select(kv => $"{kv.Key} {kv.Value.Same}/{kv.Value.Same + kv.Value.Diff}")));
        foreach (var m in report.CompressedOnly.Take(20)) output.WriteLine("COMPRESSED BYTES " + m);
        foreach (var m in report.Mismatches.Take(40)) output.WriteLine("MISMATCH " + m);
        output.WriteLine($"records: {work}");
        if (report.Mismatches.Count == 0 && Environment.GetEnvironmentVariable("VESPER_DIFF_KEEP") is not { Length: > 0 }) TryDelete(work);
        return report;
    }

    /// <summary>A record without the raw hashes of the archives an edit wrote, and those hashes.</summary>
    private static (string Strict, string Raw) SplitRaw(string line)
    {
        var rec = (JsonDict)PyJson.Loads(line)!;
        object? raw = null;
        if (rec["result"] is JsonDict r && r.GetValueOrDefault("value") is JsonDict v && v.GetValueOrDefault("files") is JsonDict f
            && f.TryGetValue("vrb_raw", out raw))
            f.Remove("vrb_raw");
        return (PyJson.Dumps(rec, ensureAscii: false), PyJson.Dumps(raw));
    }

    private static void TryDelete(string dir)
    {
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    public static int FirstDifference(byte[] a, byte[] b)
    {
        int n = Math.Min(a.Length, b.Length);
        for (int i = 0; i < n; i++)
            if (a[i] != b[i]) return i;
        return a.Length == b.Length ? -1 : n;
    }

    public static string Around(byte[] a, int at)
    {
        int from = Math.Max(0, at - 150), to = Math.Min(a.Length, at + 150);
        return Encoding.UTF8.GetString(a, from, to - from);
    }

    /// <summary>The C# twin of model_reference.py: the same operations in the same order, the same normalization.</summary>
    private sealed class CsRunner(string data, string errorLog)
    {
        private readonly string _data = PyPath.Norm(Path.GetFullPath(data));
        private readonly Dictionary<(string, long, long), (string, string?)> _hashes = new();
        private readonly List<string> _lines = [];
        private Catalog Catalog => ModelEnv.Catalog;

        public List<string> Run(JsonDict plan)
        {
            var oldData = Environment.GetEnvironmentVariable("SE2_DATA_DIR");
            var (oldCheck, oldDescribe) = (GameGuard.CheckWorldNotLoaded, GameGuard.DescribeGame);
            Environment.SetEnvironmentVariable("SE2_DATA_DIR", _data);
            GameGuard.CheckWorldNotLoaded = _ => new WorldCheck(true, "Space Engineers 2 is not running");
            GameGuard.DescribeGame = () => "Space Engineers 2 is not running";
            try
            {
                Plan(plan);
            }
            finally
            {
                Environment.SetEnvironmentVariable("SE2_DATA_DIR", oldData);
                (GameGuard.CheckWorldNotLoaded, GameGuard.DescribeGame) = (oldCheck, oldDescribe);
            }
            return _lines;
        }

        private static List<object?> L(object? o) => o as List<object?> ?? [];

        private void Plan(JsonDict plan)
        {
            var targets = L(plan.GetValueOrDefault("targets")).Cast<string>().ToList();
            var n = (int)(long)(plan.GetValueOrDefault("ships_per_world") ?? 3L)!;
            Op("list_blueprints", null, () => Blueprint.ListBlueprints());
            Op("list_worlds", null, () => Worlds.ListWorlds());
            foreach (var w in L(plan.GetValueOrDefault("worlds")).Cast<string>())
            {
                Op("ships", w, () =>
                {
                    var world = World.Resolve(w);
                    var r = Worlds.WorldShips(world, Catalog);
                    return new JsonDict
                    {
                        ["version"] = r.Version.Label,
                        ["why"] = r.Why,
                        ["names"] = world.Names.Order(StringComparer.Ordinal).ToList(),
                        ["versions"] = world.Versions().Select(x => new List<object?> { x.Kind, x.Rel, x.Ticks, x.Label }).ToList(),
                        ["ships"] = r.Ships.Select(s =>
                        {
                            var d = s.ToDict();
                            d["grids_list"] = s.Grids.ToList();
                            return d;
                        }).ToList(),
                    };
                });
                try
                {
                    var world = World.Resolve(w);
                    var found = Worlds.WorldShips(world, Catalog).Ships;
                    var names = found.GroupBy(s => s.Name).ToDictionary(g => g.Key, g => g.Count());
                    targets.AddRange(found.Where(s => s.Controllers > 0 && !s.Npc).Take(n)
                        .Select(s => $"{world.Name}/{(names[s.Name] > 1 ? s.Ref : s.Name)}"));
                }
                catch (BlueprintException)
                {
                }
            }
            Op("targets", null, () => targets);
            var selectors = L(plan.GetValueOrDefault("selectors")).Cast<string>().ToList();
            foreach (var t in targets)
            {
                Op("info", t, () => Info(Open(t)));
                Op("blocks", t, () => Blocks(Open(t)));
                Op("groups", t, () => Groups(Open(t)));
                Op("toolbars", t, () => Toolbars(Open(t)));
                Op("actions", t, () => Actions(Open(t), "terminal"));
                Op("suggest", t, () => Spec.SuggestSpec(Open(t)));
                Op("suggest_all", t, () => Spec.StripNotes(Spec.SuggestSpec(Open(t), includeGrouped: true)));
                foreach (var s in selectors)
                    Op("select " + s, t, () => Selectors.SelectBlocks(Open(t), s).Select(b => b.Ref).ToList());
            }
            foreach (var e in L(plan.GetValueOrDefault("edits")).Cast<JsonDict>())
                Op("edit", e["target"], () => Edit((string)e["target"]!, (JsonDict)e["spec"]!, e.GetValueOrDefault("out") as string,
                    e.GetValueOrDefault("name") as string));
            var generic = L(plan.GetValueOrDefault("generic_edits")).Cast<JsonDict>().ToList();
            foreach (var t in targets)
            {
                Op("edit suggest", t, () => Edit(t, Spec.SuggestSpec(Open(t))));
                for (int i = 0; i < generic.Count; i++)
                {
                    var spec = generic[i];
                    Op($"edit {i}", t, () => Edit(t, spec));
                }
                Op("final", t, () => new JsonDict { ["info"] = Info(Open(t)), ["toolbars"] = Toolbars(Open(t)), ["groups"] = Groups(Open(t)) });
            }
        }

        private Blueprint Open(string t) => Worlds.OpenTarget(t, Catalog);

        private void Op(string op, object? target, Func<object?> fn)
        {
            JsonDict result;
            try
            {
                result = new JsonDict { ["ok"] = true, ["value"] = Norm(Canon(fn())) };
            }
            catch (Exception e)
            {
                var type = e switch
                {
                    BlueprintException => "BlueprintError",
                    KeyNotFoundException => "KeyError",
                    PyValueError => "ValueError",
                    PyIndexError => "IndexError",
                    PyTypeError => "TypeError",
                    FileNotFoundException or DirectoryNotFoundException => "FileNotFoundError",
                    _ => e.GetType().Name,
                };
                result = new JsonDict { ["ok"] = false, ["error"] = Norm(e.Message), ["type"] = type };
                File.AppendAllText(errorLog, $"{op} {target}: {e}\n\n");
            }
            _lines.Add(PyJson.Dumps(new JsonDict { ["op"] = op, ["target"] = target, ["result"] = result }, ensureAscii: false));
        }

        /// <summary>The value as JSON gives it back (lists, dicts, long, double), like Python's json.dumps/loads.</summary>
        private static object? Canon(object? v) => PyJson.Loads(PyJson.Dumps(v, ensureAscii: false, @default: o => o.ToString()));

        private object? Norm(object? o)
        {
            switch (o)
            {
                case string s:
                    return s.Contains(_data, StringComparison.Ordinal) ? Stamp.Replace(s.Replace(_data, "<DATA>"), "-<STAMP>") : s;
                case JsonDict d:
                    var x = new JsonDict();
                    foreach (var (k, v) in d) x[k] = Norm(v);
                    return x;
                case List<object?> l:
                    return l.Select(Norm).ToList();
                default:
                    return o;
            }
        }

        private static JsonDict CountOf(IEnumerable<string?> items, bool mostCommon)
        {
            var counts = new List<(string? Key, long N)>();
            foreach (var k in items)
            {
                int i = counts.FindIndex(c => c.Key == k);
                if (i < 0) counts.Add((k, 1));
                else counts[i] = (k, counts[i].N + 1);
            }
            if (mostCommon) counts = counts.OrderByDescending(c => c.N).ToList(); // stable, like Counter.most_common
            var d = new JsonDict();
            foreach (var (k, c) in counts) d[k ?? "null"] = c;
            return d;
        }

        private static JsonDict Info(Blueprint bp)
        {
            var mc = bp.MainController();
            var grids = new List<object?>();
            foreach (var g in bp.Grids)
            {
                var blocks = g.Blocks;
                var term = blocks.Where(b => b.IsTerminal).ToList();
                grids.Add(new JsonDict
                {
                    ["index"] = g.Index, ["name"] = g.Name, ["raw_name"] = g.RawName, ["root_index"] = g.RootIndex,
                    ["entity"] = g.Entity, ["blocks"] = blocks.Count, ["terminal_blocks"] = term.Count,
                    ["groups"] = g.AllGroups().Select(x => x.PathStr).ToList(),
                    ["thrusters_by_push_direction"] = CountOf(term.Where(b => b.ThrustDirection is { Length: > 0 })
                        .Select(b => bp.ShipDirection(b.ThrustDirection!)), false),
                    ["families"] = CountOf(term.Select(b => b.Family), true),
                });
            }
            var ctrls = new List<object?>();
            foreach (var c in bp.Controllers())
            {
                var v = c.Toolbar!.View();
                ctrls.Add(new JsonDict
                {
                    ["ref"] = c.Ref, ["name"] = c.Name, ["main"] = Equals(c, mc), ["pages"] = c.Toolbar.Shape.Pages,
                    ["slots_per_page"] = c.Toolbar.Shape.Slots, ["used_slots"] = v.Count(x => x.TargetKind != "empty"),
                });
            }
            var data = new JsonDict
            {
                ["name"] = bp.Name, ["kind"] = bp.Kind, ["folder"] = bp.Folder, ["game_version"] = bp.GameVersion,
                ["title"] = bp.Title, ["grids"] = grids, ["controllers"] = ctrls, ["issues"] = bp.Validate(),
                ["all_grids"] = bp.AllGrids().Select(g => new List<object?> { g.RootIndex, g.Index, g.Label, g.Name }).ToList(),
                ["all_blocks"] = bp.AllBlocks().Count,
            };
            if (bp is WorldShip ws)
            {
                data["world"] = ws.World.DisplayName;
                data["world_folder"] = ws.World.Name;
                data["editing"] = ws.Version.Label;
                data["editing_reason"] = ws.VersionReason;
                data["ship"] = ws.Ship.ToDict();
            }
            return data;
        }

        private static List<object?> Blocks(Blueprint bp) => Selectors.SelectBlocks(bp, null).Select(b =>
        {
            var g = b.Grid.GroupOf(b);
            var td = b.ThrustDirection;
            var cell = b.OccupiedCell;
            return (object?)new JsonDict
            {
                ["ref"] = b.Ref, ["name"] = b.Name, ["raw_name"] = b.RawName, ["type"] = b.TypeName, ["family"] = b.Family,
                ["composite"] = b.Composite, ["group"] = g?.PathStr,
                ["thrust"] = td is { Length: > 0 } ? bp.ShipDirection(td) : null, ["facing"] = bp.ShipDirection(b.Direction("Forward")),
                ["custom_name"] = b.HasCustomName, ["toolbar"] = b.Toolbar is not null, ["terminal"] = b.IsTerminal,
                ["tool"] = b.Tool, ["cell"] = new List<object?> { cell.X, cell.Y, cell.Z }, ["components"] = b.ComponentNames.ToList(),
            };
        }).ToList();

        private static List<object?> Groups(Blueprint bp)
        {
            var result = new List<object?>();
            foreach (var g in bp.Grids)
                foreach (var grp in g.AllGroups())
                    result.Add(new JsonDict
                    {
                        ["grid"] = g.Index, ["path"] = grp.PathStr, ["direct_blocks"] = grp.Blocks.Select(b => b.Ref).ToList(),
                        ["total_blocks"] = grp.AllBlocks().Count, ["show_in_terminal"] = grp.ShowInTerminal,
                    });
            return result;
        }

        private static List<object?> Toolbars(Blueprint bp) => bp.Controllers().Select(c =>
        {
            var tb = c.Toolbar!;
            return (object?)new JsonDict
            {
                ["controller"] = c.Ref, ["name"] = c.Name, ["pages"] = tb.Shape.Pages, ["slots_per_page"] = tb.Shape.Slots,
                ["tiles"] = tb.View().Select(v =>
                {
                    var d = v.ToDict();
                    d["slot"] = $"{v.Page}.{v.Slot}";
                    d["in_game"] = v.InGame();
                    d["describe"] = v.Describe();
                    return d;
                }).ToList(),
            };
        }).ToList();

        private static List<object?> Actions(Blueprint bp, string selector)
        {
            var (acts, support) = Spec.AvailableActions(Selectors.SelectBlocks(bp, selector));
            return acts.Select(a => (object?)new JsonDict
            {
                ["action"] = a.Key, ["kind"] = a.Kind, ["label"] = bp.Catalog is { } cat ? cat.Text(a.Label) : a.Label,
                ["value_type"] = a.ValueType,
                ["options"] = a.Enum is { Count: > 0 } ? bp.EnumOptions(a).Select(o => o.Name == o.Label ? o.Name : $"{o.Name} ({o.Label})").ToList() : null,
                ["range"] = a.Range is { Count: > 0 } ? a.Range.ToList() : null,
                ["blocks"] = support[(a.Kind, a.DetailModel, a.Member)],
            }).ToList();
        }

        private JsonDict Edit(string target, JsonDict spec, string? @out = null, string? name = null)
        {
            var bp = Open(target);
            var rep = Spec.ApplySpec(bp, spec).ToDict();
            rep["issues"] = bp.Validate();
            var save = bp.Save(@out, backup: true, newName: !string.IsNullOrEmpty(@out) ? name : null);
            rep["save"] = save;
            rep["files"] = Digest(save.GetValueOrDefault("backup") as string);
            return rep;
        }

        /// <summary>sha256 of what a .vrb holds (see archive_hash in the script), or null when it is not an archive.</summary>
        private static string? ArchiveHash(byte[] data)
        {
            if (!Archive.IsArchive(data)) return null;
            RawArchive a;
            try
            {
                a = Archive.Read(data);
            }
            catch (Exception)
            {
                return null;
            }
            static string Sha(byte[] b) => Convert.ToHexStringLower(SHA256.HashData(b));
            var parts = new List<string>
            {
                $"v{a.Version}",
                "b" + string.Join(",", a.Bundles.Select(b => $"{b.Name}:{b.VersionString}")),
                $"c{a.BundleCompression},{a.TypeCompression},{a.ChunkTableCompression}",
                "t" + Sha(a.TypeTable),
            };
            parts.AddRange(new[] { a.Main }.Concat(a.Chunks).Select(c =>
                $"k{c.Name}:{c.RootType}:{c.Compression}:{(c.DeltaEncoded ? 1 : 0)}:{Sha(c.Data)}"));
            return Sha(Encoding.UTF8.GetBytes(string.Join(";", parts)));
        }

        private (string Hash, string? Raw) FileHash(string p)
        {
            var fi = new FileInfo(p);
            var key = (p, fi.LastWriteTimeUtc.Ticks, fi.Length);
            if (_hashes.TryGetValue(key, out var h)) return h;
            var bytes = File.ReadAllBytes(p);
            if (fi.Name is ".container-info" or "vesper-backup.json")
            {
                var text = Encoding.UTF8.GetString(bytes);
                text = Times.Replace(text, m => $"\"{m.Groups[1].Value}\": \"<TIME>\"").Replace(PyJson.Dumps(_data)[1..^1], "<DATA>");
                bytes = Encoding.UTF8.GetBytes(text);
            }
            else if (p.EndsWith(".vrb", StringComparison.Ordinal) && ArchiveHash(bytes) is { } content)
            {
                return _hashes[key] = ("vrb " + content, Convert.ToHexStringLower(SHA256.HashData(bytes)));
            }
            return _hashes[key] = (Convert.ToHexStringLower(SHA256.HashData(bytes)), null);
        }

        private List<object?> Tree(string top, string? skip, List<(string Rel, string Hash)> raw)
        {
            var files = new List<(string Rel, string Hash)>();
            void Walk(string dir)
            {
                foreach (var f in Directory.GetFiles(dir))
                {
                    var rel = Path.GetRelativePath(top, f).Replace('\\', '/');
                    var (h, r) = FileHash(f);
                    files.Add((rel, h));
                    if (r is not null) raw.Add((rel, r));
                }
                foreach (var d in Directory.GetDirectories(dir))
                    if (!(dir == top && Path.GetFileName(d) == skip)) Walk(d);
            }
            Walk(top);
            return Pairs(files);
        }

        private static List<object?> Pairs(IEnumerable<(string Rel, string Hash)> items) =>
            items.OrderBy(f => f.Rel, StringComparer.Ordinal).ThenBy(f => f.Hash, StringComparer.Ordinal)
                .Select(f => (object?)new List<object?> { f.Rel, f.Hash }).ToList();

        private JsonDict Digest(string? backup)
        {
            var bk = Path.Combine(_data, "VesperBackups");
            static long Count(string d) => Directory.Exists(d) ? Directory.GetDirectories(d).Count(x => Path.GetFileName(x) != "Worlds") : 0;
            var raw = new List<(string Rel, string Hash)>();
            var result = new JsonDict
            {
                ["files"] = Tree(_data, "VesperBackups", raw),
                ["backups"] = new List<object?> { Count(bk), Count(Path.Combine(bk, "Worlds")) },
            };
            if (backup is not null) result["backup"] = Directory.Exists(backup) ? Tree(backup, null, raw) : null;
            result["vrb_raw"] = Pairs(raw);
            return result;
        }
    }
}
