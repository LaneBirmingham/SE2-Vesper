using System.Globalization;
using System.Text.RegularExpressions;
using Vesper.Core.Game;
using Vesper.Core.Json;
using Vesper.Core.Vrb;

namespace Vesper.Core.Model;

// Space Engineers 2 blueprint model: grids, blocks, block groups and controller toolbars (Python: blueprint.py).
//
// A blueprint folder (%APPDATA%/SpaceEngineers2/AppData/Blueprints/<name>/) contains:
//
//   grid.json.vrb    EntityBundle: Roots (number of root grids), Entities (entity ids referenced by name) and Builders
//                    (one EntityObjectBuilder per entity; roots inline, others back references)
//   snapshot.vrb     EOB snapshots (component layout per composite definition) - untouched by these edits
//   .container-info  JSON metadata (display name, block count, PCU)
//   icon.png, screenshots/
//
// Functional blocks are children of their grid's HierarchyComponentObjectBuilder. Groups live in the grid's
// CubeGridGroupsComponentObjectBuilder; toolbars in each controller block's BlockToolbarServerObjectBuilder. Blocks
// referenced by groups/toolbars must be registered in the bundle's entity table (Entities/Builders).

/// <summary>A user-facing problem with a blueprint, a world or an edit (Python: <c>BlueprintError</c>).</summary>
public class BlueprintException(string message) : Exception(message);

public static class Types
{
    public const string GridFile = "grid.json.vrb";
    private const string T = "Game2:Keen.Game2.Simulation.";
    public const string Tile = T + "GameSystems.Toolbars.Actions.ToolbarActionTile";
    public const string TargetBlock = T + "GameSystems.Toolbars.Targets.ToolbarActionBlock";
    public const string TargetGroup = T + "GameSystems.Toolbars.Targets.ToolbarActionGroup";
    public const string Toggle = T + "GameSystems.Toolbars.Actions.DetailModelToggleToolbarAction";
    public const string Button = T + "GameSystems.Toolbars.Actions.DetailModelButtonToolbarAction";
    public const string Set = T + "GameSystems.Toolbars.Actions.DetailModelSetToolbarAction";
    public const string GridGroup = T + "WorldObjects.CubeBlocks.GridGroup";
    public const string TargetKind = T + "GameSystems.Toolbars.Targets.ToolbarActionTargetKind";
    public const string ToolActionNs = T + "WorldObjects.CubeBlocks.Tools.";

    /// <summary>The tile action type of an action kind (Python: <c>TYPES[action.kind]</c>).</summary>
    public static string ForActionKind(string kind) => kind switch
    {
        "toggle" => Toggle,
        "button" => Button,
        "set" => Set,
        _ => throw new PyKeyError(kind),
    };

    /// <summary>Tool actions (ToolbarActionTargetKind targets): fire every block of a kind like a hand tool, e.g. all
    /// drills. Component class that makes a block usable with each tool action, in Python's order.</summary>
    public static readonly IReadOnlyList<(string Tool, string Component, string Action)> ToolActions =
    [
        ("Drill", "Game2:Keen.Game2.Simulation.WorldObjects.Tools.Voxels.DrillComponent", "DrillBlockToolAction"),
        ("Integrity", "Game2:Keen.Game2.Simulation.WorldObjects.Tools.IntegrityToolComponent", "IntegrityBlockToolAction"),
        ("Weapon", "Game2:Keen.Game2.Simulation.WorldObjects.Weapons.ProjectileWeaponComponent", "WeaponBlockToolAction"),
        ("Piston", "Game2:Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks.PistonComponent", "PistonBlockToolAction"),
        ("Hinge", "Game2:Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks.HingeComponent", "HingeBlockToolAction"),
    ];

    internal static string Short(string typeName) => typeName[(typeName.LastIndexOf('.') + 1)..];

    /// <summary>(short object builder name, object builder) of an entity's components (Python: <c>_components</c>).</summary>
    public static IEnumerable<(string Name, Obj Builder)> Components(TypeModel model, Obj builder)
    {
        if (builder.Get("ObjectBuilders") is not System.Collections.IEnumerable pairs) yield break;
        foreach (var p in pairs)
        {
            if (p is IDictionary<string, object?> pair && pair.Get("Value") is Obj v)
                yield return (Short(model.SchemaDisplay(v.Type)), v);
        }
    }

    /// <summary>Entity ids of every EntityBundle in the document, root and nested (Python: <c>_bundle_entity_ids</c>).</summary>
    public static IEnumerable<long> BundleEntityIds(object? root, IEnumerable<object?> extraChunks)
    {
        var stack = new Stack<object?>();
        stack.Push(root);
        foreach (var c in extraChunks) stack.Push(c);
        while (stack.Count > 0)
        {
            var o = stack.Pop();
            if (o is IDictionary<string, object?> d)
            {
                if (d.Get("Entities") is List<object?> ents && d.ContainsKey("Builders"))
                    foreach (var e in ents)
                        if (e is Name n && Py.AsLong(n.Value) is { } id) yield return id;
                foreach (var v in d.Values)
                    if (IsContainer(v)) stack.Push(v);
            }
            else if (o is Pairs pairs)
            {
                // Python holds these as (key, value) tuples and walks both
                foreach (var (k, v) in pairs)
                {
                    if (IsContainer(k)) stack.Push(k);
                    if (IsContainer(v)) stack.Push(v);
                }
            }
            else if (o is List<object?> list)
            {
                foreach (var v in list)
                    if (IsContainer(v)) stack.Push(v);
            }
        }

        static bool IsContainer(object? v) => v is IDictionary<string, object?> or List<object?> or Pairs;
    }
}

// ---------------------------------------------------------------------------------------------

public sealed class Block : IEquatable<Block>
{
    internal Block(Grid grid, Obj pair)
    {
        Grid = grid;
        Pair = pair;
    }

    public Grid Grid { get; }
    /// <summary>KeyedCollectionPair {Key, Value: EntityObjectBuilder}.</summary>
    public Obj Pair { get; }

    public bool Equals(Block? other) => other is not null && ReferenceEquals(other.Pair, Pair);
    public override bool Equals(object? obj) => Equals(obj as Block);
    public override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Pair);

    public Blueprint Bp => Grid.Bp;
    public Obj Builder => (Obj)Pair["Value"]!;

    public long LocalId
    {
        get
        {
            if (Pair.Get("Key") is not Guid g) throw new PyTypeError("block key is not a Guid");
            Span<byte> b = stackalloc byte[16];
            g.TryWriteBytes(b); // the layout of Python's uuid.bytes_le
            if (b[..8].IndexOfAnyExcept((byte)0) >= 0) return -1;
            return (long)BitConverter.ToUInt64(b[8..]);
        }
    }

    public string Ref
    {
        get
        {
            long id = LocalId;
            return id >= 0 ? $"{Grid.Label}:{id}" : Py.Str(Pair.Get("Key"));
        }
    }

    public string Composite => Builder.Get("Definition") is Name n ? Py.Str(n.Value) : Py.Str(Builder.Get("Definition"));

    public BlockType? Type => Bp.Catalog?.Block(Composite);

    public string TypeName
    {
        get
        {
            if (Bp.Catalog is { } c) return c.BlockName(Composite);
            return Builder.Get("DebugName") is { } dn && Py.Truthy(dn) ? Py.Str(dn) : Composite;
        }
    }

    public Obj? Component(string shortName)
    {
        foreach (var (name, ob) in Bp.ComponentsOf(Builder))
            if (name == shortName) return ob;
        return null;
    }

    public IReadOnlyList<string> ComponentNames => Bp.ComponentsOf(Builder).Select(c => c.Name).ToList();

    public IReadOnlyList<string> ComponentTypes
    {
        get
        {
            if (Type is { } t) return t.ComponentTypes;
            // without the catalog, infer component classes from object builder names (best effort)
            return Bp.ComponentsOf(Builder).Select(c => Bp.Model.SchemaDisplay(c.Builder.Type).Replace("ObjectBuilder", "Component")).ToList();
        }
    }

    private Obj? NameHolder()
    {
        foreach (var (_, ob) in Bp.ComponentsOf(Builder))
            if (ob.Get("DisplayName") is IDictionary<string, object?>) return ob;
        return null;
    }

    public string RawName => NameHolder() is { } h ? ((IDictionary<string, object?>)h["DisplayName"]!).Get("RawText") as string ?? "" : "";

    public string Name
    {
        get
        {
            var raw = RawName;
            if (raw.Length == 0) return TypeName;
            return Bp.Catalog is { } c ? c.Render(raw) : raw;
        }
    }

    public bool HasCustomName
    {
        get
        {
            var raw = RawName;
            return raw.Length > 0 && !raw.Contains("{Loc:");
        }
    }

    public void Rename(string newName)
    {
        var h = NameHolder() ?? throw new BlueprintException($"block {Ref} ({TypeName}) has no editable name");
        ((IDictionary<string, object?>)h["DisplayName"]!)["RawText"] = newName;
    }

    public ((double X, double Y, double Z) Position, (double X, double Y, double Z, double W) Orientation) Transform
    {
        get
        {
            var ct = Component("ChildTransformComponentObjectBuilder");
            if (ct is null || ct.Count == 0) return ((0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0));
            var t = Py.Item(Py.Item(ct, "TransformWithEulerHint"), "Transform");
            var p = Py.Item(t, "Position");
            var q = Py.Item(t, "Orientation");
            return ((D(p, "X"), D(p, "Y"), D(p, "Z")), (D(q, "X"), D(q, "Y"), D(q, "Z"), D(q, "W")));

            static double D(object? o, string k) => Py.AsDouble(Py.Item(o, k));
        }
    }

    public (double X, double Y, double Z) Position => Transform.Position;

    /// <summary>Grid-space Base6 direction of one of the block's local axes.</summary>
    public string Direction(string local = "Forward")
    {
        var v = Geometry.Vector(local);
        return Geometry.SnapDirection(Geometry.QuatRotate(Transform.Orientation, (v.X, v.Y, v.Z)));
    }

    /// <summary>Grid-space direction this thruster pushes the ship (null for non-thrusters).</summary>
    public string? ThrustDirection
    {
        get
        {
            var t = Type;
            var local = t is not null ? t.ThrustDirection : Component("ThrusterObjectBuilder") is not null ? "Forward" : null;
            return !string.IsNullOrEmpty(local) ? Direction(local) : null;
        }
    }

    public (int X, int Y, int Z) OccupiedCell
    {
        get
        {
            var (p, q) = Transform;
            return Geometry.FirstOccupiedCell(Type, p, q);
        }
    }

    public Toolbar? Toolbar => Component("BlockToolbarServerObjectBuilder") is { } ob ? new Toolbar(this, ob) : null;

    /// <summary>The PowerableBlock's Enabled value (null without one).</summary>
    public object? Enabled => Component("PowerableBlockObjectBuilder")?.Get("Enabled");

    public IReadOnlyList<BlockAction> Actions() => Bp.Metadata.ActionsFor(ComponentTypes);

    /// <summary>Tool action family (Drill, Integrity = grinder/welder, Weapon, Piston, Hinge) for kind tiles.</summary>
    public string? Tool
    {
        get
        {
            var comps = ComponentTypes;
            foreach (var (name, component, _) in Types.ToolActions)
                if (Bp.Metadata.Satisfies(comps, component)) return name;
            return null;
        }
    }

    /// <summary>Has a terminal/toolbar presence (armor and decoration blocks do not).</summary>
    public bool IsTerminal => Actions().Count > 0;

    /// <summary>Catalog folder of the block type, e.g. Thrusters, Lights, Batteries, Armors.</summary>
    public string Family
    {
        get
        {
            var t = Type;
            if (t is null) return "";
            var parts = t.Path.Split('/');
            return parts[0] == "Blocks" && parts.Length > 1 ? parts[1] : parts[0];
        }
    }

    public override string ToString() => $"<Block {Ref} {PyJson.ReprString(Name)}>";
}

