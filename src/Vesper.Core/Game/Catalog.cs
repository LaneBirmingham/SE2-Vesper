using System.Collections;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Vesper.Core.Json;
using Vesper.Core.Vrb;

namespace Vesper.Core.Game;

// Block catalog built from the game's own content files (Python: game/catalog.py).
//
// Sources (all inside GameData/Vanilla/Content of the install):
//
//   **/*.def              JSON definitions (game JSON serialization format, often delta-encoded)
//   definitionsets.vrb    index of every definition: type, base definition, partials
//   contentcache.vrb      generated block data (cell occupancy per block model)
//   MainMenuData/Texts/<lang>/*.loc-texts  localization tables
//
// The resolved catalog is cached as JSON in Paths.CacheDir() and rebuilt when the game files change (keyed on the
// size/mtime of definitionsets.vrb and contentcache.vrb). The C# build writes the same bytes as the Python one under
// the same file name, so both versions share one cache.

public sealed class BlockType
{
    public required string Composite { get; init; }
    /// <summary>Content-relative path of the composition, without the "_ServerComposition.def" suffix.</summary>
    public required string Path { get; init; }
    /// <summary>Localization key of the block type name (UIData.Name).</summary>
    public string? NameKey { get; init; }
    public string? BlockDefinition { get; init; }
    /// <summary>BlockKindDefinition guid.</summary>
    public string? Kind { get; init; }
    /// <summary>Resource handle "{G}guid".</summary>
    public string? Icon { get; init; }
    /// <summary>Display size in meters (what {BLOCK_SIZE:...} renders).</summary>
    public double? Size { get; init; }
    public long? Pcu { get; init; }
    /// <summary>[key, component type, definition].</summary>
    public IReadOnlyList<string?[]> Components { get; init; } = [];
    /// <summary>[[min xyz], [max xyz]] in block cells.</summary>
    public IReadOnlyList<int[][]> CellGroups { get; init; } = [];
    /// <summary>Base6 direction the thrust pushes the block (thrusters only).</summary>
    public string? ThrustDirection { get; init; }

    public IReadOnlyList<string> ComponentTypes => Components.Where(c => !string.IsNullOrEmpty(c[1])).Select(c => c[1]!).ToList();

    public IReadOnlyList<string> Category
    {
        get
        {
            var parts = Path.Split('/');
            return parts.Length > 0 && parts[0] == "Blocks" ? parts[1..Math.Max(1, parts.Length - 2)] : parts[..^1];
        }
    }

    internal static BlockType FromJson(JsonDict b) => new()
    {
        Composite = (string)b["composite"]!,
        Path = (string)b["path"]!,
        NameKey = b.GetValueOrDefault("name_key") as string,
        BlockDefinition = b.GetValueOrDefault("block_definition") as string,
        Kind = b.GetValueOrDefault("kind") as string,
        Icon = b.GetValueOrDefault("icon") as string,
        Size = b.GetValueOrDefault("size") is { } s and not bool ? Py.AsDouble(s) : null,
        Pcu = Py.AsLong(b.GetValueOrDefault("pcu")),
        Components = (b.GetValueOrDefault("components") as List<object?> ?? [])
            .Select(c => ((List<object?>)c!).Select(x => x as string).ToArray()).ToList(),
        CellGroups = (b.GetValueOrDefault("cell_groups") as List<object?> ?? [])
            .Select(g => ((List<object?>)g!).Select(v => ((List<object?>)v!).Select(x => (int)Py.AsLong(x)!).ToArray()).ToArray())
            .ToList(),
        ThrustDirection = b.GetValueOrDefault("thrust_direction") as string,
    };
}

public sealed class BlockKind(string guid, string nameKey, string path)
{
    public string Guid { get; } = guid;
    public string NameKey { get; } = nameKey;
    public string Path { get; } = path;
}

public sealed class Catalog
{
    public const int CatalogFormat = 3;
    public const string NullGuid = "00000000-0000-0000-0000-000000000000";

    public JsonDict Data { get; }
    public string? Content { get; }
    public OrderedDictionary<string, BlockType> Blocks { get; }
    public OrderedDictionary<string, BlockKind> Kinds { get; }
    /// <summary>Cube block definition -> composite.</summary>
    public IReadOnlyDictionary<string, string> BlockDefinitions { get; }
    private Dictionary<string, string>? _texts;

