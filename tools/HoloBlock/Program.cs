// Builds the Vesper Holo Table content project (SE2Vesper/content/VesperHolo) from the installed game.
//
// The block is a clone of the vanilla Table 2.5 m (Table250) under new GUIDs: model, breakable, placement, effects and
// recipe stay shared with vanilla, only the block's own definitions are copied. The plugin finds it by its cube block
// GUID (GameDrone.HoloBlockDefinition) and treats it as a table and a holo emitter in one.
//
//   dotnet run -c Release --project tools/HoloBlock -- [--game <SE2 install>] [--out SE2Vesper/content]
//
// Writes VesperHolo/VesperHolo.vrgproj, Content/Blocks/VesperHoloTable/*.def, and the two binary indexes the game needs
// to load a content project: Content/definitionsets.vrb (which definitions exist, with their template bases) and
// Content/contentcache.vrb (definition GUID -> file). Both are encoded with the vanilla files' type tables and checked
// by decoding them again. Read-only on the game; the output is deterministic. See tools/HoloBlock/README.md.

using Vesper.Core;
using Vesper.Core.Json;
using Vesper.Core.Vrb;

const string Project = "VesperHolo";
const string Rel = "Blocks\\VesperHoloTable\\";
const string VanillaProject = "56dacb76-e25e-468a-9432-21964a9a0569";
const string VanillaBlockKind = "0526d425-dafa-47be-80bd-d52499eef9ec"; // a vanilla BlockKind entry, the template for ours

var g = new Dictionary<string, string>
{
    ["project"] = "cdfd5481-c4ac-40af-ba46-fe6249d459b7",
    ["binding"] = "1c516ca5-6e29-4f09-8c9b-21571e3ede55",
    ["server"] = "51fbe388-19c9-4efc-bff2-ced00f1f0e94",
    ["client"] = "e76692a4-f182-4dce-a57c-e60d5e1bed32",
    ["servercomp"] = "89fc6d82-1189-4137-a266-5056f9e8485c",
    ["clientcomp"] = "927edb6c-8181-4bf6-bef5-3c9403d88794",
    ["cubeblock"] = "c20781dd-db8f-4a62-b51c-26f8b4dfe85e", // GameDrone.HoloBlockDefinition
    ["blockkind"] = "cfc6407d-fd63-4bb0-ac43-0808d3de2bac",
};
// vanilla Table250 guid -> clone guid, in this order
(string Old, string New)[] remap =
[
    ("139a9186-48a6-4e36-947b-ad6527ae1e65", g["binding"]),
    ("0a5464dd-6b26-44ef-a59f-e141c73869b0", g["server"]),
    ("14d567da-f57c-4ad0-925a-23a89c22109f", g["client"]),
    ("25ddd4d8-737b-412c-ab63-3b8870059a5b", g["servercomp"]),
    ("5cc41587-f9dd-4a08-b32c-469ea40325d3", g["clientcomp"]),
    ("2e6fa024-1ae5-4d97-be3d-77054bdb658d", g["cubeblock"]),
];
// vanilla file -> clone file
(string Vanilla, string Clone)[] files =
[
    ("Table250.def", "VesperHoloTable.def"),
    ("Table250_Server.def", "VesperHoloTable_Server.def"),
    ("Table250_Client.def", "VesperHoloTable_Client.def"),
    ("Table250_ServerComposition.def", "VesperHoloTable_ServerComposition.def"),
    ("Table250_ClientComposition.def", "VesperHoloTable_ClientComposition.def"),
    ("Table250_StructuralCubeBlockDefinition.def", "VesperHoloTable_CubeBlockDefinition.def"),
];
var tableGroup = new JsonDict { ["Key"] = "59af1d86-77de-4d8b-bbd3-1d8ed1876b4a", ["Value"] = "697037e5-dc57-4d54-a85a-f469ffe8c36f" };

