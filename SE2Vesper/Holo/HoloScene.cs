using SE2Vesper.Math;

namespace SE2Vesper.Holo;

/// <summary>sRGB color with alpha, as the game's ColorSRGB.</summary>
public readonly record struct HoloColor(byte R, byte G, byte B, byte A = 255)
{
    public static HoloColor Hex(uint rgb, byte a = 255) => new((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb, a);

    /// <summary>Same color with the alpha multiplied by <paramref name="k"/>.</summary>
    public HoloColor Fade(double k) => this with { A = (byte)System.Math.Clamp(System.Math.Round(A * k), 0, 255) };

    public HoloColor WithAlpha(byte a) => this with { A = a };
}

/// <summary>
/// Which frame a primitive's coordinates are in. All are hologram meters around the anchor (the hologram center).
/// <list type="bullet">
/// <item><see cref="Map"/>: world aligned. The map is a scaled copy of the space around the table, so it keeps the
/// world's orientation whatever the table does (point at the tiny asteroid and you point at the real one).</item>
/// <item><see cref="Frame"/>: the table's frame (Y up out of the table top): rings, beams, titles.</item>
/// <item><see cref="Own"/>: the table grid's own axes, at <see cref="HoloScene.OwnOffset"/>: the model of the ship the
/// table stands on. Drawn with the grid's orientation of the frame being rendered, so it never jitters against the
/// table while the ship turns.</item>
/// </list>
/// </summary>
public enum HoloLayer : byte { Map, Frame, Own }

/// <summary>
/// A hologram line. <paramref name="Dash"/> is the dash period in hologram meters (0 = solid); <paramref name="Flow"/>
/// moves the dashes along the line (hologram meters per second), which reads as "planned, not yet flown".
/// </summary>
public readonly record struct HoloLine(V3 A, V3 B, HoloColor Color, HoloLayer Layer = HoloLayer.Map, float Width = 1f, float Dash = 0f, float Flow = 0f);

public readonly record struct HoloLabel(V3 P, string Text, HoloColor Color, HoloLayer Layer = HoloLayer.Map, float Scale = 1f);

/// <summary>One composed hologram: immutable once published (the render thread reads it while the next is built).</summary>
public sealed class HoloScene
{
    public List<HoloLine> Lines { get; } = [];
    public List<HoloLabel> Labels { get; } = [];
    /// <summary>Hologram radius in meters.</summary>
    public double Radius { get; init; }
    /// <summary>Hologram meters per world meter.</summary>
    public double Scale { get; init; }
    /// <summary>World point shown at the anchor.</summary>
    public V3 Center { get; init; }
    /// <summary>World meters from <see cref="Center"/> to the edge of the hologram.</summary>
    public double ViewRadius { get; init; }
    /// <summary>Where the table grid's origin is in the map (world aligned hologram meters from the anchor).</summary>
    public V3 OwnOffset { get; init; }
    /// <summary>Distance from the anchor down to the table top, in the table frame.</summary>
    public double Base { get; init; }
    /// <summary>One line for logs and holo.status.</summary>
    public string Summary { get; init; } = "";
    /// <summary>Markdown for the emitter's screen.</summary>
    public string Status { get; init; } = "";
}

/// <summary>Where a table is this frame: the hologram center and the orientations of its grid and of the table.</summary>
public readonly record struct HoloPose(V3 Anchor, Q Grid, Q Table);

/// <summary>Receives the final world space geometry (implemented over the game's UI3D renderer, and by tests).</summary>
public interface IHoloSink
{
    void Line(V3 a, HoloColor colorA, V3 b, HoloColor colorB, float width);
    /// <summary>A filled quad (corners in order around it), drawn over what was drawn before it.</summary>
    void Fill(V3 p0, V3 p1, V3 p2, V3 p3, HoloColor color);
    /// <summary>Text centered on <paramref name="position"/>, <paramref name="height"/> world meters tall.</summary>
    void Label(V3 position, string text, HoloColor color, double height);
}

/// <summary>Looks of the hologram that can be tuned live (holo.style).</summary>
public sealed record HoloStyle
{
    /// <summary>Line width multiplier (screen constant; 1 is about two pixels).</summary>
    public double Width { get; init; } = 1.0;
    /// <summary>Overall opacity multiplier.</summary>
    public double Opacity { get; init; } = 1.0;
    /// <summary>Flicker depth 0..1.</summary>
    public double Flicker { get; init; } = 0.08;
    /// <summary>Text size multiplier.</summary>
    public double LabelScale { get; init; } = 1.0;
    public bool Labels { get; init; } = true;
    /// <summary>A scan ring that sweeps up through the hologram.</summary>
    public bool Scan { get; init; } = true;
    public double ScanPeriod { get; init; } = 5.0;
    /// <summary>Hologram radius in meters; 0 picks one from the table size.</summary>
    public double Radius { get; init; }
    /// <summary>
    /// Height of the hologram's center above the table top in meters; 0 picks half the radius (plus a little), so the
    /// map sits low and is looked down onto from a standing height. Map content below the table top is cut off.
    /// </summary>
    public double Height { get; init; }
    /// <summary>Renders behind walls too (off: the hologram is hidden by whatever stands in front of it).</summary>
    public bool XRay { get; init; }
    /// <summary>Magnification of the view: 2 shows half the range the view would fit (the ZOOM buttons).</summary>
    public double Zoom { get; init; } = 1;
}

/// <summary>Turns a scene into world space lines for one frame: layers, dash flow, flicker, scan ring.</summary>
public static class HoloRenderer
{
    /// <summary>Text height of a label of scale 1, as a fraction of the hologram radius.</summary>
    public const double LabelHeight = 0.045;

    /// <summary>Most dashes one line may break into (a very long dashed line falls back to solid).</summary>
    public const int MaxDashes = 64;

    public static int Render(HoloScene scene, HoloPose pose, double time, HoloStyle style, IHoloSink sink)
    {
        int count = 0;
        double flicker = 1 - style.Flicker * (0.5 + 0.5 * System.Math.Sin(time * 17.3)) * (0.5 + 0.5 * System.Math.Sin(time * 2.9 + 1.3));
        double alpha = System.Math.Clamp(style.Opacity * flicker, 0, 1);
        float widthK = (float)System.Math.Max(0.05, style.Width);

        foreach (var l in scene.Lines)
        {
            V3 a = ToWorld(scene, pose, l.A, l.Layer), b = ToWorld(scene, pose, l.B, l.Layer);
            var c = l.Color.Fade(alpha);
            float w = l.Width * widthK;
            if (l.Dash <= 0)
            {
                sink.Line(a, c, b, c, w);
                count++;
                continue;
            }
            count += Dashes(a, b, (l.B - l.A).Length, l.Dash, l.Flow, time, c, w, sink);
        }

        if (style.Scan && scene.Radius > 0)
            count += ScanRing(scene, pose, time, style, alpha, widthK, sink);

        if (style.Labels)
        {
            double k = style.LabelScale * scene.Radius * LabelHeight;
            foreach (var t in scene.Labels)
                sink.Label(ToWorld(scene, pose, t.P, t.Layer), t.Text, t.Color.Fade(alpha), t.Scale * k);
        }
        return count;
    }

    public static V3 ToWorld(HoloScene scene, HoloPose pose, V3 p, HoloLayer layer) => layer switch
    {
        HoloLayer.Map => pose.Anchor + p,
        HoloLayer.Frame => pose.Anchor + pose.Table * p,
        _ => pose.Anchor + scene.OwnOffset + pose.Grid * p,
    };

    /// <summary>Dashes of a line, <paramref name="holoLength"/> long in hologram meters, flowing from a to b.</summary>
    private static int Dashes(V3 a, V3 b, double holoLength, double period, double flow, double time, HoloColor c, float w, IHoloSink sink)
    {
        if (holoLength <= 1e-6)
            return 0;
        if (holoLength / period > MaxDashes)
            period = holoLength / MaxDashes;
        const double duty = 0.55;
        double phase = flow == 0 ? 0 : (time * flow) % period;
        int n = 0;
        // Dash k covers [k * period + phase, k * period + phase + duty * period], clipped to [0, length].
        for (double s = phase - period; s < holoLength; s += period)
        {
            double s0 = System.Math.Max(0, s), s1 = System.Math.Min(holoLength, s + duty * period);
            if (s1 <= s0)
                continue;
            sink.Line(V3.Lerp(a, b, s0 / holoLength), c, V3.Lerp(a, b, s1 / holoLength), c, w);
            n++;
        }
        return n;
    }

    /// <summary>A ring of the hologram sphere, in the table plane, sweeping bottom to top.</summary>
    private static int ScanRing(HoloScene scene, HoloPose pose, double time, HoloStyle style, double alpha, float widthK, IHoloSink sink)
    {
        double period = System.Math.Max(0.5, style.ScanPeriod);
        double f = (time % period) / period;
        // From the table top (or the bottom of the ball, if higher) to the top of the ball.
        double bottom = System.Math.Max(-scene.Radius * 0.95, -scene.Base + 0.02);
        double y = bottom + f * (scene.Radius * 0.95 - bottom);
        double r = System.Math.Sqrt(System.Math.Max(0, scene.Radius * scene.Radius - y * y));
        double fade = System.Math.Sin(f * System.Math.PI); // fades in at the bottom, out at the top
        var c = HoloPalette.Scan.Fade(alpha * fade);
        const int segs = 48;
        V3 prev = default;
        for (int i = 0; i <= segs; i++)
        {
            double t = i * 2 * System.Math.PI / segs;
            V3 p = ToWorld(scene, pose, new V3(System.Math.Cos(t) * r, y, System.Math.Sin(t) * r), HoloLayer.Frame);
            if (i > 0)
                sink.Line(prev, c, p, c, 0.8f * widthK);
            prev = p;
        }
        return segs;
    }
}

/// <summary>The hologram's colors.</summary>
public static class HoloPalette
{
    public static readonly HoloColor Rock = HoloColor.Hex(0x3FCBFF, 150);
    public static readonly HoloColor RockFar = HoloColor.Hex(0x3FCBFF, 80);
    public static readonly HoloColor Planet = HoloColor.Hex(0x58A6FF, 90);
    public static readonly HoloColor Own = HoloColor.Hex(0xE6FBFF, 230);
    public static readonly HoloColor Station = HoloColor.Hex(0x6FA8FF, 170);
    public static readonly HoloColor Ship = HoloColor.Hex(0x9FC3FF, 170);
    public static readonly HoloColor Drone = HoloColor.Hex(0x5CFF9D, 230);
    public static readonly HoloColor Proposed = HoloColor.Hex(0xFFB347, 230);
    public static readonly HoloColor ProposedDim = HoloColor.Hex(0xFFB347, 110);
    public static readonly HoloColor Active = HoloColor.Hex(0x5CFF9D, 210);
    public static readonly HoloColor Done = HoloColor.Hex(0x5CFF9D, 70);
    public static readonly HoloColor Trail = HoloColor.Hex(0x5CFF9D, 140);
    public static readonly HoloColor Ore = HoloColor.Hex(0xFFD84D, 235);
    public static readonly HoloColor Warning = HoloColor.Hex(0xFF5A5A, 235);
    public static readonly HoloColor Frame = HoloColor.Hex(0x3FCBFF, 120);
    public static readonly HoloColor FrameDim = HoloColor.Hex(0x3FCBFF, 45);
    public static readonly HoloColor Scan = HoloColor.Hex(0x9FEFFF, 110);
    public static readonly HoloColor Text = HoloColor.Hex(0xBFF3FF, 235);
    public static readonly HoloColor Control = HoloColor.Hex(0x7FE3FF, 230);
    /// <summary>A button's backing: hides the hologram lines behind it so the caption reads (the HUD panel's navy).</summary>
    public static readonly HoloColor ControlBack = HoloColor.Hex(0x001C2A, 235);
    public static readonly HoloColor Go = HoloColor.Hex(0x5CFF9D, 240);
    public static readonly HoloColor Label = HoloColor.Hex(0xFFFFFF, 250);
    /// <summary>The scan range sphere: faint, it frames the map without covering it.</summary>
    public static readonly HoloColor Range = HoloColor.Hex(0x7FE3FF, 60);
}
