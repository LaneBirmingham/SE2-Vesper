using System.Runtime.InteropServices;
using SE2Vesper.Holo;
using SE2Vesper.Math;
using HarmonyLib;
using Keen.Game2.Client.GameSystems.UI3D;
using Keen.VRage.Render.Contracts;

namespace SE2Vesper.Game;

/// <summary>
/// The holo table's control panel on the client (render thread, every frame): where the camera looks, which button
/// the crosshair is on, and the keys. Insert presses the aimed button; PageUp/PageDown zoom while the panel shows
/// (in reach of a table). None of the three is bound by the game (ActionControlMapping.def). Keys count only while the game window
/// is in front, so typing elsewhere never presses anything. Rebindable (PluginKeys): holo-press, holo-zoom-in,
/// holo-zoom-out.
/// </summary>
internal static class HoloInput
{
    private static readonly int VkInsert = PluginKeys.GetVirtualKey("holo-press", "Keyboard::Insert");
    private static readonly int VkPageUp = PluginKeys.GetVirtualKey("holo-zoom-in", "Keyboard::PageUp");
    private static readonly int VkPageDown = PluginKeys.GetVirtualKey("holo-zoom-out", "Keyboard::PageDown");
    private static readonly AccessTools.FieldRef<UI3DSessionComponent, RenderContracts>? Contracts = ContractsRef();
    private static bool _insert, _pgUp, _pgDn;
    private static HoloControl? _flash;
    private static double _flashUntil;

    private static AccessTools.FieldRef<UI3DSessionComponent, RenderContracts>? ContractsRef()
    {
        try
        {
            return AccessTools.FieldRefAccess<UI3DSessionComponent, RenderContracts>("_renderContracts");
        }
        catch
        {
            return null;
        }
    }

    /// <summary>The camera this frame: position, the direction the crosshair points, and the screen's up.</summary>
    public static (V3 Position, V3 Forward, V3 Up)? Camera(UI3DSessionComponent ui3d)
    {
        if (Contracts is null)
            return null;
        var t = Contracts(ui3d).GetSettings().CameraTransform;
        Q q = t.Orientation.ToQ();
        return (t.Position.ToV3(), (q * new V3(0, 0, -1)).Normalized(), (q * V3.UnitY).Normalized());
    }

    /// <summary>Draws the panel of the table nearest the camera and handles its keys. Returns the lines drawn.</summary>
    public static int Frame(HoloHost host, IReadOnlyList<(HoloScene Scene, HoloPose Pose)> tables, V3 cam, V3 fwd, double now, double alpha, IHoloSink sink)
    {
        (HoloScene Scene, HoloPose Pose)? near = null;
        double best = HoloControls.Reach;
        foreach (var t in tables)
        {
            double d = V3.Distance(cam, t.Pose.Anchor);
            if (d < best)
            {
                best = d;
                near = t;
            }
        }
        bool front = GameInFront();
        bool insert = front && Down(VkInsert), pgUp = front && Down(VkPageUp), pgDn = front && Down(VkPageDown);
        bool pressInsert = insert && !_insert, pressUp = pgUp && !_pgUp, pressDn = pgDn && !_pgDn;
        _insert = insert;
        _pgUp = pgUp;
        _pgDn = pgDn;
        if (near is not { } n)
            return 0;
        var buttons = HoloControls.Layout(n.Scene, n.Pose, cam, host.Proposals.Count > 0);
        var hover = HoloControls.Hit(buttons, cam, fwd);
        if (pressInsert && hover is not null)
            Fire(host, hover.Control, now);
        if (pressUp || pressDn)
            Fire(host, pressUp ? HoloControl.ZoomIn : HoloControl.ZoomOut, now);
        var flash = now < _flashUntil ? _flash : null;
        int lines = HoloControls.Draw(buttons, hover?.Control, flash, alpha, sink);
        if (host.Toast is { } toast && buttons.Count > 0)
        {
            var top = buttons[0];
            V3 above = buttons.Take(6).Aggregate(V3.Zero, (s, b) => s + b.Center) / System.Math.Min(6, buttons.Count);
            sink.Label(above + top.Up * (top.HalfHeight * 2.6), toast.Text, HoloPalette.Label.Fade(alpha), top.HalfHeight * 1.2);
        }
        return lines;
    }

    private static void Fire(HoloHost host, HoloControl c, double now)
    {
        host.Press(c);
        _flash = c;
        _flashUntil = now + 0.25;
    }

    private static bool Down(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    private static bool GameInFront()
    {
        try
        {
            var w = GetForegroundWindow();
            if (w == IntPtr.Zero)
                return false;
            GetWindowThreadProcessId(w, out uint pid);
            return pid == (uint)Environment.ProcessId;
        }
        catch
        {
            return false;
        }
    }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
}
