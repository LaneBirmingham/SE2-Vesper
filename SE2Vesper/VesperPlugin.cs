using HarmonyLib;
using Keen.VRage.Core;
using Keen.VRage.Core.Plugins;
using SE2Core;
using SE2Vesper.Game;
using SE2Vesper.Link;

namespace SE2Vesper;

/// <summary>
/// SE2 Vesper: a ship AI companion for Space Engineers 2. In game she is a HUD panel, holo tables that show the space
/// around the ship with drone plans on them, and drones that fly missions (ore surveys, goto, return and dock). The
/// rest of her (voice, push-to-talk, the chat persona, background jobs) is Vesper.Companion, hosted in this process
/// (Hosting\GameCompanion.cs); the vesper CLI talks to this plugin over a named pipe (Link\Protocol.cs).
///
/// Layout (see SE2Vesper.csproj): Game\ is the only code that touches the game (features in Game\Hooks.cs); the
/// other folders are plain logic; SE2Core\ is the shared prototype core.
///
/// Load: SpaceEngineers2.exe "-plugins:C:\path\to\SE2Vesper.Loader.dll" (the loader guards the game's start; loading
/// SE2Vesper.dll directly works too).
/// Log:  %APPDATA%\SpaceEngineers2\Vesper\Vesper_*.log (one per game process; the newest is the real game).
/// </summary>
public class VesperPlugin : IPlugin, IDisposable
{
    private const int KeepLogs = 20;
    private readonly Timer _timer;
    private bool _installed;
    private volatile bool _disposed;

    public VesperPlugin(PluginHost? host)
    {
        // Keep the constructor tiny: the game relaunches itself once at startup, so this also runs in a bootstrapper
        // process, long before the engine or Avalonia exist. The holo block's content project is the one exception:
        // the game asks for projects before the engine is up.
        Log.Init("Vesper");
        Log.Write($"Plugin loaded (Vesper {Version}).");
        PruneLogs();
        string dir = Path.GetDirectoryName(typeof(VesperPlugin).Assembly.Location) ?? "";
        if (host is not null)
            HoloBlockProject.Register(host, dir);
        _timer = new Timer(_ => Pump(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    internal static string Version => typeof(VesperPlugin).Assembly.GetName().Version?.ToString(3) ?? "0";

    private void Pump()
    {
        try
        {
            // Only the process that brings up the engine gets past this check.
            if (!_disposed && VRageCore.HasValue && !_installed)
            {
                _installed = true;
                // Declares every feature, checks all its game hooks/members exist, then patches only the complete
                // ones. Logs one ON/OFF line per feature.
                try
                {
                    Feature.InstallAll(new Harmony("se2.vesper"));
                }
                catch (Exception ex)
                {
                    Log.Write($"Install failed: {ex}");
                }
                VesperLink.Start(Version);
            }
        }
        catch (Exception ex)
        {
            Log.Write($"Pump error: {ex.Message}");
        }
        Log.Flush();
    }

    /// <summary>One log file per game process: keep the newest few.</summary>
    private static void PruneLogs()
    {
        try
        {
            if (Log.Path is not { } current || Path.GetDirectoryName(current) is not { } dir)
                return;
            foreach (var old in new DirectoryInfo(dir).GetFiles("Vesper_*.log").OrderByDescending(f => f.LastWriteTimeUtc).Skip(KeepLogs))
                old.Delete();
        }
        catch
        {
            // a log still open in another process: next time
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Dispose();
        try
        {
            VesperLink.Stop();
        }
        catch (Exception ex)
        {
            Log.Write($"Stop failed: {ex.Message}");
        }
        Log.Close();
    }
}
