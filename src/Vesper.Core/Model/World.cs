using System.Globalization;
using System.Text.RegularExpressions;
using Vesper.Core.Game;
using Vesper.Core.Json;
using Vesper.Core.Vrb;

namespace Vesper.Core.Model;

// Ships in Space Engineers 2 world saves (Python: world.py).
//
// A world is a folder (the game calls it a container) in %APPDATA%/SpaceEngineers2/AppData/SaveGames/<folder>/:
//
//   savegame.vrb      EntityBundle of the live world: grids, characters, voxels, encounters. Same format as a
//                     blueprint, so the blueprint model edits the ships in it directly.
//   sessioncomponents.vrb, snapshots.vrb, assetjournal.vrb, modlist.vrb: untouched by edits.
//   Blobs/            streamed-out data, including areas that were far from the player when the game saved. Grids
//                     there are not in savegame.vrb and are not edited (vesper says so when asked for one).
//   .container-info   metadata: DisplayName, SaveGameCreationTimeInTicks (UTC ticks), SaveKind.
//   .autosaves/<n>/   rotating autosave slots (5), each a full save; .backups/<id>/ older copies.
//
// Which version the game loads (MainMenuComponent, LoadMenuScreenViewModel): Continue loads GameOptions.LatestGame with
// GameOptions.LatestBackup (the autosave or backup last saved or loaded; null means the main save). The load menu
// preselects the same version for that world and the newest one (by save time) for any other world. Edits go to that
// version so the next load shows them.
//
// A ship is a main grid plus the grids mechanically attached to it (rotor, hinge and piston heads). Grids docked with
// connectors or locked with landing gear are separate ships.

/// <summary>Is it safe to write a world (Python: <c>game.running.GameCheck</c>, the fields world.py reads).</summary>
public readonly record struct WorldCheck(bool Ok, string Message);

/// <summary>
/// How the model asks whether Space Engineers 2 has a world loaded (Python: <c>check_world_not_loaded</c> and
/// <c>describe_game</c> in game/running.py): <see cref="Game.Running"/> answers; tests stand in.
/// </summary>
public static class GameGuard
{
    public static Func<IReadOnlySet<string>, WorldCheck> CheckWorldNotLoaded { get; set; } = names =>
    {
        var check = Game.Running.CheckWorldNotLoaded(names);
        return new WorldCheck(check.Ok, check.Message);
    };

    public static Func<string> DescribeGame { get; set; } = Game.Running.DescribeGame;
}

public sealed class SaveVersion(string kind, string folder, string? rel, long? ticks)
{
    public const string SaveFile = "savegame.vrb";
    private static readonly DateTime TicksEpoch = new(1, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>"main" | "autosave" | "backup".</summary>
    public string Kind { get; } = kind;
    /// <summary>Holds savegame.vrb.</summary>
    public string Folder { get; } = PyPath.Norm(folder);
    /// <summary>Path below the world folder as the game names it (".autosaves\50"); null for the main save.</summary>
    public string? Rel { get; } = rel;
    /// <summary>SaveGameCreationTimeInTicks (UTC).</summary>
    public long? Ticks { get; } = ticks;

    /// <summary>The save time in local time (Python: <c>saved_at</c>, microseconds like a datetime).</summary>
    public DateTime? SavedAt => Ticks is { } t && t != 0
        ? new DateTime(TicksEpoch.Ticks + t / 10 * 10, DateTimeKind.Utc).ToLocalTime()
        : null;

    public string Label
    {
        get
        {
            var when = SavedAt is { } s ? s.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : "unknown time";
            var what = Kind switch
            {
                "main" => "main save",
                "autosave" => $"autosave {PyPath.Name((Rel ?? "").Replace('\\', '/'))}",
                "backup" => $"game backup {PyPath.Name((Rel ?? "").Replace('\\', '/'))}",
                _ => throw new PyKeyError(Kind),
            };
            return $"{what} from {when}";
        }
    }

    public string File => PyPath.Join(Folder, SaveFile);

    public override string ToString() => Label;
}

/// <summary>What <see cref="World.Load"/> read: the version, why it was picked, the document and the file's
/// (modification time, size) when read.</summary>
public sealed record WorldLoad(SaveVersion Version, string Why, Document Doc, (long Mtime, long Size) Stat);

public sealed class World
{
    public const string SaveFile = SaveVersion.SaveFile;
    public const string InfoFile = ".container-info";
    public const string Autosaves = ".autosaves";
    public const string GameBackups = ".backups";

