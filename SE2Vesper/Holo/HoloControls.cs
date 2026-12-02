using SE2Vesper.Math;

namespace SE2Vesper.Holo;

/// <summary>What a holo table button does.</summary>
public enum HoloControl { ZoomIn, ZoomOut, Bigger, Smaller, Raise, Lower, Focus, Labels, Go, Clear }

/// <summary>A button of the control panel, in world space this frame: a flat rectangle facing the viewer.</summary>
public sealed record HoloButton(HoloControl Control, string Text, V3 Center, V3 Right, V3 Up, double HalfWidth, double HalfHeight);

/// <summary>
/// The holo table's in-game controls: a strip of holographic buttons at the table edge on the viewer's side, facing
/// them. Aim at a button (the crosshair is the camera ray) and press Insert; PageUp and PageDown zoom while the
/// panel shows. Only shown to a viewer within <see cref="Reach"/> of the table.
/// </summary>
public static class HoloControls
{
    /// <summary>Meters from the hologram center within which the panel shows and takes presses.</summary>
    public const double Reach = 7;

    public const string Hint = "AIM + INSERT: PRESS    PGUP/PGDN: ZOOM";

    /// <summary>Half the height of a button, meters.</summary>
    public const double ButtonHalfHeight = 0.03;

    /// <summary>How far in front of the viewer the panel stays at the least, meters.</summary>
    public const double ArmLength = 0.6;

    private static readonly (HoloControl C, string Text)[] Row1 =
    [
        (HoloControl.ZoomOut, "ZOOM -"), (HoloControl.ZoomIn, "ZOOM +"), (HoloControl.Smaller, "SIZE -"),
        (HoloControl.Bigger, "SIZE +"), (HoloControl.Lower, "LOWER"), (HoloControl.Raise, "RAISE"),
    ];

    /// <summary>
    /// The buttons for one table this frame, or none when the camera is out of reach. Row one tunes the view, row two
    /// holds focus, labels and, while a plan is proposed, GO and CLEAR.
    /// </summary>
    public static IReadOnlyList<HoloButton> Layout(HoloScene scene, HoloPose pose, V3 camera, bool proposal)
    {
        if (scene.Radius <= 0 || V3.Distance(camera, pose.Anchor) > Reach)
            return [];
        V3 up = (pose.Table * V3.UnitY).Normalized();
        V3 top = pose.Anchor - up * scene.Base; // the table top under the hologram
        V3 toCam = camera - top;
        toCam -= up * V3.Dot(toCam, up);
        double away = toCam.Length; // the viewer's distance from the table center, along the table top
        V3 facing = away > 1e-3 ? toCam.Normalized() : (pose.Table * V3.UnitZ).Normalized();
        V3 right = V3.Cross(up, facing).Normalized(); // the viewer's right, looking back along -facing
        double r = scene.Radius;
        double h = ButtonHalfHeight; // a fixed size: the panel is read at arm's length whatever the hologram's size
        double gap = h * 0.5;
        // At the near edge of the hologram, a little above the table top, tilted up toward the viewer's eyes; never
        // closer than an arm's length to a viewer standing inside the hologram's footprint.
        double edge = System.Math.Min(r * 1.02, System.Math.Max(0.2, away - ArmLength));
        V3 anchor = top + facing * edge + up * (h * 2.2);
        V3 toEye = (camera - anchor).Normalized();
        V3 faceUp = (up - toEye * V3.Dot(up, toEye)).Normalized();
        var buttons = new List<HoloButton>();
        Row(buttons, Row1, anchor + faceUp * (h + gap / 2), right, faceUp, h, gap);
        var row2 = new List<(HoloControl, string)> { (HoloControl.Focus, "FOCUS"), (HoloControl.Labels, "LABELS") };
        if (proposal)
        {
            row2.Add((HoloControl.Go, "GO"));
            row2.Add((HoloControl.Clear, "CLEAR"));
        }
        Row(buttons, row2, anchor - faceUp * (h + gap / 2), right, faceUp, h, gap);
        return buttons;
    }

    private static void Row(List<HoloButton> into, IReadOnlyList<(HoloControl C, string Text)> items, V3 center, V3 right, V3 up, double h, double gap)
    {
        var widths = items.Select(i => h * (0.9 + 0.5 * i.Text.Length)).ToList();
        double total = widths.Sum() * 2 + gap * (items.Count - 1);
        double x = -total / 2;
        for (int i = 0; i < items.Count; i++)
        {
            double w = widths[i];
            into.Add(new HoloButton(items[i].C, items[i].Text, center + right * (x + w), right, up, w, h));
            x += 2 * w + gap;
        }
    }