/// <summary>A block group. Game rules (CubeGridGroupsComponent): a block is directly in at most one group of its grid,
/// groups nest at most two levels (root groups and their subgroups), empty groups are dropped when saved.</summary>
public sealed class Group : IEquatable<Group>
{
    internal Group(Grid grid, Obj ob, Group? parent = null)
    {
        Grid = grid;
        Ob = ob;
        Parent = parent;
    }

    public Grid Grid { get; }
    public Obj Ob { get; }
    public Group? Parent { get; }

    public bool Equals(Group? other) => other is not null && ReferenceEquals(other.Ob, Ob);
    public override bool Equals(object? obj) => Equals(obj as Group);
    public override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Ob);

    public string Name => Ob.Get("DisplayName") is { } n && Py.Truthy(n) ? Py.Str(n) : "";

    public IReadOnlyList<string> Path => [.. Parent?.Path ?? [], Name];

    public string PathStr => string.Join('/', Path);

    /// <summary><c>ob.get("ShowInTerminal", True)</c>.</summary>
    public object? ShowInTerminal => Ob.TryGetValue("ShowInTerminal", out var v) ? v : true;

    private List<object?> Refs()
    {
        if (Ob.Get("Blocks") is not List<object?> l)
        {
            l = [];
            Ob["Blocks"] = l;
        }
        return l;
    }

    private static List<object?> Items(object? v) => v as List<object?> ?? [];

    /// <summary>Blocks directly in this group.</summary>
    public IReadOnlyList<Block> Blocks
    {
        get
        {
            var result = new List<Block>();
            foreach (var r in Items(Ob.Get("Blocks")))
                if (Grid.Bp.BlockForEntity(r is Name n ? n.Value : r) is { } b) result.Add(b);
            return result;
        }
    }

    public IReadOnlyList<Group> Subgroups => Items(Ob.Get("SubGroups")).Select(g => new Group(Grid, (Obj)g!, this)).ToList();

    /// <summary>Blocks in this group and its subgroups (what a toolbar tile targeting the group acts on).</summary>
    public List<Block> AllBlocks()
    {
        var result = new List<Block>(Blocks);
        var seen = new HashSet<Block>(result);
        foreach (var g in Subgroups)
            foreach (var b in g.AllBlocks())
                if (seen.Add(b)) result.Add(b);
        return result;
    }

    public sealed record AddResult(List<Block> Added, List<Block> Moved, List<Block> Removed);

    /// <summary>Adds blocks, moving them out of any other group of the grid (a block lives in one group only).</summary>
    public AddResult Add(IEnumerable<Block> blocks)
    {
        var bp = Grid.Bp;
        var refs = Refs();
        List<Block> added = [], moved = [];
        foreach (var b in blocks)
        {
            if (b.Grid.RootIndex != Grid.RootIndex)
                throw new BlueprintException($"block {b.Ref} ({b.Name}) is on grid {PyJson.ReprString(b.Grid.Name)}, " +
                                             $"group {PyJson.ReprString(PathStr)} is on grid {PyJson.ReprString(Grid.Name)}");
            var current = Grid.GroupOf(b);
            if (Equals(current)) continue;
            if (current is not null)
            {
                current.Discard([b]);
                moved.Add(b);
            }
            refs.Add(new Name(bp.EntityId(b)!.Value));
            added.Add(b);
        }
        return new AddResult(added, moved, []);
    }

    /// <summary>Removes blocks directly in this group (subgroups untouched).</summary>
    public int Discard(IEnumerable<Block> blocks)
    {
        var ids = new HashSet<long>();
        foreach (var b in blocks)
            if (Grid.Bp.EntityId(b, create: false) is { } id) ids.Add(id);
        var refs = Refs();
        int before = refs.Count;
        refs.RemoveAll(r => r is Name n && Py.AsLong(n.Value) is { } v && ids.Contains(v));
        return before - refs.Count;
    }

    /// <summary>Removes blocks from this group and its subgroups.</summary>
    public int Remove(IEnumerable<Block> blocks)
    {
        var list = blocks.ToList();
        int n = Discard(list);
        foreach (var g in Subgroups) n += g.Remove(list);
        return n;
    }

    /// <summary>Makes the group's direct membership exactly <paramref name="blocks"/>.</summary>
    public AddResult SetBlocks(IEnumerable<Block> blocks)
    {
        var list = blocks.ToList();
        var keep = new HashSet<Block>(list);
        var dropped = Blocks.Where(b => !keep.Contains(b)).ToList();
        Discard(dropped);
        var res = Add(list);
        return res with { Removed = dropped };
    }

    public void Rename(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Contains('/'))
            throw new BlueprintException($"invalid group name {PyJson.ReprString(name)}");
        var siblings = Parent is not null ? Parent.Subgroups : Grid.Groups;
        if (siblings.Any(g => Py.Lower(g.Name) == Py.Lower(name) && !g.Equals(this)))
            throw new BlueprintException($"a group named {PyJson.ReprString(name)} already exists there");
        var old = Path;
        Ob["DisplayName"] = name;
        Grid.Bp.RetargetGroupTiles(Grid, old, Path);
    }

    public bool IsEmpty => !Py.Truthy(Ob.Get("Blocks")) && !Py.Truthy(Ob.Get("SubGroups"));

    public override string ToString() => $"<Group {PyJson.ReprString(PathStr)} {Items(Ob.Get("Blocks")).Count} blocks>";
}

public sealed class Grid
{
    internal Grid(Blueprint bp, int? index, Obj builder, int rootIndex = -1)
    {
        Bp = bp;
        Index = index;
        Builder = builder;
        RootIndex = rootIndex < 0 ? index ?? -1 : rootIndex;
    }

    public Blueprint Bp { get; }
    /// <summary>Position in the view: block refs ("0:12"), grid= selectors; null = outside the view.</summary>
    public int? Index { get; }
    public Obj Builder { get; }
    /// <summary>Position among the bundle's root builders.</summary>
    public int RootIndex { get; }

    public long Entity => (long)Py.AsLong(((Name)((List<object?>)Bp.Root["Entities"]!)[RootIndex]!).Value)!;

    /// <summary>Index used in block refs; grids outside the view (e.g. a docked station) show their name.</summary>
    public string Label => Index is { } i ? i.ToString(CultureInfo.InvariantCulture) : $"[{Name}]";

    public Obj? Component(string shortName)
    {
        foreach (var (name, ob) in Bp.ComponentsOf(Builder))
            if (name == shortName) return ob;
        return null;
    }

    public string RawName
    {
        get
        {
            var ob = Component("CubeGridObjectBuilder");
            var dn = ob?.Get("DisplayName");
            var raw = Py.Truthy(dn) ? Py.Get(dn, "RawText") : null;
            return Py.Truthy(raw) ? Py.Str(raw) : "";
        }
    }

    public string Name
    {
        get
        {
            var raw = RawName;
            if (Bp.Catalog is { } c && raw.Length > 0) return c.Render(raw);
            if (raw.Length > 0) return raw;
            return $"Grid {(Index is { } i ? i.ToString(CultureInfo.InvariantCulture) : "#" + RootIndex.ToString(CultureInfo.InvariantCulture))}";
        }
    }

    /// <summary>Grid 0 of the view: a blueprint's first builder (the game names it after the blueprint title when
    /// pasting) or a world ship's main grid.</summary>
    public bool IsRoot => Index == 0;

    public void Rename(string name)
    {
        var ob = Component("CubeGridObjectBuilder") ?? throw new BlueprintException("grid has no CubeGridObjectBuilder");
        Py.SetItem(Py.Item(ob, "DisplayName"), "RawText", name);
        if (IsRoot && Bp.TitleNamesRoot) Bp.Title = name; // Blueprint.cs: GridRoot DisplayName = Meta.BaseMetadata.Title on load
    }

    private List<Block>? _blocks;

