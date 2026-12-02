namespace SE2Vesper.Link;

/// <summary>
/// Where the running plugin keeps its files, wherever the DLL itself sits (a zip folder, a dev deploy):
/// %APPDATA%\SpaceEngineers2\Vesper, the folder every PrototypeEngineers plugin logs to (SE2Core's Log writes
/// Vesper_&lt;time&gt;_&lt;pid&gt;.log there). SE2_VESPER_LINK overrides it (tests, the load check).
/// <list type="bullet">
/// <item><c>status.json</c> the link's status, every second or so while the game runs (removed on exit)</item>
/// <item><c>features.json</c> the holo/HUD switches (<c>link.features</c>, <c>vesper perf</c>)</item>
/// <item><c>disabled</c> kill switch: present at game start, Vesper stays off (read by the loader)</item>
/// <item><c>autoload</c> testing aid: the next main menu presses Continue (deleted when used)</item>
/// <item><c>no-holo-block</c> leaves the Vesper Holo Table block out of the game's content</item>
/// <item><c>no-companion</c> present at game start, Vesper herself (the companion) stays off; the link runs</item>
/// <item><c>Vesper.url</c> her settings page, while she runs (double-click opens it; removed when she stops)</item>
/// <item><c>loader.log</c> why Vesper did not load, when it did not</item>
/// </list>
/// The vesper CLI finds the same folder (Vesper.Core's <c>Paths.LinkDir</c>).
/// </summary>
public static class RuntimeDir
{
    public static string Path
    {
        get
        {
            string? overrideDir = Environment.GetEnvironmentVariable("SE2_VESPER_LINK");
            if (!string.IsNullOrEmpty(overrideDir))
                return overrideDir;
            return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SpaceEngineers2", "Vesper");
        }
    }

    public static string File(string name) => System.IO.Path.Combine(Path, name);
}