string? game = null;
var outDir = Path.Combine(RepoRoot(), "SE2Vesper", "content");
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--game" when i + 1 < args.Length:
            game = args[++i];
            break;
        case "--out" when i + 1 < args.Length:
            outDir = args[++i];
            break;
        case "-h" or "--help":
            Console.WriteLine("usage: VesperHoloBlock [--game <SE2 install>] [--out <folder; default SE2Vesper/content>]");
            return 0;
        default:
            Console.Error.WriteLine($"unknown argument {args[i]} (--help)");
            return 2;
    }
}

var vanilla = Paths.ContentDir(game);
var root = Path.Combine(outDir, Project);
var content = Path.Combine(root, "Content");
var blocks = Path.Combine(content, "Blocks", "VesperHoloTable");
Directory.CreateDirectory(blocks);
BlockDefs();
ProjectFile();
var n = DefinitionSets(Path.Combine(content, "definitionsets.vrb"));
var mapping = ContentCache(Path.Combine(content, "contentcache.vrb"));
foreach (var m in mapping) Console.WriteLine($"{m["ResourceHandle"]}  {m["FileHandle"]}");
Console.WriteLine($"{n} definition entries; wrote {root}");
return 0;

// The repository this tool is in (the folder holding SE2Vesper/), from the build output or the working directory.
static string RepoRoot()
{
    foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
    {
        for (var d = new DirectoryInfo(start); d is not null; d = d.Parent)
        {
            if (File.Exists(Path.Combine(d.FullName, "SE2Vesper", "SE2Vesper.slnx"))) return d.FullName;
        }
    }
    return Directory.GetCurrentDirectory();
}

// JSON with indent 2 and the platform's line ends, as these files have always been written.
static void WriteJson(string path, object? doc) => PyPath.WriteText(path, PyJson.Dumps(doc, indent: 2));

static JsonDict Dict(object? o) => (JsonDict)o!;

static List<object?> List(object? o) => (List<object?>)o!;

// A copy of d with the changes: keys it has keep their place, new ones go at the end.
static JsonDict With(JsonDict d, params (string Key, object? Value)[] changes)
{
    var o = new JsonDict();
    foreach (var (k, v) in d) o[k] = v;
    foreach (var (k, v) in changes) o[k] = v;
    return o;
}

// Encodes `value` with the type table and bundles of a vanilla archive, checks it decodes, writes it.
static void EncodeLike(string original, object? value, string output)
{
    var doc = Document.Load(original);
    doc.Root = JsonView.FromJson(doc.Model, doc.RootSchema, value);
    var data = doc.Encode();
    Document.Decode(data);
    File.WriteAllBytes(output, data);
}

void BlockDefs()
{
    var table = Path.Combine(vanilla, "Blocks", "Table", "250");
    foreach (var (src, dst) in files)
    {
        var text = PyPath.ReadText(Path.Combine(table, src));
        foreach (var (old, @new) in remap) text = text.Replace(old, @new, StringComparison.Ordinal);
        var doc = Dict(PyJson.Loads(text));
        if (dst.EndsWith("CubeBlockDefinition.def", StringComparison.Ordinal))
        {
            var v = Dict(doc["$Value"]);
            Dict(v["UIData"])["Name"] = "Vesper Holo Table"; // a LocKey; a missing key evaluates to the key itself
            v["BlockKind"] = g["blockkind"];
        }
        WriteJson(Path.Combine(blocks, dst), doc);
    }
    WriteJson(Path.Combine(blocks, "VesperHoloTable_BlockKindDefinition.def"), new JsonDict
    {
        ["$Bundles"] = new JsonDict { ["Game2"] = "2.0.1.1811", ["System.Runtime"] = "1.0.0.0", ["VRage"] = "2.0.1.1811" },
        ["$Type"] = "Game2:Keen.Game2.Simulation.StreamedUI.Categories.BlockKindDefinitionObjectBuilder",
        ["$Value"] = new JsonDict
        {
            ["Guid"] = g["blockkind"],
            ["Name"] = "Vesper Holo Table",
            ["Description"] = "Vesper Holo Table",
            ["OrderingPriority"] = 1L,
            // the vanilla Table block group (Decor > Interior), which the initial survival unlocks already cover
            ["BlockGroups"] = new List<object?> { tableGroup },
        },
    });
}