    public World(string folder)
    {
        Folder = PyPath.Norm(folder);
        Info = Worlds.ReadInfo(Folder);
    }

    public string Folder { get; }
    public object? Info { get; }

    public string Name => PyPath.Name(Folder);

    public string DisplayName => Worlds.Meta(Info) is { } m && Py.Get(m, "DisplayName") is { } d && Py.Truthy(d) ? Py.Str(d) : Name;

    /// <summary>Names the game uses for this world in its log: folder (container id) and display name.</summary>
    public IReadOnlySet<string> Names => new HashSet<string>(StringComparer.Ordinal) { Name, DisplayName };

    public List<SaveVersion> Versions()
    {
        var result = new List<SaveVersion>();
        if (Blueprint.Exists(Path.Combine(Folder, SaveFile)))
            result.Add(new SaveVersion("main", Folder, null, Worlds.Ticks(Info)));
        foreach (var (kind, sub) in (ReadOnlySpan<(string, string)>)[("autosave", Autosaves), ("backup", GameBackups)])
        {
            var root = PyPath.Join(Folder, sub);
            if (!Directory.Exists(root)) continue;
            foreach (var d in PyPath.SortedEntries(root))
            {
                if (Blueprint.Exists(Path.Combine(d, SaveFile)))
                    result.Add(new SaveVersion(kind, d, $"{sub}\\{PyPath.Name(d)}", Worlds.Ticks(Worlds.ReadInfo(d))));
            }
        }
        return result;
    }

    /// <summary>The version Continue / the load menu will pick, and why.</summary>
    public (SaveVersion Version, string Why) VersionToLoad()
    {
        var versions = Versions();
        if (versions.Count == 0) throw new BlueprintException($"world {PyJson.ReprString(Name)} has no {SaveFile}");
        var opts = Worlds.GameOptions();
        var latestGame = Py.Get(opts, "LatestGame");
        var latestName = Py.Get(Py.Truthy(latestGame) ? latestGame : new JsonDict(), "Name");
        var latest = Py.Truthy(latestName) ? Py.Str(latestName) : "";
        if (Py.Lower(latest) == Py.Lower(Name))
        {
            var backup = Py.Truthy(Py.Get(opts, "LatestBackup")) ? Py.Get(opts, "LatestBackup") : new JsonDict();
            var bid = backup is JsonDict bd ? bd.GetValueOrDefault("Id") : null;
            if (Py.Truthy(bid))
            {
                var hit = versions.FirstOrDefault(v => !string.IsNullOrEmpty(v.Rel) && Norm(v.Rel) == Norm(Py.AsStr(bid)));
                if (hit is not null) return (hit, "Continue loads it: the game last saved or loaded this version");
            }
            var main = versions.FirstOrDefault(v => v.Kind == "main");
            if (main is not null) return (main, "Continue loads it: the game last saved the main save");
        }
        var newest = versions[0];
        foreach (var v in versions)
            if (Key(v).CompareTo(Key(newest)) > 0) newest = v;
        return (newest, "it is the newest version, which the load menu preselects");

        static (long, bool) Key(SaveVersion v) => (v.Ticks ?? 0, v.Kind == "main");
        static string Norm(string rel) => Py.Lower(rel.Replace('\\', '/').Trim('/'));
    }