    public Catalog(JsonDict data, string? content, Dictionary<string, string>? texts = null)
    {
        Data = data;
        Content = content;
        Blocks = new OrderedDictionary<string, BlockType>(StringComparer.Ordinal);
        foreach (var (g, b) in (JsonDict)data["blocks"]!) Blocks[g] = BlockType.FromJson((JsonDict)b!);
        Kinds = new OrderedDictionary<string, BlockKind>(StringComparer.Ordinal);
        foreach (var (g, k) in (JsonDict)data["kinds"]!)
        {
            var kd = (JsonDict)k!;
            Kinds[g] = new BlockKind((string)kd["guid"]!, kd["name_key"] as string ?? "", kd["path"] as string ?? "");
        }
        var defs = new Dictionary<string, string>(StringComparer.Ordinal);
        if (data.GetValueOrDefault("block_definitions") is JsonDict bd)
            foreach (var (k, v) in bd)
                if (v is string s) defs[k] = s;
        BlockDefinitions = defs;
        _texts = texts;
    }

    public string? GameVersion => Data.GetValueOrDefault("game_version") as string;

    // -- localization --

    public IReadOnlyDictionary<string, string> Texts => _texts ??= Content is not null ? LoadTexts(Content) : [];

    public string Text(string? key)
    {
        if (string.IsNullOrEmpty(key)) return "";
        return Texts.TryGetValue(key, out var t) ? t : key;
    }

    private static readonly Regex Token = new(@"\{(\w+):([^}]*)\}");

    /// <summary>Renders a LocalizableText.RawText (<c>{Loc:Key}</c>, <c>{BLOCK_SIZE:guid}</c> tokens) like the game does.</summary>
    public string Render(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        var s = Token.Replace(raw, m =>
        {
            string kind = m.Groups[1].Value, arg = m.Groups[2].Value;
            if (kind == "Loc") return Text(arg);
            if (kind == "BLOCK_SIZE")
            {
                double? size = BlockDefinitions.TryGetValue(arg, out var comp) && Blocks.TryGetValue(comp, out var bt) ? bt.Size : null;
                return size is { } sz && sz != 0 ? $"{FormatSize(sz)} m" : "";
            }
            return m.Value;
        });
        return Py.Strip(s.Replace('\u00a0', ' '));
    }

    public BlockType? Block(string? composite) => composite is not null && Blocks.TryGetValue(composite, out var b) ? b : null;

    public string BlockName(string composite)
    {
        var b = Block(composite);
        if (b is null) return $"<unknown block {composite}>";
        var name = !string.IsNullOrEmpty(b.NameKey) ? Text(b.NameKey) : b.Path[(b.Path.LastIndexOf('/') + 1)..];
        return b.Size is { } s && s != 0 ? $"{name} {FormatSize(s)} m" : name;
    }

    public string KindName(string? guid)
    {
        var k = !string.IsNullOrEmpty(guid) && Kinds.TryGetValue(guid, out var kk) ? kk : null;
        return k is not null ? Text(k.NameKey) : "";
    }

    /// <summary><c>f"{size:g}"</c>; "" for none.</summary>
    public static string FormatSize(double? size) => size is { } s ? Py.FormatG(s) : "";

    public static Dictionary<string, string> LoadTexts(string content, string lang = "en-US")
    {
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        var folder = System.IO.Path.Combine(content, "MainMenuData", "Texts", lang);
        if (!Directory.Exists(folder)) return texts;
        var files = PyPath.SortPaths(Directory.EnumerateFiles(folder, "*").Where(f => f.EndsWith(".loc-texts", StringComparison.OrdinalIgnoreCase)));
        foreach (var f in files)
        {
            object? d;
            try
            {
                d = PyJson.Loads(PyPath.ReadText(f, sig: true));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or PyValueError or FormatException)
            {
                continue;
            }
            if (d is JsonDict dict)
                foreach (var (k, v) in dict)
                    texts[k] = v as string ?? Py.Str(v);
        }
        return texts;
    }

    // ---------------------------------------------------------------------------------------------
    // loading and building
    // ---------------------------------------------------------------------------------------------

