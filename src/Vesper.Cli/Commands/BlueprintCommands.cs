using System.Text.RegularExpressions;
using Vesper.Cli.Args;
using Vesper.Core;
using Vesper.Core.Game;
using Vesper.Core.Json;
using Vesper.Core.Model;

namespace Vesper.Cli.Commands;

/// <summary>
/// The blueprint and world-save commands (Python: the cmd_* functions at the top of cli.py), over the model in
/// Vesper.Core.Model. Read commands print compact text (or JSON with --json); edit commands build a spec, run it
/// through <see cref="Spec.ApplySpec"/> and save in place after a backup (<c>--out NAME</c> writes a new blueprint,
/// <c>--dry-run</c> writes nothing). Ships in worlds are only written while the game does not have that world loaded.
/// </summary>
internal static class BlueprintCommands
{
    /// <summary>blueprints, worlds, ships.</summary>
    public static void RegisterListing(SubParsers sub)
    {
        Cli.Command(sub, "blueprints", Blueprints, "list local blueprints", target: false);
        Cli.Command(sub, "worlds", Worlds_, "list world saves and which version the game loads next", target: false);
        var sp = Cli.Command(sub, "ships", Ships, "list ships in a world save (targets for the other commands)", target: false);
        sp.Add("world", help: "world folder or name, or a path");
        sp.Add("--all", kind: ArgKind.StoreTrue, help: "include NPC grids, debris and grids without toolbars");
    }

    /// <summary>info, blocks, actions, groups, validate, suggest.</summary>
    public static void RegisterReading(SubParsers sub)
    {
        Cli.Command(sub, "info", Info, "overview: grids, block families, thrusters, groups, toolbars");
        var sp = Cli.Command(sub, "blocks", Blocks, "list blocks (terminal blocks unless a selector or --all is given)");
        sp.Add("selector", nargs: Nargs.Optional, help: "block selector");
        sp.Add("--all", kind: ArgKind.StoreTrue, help: "include armor and decoration blocks");
        sp = Cli.Command(sub, "actions", Actions, "toolbar actions available for blocks or a group");
        sp.Add("selector", nargs: Nargs.Optional, @default: "terminal", help: "block selector");
        sp.Add("--group", help: "group path instead of a selector");
        Cli.Command(sub, "groups", Groups, "list block groups");
        Cli.Command(sub, "validate", Validate, "check groups and toolbar references");
        sp = Cli.Command(sub, "suggest", Suggest, "propose a setup spec (groups + main cockpit toolbar) to review and apply");
        sp.Add("--grid", help: "grid to set up (default: the main cockpit's grid)");
        sp.Add("--include-grouped", kind: ArgKind.StoreTrue, help: "also regroup blocks that are already grouped");
        sp.Add("--no-notes", kind: ArgKind.StoreTrue, help: "omit explanatory notes");
        sp.Add("-o", "--output", help: "write the spec to a file");
    }

