using System.Collections;
using Vesper.Core.Game;
using Vesper.Core.Json;
using Vesper.Core.Vrb;

namespace Vesper.Core.Model;

/// <summary>What an applied spec did (Python: <c>spec.Report</c>).</summary>
public sealed class SpecReport
{
    public List<string> Changes { get; } = [];
    public List<string> Warnings { get; } = [];

    public JsonDict ToDict() => new()
    {
        ["changes"] = Changes.Cast<object?>().ToList(),
        ["warnings"] = Warnings.Cast<object?>().ToList(),
    };
}

/// <summary>
/// Declarative blueprint edits ("setup specs") and an automatic setup suggester (Python: spec.py). Every CLI edit
/// command builds a spec and calls <see cref="ApplySpec"/>. Specs are JSON as <see cref="PyJson.Loads"/> gives it; see
/// <see cref="Help"/> for the format.
/// </summary>
public static class Spec
{
    /// <summary>The spec format, as <c>vesper spec-help</c> prints it (Python: the module docstring).</summary>
    public static readonly string Help = """
        Declarative blueprint edits ("setup specs") and an automatic setup suggester.

        A spec is JSON. Every key is optional; steps run in this order: grid renames, block renames, groups, toolbars.

            {
              "grid": "0",                                   default grid for groups (index or name; default: main grid)
              "rename_blueprint": "Bullfrog Mk2",            blueprint title = name of the pasted ship (grid 0)
              "rename_grids": {"1": "Drill Arm"},            subgrid names (grid 0 follows the blueprint title)
              "renames":  [{"select": "type=battery", "name": "Battery {n}"}],
              "groups": [
                {"path": "Thrusters/Up", "select": "thrust=up"},           mode "set" (default) | "add" | "remove"
                {"path": "Lights", "select": "type=light", "mode": "add"},
                {"path": "Old Stuff", "delete": true},
                {"path": "Lamps", "rename": "Lights"}
              ],
              "toolbars": [
                {"controller": "main",                                      "main" | block ref | selector (all matches)
                 "clear": [1],                                              true = all pages, or a list of pages
                 "slots": [
                   {"slot": "1.1", "tool": "type=drill"},                   kind tile: fire all drills like a hand tool
                   {"slot": "1.2", "group": "Lights", "action": "Powerable.Enabled"},
                   {"slot": "1.3", "block": "0:42", "action": "Connector.Connect"},
                   {"slot": "1.4", "group": "Batteries", "action": "ResourceContainer.Mode", "value": "Charge"},
                   {"slot": "1.5", "clear": true}
                 ]}
              ]
            }

        ``action`` matches ``Model.Member``, the member alone, or the label; ``kind`` ("toggle" | "set" | "button") resolves
        ambiguity (a bool property is a toggle without ``value`` and a set with one). Rename placeholders: ``{n}`` (numbered
        from 1 within each resulting name, so "Thruster {thrust} {n}" gives Up 1, Up 2, Down 1...), ``{name}`` (current
        name), ``{type}``, ``{thrust}`` (direction the thruster pushes the ship), ``{nozzle}`` (direction its exhaust points,
        the opposite), ``{facing}`` (where the block's front points); directions are relative to the main cockpit.

        Group ``mode``: "set" (default) makes membership exactly the selection, "add" keeps existing members. A block belongs
        to one group, so adding it elsewhere moves it (reported as a warning). ``suggest`` emits "add" + ``ungrouped``
        selectors so it never takes blocks out of groups the player made.

        """.ReplaceLineEndings("\n");

    // ---------------------------------------------------------------------------------------------
    // resolution helpers
    // ---------------------------------------------------------------------------------------------

    private static bool IsDefaultRef(object? r) => r is null || (r is string s && (s.Length == 0 || s == "main"));

    /// <summary>A selector from a JSON value: falsy means every block (as in Python), anything else must be text.</summary>
    private static string? Query(object? v) => Py.Truthy(v) ? Py.AsStr(v) : null;

    public static Grid DefaultGrid(Blueprint bp) => bp.MainController() is { } mc ? mc.Grid : bp.GetGrid();

    public static Grid ResolveGrid(Blueprint bp, object? reference) => IsDefaultRef(reference) ? DefaultGrid(bp) : bp.GetGrid(reference);