    public IReadOnlyList<Block> Blocks
    {
        get
        {
            if (_blocks is null)
            {
                var h = Component("HierarchyComponentObjectBuilder");
                var children = h?.Get("Children") as List<object?> ?? [];
                _blocks = children.OfType<Obj>().Where(p => p.Get("Value") is Obj).Select(p => new Block(this, p)).ToList();
            }
            return _blocks;
        }
    }

    // -- groups --

    private Obj? GroupsOb => Component("CubeGridGroupsComponentObjectBuilder");

    public IReadOnlyList<Group> Groups => (GroupsOb?.Get("Groups") as List<object?> ?? []).Select(g => new Group(this, (Obj)g!)).ToList();

    public List<Group> AllGroups()
    {
        var result = new List<Group>();
        void Walk(IEnumerable<Group> gs)
        {
            foreach (var g in gs)
            {
                result.Add(g);
                Walk(g.Subgroups);
            }
        }
        Walk(Groups);
        return result;
    }

    /// <summary>A group by path ("Thrusters/Up", case-insensitive).</summary>
    public Group? FindGroup(string path) => FindGroup(path.Split('/'));

    public Group? FindGroup(IEnumerable<string> parts)
    {
        IReadOnlyList<Group> cur = Groups;
        Group? found = null;
        foreach (var p in parts)
        {
            found = cur.FirstOrDefault(g => Py.Lower(g.Name) == Py.Lower(p));
            if (found is null) return null;
            cur = found.Subgroups;
        }
        return found;
    }

    /// <summary>The group directly containing <paramref name="block"/> (null if ungrouped).</summary>
    public Group? GroupOf(Block block)
    {
        if (Bp.EntityId(block, create: false) is not { } eid) return null;
        foreach (var g in AllGroups())
            if ((g.Ob.Get("Blocks") as List<object?> ?? []).Any(r => r is Name n && Py.AsLong(n.Value) == eid)) return g;
        return null;
    }

    /// <summary>Finds a group by path (<c>Thrusters/Up</c>), creating missing levels.</summary>
    public Group EnsureGroup(string path) => EnsureGroup(path.Split('/'));

    public Group EnsureGroup(IEnumerable<string> path)
    {
        var parts = path.Where(p => p.Length > 0).ToList();
        if (parts.Count is < 1 or > 2)
            throw new BlueprintException($"group path {PyJson.ReprString(string.Join('/', parts))}: groups nest at most two levels (Group/Subgroup)");
        Group? parent = null;
        for (int i = 0; i < parts.Count; i++)
            parent = FindGroup(parts.Take(i + 1)) ?? CreateGroup(parts[i], parent);
        return parent!;
    }

    public Group CreateGroup(string name, Group? parent = null)
    {
        var ob = GroupsOb ?? throw new BlueprintException($"grid {PyJson.ReprString(Name)} has no groups component");
        if (string.IsNullOrEmpty(name) || name.Contains('/'))
            throw new BlueprintException($"invalid group name {PyJson.ReprString(name)}");
        if (parent?.Parent is not null) throw new BlueprintException("grid subgroups cannot have subgroups (max two levels)");
        var siblings = parent is not null ? parent.Subgroups : Groups;
        if (siblings.Any(g => Py.Lower(g.Name) == Py.Lower(name)))
            throw new BlueprintException($"group {PyJson.ReprString(name)} already exists");
        int schemaIdx = Bp.EnsureType(Types.GridGroup);
        var gs = (CompositeSchema)Bp.Model.Schema(schemaIdx);
        var g = new Obj(schemaIdx);
        foreach (var m in gs.Members)
        {
            g[m.Name] = m.Name switch
            {
                "Blocks" => new List<object?>(),
                "SubGroups" => new List<object?>(),
                "DisplayName" => name,
                "ShowInTerminal" => true,
                "Depth" => 1, // runtime-only; the game recomputes it from the nesting and always saves 1
                _ => throw new BlueprintException($"unexpected GridGroup member {m.Name}"),
            };
        }
        if (parent is not null)
        {
            if (parent.Ob.Get("SubGroups") is not List<object?> subs)
            {
                subs = [];
                parent.Ob["SubGroups"] = subs;
            }
            subs.Add(g);
        }
        else
        {
            if (ob.Get("Groups") is not List<object?> groups)
            {
                groups = [];
                ob["Groups"] = groups;
            }
            groups.Add(g);
        }
        return new Group(this, g, parent);
    }

    /// <summary>Deletes a group (and its subgroups); its blocks become ungrouped.</summary>
    public void DeleteGroup(Group group)
    {
        var holder = group.Parent is not null
            ? (List<object?>)Py.Item(group.Parent.Ob, "SubGroups")!
            : (List<object?>)Py.Item(GroupsOb, "Groups")!;
        holder.RemoveAll(g => ReferenceEquals(g, group.Ob));
    }

    /// <summary>Drops groups without blocks or subgroups (the game does not keep them).</summary>
    public List<string> PruneEmptyGroups()
    {
        var dropped = new List<string>();
        var all = AllGroups();
        for (int i = all.Count - 1; i >= 0; i--)
        {
            var g = all[i];
            if (g.IsEmpty)
            {
                dropped.Add(g.PathStr);
                DeleteGroup(g);
            }
        }
        return dropped;
    }

    public override string ToString() => $"<Grid {Label} {PyJson.ReprString(Name)}>";
}

// ---------------------------------------------------------------------------------------------
// toolbars
// ---------------------------------------------------------------------------------------------

public sealed class TileView(int page, int slot, string targetKind, string target, string actionKind, string action,
    string? detailModel, object? value = null, object? valid = null, string label = "")
{
    /// <summary>1-based.</summary>
    public int Page { get; } = page;
    /// <summary>1-based.</summary>
    public int Slot { get; } = slot;
    /// <summary>"block" | "group" | "kind" | "other" | "empty".</summary>
    public string TargetKind { get; } = targetKind;
    public string Target { get; } = target;
    public string ActionKind { get; } = actionKind;
    public string Action { get; } = action;
    public string? DetailModel { get; } = detailModel;
    public object? Value { get; } = value;
    /// <summary>The tile's Valid flag (null when it has none).</summary>
    public object? Valid { get; } = valid;
    /// <summary>In-game action label, e.g. "Enabled", "Mode", "Connect".</summary>
    public string Label { get; } = label;

    /// <summary>The fields in Python's order (<c>v.__dict__</c>).</summary>
    public JsonDict ToDict() => new()
    {
        ["page"] = (long)Page,
        ["slot"] = (long)Slot,
        ["target_kind"] = TargetKind,
        ["target"] = Target,
        ["action_kind"] = ActionKind,
        ["action"] = Action,
        ["detail_model"] = DetailModel,
        ["value"] = Value,
        ["valid"] = Valid,
        ["label"] = Label,
    };

    public string Describe()
    {
        if (TargetKind == "empty") return "(empty)";
        var v = ActionKind == "set" ? $" = {Py.Repr(Value)}" : "";
        return $"{ActionKind} {Action}{v} -> {TargetKind} {Target}";
    }

    /// <summary>Roughly the tooltip the game shows, e.g. "Lights: Toggle Enabled", "Power: Set Mode to Fill".</summary>
    public string InGame()
    {
        if (TargetKind == "empty") return "";
        var name = TargetKind == "block" && Target.Contains(' ') ? Target[(Target.IndexOf(' ') + 1)..] : Target;
        if (TargetKind == "group") name = name[(name.LastIndexOf('/') + 1)..];
        var verb = ActionKind switch { "toggle" => "Toggle", "set" => "Set", "button" => "", "tool" => "Use", _ => "" };
        var what = Label.Length > 0 ? Label : Action[(Action.LastIndexOf('.') + 1)..];
        if (ActionKind == "set")
        {
            var val = Py.Str(Value);
            if (val.Contains('(')) val = val[(val.IndexOf('(') + 1)..].TrimEnd(')');
            return $"{name}: Set {what} to {val}";
        }
        return ActionKind != "tool" ? $"{name}: {Py.Strip(verb + " " + what)}" : $"{name}: use as tool";
    }

    public override string ToString() => Describe();
}

public sealed class Toolbar(Block block, Obj ob)
{
    public Block Block { get; } = block;
    public Obj Ob { get; } = ob;

    public Blueprint Bp => Block.Bp;

    public IReadOnlyList<List<object?>> Pages =>
        (Ob.Get("Tiles") as List<object?> ?? []).Select(p => p as List<object?> ?? []).ToList();

    public (int Pages, int Slots) Shape
    {
        get
        {
            var p = Pages;
            return (p.Count, p.Count == 0 ? 0 : p.Max(x => x.Count));
        }
    }

    private void Check(long page, long slot)
    {
        var (pages, slots) = Shape;
        if (!(1 <= page && page <= pages && 1 <= slot && slot <= Pages[(int)page - 1].Count))
            throw new BlueprintException($"{Block.Name}: page/slot {page}/{slot} out of range ({pages} pages x {slots} slots)");
    }

    /// <summary>The tile object at a page/slot with Python's indexing (negative counts from the end, IndexError).</summary>
    public object? TileAt(long page, long slot) => Py.Index(Py.Index(Pages, page - 1), slot - 1);

    public List<TileView> View()
    {
        var result = new List<TileView>();
        var pages = Pages;
        for (int pi = 0; pi < pages.Count; pi++)
            for (int si = 0; si < pages[pi].Count; si++)
                result.Add(ViewTile(pi + 1, si + 1, pages[pi][si]));
        return result;
    }

