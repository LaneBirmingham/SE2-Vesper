using SE2Vesper.Math;

namespace SE2Vesper.Holo;

/// <summary>
/// Hides the hologram behind (and in front of) the control panel's buttons, as seen from the camera, so a caption
/// never has a ring or a plan line across it. The game's world lines are emissive and show through any quad drawn
/// over them, so the hologram's own lines are cut instead: every part of a line that projects into a button is
/// dropped, and labels whose point projects into one are skipped. Fills pass through. Wrap the hologram's sink with
/// it while the panel shows; the panel itself draws to the plain sink.
/// </summary>
public sealed class HoloOcclusion(IHoloSink inner, IReadOnlyList<HoloButton> buttons, V3 camera) : IHoloSink
{
    /// <summary>Buttons are hidden behind a little beyond their frame, so a line never grazes the outline.</summary>
    private const double Margin = 1.08;

    public void Fill(V3 p0, V3 p1, V3 p2, V3 p3, HoloColor color) => inner.Fill(p0, p1, p2, p3, color);

    public void Label(V3 position, string text, HoloColor color, double height)
    {
        foreach (var b in buttons)
            if (Covers(b, position))
                return;
        inner.Label(position, text, color, height);
    }

    public void Line(V3 a, HoloColor colorA, V3 b, HoloColor colorB, float width)
    {
        // the parts of [0, 1] along a..b that stay visible
        var keep = new List<(double T0, double T1)> { (0, 1) };
        foreach (var button in buttons)
        {
            if (Hidden(button, a, b) is not { } cut)
                continue;
            var next = new List<(double, double)>(keep.Count + 1);
            foreach (var (t0, t1) in keep)
            {
                if (cut.T1 <= t0 || cut.T0 >= t1)
                {
                    next.Add((t0, t1));
                    continue;
                }
                if (cut.T0 > t0)
                    next.Add((t0, cut.T0));
                if (cut.T1 < t1)
                    next.Add((cut.T1, t1));
            }
            keep = next;
            if (keep.Count == 0)
                return;
        }
        foreach (var (t0, t1) in keep)
        {
            if (t1 - t0 < 1e-4)
                continue;
            inner.Line(a + (b - a) * t0, Mix(colorA, colorB, t0), a + (b - a) * t1, Mix(colorA, colorB, t1), width);
        }
    }

    /// <summary>Whether the point, seen from the camera, lies inside the button.</summary>
    private bool Covers(HoloButton b, V3 p)
    {
        V3 n = V3.Cross(b.Right, b.Up).Normalized();
        double w = V3.Dot(n, p - camera), d = V3.Dot(n, b.Center - camera);
        if (System.Math.Abs(d) < 1e-6 || w * d <= 0)
            return false;
        V3 q = camera + (p - camera) * (d / w) - b.Center;
        return System.Math.Abs(V3.Dot(q, b.Right)) <= b.HalfWidth * Margin && System.Math.Abs(V3.Dot(q, b.Up)) <= b.HalfHeight * Margin;
    }

    /// <summary>
    /// The part of the line a..b (as parameters along it) that projects from the camera into the button, or null.
    /// Both ends are projected onto the button's plane through the camera, the projected segment is clipped to the
    /// rectangle, and the clip is mapped back (central projection is not linear along the line).
    /// </summary>
    private (double T0, double T1)? Hidden(HoloButton b, V3 a, V3 bEnd)
    {
        V3 n = V3.Cross(b.Right, b.Up).Normalized();
        double d = V3.Dot(n, b.Center - camera);
        if (System.Math.Abs(d) < 1e-6)
            return null;
        if (d < 0)
        {
            n = -n;
            d = -d;
        }
        double wa = V3.Dot(n, a - camera), wb = V3.Dot(n, bEnd - camera);
        if (wa <= 1e-6 || wb <= 1e-6)
            return null; // an end behind the camera's side of the plane: left whole (never near the panel)
        V3 pa = camera + (a - camera) * (d / wa) - b.Center, pb = camera + (bEnd - camera) * (d / wb) - b.Center;
        double ua = V3.Dot(pa, b.Right), va = V3.Dot(pa, b.Up), ub = V3.Dot(pb, b.Right), vb = V3.Dot(pb, b.Up);
        double hw = b.HalfWidth * Margin, hh = b.HalfHeight * Margin;
        // Liang-Barsky on the projected segment
        double s0 = 0, s1 = 1;
        if (!Clip(-(ub - ua), ua + hw, ref s0, ref s1) || !Clip(ub - ua, hw - ua, ref s0, ref s1)
            || !Clip(-(vb - va), va + hh, ref s0, ref s1) || !Clip(vb - va, hh - va, ref s0, ref s1))
            return null;
        return (Back(s0, wa, wb), Back(s1, wa, wb));
    }

    private static bool Clip(double p, double q, ref double s0, ref double s1)
    {
        if (System.Math.Abs(p) < 1e-12)
            return q >= 0;
        double r = q / p;
        if (p < 0)
        {
            if (r > s1)
                return false;
            if (r > s0)
                s0 = r;
        }
        else
        {
            if (r < s0)
                return false;
            if (r < s1)
                s1 = r;
        }
        return true;
    }

    /// <summary>Parameter along the original line for parameter s along its projection (depths wa, wb at the ends).</summary>
    private static double Back(double s, double wa, double wb) => s * wa / (wb * (1 - s) + s * wa);

    private static HoloColor Mix(HoloColor a, HoloColor b, double t) =>
        t <= 0 ? a : t >= 1 ? b : new(L(a.R, b.R, t), L(a.G, b.G, t), L(a.B, b.B, t), L(a.A, b.A, t));

    private static byte L(byte a, byte b, double t) => (byte)System.Math.Round(a + (b - a) * t);
}