    /// <summary>"1.3" / "1:3" / {"page": 1, "slot": 3} -> (1, 3). Slot 10 is the hotbar's 0 key.</summary>
    public static (long Page, long Slot) ParseSlot(object? slot, object? page = null)
    {
        if (page is not null) return (Py.Int(page), Py.Int(slot));
        var s = Py.Strip(Py.Str(slot));
        foreach (var sep in ".:/")
        {
            int i = s.IndexOf(sep);
            if (i >= 0) return (Py.ParseInt(s[..i]), Py.ParseInt(s[(i + 1)..]));
        }
        return (1, Py.ParseInt(s));
    }

    public static List<Block> ResolveControllers(Blueprint bp, object? reference)
    {
        if (IsDefaultRef(reference))
        {
            var mc = bp.MainController() ?? throw new BlueprintException("blueprint has no cockpit or other block with a toolbar");
            return [mc];
        }
        var ctrls = new HashSet<Block>(bp.Controllers());
        var sel = Selectors.SelectBlocks(bp, Py.Str(reference)).Where(ctrls.Contains).ToList();
        if (sel.Count == 0)
            throw new BlueprintException($"no controller (cockpit, seat, button panel...) matches {Py.Repr(reference)}; " +
                                         $"controllers: {Py.Repr(bp.Controllers().Select(c => $"{c.Ref} {c.Name}").ToList())}");
        return sel;
    }

    public static Block ResolveOneBlock(Blueprint bp, string selector)
    {
        var sel = Selectors.SelectBlocks(bp, selector);
        if (sel.Count != 1)
        {
            var hint = string.Join(", ", sel.Take(8).Select(b => $"{b.Ref} {b.Name}"));
            throw new BlueprintException($"block selector {PyJson.ReprString(selector)} matched {sel.Count} blocks"
                                         + (sel.Count > 0 ? $" ({hint}{(sel.Count > 8 ? "..." : "")})" : "")
                                         + "; toolbar block tiles need exactly one (use a group for several)");
        }
        return sel[0];
    }

    /// <summary>A group by path on the given grid, or on the main grid then the others.</summary>
    public static Group FindGroupAny(Blueprint bp, string path, object? grid = null)
    {
        if (!(grid is null || grid is ""))
        {
            if (ResolveGrid(bp, grid).FindGroup(path) is { } g) return g;
        }
        else
        {
            var main = DefaultGrid(bp);
            foreach (var gr in new[] { main }.Concat(bp.Grids.Where(x => !ReferenceEquals(x, main))))
                if (gr.FindGroup(path) is { } g) return g;
        }
        var names = bp.Grids.SelectMany(gr => gr.AllGroups()).Select(g => g.PathStr).ToList();
        throw new BlueprintException($"group {PyJson.ReprString(path)} not found; groups: {Py.Repr(names)}");
    }

    /// <summary>The actions of some blocks, one per (kind, model, member) in first-seen order, and how many of the blocks
    /// support each.</summary>
    public static (List<BlockAction> Actions, Dictionary<(string Kind, string DetailModel, string Member), int> Support) AvailableActions(
        IEnumerable<Block> blocks)
    {
        var pool = new List<BlockAction>();
        var support = new Dictionary<(string, string, string), int>();
        foreach (var b in blocks)
        {
            foreach (var a in b.Actions())
            {
                var k = (a.Kind, a.DetailModel, a.Member);
                if (!support.ContainsKey(k)) pool.Add(a);
                support[k] = support.GetValueOrDefault(k) + 1;
            }
        }
        return (pool, support);
    }

    public static BlockAction ResolveAction(IReadOnlyList<Block> blocks, string spec, string? kind = null, object? value = null)
    {
        if (blocks.Count == 0) throw new BlueprintException("target has no blocks");
        var (actions, _) = AvailableActions(blocks);
        var cands = GameMetadata.MatchAction(actions, spec, kind);
        if (string.IsNullOrEmpty(kind) && cands.Count > 0)
        {
            var pref = value is not null
                ? cands.Where(a => a.Kind == "set").ToList()
                : cands.Where(a => a.Kind is "toggle" or "button").ToList();
            if (pref.Count > 0) cands = pref;
        }
        var distinct = new List<BlockAction>();
        foreach (var a in cands)
            if (!distinct.Any(d => d.DetailModel == a.DetailModel && d.Member == a.Member && d.Kind == a.Kind)) distinct.Add(a);
        if (distinct.Count == 0)
        {
            var keys = Py.Sorted(actions.Select(a => $"{a.Kind}:{a.Key}").Distinct());
            throw new BlueprintException($"no action {PyJson.ReprString(spec)}{(!string.IsNullOrEmpty(kind) ? $" of kind {kind}" : "")} " +
                                         $"on {blocks[0].Name}{(blocks.Count > 1 ? " and others" : "")}; available: {Py.Repr(keys)}");
        }
        if (distinct.Select(a => (a.DetailModel, a.Member)).Distinct().Count() > 1)
            throw new BlueprintException($"action {PyJson.ReprString(spec)} is ambiguous: {Py.Repr(Py.Sorted(distinct.Select(a => a.Key)))}; " +
                                         "use Model.Member");
        var act = distinct[0];
        if (act.Kind == "set" && value is null)
            throw new BlueprintException($"{act.Key} sets a value; give one (\"value\": ...)"
                                         + (act.Enum is { Count: > 0 } e ? $", options: {Py.Repr(e.Select(x => x.Name).ToList())}" : ""));
        return act;
    }