    public TileView ViewTile(int pi, int si, object? tile)
    {
        var m = Bp.Model;
        if (tile is not Obj t) return new TileView(pi, si, "empty", "", "", "", null);
        var ttype = Types.Short(m.SchemaDisplay(t.Type));
        var reference = t.Get("Reference");
        var act = t.Get("Action");
        string tk = "other", tdesc = ttype;
        object? valid = null;
        if (reference is Obj r)
        {
            var rt = Types.Short(m.SchemaDisplay(r.Type));
            valid = r.Get("Valid");
            if (rt == "ToolbarActionBlock")
            {
                var b = r.Get("Block") is Name bn ? Bp.BlockForEntity(bn.Value) : null;
                if (b is null)
                {
                    var cell = r.Get("OccupiedCell") is { } c && Py.Truthy(c) ? c : new JsonDict();
                    var comp = r.Get("Composite") is Name cn ? Py.Str(cn.Value) : "";
                    b = Bp.BlockAtCell((Py.Get(cell, "X"), Py.Get(cell, "Y"), Py.Get(cell, "Z")), comp);
                }
                var labelRaw = r.Get("Label") is { } lb && Py.Truthy(lb) ? Py.Get(lb, "RawText") as string : null;
                var label = Bp.Render(labelRaw);
                (tk, tdesc) = ("block", b is not null ? $"{b.Ref} {b.Name}" : $"(missing) {label}");
            }
            else if (rt == "ToolbarActionGroup")
            {
                (tk, tdesc) = ("group", string.Join('/', (r.Get("GroupName") as List<object?> ?? []).Select(Py.Str)));
            }
            else if (rt == "ToolbarActionTargetKind")
            {
                var k = r.Get("Kind");
                (tk, tdesc) = ("kind", Bp.Catalog is { } cat && k is Name kn ? cat.KindName(Py.Str(kn.Value)) : Py.Str(k));
            }
            else
            {
                tdesc = rt;
            }
        }
        string ak = "other", aname = "", label2 = "";
        string? dm = null;
        object? value = null;
        if (act is Obj a)
        {
            var at = Types.Short(m.SchemaDisplay(a.Type));
            dm = a.Get("DetailModelType") as string;
            var shortName = BlockAction.ShortModel(dm);
            if (at == "DetailModelToggleToolbarAction")
            {
                (ak, aname) = ("toggle", $"{shortName}.{Py.Str(a.Get("PropertyName"))}");
            }
            else if (at == "DetailModelButtonToolbarAction")
            {
                (ak, aname) = ("button", $"{shortName}.{Py.Str(a.Get("MethodName"))}");
            }
            else if (at == "DetailModelSetToolbarAction")
            {
                (ak, aname) = ("set", $"{shortName}.{Py.Str(a.Get("PropertyName"))}");
                var v = a.Get("Value");
                value = v is Boxed bx ? bx.Value : v;
                var prop = a.Get("PropertyName");
                var meta = Bp.Metadata.ActionsForModel(dm).FirstOrDefault(x => Equals(x.Member, prop) && x.Kind == "set");
                if (meta is { Enum: not null })
                {
                    foreach (var (k, n, l) in Bp.EnumOptions(meta))
                    {
                        if (Py.Eq(n, value))
                        {
                            value = l == k ? k : $"{k} ({l})";
                            break;
                        }
                    }
                }
            }
            else if (at.EndsWith("BlockToolAction", StringComparison.Ordinal))
            {
                (ak, aname) = ("tool", at[..^"BlockToolAction".Length]);
            }
            else
            {
                (ak, aname) = ("other", at);
            }
            var member = Py.Truthy(a.Get("PropertyName")) ? a.Get("PropertyName") : a.Get("MethodName");
            var metaAny = Bp.Metadata.ActionsForModel(dm).FirstOrDefault(x => Equals(x.Member, member));
            if (metaAny is not null) label2 = Bp.Catalog is { } cat ? cat.Text(metaAny.Label) : metaAny.Label;
        }
        return new TileView(pi, si, tk, tdesc, ak, aname, dm, value, valid, label2);
    }

    public void Clear(long page, long slot)
    {
        Check(page, slot);
        Pages[(int)page - 1][(int)slot - 1] = null;
    }

    public TileView Set(int page, int slot, Block target, BlockAction action, object? value = null) => SetTile(page, slot, target, action, value);

    public TileView Set(int page, int slot, Group target, BlockAction action, object? value = null) => SetTile(page, slot, target, action, value);

    /// <summary>A tile acting on a <see cref="Block"/> or a <see cref="Group"/>.</summary>
    public TileView Set(int page, int slot, object target, BlockAction action, object? value = null) =>
        target is Block _ or Group _ ? SetTile(page, slot, target, action, value)
            : throw new ArgumentException("a toolbar tile targets a Block or a Group", nameof(target));

    private TileView SetTile(int page, int slot, object target, BlockAction action, object? value)
    {
        Check(page, slot);
        var bp = Bp;
        var tile = new Obj(bp.EnsureType(Types.Tile));
        var ts = (CompositeSchema)bp.Model.Schema(tile.Type);
        var reference = Target(target);
        foreach (var m in ts.Members)
        {
            switch (m.Name)
            {
                case "Icon":
                    // what ToolbarActionTile.GetReferenceIcon returns (the client recomputes it, the game stores it)
                    tile["Icon"] = reference.ContainsKey("GroupIcon") ? reference["GroupIcon"]
                        : target is Block b && b.Type is { } bt ? bt.Icon : null;
                    break;
                case "Overlays":
                    tile["Overlays"] = new List<object?>();
                    break;
                case "Reference":
                    tile["Reference"] = reference;
                    break;
                case "Action":
                    tile["Action"] = MakeAction(action, value);
                    break;
                default:
                    throw new BlueprintException($"unexpected ToolbarActionTile member {m.Name} (game version change?)");
            }
        }
        Pages[page - 1][slot - 1] = tile;
        return ViewTile(page, slot, tile);
    }

    /// <summary>Kind tile: fire all blocks of <paramref name="block"/>'s kind like a hand tool (drills, grinders,
    /// welders, weapons).</summary>
    public TileView SetTool(int page, int slot, Block block)
    {
        Check(page, slot);
        var bp = Bp;
        var tool = block.Tool ?? throw new BlueprintException(
            $"{block.Name} has no tool action (supported: drills, grinders, welders, weapons, pistons, hinges)");
        var kind = block.Type?.Kind;
        if (string.IsNullOrEmpty(kind)) throw new BlueprintException($"block kind of {block.Name} unknown (catalog missing?)");
        var tile = new Obj(bp.EnsureType(Types.Tile));
        var r = new Obj(bp.EnsureType(Types.TargetKind));
        var fields = new Dictionary<string, object?> { ["Kind"] = new Name(PyUuid.Parse(kind)), ["Valid"] = true };
        foreach (var m in ((CompositeSchema)bp.Model.Schema(r.Type)).Members)
        {
            if (!fields.TryGetValue(m.Name, out var v)) throw new BlueprintException($"unexpected member {m.Name} on ToolbarActionTargetKind");
            r[m.Name] = v;
        }
        var actionName = Types.ToolActions.First(t => t.Tool == tool).Action;
        var act = new Obj(bp.EnsureType(Types.ToolActionNs + actionName));
        if (((CompositeSchema)bp.Model.Schema(act.Type)).Members.Count > 0)
            throw new BlueprintException($"{actionName} has members; this game version is not supported for tool tiles");
        var tileFields = new Dictionary<string, object?>
        {
            ["Icon"] = block.Type!.Icon, ["Overlays"] = new List<object?>(), ["Reference"] = r, ["Action"] = act,
        };
        foreach (var m in ((CompositeSchema)bp.Model.Schema(tile.Type)).Members)
        {
            if (!tileFields.TryGetValue(m.Name, out var v)) throw new BlueprintException($"unexpected ToolbarActionTile member {m.Name}");
            tile[m.Name] = v;
        }
        Pages[page - 1][slot - 1] = tile;
        return ViewTile(page, slot, tile);
    }

    /// <summary>(page, slot, tile) of every non-empty tile.</summary>
    public IEnumerable<(int Page, int Slot, Obj Tile)> Tiles()
    {
        var pages = Pages;
        for (int pi = 0; pi < pages.Count; pi++)
            for (int si = 0; si < pages[pi].Count; si++)
                if (pages[pi][si] is Obj t) yield return (pi + 1, si + 1, t);
    }

    private static Dictionary<string, object?> Struct(params (string Key, object? Value)[] members)
    {
        // a plain dict where the game has a struct, as Python writes it (the encoder takes any dictionary)
        var d = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (k, v) in members) d[k] = v;
        return d;
    }

    private Obj Target(object target)
    {
        var bp = Bp;
        Obj o;
        Dictionary<string, object?> fields;
        if (target is Block b)
        {
            o = new Obj(bp.EnsureType(Types.TargetBlock));
            var cell = b.OccupiedCell;
            fields = new Dictionary<string, object?>
            {
                ["Block"] = new Name(bp.EntityId(b)!.Value),
                ["Grid"] = new Name(b.Grid.Entity),
                ["OccupiedCell"] = Struct(("X", cell.X), ("Y", cell.Y), ("Z", cell.Z)),
                ["Valid"] = true,
                ["Label"] = Struct(("RawText", b.RawName.Length > 0 ? b.RawName : b.TypeName)),
                ["GridName"] = Struct(("RawText", b.Grid.RawName)),
                ["Composite"] = new Name(PyUuid.Parse(b.Composite)),
            };
        }
        else
        {
            var g = (Group)target;
            o = new Obj(bp.EnsureType(Types.TargetGroup));
            var first = g.AllBlocks().Take(1).ToList();
            string? icon = null;
            if (first.Count > 0 && first[0].Type is { Icon: { Length: > 0 } fi }) icon = fi;
            if (icon is null)
                throw new BlueprintException($"cannot pick an icon for group {PyJson.ReprString(g.Name)}: it has no blocks with a known type");
            fields = new Dictionary<string, object?>
            {
                ["GroupName"] = g.Path.Select(x => (object?)x).ToList(),
                ["Grid"] = new Name(g.Grid.Entity),
                ["Label"] = Struct(("RawText", g.Name)),
                ["Valid"] = true,
                ["GridName"] = Struct(("RawText", g.Grid.RawName)),
                ["GroupIcon"] = icon,
            };
        }
        foreach (var m in ((CompositeSchema)bp.Model.Schema(o.Type)).Members)
        {
            if (!fields.TryGetValue(m.Name, out var v))
                throw new BlueprintException($"unexpected member {m.Name} on {bp.Model.SchemaDisplay(o.Type)}");
            o[m.Name] = v;
        }
        return o;
    }

    private Obj MakeAction(BlockAction action, object? value)
    {
        var bp = Bp;
        var o = new Obj(bp.EnsureType(Types.ForActionKind(action.Kind)));
        var fields = new Dictionary<string, object?> { ["DetailModelType"] = action.DetailModel };
        if (action.Kind == "button") fields["MethodName"] = action.Member;
        else fields["PropertyName"] = action.Member;
        if (action.Kind == "set") fields["Value"] = bp.BoxValue(action, value);
        foreach (var m in ((CompositeSchema)bp.Model.Schema(o.Type)).Members)
        {
            if (!fields.TryGetValue(m.Name, out var v))
                throw new BlueprintException($"unexpected member {m.Name} on {bp.Model.SchemaDisplay(o.Type)}");
            o[m.Name] = v;
        }
        return o;
    }
}