// A Mod project depending on Vanilla (and through it Engine).
void ProjectFile() => WriteJson(Path.Combine(root, $"{Project}.vrgproj"), new JsonDict
{
    ["$Bundles"] = new JsonDict { ["System.Runtime"] = "1.0.0.0", ["VRage"] = "0.12.9.606" },
    ["$Type"] = "VRage:Keen.VRage.Core.Project.VRageProjectData",
    ["$Value"] = new JsonDict
    {
        ["Name"] = Project,
        ["Version"] = null,
        ["Type"] = "Mod",
        ["ProjectID"] = new JsonDict { ["Guid"] = g["project"], ["ModId"] = null, ["ServiceId"] = "" },
        ["ModSetup"] = null,
        ["ProjectDependencies"] = new List<object?> { new JsonDict { ["Guid"] = VanillaProject, ["ModId"] = null, ["ServiceId"] = "" } },
        ["ProjectDirectories"] = new List<object?>(),
        ["UsedBuildStream"] = "",
        ["DefinitionSetNames"] = new List<object?> { "World" },
        ["GameExecutable"] = "",
        ["GameExecutableSearchPaths"] = new List<object?>(),
        ["ReferencedAssemblies"] = new List<object?>(),
        ["ReferencedAssembliesSearchPaths"] = new List<object?>(),
        ["EditorExtensionAssemblies"] = new List<object?>(),
        ["EditorExtensionAssembliesSearchPaths"] = new List<object?>(),
        ["SkipContentMounting"] = false,
        ["EnableIgnoreProcessingErrorFlags"] = false,
    },
});

// Our clones use the same template bases as vanilla Table250. The bases are repeated as stubs (same type, flags, kind
// and base as in vanilla) listing our partials, which DefinitionList.Merge appends to vanilla's.
int DefinitionSets(string output)
{
    var original = Path.Combine(vanilla, "definitionsets.vrb");
    var doc = Document.Load(original);
    var sets = Dict(JsonView.ToJson(doc.Model, doc.RootSchema, doc.Root));
    var worldSet = Dict(List(List(sets["DefinitionSets"])[0])[1]);
    var world = new Dictionary<string, JsonDict>();
    foreach (var pair in List(worldSet["_definitions"]))
        world[(string)List(pair)[0]!] = Dict(List(pair)[1]);
    var entries = new JsonDict();
    foreach (var (old, @new) in remap)
    {
        var v = world[old];
        entries[@new] = With(v, ("Guid", @new), ("PartialDefinitions", new List<object?>()), ("PriorityOverrides", new List<object?>()));
        var @base = (string)v["BaseGuid"]!;
        if (!entries.ContainsKey(@base))
            entries[@base] = With(world[@base], ("PartialDefinitions", new List<object?>()), ("PriorityOverrides", new List<object?>()));
        List(Dict(entries[@base])["PartialDefinitions"]).Add(@new);
    }
    entries[g["blockkind"]] = With(world[VanillaBlockKind], ("Guid", g["blockkind"]));
    var definitions = entries.Select(e => (object?)new List<object?> { e.Key, e.Value }).ToList();
    var value = new JsonDict
    {
        ["DefinitionSets"] = new List<object?> { new List<object?> { "World", new JsonDict { ["_definitions"] = definitions } } },
    };
    EncodeLike(original, value, output);
    return entries.Count;
}

List<JsonDict> ContentCache(string output)
{
    var original = Path.Combine(vanilla, "contentcache.vrb");
    var doc = Document.Load(original);
    var cache = Dict(JsonView.ToJson(doc.Model, doc.RootSchema, doc.Root));
    var names = Directory.GetFiles(blocks, "*.def").Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal);
    var mapping = names.Select(f => new JsonDict
    {
        ["ResourceHandle"] = "{G}" + (string)Dict(Dict(PyJson.Loads(PyPath.ReadText(Path.Combine(blocks, f))))["$Value"])["Guid"]!,
        ["FileHandle"] = Rel + f,
    }).ToList();
    EncodeLike(original, With(cache, ("BlobData", new List<object?>()), ("Mapping", mapping.Cast<object?>().ToList())), output);
    return mapping;
}