    // ---------------------------------------------------------------------------------------------
    // apply
    // ---------------------------------------------------------------------------------------------

    public static readonly IReadOnlyDictionary<string, string> Opposite = new Dictionary<string, string>
    {
        ["Forward"] = "Backward", ["Backward"] = "Forward", ["Left"] = "Right", ["Right"] = "Left", ["Up"] = "Down", ["Down"] = "Up",
    };

    private static string FmtName(string template, Block b, long n, Blueprint bp)
    {
        var td = b.ThrustDirection;
        var push = !string.IsNullOrEmpty(td) ? bp.ShipDirection(td) : "";
        try
        {
            var kwargs = new Dictionary<string, object?>
            {
                ["n"] = n,
                ["name"] = b.Name,
                ["type"] = b.TypeName,
                ["thrust"] = push,
                ["nozzle"] = Opposite.GetValueOrDefault(push, ""),
                ["facing"] = bp.ShipDirection(b.Direction("Forward")),
            };
            return Py.Strip(Py.Format(template, kwargs));
        }
        catch (Exception e) when (e is PyKeyError or PyIndexError or PyValueError)
        {
            throw new BlueprintException($"bad name pattern {PyJson.ReprString(template)} ({(e is PyKeyError ke ? ke.Str : e.Message)}); placeholders: " +
                                         "{n} {name} {type} {thrust} {nozzle} {facing}");
        }
    }

    private static readonly string[] KnownKeys = ["grid", "rename_blueprint", "rename_grids", "renames", "groups", "toolbars", "$schema", "description"];

    private static IEnumerable<object?> Entries(object? v) => Py.Truthy(v)
        ? v is IList l ? l.Cast<object?>() : throw new PyTypeError($"'{Py.TypeName(v)}' entries must be a list")
        : [];

