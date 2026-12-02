using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using SE2Vesper;
using SE2Vesper.Holo;
using SE2Vesper.Math;
using HarmonyLib;
using Keen.Game2.Client.GameSystems.UI3D;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.Core.Render;
using Keen.VRage.DCS.Builders;
using Keen.VRage.DCS.Components;
using Keen.VRage.Library.Mathematics;

namespace SE2Vesper.Game;

/// <summary>
/// Draws the holo tables on the client, every frame, through the game's own in-world UI renderer
/// (<see cref="UI3DSessionComponent"/>: the lines and text of block placement outlines and mission areas, always on in
/// release builds, unlike the debug draw). The scenes come from the simulation thread through
/// <see cref="HoloHost.Board"/>; here they are only placed on the table as the client sees it this frame, so the
/// hologram sits still on a moving ship.
/// Hooks: a postfix on <c>UI3DSessionComponent.UpdateTransform</c> (the earliest point drawing is allowed) and a prefix
/// on <c>Draw</c> (submission) as a fallback, at most one of them draws per frame.
/// </summary>
internal static class HoloRender
{
    private const int MaxConsecutiveFailures = 120;
    private static HoloHost? _host;
    private static LinkLog? _log;
    private static Func<SessionComponent, Session?>? _sessionOf;
    private static bool _drawnThisFrame;
    private static bool _controlsFailed;
    private static bool _off;
    private static int _failures;
    private static string? _via;
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static readonly Dictionary<string, (Entity? Grid, double CheckedAt)> ClientGrids = [];

