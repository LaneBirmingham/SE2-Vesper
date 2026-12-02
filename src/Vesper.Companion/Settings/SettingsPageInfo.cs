using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vesper.Companion.Settings;

/// <summary>
/// Where her running settings page can be found: <c>settings_page.json</c> in her data dir (<c>url</c>, <c>pid</c>,
/// <c>started</c>; <c>vesper companion window</c> opens that URL) and a <c>Vesper.url</c> internet shortcut in the
/// plugin's runtime folder (double-click opens the page). Both are removed when she stops. The URL carries the
/// page's secret token: these files are only readable by the player's own account, like the rest of her data.
/// </summary>
public static class SettingsPageInfo
{
    public const string ShortcutName = "Vesper.url";

    /// <summary>The URL of a settings page that is up now (its process is alive), or null.</summary>
    public static string? Read(CompanionPaths paths)
    {
        try
        {
            if (PyJson.Parse(File.ReadAllText(paths.SettingsPageFile)) is not JsonObject o) return null;
            var pid = (int)Py.Float(o["pid"]);
            var url = o["url"] is JsonValue u && u.TryGetValue<string>(out var s) ? s : null;
            return url is not null && (pid == Environment.ProcessId || CompanionInstance.Alive(pid)) ? url : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or FormatException or PyValueError or PyTypeError
                                      or InvalidOperationException or NullReferenceException or OverflowException)
        {
            return null;
        }
    }

    internal static void Write(CompanionPaths paths, string url, string? shortcutDir)
    {
        Directory.CreateDirectory(paths.DataDir);
        File.WriteAllText(paths.SettingsPageFile,
            PyJson.Dumps(new JsonObject { ["url"] = url, ["pid"] = Environment.ProcessId, ["started"] = Py.Now() }));
        if (string.IsNullOrEmpty(shortcutDir)) return;
        Directory.CreateDirectory(shortcutDir);
        File.WriteAllText(Path.Combine(shortcutDir, ShortcutName), $"[InternetShortcut]\r\nURL={url}\r\n");
    }

    /// <summary>Takes both files down (only while they are still this process's page).</summary>
    internal static void Remove(CompanionPaths paths, string url, string? shortcutDir)
    {
        try
        {
            if (File.Exists(paths.SettingsPageFile) && File.ReadAllText(paths.SettingsPageFile).Contains(url, StringComparison.Ordinal))
                File.Delete(paths.SettingsPageFile);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // someone else's now, or gone
        }
        if (string.IsNullOrEmpty(shortcutDir)) return;
        try
        {
            var lnk = Path.Combine(shortcutDir, ShortcutName);
            if (File.Exists(lnk) && File.ReadAllText(lnk).Contains(url, StringComparison.Ordinal)) File.Delete(lnk);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