    public static World Resolve(string reference)
    {
        if (Directory.Exists(reference) && Blueprint.Exists(Path.Combine(reference, SaveFile))) return new World(reference);
        var root = PyPath.Norm(Paths.SavesDir());
        var cand = PyPath.Join(root, reference);
        if (Blueprint.Exists(Path.Combine(cand, SaveFile))) return new World(cand);
        var worlds = Directory.Exists(root) ? PyPath.SortedEntries(root).Select(d => new World(d)).ToList() : [];
        worlds = worlds.Where(w => Blueprint.Exists(Path.Combine(w.Folder, SaveFile))).ToList();
        var low = Py.Lower(reference);
        var hits = worlds.Where(w => low == Py.Lower(w.Name) || low == Py.Lower(w.DisplayName)).ToList();
        if (hits.Count == 0) hits = worlds.Where(w => Py.Lower(w.Name).Contains(low) || Py.Lower(w.DisplayName).Contains(low)).ToList();
        if (hits.Count == 1) return hits[0];
        if (hits.Count > 1)
            throw new BlueprintException($"world {PyJson.ReprString(reference)} is ambiguous: {Py.Repr(hits.Select(w => w.Name).ToList())}");
        throw new BlueprintException($"world {PyJson.ReprString(reference)} not found in {root}; worlds: {Py.Repr(worlds.Select(w => w.Name).ToList())}");
    }

    /// <summary>Reads the version to edit (or <paramref name="version"/>).</summary>
    public WorldLoad Load(SaveVersion? version = null)
    {
        var (v, why) = version is not null ? (version, "requested") : VersionToLoad();
        var stat = Worlds.Stat(v.File);
        var doc = Document.Load(v.File);
        if (!doc.RootTypeName.EndsWith("EntityBundle", StringComparison.Ordinal))
            throw new BlueprintException($"{v.File} is not an entity bundle ({doc.RootTypeName})");
        return new WorldLoad(v, why, doc, stat);
    }

    public override string ToString() => $"<World {Name}>";
}

public sealed class Ship(string name, IReadOnlyList<int> grids, long entity, int blocks, int controllers, int groups, long? owner)
{
    public string Name { get; } = name;
    /// <summary>Root builder indices, main grid first.</summary>
    public IReadOnlyList<int> Grids { get; } = grids;
    /// <summary>Entity id of the main grid (the game renumbers on every save).</summary>
    public long Entity { get; } = entity;
    public int Blocks { get; } = blocks;
    public int Controllers { get; } = controllers;
    public int Groups { get; } = groups;
    public long? Owner { get; } = owner;

    public string Ref => $"{Name}#{Entity}";

    /// <summary>Player identities are large hashes; NPC factions use small reserved ids (1, 2 in the game's own worlds).</summary>
    public bool Npc => Owner is { } o && Math.Abs((decimal)o) < 1 << 16;

    public JsonDict ToDict() => new()
    {
        ["name"] = Name, ["ref"] = Ref, ["grids"] = (long)Grids.Count, ["blocks"] = (long)Blocks,
        ["controllers"] = (long)Controllers, ["groups"] = (long)Groups, ["owner"] = Owner, ["npc"] = Npc,
    };
}

/// <summary>One ship inside a world save, edited in the save the game will load next.</summary>
public sealed class WorldShip : Blueprint
{
    public override string Kind => "ship";
    public override bool TitleNamesRoot => false;

    public WorldShip(World world, SaveVersion version, string why, Document doc, Catalog? catalog, Ship ship, (long, long) stat)
        : base(version.Folder, doc, null, catalog, scope: ship.Grids)
    {
        World = world;
        Version = version;
        VersionReason = why;
        Ship = ship;
        _stat = stat;
    }

    public World World { get; }
    public SaveVersion Version { get; }
    public string VersionReason { get; }
    public Ship Ship { get; }
    /// <summary>Write even if the game seems to have the world loaded (only when the player confirms it is closed).</summary>
    public bool SkipGameCheck { get; set; }
    private (long, long) _stat;

    public override string Name => Grids.Count > 0 ? Grids[0].Name : Ship.Name;

    public string GameStatus() => GameGuard.DescribeGame();