    /// <summary>The "Holo tables" feature's check: compiles every method of the renderer against this game build, so
    /// a game update that broke the client side shows here (one line per method), not in a frame.</summary>
    internal static List<string> Prepare()
    {
        var broken = new List<string>();
        IEnumerable<MethodInfo> methods = typeof(HoloRender).GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly)
            .Concat(typeof(Sink).GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly));
        foreach (var m in methods)
        {
            if (m.ContainsGenericParameters || m.GetMethodBody() is null)
                continue;
            try
            {
                RuntimeHelpers.PrepareMethod(m.MethodHandle);
            }
            catch (Exception e)
            {
                broken.Add($"{m.DeclaringType?.Name}.{m.Name}: {e.GetType().Name}: {e.Message}");
            }
        }
        return broken;
    }

    /// <summary>Connects the hooks (patched by the feature) to the link's holo host. Called when the link starts.</summary>
    internal static void Attach(HoloHost host, LinkLog log)
    {
        if (!Hooks.Holo.On)
            return;
        var getter = AccessTools.PropertyGetter(typeof(SessionComponent), "Session") ?? throw new MissingMemberException("SessionComponent.Session");
        _sessionOf = (Func<SessionComponent, Session?>)Delegate.CreateDelegate(typeof(Func<SessionComponent, Session?>), getter);
        _log = log;
        _host = host;
        host.ReportRenderBinding("hooked, waiting for the first frame");
    }

    private static void AfterUpdate(UI3DSessionComponent __instance)
    {
        _drawnThisFrame = true;
        Frame(__instance, "update");
    }

    private static void BeforeDraw(UI3DSessionComponent __instance)
    {
        if (!_drawnThisFrame)
            Frame(__instance, "draw");
        _drawnThisFrame = false;
    }

    private static void Frame(UI3DSessionComponent ui3d, string via)
    {
        var host = _host;
        if (host is null || _off)
            return;
        try
        {
            var board = host.Board;
            if (board.Tables.Count == 0)
                return;
            if (_via != via)
            {
                _via = via;
                host.ReportRenderBinding($"drawing (from {via})");
            }
            var session = _sessionOf!(ui3d);
            double now = Clock.Elapsed.TotalSeconds;
            var camera = HoloInput.Camera(ui3d);
            var depth = board.Style.XRay ? UI3DSessionComponent.DepthBehavior.Both : UI3DSessionComponent.DepthBehavior.InFront;
            var sink = new Sink(ui3d, depth, camera);
            int lines = 0;
            using (SE2Vesper.Link.PerfMeter.Shared.Time("holo.frame"))
            {
                var posed = new List<(HoloScene, HoloPose)>(board.Tables.Count);
                foreach (var t in board.Tables)
                    posed.Add((t.Scene, Pose(session, t, now)));
                // The control panel of the table in reach (its failures never stop the hologram). The hologram is
                // drawn with the buttons cut out of it, so no line crosses a caption.
                IReadOnlyList<HoloButton> panel = [];
                try
                {
                    if (camera is { } c)
                        panel = HoloControls.Panel(posed, c.Position, host.Proposals.Count > 0);
                }
                catch (Exception e)
                {
                    ControlsFailed(e);
                }
                IHoloSink holoSink = panel.Count > 0 && camera is { } at ? new HoloOcclusion(sink, panel, at.Position) : sink;
                foreach (var (scene, pose) in posed)
                    lines += HoloRenderer.Render(scene, pose, now, board.Style, holoSink);
                try
                {
                    if (camera is { } cam)
                        lines += HoloInput.Frame(host, panel, cam.Position, cam.Forward, now, System.Math.Clamp(board.Style.Opacity, 0.3, 1), sink);
                }
                catch (Exception e)
                {
                    ControlsFailed(e);
                }
            }
            host.ReportFrame(lines);
            _failures = 0;
        }
        catch (Exception e)
        {
            _failures++;
            host.ReportRenderError($"{e.GetType().Name}: {e.Message}");
            if (_failures == 1)
                _log?.Error($"hologram frame failed: {e}");
            if (_failures >= MaxConsecutiveFailures)
            {
                _off = true;
                _log?.Error("hologram: too many failing frames, drawing is off for this session");
                host.ReportRenderBinding("off (failing frames, see the plugin log)");
            }
        }
    }

    private static void ControlsFailed(Exception e)
    {
        if (_controlsFailed)
            return;
        _controlsFailed = true;
        _log?.Error($"holo table controls failed (the hologram still draws): {e}");
    }

    /// <summary>The table as the client renders it this frame; the server's pose when the client grid is not found.</summary>
    private static HoloPose Pose(Session? session, HoloTableFrame f, double now)
    {
        var t = f.Table;
        var grid = session is null ? null : ClientGrid(session, t, now);
        V3 gp = t.GridPosition;
        Q gq = t.GridOrientation;
        if (grid is not null)
        {
            var wt = grid.Data.GetWorldTransform();
            gp = wt.Position.ToV3();
            gq = wt.Orientation.ToQ();
        }
        return new HoloPose(gp + gq * f.AnchorLocal, gq, gq * t.TableLocal);
    }

    /// <summary>
    /// The client's copy of the table's grid (client and server are separate scenes even in single player): the grid
    /// of the same name nearest to where the server has it. Cached; looked up again every 2 s while it drifts.
    /// </summary>
    private static Entity? ClientGrid(Session session, HoloTableInfo t, double now)
    {
        if (ClientGrids.TryGetValue(t.GridId, out var hit))
        {
            bool alive = Alive.InScene(session, hit.Grid);
            if (alive && (now - hit.CheckedAt < 2 || V3.Distance(hit.Grid!.Data.GetWorldTransform().Position.ToV3(), t.GridPosition) < 25))
            {
                if (now - hit.CheckedAt >= 2)
                    ClientGrids[t.GridId] = (hit.Grid, now);
                return hit.Grid;
            }
            if (!alive && now - hit.CheckedAt < 2)
                return null;
        }
        Entity? best = null;
        double bestD = 100;
        foreach (var g in session.GetEntitiesOfType<CubeGridComponent>())
        {
            if (!Names.Same(GameDrone.GridName(g), t.GridName))
                continue;
            double d = V3.Distance(g.Data.GetWorldTransform().Position.ToV3(), t.GridPosition);
            if (d < bestD)
            {
                bestD = d;
                best = g;
            }
        }
        ClientGrids[t.GridId] = (best, now);
        return best;
    }

    // The renderer's camera: text is drawn at a constant screen size, so labels are scaled by distance here.
    private static readonly AccessTools.FieldRef<UI3DSessionComponent, float>? TanFov = Field("_tanFov");
    private static readonly AccessTools.FieldRef<UI3DSessionComponent, int>? ResolutionY = Field<int>("_resolutionY");

    private static AccessTools.FieldRef<UI3DSessionComponent, float>? Field(string name) => Field<float>(name);

    private static AccessTools.FieldRef<UI3DSessionComponent, T>? Field<T>(string name)
    {
        try
        {
            return AccessTools.Field(typeof(UI3DSessionComponent), name) is null ? null : AccessTools.FieldRefAccess<UI3DSessionComponent, T>(name);
        }
        catch
        {
            return null;
        }
    }

    private sealed class Sink : IHoloSink
    {
        /// <summary>Labels smaller than this (in scale) are not drawn: unreadable, and clutter from afar.</summary>
        private const double MinScale = 0.28;
        private readonly UI3DSessionComponent _ui3d;
        private readonly UI3DSessionComponent.DepthBehavior _depth;
        private readonly V3 _camera;
        private readonly (V3 Forward, V3 Up)? _view;
        private readonly double _pixelsPerRadian;

        public Sink(UI3DSessionComponent ui3d, UI3DSessionComponent.DepthBehavior depth, (V3 Position, V3 Forward, V3 Up)? camera)
        {
            _ui3d = ui3d;
            _depth = depth;
            _camera = ui3d.CameraTransform.ToV3();
            if (camera is { } c)
                _view = (c.Forward, c.Up);
            double tan = TanFov is null ? 0 : TanFov(ui3d);
            int res = ResolutionY is null ? 0 : ResolutionY(ui3d);
            if (!(tan > 0.05 && tan < 20))
                tan = System.Math.Tan(35 * System.Math.PI / 180);
            if (res < 200)
                res = 1440;
            _pixelsPerRadian = res / (2 * tan);
        }

        private static ColorSRGB C(HoloColor c) => new(c.R, c.G, c.B, c.A);

        public void Line(V3 a, HoloColor colorA, V3 b, HoloColor colorB, float width) =>
            _ui3d.DrawLine(a.ToD(), C(colorA), b.ToD(), C(colorB), width, _depth);

        public void Fill(V3 p0, V3 p1, V3 p2, V3 p3, HoloColor color) =>
            _ui3d.DrawQuad(p0.ToD(), p1.ToD(), p2.ToD(), p3.ToD(), C(color), _depth);

        public void Label(V3 position, string text, HoloColor color, double height)
        {
            double scale = HoloText.Scale(height, V3.Distance(position, _camera), _pixelsPerRadian);
            if (scale < MinScale)
                return;
            scale = System.Math.Min(scale, HoloText.MaxScale);
            // the game puts the top of the text's line on the point: lift it so the capitals center there
            V3 at = _view is { } v ? HoloText.Anchor(position, scale, _camera, v.Forward, v.Up, _pixelsPerRadian) : position;
            _ui3d.AddText(at.ToD(), text, C(color), null, (float)scale, IMeshConsumer.TextAlignmentEnum.AlignCenter, false,
                _depth != UI3DSessionComponent.DepthBehavior.Both);
        }
    }
}
