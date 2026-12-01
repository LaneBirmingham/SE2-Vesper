using System.Text.Json;

namespace SE2Launcher.Core;

/// <summary>Which plugins load at launch. %LOCALAPPDATA%\SE2Launcher\settings.json.</summary>
public sealed class LauncherSettings
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public Dictionary<string, bool> Plugins { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool IsOn(string id) => !Plugins.TryGetValue(id, out bool on) || on;

    public static string DefaultPath(IMachine m) => Path.Combine(m.LocalAppData, "SE2Launcher", "settings.json");

    public static LauncherSettings Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var s = JsonSerializer.Deserialize<LauncherSettings>(File.ReadAllText(path), Options);
                if (s is not null)
                {
                    s.Plugins = new Dictionary<string, bool>(s.Plugins, StringComparer.OrdinalIgnoreCase);
                    return s;
                }
            }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            // fall back to defaults
        }
        return new LauncherSettings();
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Options));
        File.Move(tmp, path, true);
    }
}
