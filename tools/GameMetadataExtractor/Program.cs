// Extracts toolbar-action and component metadata from the Space Engineers 2 assemblies WITHOUT executing them
// (System.Reflection.MetadataLoadContext). The rules mirror the game's own discovery code:
//   Keen.Game2.Simulation.StreamedUI.Terminal.ControlPanel.BlockDetails.ToolbarActionInfo
//   Keen.Game2.Simulation.StreamedUI.Terminal.ControlPanel.BlockDetails.BlockDetailProviderIndexer
//
// Usage: dotnet run -- <SpaceEngineers2 install dir> <output.json>

using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

const string DetailNs = "Keen.Game2.Simulation.StreamedUI.Terminal.ControlPanel.BlockDetails";

if (args.Length < 2)
{
    Console.Error.WriteLine("usage: GameMetadataExtractor <SE2 install dir> <output.json>");
    return 2;
}

string gameDir = Path.Combine(args[0], "Game2");
string outPath = args[1];

var paths = new List<string>(Directory.GetFiles(gameDir, "*.dll"));
paths.AddRange(Directory.GetFiles(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "*.dll"));
// Prefer the game's copies of any assembly that also exists in the runtime directory.
var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
foreach (var p in paths)
{
    var n = Path.GetFileNameWithoutExtension(p);
    if (!byName.ContainsKey(n)) byName[n] = p;
}

using var mlc = new MetadataLoadContext(new PathAssemblyResolver(byName.Values), "System.Private.CoreLib");

Assembly Load(string name) => mlc.LoadFromAssemblyPath(Path.Combine(gameDir, name + ".dll"));

var gameAssemblies = new[] { "Game2.Simulation", "Game2.Game", "VRage.Core", "VRage.Core.Game", "VRage.Game", "VRage.DCS", "VRage.Library", "VRage.Physics", "VRage.Voxels", "VRage.Water" }
    .Where(n => File.Exists(Path.Combine(gameDir, n + ".dll")))
    .Select(Load)
    .ToList();
var sim = gameAssemblies.First(a => a.GetName().Name == "Game2.Simulation");

static Type[] SafeTypes(Assembly a)
{
    try { return a.GetTypes(); }
    catch (ReflectionTypeLoadException e) { return e.Types.Where(t => t != null).ToArray()!; }
}

static string Bundle(Type t)
{
    var asm = t.Assembly.GetName().Name ?? "";
    if (asm.StartsWith("Game2")) return "Game2";
    if (asm.StartsWith("VRage")) return "VRage";
    return "System.Runtime";
}

static string QName(Type t)
{
    if (t.IsGenericType && !t.IsGenericTypeDefinition)
    {
        var def = QName(t.GetGenericTypeDefinition());
        return def.Split('`')[0] + "<" + string.Join(", ", t.GetGenericArguments().Select(QName)) + ">";
    }
    var full = t.FullName ?? t.Name;
    if (t.Assembly.GetName().Name is "System.Private.CoreLib") return full;
    return Bundle(t) + ":" + full;
}

static CustomAttributeData? Attr(MemberInfo m, string name)
{
    try
    {
        return m.GetCustomAttributesData().FirstOrDefault(a => a.AttributeType.Name == name || a.AttributeType.Name.StartsWith(name + "`"));
    }
    catch { return null; }
}

static bool Has(MemberInfo m, string name) => Attr(m, name) != null;

static string? FirstStringArg(CustomAttributeData? a)
{
    if (a == null) return null;
    foreach (var arg in a.ConstructorArguments)
        if (arg.Value is string s) return s;
    return null;
}

static IEnumerable<Type> BaseChain(Type t)
{
    for (var b = t; b != null; b = b.BaseType) yield return b;
}

static JsonNode? EnumInfo(Type t)
{
    if (!t.IsEnum) return null;
    var values = new JsonObject();
    foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.Static))
    {
        try { values[f.Name] = JsonValue.Create(Convert.ToInt64(f.GetRawConstantValue())); }
        catch { values[f.Name] = null; }
    }
    return values;
}

// ---- component class hierarchy -------------------------------------------------------------
var components = new JsonObject();
foreach (var asm in gameAssemblies)
foreach (var t in SafeTypes(asm))
{
    if (!t.IsClass || t.FullName == null) continue;
    bool isComponent = false;
    try { isComponent = BaseChain(t).Any(b => b.FullName == "Keen.VRage.DCS.Components.Component"); } catch { }
    if (!isComponent) continue;
    var chain = new JsonArray();
    try { foreach (var b in BaseChain(t).Skip(1)) { if (b.FullName == "System.Object") break; chain.Add(QName(b)); } } catch { }
    var ifaces = new JsonArray();
    try { foreach (var i in t.GetInterfaces()) if (i.Namespace?.StartsWith("Keen") == true) ifaces.Add(QName(i)); } catch { }
    components[QName(t)] = new JsonObject { ["bases"] = chain, ["interfaces"] = ifaces, ["abstract"] = t.IsAbstract };
}

