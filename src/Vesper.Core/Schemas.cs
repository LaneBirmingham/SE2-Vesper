using Vesper.Core.Json;
using Vesper.Core.Vrb;

namespace Vesper.Core;

/// <summary>
/// Schema library: type layouts harvested from real game archives (Python: se2_vesper/schemas.py).
///
/// A VR3B archive only contains schemas for the types it actually serialized. When an edit introduces a type that
/// the blueprint never used (say, its first group toolbar tile), the schema is imported from this library, which
/// holds layouts written by the game itself:
///
/// 1. <c>schema_library.typetable</c> shipped with Vesper (an embedded resource)
/// 2. archives found locally (saves and blueprints), newest game version first
/// </summary>
public sealed class SchemaLibrary(IReadOnlyList<(string Source, TypeModel Model)> models)
{
    public static readonly string[] Relevant =
        ["Toolbar", "GridGroup", "CubeGridGroups", "DetailModel", "ToolAction", "BlockTool", "Localization"];

    private const string ShippedResource = "Vesper.Core.schema_library.typetable";

    /// <summary>(source description, model), most preferred first.</summary>
    public IReadOnlyList<(string Source, TypeModel Model)> Models { get; } = models;

    public (TypeModel Model, int Index)? Find(string displayName)
    {
        foreach (var (_, m) in Models)
        {
            var idx = m.FindSchema(displayName);
            if (idx is not null) return (m, idx.Value);
        }
        return null;
    }

    /// <summary>Schema index of <paramref name="displayName"/> in <paramref name="target"/>, importing it (and
    /// dependencies) when missing.</summary>
    public int Ensure(TypeModel target, string displayName)
    {
        var idx = target.FindSchema(displayName);
        if (idx is not null) return idx.Value;
        var hit = Find(displayName) ?? throw new KeyNotFoundException(
            $"no schema for {displayName} in the blueprint or the schema library; " +
            "save a world in-game that uses it, or regenerate the library");
        return target.ImportSchema(hit.Model, hit.Index);
    }

    /// <summary>The type table shipped with Vesper (a fresh copy: imports never change it, but callers may).</summary>
    public static TypeModel Shipped()
    {
        using var s = typeof(SchemaLibrary).Assembly.GetManifestResourceStream(ShippedResource)
            ?? throw new InvalidOperationException($"missing embedded resource {ShippedResource}");
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return TypeModel.Parse(ms.ToArray());
    }

    private static readonly object CacheLock = new();
    private static (string Key, SchemaLibrary Library)? _cache;

    /// <summary>The shipped table, then the newest archives under <paramref name="localRoots"/> (Python:
    /// <c>default_library</c>, which passes the saves and the blueprints folder). Cached for the last set of roots.</summary>
    public static SchemaLibrary Default(IEnumerable<string>? localRoots = null)
    {
        var roots = localRoots?.ToList() ?? [];
        string key = string.Join('\n', roots);
        lock (CacheLock)
        {
            if (_cache is { } c && c.Key == key) return c.Library;
            var models = new List<(string, TypeModel)> { ("shipped", Shipped()) };
            models.AddRange(HarvestLocal(roots));
            var lib = new SchemaLibrary(models);
            _cache = (key, lib);
            return lib;
        }
    }

    /// <summary>Forgets the cached <see cref="Default"/> library (tests, or after the game saved something new).</summary>
    public static void ClearCache()
    {
        lock (CacheLock) _cache = null;
    }

