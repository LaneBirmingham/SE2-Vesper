using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Vesper.Core;

/// <summary>
/// Locating the Space Engineers 2 installation and user data folders (Python: <c>paths.py</c>).
/// Overrides (environment variables):
/// <c>SE2_INSTALL_DIR</c> game install folder (contains Game2/ and GameData/);
/// <c>SE2_DATA_DIR</c> user data folder (default %APPDATA%/SpaceEngineers2);
/// <c>SE2_VESPER_CACHE</c> cache folder for generated catalogs;
/// <c>SE2_VESPER_LINK</c> the running plugin's folder: logs, status.json, switches (default %APPDATA%/SpaceEngineers2/Vesper).
/// </summary>
public static class Paths
{
    public const string SteamAppId = "1133870";
    public const string InstallDirName = "SpaceEngineers2";

    private static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;

    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public static string DataDir()
    {
        if (Env("SE2_DATA_DIR") is { } d)
            return d;
        if (OperatingSystem.IsWindows() && Env("APPDATA") is { } appData)
            return Path.Combine(appData, "SpaceEngineers2");
        // Proton/Wine prefixes on Linux
        return Path.Combine(Home, ".steam/steam/steamapps/compatdata", SteamAppId,
            "pfx/drive_c/users/steamuser/AppData/Roaming/SpaceEngineers2");
    }

    public static string BlueprintsDir() => Path.Combine(DataDir(), "AppData", "Blueprints");

    public static string SavesDir() => Path.Combine(DataDir(), "AppData", "SaveGames");

    private static List<string> SteamRoots()
    {
        var roots = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            foreach (var (hive, key) in new[] { (Registry.CurrentUser, @"Software\Valve\Steam"),
                         (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam") })
            {
                try
                {
                    using var k = hive.OpenSubKey(key);
                    if (k == null)
                        continue;
                    foreach (var name in new[] { "SteamPath", "InstallPath" })
                        if (k.GetValue(name) is string s && s.Length > 0)
                            roots.Add(s);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                }
            }
            roots.Add(@"C:\Program Files (x86)\Steam");
        }
        else
        {
            roots.Add(Path.Combine(Home, ".steam/steam"));
            roots.Add(Path.Combine(Home, ".local/share/Steam"));
        }
        return roots;
    }

    private static List<string> LibraryFolders(string steamRoot)
    {
        var libs = new List<string> { steamRoot };
        string text;
        try
        {
            text = File.ReadAllText(Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return libs;
        }
        foreach (Match m in Regex.Matches(text, "\"path\"\\s+\"([^\"]+)\""))
            libs.Add(m.Groups[1].Value.Replace(@"\\", @"\"));
        return libs;
    }

    /// <summary>The game install (the folder holding Game2/ and GameData/). Throws <see cref="NotFoundException"/>.</summary>
    public static string InstallDir()
    {
        if (Env("SE2_INSTALL_DIR") is { } p)
        {
            if (Directory.Exists(Path.Combine(p, "GameData")))
                return p;
            throw new NotFoundException($"SE2_INSTALL_DIR={p} does not look like a Space Engineers 2 install (no GameData/)");
        }
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in SteamRoots())
        foreach (var lib in LibraryFolders(root))
        {
            string cand = Path.GetFullPath(Path.Combine(lib, "steamapps", "common", InstallDirName));
            if (!seen.Add(cand))
                continue;
            if (Directory.Exists(Path.Combine(cand, "GameData")))
                return cand;
        }
        throw new NotFoundException("Space Engineers 2 install not found; set SE2_INSTALL_DIR");
    }

    public static string ContentDir(string? install = null) =>
        Path.Combine(install ?? InstallDir(), "GameData", "Vanilla", "Content");

    /// <summary>The cache for generated catalogs; created if missing.</summary>
    public static string CacheDir()
    {
        string p;
        if (Env("SE2_VESPER_CACHE") is { } c)
            p = c;
        else if (OperatingSystem.IsWindows() && Env("LOCALAPPDATA") is { } local)
            p = Path.Combine(local, "se2-vesper", "cache");
        else
            p = Path.Combine(Env("XDG_CACHE_HOME") ?? Path.Combine(Home, ".cache"), "se2-vesper");
        Directory.CreateDirectory(p);
        return p;
    }

    /// <summary>
    /// The running plugin's folder: its logs (<c>Vesper_&lt;time&gt;_&lt;pid&gt;.log</c>), <c>status.json</c>,
    /// <c>features.json</c> and the switches it reads at game start (<c>disabled</c>, <c>autoload</c>,
    /// <c>no-holo-block</c>). %APPDATA%/SpaceEngineers2/Vesper, where every PrototypeEngineers plugin logs (the
    /// plugin's Link/RuntimeDir.cs), whatever folder the plugin DLLs are in; not SE2_DATA_DIR, which may point at a
    /// copy of the saves.
    /// </summary>
    public static string LinkDir()
    {
        if (Env("SE2_VESPER_LINK") is { } l)
            return l;
        if (OperatingSystem.IsWindows() && Env("APPDATA") is { } appData)
            return Path.Combine(appData, "SpaceEngineers2", "Vesper");
        return Path.Combine(DataDir(), "Vesper");
    }
}

/// <summary>A game folder was not found (Python: <c>paths.NotFound</c>).</summary>
public sealed class NotFoundException(string message) : Exception(message);