    /// <summary>Applies a spec to the blueprint in memory (Python: <c>apply_spec</c>); <see cref="Blueprint.Save"/>
    /// writes it.</summary>
    public static SpecReport ApplySpec(Blueprint bp, IDictionary<string, object?> spec)
    {
        var rep = new SpecReport();
        foreach (var k in spec.Keys)
            if (!KnownKeys.Contains(k))
                throw new BlueprintException($"unknown spec key {PyJson.ReprString(k)}; expected {Py.Repr(Py.Sorted(KnownKeys))}");
        var @default = spec.Get("grid");

        if (Py.Truthy(spec.Get("rename_blueprint")))
        {
            if (!bp.TitleNamesRoot)
                throw new BlueprintException($"{PyJson.ReprString(bp.Name)} is a ship in a world, not a blueprint: rename it with " +
                                             "\"rename_grids\": {\"main\": \"<new name>\"} (or `vesper rename-grid <ship> main <name>`)");
            bp.Title = Py.Str(spec["rename_blueprint"]);
            bp.Grids.FirstOrDefault(g => g.IsRoot)?.Rename(bp.Title);
            rep.Changes.Add($"blueprint renamed to {PyJson.ReprString(bp.Title)} (the pasted ship takes this name)");
        }

        if (Py.Truthy(spec.Get("rename_grids")))
        {
            if (spec["rename_grids"] is not IDictionary<string, object?> renames)
                throw new PyTypeError($"'{Py.TypeName(spec["rename_grids"])}' object has no attribute 'items'");
            foreach (var (gref, nameValue) in renames)
            {
                var g = ResolveGrid(bp, gref);
                var old = g.Name;
                var name = Py.AsStr(nameValue);
                g.Rename(name);
                rep.Changes.Add($"grid {Py.Str(g.Index)} renamed {PyJson.ReprString(old)} -> {PyJson.ReprString(name)}"
                                + (g.IsRoot && bp.TitleNamesRoot ? " (also the blueprint title: the game names the pasted ship after it)" : ""));
            }
        }

        foreach (var r in Entries(spec.Get("renames")))
        {
            var select = Py.Item(r, "select");
            var blocks = Selectors.SelectBlocks(bp, Query(select));
            if (blocks.Count == 0) rep.Warnings.Add($"rename: selector {Py.Repr(select)} matched no blocks");
            // {n} counts within each distinct name, so "Thruster {thrust} {n}" numbers each direction from 1
            var counters = new Dictionary<string, int>(StringComparer.Ordinal);
            var planned = new List<(Block, string)>();
            foreach (var b in blocks)
            {
                var stem = FmtName(Py.AsStr(Py.Item(r, "name")).Replace("{n}", "\0"), b, 0, bp);
                counters[stem] = counters.GetValueOrDefault(stem) + 1;
                planned.Add((b, stem.Replace("\0", counters[stem].ToString(System.Globalization.CultureInfo.InvariantCulture))));
            }
            foreach (var (b, newName) in planned)
            {
                var old = b.Name;
                b.Rename(newName);
                rep.Changes.Add($"block {b.Ref} renamed {PyJson.ReprString(old)} -> {PyJson.ReprString(newName)}");
            }
        }

        foreach (var g in Entries(spec.Get("groups"))) ApplyGroup(bp, g, @default, rep);
        foreach (var t in Entries(spec.Get("toolbars"))) ApplyToolbar(bp, t, @default, rep);
        return rep;
    }

    /// <summary>A group path from JSON: "A/B" or ["A", "B"].</summary>
    private static Group? Find(Grid grid, object path) =>
        path is string s ? grid.FindGroup(s) : grid.FindGroup(((IList)path).Cast<object?>().Select(Py.AsStr));

    private static void ApplyGroup(Blueprint bp, object? entry, object? @default, SpecReport rep)
    {
        var g = entry as IDictionary<string, object?> ?? throw new PyTypeError($"'{Py.TypeName(entry)}' object has no attribute 'get'");
        var path = Py.Truthy(g.Get("path")) ? g.Get("path") : g.Get("name");
        if (!Py.Truthy(path)) throw new BlueprintException($"group entry without path: {Py.Repr(g)}");
        var grid = ResolveGrid(bp, g.TryGetValue("grid", out var gr) ? gr : @default);
        if (Py.Truthy(g.Get("delete")))
        {
            var grp = Find(grid, path!);
            if (grp is null)
            {
                rep.Warnings.Add($"group {Py.Repr(path)} not found (nothing to delete)");
                return;
            }
            grid.DeleteGroup(grp);
            rep.Changes.Add($"group {Py.Repr(path)} deleted");
            return;
        }
        if (Py.Truthy(g.Get("rename")))
        {
            var grp = Find(grid, path!) ?? throw new BlueprintException($"group {Py.Repr(path)} not found");
            grp.Rename(Py.AsStr(g["rename"]));
            rep.Changes.Add($"group {Py.Repr(path)} renamed to {PyJson.ReprString(grp.PathStr)}");
            if (!g.ContainsKey("select")) return;
            path = grp.PathStr;
        }
        if (!g.ContainsKey("select"))
            throw new BlueprintException($"group {Py.Repr(path)}: give \"select\" (blocks), \"delete\" or \"rename\"");
        var mode = g.TryGetValue("mode", out var m) ? m : "set";
        var select = Query(g["select"]);
        var blocks = Selectors.SelectBlocks(bp, select, grid);
        var others = Selectors.SelectBlocks(bp, select).Where(b => b.Grid.RootIndex != grid.RootIndex).ToList();
        if (others.Count > 0)
            rep.Warnings.Add($"group {Py.Repr(path)}: {others.Count} matching blocks on other grids skipped " +
                             "(groups hold blocks of one grid)");
        if (blocks.Count == 0 && !Equals(mode, "remove"))
        {
            rep.Warnings.Add($"group {Py.Repr(path)}: selector {Py.Repr(g["select"])} matched no blocks on grid {PyJson.ReprString(grid.Name)}");
            return;
        }
        if (Equals(mode, "remove"))
        {
            var grp = Find(grid, path!);
            int n = grp?.Remove(blocks) ?? 0;
            rep.Changes.Add($"group {Py.Repr(path)}: removed {n} blocks");
            return;
        }
        bool existed = Find(grid, path!) is not null;
        var target = path is string ps ? grid.EnsureGroup(ps) : grid.EnsureGroup(((IList)path!).Cast<object?>().Select(Py.AsStr));
        Group.AddResult res;
        if (Equals(mode, "set")) res = target.SetBlocks(blocks);
        else if (Equals(mode, "add")) res = target.Add(blocks);
        else throw new BlueprintException($"group mode {Py.Repr(mode)}: expected set, add or remove");
        var msg = $"group {PyJson.ReprString(target.PathStr)} {(existed ? "updated" : "created")}: {target.Blocks.Count} blocks";
        if (res.Added.Count > 0) msg += $", +{res.Added.Count}";
        if (res.Removed.Count > 0) msg += $", -{res.Removed.Count}";
        rep.Changes.Add(msg);
        if (res.Moved.Count > 0)
            rep.Warnings.Add($"group {PyJson.ReprString(target.PathStr)}: moved {res.Moved.Count} blocks out of other groups " +
                             $"(a block belongs to one group): {string.Join(", ", res.Moved.Take(10).Select(b => b.Ref))}");
    }

