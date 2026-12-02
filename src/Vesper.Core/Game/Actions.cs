using Vesper.Core.Json;

namespace Vesper.Core.Game;

// Toolbar actions available per block, from data/game_metadata.json (Python: game/actions.py).
//
// game_metadata.json is produced by tools/GameMetadataExtractor (reads the game assemblies, no execution) and mirrors
// the game's own rules (ToolbarActionInfo):
//
//   toggle - public bool property with a public setter and [SyncFromClients] -> DetailModelToggleToolbarAction
//   set    - any such property, with a fixed value                            -> DetailModelSetToolbarAction
//   button - public method with [Button] or [Label]                           -> DetailModelButtonToolbarAction
//
// A detail model applies to a block when every [Component] it requires is present on the block (matching the
// component class or one of its base classes / interfaces).

/// <summary>One toolbar action of a detail model (Python: <c>Action</c>; renamed so it does not clash with
/// System.Action).</summary>
public sealed class BlockAction(string kind, string member, string detailModel, string label, string? valueType = null,
    IReadOnlyList<(string Name, long Value)>? @enum = null, IReadOnlyList<object?>? range = null)
{
    public const string DetailNs = "Keen.Game2.Simulation.StreamedUI.Terminal.ControlPanel.BlockDetails.";

    /// <summary>"toggle" | "set" | "button".</summary>
    public string Kind { get; } = kind;
    /// <summary>Property or method name.</summary>
    public string Member { get; } = member;
    /// <summary>Full type name stored in the tile (DetailModelType).</summary>
    public string DetailModel { get; } = detailModel;
    /// <summary>Localization key or member name.</summary>
    public string Label { get; } = label;
    /// <summary>The value's type, for "set".</summary>
    public string? ValueType { get; } = valueType;
    /// <summary>(option name, value) of an enum value type, in the game's order.</summary>
    public IReadOnlyList<(string Name, long Value)>? Enum { get; } = @enum;
    /// <summary>[min, max] from the game's [Range]: numbers, or names of the game's constants.</summary>
    public IReadOnlyList<object?>? Range { get; } = range;

    public string ModelShort => ShortModel(DetailModel);

    /// <summary>Human/agent friendly identifier, e.g. <c>Powerable.Enabled</c> (unique per block).</summary>
    public string Key => $"{ModelShort}.{Member}";

    /// <summary>"...LightBlockDetailModel" -> "Light".</summary>
    public static string ShortModel(string? detailModel)
    {
        var s = detailModel ?? "";
        int dot = s.LastIndexOf('.');
        if (dot >= 0) s = s[(dot + 1)..];
        if (s.EndsWith("BlockDetailModel", StringComparison.Ordinal)) s = s[..^"BlockDetailModel".Length];
        if (s.EndsWith("DetailModel", StringComparison.Ordinal)) s = s[..^"DetailModel".Length];
        return s;
    }

    public override string ToString() => $"{Kind}:{Key}";
}

public sealed class DetailModel(string server, string? model, IReadOnlyList<string> requires, IReadOnlyList<BlockAction> actions)
{
    public string Server { get; } = server;
    public string? Model { get; } = model;
    public IReadOnlyList<string> Requires { get; } = requires;
    public IReadOnlyList<BlockAction> Actions { get; } = actions;
}

public sealed class GameMetadata
{
    private const string Resource = "Vesper.Core.game_metadata.json";

    public JsonDict Data { get; }
    public string? Version { get; }
    /// <summary>Component type -> its "bases" and "interfaces".</summary>
    public IReadOnlyDictionary<string, (IReadOnlyList<string> Bases, IReadOnlyList<string> Interfaces)> Components { get; }
    public IReadOnlyList<DetailModel> DetailModels { get; }
    public IReadOnlyList<object?> ToolActions { get; }

    private readonly Dictionary<string, IReadOnlyList<BlockAction>> _actionsFor = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<BlockAction>> _actionsForModel = new(StringComparer.Ordinal);