    private void CheckWritable()
    {
        if (!SkipGameCheck)
        {
            var chk = GameGuard.CheckWorldNotLoaded(World.Names);
            if (!chk.Ok) throw new BlueprintException($"not saved: {chk.Message}");
        }
        SaveVersion? v;
        try
        {
            v = World.VersionToLoad().Version;
        }
        catch (BlueprintException)
        {
            v = null;
        }
        var st = Worlds.Stat(Version.File);
        if (st != _stat || v is null || !PyPath.Same(v.Folder, Version.Folder))
            throw new BlueprintException("not saved: the game saved this world after vesper read it; run the command again");
    }

    public override string Backup() => Worlds.BackupSave(World, Version.Rel, $"before editing {Name}");

    public override JsonDict Save(string? @out = null, bool backup = true, string? newName = null)
    {
        if (@out is not null) throw new BlueprintException("--out writes a new blueprint; it does not apply to a ship in a world");
        var result = new JsonDict();
        var pruned = Grids.SelectMany(g => g.PruneEmptyGroups()).ToList();
        if (pruned.Count > 0) result["pruned_empty_groups"] = pruned.Cast<object?>().ToList();
        RefreshTiles();
        var data = Doc.Encode();
        Document.Decode(data); // never write something we cannot read back
        CheckWritable();
        if (backup) result["backup"] = Backup();
        var target = Version.File;
        var tmp = PyPath.Join(PyPath.Parent(target), SaveFile + ".vesper-tmp");
        File.WriteAllBytes(tmp, data);
        File.Move(tmp, target, overwrite: true);
        _stat = Worlds.Stat(target);
        result["path"] = target;
        result["version"] = Version.Label;
        return result;
    }

    private const string SaveFile = SaveVersion.SaveFile;
}

/// <summary>world.py's functions: listing worlds, ship discovery, backups and restore, and opening targets
/// ("&lt;blueprint&gt;" or "&lt;world&gt;/&lt;ship&gt;").</summary>
public static class Worlds
{
    public const string Manifest = "vesper-backup.json";
    /// <summary>Vesper backups kept per world.</summary>
    public const int BackupKeep = 20;
    /// <summary>Mechanical blocks whose ConnectedEntity joins two separate ships rather than parts of one.</summary>
    public static readonly IReadOnlySet<string> DockingLinks = new HashSet<string> { "ConnectorObjectBuilder", "MagneticBlockObjectBuilder" };

    internal static object? ReadInfo(string folder)
    {
        try
        {
            return PyJson.Loads(PyPath.ReadText(Path.Combine(folder, World.InfoFile), sig: true));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PyValueError or FormatException)
        {
            return null;
        }
    }

    /// <summary><c>info["$Value"]["Meta"] or {}</c>, {} on a missing key or a non-dict.</summary>
    internal static object? Meta(object? info)
    {
        try
        {
            var m = Py.Item(Py.Item(info, "$Value"), "Meta");
            return Py.Truthy(m) ? m : new JsonDict();
        }
        catch (Exception e) when (e is PyKeyError or PyTypeError)
        {
            return new JsonDict();
        }
    }

    internal static long? Ticks(object? info) => Py.AsLong(Py.Get(Meta(info), "SaveGameCreationTimeInTicks"));

    /// <summary>(modification time, size) of a file, to notice the game saving it after vesper read it.</summary>
    internal static (long, long) Stat(string file)
    {
        var fi = new FileInfo(file);
        if (!fi.Exists) throw new FileNotFoundException($"[WinError 2] The system cannot find the file specified: '{file}'", file);
        return (fi.LastWriteTimeUtc.Ticks, fi.Length);
    }

    /// <summary>The game's options ($Value of AppData/EngineOptions/GameOptions), {} when unreadable.</summary>
    public static object? GameOptions()
    {
        try
        {
            return Py.Item(PyJson.Loads(PyPath.ReadText(Path.Combine(Paths.DataDir(), "AppData", "EngineOptions", "GameOptions"), sig: true)), "$Value");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PyValueError or FormatException
                                      or PyKeyError or PyTypeError)
        {
            return new JsonDict();
        }
    }