    private static void ApplyToolbar(Blueprint bp, object? entry, object? @default, SpecReport rep)
    {
        var t = entry as IDictionary<string, object?> ?? throw new PyTypeError($"'{Py.TypeName(entry)}' object has no attribute 'get'");
        foreach (var ctrl in ResolveControllers(bp, t.Get("controller")))
        {
            var tb = ctrl.Toolbar!;
            var clear = t.Get("clear");
            if (Py.Truthy(clear))
            {
                List<long> pages = clear is true
                    ? Enumerable.Range(1, tb.Shape.Pages).Select(x => (long)x).ToList()
                    : clear is string cs ? cs.Select(c => Py.Int(c.ToString())).ToList()
                    : clear is IList cl ? cl.Cast<object?>().Select(Py.Int).ToList()
                    : throw new PyTypeError($"'{Py.TypeName(clear)}' object is not iterable");
                foreach (var p in pages)
                {
                    int count = Py.Index(tb.Pages, p - 1).Count;
                    for (int s = 1; s <= count; s++) tb.Clear(p, s);
                }
                rep.Changes.Add($"{ctrl.Ref} {ctrl.Name}: cleared page(s) {Py.Repr(pages)}");
            }
            foreach (var so in Entries(t.Get("slots")))
            {
                var slot = so as IDictionary<string, object?> ?? throw new PyTypeError($"'{Py.TypeName(so)}' object has no attribute 'get'");
                var (page, idx) = ParseSlot(slot.Get("slot"), slot.Get("page"));
                var where = $"{ctrl.Ref} {ctrl.Name} {page}.{idx}";
                if (Py.Truthy(slot.Get("clear")))
                {
                    tb.Clear(page, idx);
                    rep.Changes.Add($"{where}: cleared");
                    continue;
                }
                if (Py.Truthy(slot.Get("tool")))
                {
                    var sel = Selectors.SelectBlocks(bp, Py.AsStr(slot["tool"])).Where(b => b.Tool is not null).ToList();
                    if (sel.Count == 0)
                        throw new BlueprintException($"{where}: no tool blocks (drill, grinder, welder, weapon...) match {Py.Repr(slot["tool"])}");
                    var before = tb.ViewTile((int)page, (int)idx, tb.TileAt(page, idx)).Describe();
                    var view = tb.SetTool((int)page, (int)idx, sel[0]);
                    rep.Changes.Add($"{where}: {view.Describe()}" + (view.Describe() == before ? " (unchanged)" : ""));
                    continue;
                }
                var value = slot.Get("value");
                object target;
                List<Block> blocks;
                if (Py.Truthy(slot.Get("group")))
                {
                    var g = FindGroupAny(bp, Py.AsStr(slot["group"]), slot.TryGetValue("grid", out var sg) ? sg : @default);
                    target = g;
                    blocks = g.AllBlocks();
                }
                else if (Py.Truthy(slot.Get("block")))
                {
                    var b = ResolveOneBlock(bp, Py.AsStr(slot["block"]));
                    target = b;
                    blocks = [b];
                }
                else
                {
                    throw new BlueprintException($"{where}: slot needs \"group\", \"block\", \"tool\" or \"clear\"");
                }
                if (!Py.Truthy(slot.Get("action")))
                {
                    var acts = Py.Sorted(AvailableActions(blocks).Actions.Select(a => $"{a.Kind}:{a.Key}").Distinct());
                    throw new BlueprintException($"{where}: missing \"action\"; available: {Py.Repr(acts)}");
                }
                var kind = slot.Get("kind");
                var action = ResolveAction(blocks, Py.AsStr(slot["action"]), Py.Truthy(kind) ? Py.AsStr(kind) : null, value);
                var (_, support) = AvailableActions(blocks);
                int n = support.GetValueOrDefault((action.Kind, action.DetailModel, action.Member));
                if (n < blocks.Count) rep.Warnings.Add($"{where}: {action.Key} applies to {n} of {blocks.Count} blocks in the group");
                var before2 = tb.ViewTile((int)page, (int)idx, tb.TileAt(page, idx)).Describe();
                var view2 = tb.Set((int)page, (int)idx, target, action, value);
                rep.Changes.Add($"{where}: {view2.Describe()}" + (view2.Describe() == before2 ? " (unchanged)" : ""));
            }
        }
    }

