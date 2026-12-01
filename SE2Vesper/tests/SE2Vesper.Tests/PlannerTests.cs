using SE2Vesper.Math;
using SE2Vesper.Planning;
using SE2Vesper.Ships;

namespace SE2Vesper.Tests;

public class PlannerTests
{
    private static double SegmentDistance(V3 a, V3 b, V3 c)
    {
        V3 ab = b - a;
        double t = System.Math.Clamp(V3.Dot(c - a, ab) / ab.LengthSquared, 0, 1);
        return V3.Distance(a + ab * t, c);
    }

    private static Obstacle Rock(V3 c, double r) => new() { Id = "r", Kind = ObstacleKind.Asteroid, Center = c, Radius = r };

    [Fact]
    public void Straight_when_nothing_is_in_the_way()
    {
        var route = PathPlanner.Plan(V3.Zero, new V3(1000, 0, 0), [Rock(new V3(0, 800, 0), 100)], 30);
        Assert.Equal([new V3(1000, 0, 0)], route);
    }

    [Fact]
    public void Goes_round_an_obstacle_with_clearance()
    {
        V3 from = new(-1500, 10, 0), to = new(1500, -20, 30);
        var obstacles = new[] { Rock(V3.Zero, 300), Rock(new V3(700, 0, 0), 150) };
        var route = PathPlanner.Plan(from, to, obstacles, 30);
        Assert.True(route.Count >= 2);
        Assert.Equal(to, route[^1]);
        V3 a = from;
        foreach (var b in route)
        {
            foreach (var o in obstacles)
                Assert.True(SegmentDistance(a, b, o.Center) >= o.Radius, $"leg {a}->{b} clips {o.Center} r {o.Radius}");
            a = b;
        }
    }

    [Fact]
    public void Enters_an_obstacle_along_the_approach_direction()
    {
        // A dock on a station's surface: come in along the connector axis.
        var station = new Obstacle { Id = "s", Kind = ObstacleKind.Grid, Center = V3.Zero, Radius = 100 };
        V3 dock = new(120, 0, 0);
        var route = PathPlanner.Plan(new V3(-2000, 0, 0), dock, [station], 30, approachDir: V3.UnitX);
        Assert.Equal(dock, route[^1]);
        V3 entry = route[^2];
        Assert.True(V3.Distance(entry, V3.Zero) >= 130, "the entry point is outside the inflated station");
        Assert.True((entry - dock).Normalized().X > 0.999, "the last leg runs along the axis");
    }

    [Fact]
    public void Climbs_out_before_crossing_when_starting_inside()
    {
        var rock = Rock(V3.Zero, 300);
        V3 from = new(0, 310, 0), to = new(0, -2000, 0);
        var route = PathPlanner.Plan(from, to, [rock], 30);
        Assert.True(V3.Distance(route[0], V3.Zero) >= 330 * 1.01);
        V3 a = route[0];
        foreach (var b in route.Skip(1))
        {
            Assert.True(SegmentDistance(a, b, V3.Zero) >= 300);
            a = b;
        }
    }

    [Theory]
    [InlineData(250, 140, 350)]
    [InlineData(600, 100, 350)]
    [InlineData(60, 80, 200)]
    public void Survey_rings_cover_the_whole_surface(double radius, double standoff, double range)
    {
        var p = SurveyPlanner.Plan(V3.Zero, radius, standoff, range, new V3(0, 0, 5000), maxWaypoints: 500);
        Assert.Equal(1, p.Coverage);
        var rng = new Random(1);
        int covered = 0, samples = 4000;
        for (int i = 0; i < samples; i++)
        {
            V3 u = new V3(rng.NextDouble() * 2 - 1, rng.NextDouble() * 2 - 1, rng.NextDouble() * 2 - 1).Normalized();
            V3 point = u * radius;
            if (Enumerable.Range(0, p.Directions.Count).Any(k => V3.Distance(p.Waypoint(k), point) <= range))
                covered++;
        }
        Assert.True(covered == samples, $"{samples - covered} of {samples} surface samples out of range ({p.Directions.Count} waypoints)");
        // The first waypoint is right in front of the drone.
        Assert.True(V3.Dot(p.Directions[0], V3.UnitZ) > 0.999);
    }

    [Fact]
    public void Survey_cap_limits_the_area_and_max_waypoints_caps_the_count()
    {
        var cap = SurveyPlanner.Plan(V3.Zero, 1000, 120, 350, new V3(5000, 0, 0), capDegrees: 60, maxWaypoints: 1000);
        Assert.All(cap.Directions, d => Assert.True(V3.Dot(d, V3.UnitX) >= System.Math.Cos(61 * System.Math.PI / 180)));
        var few = SurveyPlanner.Plan(V3.Zero, 1000, 120, 350, new V3(5000, 0, 0), maxWaypoints: 30);
        Assert.True(few.Directions.Count <= 30);
        Assert.True(few.Coverage < 1);
        Assert.NotNull(few.Warning);
    }

    [Fact]
    public void Survey_tour_moves_between_neighbours()
    {
        var p = SurveyPlanner.Plan(V3.Zero, 400, 120, 350, new V3(0, 3000, 0), maxWaypoints: 500);
        double step = p.CoverageAngle * 1.3;
        // Snake order: consecutive waypoints are about one spacing apart (ring changes allowed a little more).
        for (int k = 1; k < p.Directions.Count; k++)
        {
            double angle = System.Math.Acos(System.Math.Clamp(V3.Dot(p.Directions[k - 1], p.Directions[k]), -1, 1));
            Assert.True(angle <= step * 1.6 + 1e-6, $"jump of {angle:0.00} rad between {k - 1} and {k} (spacing {step:0.00})");
        }
    }
}
