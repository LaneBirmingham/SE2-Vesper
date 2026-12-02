using System.Text.Json;
using Vesper.Core.Game;
using Vesper.Core.Model;

namespace Vesper.Core.Tests;

/// <summary>The model tests change SE2_DATA_DIR and the game check, which the whole process shares: they run alone.</summary>
[CollectionDefinition("Model", DisableParallelization = true)]
public sealed class ModelCollection;

/// <summary>Skipped without a Space Engineers 2 install (the Python tests' <c>catalog</c> fixture skips too).</summary>
public sealed class CatalogFactAttribute : FactAttribute
{
    public CatalogFactAttribute()
    {
        if (ModelEnv.CatalogMissing() is { } why) Skip = why;
    }
}

public sealed class CatalogTheoryAttribute : TheoryAttribute
{
    public CatalogTheoryAttribute()
    {
        if (ModelEnv.CatalogMissing() is { } why) Skip = why;
    }
}

internal static class ModelEnv
{
    private static readonly Lazy<(Catalog? Catalog, string? Error)> Loaded = new(() =>
    {
        try
        {
            return (Catalog.Load(), null);
        }
        catch (Exception e) when (e is NotFoundException or FileNotFoundException or DirectoryNotFoundException)
        {
            return (null, $"SE2 install not available: {e.Message}");
        }
    });

    public static string? CatalogMissing() => Loaded.Value.Error;

    public static Catalog Catalog => Loaded.Value.Catalog ?? throw new InvalidOperationException(Loaded.Value.Error);

    public const long Ticks2026 = 639310174531147591; // 2026-11-23 07:57 UTC in .NET ticks

    public static void CopyDir(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var f in Directory.GetFiles(src)) File.Copy(f, Path.Combine(dst, Path.GetFileName(f)));
        foreach (var d in Directory.GetDirectories(src)) CopyDir(d, Path.Combine(dst, Path.GetFileName(d)));
    }

    /// <summary>A world save built from a fixture blueprint (an EntityBundle like savegame.vrb), plus autosave slots
    /// {slot: ticks} holding copies (Python: conftest.make_world).</summary>
    public static string MakeWorld(string dataDir, string name = "Test World", string source = "Bullfrog SG-31 Grinder",
        IReadOnlyDictionary<int, long>? autosaves = null, long mainTicks = Ticks2026)
    {
        string Info(long ticks, string kind) => JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["$Type"] = "VRage:Keen.VRage.Library.Filesystem.StorageManagers.ContainerInfo`1<...>",
            ["$Value"] = new Dictionary<string, object>
            {
                ["Meta"] = new Dictionary<string, object> { ["DisplayName"] = name, ["SaveGameCreationTimeInTicks"] = ticks, ["SaveKind"] = kind },
                ["AdditionalData"] = new Dictionary<string, object>(),
            },
        });
        var world = Path.Combine(dataDir, "AppData", "SaveGames", name);
        Directory.CreateDirectory(world);
        File.Copy(TestPaths.Fixture(source), Path.Combine(world, "savegame.vrb"));
        File.WriteAllText(Path.Combine(world, ".container-info"), Info(mainTicks, "Manual"));
        foreach (var (slot, ticks) in autosaves ?? new Dictionary<int, long>())
        {
            var d = Path.Combine(world, ".autosaves", slot.ToString());
            Directory.CreateDirectory(d);
            File.Copy(Path.Combine(world, "savegame.vrb"), Path.Combine(d, "savegame.vrb"));
            File.WriteAllText(Path.Combine(d, ".container-info"), Info(ticks, "Autosave"));
        }
        Directory.CreateDirectory(Path.Combine(dataDir, "Temp", "Logs"));
        return world;
    }
}

/// <summary>An isolated SE2 user data folder holding copies of the fixture blueprints (Python: the <c>data_dir</c>
/// fixture), and a game that is not running.</summary>
public abstract class ModelTestBase : IDisposable
{
    private readonly string? _oldDataDir = Environment.GetEnvironmentVariable("SE2_DATA_DIR");
    private readonly string _tmp;

    protected ModelTestBase()
    {
        _tmp = TestPaths.Temp();
        DataDir = Path.Combine(_tmp, "SpaceEngineers2");
        ModelEnv.CopyDir(TestPaths.Blueprints, Path.Combine(DataDir, "AppData", "Blueprints"));
        Environment.SetEnvironmentVariable("SE2_DATA_DIR", DataDir);
        GameGuard.CheckWorldNotLoaded = _ => new WorldCheck(true, "Space Engineers 2 is not running");
        GameGuard.DescribeGame = () => "Space Engineers 2 is not running";
    }

    protected string DataDir { get; }

    protected static Catalog Catalog => ModelEnv.Catalog;

    protected Blueprint Bullfrog() => Blueprint.Open("Bullfrog SG-31 Grinder", Catalog);

    protected Blueprint Hopper() => Blueprint.Open("Grasshopper 1", Catalog);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("SE2_DATA_DIR", _oldDataDir);
        try
        {
            Directory.Delete(_tmp, recursive: true);
        }
        catch (IOException)
        {
        }
        GC.SuppressFinalize(this);
    }
}