    /// <summary>"2.4.0.77" as a comparable key; anything unreadable sorts first (Python: <c>_version_key</c>).</summary>
    public static int[] VersionKey(string? v)
    {
        try
        {
            return (v ?? "0").Split('.').Select(x => int.Parse(x.Trim(), System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        }
        catch (Exception e) when (e is FormatException or OverflowException)
        {
            return [0];
        }
    }

    /// <summary>Python's tuple ordering.</summary>
    public static int CompareVersionKeys(int[] a, int[] b)
    {
        for (int i = 0; i < Math.Min(a.Length, b.Length); i++)
            if (a[i] != b[i]) return a[i].CompareTo(b[i]);
        return a.Length.CompareTo(b.Length);
    }

    private static string? GameVersion(RawArchive raw) => raw.Bundles.FirstOrDefault(b => b.Name == "Game2")?.VersionString;

    /// <summary>Type tables of the newest <paramref name="limit"/> saves and blueprints under the roots.</summary>
    public static List<(string Source, TypeModel Model)> HarvestLocal(IEnumerable<string> roots, int limit = 12)
    {
        var found = new List<(int[] Key, string File, byte[] Table)>();
        foreach (var root in roots)
        {
            if (!Directory.Exists(root)) continue;
            foreach (var pattern in (string[])["savegame.vrb", "grid.json.vrb"])
            {
                foreach (var f in FindFiles(root, pattern))
                {
                    RawArchive raw;
                    try
                    {
                        raw = Archive.Read(File.ReadAllBytes(f), verify: false);
                    }
                    catch (Exception)
                    {
                        continue; // not ours to judge: an unreadable file is just not a source
                    }
                    found.Add((VersionKey(GameVersion(raw)), f, raw.TypeTable));
                }
            }
        }
        // newest first; the sort is stable, like Python's sort(reverse=True)
        var ordered = found.Select((x, i) => (x, i))
            .OrderBy(t => t.x.Key, Comparer<int[]>.Create((a, b) => CompareVersionKeys(b, a)))
            .ThenBy(t => t.i)
            .Select(t => t.x);
        var result = new List<(string, TypeModel)>();
        foreach (var (_, f, table) in ordered.Take(limit))
        {
            try
            {
                result.Add((f, TypeModel.Parse(table)));
            }
            catch (TypeModelException)
            {
            }
        }
        return result;
    }

    /// <summary>Files named <paramref name="name"/> under <paramref name="root"/>, the folder's own first, then each
    /// subfolder in name order (Python's rglob, close enough: only the order among equal game versions depends on it).</summary>
    private static IEnumerable<string> FindFiles(string root, string name)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            string[] subdirs;
            try
            {
                subdirs = Directory.GetDirectories(dir);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            var own = Path.Combine(dir, name);
            if (File.Exists(own)) yield return own;
            Array.Sort(subdirs, StringComparer.Ordinal);
            for (int i = subdirs.Length - 1; i >= 0; i--) stack.Push(subdirs[i]);
        }
    }

    /// <summary>Merges relevant schemas from <paramref name="sources"/> (newest game version first) into one type table
    /// in <paramref name="outDir"/>, with a json summary (Python: <c>build_library</c>).</summary>
    public static JsonDict BuildLibrary(IEnumerable<string> sources, string outDir, IReadOnlyList<string>? relevant = null)
    {
        relevant ??= Relevant;
        var items = new List<(int[] Key, string? Version, string File, TypeModel Model)>();
        foreach (var f in sources)
        {
            var raw = Archive.Read(File.ReadAllBytes(f), verify: false);
            var ver = GameVersion(raw);
            items.Add((VersionKey(ver), ver, f, TypeModel.Parse(raw.TypeTable)));
        }
        items = items.Select((x, i) => (x, i))
            .OrderBy(t => t.x.Key, Comparer<int[]>.Create((a, b) => CompareVersionKeys(b, a)))
            .ThenBy(t => t.i)
            .Select(t => t.x)
            .ToList();
        var lib = new TypeModel();
        foreach (var (_, _, f, model) in items)
        {
            foreach (var s in model.Schemas.ToList())
            {
                var name = model.DisplayName(s.Name);
                if (relevant.Any(name.Contains) || f.Contains(".Blueprints") || f.Contains("grid.json"))
                    lib.ImportSchema(model, s.Index);
            }
        }
        Directory.CreateDirectory(outDir);
        File.WriteAllBytes(Path.Combine(outDir, "schema_library.typetable"), lib.Serialize());
        var versions = items.Where(x => x.Version is not null).Select(x => x.Version!).Distinct()
            .Order(StringComparer.Ordinal).Select(v => (object?)v).ToList();
        var meta = new JsonDict { ["game_versions"] = versions, ["schemas"] = (long)lib.Schemas.Count };
        File.WriteAllText(Path.Combine(outDir, "schema_library.json"), PyJson.Dumps(meta, indent: 1),
            new System.Text.UTF8Encoding(false));
        return meta;
    }
}