    /// <summary>The panel of the table nearest the camera within reach (none when no table is in reach).</summary>
    public static IReadOnlyList<HoloButton> Panel(IReadOnlyList<(HoloScene Scene, HoloPose Pose)> tables, V3 camera, bool proposal)
    {
        (HoloScene Scene, HoloPose Pose)? near = null;
        double best = Reach;
        foreach (var t in tables)
        {
            double d = V3.Distance(camera, t.Pose.Anchor);
            if (d < best)
            {
                best = d;
                near = t;
            }
        }
        return near is { } n ? Layout(n.Scene, n.Pose, camera, proposal) : [];
    }

    /// <summary>The button the ray points at (nearest along the ray), or null.</summary>
    public static HoloButton? Hit(IReadOnlyList<HoloButton> buttons, V3 origin, V3 direction)
    {
        HoloButton? best = null;
        double bestT = double.MaxValue;
        V3 d = direction.Normalized();
        foreach (var b in buttons)
        {
            V3 n = V3.Cross(b.Right, b.Up);
            double den = V3.Dot(n, d);
            if (System.Math.Abs(den) < 1e-6)
                continue;
            double t = V3.Dot(n, b.Center - origin) / den;
            if (t <= 0 || t >= bestT)
                continue;
            V3 p = origin + d * t - b.Center;
            if (System.Math.Abs(V3.Dot(p, b.Right)) <= b.HalfWidth && System.Math.Abs(V3.Dot(p, b.Up)) <= b.HalfHeight)
            {
                best = b;
                bestT = t;
            }
        }
        return best;
    }

    /// <summary>Whether the ray passes through the hologram ball (PageUp/PageDown zoom while aiming at it).</summary>
    public static bool Aims(HoloScene scene, HoloPose pose, V3 origin, V3 direction)
    {
        if (scene.Radius <= 0 || V3.Distance(origin, pose.Anchor) > Reach)
            return false;
        V3 d = direction.Normalized();
        V3 oc = pose.Anchor - origin;
        double t = V3.Dot(oc, d);
        return t > 0 && (oc - d * t).Length <= scene.Radius * 1.1;
    }

    /// <summary>
    /// Draws the panel: each button on a dark backing that hides the hologram behind it, its outline, the hovered
    /// button lit, a press flashing, and the hint under it. Call it after the hologram is drawn.
    /// </summary>
    public static int Draw(IReadOnlyList<HoloButton> buttons, HoloControl? hover, HoloControl? flash, double alpha, IHoloSink sink)
    {
        int n = 0;
        foreach (var b in buttons)
        {
            bool on = b.Control == hover, hot = b.Control == flash;
            var c = (b.Control == HoloControl.Go ? HoloPalette.Go : HoloPalette.Control).Fade(alpha * (hot ? 1 : on ? 0.95 : 0.6));
            V3 rx = b.Right * b.HalfWidth, uy = b.Up * b.HalfHeight;
            V3 p0 = b.Center - rx - uy, p1 = b.Center + rx - uy, p2 = b.Center + rx + uy, p3 = b.Center - rx + uy;
            sink.Fill(p0, p1, p2, p3, HoloPalette.ControlBack.Fade(alpha)); // drawn after the hologram: hides what is behind
            float w = on || hot ? 1.6f : 1f;
            sink.Line(p0, c, p1, c, w);
            sink.Line(p1, c, p2, c, w);
            sink.Line(p2, c, p3, c, w);
            sink.Line(p3, c, p0, c, w);
            n += 4;
            if (on || hot)
            {
                // a fill of thin lines: hover reads as lit, a press as bright
                var f = c.Fade(hot ? 0.5 : 0.22);
                const int rows = 6;
                for (int i = 1; i < rows; i++)
                {
                    V3 o = uy * (2.0 * i / rows - 1);
                    sink.Line(b.Center - rx + o, f, b.Center + rx + o, f, 0.8f);
                    n++;
                }
            }
            sink.Label(b.Center, b.Text, (on || hot ? HoloPalette.Label : c).Fade(on || hot ? alpha : 0.85 * alpha), b.HalfHeight * 1.1);
        }
        if (buttons.Count > 0)
        {
            var last = buttons[^1];
            double h = last.HalfHeight;
            V3 under = buttons.Where(b => V3.Dot(b.Center - last.Center, last.Up) < h * 0.1).Aggregate(V3.Zero, (s, b) => s + b.Center)
                / buttons.Count(b => V3.Dot(b.Center - last.Center, last.Up) < h * 0.1);
            sink.Label(under - last.Up * (h * 2.1), Hint, HoloPalette.Control.Fade(alpha * 0.55), h * 0.6);
        }
        return n;
    }
}
