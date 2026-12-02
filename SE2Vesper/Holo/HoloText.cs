using SE2Vesper.Math;

namespace SE2Vesper.Holo;

/// <summary>
/// The game's world text (UI3DSessionComponent.AddText) as the holo sink draws it: a constant screen size, centered
/// horizontally on the projected point, but with the top of its line there, so the baseline sits the font's ascent
/// below it (VectorBatchHelper.RecordText). The sink sizes labels and moves the point up the screen so the capitals
/// are centered on it, as <see cref="IHoloSink.Label"/> promises.
/// </summary>
public static class HoloText
{
    /// <summary>Pixels per em at text scale 1 (VectorFont.EmSizePx).</summary>
    public const double EmPixels = 32;
    /// <summary>Noto Sans Regular, the world text's font: ascent (hhea, the line top to the baseline) in em.</summary>
    public const double Ascent = 1.069;
    /// <summary>Noto Sans Regular: capital height in em.</summary>
    public const double CapHeight = 0.714;
    /// <summary>Capital height in pixels at text scale 1: what a label's height is measured against.</summary>
    public const double CapPixels = CapHeight * EmPixels;
    /// <summary>The largest text scale the game is asked for.</summary>
    public const double MaxScale = 2.5;

    /// <summary>Text scale that draws capitals <paramref name="height"/> meters tall at <paramref name="distance"/>.</summary>
    public static double Scale(double height, double distance, double pixelsPerRadian) =>
        height / System.Math.Max(0.1, distance) * pixelsPerRadian / CapPixels;

    /// <summary>
    /// Where to anchor text of <paramref name="scale"/> so its capitals center on <paramref name="position"/> on screen:
    /// the point moved up the screen (the camera's up) by the line top to capital middle distance.
    /// </summary>
    public static V3 Anchor(V3 position, double scale, V3 camera, V3 forward, V3 up, double pixelsPerRadian)
    {
        double depth = V3.Dot(position - camera, forward);
        if (depth <= 0.05 || pixelsPerRadian <= 0)
            return position;
        double pixels = (Ascent - CapHeight / 2) * EmPixels * scale;
        return position + up * (pixels * depth / pixelsPerRadian);
    }
}