    /// <summary>name, folder, path, loads, saved_at of every world (Python: <c>list_worlds</c>).</summary>
    public static List<JsonDict> ListWorlds(string? folder = null)
    {
        var root = PyPath.Norm(folder ?? Paths.SavesDir());
        var result = new List<JsonDict>();
        if (!Directory.Exists(root)) return result;
        foreach (var d in PyPath.SortedEntries(root))
        {
            if (!Blueprint.Exists(Path.Combine(d, World.SaveFile))) continue;
            var w = new World(d);
            var entry = new JsonDict { ["name"] = w.DisplayName, ["folder"] = PyPath.Name(d), ["path"] = d };
            try
            {
                var (v, _) = w.VersionToLoad();
                entry["loads"] = v.Label;
                entry["saved_at"] = v.SavedAt is { } s ? s.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : null;
            }
            catch (BlueprintException e)
            {
                entry["loads"] = e.Message;
            }
            result.Add(entry);
        }
        return result;
    }

    // ---------------------------------------------------------------------------------------------
    // ships
    // ---------------------------------------------------------------------------------------------

    /// <summary>Groups the bundle's grids into ships (mechanical attachments join grids; docking does not).</summary>
    public static List<Ship> FindShips(Blueprint bp)
    {
        var grids = bp.AllGrids();
        var parent = grids.ToDictionary(g => g.RootIndex, g => g.RootIndex);

        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }
            return x;
        }

        foreach (var b in bp.AllBlocks())
        {
            foreach (var (name, ob) in bp.ComponentsOf(b.Builder))
            {
                var ce = !DockingLinks.Contains(name) ? ob.Get("ConnectedEntity") : null;
                if (ce is not Name n) continue;
                var other = bp.BlockForEntity(n.Value);
                var og = other is not null ? other.Grid : bp.GridByEntity(n.Value);
                if (og is not null) parent[Find(b.Grid.RootIndex)] = Find(og.RootIndex);
            }
        }

