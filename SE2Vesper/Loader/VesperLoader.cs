using System.Reflection;
using Keen.VRage.Core.Plugins;

namespace SE2Vesper.Loader;

/// <summary>
/// The plugin the game loads (<c>-plugins:...\SE2Vesper.Loader.dll</c>). The game's PluginHost runs GetTypes() and
/// this constructor without a try/catch, so nothing may escape here: SE2Vesper.dll (next to this file) is loaded and
/// its <c>SE2Vesper.VesperPlugin</c> created by reflection inside one. A game update that breaks a type Vesper uses
/// means "Vesper is off this session" (logged to loader.log), never "the game does not start".
/// </summary>
public sealed class VesperLoader : IPlugin, IDisposable
{
    private const string PluginDll = "SE2Vesper.dll";
    private const string PluginType = "SE2Vesper.VesperPlugin";
    private IDisposable? _plugin;

    public VesperLoader(PluginHost? host)
    {
        string runtime = "";
        try
        {
            runtime = RuntimeDir();
            Directory.CreateDirectory(runtime);
            if (File.Exists(Path.Combine(runtime, "disabled")))
            {
                Log(runtime, $"kill switch file present ({Path.Combine(runtime, "disabled")}): Vesper stays off");
                return;
            }
            string dir = Path.GetDirectoryName(typeof(VesperLoader).Assembly.Location) ?? "";
            var asm = Assembly.LoadFrom(Path.Combine(dir, PluginDll));
            var type = asm.GetType(PluginType, throwOnError: true)!;
            _plugin = (IDisposable?)Activator.CreateInstance(type, [host]);
        }
        catch (Exception e)
        {
            try
            {
                Log(runtime.Length > 0 ? runtime : RuntimeDir(), $"Vesper failed to load and is off for this session:{Environment.NewLine}{e}");
            }
            catch
            {
                // nowhere to report; stay silent rather than break the game
            }
        }
    }

    /// <summary>Where Vesper keeps its runtime files (logs, status.json, kill switch): the prototypes' plugin folder
    /// %APPDATA%\SpaceEngineers2\Vesper, or SE2_VESPER_LINK.</summary>
    internal static string RuntimeDir()
    {
        string? overrideDir = Environment.GetEnvironmentVariable("SE2_VESPER_LINK");
        if (!string.IsNullOrEmpty(overrideDir))
            return overrideDir;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SpaceEngineers2", "Vesper");
    }

    private static void Log(string dir, string message)
    {
        using var fs = new FileStream(Path.Combine(dir, "loader.log"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        using var w = new StreamWriter(fs);
        w.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [loader] {message}");
    }

    public void Dispose()
    {
        try
        {
            _plugin?.Dispose();
        }
        catch
        {
            // shutting down
        }
        _plugin = null;
    }
}