    public GameMetadata(JsonDict data)
    {
        Data = data;
        Version = data.GetValueOrDefault("assemblyVersion") as string;
        var comps = new Dictionary<string, (IReadOnlyList<string>, IReadOnlyList<string>)>(StringComparer.Ordinal);
        if (data.GetValueOrDefault("components") is JsonDict cd)
        {
            foreach (var (k, v) in cd)
            {
                var info = v as JsonDict;
                comps[k] = (Strings(info?.GetValueOrDefault("bases")), Strings(info?.GetValueOrDefault("interfaces")));
            }
        }
        Components = comps;
        var models = new List<DetailModel>();
        foreach (var mo in data.GetValueOrDefault("detailModels") as List<object?> ?? [])
        {
            var m = (JsonDict)mo!;
            var acts = new List<BlockAction>();
            foreach (var ao in (List<object?>)m["actions"]!)
            {
                var a = (JsonDict)ao!;
                var kind = (string)a["kind"]!;
                string[] kinds = kind == "toggle+set" ? ["toggle", "set"] : [kind];
                List<(string, long)>? @enum = null;
                if (Py.Truthy(a.GetValueOrDefault("enum")))
                    @enum = ((JsonDict)a["enum"]!).Select(kv => (kv.Key, (long)Py.AsLong(kv.Value)!)).ToList();
                IReadOnlyList<object?>? range = Py.Truthy(a.GetValueOrDefault("range")) ? ((List<object?>)a["range"]!).ToArray() : null;
                var member = (string)a["member"]!;
                var label = a.GetValueOrDefault("label") is string l && l.Length > 0 ? l : member;
                foreach (var k in kinds)
                    acts.Add(new BlockAction(k, member, (string)a["detailModelType"]!, label, a.GetValueOrDefault("valueType") as string, @enum, range));
            }
            models.Add(new DetailModel((string)m["server"]!, m.GetValueOrDefault("model") as string, Strings(m["requires"]), acts));
        }
        DetailModels = models;
        ToolActions = data.GetValueOrDefault("toolActions") as List<object?> ?? [];
    }

    private static IReadOnlyList<string> Strings(object? v) => v is List<object?> l ? l.Select(x => (string)x!).ToArray() : [];

    public bool Satisfies(IEnumerable<string> componentTypes, string requirement)
    {
        foreach (var t in componentTypes)
        {
            if (t == requirement) return true;
            if (Components.TryGetValue(t, out var info) && (info.Bases.Contains(requirement) || info.Interfaces.Contains(requirement)))
                return true;
        }
        return false;
    }

    public List<DetailModel> ModelsFor(IEnumerable<string> componentTypes)
    {
        var comps = componentTypes.ToList();
        return DetailModels.Where(m => m.Requires.Count > 0 && m.Requires.All(r => Satisfies(comps, r))).ToList();
    }

    public IReadOnlyList<BlockAction> ActionsForModel(string? detailModel)
    {
        var key = detailModel ?? "\0null";
        lock (_actionsForModel)
        {
            if (_actionsForModel.TryGetValue(key, out var hit)) return hit;
            var list = DetailModels.SelectMany(m => m.Actions).Where(a => a.DetailModel == detailModel).ToList();
            _actionsForModel[key] = list;
            return list;
        }
    }

    /// <summary>The actions of every detail model the components satisfy, one per (kind, model, member).</summary>
    public IReadOnlyList<BlockAction> ActionsFor(IEnumerable<string> componentTypes)
    {
        var comps = componentTypes.ToList();
        var key = string.Join('\n', comps);
        lock (_actionsFor)
        {
            if (_actionsFor.TryGetValue(key, out var hit)) return hit;
        }
        var seen = new HashSet<(string, string, string)>();
        var list = new List<BlockAction>();
        foreach (var m in ModelsFor(comps))
            foreach (var a in m.Actions)
                if (seen.Add((a.Kind, a.DetailModel, a.Member))) list.Add(a);
        lock (_actionsFor) _actionsFor[key] = list;
        return list;
    }

    private static readonly Lazy<GameMetadata> Shipped = new(() =>
    {
        using var s = typeof(GameMetadata).Assembly.GetManifestResourceStream(Resource)
            ?? throw new InvalidOperationException($"missing embedded resource {Resource}");
        using var r = new StreamReader(s, new System.Text.UTF8Encoding(false, true));
        return new GameMetadata((JsonDict)PyJson.Loads(r.ReadToEnd())!);
    });

    /// <summary>The metadata shipped with Vesper, or a file (Python: <c>load_metadata</c>).</summary>
    public static GameMetadata Load(string? path = null) =>
        path is null ? Shipped.Value : new GameMetadata((JsonDict)PyJson.Loads(PyPath.ReadText(path))!);

    /// <summary>Actions by <c>Member</c>, <c>Model.Member</c> or label (case-insensitive), optionally of one kind
    /// (Python: <c>match_action</c>).</summary>
    public static List<BlockAction> MatchAction(IEnumerable<BlockAction> actions, string spec, string? kind = null)
    {
        var s = Py.Lower(Py.Strip(spec));
        var outList = new List<BlockAction>();
        foreach (var a in actions)
        {
            if (!string.IsNullOrEmpty(kind) && a.Kind != kind) continue;
            if (s == Py.Lower(a.Member) || s == Py.Lower(a.Key) || s == Py.Lower(a.Label)
                || s == $"{Py.Lower(a.DetailModel)}.{Py.Lower(a.Member)}")
                outList.Add(a);
        }
        return outList;
    }
}