        var members = new Dictionary<int, List<Grid>>();
        var order = new List<int>();
        foreach (var g in grids)
        {
            int root = Find(g.RootIndex);
            if (!members.TryGetValue(root, out var l))
            {
                members[root] = l = [];
                order.Add(root);
            }
            l.Add(g);
        }
        var ships = new List<Ship>();
        foreach (var root in order)
        {
            var info = new List<(Grid Grid, int Blocks, int Ctrls, bool Cockpit)>();
            foreach (var g in members[root])
            {
                var blocks = g.Blocks;
                var ctrls = blocks.Where(b => b.Component("BlockToolbarServerObjectBuilder") is not null).ToList();
                bool cockpit = ctrls.Any(b => b.Component("CockpitObjectBuilder") is not null);
                info.Add((g, blocks.Count, ctrls.Count, cockpit));
            }
            // cockpit grid first, then the largest
            info = info.OrderBy(t => t.Cockpit ? 0 : 1).ThenBy(t => -t.Blocks).ThenBy(t => t.Grid.RootIndex).ToList();
            var main = info[0].Grid;
            var own = main.Component("OwnershipObjectBuilder");
            var ownerOb = own?.Get("Owner");
            long? owner = ownerOb is IDictionary<string, object?> od ? Py.AsLong(Py.Truthy(od) ? od.Get("_id") : null) : null;
            ships.Add(new Ship(main.Name, info.Select(t => t.Grid.RootIndex).ToList(), main.Entity, info.Sum(t => t.Blocks),
                info.Sum(t => t.Ctrls), info.Sum(t => t.Grid.AllGroups().Count), owner));
        }
        ships.Sort((a, b) => a.Grids[0].CompareTo(b.Grids[0]));
        return ships;
    }

    /// <summary>Blob files (streamed-out areas) holding a grid with this name.</summary>
    public static List<string> OffloadedGrids(string worldFolder, string name)
    {
        var hits = new List<string>();
        var blobs = Path.Combine(worldFolder, "Blobs");
        if (!Directory.Exists(blobs)) return hits;
        var needle = Py.Lower(name);
        foreach (var f in Directory.EnumerateFileSystemEntries(blobs))
        {
            byte[] data;
            try
            {
                data = File.ReadAllBytes(f);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            if (!Archive.IsArchive(data)) continue;
            Document doc;
            try
            {
                doc = Document.Decode(data);
            }
            catch (Exception)
            {
                continue; // unknown blob kinds
            }
            if (!doc.RootTypeName.EndsWith("EntityBundle", StringComparison.Ordinal) || doc.Root is not Obj root) continue;
            long roots = Py.Truthy(root.Get("Roots")) ? Py.Int(root.Get("Roots")) : 0;
            var builders = root.Get("Builders") as List<object?> ?? [];
            for (int i = 0; i < roots; i++)
            {
                if (builders[i] is not Obj b) continue;
                foreach (var (cname, ob) in Types.Components(doc.Model, b))
                {
                    if (cname != "CubeGridObjectBuilder") continue;
                    var dn = ob.Get("DisplayName");
                    var raw = Py.Truthy(dn) ? Py.Get(dn, "RawText") : null;
                    if (Py.Lower(Py.Truthy(raw) ? Py.Str(raw) : "") == needle) hits.Add(Path.GetFileName(f));
                }
            }
        }
        return hits;
    }

    // ---------------------------------------------------------------------------------------------
    // backups
    // ---------------------------------------------------------------------------------------------

    /// <summary>A save version as a manifest names it: null (the main save), or one folder in .autosaves or .backups
    /// (".autosaves\\50"). Nothing rooted, no "..", nothing deeper.</summary>
    internal static bool IsVersionRel(string? rel)
    {
        if (rel is null) return true;
        var parts = rel.Replace('/', '\\').Split('\\');
        return parts.Length == 2 && parts[0] is World.Autosaves or World.GameBackups
               && parts[1].Length > 0 && parts[1] is not ("." or "..") && parts[1].IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
    }

    /// <summary><paramref name="path"/> is in <paramref name="folder"/> (resolved, case folded on Windows).</summary>
    static bool Inside(string folder, string path)
    {
        var root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(path).StartsWith(root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private static string VersionFile(World world, string? rel) =>
        PyPath.Join(!string.IsNullOrEmpty(rel) ? PyPath.Join(world.Folder, rel.Replace('\\', '/')) : world.Folder, World.SaveFile);

    /// <summary>Copies one version's savegame.vrb to VesperBackups/Worlds/&lt;world&gt;-&lt;stamp&gt;/ (keeps the newest
    /// <see cref="BackupKeep"/>).</summary>
    public static string BackupSave(World world, string? rel, string note)
    {
        var src = VersionFile(world, rel);
        var destRoot = PyPath.Join(Paths.DataDir(), "VesperBackups", "Worlds");
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var dest = PyPath.Join(destRoot, $"{world.Name}-{stamp}");
        int n = 1;
        while (Blueprint.Exists(dest))
        {
            n++;
            dest = PyPath.Join(destRoot, $"{world.Name}-{stamp}-{n}");
        }
        Directory.CreateDirectory(dest);
        File.Copy(src, Path.Combine(dest, World.SaveFile));
        var manifest = new JsonDict
        {
            ["world"] = world.Name, ["world_path"] = world.Folder, ["version"] = rel, ["file"] = src, ["note"] = note,
            ["created"] = Py.IsoNow(),
        };
        PyPath.WriteText(Path.Combine(dest, Manifest), PyJson.Dumps(manifest, indent: 2));
        foreach (var d in WorldBackups(world).Skip(BackupKeep)) PyPath.RmTree(d);
        return dest;
    }

    /// <summary>Vesper backups of a world, newest first.</summary>
    public static List<string> WorldBackups(World world) =>
        Blueprint.BackupFolders(PyPath.Join(Paths.DataDir(), "VesperBackups", "Worlds"), world.Name, Manifest);

    /// <summary>Puts a vesper backup (the latest by default) back over the save version it came from. Returns
    /// restored, to, previous_saved_as and maybe warning. The backup (any folder, with --backup) is trusted only as
    /// far as it checks out: its manifest must name this world and one of its save versions, and its savegame.vrb
    /// must decode, before anything is replaced.</summary>
    public static JsonDict RestoreWorld(World world, string? backup = null, bool skipGameCheck = false)
    {
        var bks = WorldBackups(world);
        var src = backup is not null ? PyPath.Norm(backup) : bks.Count > 0 ? bks[0] : null;
        if (src is null || !Blueprint.Exists(Path.Combine(src, World.SaveFile)))
            throw new BlueprintException($"no vesper backup to restore for world {PyJson.ReprString(world.Name)}");
        var manifest = PyJson.Loads(PyPath.ReadText(Path.Combine(src, Manifest)));
        var of = Py.Get(manifest, "world") is string w ? w : null;
        if (of is null || !string.Equals(of, world.Name, StringComparison.OrdinalIgnoreCase))
            throw new BlueprintException($"not restored: {src} is a backup of " +
                                         $"{(of is null ? "no named world" : $"world {PyJson.ReprString(of)}")}, not of {PyJson.ReprString(world.Name)}");
        var relValue = Py.Get(manifest, "version");
        var rel = relValue is null ? null : Py.AsStr(relValue);
        if (!IsVersionRel(rel))
            throw new BlueprintException($"not restored: the backup's save version {PyJson.ReprString(rel ?? "")} is not one " +
                                         $"of a world's ({World.Autosaves}\\<n> or {World.GameBackups}\\<id>)");
        var target = VersionFile(world, rel);
        if (!Inside(world.Folder, target))
            throw new BlueprintException($"not restored: the backup points outside world {PyJson.ReprString(world.Name)}");
        if (!Blueprint.Exists(target))
            throw new BlueprintException($"the save version this backup came from no longer exists ({PyPath.Parent(target)}; autosave " +
                                         $"slots rotate); the backed up file is {PyPath.Join(src, World.SaveFile)}");
        var data = File.ReadAllBytes(Path.Combine(src, World.SaveFile));
        try
        {
            Document.Decode(data); // never write a save we cannot read back
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            throw new BlueprintException($"not restored: {PyPath.Join(src, World.SaveFile)} cannot be read ({e.Message})");
        }
        if (!skipGameCheck)
        {
            var chk = GameGuard.CheckWorldNotLoaded(world.Names);
            if (!chk.Ok) throw new BlueprintException($"not restored: {chk.Message}");
        }
        var safety = BackupSave(world, rel, $"before restoring {PyPath.Name(src)}");
        var tmp = PyPath.Join(PyPath.Parent(target), World.SaveFile + ".vesper-tmp");
        File.WriteAllBytes(tmp, data); // the bytes that were checked, not the file again
        File.Move(tmp, target, overwrite: true);
        var res = new JsonDict { ["restored"] = src, ["to"] = target, ["previous_saved_as"] = safety };
        var (v, why) = world.VersionToLoad();
        if (!PyPath.Same(v.File, target))
            res["warning"] = $"the game will load the {v.Label} instead ({why}); load the restored version from the " +
                             "load menu's version list";
        return res;
    }

    // ---------------------------------------------------------------------------------------------
    // targets: "<blueprint>" or "<world>/<ship>"
    // ---------------------------------------------------------------------------------------------

    public sealed record ShipsResult(SaveVersion Version, string Why, Document Doc, (long, long) Stat, List<Ship> Ships);

    /// <summary>Reads a world's save and finds its ships (Python: <c>world_ships</c>).</summary>
    public static ShipsResult WorldShips(World world, Catalog? catalog = null, SaveVersion? version = null)
    {
        var load = world.Load(version);
        var bp = new Blueprint(load.Version.Folder, load.Doc, null, catalog);
        return new ShipsResult(load.Version, load.Why, load.Doc, load.Stat, FindShips(bp));
    }

    public static Ship MatchShip(IReadOnlyList<Ship> ships, string query)
    {
        var q = Py.Strip(query);
        string name = q, ent = "";
        if (q.Contains('#'))
        {
            int at = q.LastIndexOf('#');
            (name, ent) = (q[..at], q[(at + 1)..]);
        }
        if (ent.Length > 0 && ent.All(char.IsDigit))
        {
            long id = Py.ParseInt(ent);
            var hit = ships.Where(s => s.Entity == id).ToList();
            if (hit.Count > 0) return hit[0];
            throw new BlueprintException($"no ship {PyJson.ReprString(q)} (ship ids change whenever the game saves; see `vesper ships`)");
        }
        var low = Py.Lower(name);
        var hits = ships.Where(s => Py.Lower(s.Name) == low).ToList();
        if (hits.Count == 0) hits = ships.Where(s => Py.Lower(s.Name).Contains(low)).ToList();
        if (hits.Count > 1)
        {
            // fragments and debris share the name
            var withControllers = hits.Where(s => s.Controllers > 0).ToList();
            if (withControllers.Count > 0) hits = withControllers;
        }
        if (hits.Count > 1)
        {
            var players = hits.Where(s => !s.Npc).ToList();
            if (players.Count > 0) hits = players;
        }
        if (hits.Count == 1) return hits[0];
        if (hits.Count > 0)
            throw new BlueprintException($"ship {PyJson.ReprString(query)} is ambiguous: " + string.Join(", ",
                hits.Take(10).Select(s => $"{s.Ref} ({s.Blocks} blocks, {s.Controllers} controllers)")));
        throw new BlueprintException($"no ship named {PyJson.ReprString(query)} in the loaded part of the world");
    }

    public static WorldShip OpenShip(World world, string query, Catalog? catalog = null)
    {
        var r = WorldShips(world, catalog);
        Ship ship;
        try
        {
            ship = MatchShip(r.Ships, query);
        }
        catch (BlueprintException e) when (e.Message.Contains("no ship named"))
        {
            if (OffloadedGrids(r.Version.Folder, query).Count > 0)
                throw new BlueprintException(
                    $"{PyJson.ReprString(query)} is in a part of the world that was streamed out when the game saved (it was far " +
                    "from you). Load the world, go near the ship, save, exit to the main menu and retry");
            var mine = r.Ships.Where(s => s.Controllers > 0 && !s.Npc).Select(s => s.Name).Distinct();
            throw new BlueprintException($"{e.Message}; your ships with controllers: {Py.Repr(Py.Sorted(mine))}");
        }
        return new WorldShip(world, r.Version, r.Why, r.Doc, catalog, ship, r.Stat);
    }

    private static readonly Regex Separators = new(@"[/\\]");

    /// <summary><c>"&lt;world&gt;/&lt;ship&gt;"</c> (or <c>world:&lt;world&gt;/&lt;ship&gt;</c>) -> (World, ship query);
    /// null if no world matches.</summary>
    public static (World World, string Ship)? SplitTarget(string reference)
    {
        bool isExplicit = reference.StartsWith("world:", StringComparison.Ordinal);
        var body = isExplicit ? reference["world:".Length..] : reference;
        var seps = Separators.Matches(body).Select(m => m.Index).ToList();
        for (int k = seps.Count - 1; k >= 0; k--) // longest world part first (paths contain separators)
        {
            int i = seps[k];
            string wpart = body[..i], ship = body[(i + 1)..];
            if (Py.Strip(ship).Length == 0) continue;
            try
            {
                return (World.Resolve(wpart), ship);
            }
            catch (BlueprintException)
            {
            }
        }
        if (isExplicit) throw new BlueprintException($"{PyJson.ReprString(reference)}: expected world:<world>/<ship>");
        return null;
    }

    /// <summary>A blueprint (name, folder, path) or a ship in a world (<c>&lt;world&gt;/&lt;ship&gt;</c>).</summary>
    public static Blueprint OpenTarget(string reference, Catalog? catalog = null)
    {
        if (!reference.StartsWith("world:", StringComparison.Ordinal))
        {
            try
            {
                Blueprint.ResolveFolder(reference);
            }
            catch (BlueprintException)
            {
                var t = SplitTarget(reference);
                if (t is null) throw;
                return OpenShip(t.Value.World, t.Value.Ship, catalog);
            }
            return Blueprint.Open(reference, catalog);
        }
        var target = SplitTarget(reference)!.Value;
        return OpenShip(target.World, target.Ship, catalog);
    }
}