    /// <summary>The cache key: the content folder's real path, the format and the two generated files' size and time
    /// (Python: <c>_fingerprint</c>, the same hash).</summary>
    public static string Fingerprint(string content)
    {
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        h.AppendData(Encoding.UTF8.GetBytes(RealPath(content)));
        h.AppendData(Encoding.UTF8.GetBytes(CatalogFormat.ToString(CultureInfo.InvariantCulture)));
        foreach (var name in (string[])["definitionsets.vrb", "contentcache.vrb"])
        {
            var fi = new FileInfo(System.IO.Path.Combine(content, name));
            if (!fi.Exists) throw new FileNotFoundException($"[Errno 2] No such file or directory: '{fi.FullName}'", fi.FullName);
            h.AppendData(Encoding.UTF8.GetBytes($"{name}:{fi.Length}:{PyMtimeSeconds(fi.LastWriteTimeUtc)}"));
        }
        return Convert.ToHexStringLower(h.GetHashAndReset())[..16];
    }

    /// <summary><c>int(os.stat(f).st_mtime)</c>: Python adds the nanoseconds as a double, which can round up.</summary>
    private static long PyMtimeSeconds(DateTime utc)
    {
        long ticks = utc.Ticks - DateTime.UnixEpoch.Ticks;
        long sec = Math.DivRem(ticks, TimeSpan.TicksPerSecond, out long rem);
        if (rem < 0)
        {
            sec--;
            rem += TimeSpan.TicksPerSecond;
        }
        double st = sec + rem * 100 * 1e-9;
        return (long)Math.Truncate(st);
    }

    /// <summary><c>str(Path(p).resolve())</c>: the path as the file system spells it, links followed.</summary>
    public static string RealPath(string p)
    {
        var full = System.IO.Path.GetFullPath(p);
        if (OperatingSystem.IsWindows() && Directory.Exists(full) && FinalPath(full) is { } fin) return PyPath.Norm(fin);
        return PyPath.Norm(full);
    }

