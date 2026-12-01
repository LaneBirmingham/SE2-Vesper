using System.Runtime.CompilerServices;
using Keen.VRage.Core.Plugins;
using Keen.VRage.Core.Project;
using SE2Core;
using SE2Vesper.Link;

namespace SE2Vesper.Game;

/// <summary>
/// The Vesper Holo Table block: a content project (<c>VesperHolo/VesperHolo.vrgproj</c> next to the plugin DLL, a
/// Table clone with a definition of its own) added to the game's startup projects. PluginHost builds the plugins in
/// GameApp's constructor; GameApp.CreateEngine then raises OnBeforeProjectsLoaded with the startup list (Vanilla), and
/// the engine loads that list before any definition set. Added after Vanilla, so its Vanilla dependency resolves to
/// the instance already there. This is the one thing the plugin's constructor does: the event fires long before the
/// pump installs the features.
/// Never throws into the game: the handler is only a try/catch around <see cref="Add"/>, which is JIT compiled when
/// called (inside the try), so a game update that changed these types costs the block, not the game. A
/// <c>no-holo-block</c> file in the runtime folder turns the block off.
/// </summary>
internal static class HoloBlockProject
{
    public static readonly Guid ProjectGuid = new("cdfd5481-c4ac-40af-ba46-fe6249d459b7");

    public static void Register(PluginHost host, string pluginDir)
    {
        host.OnBeforeProjectsLoaded += projects =>
        {
            try
            {
                Add(projects, pluginDir);
            }
            catch (Exception e)
            {
                Log.Write($"holo table block: {e.GetType().Name}: {e.Message}");
            }
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Add(List<VRageProject> projects, string pluginDir)
    {
        var file = new FileInfo(Path.Combine(pluginDir, "VesperHolo", "VesperHolo.vrgproj"));
        if (!file.Exists)
        {
            Log.Write($"holo table block: no VesperHolo project next to the plugin ({file.FullName})");
            return;
        }
        if (File.Exists(RuntimeDir.File("no-holo-block")))
        {
            Log.Write("holo table block: off (no-holo-block file)");
            return;
        }
        if (projects.Any(p => p.Data.ProjectID.Guid == ProjectGuid))
            return;
        var project = LocalProjectLocator.GetProject(file);
        if (project.Exception is { } e)
        {
            Log.Write($"holo table block: project did not load: {e.Message}");
            return;
        }
        projects.Add(project);
        Log.Write("holo table block: VesperHolo project added");
    }
}