    // ---------------------------------------------------------------------------------------------
    // suggest
    // ---------------------------------------------------------------------------------------------

    /// <summary>Catalog folder (Blocks/&lt;Family&gt;/...) -> group name. Families not listed get no automatic group.</summary>
    public static readonly IReadOnlyDictionary<string, string> FamilyGroups = new Dictionary<string, string>
    {
        ["Thrusters"] = "Thrusters", ["Lights"] = "Lights", ["Batteries"] = "Batteries", ["Connectors"] = "Connectors",
        ["LandingGear"] = "Landing Gear", ["Drills"] = "Drills", ["Grinder"] = "Grinders", ["Welder"] = "Welders",
        ["Gyroscopes"] = "Gyroscopes", ["Doors"] = "Doors", ["Antennas"] = "Antennas", ["CargoContainers"] = "Cargo",
        ["Reactor"] = "Reactors", ["SolarPanel"] = "Solar Panels", ["WindTurbine"] = "Wind Turbines",
        ["O2H2Generator"] = "O2-H2 Generators", ["Pistons"] = "Pistons", ["Hinge"] = "Hinges", ["Rotor"] = "Rotors",
        ["SuspensionWheels"] = "Wheels", ["GatlingCannon"] = "Weapons", ["GatlingTurret"] = "Turrets",
        ["RocketLauncher"] = "Weapons", ["RocketTurret"] = "Turrets", ["InteriorTurret"] = "Turrets", ["Warheads"] = "Warheads",
        ["RSS_Scanner"] = "Ore Detectors", ["Refinery"] = "Refineries", ["Assembler"] = "Assemblers",
    };

    public static readonly IReadOnlyDictionary<string, string> TankGroups = new Dictionary<string, string>
    {
        ["Hydrogen"] = "Hydrogen Tanks", ["Oxygen"] = "Oxygen Tanks",
    };

    /// <summary>(group, action, kind, value) in priority order for the main cockpit's first free slots. Same order as
    /// skill/references/layouts.md: tools, lights, docking pairs, lift toggle, then tanks and the rest.</summary>
    public static readonly IReadOnlyList<(string Group, string Action, string Kind, string? Value)> ToolbarPlan =
    [
        ("Lights", "Powerable.Enabled", "toggle", null),
        ("Connectors", "Connector.Connect", "button", null),
        ("Connectors", "Connector.Disconnect", "button", null),
        ("Landing Gear", "Magnetic.Lock", "button", null),
        ("Landing Gear", "Magnetic.Unlock", "button", null),
        ("Batteries", "ResourceContainer.Mode", "set", "Charge"),
        ("Batteries", "ResourceContainer.Mode", "set", "Auto"),
        ("Thrusters/Up", "Powerable.Enabled", "toggle", null),
        ("Thrusters", "Powerable.Enabled", "toggle", null),
        ("Hydrogen Tanks", "ResourceContainer.Mode", "set", "Charge"),
        ("Hydrogen Tanks", "ResourceContainer.Mode", "set", "Auto"),
        ("Doors", "Door.Open", "button", null),
        ("Doors", "Door.Close", "button", null),
        ("Antennas", "Powerable.Enabled", "toggle", null),
    ];