// ---------------------------------------------------------------------------------------------

/// <summary>
/// An entity bundle seen as one ship: a blueprint, or (<see cref="WorldShip"/>) a ship inside a world save.
/// <c>scope</c> limits the view to some root builders (the grids of one ship in a world). Selection, groups and
/// toolbars work on the view; entity lookups (tile targets, group members) search the whole bundle.
/// </summary>
public class Blueprint
{
    /// <summary>"blueprint" or "ship" (Python: <c>KIND</c>).</summary>
    public virtual string Kind => "blueprint";
    /// <summary>Renaming grid 0 renames the blueprint (the game names the pasted ship after the title).</summary>
    public virtual bool TitleNamesRoot => true;

    public string Folder { get; }
    public Document Doc { get; }
    public JsonDict? Info { get; }
    public Catalog? Catalog { get; }
    public GameMetadata Metadata { get; }
    /// <summary>New blueprint title (also the pasted ship's name), written by <see cref="Save"/>.</summary>
    public string? Title { get; set; }

    private SchemaLibrary? _library;
    private readonly List<int>? _scope;
    private Dictionary<long, int>? _entityIndex;
    private List<Block>? _blocks;
    private List<Block>? _allBlocks;
    private Dictionary<int, Block>? _byOid;
    private List<Grid>? _grids;
    private List<Grid>? _allGrids;
    private long? _nextEntity;
    private Dictionary<object, int>? _builderIndex;
    private readonly Dictionary<Obj, List<(string, Obj)>> _components = new(ReferenceEqualityComparer.Instance);

    public Blueprint(string folder, Document doc, JsonDict? info, Catalog? catalog, GameMetadata? metadata = null,
        SchemaLibrary? library = null, IReadOnlyList<int>? scope = null)
    {
        Folder = PyPath.Norm(folder);
        Doc = doc;
        Info = info;
        Catalog = catalog;
        Metadata = metadata ?? GameMetadata.Load();
        _library = library;
        _scope = scope?.ToList();
    }

    /// <summary>The components of an entity builder (cached: edits never add or remove components).</summary>
    internal List<(string Name, Obj Builder)> ComponentsOf(Obj builder)
    {
        if (!_components.TryGetValue(builder, out var list))
        {
            list = Types.Components(Model, builder).ToList();
            _components[builder] = list;
        }
        return list;
    }

    // -- loading / saving --

    public static string ResolveFolder(string reference)
    {
        var p = reference;
        if (File.Exists(p) && PyPath.Name(p) == Types.GridFile) return PyPath.Parent(p);
        if (Directory.Exists(p) && Exists(Path.Combine(p, Types.GridFile))) return PyPath.Norm(p);
        var cand = PyPath.Join(Paths.BlueprintsDir(), reference);
        if (Exists(Path.Combine(cand, Types.GridFile))) return cand;
        var names = ListBlueprints();
        var low = Py.Lower(reference);
        var hits = names.Where(b => Py.Lower((string)b["name"]!) == low).ToList();
        if (hits.Count == 0) hits = names.Where(b => Py.Lower((string)b["name"]!).Contains(low)).ToList();
        if (hits.Count == 1) return PyPath.Norm((string)hits[0]["path"]!);
        if (hits.Count > 1)
            throw new BlueprintException($"blueprint {PyJson.ReprString(reference)} is ambiguous: {Py.Repr(hits.Select(h => h["name"]).ToList())}");
        throw new BlueprintException($"blueprint {PyJson.ReprString(reference)} not found in {PyPath.Norm(Paths.BlueprintsDir())}");
    }

    public static Blueprint Open(string reference, Catalog? catalog = null)
    {
        var folder = ResolveFolder(reference);
        var gridFile = PyPath.Join(folder, Types.GridFile);
        var plain = PyPath.Join(folder, "grid.json");
        if (File.Exists(plain) || Directory.Exists(plain))
            throw new BlueprintException($"{plain} exists: the game loads it instead of {Types.GridFile}; remove it first");
        var doc = Document.Load(gridFile);
        if (!doc.RootTypeName.EndsWith("EntityBundle", StringComparison.Ordinal))
            throw new BlueprintException($"{gridFile} is not an entity bundle ({doc.RootTypeName})");
        JsonDict? info = null;
        var ci = PyPath.Join(folder, ".container-info");
        if (File.Exists(ci)) info = PyJson.Loads(PyPath.ReadText(ci, sig: true)) as JsonDict;
        return new Blueprint(folder, doc, info, catalog);
    }

    public TypeModel Model => Doc.Model;
    public Obj Root => Doc.RootObj;

    public SchemaLibrary Library => _library ??= SchemaLibrary.Default([PyPath.Norm(Paths.SavesDir()), PyPath.Norm(Paths.BlueprintsDir())]);

    public virtual string Name
    {
        get
        {
            try
            {
                var raw = Py.Item(Py.Item(Py.Item(Py.Item(Py.Item(Info, "$Value"), "Meta"), "UserInfo"), "DisplayName"), "RawText");
                return raw as string ?? Py.Str(raw);
            }
            catch (Exception e) when (e is PyKeyError or PyTypeError)
            {
                return PyPath.Name(Folder);
            }
        }
    }

    public string? GameVersion => Doc.GameVersion;

    public string Render(string? raw) => Catalog is not null && !string.IsNullOrEmpty(raw) ? Catalog.Render(raw) : raw ?? "";

    /// <summary>Copies the blueprint folder to VesperBackups/&lt;folder&gt;-&lt;stamp&gt; (keeps the newest 20).</summary>
    public virtual string Backup()
    {
        var destRoot = PyPath.Join(Paths.DataDir(), "VesperBackups");
        var name = PyPath.Name(Folder);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var dest = PyPath.Join(destRoot, $"{name}-{stamp}");
        int n = 1;
        while (Directory.Exists(dest) || File.Exists(dest))
        {
            n++;
            dest = PyPath.Join(destRoot, $"{name}-{stamp}-{n}");
        }
        Directory.CreateDirectory(destRoot);
        PyPath.CopyTree(Folder, dest);
        const int keep = 20; // per blueprint, newest first
        foreach (var d in BackupFolders(destRoot, name, null).Skip(keep)) PyPath.RmTree(d);
        return dest;
    }

    /// <summary>Backup folders named <c>&lt;name&gt;-yyyymmdd-hhmmss[-n]</c> in <paramref name="root"/>, newest first.</summary>
    public static List<string> BackupFolders(string root, string name, string? requiredFile)
    {
        if (!Directory.Exists(root)) return [];
        var pat = new Regex("^" + Regex.Escape(name) + @"-\d{8}-\d{6}(-\d+)?\z");
        var list = Directory.EnumerateDirectories(root)
            .Select(d => PyPath.Join(root, Path.GetFileName(d)))
            .Where(d => pat.IsMatch(PyPath.Name(d)) && (requiredFile is null || File.Exists(Path.Combine(d, requiredFile))))
            .ToList();
        list.Sort((a, b) => string.CompareOrdinal(PyPath.Name(b), PyPath.Name(a)));
        return list;
    }

    /// <summary>Writes the blueprint: <paramref name="out"/> = new folder (a copy), or null to overwrite in place (with
    /// a backup). Returns pruned_empty_groups, backup and path, as the Python dict.</summary>
    public virtual JsonDict Save(string? @out = null, bool backup = true, string? newName = null)
    {
        var result = new JsonDict();
        var pruned = Grids.SelectMany(g => g.PruneEmptyGroups()).ToList();
        if (pruned.Count > 0) result["pruned_empty_groups"] = pruned.Cast<object?>().ToList();
        RefreshTiles();
        var data = Doc.Encode();
        Document.Decode(data); // never write something we cannot read back
        string target;
        if (@out is null)
        {
            target = Folder;
            if (backup) result["backup"] = Backup();
        }
        else
        {
            target = PyPath.Norm(@out);
            if (!Path.IsPathRooted(target) && PartsCount(target) == 1) target = PyPath.Join(Paths.BlueprintsDir(), target);
            if (Directory.Exists(target) || File.Exists(target)) throw new BlueprintException($"{target} already exists");
            PyPath.CopyTree(Folder, target);
        }
        var tmp = Path.Combine(target, Types.GridFile + ".tmp");
        File.WriteAllBytes(tmp, data);
        File.Move(tmp, Path.Combine(target, Types.GridFile), overwrite: true);
        if (Info is not null)
        {
            var info = (JsonDict)PyJson.Loads(PyJson.Dumps(Info))!;
            try
            {
                var meta = Py.Item(Py.Item(info, "$Value"), "Meta");
                var display = !string.IsNullOrEmpty(newName) ? newName : !string.IsNullOrEmpty(Title) ? Title
                    : @out is not null ? PyPath.Name(target) : null;
                if (!string.IsNullOrEmpty(display))
                {
                    Py.SetItem(Py.Item(Py.Item(meta, "UserInfo"), "DisplayName"), "RawText", display);
                    Py.SetItem(Py.Item(meta, "BaseMetadata"), "Title", display);
                    if (@out is not null)
                    {
                        // a copy is a new local blueprint, not the workshop item
                        Py.SetItem(Py.Item(meta, "BaseMetadata"), "Id", null);
                        Py.SetItem(Py.Item(meta, "BaseMetadata"), "WorkshopURL", null);
                        Py.SetItem(Py.Item(meta, "BaseMetadata"), "IsSubscribed", false);
                    }
                }
                var now = Py.IsoNow();
                Py.SetItem(meta, "LastEdited", now);
                Py.SetItem(Py.Item(meta, "BaseMetadata"), "UpdatedAt", now);
            }
            catch (Exception e) when (e is PyKeyError or PyTypeError)
            {
            }
            PyPath.WriteText(Path.Combine(target, ".container-info"), PyJson.Dumps(info, indent: 2, ensureAscii: false));
        }
        result["path"] = target;
        return result;
    }