    /// <summary>apply, group, toolbar, rename, rename-grid, rename-blueprint.</summary>
    public static void RegisterEditing(SubParsers sub)
    {
        var sp = Cli.Command(sub, "apply", Apply, "apply a JSON setup spec (see `vesper spec-help`)");
        EditArgs(sp);
        sp.Add("spec", help: "spec file, or - for stdin");

        var gsub = sub.Add("group", "create/edit/delete a block group").AddSubparsers("group_cmd", "ACTION");
        foreach (var (name, help) in new[]
                 {
                     ("set", "make a group contain exactly the selected blocks (creates it)"),
                     ("add", "add selected blocks to a group (creates it)"),
                     ("remove", "remove selected blocks from a group"),
                 })
        {
            sp = gsub.Add(name, help, help, Cli.Epilog, raw: true);
            sp.SetDefault("fn", (CommandFn)GroupCmd);
            sp.Add("blueprint", metavar: "target");
            sp.Add("path", help: "group path: Name or Parent/Child");
            sp.Add("selector", help: "block selector");
            sp.Add("--grid", help: "grid holding the group (default: main grid)");
            EditArgs(sp);
        }
        sp = gsub.Add("delete", "delete a group (blocks become ungrouped)");
        sp.SetDefault("fn", (CommandFn)GroupCmd);
        sp.Add("blueprint", metavar: "target");
        sp.Add("path");
        sp.Add("--grid");
        EditArgs(sp);
        sp = gsub.Add("rename", "rename a group (toolbar tiles follow)");
        sp.SetDefault("fn", (CommandFn)GroupCmd);
        sp.Add("blueprint", metavar: "target");
        sp.Add("path");
        sp.Add("new_name");
        sp.Add("--grid");
        EditArgs(sp);

        var tsub = sub.Add("toolbar", "show or edit controller toolbars (cockpits, seats, button panels)").AddSubparsers("toolbar_cmd", "ACTION");
        sp = tsub.Add("show", "show toolbar tiles");
        sp.SetDefault("fn", (CommandFn)ToolbarShow);
        sp.Add("blueprint", metavar: "target");
        sp.Add("--controller", @default: "main", help: "main (default), all, a block ref or selector");
        sp.Add("--page", type: ArgType.Int, help: "show this page (with empty slots)");
        sp.Add("--empty", kind: ArgKind.StoreTrue, help: "include empty slots");
        sp = tsub.Add("set", "put an action in a slot", epilog: Cli.Epilog, raw: true);
        sp.SetDefault("fn", (CommandFn)ToolbarSet);
        sp.Add("blueprint", metavar: "target");
        sp.Add("slot", help: "PAGE.SLOT, e.g. 1.3");
        sp.Add("--group", help: "target group path");
        sp.Add("--block", help: "target block (selector matching one block)");
        sp.Add("--tool", help: "tool tile for a block kind (selector, e.g. type=drill)");
        sp.Add("--action", help: "action: Model.Member, member or label (see `vesper actions`)");
        sp.Add("--kind", choices: ["toggle", "set", "button"]);
        sp.Add("--value", help: "value for set actions (on/off, a number, an option name)");
        sp.Add("--controller", @default: "main");
        EditArgs(sp);
        sp = tsub.Add("clear", "clear slots or pages");
        sp.SetDefault("fn", (CommandFn)ToolbarClear);
        sp.Add("blueprint", metavar: "target");
        sp.Add("slots", nargs: Nargs.ZeroOrMore, help: "PAGE.SLOT ...");
        sp.Add("--page", kind: ArgKind.Append, type: ArgType.Int, help: "clear a whole page (repeatable)");
        sp.Add("--controller", @default: "main");
        EditArgs(sp);

        sp = Cli.Command(sub, "rename", Rename, "rename blocks ({n}, {name}, {type}, {thrust}, {facing} placeholders)");
        EditArgs(sp);
        sp.Add("selector");
        sp.Add("new_name");
        sp = Cli.Command(sub, "rename-grid", RenameGrid, "rename a grid (grid 0 also renames the blueprint: the game names " +
                                                         "the pasted ship after the blueprint)");
        EditArgs(sp);
        sp.Add("grid", help: "grid index or name ('main' for the main grid)");
        sp.Add("new_name");
        sp = Cli.Command(sub, "rename-blueprint", RenameBlueprint, "rename the blueprint (its title and the pasted ship's name)");
        EditArgs(sp);
        sp.Add("new_name");
    }

    /// <summary>backups, restore, catalog, spec-help.</summary>
    public static void RegisterFiles(SubParsers sub)
    {
        Cli.Command(sub, "backups", Backups, "list backups of a blueprint or a world");
        var sp = Cli.Command(sub, "restore", Restore, "restore a blueprint or world save from its latest (or a given) vesper backup");
        sp.Add("backup", nargs: Nargs.Optional, help: "backup folder (default: latest)");
        sp.Add("--skip-game-check", kind: ArgKind.StoreTrue, help: ArgParser.Suppress);
        sp = Cli.Command(sub, "catalog", CatalogCmd, "list or search block types", target: false);
        sp.Add("search", nargs: Nargs.Optional);
        sp.Add("--rebuild", kind: ArgKind.StoreTrue, help: "rebuild from game files");
        Cli.Command(sub, "spec-help", (_, cli) => cli.Print(Spec.Help), "spec format", target: false);
    }

    /// <summary>cli.py's <c>_edit_args</c>: --out, --name, --dry-run, --no-backup, --skip-game-check.</summary>
    public static void EditArgs(ArgParser sp)
    {
        sp.Add("--out", metavar: "NAME", help: "write a new blueprint (folder NAME) instead of editing in place");
        sp.Add("--name", help: "display name for the new blueprint (with --out)");
        sp.Add("--dry-run", kind: ArgKind.StoreTrue, help: "show what would change, write nothing");
        sp.Add("--no-backup", kind: ArgKind.StoreTrue, help: "skip the backup when editing in place");
        sp.Add("--skip-game-check", kind: ArgKind.StoreTrue,
            help: "world ships: write even if the game seems to have the world loaded (only when the player " +
                  "confirms the game is closed; a loaded world overwrites the edit when it saves)");
    }

    // ------------------------------------------------------------------ shared

