using HarmonyLib;
using SE2Core;
using SE2Vesper.Link;

namespace SE2Vesper.Game;

/// <summary>
/// Testing aid ("Test autoload" feature): when <c>autoload</c> exists in the runtime folder as the main menu opens,
/// the menu presses Continue by itself (the world the game's own Continue button would load: GameOptions.LatestGame)
/// and the file is deleted, so it fires once. `vesper link autoload` writes it. Nothing happens without the file.
/// </summary>
internal static class DevAutoload
{
    internal const string ViewModel = "Keen.Game2.Client.UI.Menu.MainMenu.MainMenuScreenViewModel";
    private const int DelayMs = 6000;

    private static void AfterCreated(object __0)
    {
        try
        {
            string file = RuntimeDir.File("autoload");
            if (!File.Exists(file))
                return;
            File.Delete(file);
            var t = __0.GetType();
            object? member = AccessTools.Property(t, "ContinueGame")?.GetValue(__0) ?? AccessTools.Field(t, "ContinueGame")?.GetValue(__0);
            if (member is not Action go)
            {
                Log.Write("autoload: the main menu has no ContinueGame action");
                return;
            }
            // On the main thread once the menu's own opening transition is over (a load during it is cancelled:
            // "LoadGameAsync - already in transition").
            var ctx = SynchronizationContext.Current;
            if (ctx is null)
            {
                Log.Write("autoload: no main thread context to continue on");
                return;
            }
            Log.Write($"autoload: continuing the latest world in {DelayMs / 1000} s");
            Task.Delay(DelayMs).ContinueWith(_ => ctx.Post(_ => Run(go), null), TaskScheduler.Default);
        }
        catch (Exception e)
        {
            Log.Write($"autoload failed: {e}");
        }
    }

    private static void Run(Action go)
    {
        try
        {
            go();
        }
        catch (Exception e)
        {
            Log.Write($"autoload: continue failed: {e}");
        }
    }
}