    private static int PartsCount(string p) => p.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries).Length;

    /// <summary><c>Path.exists()</c>: a file or a folder.</summary>
    internal static bool Exists(string p) => File.Exists(p) || Directory.Exists(p);

    // -- structure --

    /// <summary>Grids of the view: every root grid of a blueprint, one ship's grids in a world (main grid first).</summary>
    public IReadOnlyList<Grid> Grids
    {
        get
        {
            if (_grids is null) AllGrids();
            return _grids!;
        }
    }

    /// <summary>Every root grid of the bundle in builder order (grids outside the view have a null index).</summary>
    public IReadOnlyList<Grid> AllGrids()
    {
        if (_allGrids is null)
        {
            Dictionary<int, int>? pos = null;
            if (_scope is not null)
            {
                pos = [];
                for (int n = 0; n < _scope.Count; n++) pos[_scope[n]] = n;
            }
            var grids = new List<Grid>();
            long roots = Py.Int(Root["Roots"]);
            var builders = (List<object?>)Root["Builders"]!;
            for (int i = 0; i < roots; i++)
            {
                if (builders[i] is Obj b && ComponentsOf(b).Any(c => c.Name == "CubeGridObjectBuilder"))
                {
                    int? index = pos is null ? i : pos.TryGetValue(i, out var at) ? at : null;
                    grids.Add(new Grid(this, index, b, i));
                }
            }
            _allGrids = grids;
            _grids = grids.Where(g => g.Index is not null).OrderBy(g => g.Index).ToList();
        }
        return _allGrids;
    }

    public Grid? GridByEntity(object? entity)
    {
        var e = Py.AsLong(entity);
        return e is null ? null : AllGrids().FirstOrDefault(g => g.Entity == e);
    }

    public IReadOnlyList<Block> Blocks() => _blocks ??= Grids.SelectMany(g => g.Blocks).ToList();

    /// <summary>Blocks of every grid in the bundle; the view's blocks are the same objects <see cref="Blocks"/> returns.</summary>
    public IReadOnlyList<Block> AllBlocks()
    {
        if (_allBlocks is null)
        {
            if (_scope is null)
            {
                _allBlocks = Blocks().ToList();
            }
            else
            {
                var mine = new Dictionary<int, List<Block>>();
                foreach (var b in Blocks())
                {
                    if (!mine.TryGetValue(b.Grid.RootIndex, out var l)) mine[b.Grid.RootIndex] = l = [];
                    l.Add(b);
                }
                _allBlocks = AllGrids().SelectMany(g => mine.TryGetValue(g.RootIndex, out var l) ? (IEnumerable<Block>)l : g.Blocks).ToList();
            }
        }
        return _allBlocks;
    }

    /// <summary>A block by reference "&lt;grid&gt;:&lt;id&gt;" (Python: <c>bp.block(ref)</c>).</summary>
    public Block GetBlock(string reference)
    {
        var r = Py.Strip(reference).TrimStart('#');
        int colon = r.LastIndexOf(':');
        string gi = colon >= 0 ? r[..colon] : "", bi = colon >= 0 ? r[(colon + 1)..] : r;
        var grids = Grids;
        foreach (var b in Blocks())
            if (b.Ref == r || (gi.Length == 0 && b.LocalId.ToString(CultureInfo.InvariantCulture) == bi && grids.Count == 1))
                return b;
        throw new BlueprintException($"no block {PyJson.ReprString(r)} (use '<grid>:<id>', see `vesper blocks`)");
    }

    /// <summary>A grid by index or name; with none, the only grid or the one with the most blocks (Python:
    /// <c>bp.grid(ref)</c>). <paramref name="reference"/> may be a string or a JSON number.</summary>
    public Grid GetGrid(object? reference = null)
    {
        var grids = Grids;
        if (reference is null)
        {
            if (grids.Count == 1) return grids[0];
            if (grids.Count == 0) throw new PyValueError("max() iterable argument is empty");
            var best = grids[0];
            foreach (var g in grids)
                if (g.Blocks.Count > best.Blocks.Count) best = g;
            return best;
        }
        var s = Py.Str(reference);
        foreach (var g in grids)
            if (Py.Str(g.Index) == s || Py.Lower(g.Name) == Py.Lower(s)) return g;
        throw new BlueprintException($"no grid {Py.Repr(reference)}; grids: {Py.Repr(grids.Select(g => (object?)(g.Index, g.Name)).ToList())}");
    }

    public List<Block> Controllers() => Blocks().Where(b => b.Component("BlockToolbarServerObjectBuilder") is not null).ToList();

    public Block? MainController()
    {
        var ctrls = Controllers();
        return ctrls.FirstOrDefault(b => b.Component("CockpitObjectBuilder") is not null) ?? ctrls.FirstOrDefault();
    }

    /// <summary>Translates a grid-space direction into the pilot's frame of a cockpit (Forward/Up/... as seen when seated).</summary>
    public string ShipDirection(string gridDirection, Block? reference = null)
    {
        var r = reference ?? MainController();
        if (r is null) return gridDirection;
        var (x, y, z, w) = r.Transform.Orientation;
        var v = Geometry.Vector(gridDirection);
        // inverse rotate by the cockpit orientation
        return Geometry.SnapDirection(Geometry.QuatRotate((-x, -y, -z, w), (v.X, v.Y, v.Z)));
    }

    // -- entity table --

    private List<object?> Entities => (List<object?>)Root["Entities"]!;
    private List<object?> Builders => (List<object?>)Root["Builders"]!;

    private Dictionary<long, int> EntityIndex()
    {
        if (_entityIndex is null)
        {
            _entityIndex = [];
            var ents = Entities;
            for (int i = 0; i < ents.Count; i++)
                if (ents[i] is Name n && Py.AsLong(n.Value) is { } id) _entityIndex[id] = i;
        }
        return _entityIndex;
    }

    public Block? BlockForEntity(object? entityId)
    {
        if (Py.AsLong(entityId) is not { } id || !EntityIndex().TryGetValue(id, out int i)) return null;
        var b = Builders[i];
        long? oid = b is Name n ? Py.AsLong(n.Value) : (b as Obj)?.ObjectId;
        if (_byOid is null)
        {
            _byOid = [];
            foreach (var blk in AllBlocks())
                if (blk.Builder.ObjectId is { } o) _byOid[o] = blk;
        }
        return oid is { } v && v >= int.MinValue && v <= int.MaxValue && _byOid.TryGetValue((int)v, out var hit) ? hit : null;
    }

    /// <summary>The block whose first occupied cell is <paramref name="cell"/> (and of that composite, when given).</summary>
    public Block? BlockAtCell((object? X, object? Y, object? Z) cell, string? composite = null)
    {
        long? x = Py.AsLong(cell.X), y = Py.AsLong(cell.Y), z = Py.AsLong(cell.Z);
        if (x is null || y is null || z is null) return null;
        foreach (var b in Blocks())
        {
            var c = b.OccupiedCell;
            if (c.X == x && c.Y == y && c.Z == z && (string.IsNullOrEmpty(composite) || b.Composite == composite)) return b;
        }
        return null;
    }

    private Dictionary<object, int> BuilderIndex()
    {
        // first index of each builder object and of each back reference's object id (what the scan in Python finds)
        if (_builderIndex is null)
        {
            _builderIndex = new Dictionary<object, int>(new BuilderKeyComparer());
            var builders = Builders;
            for (int i = 0; i < builders.Count; i++) IndexBuilder(builders[i], i);
        }
        return _builderIndex;
    }

    private void IndexBuilder(object? b, int i)
    {
        if (b is Obj o) _builderIndex!.TryAdd(o, i);
        else if (b is Name n && Py.AsLong(n.Value) is { } v) _builderIndex!.TryAdd(v, i);
    }

    private sealed class BuilderKeyComparer : IEqualityComparer<object>
    {
        public new bool Equals(object? a, object? b) =>
            a is Obj || b is Obj ? ReferenceEquals(a, b) : a is long x && b is long y && x == y;

        public int GetHashCode(object o) => o is Obj ? System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o) : o.GetHashCode();
    }

    /// <summary>Entity id of a block, registering it in the bundle's entity table when needed.</summary>
    public long? EntityId(Block block, bool create = true)
    {
        var oid = block.Builder.ObjectId;
        var index = BuilderIndex();
        int? at = null;
        if (index.TryGetValue(block.Builder, out var i1)) at = i1;
        if (oid is { } o && index.TryGetValue((long)o, out var i2) && (at is null || i2 < at)) at = i2;
        if (at is { } a) return Py.AsLong(((Name)Entities[a]!).Value);
        if (!create) return null;
        if (oid is null) throw new BlueprintException($"block {block.Ref} has no shared object id; cannot reference it");
        long id = AllocateEntityId();
        Entities.Add(new Name(id));
        Builders.Add(new Name(oid.Value));
        IndexBuilder(Builders[^1], Builders.Count - 1);
        _entityIndex = null;
        return id;
    }

    /// <summary>
    /// A new entity id above every id the file uses.
    ///
    /// Entity ids are shared by every entity bundle in the file (nested ones too: encounters, projections) and, in
    /// world saves, by sessioncomponents.vrb. The game numbers them from 0 on each save
    /// (EntityProxySerializationContext) and writes sessioncomponents first, so its ids sit below the ones
    /// savegame.vrb adds: the maximum over this file's bundles bounds them all.
    /// </summary>
    private long AllocateEntityId()
    {
        _nextEntity ??= Types.BundleEntityIds(Doc.Root, Doc.ExtraChunks.Values).DefaultIfEmpty(-1).Max() + 1;
        return _nextEntity++.Value;
    }

    // -- toolbar maintenance --

    public List<Toolbar> Toolbars() => Controllers().Select(c => c.Toolbar!).ToList();

    /// <summary>Toolbars of every grid in the file, not only the view (a station's button panel may use a ship's group).</summary>
    public List<Toolbar> AllToolbars()
    {
        if (_scope is null) return Toolbars();
        return AllBlocks().Where(b => b.Component("BlockToolbarServerObjectBuilder") is not null).Select(b => b.Toolbar!).ToList();
    }

    private Obj? TileRef(Obj tile, string shortName) =>
        tile.Get("Reference") is Obj r && Types.Short(Model.SchemaDisplay(r.Type)) == shortName ? r : null;

    /// <summary>After a group rename, points tiles at the new name (the game resolves groups by name path).</summary>
    public int RetargetGroupTiles(Grid grid, IReadOnlyList<string> oldPath, IReadOnlyList<string> newPath)
    {
        int n = 0;
        var low = oldPath.Select(Py.Lower).ToList();
        foreach (var tb in AllToolbars())
        {
            foreach (var (_, _, tile) in tb.Tiles())
            {
                var r = TileRef(tile, "ToolbarActionGroup");
                if (r is null || r.Get("Grid") is not Name gn || Py.AsLong(gn.Value) != grid.Entity) continue;
                var name = (r.Get("GroupName") as List<object?> ?? []).ToList();
                if (name.Take(low.Count).Select(x => Py.Lower(Py.Str(x))).SequenceEqual(low))
                {
                    r["GroupName"] = newPath.Select(x => (object?)x).Concat(name.Skip(low.Count)).ToList();
                    if (name.Count == low.Count)
                        r["Label"] = new Dictionary<string, object?>(StringComparer.Ordinal) { ["RawText"] = newPath[^1] };
                    n++;
                }
            }
        }
        return n;
    }

    /// <summary>Syncs labels and names stored in tiles with the current block, group and grid names.</summary>
    public void RefreshTiles()
    {
        foreach (var tb in Toolbars())
        {
            foreach (var (_, _, tile) in tb.Tiles())
            {
                var r = TileRef(tile, "ToolbarActionBlock");
                if (r is not null && r.Get("Block") is Name bn)
                {
                    var b = BlockForEntity(bn.Value);
                    if (b is not null)
                    {
                        r["Label"] = new Dictionary<string, object?>(StringComparer.Ordinal) { ["RawText"] = b.RawName.Length > 0 ? b.RawName : b.TypeName };
                        r["GridName"] = new Dictionary<string, object?>(StringComparer.Ordinal) { ["RawText"] = b.Grid.RawName };
                    }
                    continue;
                }
                r = TileRef(tile, "ToolbarActionGroup");
                if (r is not null && r.Get("Grid") is Name gn && GridByEntity(gn.Value) is { } grid)
                    r["GridName"] = new Dictionary<string, object?>(StringComparer.Ordinal) { ["RawText"] = grid.RawName };
            }
        }
    }

    /// <summary>Problems the game would silently fix or drop when loading this blueprint.</summary>
    public List<string> Validate()
    {
        var issues = new List<string>();
        var entityIds = Entities.Select(e => ((Name)e!).Value).ToList();
        if (entityIds.Distinct(new ValueComparer()).Count() != entityIds.Count) issues.Add("duplicate entity ids in the entity table");
        if (Entities.Count != Builders.Count) issues.Add("entity table and builder table lengths differ");
        foreach (var grid in Grids)
        {
            var seen = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var g in grid.AllGroups())
            {
                if (g.Path.Count > 2) issues.Add($"group {PyJson.ReprString(g.PathStr)} is nested deeper than two levels");
                if (g.IsEmpty) issues.Add($"group {PyJson.ReprString(g.PathStr)} is empty (the game drops it)");
                foreach (var r in g.Ob.Get("Blocks") as List<object?> ?? [])
                {
                    var eid = r is Name n ? n.Value : null;
                    var b = eid is not null ? BlockForEntity(eid) : null;
                    if (b is null) issues.Add($"group {PyJson.ReprString(g.PathStr)} references an unknown block entity {Py.Str(eid)}");
                    else if (b.Grid.RootIndex != grid.RootIndex) issues.Add($"group {PyJson.ReprString(g.PathStr)} contains {b.Ref} from another grid");
                    var key = Py.Repr(eid);
                    if (seen.TryGetValue(key, out var first))
                        issues.Add($"block {(b is not null ? b.Ref : Py.Str(eid))} is in both {PyJson.ReprString(first)} and " +
                                   $"{PyJson.ReprString(g.PathStr)} (the game keeps only the first)");
                    seen.TryAdd(key, g.PathStr);
                }
            }
        }
        foreach (var tb in Toolbars())
        {
            foreach (var v in tb.View())
            {
                if (v.TargetKind == "block" && v.Target.StartsWith("(missing)", StringComparison.Ordinal))
                    issues.Add($"{tb.Block.Ref} toolbar {v.Page}.{v.Slot}: target block not found");
                if (v.TargetKind == "group")
                {
                    var r = TileRef((Obj)tb.Pages[v.Page - 1][v.Slot - 1]!, "ToolbarActionGroup")!;
                    var grid = r.Get("Grid") is Name gn ? GridByEntity(gn.Value) : null;
                    if (grid is null || grid.FindGroup((r.Get("GroupName") as List<object?> ?? []).Select(Py.Str)) is null)
                        issues.Add($"{tb.Block.Ref} toolbar {v.Page}.{v.Slot}: group {PyJson.ReprString(v.Target)} not found");
                }
            }
        }
        return issues;
    }

    private sealed class ValueComparer : IEqualityComparer<object?>
    {
        public new bool Equals(object? a, object? b) => Py.Eq(a, b);
        public int GetHashCode(object? o) => o is null ? 0 : PyKeyComparer.Instance.GetHashCode(o);
    }

    // -- types and values --

    /// <summary>Schema index of a type in this file, imported from the schema library when the file lacks it.</summary>
    public int EnsureType(string displayName) => Model.FindSchema(displayName) ?? Library.Ensure(Model, displayName);

    /// <summary>The tile value of a "set" action from what the user gave (a JSON value or text).</summary>
    public Boxed BoxValue(BlockAction action, object? value)
    {
        var vt = action.ValueType ?? "";
        if (vt == "System.Boolean") return new Boxed(Predefined.Bool, ParseBool(value));
        if (vt is "System.Single" or "System.Double" or "System.Int32")
        {
            double num = ParseNumber(value, action);
            if (vt == "System.Int32")
            {
                if (double.IsInfinity(num)) throw new OverflowException("cannot convert float infinity to integer");
                if (double.IsNaN(num)) throw new PyValueError("cannot convert float NaN to integer");
                if (num != Math.Truncate(num)) throw new BlueprintException($"{action.Key} takes a whole number, got {Py.Repr(value)}");
                return new Boxed(Predefined.Int32, (long)num);
            }
            return new Boxed(vt == "System.Single" ? Predefined.Single : Predefined.Double, num);
        }
        if (vt == "System.String") return new Boxed(Predefined.String, Py.Str(value));
        if (action.Enum is not null && action.Enum.Count > 0)
        {
            long? num = null;
            var options = EnumOptions(action);
            var s = Py.Lower(Py.Strip(Py.Str(value)));
            foreach (var (name, n, label) in options)
            {
                if (s == Py.Lower(name) || s == Py.Lower(label))
                {
                    num = n;
                    break;
                }
            }
            if (num is null)
            {
                try
                {
                    num = Py.Int(value);
                }
                catch (PyValueError)
                {
                    throw new BlueprintException($"{action.Key}: {Py.Repr(value)} is not one of " +
                        Py.Repr(options.Select(o => (object?)(o.Label != o.Name ? $"{o.Name} ({o.Label})" : o.Name)).ToList()));
                }
                if (!options.Any(o => o.Value == num)) throw new BlueprintException($"{action.Key}: {num} is not a valid option");
            }
            return new Boxed(EnsureType(vt), num.Value);
        }
        throw new BlueprintException($"setting values of type {vt} from the toolbar is not supported yet");
    }

    /// <summary>(code name, value, in-game label) per option; labels follow the game's <c>&lt;Enum&gt;_&lt;Name&gt;</c> text keys.</summary>
    public List<(string Name, long Value, string Label)> EnumOptions(BlockAction action)
    {
        var vt = action.ValueType ?? "";
        var enumType = vt[(vt.LastIndexOf('.') + 1)..];
        var result = new List<(string, long, string)>();
        foreach (var (name, n) in action.Enum ?? [])
        {
            string? label = null;
            if (Catalog is not null && Catalog.Texts.TryGetValue($"{enumType}_{name}", out var l)) label = l;
            result.Add((name, n, string.IsNullOrEmpty(label) ? name : label));
        }
        return result;
    }

    public List<Block> FindBlocks(string? query = null, Grid? grid = null) => Selectors.SelectBlocks(this, query, grid);

    /// <summary>Number within the action's [Range]; "50%" maps onto the range (0..1 -> 0.5).</summary>
    private static double ParseNumber(object? v, BlockAction action)
    {
        double? lo = null, hi = null;
        if (action.Range is { Count: >= 2 } range)
        {
            try
            {
                double a = Py.Float(range[0]), b = Py.Float(range[1]);
                (lo, hi) = (a, b);
            }
            catch (Exception e) when (e is PyValueError or PyTypeError)
            {
                // symbolic bounds (e.g. SurfaceIndexMax)
            }
        }
        var s = Py.Strip(Py.Str(v));
        double num;
        try
        {
            if (s.EndsWith('%'))
            {
                double pct = Py.ParseFloat(s[..^1]) / 100;
                num = lo is { } l && hi is { } h ? l + (h - l) * pct : pct;
            }
            else
            {
                num = Py.ParseFloat(s);
            }
        }
        catch (PyValueError)
        {
            throw new BlueprintException($"{action.Key} takes a number, got {Py.Repr(v)}");
        }
        if (lo is { } lo2 && hi is { } hi2 && !(lo2 <= num && num <= hi2))
        {
            var hint = hi2 == 1 && 1 < num && num <= 100 ? $" (did you mean {Py.FormatG(num / 100)}, i.e. \"{s}%\"?)" : "";
            throw new BlueprintException($"{action.Key} must be within {Py.FormatG(lo2)}..{Py.FormatG(hi2)}, got {Py.FormatG(num)}{hint}");
        }
        return num;
    }

    private static bool ParseBool(object? v)
    {
        if (v is bool b) return b;
        var s = Py.Lower(Py.Strip(Py.Str(v)));
        if (s is "1" or "true" or "on" or "yes" or "enable" or "enabled") return true;
        if (s is "0" or "false" or "off" or "no" or "disable" or "disabled") return false;
        throw new BlueprintException($"not a boolean: {Py.Repr(v)}");
    }

    /// <summary>Every group of the view's grids (Python: <c>bp_all_groups</c>).</summary>
    public static List<Group> AllGroupsOf(Blueprint bp) => bp.Grids.SelectMany(g => g.AllGroups()).ToList();

    /// <summary>Local blueprints: name, path, modified, and blocks/pcu/game_build from .container-info (Python:
    /// <c>list_blueprints</c>).</summary>
    public static List<JsonDict> ListBlueprints(string? folder = null)
    {
        var root = PyPath.Norm(folder ?? Paths.BlueprintsDir());
        var result = new List<JsonDict>();
        if (!Directory.Exists(root) && !File.Exists(root)) return result;
        foreach (var d in PyPath.SortedEntries(root))
        {
            var grid = Path.Combine(d, Types.GridFile);
            if (!File.Exists(grid) && !Directory.Exists(grid)) continue;
            var entry = new JsonDict
            {
                ["name"] = PyPath.Name(d),
                ["path"] = d,
                ["modified"] = File.GetLastWriteTime(grid).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
            };
            try
            {
                var info = PyJson.Loads(PyPath.ReadText(Path.Combine(d, ".container-info"), sig: true));
                var meta = Py.Item(Py.Item(info, "$Value"), "Meta");
                var raw = Py.Item(Py.Item(Py.Item(meta, "UserInfo"), "DisplayName"), "RawText");
                entry["name"] = Py.Truthy(raw) ? raw : PyPath.Name(d);
                entry["blocks"] = Py.Get(meta, "BlockCount");
                entry["pcu"] = Py.Get(meta, "PCU");
                entry["game_build"] = Py.Get(meta, "GameBuildNumber");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or PyValueError or FormatException
                                          or PyKeyError or PyTypeError)
            {
            }
            result.Add(entry);
        }
        return result;
    }
}