    private static string? GroupNameFor(Block b)
    {
        var fam = b.Family;
        if (fam == "Tanks")
        {
            var sub = b.Type is { } t ? Py.Index(t.Path.Split('/'), 2) : "";
            return TankGroups.GetValueOrDefault(sub, "Tanks");
        }
        return FamilyGroups.GetValueOrDefault(fam);
    }

    /// <summary>
    /// A starting-point setup: family groups (thrusters split by push direction) and a main cockpit toolbar (Python:
    /// <c>suggest_spec</c>). Blocks already in a group are left alone unless <paramref name="includeGrouped"/>. Only empty
    /// toolbar slots are used.
    /// </summary>
    public static JsonDict SuggestSpec(Blueprint bp, object? gridRef = null, bool includeGrouped = false)
    {
        var grid = ResolveGrid(bp, gridRef);
        var onGrid = bp.Grids.Count > 1 ? $" grid={Py.Str(grid.Index)}" : "";
        var families = new OrderedDictionary<string, List<Block>>(StringComparer.Ordinal);
        foreach (var b in grid.Blocks)
        {
            if (!b.IsTerminal) continue;
            if (!includeGrouped && grid.GroupOf(b) is not null) continue;
            var name = GroupNameFor(b);
            if (!string.IsNullOrEmpty(name))
            {
                if (!families.TryGetValue(name, out var l)) families[name] = l = [];
                l.Add(b);
            }
        }

        var groups = new List<object?>();
        var created = new Dictionary<string, List<Block>>(StringComparer.Ordinal);
        var scope = onGrid + (includeGrouped ? "" : " ungrouped");
        foreach (var (name, blocks) in families)
        {
            if (name == "Thrusters")
            {
                var byDir = new Dictionary<string, List<Block>>(StringComparer.Ordinal);
                foreach (var b in blocks)
                {
                    var td = b.ThrustDirection;
                    if (string.IsNullOrEmpty(td)) continue;
                    var d = bp.ShipDirection(td);
                    if (!byDir.TryGetValue(d, out var l)) byDir[d] = l = [];
                    l.Add(b);
                }
                foreach (var d in (string[])["Forward", "Backward", "Up", "Down", "Left", "Right"])
                {
                    if (!byDir.TryGetValue(d, out var l)) continue;
                    groups.Add(new JsonDict
                    {
                        ["path"] = $"Thrusters/{d}", ["select"] = $"family=Thrusters thrust={Py.Lower(d)}{scope}",
                        ["mode"] = "add", ["note"] = $"{l.Count} thrusters pushing the ship {Py.Lower(d)}",
                    });
                    created[$"Thrusters/{d}"] = l;
                }
                created["Thrusters"] = blocks;
                continue;
            }
            var fams = Py.Sorted(blocks.Select(b => b.Family).Distinct());
            var sel = TankGroups.Values.Contains(name)
                ? "type=\"" + Py.Lower(name.EndsWith('s') ? name[..^1] : name) + "\""
                : "family=" + string.Join(",", fams);
            groups.Add(new JsonDict
            {
                ["path"] = name, ["select"] = $"{sel} terminal{scope}", ["mode"] = "add",
                ["note"] = $"{blocks.Count} x {string.Join(", ", Py.Sorted(blocks.Select(b => b.TypeName).Distinct()))}",
            });
            created[name] = blocks;
        }

        var toolbars = new List<object?>();
        var mc = bp.MainController();
        if (mc is not null)
        {
            var tb = mc.Toolbar!;
            var views = tb.View();
            var free = views.Where(v => v.TargetKind == "empty").Select(v => (v.Page, v.Slot)).ToList();
            var slots = new List<JsonDict>();
            var existingTools = views.Where(v => v.TargetKind == "kind").Select(v => v.Target).ToHashSet(StringComparer.Ordinal);
            var seenTools = new HashSet<string?>();
            foreach (var b in grid.Blocks)
            {
                if (b.Tool is not null && b.Type is { } t && !seenTools.Contains(t.Kind))
                {
                    var kindName = bp.Catalog is { } cat ? cat.KindName(t.Kind) : b.TypeName;
                    seenTools.Add(t.Kind);
                    if (!existingTools.Contains(kindName))
                        slots.Add(new JsonDict
                        {
                            ["tool"] = $"type={PyJson.ReprString(Py.Lower(kindName))}{onGrid}".Replace("'", "\""),
                            ["note"] = $"use all {kindName}s like a hand tool",
                        });
                }
            }
            var existingGroups = views.Where(v => v.TargetKind == "group")
                .Select(v => (Py.Lower(v.Target), v.Action, Py.Str(v.Value))).ToHashSet();
            foreach (var (group, action, kind, value) in ToolbarPlan)
            {
                List<Block> blocks;
                if (created.TryGetValue(group, out var c) && c.Count > 0) blocks = c;
                else blocks = grid.FindGroup(group) is { } g ? g.AllBlocks() : [];
                if (blocks.Count == 0) continue;
                if (group == "Thrusters" && created.ContainsKey("Thrusters/Up")) continue; // lift toggle is the useful one when directions are split
                BlockAction a;
                try
                {
                    a = ResolveAction(blocks, action, kind, value);
                }
                catch (BlueprintException)
                {
                    continue;
                }
                if (existingGroups.Contains((Py.Lower(group), a.Key, Py.Str(value is null ? null : EnumValue(a, value))))) continue;
                var entry = new JsonDict { ["group"] = group, ["action"] = a.Key, ["kind"] = kind };
                if (value is not null) entry["value"] = value;
                slots.Add(entry);
            }
            AssignSlots(slots, free);
            slots = slots.Where(e => e.ContainsKey("slot")).ToList();
            if (slots.Count > 0)
                toolbars.Add(new JsonDict { ["controller"] = mc.Ref, ["slots"] = slots.Cast<object?>().ToList() });
        }

        return new JsonDict
        {
            ["description"] = $"Suggested setup for {bp.Name} (grid {Py.Str(grid.Index)} {PyJson.ReprString(grid.Name)}); " +
                              "review, edit, then `vesper apply`.",
            ["grid"] = Py.Str(grid.Index),
            ["groups"] = groups,
            ["toolbars"] = toolbars,
        };
    }