    [SupportedOSPlatform("windows")]
    private static string? FinalPath(string dir)
    {
        const uint FileReadAttributes = 0x80, ShareAll = 7, OpenExisting = 3, BackupSemantics = 0x02000000;
        using var h = CreateFileW(dir, FileReadAttributes, ShareAll, IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
        if (h.IsInvalid) return null;
        var buf = new char[1024];
        uint n = GetFinalPathNameByHandleW(h, buf, (uint)buf.Length, 0);
        if (n == 0 || n >= buf.Length) return null;
        var s = new string(buf, 0, (int)n);
        // what os.path.realpath strips
        if (s.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) return @"\\" + s[8..];
        if (s.StartsWith(@"\\?\", StringComparison.Ordinal)) return s[4..];
        return s;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string name, uint access, uint share,
        IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(Microsoft.Win32.SafeHandles.SafeFileHandle file, [Out] char[] path,
        uint size, uint flags);

    /// <summary>The catalog of the game install, from the cache or built (Python: <c>load_catalog</c>). Throws
    /// <see cref="NotFoundException"/> or <see cref="FileNotFoundException"/> without a game install.</summary>
    public static Catalog Load(string? install = null, bool rebuild = false, Action<string>? log = null)
    {
        var content = Paths.ContentDir(install);
        var fp = Fingerprint(content);
        var cache = System.IO.Path.Combine(Paths.CacheDir(), $"catalog-{fp}.json");
        if (File.Exists(cache) && !rebuild)
            return new Catalog((JsonDict)PyJson.Loads(PyPath.ReadText(cache))!, content);
        log?.Invoke("Building block catalog from game files (one time, ~15 s)...");
        var data = Build(content);
        PyPath.WriteText(cache, PyJson.Dumps(data));
        return new Catalog(data, content);
    }

    /// <summary>The catalog data of a content folder, as Python's <c>build_catalog</c> makes it (same keys, order
    /// and values, so <c>json.dumps</c> of it gives the same bytes).</summary>
    public static JsonDict Build(string content)
    {
        var defs = new Definitions(content);
        var occupancy = Occupancy(content);
        var blocks = new JsonDict();
        var blockDefinitions = new JsonDict();
        var kinds = new JsonDict();

        foreach (var (guid, (rel, typ, _)) in defs.Files)
        {
            if (!typ.EndsWith("BlockKindDefinitionObjectBuilder", StringComparison.Ordinal)) continue;
            var v = defs.Resolved(guid);
            kinds[guid] = new JsonDict
            {
                ["guid"] = guid,
                ["name_key"] = Py.Truthy(Py.Get(v, "Name")) ? Py.Get(v, "Name") : "",
                ["path"] = rel.Contains('/') ? rel[..rel.LastIndexOf('/')] : rel,
            };
        }

        foreach (var (guid, (rel, typ, _)) in defs.Files)
        {
            if (!typ.EndsWith("EntityCompositeDefinitionObjectBuilder", StringComparison.Ordinal)
                || !rel.EndsWith("_ServerComposition.def", StringComparison.Ordinal)) continue;
            var comp = defs.Resolved(guid);
            var tags = Py.Get(comp, "TagSlots") as JsonDict ?? new JsonDict();
            var components = new List<object?>();
            var compsValue = Py.Truthy(Py.Get(comp, "Components")) ? Py.Get(comp, "Components") : new JsonDict();
            foreach (var entry in Py.Get(compsValue, "$keyed", new List<object?>()) as IEnumerable ?? Array.Empty<object>())
            {
                var pair = (IList)entry!;
                var val = Py.Truthy(pair[1]) ? pair[1] : new JsonDict();
                components.Add(new List<object?> { pair[0], Py.Get(val, "Type"), Py.Get(val, "Definition") });
            }
            if (components.Count == 0) continue;
            var byKey = new Dictionary<object, List<object?>>(PyKeyComparer.Instance);
            foreach (List<object?> c in components.Cast<List<object?>>()) byKey[PyKeyComparer.Key(c[0])] = c;
            var blockKey = tags.GetValueOrDefault("GridBlockComponent");
            object? blockDefGuid = null;
            if (Py.Truthy(blockKey))
                blockDefGuid = byKey.TryGetValue(PyKeyComparer.Key(blockKey), out var hit) ? hit[2] : null;
            if (!Py.Truthy(blockDefGuid))
            {
                // fall back to the component whose definition is a cube block definition
                foreach (List<object?> c in components.Cast<List<object?>>())
                {
                    if (Py.Truthy(c[2]) && defs.TypeOf(c[2]).Contains("BlockDefinition") && !defs.TypeOf(c[2]).Contains("Breakable"))
                    {
                        blockDefGuid = c[2];
                        break;
                    }
                }
            }
            if (!Py.Truthy(blockDefGuid)) continue; // not a cube block (characters, grids, items, ...)
            var bdef = defs.Resolved(blockDefGuid);
            var ui = Py.Truthy(Py.Get(bdef, "UIData")) ? Py.Get(bdef, "UIData") : new JsonDict();
            object? modelHandle = null;
            object? thrust = null;
            foreach (List<object?> c in components.Cast<List<object?>>())
            {
                if (!Py.Truthy(c[1]) || !Py.Truthy(c[2])) continue;
                var ctype = (string)c[1]!;
                if (ctype.EndsWith(".BlockModelComponent", StringComparison.Ordinal))
                {
                    modelHandle = Py.Get(defs.Resolved(c[2]), "Model");
                }
                else if (ctype.EndsWith(".ThrusterComponent", StringComparison.Ordinal))
                {
                    thrust = Py.Get(defs.Resolved(c[2]), "ThrustDirection", "Forward");
                    if (Py.AsLong(thrust) is { } ti) thrust = Geometry.Base6[(int)(ti < 0 ? ti + 6 : ti)];
                }
            }
            object? occ = Py.Truthy(modelHandle) && occupancy.TryGetValue(PyKeyComparer.Key(modelHandle), out var o) ? o : null;
            var cellGroups = new List<object?>();
            object? size = Py.Get(bdef, "DisplaySizeOverride");
            if (Py.Truthy(occ))
            {
                var cg = Py.Get(occ, "CellGroups");
                foreach (var box in Py.Truthy(cg) ? (IEnumerable)cg! : Array.Empty<object>())
                {
                    cellGroups.Add(new List<object?>
                    {
                        Xyz(Py.Item(box, "Min")),
                        Xyz(Py.Item(box, "Max")),
                    });
                }
                var b = Py.Get(occ, "Bounds");
                if (size is null && Py.Truthy(b)
                    && Compare(Py.Item(Py.Item(b, "Max"), "X"), Py.Item(Py.Item(b, "Min"), "X")) >= 0)
                {
                    long best = long.MinValue;
                    foreach (var a in (string[])["X", "Y", "Z"])
                        best = Math.Max(best, (long)Py.AsLong(Py.Item(Py.Item(b, "Max"), a))! - (long)Py.AsLong(Py.Item(Py.Item(b, "Min"), a))! + 1);
                    size = best * 0.25;
                }
            }
            var path = rel[..^"_ServerComposition.def".Length];
            blocks[guid] = new JsonDict
            {
                ["composite"] = guid,
                ["path"] = path,
                ["name_key"] = Py.Get(ui, "Name"),
                ["block_definition"] = blockDefGuid,
                ["kind"] = Py.Get(bdef, "BlockKind"),
                ["icon"] = Py.Get(ui, "Icon"),
                ["size"] = size,
                ["pcu"] = Py.Get(bdef, "PCU"),
                ["components"] = components.Select(c => (object?)new List<object?>((List<object?>)c!)).ToList(),
                ["cell_groups"] = cellGroups,
                ["thrust_direction"] = thrust,
            };
            var bdKey = Py.Str(blockDefGuid);
            if (!blockDefinitions.ContainsKey(bdKey)) blockDefinitions[bdKey] = guid;
        }

        return new JsonDict
        {
            ["format"] = (long)CatalogFormat,
            ["game_version"] = GameVersionOf(content),
            ["blocks"] = blocks,
            ["block_definitions"] = blockDefinitions,
            ["kinds"] = kinds,
        };
    }

    private static List<object?> Xyz(object? v) => [Py.Item(v, "X"), Py.Item(v, "Y"), Py.Item(v, "Z")];

    private static int Compare(object? a, object? b) => Py.AsDouble(a).CompareTo(Py.AsDouble(b));

    private static Dictionary<object, object?> Occupancy(string content)
    {
        var doc = Document.Load(System.IO.Path.Combine(content, "contentcache.vrb"));
        var j = JsonView.ToJson(doc.Model, doc.RootSchema, doc.Root);
        foreach (IList pair in (IEnumerable)Py.Item(j, "BlobData")!)
        {
            var typeRef = pair[0];
            if ((Py.Get(typeRef, "$typeref", "") as string ?? "").EndsWith("GeneratedBlockData", StringComparison.Ordinal))
            {
                var result = new Dictionary<object, object?>(PyKeyComparer.Instance);
                foreach (IList hd in (IEnumerable)Py.Item(Py.Item(pair[1], "Data"), "$value")!)
                    result[PyKeyComparer.Key(hd[0])] = Py.Item(hd[1], "Occupancy");
                return result;
            }
        }
        return new Dictionary<object, object?>(PyKeyComparer.Instance);
    }

    private static string? GameVersionOf(string content)
    {
        try
        {
            var raw = Archive.Read(File.ReadAllBytes(System.IO.Path.Combine(content, "contentcache.vrb")), verify: false);
            return raw.Bundles.FirstOrDefault(b => b.Name == "Game2")?.VersionString;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Every .def file of the content folder and the definition set index (Python: <c>_Definitions</c>).</summary>
    private sealed class Definitions
    {
        /// <summary>guid -> (content-relative path, $Type, $Value), in Python's rglob order.</summary>
        public readonly OrderedDictionary<string, (string Rel, string Type, JsonDict Value)> Files = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _base = new(StringComparer.Ordinal);
        private readonly Dictionary<string, JsonDict> _resolved = new(StringComparer.Ordinal);

        public Definitions(string content)
        {
            foreach (var (file, rel) in RglobDefs(content))
            {
                object? d;
                try
                {
                    d = PyJson.Loads(PyPath.ReadText(file, sig: true));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or PyValueError or FormatException)
                {
                    continue;
                }
                var v = d is JsonDict dd ? dd.GetValueOrDefault("$Value") : null;
                if (v is JsonDict vd && vd.GetValueOrDefault("Guid") is string g)
                    Files[g] = (rel, ((JsonDict)d!).GetValueOrDefault("$Type", "") as string ?? "", vd);
            }
            var doc = Document.Load(System.IO.Path.Combine(content, "definitionsets.vrb"));
            var j = JsonView.ToJson(doc.Model, doc.RootSchema, doc.Root);
            foreach (IList set in (IEnumerable)Py.Item(j, "DefinitionSets")!)
            {
                foreach (IList def in (IEnumerable)Py.Item(set[1], "_definitions")!)
                {
                    var b = Py.Get(def[1], "BaseGuid");
                    if (Py.Truthy(b) && !Equals(b, NullGuid)) _base[Py.Str(def[0])] = Py.Str(b);
                }
            }
        }

        public string TypeOf(object? guid) => guid is string g && Files.TryGetValue(g, out var f) ? f.Type : "";

        public JsonDict Resolved(object? guid)
        {
            if (guid is not string g || !Files.TryGetValue(g, out var f)) return new JsonDict();
            if (_resolved.TryGetValue(g, out var hit)) return hit;
            _resolved[g] = new JsonDict(); // cycle guard
            var baseValue = Resolved(_base.GetValueOrDefault(g));
            var merged = Merge(baseValue, f.Value);
            // Python keeps whatever _merge gives; a definition value is always a dict
            var result = merged as JsonDict ?? new JsonDict();
            _resolved[g] = result;
            return result;
        }
    }

    /// <summary>The .def files under <paramref name="content"/> in the order Python 3.13's <c>Path.rglob("*.def")</c>
    /// yields them: a folder's own matches when the folder is first seen, then its subfolders, last pushed first.</summary>
    private static IEnumerable<(string File, string Rel)> RglobDefs(string content)
    {
        static bool IsDef(string name) => name.EndsWith(".def", StringComparison.OrdinalIgnoreCase);

        IEnumerable<(string, string)> Matches(string dir, string relDir)
        {
            IEnumerable<FileSystemInfo> entries;
            try
            {
                entries = new DirectoryInfo(dir).EnumerateFileSystemInfos().ToList();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                yield break;
            }
            foreach (var e in entries)
                if (IsDef(e.Name) && e is FileInfo)
                    yield return (e.FullName, relDir.Length == 0 ? e.Name : relDir + "/" + e.Name);
        }

        foreach (var m in Matches(content, "")) yield return m;
        var stack = new Stack<(string Dir, string Rel)>();
        stack.Push((content, ""));
        while (stack.Count > 0)
        {
            var (dir, rel) = stack.Pop();
            List<DirectoryInfo> subdirs;
            try
            {
                subdirs = new DirectoryInfo(dir).EnumerateFileSystemInfos().OfType<DirectoryInfo>().ToList();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            foreach (var d in subdirs)
            {
                var drel = rel.Length == 0 ? d.Name : rel + "/" + d.Name;
                foreach (var m in Matches(d.FullName, drel)) yield return m;
                stack.Push((d.FullName, drel));
            }
        }
    }

    /// <summary>Non delta-encoded dictionaries are lists of {$Key,$Value}; keyed lists are lists of {Key,Value}.</summary>
    private static object? Normalize(object? v)
    {
        if (v is List<object?> l && l.Count > 0 && l.All(e => e is JsonDict))
        {
            if (l.All(e => HasExactly((JsonDict)e!, "$Key", "$Value")))
            {
                var d = new JsonDict();
                foreach (var e in l.Cast<JsonDict>()) d[DictKey(e["$Key"])] = e["$Value"];
                return d;
            }
            if (l.All(e => HasExactly((JsonDict)e!, "Key", "Value")))
                return new JsonDict { ["$keyed"] = l.Select(e => (object?)new List<object?> { ((JsonDict)e!)["Key"], ((JsonDict)e!)["Value"] }).ToList() };
        }
        return v;
    }

    private static bool HasExactly(JsonDict d, string a, string b) => d.Count == 2 && d.ContainsKey(a) && d.ContainsKey(b);

    /// <summary>A Python dict key in a JSON object: strings as they are (other keys are rare and print the same).</summary>
    private static string DictKey(object? k) => k as string ?? Py.Str(k);

    private static object? Merge(object? baseValue, object? own)
    {
        own = Normalize(own);
        if (own is JsonDict od && Py.Truthy(od.GetValueOrDefault("$DeltaEncoded"))) return ApplyDelta(baseValue, od);
        if (own is JsonDict o && baseValue is JsonDict b)
        {
            var result = new JsonDict();
            foreach (var (k, v) in b) result[k] = v;
            foreach (var (k, v) in o) result[k] = Merge(b.GetValueOrDefault(k), v);
            return result;
        }
        return own;
    }

    private static object? ApplyDelta(object? baseValue, JsonDict delta)
    {
        if (delta.ContainsKey("Keys"))
        {
            // keyed list
            var prev = new Dictionary<object, object?>(PyKeyComparer.Instance);
            if (baseValue is JsonDict bd && bd.ContainsKey("$keyed"))
                foreach (IList kv in (IEnumerable)bd["$keyed"]!)
                    prev[PyKeyComparer.Key(kv[0])] = kv[1];
            var removed = delta.GetValueOrDefault("Removed");
            foreach (var k in Py.Truthy(removed) ? (IEnumerable)removed! : Array.Empty<object>())
                prev.Remove(PyKeyComparer.Key(k));
            var keys = (IEnumerable)delta["Keys"]!;
            var changed = new Dictionary<object, JsonDict>(PyKeyComparer.Instance);
            var ch = delta.GetValueOrDefault("Changed");
            foreach (JsonDict c in Py.Truthy(ch) ? (IEnumerable)ch! : Array.Empty<object>())
                changed[PyKeyComparer.Key(c["Index"])] = c;
            var items = new List<object?>();
            long i = 0;
            foreach (var k in keys)
            {
                var pk = PyKeyComparer.Key(k);
                if (!changed.TryGetValue(PyKeyComparer.Key(i), out var c))
                    items.Add(new List<object?> { k, prev.GetValueOrDefault(pk) });
                else if (Equals(c.GetValueOrDefault("Kind"), "Update"))
                    items.Add(new List<object?> { k, Merge(prev.GetValueOrDefault(pk), c.GetValueOrDefault("Value")) });
                else
                    items.Add(new List<object?> { k, c.GetValueOrDefault("Value") });
                i++;
            }
            return new JsonDict { ["$keyed"] = items };
        }
        if (delta.ContainsKey("ModifiedKeys") || delta.ContainsKey("RemovedKeys"))
        {
            // dictionary
            var result = new JsonDict();
            if (baseValue is JsonDict bd)
                foreach (var (k, v) in bd) result[k] = v;
            var removed = delta.GetValueOrDefault("RemovedKeys");
            foreach (var k in Py.Truthy(removed) ? (IEnumerable)removed! : Array.Empty<object>())
                result.Remove(DictKey(k));
            var modified = delta.GetValueOrDefault("ModifiedKeys");
            foreach (var kv in Py.Truthy(modified) ? (IEnumerable)modified! : Array.Empty<object>())
            {
                var key = DictKey(Py.Item(kv, "$Key"));
                result[key] = Merge(result.GetValueOrDefault(key), Py.Item(kv, "$Value"));
            }
            return result;
        }
        if (delta.ContainsKey("Items")) return delta["Items"];
        var rest = new JsonDict();
        foreach (var (k, v) in delta)
            if (k != "$DeltaEncoded") rest[k] = v;
        return rest;
    }
}

/// <summary>Python's dict key equality for JSON scalars: 1, 1.0 and True are one key; lists and dicts are not
/// hashable.</summary>
internal sealed class PyKeyComparer : IEqualityComparer<object>
{
    public static readonly PyKeyComparer Instance = new();
    private static readonly object NoneKey = new();

    /// <summary>A key for a dictionary using this comparer (None is a valid key in Python).</summary>
    public static object Key(object? k) => k switch
    {
        null => NoneKey,
        IDictionary or IList => throw new PyTypeError($"unhashable type: '{Py.TypeName(k)}'"),
        _ => k,
    };

    public new bool Equals(object? a, object? b) => ReferenceEquals(a, b) || (a != NoneKey && b != NoneKey && Py.Eq(a, b));

    public int GetHashCode(object o) => o switch
    {
        string s => s.GetHashCode(),
        bool b => (b ? 1L : 0L).GetHashCode(),
        double d when d == Math.Floor(d) && Math.Abs(d) < 9e18 => ((long)d).GetHashCode(),
        float f when f == Math.Floor(f) && Math.Abs(f) < 9e18 => ((long)f).GetHashCode(),
        _ when Py.AsLong(o) is { } l => l.GetHashCode(),
        _ => o.GetHashCode(),
    };
}

/// <summary>Geometry helpers mirroring CubeGridCoords / IntegerOrientation / BoundingBoxI (Python: the bottom of
/// game/catalog.py). The arithmetic follows Python's order of operations, so results are bit for bit the same.</summary>
public static class Geometry
{
    public const double CellSize = 0.25;

    public static readonly string[] Base6 = ["Forward", "Backward", "Left", "Right", "Up", "Down"];

    /// <summary>Unit vectors in <see cref="Base6"/> order.</summary>
    public static readonly IReadOnlyDictionary<string, (int X, int Y, int Z)> Base6Vectors = new OrderedDictionary<string, (int, int, int)>
    {
        ["Forward"] = (0, 0, -1), ["Backward"] = (0, 0, 1), ["Left"] = (-1, 0, 0),
        ["Right"] = (1, 0, 0), ["Up"] = (0, 1, 0), ["Down"] = (0, -1, 0),
    };

    public static (int X, int Y, int Z) Vector(string direction) =>
        Base6Vectors.TryGetValue(direction, out var v) ? v : throw new PyKeyError(direction);

    public static (double X, double Y, double Z) QuatRotate((double X, double Y, double Z, double W) q, (double X, double Y, double Z) v)
    {
        var (x, y, z, w) = q;
        var (vx, vy, vz) = v;
        // t = 2 * cross(q.xyz, v); v' = v + w * t + cross(q.xyz, t)
        double tx = 2 * (y * vz - z * vy);
        double ty = 2 * (z * vx - x * vz);
        double tz = 2 * (x * vy - y * vx);
        return (vx + w * tx + (y * tz - z * ty), vy + w * ty + (z * tx - x * tz), vz + w * tz + (x * ty - y * tx));
    }

    public static string SnapDirection((double X, double Y, double Z) v)
    {
        string best = "Forward";
        double score = -2.0;
        foreach (var (name, d) in Base6Vectors)
        {
            // each axis vector has one non-zero part, so the sum is exact (Python's compensated sum() agrees)
            double s = 0 + v.X * d.X + v.Y * d.Y + v.Z * d.Z;
            if (s > score)
            {
                best = name;
                score = s;
            }
        }
        return best;
    }

    /// <summary>.NET Vector3I.Round uses MathF.Round (banker's rounding), same as Python's round().</summary>
    public static int RoundHalfEven(double x) => (int)Math.Round(x, MidpointRounding.ToEven);

    public static (int X, int Y, int Z) LocalToGrid((double X, double Y, double Z) p) =>
        (RoundHalfEven(p.X / CellSize), RoundHalfEven(p.Y / CellSize), RoundHalfEven(p.Z / CellSize));

    public static List<((int X, int Y, int Z) Min, (int X, int Y, int Z) Max)> TransformedCellGroups(BlockType block,
        (double X, double Y, double Z) position, (double X, double Y, double Z, double W) orientation)
    {
        var origin = LocalToGrid(position);
        var result = new List<((int, int, int), (int, int, int))>();
        foreach (var g in block.CellGroups)
        {
            var a = QuatRotate(orientation, (g[0][0], g[0][1], g[0][2]));
            var b = QuatRotate(orientation, (g[1][0], g[1][1], g[1][2]));
            int ax = RoundHalfEven(a.X), ay = RoundHalfEven(a.Y), az = RoundHalfEven(a.Z);
            int bx = RoundHalfEven(b.X), by = RoundHalfEven(b.Y), bz = RoundHalfEven(b.Z);
            result.Add(((Math.Min(ax, bx) + origin.X, Math.Min(ay, by) + origin.Y, Math.Min(az, bz) + origin.Z),
                (Math.Max(ax, bx) + origin.X, Math.Max(ay, by) + origin.Y, Math.Max(az, bz) + origin.Z)));
        }
        return result;
    }

    /// <summary><c>CubeBlockComponent.GetFirstOccupiedCell</c>: min corner of the first transformed cell group.</summary>
    public static (int X, int Y, int Z) FirstOccupiedCell(BlockType? block, (double X, double Y, double Z) position,
        (double X, double Y, double Z, double W) orientation)
    {
        if (block is not null && block.CellGroups.Count > 0) return TransformedCellGroups(block, position, orientation)[0].Min;
        return LocalToGrid(position);
    }
}