// ---------------------------------------------------------------------------------------------
// block selection
// ---------------------------------------------------------------------------------------------

public static class Selectors
{
    /// <summary>The selector help text (Python: <c>SELECTOR_HELP</c>; "\n" line ends whatever the checkout has).</summary>
    public static readonly string Help = """
        Block selectors. Space separated terms are ANDed, commas inside a term mean OR, a leading ! negates a term.
        Quote values with spaces: type="hydrogen tank".
          0:12 / 0:12,0:13  blocks by reference (grid:id), as shown by `vesper blocks`
          name=Thruster*    display name (glob; plain text = substring), case-insensitive
          type=thruster     block type name, catalog path or kind (substring, case-insensitive)
          family=Lights     catalog family folder: Thrusters, Lights, Batteries, Tanks, Connectors, LandingGear, ...
          thrust=up         thrusters by the direction they push the ship, relative to the main cockpit
                            (forward, backward, left, right, up, down)
          facing=forward    blocks whose front faces this way, relative to the main cockpit
          group=Lights      blocks in a group or its subgroups (path with '/')
          has=Magnetic      blocks supporting a toolbar action or detail model (has=Powerable.Enabled, has=Door)
          grid=1            blocks on this grid (index or name)
          tool              blocks usable as a tool tile (drills, grinders, welders, weapons, pistons, hinges)
          terminal          blocks with toolbar actions (not armor/decoration)
          grouped / ungrouped
          all               every block

        """.ReplaceLineEndings("\n");

