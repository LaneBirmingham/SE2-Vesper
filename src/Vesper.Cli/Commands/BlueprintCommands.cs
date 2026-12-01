using Vesper.Cli.Args;

namespace Vesper.Cli.Commands;

/// <summary>
/// The blueprint and world-save commands (Python: the cmd_* functions at the top of cli.py). Their command lines are
/// complete here, flag for flag, so help, parse errors and the order of commands already match the Python; the
/// handlers wait for the blueprint layer (blueprint.py, world.py, spec.py, catalog.py in Vesper.Core).
///
/// Wiring one is mechanical: replace its <c>NotWired</c> handler with the port of the Python function of the same
/// name, using <see cref="Cli.Emit"/> (Python's <c>out.emit</c>), <see cref="Tables.Cli"/> (<c>_table</c>),
/// <see cref="Py"/> for the formatting, and <see cref="Cli.RegisterError{T}"/> once for BlueprintError so it prints
/// as <c>error: ...</c>. Read the target with <c>a.Str("blueprint")</c>; edit flags are in <see cref="EditArgs"/>.
/// </summary>
internal static class BlueprintCommands
{
    static CommandFn NotWired(string name) => (_, _) =>
        throw new SystemExitError($"error: `vesper {name}` is not in this build of the C# vesper yet (the blueprint layer is being ported)");

    /// <summary>blueprints, worlds, ships.</summary>
    public static void RegisterListing(SubParsers sub)
    {
        Cli.Command(sub, "blueprints", NotWired("blueprints"), "list local blueprints", target: false);
        Cli.Command(sub, "worlds", NotWired("worlds"), "list world saves and which version the game loads next", target: false);
        var sp = Cli.Command(sub, "ships", NotWired("ships"), "list ships in a world save (targets for the other commands)", target: false);
        sp.Add("world", help: "world folder or name, or a path");
        sp.Add("--all", kind: ArgKind.StoreTrue, help: "include NPC grids, debris and grids without toolbars");
    }

    /// <summary>info, blocks, actions, groups, validate, suggest.</summary>
    public static void RegisterReading(SubParsers sub)
    {
        Cli.Command(sub, "info", NotWired("info"), "overview: grids, block families, thrusters, groups, toolbars");
        var sp = Cli.Command(sub, "blocks", NotWired("blocks"), "list blocks (terminal blocks unless a selector or --all is given)");
        sp.Add("selector", nargs: Nargs.Optional, help: "block selector");
        sp.Add("--all", kind: ArgKind.StoreTrue, help: "include armor and decoration blocks");
        sp = Cli.Command(sub, "actions", NotWired("actions"), "toolbar actions available for blocks or a group");
        sp.Add("selector", nargs: Nargs.Optional, @default: "terminal", help: "block selector");
        sp.Add("--group", help: "group path instead of a selector");
        Cli.Command(sub, "groups", NotWired("groups"), "list block groups");
        Cli.Command(sub, "validate", NotWired("validate"), "check groups and toolbar references");
        sp = Cli.Command(sub, "suggest", NotWired("suggest"), "propose a setup spec (groups + main cockpit toolbar) to review and apply");
        sp.Add("--grid", help: "grid to set up (default: the main cockpit's grid)");
        sp.Add("--include-grouped", kind: ArgKind.StoreTrue, help: "also regroup blocks that are already grouped");
        sp.Add("--no-notes", kind: ArgKind.StoreTrue, help: "omit explanatory notes");
        sp.Add("-o", "--output", help: "write the spec to a file");
    }

    /// <summary>apply, group, toolbar, rename, rename-grid, rename-blueprint.</summary>
    public static void RegisterEditing(SubParsers sub)
    {
        var sp = Cli.Command(sub, "apply", NotWired("apply"), "apply a JSON setup spec (see `vesper spec-help`)");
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
            sp.SetDefault("fn", NotWired($"group {name}"));
            sp.Add("blueprint", metavar: "target");
            sp.Add("path", help: "group path: Name or Parent/Child");
            sp.Add("selector", help: "block selector");
            sp.Add("--grid", help: "grid holding the group (default: main grid)");
            EditArgs(sp);
        }
        sp = gsub.Add("delete", "delete a group (blocks become ungrouped)");
        sp.SetDefault("fn", NotWired("group delete"));
        sp.Add("blueprint", metavar: "target");
        sp.Add("path");
        sp.Add("--grid");
        EditArgs(sp);
        sp = gsub.Add("rename", "rename a group (toolbar tiles follow)");
        sp.SetDefault("fn", NotWired("group rename"));
        sp.Add("blueprint", metavar: "target");
        sp.Add("path");
        sp.Add("new_name");
        sp.Add("--grid");
        EditArgs(sp);

        var tsub = sub.Add("toolbar", "show or edit controller toolbars (cockpits, seats, button panels)").AddSubparsers("toolbar_cmd", "ACTION");
        sp = tsub.Add("show", "show toolbar tiles");
        sp.SetDefault("fn", NotWired("toolbar show"));
        sp.Add("blueprint", metavar: "target");
        sp.Add("--controller", @default: "main", help: "main (default), all, a block ref or selector");
        sp.Add("--page", type: ArgType.Int, help: "show this page (with empty slots)");
        sp.Add("--empty", kind: ArgKind.StoreTrue, help: "include empty slots");
        sp = tsub.Add("set", "put an action in a slot", epilog: Cli.Epilog, raw: true);
        sp.SetDefault("fn", NotWired("toolbar set"));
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
        sp.SetDefault("fn", NotWired("toolbar clear"));
        sp.Add("blueprint", metavar: "target");
        sp.Add("slots", nargs: Nargs.ZeroOrMore, help: "PAGE.SLOT ...");
        sp.Add("--page", kind: ArgKind.Append, type: ArgType.Int, help: "clear a whole page (repeatable)");
        sp.Add("--controller", @default: "main");
        EditArgs(sp);

        sp = Cli.Command(sub, "rename", NotWired("rename"), "rename blocks ({n}, {name}, {type}, {thrust}, {facing} placeholders)");
        EditArgs(sp);
        sp.Add("selector");
        sp.Add("new_name");
        sp = Cli.Command(sub, "rename-grid", NotWired("rename-grid"), "rename a grid (grid 0 also renames the blueprint: the game names " +
                                                                      "the pasted ship after the blueprint)");
        EditArgs(sp);
        sp.Add("grid", help: "grid index or name ('main' for the main grid)");
        sp.Add("new_name");
        sp = Cli.Command(sub, "rename-blueprint", NotWired("rename-blueprint"), "rename the blueprint (its title and the pasted ship's name)");
        EditArgs(sp);
        sp.Add("new_name");
    }

    /// <summary>backups, restore, catalog, spec-help.</summary>
    public static void RegisterFiles(SubParsers sub)
    {
        Cli.Command(sub, "backups", NotWired("backups"), "list backups of a blueprint or a world");
        var sp = Cli.Command(sub, "restore", NotWired("restore"), "restore a blueprint or world save from its latest (or a given) vesper backup");
        sp.Add("backup", nargs: Nargs.Optional, help: "backup folder (default: latest)");
        sp.Add("--skip-game-check", kind: ArgKind.StoreTrue, help: ArgParser.Suppress);
        sp = Cli.Command(sub, "catalog", NotWired("catalog"), "list or search block types", target: false);
        sp.Add("search", nargs: Nargs.Optional);
        sp.Add("--rebuild", kind: ArgKind.StoreTrue, help: "rebuild from game files");
        Cli.Command(sub, "spec-help", NotWired("spec-help"), "spec format", target: false);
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
}