    /// <summary>Fills free slots in order, keeping pairs (same group and action, e.g. Connect/Disconnect, Charge/Auto) on
    /// one page so the pilot finds them side by side.</summary>
    private static void AssignSlots(List<JsonDict> entries, List<(int Page, int Slot)> freeSlots)
    {
        var free = freeSlots.ToList();
        int i = 0;
        while (i < entries.Count && free.Count > 0)
        {
            var e = entries[i];
            var nxt = i + 1 < entries.Count ? entries[i + 1] : null;
            bool pair = nxt is not null && Py.Eq(nxt.GetValueOrDefault("group"), e.GetValueOrDefault("group"))
                        && Py.Truthy(nxt.GetValueOrDefault("group"))
                        && Prefix(nxt) == Prefix(e);
            if (pair)
            {
                for (int k = 0; k < free.Count - 1; k++)
                {
                    if (free[k].Page == free[k + 1].Page)
                    {
                        var (p1, s1) = free[k];
                        var (p2, s2) = free[k + 1];
                        free.RemoveRange(k, 2);
                        e["slot"] = $"{p1}.{s1}";
                        nxt!["slot"] = $"{p2}.{s2}";
                        break;
                    }
                }
                i += 2;
                continue;
            }
            var (p, s) = free[0];
            free.RemoveAt(0);
            e["slot"] = $"{p}.{s}";
            i++;
        }

        static string Prefix(JsonDict d)
        {
            var a = d.GetValueOrDefault("action") as string ?? "";
            int dot = a.IndexOf('.');
            return dot >= 0 ? a[..dot] : a;
        }
    }

    private static object? EnumValue(BlockAction a, object? value)
    {
        if (a.Enum is { Count: > 0 } && value is string s)
            foreach (var (k, v) in a.Enum)
                if (Py.Lower(k) == Py.Lower(s)) return v;
        if (a.ValueType == "System.Boolean" && value is string sb)
            return Py.Lower(sb) is "1" or "true" or "on" or "yes";
        return value;
    }

    /// <summary>Removes the explanatory "note" keys a suggestion carries (apply ignores them anyway).</summary>
    public static JsonDict StripNotes(JsonDict spec)
    {
        var s = (JsonDict)PyJson.Loads(PyJson.Dumps(spec))!;
        foreach (var g in Entries(s.GetValueOrDefault("groups")))
            (g as JsonDict)?.Remove("note");
        foreach (var t in Entries(s.GetValueOrDefault("toolbars")))
            foreach (var sl in Entries((t as JsonDict)?.GetValueOrDefault("slots")))
                (sl as JsonDict)?.Remove("note");
        return s;
    }
}