    /// <summary><c>_catalog</c>: the block catalog, or null with a warning when there is no game install.</summary>
    static Catalog? LoadCatalog(ArgValues a, Cli cli)
    {
        try
        {
            return Catalog.Load(rebuild: a.IsSet("rebuild") && a.Flag("rebuild"), log: cli.Json ? null : cli.Log);
        }
        catch (Exception e) when (e is NotFoundException or FileNotFoundException or DirectoryNotFoundException)
        {
            cli.Log($"warning: block catalog unavailable ({Cli.ErrorMessage(e)}); names and some features are limited");
            return null;
        }
    }

    static Blueprint Open(ArgValues a, Cli cli) => Core.Model.Worlds.OpenTarget(a.Str("blueprint")!, LoadCatalog(a, cli));

    static string Plural(int n, string word) => $"{n} {word}{(n == 1 ? "" : "s")}";

    static List<object?> Row(params object?[] cells) => [.. cells];

    /// <summary><c>collections.Counter</c>: counts in first-seen order.</summary>
    static List<(string Key, int Count)> Counter(IEnumerable<string> items)
    {
        var order = new List<string>();
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var x in items)
        {
            if (counts.TryGetValue(x, out var n)) counts[x] = n + 1;
            else
            {
                counts[x] = 1;
                order.Add(x);
            }
        }
        return order.Select(k => (k, counts[k])).ToList();
    }

    /// <summary><c>Counter.most_common(n)</c>: by count, ties in first-seen order (Python's sort is stable).</summary>
    static List<(string Key, int Count)> MostCommon(IEnumerable<string> items, int? n = null)
    {
        var sorted = Counter(items).Select((kv, i) => (kv, i)).OrderByDescending(x => x.kv.Count).ThenBy(x => x.i).Select(x => x.kv);
        return (n is { } k ? sorted.Take(k) : sorted).ToList();
    }

    static JsonDict Dict(IEnumerable<(string Key, int Count)> counts)
    {
        var d = new JsonDict();
        foreach (var (k, v) in counts) d[k] = (long)v;
        return d;
    }

    // ------------------------------------------------------------------ read commands

    static void Worlds_(ArgValues a, Cli cli)
    {
        var ws = Core.Model.Worlds.ListWorlds();
        var table = Tables.Cli(ws.Select(w => Row(w["name"], w["folder"], w.GetValueOrDefault("loads", ""))).ToList(), ["world", "folder", "loads next"]);
        cli.Emit(ws, (table.Length > 0 ? table : $"no worlds in {PyPath.Norm(Paths.SavesDir())}") + $"\ngame: {GameGuard.DescribeGame()}");
    }

    static void Ships(ArgValues a, Cli cli)
    {
        var world = World.Resolve(a.Str("world")!);
        var res = Core.Model.Worlds.WorldShips(world, LoadCatalog(a, cli));
        var ships = res.Ships;
        var shown = a.Flag("all") ? ships : ships.Where(s => (s.Controllers != 0 || s.Groups != 0) && !s.Npc).ToList();
        var names = Counter(shown.Select(s => s.Name)).ToDictionary(x => x.Key, x => x.Count, StringComparer.Ordinal);
        var rows = new List<List<object?>>();
        var entries = new List<object?>();
        foreach (var s in shown)
        {
            var target = $"{world.Name}/{(names[s.Name] > 1 ? s.Ref : s.Name)}";
            rows.Add(Row(s.Name, target, (long)s.Blocks, (long)s.Grids.Count, (long)s.Controllers, (long)s.Groups, s.Npc ? "npc" : ""));
            var d = s.ToDict();
            d["target"] = target;
            entries.Add(d);
        }
        var hidden = ships.Count - shown.Count;
        var data = new JsonDict
        {
            ["world"] = world.DisplayName, ["folder"] = world.Name, ["version"] = res.Version.Label, ["why"] = res.Why, ["ships"] = entries,
        };
        var table = Tables.Cli(rows, ["ship", "target", "blocks", "grids", "toolbars", "groups", ""]);
        cli.Emit(data, $"{world.DisplayName}: edits go to the {res.Version.Label} ({res.Why})\n"
                       + (table.Length > 0 ? table : "no ships")
                       + (hidden != 0 ? $"\n{hidden} more (NPC grids, debris, grids without toolbars or groups): --all" : ""));
    }

    static void Blueprints(ArgValues a, Cli cli)
    {
        var bps = Blueprint.ListBlueprints();
        var table = Tables.Cli(bps.Select(b => Row(b["name"], b.GetValueOrDefault("blocks"), b.GetValueOrDefault("pcu"), b["modified"],
            PyPath.Name(Py.Str(b["path"])))).ToList(), ["name", "blocks", "pcu", "modified", "folder"]);
        cli.Emit(bps, table.Length > 0 ? table : $"no blueprints in {PyPath.Norm(Paths.BlueprintsDir())}");
    }

    static void Info(ArgValues a, Cli cli)
    {
        var bp = Open(a, cli);
        var mc = bp.MainController();
        var grids = new List<JsonDict>();
        foreach (var g in bp.Grids)
        {
            var blocks = g.Blocks;
            var term = blocks.Where(b => b.IsTerminal).ToList();
            var thrust = Counter(term.Where(b => b.ThrustDirection is not null).Select(b => bp.ShipDirection(b.ThrustDirection!)));
            grids.Add(new JsonDict
            {
                ["index"] = g.Index is { } i ? (long)i : null,
                ["name"] = g.Name,
                ["blocks"] = (long)blocks.Count,
                ["terminal_blocks"] = (long)term.Count,
                ["groups"] = g.AllGroups().Select(x => (object?)x.PathStr).ToList(),
                ["thrusters_by_push_direction"] = Dict(thrust),
                ["families"] = Dict(MostCommon(term.Select(b => b.Family))),
            });
        }
        var ctrls = new List<JsonDict>();
        foreach (var c in bp.Controllers())
        {
            var tb = c.Toolbar!;
            var v = tb.View();
            ctrls.Add(new JsonDict
            {
                ["ref"] = c.Ref, ["name"] = c.Name, ["main"] = c.Equals(mc), ["pages"] = (long)tb.Shape.Pages,
                ["slots_per_page"] = (long)tb.Shape.Slots, ["used_slots"] = (long)v.Count(x => x.TargetKind != "empty"),
            });
        }
        var data = new JsonDict
        {
            ["name"] = bp.Name, ["kind"] = bp.Kind, ["folder"] = bp.Folder, ["game_version"] = bp.GameVersion,
            ["grids"] = grids.Cast<object?>().ToList(), ["controllers"] = ctrls.Cast<object?>().ToList(),
            ["issues"] = bp.Validate().Cast<object?>().ToList(),
        };
        List<string> lines;
        if (bp is WorldShip ws)
        {
            data["world"] = ws.World.DisplayName;
            data["world_folder"] = ws.World.Name;
            data["editing"] = ws.Version.Label;
            data["editing_reason"] = ws.VersionReason;
            data["game"] = ws.GameStatus();
            lines =
            [
                $"{bp.Name}  (ship in world {Py.Repr(ws.World.DisplayName)}, saved by game {Py.Str(bp.GameVersion)})",
                $"edits go to the {ws.Version.Label}: {ws.VersionReason}",
                $"game: {Py.Str(data["game"])}",
            ];
        }
        else
        {
            data["pastes_as"] = bp.Name;
            lines =
            [
                $"{bp.Name}  (folder {Py.Repr(PyPath.Name(bp.Folder))}, saved by game {Py.Str(bp.GameVersion)}; " +
                $"pastes as a ship named {Py.Repr(bp.Name)})",
            ];
        }
        foreach (var g in grids)
        {
            lines.Add($"grid {Py.Str(g["index"])} {Py.Repr(g["name"])}: {Py.Str(g["blocks"])} blocks, {Py.Str(g["terminal_blocks"])} terminal");
            var thrust = (JsonDict)g["thrusters_by_push_direction"]!;
            if (thrust.Count > 0) lines.Add("  thrusters (push direction): " + string.Join(", ", thrust.Select(kv => $"{kv.Key} {Py.Str(kv.Value)}")));
            var fams = (JsonDict)g["families"]!;
            if (fams.Count > 0) lines.Add("  terminal blocks: " + string.Join(", ", fams.Select(kv => $"{(kv.Key.Length > 0 ? kv.Key : "?")} {Py.Str(kv.Value)}")));
            var groups = ((List<object?>)g["groups"]!).Select(Py.Str).ToList();
            lines.Add("  groups: " + (groups.Count > 0 ? string.Join(", ", groups) : "(none)"));
        }
        foreach (var c in ctrls)
        {
            long pages = (long)c["pages"]!, per = (long)c["slots_per_page"]!;
            lines.Add($"toolbar {Py.Str(c["ref"])} {Py.Str(c["name"])}{((bool)c["main"]! ? " [main]" : "")}: " +
                      $"{Py.Str(c["used_slots"])} of {pages * per} slots used ({pages}x{per})");
        }
        lines.AddRange(((List<object?>)data["issues"]!).Select(i => $"issue: {Py.Str(i)}"));
        cli.Emit(data, string.Join("\n", lines));
    }

    static void Blocks(ArgValues a, Cli cli)
    {
        var bp = Open(a, cli);
        var selector = a.Str("selector");
        var sel = Selectors.SelectBlocks(bp, selector);
        if (!a.Flag("all") && string.IsNullOrEmpty(selector)) sel = sel.Where(b => b.IsTerminal).ToList();
        var rows = new List<List<object?>>();
        var data = new List<object?>();
        foreach (var b in sel)
        {
            var g = b.Grid.GroupOf(b);
            var td = b.ThrustDirection;
            var d = new JsonDict
            {
                ["ref"] = b.Ref, ["name"] = b.Name, ["type"] = b.TypeName, ["family"] = b.Family,
                ["group"] = g?.PathStr,
                ["thrust"] = td is not null ? bp.ShipDirection(td) : null,
                ["facing"] = bp.ShipDirection(b.Direction("Forward")),
                ["custom_name"] = b.HasCustomName, ["toolbar"] = b.Toolbar is not null,
            };
            data.Add(d);
            rows.Add(Row(b.Ref, b.Name, b.TypeName, Py.Truthy(d["group"]) ? d["group"] : "",
                td is not null ? $"pushes {Py.Str(d["thrust"])}" : "", (bool)d["toolbar"]! ? "has toolbar" : ""));
        }
        cli.Emit(data, (rows.Count > 0 ? Tables.Cli(rows, ["ref", "name", "type", "group", "thrust", "notes"]) : "no blocks match")
                       + (sel.Count > 15 ? $"\n{Plural(sel.Count, "block")}" : ""));
    }

    static void Actions(ArgValues a, Cli cli)
    {
        var bp = Open(a, cli);
        var blocks = a.Str("group") is { Length: > 0 } group
            ? Spec.FindGroupAny(bp, group).AllBlocks()
            : Selectors.SelectBlocks(bp, a.Str("selector"));
        if (blocks.Count == 0) throw new BlueprintException("no blocks selected");
        var (acts, support) = Spec.AvailableActions(blocks);
        var data = new List<object?>();
        var rows = new List<List<object?>>();
        foreach (var act in acts)
        {
            var n = support[(act.Kind, act.DetailModel, act.Member)];
            var label = bp.Catalog is not null ? bp.Catalog.Text(act.Label) : act.Label;
            List<object?>? opts = act.Enum is { Count: > 0 }
                ? bp.EnumOptions(act).Select(o => (object?)(o.Label == o.Name ? o.Name : $"{o.Name} ({o.Label})")).ToList()
                : null;
            var vt = !string.IsNullOrEmpty(act.ValueType) ? act.ValueType[(act.ValueType.LastIndexOf('.') + 1)..] : "";
            data.Add(new JsonDict
            {
                ["action"] = act.Key, ["kind"] = act.Kind, ["label"] = label, ["value_type"] = act.ValueType,
                ["options"] = opts, ["range"] = act.Range is null ? null : act.Range.ToList(), ["blocks"] = (long)n,
            });
            var extra = opts is { Count: > 0 } ? $"one of {Py.Repr(opts)}" : act.Kind == "set" ? vt : "";
            if (act.Range is { Count: > 0 } r && act.Kind == "set") extra += $" {Py.Str(r[0])}..{Py.Str(r[1])}";
            rows.Add(Row(act.Kind, act.Key, label, extra, n != blocks.Count ? $"{n}/{blocks.Count}" : ""));
        }
        var names = MostCommon(blocks.Select(b => b.TypeName), 6);
        var head = $"{Plural(blocks.Count, "block")}: " + string.Join(", ", names.Select(x => $"{x.Count} x {x.Key}"));
        cli.Emit(data, head + "\n" + Tables.Cli(rows, ["kind", "action", "label", "value", "support"]));
    }

    static void Groups(ArgValues a, Cli cli)
    {
        var bp = Open(a, cli);
        var data = new List<object?>();
        var lines = new List<string>();
        foreach (var g in bp.Grids)
        {
            foreach (var grp in g.AllGroups())
            {
                var blocks = grp.AllBlocks();
                data.Add(new JsonDict
                {
                    ["grid"] = g.Index is { } i ? (long)i : null, ["path"] = grp.PathStr,
                    ["direct_blocks"] = grp.Blocks.Select(b => (object?)b.Ref).ToList(),
                    ["total_blocks"] = (long)blocks.Count, ["show_in_terminal"] = grp.ShowInTerminal,
                });
                var types = MostCommon(blocks.Select(b => b.TypeName), 4);
                var indent = string.Concat(Enumerable.Repeat("  ", grp.Path.Count - 1));
                lines.Add($"{indent}{grp.Name} ({blocks.Count}; grid {Py.Str(g.Index is { } gi ? (long)gi : null)}): "
                          + string.Join(", ", types.Select(x => $"{x.Count} x {x.Key}")));
            }
        }
        cli.Emit(data, lines.Count > 0 ? string.Join("\n", lines) : "no groups");
    }

    static void ToolbarShow(ArgValues a, Cli cli)
    {
        var bp = Open(a, cli);
        var controller = a.Str("controller");
        var ctrls = controller == "all" ? bp.Controllers() : Spec.ResolveControllers(bp, controller);
        var page = a.IsSet("page") && a["page"] is long p0 ? p0 : (long?)null;
        var empty = a.Flag("empty");
        var data = new List<object?>();
        var lines = new List<string>();
        foreach (var c in ctrls)
        {
            var tb = c.Toolbar!;
            var views = tb.View();
            var used = views.Where(v => v.TargetKind != "empty").ToList();
            data.Add(new JsonDict
            {
                ["controller"] = c.Ref, ["name"] = c.Name, ["pages"] = (long)tb.Shape.Pages, ["slots_per_page"] = (long)tb.Shape.Slots,
                ["tiles"] = (empty ? views : used).Select(v =>
                {
                    var d = v.ToDict();
                    d["slot"] = $"{v.Page}.{v.Slot}";
                    return (object?)d;
                }).ToList(),
            });
            lines.Add($"{c.Ref} {c.Name} ({tb.Shape.Pages} pages x {tb.Shape.Slots} slots)");
            var pages = new SortedSet<long>(used.Select(v => (long)v.Page));
            if (page is { } pg && pg != 0) pages.Add(pg);
            foreach (var pnum in pages)
            {
                if (page is { } want && want != 0 && pnum != want) continue;
                foreach (var v in views)
                {
                    if (v.Page != pnum || (v.TargetKind == "empty" && !empty)) continue;
                    var game = v.InGame();
                    lines.Add($"  {v.Page}.{Py.FormatValue((long)v.Slot, "<2")} {Py.FormatValue(game.Length > 0 ? game : "(empty)", "<34")} [{v.Describe()}]"
                              + (v.Valid is null || Py.Eq(v.Valid, true) ? "" : "  INVALID"));
                }
            }
            if (used.Count == 0) lines.Add("  (empty)");
        }
        cli.Emit(data, string.Join("\n", lines));
    }

    static void Validate(ArgValues a, Cli cli)
    {
        var issues = Open(a, cli).Validate();
        cli.Emit(new JsonDict { ["issues"] = issues.Cast<object?>().ToList() },
            issues.Count > 0 ? string.Join("\n", issues.Select(i => $"issue: {i}")) : "no issues");
    }

    static void Suggest(ArgValues a, Cli cli)
    {
        var bp = Open(a, cli);
        var spec = Spec.SuggestSpec(bp, a.Str("grid"), a.Flag("include_grouped"));
        var text = PyJson.Dumps(a.Flag("no_notes") ? Spec.StripNotes(spec) : spec, indent: 2, ensureAscii: false);
        if (a.Str("output") is { Length: > 0 } output)
        {
            PyPath.WriteText(output, text + "\n");
            cli.Log($"wrote {output}");
        }
        else cli.Print(text);
    }

    // ------------------------------------------------------------------ edit commands (all go through ApplySpec)

    /// <summary><c>_save</c>: validates, writes (or not, with --dry-run) and reports what changed.</summary>
    static void Save(Blueprint bp, ArgValues a, Cli cli, JsonDict report)
    {
        var issues = bp.Validate();
        if (issues.Count > 0) report["issues"] = issues.Cast<object?>().ToList();
        if (a.Flag("dry_run")) report["saved"] = false;
        else
        {
            if (bp is WorldShip ship) ship.SkipGameCheck = a.Flag("skip_game_check");
            var @out = a.Str("out");
            var saved = bp.Save(@out, backup: !a.Flag("no_backup"), newName: @out is not null ? a.Str("name") : null);
            foreach (var (k, v) in saved) report[k] = v;
            report["saved"] = true;
        }
        var text = new List<string>();
        text.AddRange(Py.Truthy(report.GetValueOrDefault("changes")) ? Items(report["changes"]).Select(c => $"  {Py.Str(c)}") : []);
        text.AddRange(Items(report.GetValueOrDefault("warnings")).Select(w => $"  warning: {Py.Str(w)}"));
        text.AddRange(Items(report.GetValueOrDefault("issues")).Select(i => $"  issue: {Py.Str(i)}"));
        text.AddRange(Items(report.GetValueOrDefault("pruned_empty_groups")).Select(g => $"  dropped empty group {Py.Repr(g)}"));
        if (Py.Truthy(report["saved"]))
        {
            var where = Py.Truthy(report.GetValueOrDefault("version")) ? $" ({Py.Str(report["version"])})" : "";
            text.Add($"saved {Py.Str(report["path"])}{where}"
                     + (Py.Truthy(report.GetValueOrDefault("backup")) ? $" (backup: {Py.Str(report["backup"])})" : ""));
            if (bp is WorldShip) text.Add("load the world to see the changes");
        }
        else text.Add("dry run: nothing written");
        cli.Emit(report, string.Join("\n", text));
    }

    static List<object?> Items(object? v) => v as List<object?> ?? [];

    static void RunSpec(ArgValues a, Cli cli, JsonDict spec)
    {
        var bp = Open(a, cli);
        var rep = Spec.ApplySpec(bp, spec);
        Save(bp, a, cli, rep.ToDict());
    }

    static void Apply(ArgValues a, Cli cli)
    {
        var path = a.Str("spec")!;
        var raw = path == "-" ? cli.ReadStdin() : PyPath.ReadText(path, sig: true);
        object? spec;
        try
        {
            spec = PyJson.Loads(raw);
        }
        catch (PyJsonDecodeException e)
        {
            throw new BlueprintException($"spec is not valid JSON: {e.Message}");
        }
        if (spec is not JsonDict d)
            throw new PyTypeError($"'{Py.TypeName(spec)}' object has no attribute 'get'");
        RunSpec(a, cli, d);
    }

    static void GroupCmd(ArgValues a, Cli cli)
    {
        var cmd = a.Str("group_cmd");
        var g = new JsonDict { ["path"] = a.Str("path") };
        if (a.Str("grid") is { } grid) g["grid"] = grid;
        if (cmd == "delete") g["delete"] = true;
        else if (cmd == "rename") g["rename"] = a.Str("new_name");
        else
        {
            g["select"] = a.Str("selector");
            g["mode"] = cmd;
        }
        RunSpec(a, cli, new JsonDict { ["groups"] = new List<object?> { g } });
    }

    static void ToolbarSet(ArgValues a, Cli cli)
    {
        var slot = new JsonDict { ["slot"] = a.Str("slot") };
        var targets = new[] { a.Str("group"), a.Str("block"), a.Str("tool") }.Count(x => !string.IsNullOrEmpty(x));
        if (targets != 1) throw new BlueprintException("give exactly one of --group, --block or --tool");
        foreach (var k in new[] { "group", "block", "tool", "action", "kind" })
            if (a.Str(k) is { Length: > 0 } v) slot[k] = v;
        if (a.Str("value") is { } value) slot["value"] = value;
        RunSpec(a, cli, new JsonDict
        {
            ["toolbars"] = new List<object?> { new JsonDict { ["controller"] = a.Str("controller"), ["slots"] = new List<object?> { slot } } },
        });
    }

    static void ToolbarClear(ArgValues a, Cli cli)
    {
        var t = new JsonDict { ["controller"] = a.Str("controller") };
        var pages = a["page"] as List<object?>;
        if (Py.Truthy(pages)) t["clear"] = pages;
        var slots = a.Strs("slots");
        t["slots"] = slots.Select(s => (object?)new JsonDict { ["slot"] = s, ["clear"] = true }).ToList();
        if (!Py.Truthy(pages) && slots.Count == 0) throw new BlueprintException("give slots (1.3 1.4) or --page N");
        RunSpec(a, cli, new JsonDict { ["toolbars"] = new List<object?> { t } });
    }

    static void Rename(ArgValues a, Cli cli) => RunSpec(a, cli, new JsonDict
    {
        ["renames"] = new List<object?> { new JsonDict { ["select"] = a.Str("selector"), ["name"] = a.Str("new_name") } },
    });

    static void RenameGrid(ArgValues a, Cli cli) => RunSpec(a, cli, new JsonDict
    {
        ["rename_grids"] = new JsonDict { [a.Str("grid")!] = a.Str("new_name") },
    });

    static void RenameBlueprint(ArgValues a, Cli cli) => RunSpec(a, cli, new JsonDict { ["rename_blueprint"] = a.Str("new_name") });

    // ------------------------------------------------------------------ backups, catalog

    /// <summary><c>_backups_for</c>: VesperBackups/&lt;folder&gt;-&lt;stamp&gt;, newest first.</summary>
    static List<string> BackupsFor(string folder)
    {
        var root = PyPath.Join(PyPath.Norm(Paths.DataDir()), "VesperBackups");
        if (!Directory.Exists(root)) return [];
        var pat = new Regex("^" + Regex.Escape(PyPath.Name(folder)) + @"-\d{8}-\d{6}(-\d+)?\z");
        return PyPath.SortedEntries(root).Where(d => Directory.Exists(d) && pat.IsMatch(PyPath.Name(d)))
            .OrderByDescending(PyPath.Name, StringComparer.Ordinal).ToList();
    }

    /// <summary><c>_world_of</c>: the world a world target names ("&lt;world&gt;" or "&lt;world&gt;/&lt;ship&gt;"); null
    /// for blueprints.</summary>
    static World? WorldOf(string reference)
    {
        if (!reference.StartsWith("world:", StringComparison.Ordinal))
        {
            try
            {
                Blueprint.ResolveFolder(reference);
                return null;
            }
            catch (BlueprintException)
            {
            }
        }
        if (Core.Model.Worlds.SplitTarget(reference) is { } target) return target.World;
        try
        {
            return World.Resolve(reference.StartsWith("world:", StringComparison.Ordinal) ? reference["world:".Length..] : reference);
        }
        catch (BlueprintException)
        {
            return null;
        }
    }

    static void Backups(ArgValues a, Cli cli)
    {
        var target = a.Str("blueprint")!;
        var bks = WorldOf(target) is { } world ? Core.Model.Worlds.WorldBackups(world) : BackupsFor(Blueprint.ResolveFolder(target));
        cli.Emit(bks.Cast<object?>().ToList(), bks.Count > 0 ? string.Join("\n", bks) : "no backups");
    }

    static void Restore(ArgValues a, Cli cli)
    {
        var target = a.Str("blueprint")!;
        var backup = a.Str("backup");
        if (WorldOf(target) is { } world)
        {
            var res = Core.Model.Worlds.RestoreWorld(world, string.IsNullOrEmpty(backup) ? null : backup, a.Flag("skip_game_check"));
            cli.Emit(res, $"restored {Py.Str(res["to"])} from {PyPath.Name(Py.Str(res["restored"]))} "
                          + $"(the version it replaced is backed up in {Py.Str(res["previous_saved_as"])})"
                          + (Py.Truthy(res.GetValueOrDefault("warning")) ? $"\nwarning: {Py.Str(res["warning"])}" : ""));
            return;
        }
        var folder = Blueprint.ResolveFolder(target);
        var bks = BackupsFor(folder);
        var src = !string.IsNullOrEmpty(backup) ? PyPath.Norm(backup) : bks.Count > 0 ? bks[0] : null;
        if (src is null || !File.Exists(Path.Combine(src, Types.GridFile)))
            throw new BlueprintException($"no backup to restore for {PyPath.Name(folder)}");
        try
        {
            Core.Vrb.Document.Decode(File.ReadAllBytes(Path.Combine(src, Types.GridFile))); // never put back a file we cannot read
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            throw new BlueprintException($"not restored: {PyPath.Join(src, Types.GridFile)} cannot be read ({e.Message})");
        }
        var safety = Blueprint.Open(folder).Backup();
        foreach (var f in new[] { Types.GridFile, ".container-info" })
        {
            var from = Path.Combine(src, f);
            if (!File.Exists(from)) continue;
            var to = Path.Combine(folder, f);
            File.Copy(from, to, overwrite: true); // shutil.copy2: the backup's times come along
            File.SetLastWriteTimeUtc(to, File.GetLastWriteTimeUtc(from));
        }
        cli.Emit(new JsonDict { ["restored"] = src, ["previous_saved_as"] = safety },
            $"restored {PyPath.Name(folder)} from {PyPath.Name(src)} (current version backed up to {PyPath.Name(safety)})");
    }

    static void CatalogCmd(ArgValues a, Cli cli)
    {
        var cat = LoadCatalog(a, cli) ?? throw new BlueprintException("catalog unavailable");
        var term = Py.Lower(a.Str("search") ?? "");
        var rows = new List<(string Name, string Path)>();
        var data = new List<object?>();
        foreach (var b in cat.Blocks.Values)
        {
            var name = cat.BlockName(b.Composite);
            if (term.Length > 0 && !Py.Lower(name).Contains(term, StringComparison.Ordinal)
                                && !Py.Lower(b.Path).Contains(term, StringComparison.Ordinal)) continue;
            data.Add(new JsonDict { ["name"] = name, ["path"] = b.Path, ["composite"] = b.Composite, ["kind"] = cat.KindName(b.Kind) });
            rows.Add((name, b.Path));
        }
        rows.Sort((x, y) => string.CompareOrdinal(x.Name, y.Name) is var c && c != 0 ? c : string.CompareOrdinal(x.Path, y.Path));
        cli.Emit(data, $"{rows.Count} block types (game {Py.Str(cat.GameVersion)})\n"
                       + Tables.Cli(rows.Select(r => Row(r.Name, r.Path)).ToList(), ["name", "path"]));
    }
}