// ---- detail models and their toolbar actions -----------------------------------------------
var detailModels = new JsonArray();
foreach (var t in SafeTypes(sim))
{
    if (!Has(t, "BlockDetailProviderAttribute")) continue;
    var required = new JsonArray();
    foreach (var b in BaseChain(t))
    {
        if (b.FullName == "System.Object") break;
        foreach (var f in b.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
        {
            if (Has(f, "ComponentAttribute")) required.Add(QName(f.FieldType));
        }
    }
    var actions = new JsonArray();
    foreach (var m in t.GetMembers(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public))
    {
        if (Has(m, "NoToolbarActionAttribute")) continue;
        string? label = FirstStringArg(Attr(m, "ActionLabelAttribute")) ?? FirstStringArg(Attr(m, "LabelAttribute"));
        if (m is PropertyInfo p)
        {
            var setter = p.SetMethod;
            if (setter == null || !setter.IsPublic || !Has(p, "SyncFromClients")) continue;
            var range = Attr(p, "RangeAttribute");
            var node = new JsonObject
            {
                ["member"] = p.Name,
                ["kind"] = p.PropertyType.FullName == "System.Boolean" ? "toggle+set" : "set",
                ["detailModelType"] = p.DeclaringType!.FullName,
                ["valueType"] = QName(p.PropertyType),
                ["label"] = label ?? p.Name,
            };
            if (range != null && range.ConstructorArguments.Count >= 2)
            {
                // Range bounds are either literals or names of members that hold them (dynamic ranges).
                node["range"] = new JsonArray(range.ConstructorArguments.Take(2).Select(a =>
                    a.Value is string s ? (JsonNode?)JsonValue.Create(s) : JsonValue.Create(Convert.ToDouble(a.Value))).ToArray());
            }
            var en = EnumInfo(p.PropertyType);
            if (en != null) node["enum"] = en;
            actions.Add(node);
        }
        else if (m is MethodInfo mi)
        {
            if (mi.IsSpecialName || !mi.IsPublic) continue;
            if (!Has(mi, "ButtonAttribute") && !Has(mi, "LabelAttribute")) continue;
            actions.Add(new JsonObject
            {
                ["member"] = mi.Name,
                ["kind"] = "button",
                ["detailModelType"] = mi.DeclaringType!.FullName,
                ["label"] = label ?? mi.Name,
            });
        }
    }
    // the detail model the server class derives from (may live in a sub-namespace, e.g. ...BlockDetails.Lcd)
    var clientModel = BaseChain(t).Skip(1).FirstOrDefault(b =>
        b.Namespace != null && (b.Namespace == DetailNs || b.Namespace.StartsWith(DetailNs + ".")) && !b.Name.EndsWith("Server"));
    detailModels.Add(new JsonObject
    {
        ["server"] = t.FullName,
        ["model"] = clientModel?.FullName,
        ["requires"] = required,
        ["actions"] = actions,
    });
}

// ---- block tool actions (used with block-kind targets, e.g. "all drills") ------------------
var toolActions = new JsonArray();
foreach (var asm in gameAssemblies)
foreach (var t in SafeTypes(asm))
{
    bool isTool = false;
    try { isTool = t.IsClass && !t.IsAbstract && BaseChain(t).Skip(1).Any(b => b.Name == "BlockToolActionBase"); } catch { }
    if (!isTool) continue;
    var fields = new JsonArray();
    foreach (var p in t.GetProperties(BindingFlags.Instance | BindingFlags.Public))
    {
        if (p.SetMethod?.IsPublic == true) fields.Add(new JsonObject { ["name"] = p.Name, ["type"] = QName(p.PropertyType), ["enum"] = EnumInfo(p.PropertyType) });
    }
    toolActions.Add(new JsonObject { ["type"] = QName(t), ["settable"] = fields });
}

var version = sim.GetName().Version?.ToString();
string? fileVersion = null;
try { fileVersion = System.Diagnostics.FileVersionInfo.GetVersionInfo(Path.Combine(gameDir, "Game2.Simulation.dll")).FileVersion; } catch { }

var root = new JsonObject
{
    ["generator"] = "tools/GameMetadataExtractor",
    ["assemblyVersion"] = version,
    ["fileVersion"] = fileVersion,
    ["detailModels"] = detailModels,
    ["toolActions"] = toolActions,
    ["components"] = components,
};
Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
File.WriteAllText(outPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
Console.WriteLine($"wrote {outPath}: {detailModels.Count} detail models, {toolActions.Count} tool actions, {components.Count} components (Game2.Simulation {version})");
return 0;
