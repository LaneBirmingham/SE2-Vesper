using SE2Vesper.Holo;
using SE2Vesper.Math;

namespace SE2Vesper.Tests;

/// <summary>The hologram is cut where the control panel's buttons are, as seen from the camera.</summary>
public class HoloOcclusionTests
{
    private static readonly V3 Camera = V3.Zero;
    // a button 1 m ahead (the camera looks down -Z), 0.2 m wide and 0.06 m tall, facing the camera
    private static readonly HoloButton Button = new(HoloControl.ZoomIn, "ZOOM +", new V3(0, 0, -1), V3.UnitX, V3.UnitY, 0.1, 0.03);

    private sealed class Lines : IHoloSink
    {
        public readonly List<(V3 A, V3 B)> Drawn = [];
        public readonly List<string> Labels = [];
        public void Line(V3 a, HoloColor colorA, V3 b, HoloColor colorB, float width) => Drawn.Add((a, b));
        public void Fill(V3 p0, V3 p1, V3 p2, V3 p3, HoloColor color) { }
        public void Label(V3 position, string text, HoloColor color, double height) => Labels.Add(text);
    }

    private static Lines Draw(V3 a, V3 b)
    {
        var sink = new Lines();
        new HoloOcclusion(sink, [Button], Camera).Line(a, HoloPalette.Frame, b, HoloPalette.Frame, 1);
        return sink;
    }

    /// <summary>Where a point shows on the button's plane, seen from the camera (x along the button).</summary>
    private static double ScreenX(V3 p) => p.X / -p.Z;

    [Theory]
    [InlineData(2.0)] // behind the button
    [InlineData(0.6)] // in front of it, nearer the camera
    public void A_line_across_a_button_is_cut_where_the_button_covers_it(double depth)
    {
        var sink = Draw(new V3(-0.5 * depth, 0, -depth), new V3(0.5 * depth, 0, -depth));
        Assert.Equal(2, sink.Drawn.Count);
        var (l, r) = (sink.Drawn[0], sink.Drawn[1]);
        // the gap is the button's width (a margin wider), as seen from the camera
        Assert.InRange(ScreenX(l.B), -0.1 * 1.1, -0.1);
        Assert.InRange(ScreenX(r.A), 0.1, 0.1 * 1.1);
        Assert.Equal(-0.5, ScreenX(l.A), 6);
        Assert.Equal(0.5, ScreenX(r.B), 6);
    }

    [Fact]
    public void A_slanted_line_is_cut_at_the_right_points_despite_perspective()
    {
        // from near and left to far and right: the projection is not linear along the line
        V3 a = new(-0.3, 0.01, -0.5), b = new(1.5, 0.01, -3);
        var sink = Draw(a, b);
        Assert.Equal(2, sink.Drawn.Count);
        Assert.InRange(ScreenX(sink.Drawn[0].B), -0.1 * 1.1, -0.1);
        Assert.InRange(ScreenX(sink.Drawn[1].A), 0.1, 0.1 * 1.1);
    }

    [Fact]
    public void Lines_clear_of_the_buttons_and_lines_inside_one()
    {
        var above = Draw(new V3(-1, 0.2, -2), new V3(1, 0.2, -2));
        Assert.Single(above.Drawn);
        Assert.Equal((new V3(-1, 0.2, -2), new V3(1, 0.2, -2)), above.Drawn[0]);
        Assert.Empty(Draw(new V3(-0.05, 0, -2), new V3(0.05, 0, -2)).Drawn); // wholly behind the button
        Assert.Single(Draw(new V3(-1, 0, 1), new V3(1, 0, 1)).Drawn); // behind the camera: left alone
    }

    [Fact]
    public void Labels_under_a_button_are_skipped()
    {
        var sink = new Lines();
        var occ = new HoloOcclusion(sink, [Button], Camera);
        occ.Label(new V3(0, 0, -3), "HIDDEN", HoloPalette.Text, 0.05);
        occ.Label(new V3(0, 0.5, -3), "SHOWN", HoloPalette.Text, 0.05);
        Assert.Equal(["SHOWN"], sink.Labels);
    }
}
