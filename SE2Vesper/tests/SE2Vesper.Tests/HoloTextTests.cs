using SE2Vesper.Holo;
using SE2Vesper.Math;

namespace SE2Vesper.Tests;

/// <summary>World text placement: labels center on their point on screen, the way the game draws text.</summary>
public class HoloTextTests
{
    private const double Ppr = 1440 / (2 * 0.7); // focal length in pixels: 1440 rows, tan(fov/2) = 0.7

    /// <summary>Screen Y (pixels, down) of a point for a pinhole camera, as the game projects text anchors.</summary>
    private static double ScreenY(V3 p, V3 cam, V3 fwd, V3 up) =>
        720 - V3.Dot(p - cam, up) / V3.Dot(p - cam, fwd) * Ppr;

    /// <summary>Where the game draws the middle of the capitals for text anchored at <paramref name="anchor"/>.</summary>
    private static double CapsMiddleY(V3 anchor, double scale, V3 cam, V3 fwd, V3 up) =>
        ScreenY(anchor, cam, fwd, up) + (HoloText.Ascent - HoloText.CapHeight / 2) * HoloText.EmPixels * scale;

    [Theory]
    [InlineData(0, 0, 1.5, 0.03)] // a holo button straight ahead at arm's length
    [InlineData(0.4, -0.3, 1.2, 0.033)] // a button low and right of the crosshair
    [InlineData(-1, 0.8, 6, 0.08)] // a map label across the room
    public void Capitals_center_on_the_point(double x, double y, double ahead, double height)
    {
        var cam = new V3(2, 1.7, -3);
        // looking down at the table a little, as a player beside it does
        Q look = Q.FromAxisAngle(V3.UnitX, -0.5);
        V3 fwd = (look * new V3(0, 0, -1)).Normalized(), up = (look * V3.UnitY).Normalized(), right = V3.Cross(fwd, up);
        V3 p = cam + fwd * ahead + right * x + up * y;
        double scale = HoloText.Scale(height, V3.Distance(p, cam), Ppr);
        V3 at = HoloText.Anchor(p, scale, cam, fwd, up, Ppr);
        Assert.Equal(ScreenY(p, cam, fwd, up), CapsMiddleY(at, scale, cam, fwd, up), 0.5);
        // capitals about height tall on screen (the scale goes by distance, the projection by depth)
        Assert.InRange(scale * HoloText.CapPixels / (height / V3.Dot(p - cam, fwd) * Ppr), 0.85, 1.0001);
    }

    [Fact]
    public void Text_anchored_on_the_point_itself_sits_a_capital_low()
    {
        // what the panel looked like before: each button's caption hung below its frame's middle
        var cam = V3.Zero;
        V3 fwd = new(0, 0, -1), up = V3.UnitY;
        V3 p = new(0, 0, -1.5);
        double scale = HoloText.Scale(0.033, 1.5, Ppr);
        double low = CapsMiddleY(p, scale, cam, fwd, up) - ScreenY(p, cam, fwd, up);
        Assert.InRange(low / (scale * HoloText.CapPixels), 0.9, 1.1);
    }

    [Fact]
    public void Behind_the_camera_is_left_alone()
    {
        V3 p = new(0, 0, 2);
        Assert.Equal(p, HoloText.Anchor(p, 1, V3.Zero, new V3(0, 0, -1), V3.UnitY, Ppr));
    }
}