    public static readonly string[] Keys = ["name", "type", "family", "thrust", "facing", "group", "has", "grid", "ref", "id"];
    public static readonly string[] Flags = ["all", "tool", "terminal", "grouped", "ungrouped"];
    private static readonly Regex RefRe = new(@"^#?\d+(:\d+)?\z");

    private static HashSet<Block> GroupedBlocks(Blueprint bp)
    {
        var result = new HashSet<Block>();
        foreach (var grid in bp.Grids)
            foreach (var g in grid.Groups)
                result.UnionWith(g.AllBlocks());
        return result;
    }

    /// <summary>Blocks matching a selector (see <see cref="Help"/>), in blueprint order (Python: <c>select_blocks</c>).</summary>
    public static List<Block> SelectBlocks(Blueprint bp, string? query, Grid? grid = null)
    {
        var blocks = (grid is not null ? grid.Blocks : bp.Blocks()).ToList();
        if (query is null || Py.Strip(query).Length == 0) return blocks;
        List<string> terms;
        try
        {
            terms = Py.ShlexSplit(query);
        }
        catch (PyValueError e)
        {
            throw new BlueprintException($"bad selector {PyJson.ReprString(query)}: {e.Message}");
        }
        foreach (var t in terms)
        {
            var term = t;
            bool negate = term.StartsWith('!') && term.Length > 1;
            if (negate) term = term[1..];
            var tl = Py.Lower(term);
            HashSet<Block> keep;
            if (Flags.Contains(tl))
            {
                if (tl == "all") keep = [.. blocks];
                else if (tl == "tool") keep = [.. blocks.Where(b => b.Tool is not null)];
                else if (tl == "terminal") keep = [.. blocks.Where(b => b.IsTerminal)];
                else
                {
                    var grouped = GroupedBlocks(bp);
                    keep = [.. blocks.Where(b => grouped.Contains(b) == (tl == "grouped"))];
                }
            }
            else if (!term.Contains('=') && term.Split(',').Where(x => x.Length > 0).All(x => RefRe.IsMatch(x)))
            {
                keep = [.. term.Split(',').Where(x => x.Length > 0).Select(bp.GetBlock)];
            }
            else
            {
                string key, val;
                int eq = term.IndexOf('=');
                if (eq >= 0) (key, val) = (term[..eq], term[(eq + 1)..]);
                else (key, val) = ("type", term);
                key = Py.Lower(key);
                if (!Keys.Contains(key)) throw new BlueprintException($"unknown selector {PyJson.ReprString(key)}\n{Help}");
                var opts = val.Split(',').Select(Py.Strip).Where(x => x.Length > 0).ToList();
                keep = MatchKey(bp, blocks, key, opts);
            }
            blocks = blocks.Where(b => keep.Contains(b) != negate).ToList();
        }
        return blocks;
    }

    private static HashSet<Block> MatchKey(Blueprint bp, List<Block> blocks, string key, List<string> opts)
    {
        var keep = new HashSet<Block>();
        var low = opts.Select(Py.Lower).ToList();
        if (key == "group")
        {
            foreach (var o in opts)
            {
                foreach (var grid in bp.Grids)
                {
                    var g = grid.FindGroup(o);
                    if (g is null && !o.Contains('/')) g = grid.AllGroups().FirstOrDefault(x => Py.Lower(x.Name) == Py.Lower(o));
                    if (g is not null) keep.UnionWith(g.AllBlocks());
                }
            }
            return keep;
        }
        foreach (var b in blocks)
        {
            bool hit;
            switch (key)
            {
                case "name":
                    hit = opts.Any(o => Py.Fnmatch(b.Name, o.IndexOfAny(['*', '?', '[']) >= 0 ? o : $"*{o}*"));
                    break;
                case "type":
                {
                    var t = b.Type;
                    var hay = new List<string> { Py.Lower(b.TypeName), b.Composite };
                    if (t is not null) hay.AddRange([Py.Lower(t.Path), Py.Lower(bp.Catalog is { } c ? c.KindName(t.Kind) : "")]);
                    hit = low.Any(o => hay.Any(h => h.Contains(o, StringComparison.Ordinal)));
                    break;
                }
                case "family":
                    hit = low.Contains(Py.Lower(b.Family));
                    break;
                case "thrust":
                {
                    var td = b.ThrustDirection;
                    hit = !string.IsNullOrEmpty(td) && low.Contains(Py.Lower(bp.ShipDirection(td)));
                    break;
                }
                case "facing":
                    hit = low.Contains(Py.Lower(bp.ShipDirection(b.Direction("Forward"))));
                    break;
                case "has":
                    hit = b.Actions().Any(a => low.Any(o => o == Py.Lower(a.Key) || o == Py.Lower(a.ModelShort) || o == Py.Lower(a.Member)));
                    break;
                case "grid":
                    hit = opts.Contains(Py.Str(b.Grid.Index)) || low.Contains(Py.Lower(b.Grid.Name));
                    break;
                default: // ref / id
                    hit = opts.Contains(b.Ref);
                    break;
            }
            if (hit) keep.Add(b);
        }
        return keep;
    }
}
