namespace Vesper.Core.Tests;

internal static class TestPaths
{
    public static string Output => AppContext.BaseDirectory;

    /// <summary>The fixture blueprints (tests/fixtures/blueprints, linked into the output).</summary>
    public static string Blueprints => Path.Combine(Output, "fixtures", "blueprints");

    /// <summary>Python's <c>FILES = sorted(BLUEPRINTS.glob("*/grid.json.vrb"))</c>.</summary>
    public static string[] FixtureFiles =>
        Directory.GetDirectories(Blueprints)
            .Select(d => Path.Combine(d, "grid.json.vrb"))
            .Where(File.Exists)
            .Order(StringComparer.Ordinal)
            .ToArray();

    public static IEnumerable<object[]> Fixtures => FixtureFiles.Select(f => new object[] { Path.GetFileName(Path.GetDirectoryName(f))! });

    public static string Fixture(string name) => Path.Combine(Blueprints, name, "grid.json.vrb");

    public static string Data(string name) => Path.Combine(Output, "Data", name);

    /// <summary>The repository root (holds pyproject.toml and the Python package), or null outside a checkout.</summary>
    public static string? RepoRoot
    {
        get
        {
            for (var d = new DirectoryInfo(Output); d is not null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, "pyproject.toml")) && Directory.Exists(Path.Combine(d.FullName, "src", "se2_vesper")))
                    return d.FullName;
            return null;
        }
    }

    public static string Temp()
    {
        var d = Path.Combine(Path.GetTempPath(), "vesper-core-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }
}
