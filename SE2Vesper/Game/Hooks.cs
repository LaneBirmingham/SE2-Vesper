using Keen.Game2.Client.GameSystems.UI3D;
using Keen.Game2.Client.UI.InGame;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Components;
using SE2Core;

namespace SE2Vesper.Game;

/// <summary>
/// Vesper's features and every game hook and member each one needs. SE2Core runs <see cref="Declare"/> once the
/// engine is up, resolves EVERYTHING before patching anything, then patches only the complete features and logs one
/// ON/OFF line per feature. A game update that removes something switches off just the feature that needed it
/// (the link reports which in <c>link.status</c>), and the skill's compat-check finds it before anyone launches.
/// Patch methods take only the parameters they use (Harmony matches them by name); targets are literals.
/// </summary>
[FeatureDeclarations]
internal static class Hooks
{
    /// <summary>The link itself: missions, world reads, the pipe. Everything else needs it.</summary>
    public static Feature Link = null!;
    /// <summary>The holo tables' hologram and control panel, drawn on the client every frame.</summary>
    public static Feature Holo = null!;
    /// <summary>Vesper's HUD panel (what she hears, says and works on).</summary>
    public static Feature Hud = null!;
    /// <summary>Testing aid: the main menu presses Continue when the autoload file exists.</summary>
    public static Feature Autoload = null!;
    /// <summary>Typing to her in game: her chat line takes the game window's key messages and blanks the game's
    /// keyboard while it is open (<see cref="ChatInput"/>).</summary>
    public static Feature ChatLine = null!;
    /// <summary>Stopping her when the game exits: the game never disposes its plugins, and with any Harmony plugin
    /// loaded its crash reporter ends the process at exit before .NET's ProcessExit runs.</summary>
    public static Feature ExitStop = null!;

    public static void Declare()
    {
        Link = Feature.Define("Vesper Link (world, missions, pipe)", f =>
        {
            f.Postfix(VesperLink.TickType, VesperLink.TickMethod, typeof(VesperLink), "TickPostfix");
            var tick = f.NeedType(VesperLink.TickType);
            f.NeedProperty(tick, "Session");
            // JIT every binding method now: a game update that removed or changed something it uses fails here,
            // with the method named, instead of in the middle of a mission.
            foreach (string broken in SelfCheck.Run(VesperLink.Diag).Take(20))
                f.Need($"binding {broken}", () => false);
        });

        Holo = Feature.Define("Holo tables", f =>
        {
            // UpdateTransform is the earliest point drawing is allowed; Draw (submission) is the fallback.
            f.Postfix(typeof(UI3DSessionComponent), nameof(UI3DSessionComponent.UpdateTransform), typeof(HoloRender), "AfterUpdate");
            f.Prefix(typeof(UI3DSessionComponent), nameof(UI3DSessionComponent.Draw), typeof(HoloRender), "BeforeDraw");
            f.NeedProperty(typeof(SessionComponent), "Session");
            foreach (string broken in HoloRender.Prepare())
                f.Need($"renderer {broken}", () => false);
        }, Link);

        Hud = Feature.Define("Vesper HUD", f =>
        {
            f.Postfix(typeof(SessionInGameUISessionComponent), "OnSessionLoaded", typeof(VesperHud), "AfterLoaded");
            f.Postfix(typeof(SessionInGameUISessionComponent), "OnBeforeSessionUnloaded", typeof(VesperHud), "BeforeUnload");
        }, Link);

        ChatLine = Feature.Define("Vesper chat line (typing in game)", f =>
        {
            f.Prefix(ChatInput.WndProcType, "WndProc", typeof(ChatInput), "BeforeWndProc");
            f.Prefix(ChatInput.KeyboardType, "Update", typeof(ChatInput), "BeforeKeyboardUpdate",
                pick: m => m.GetParameters() is [var p] && p.ParameterType.FullName == "SharpDX.DirectInput.KeyboardState");
            foreach (string broken in ChatInput.Prepare())
                f.Need(broken, () => false);
        }, Link);

        ExitStop = Feature.Define("Clean stop at exit", f =>
            f.Prefix(typeof(VRageCore), "Dispose", typeof(VesperLink), "BeforeEngineDispose", args: [typeof(bool)]), Link);

        Autoload = Feature.Define("Test autoload", f =>
            f.Postfix(DevAutoload.ViewModel, ".ctor", typeof(DevAutoload), "AfterCreated",
                pick: c => c.GetParameters() is [var first, ..] && first.ParameterType.Name == "CtorArgs"));
    }
}
