using SE2Vesper.Math;
using SE2Vesper.Ships;

namespace SE2Vesper.Planning;

/// <summary>
/// Routes around obstacles approximated by bounding spheres (asteroid boxes and grids are wrapped in spheres, which
/// is conservative). Raycasts during the flight catch what the spheres miss.
/// </summary>
public static class PathPlanner
{
    public const int MaxWaypoints = 24;

    /// <summary>
    /// Waypoints from <paramref name="from"/> to <paramref name="to"/> (the last one is <paramref name="to"/>), keeping
    /// <paramref name="clearance"/> meters off every obstacle. When <paramref name="to"/> lies inside an inflated
    /// obstacle (a dock on a station, a spot near a rock), the route enters it along <paramref name="approachDir"/>
    /// (pointing away from the target, default: radially out of that obstacle); when <paramref name="from"/> does, it
    /// first climbs radially out.
    /// </summary>
    public static List<V3> Plan(V3 from, V3 to, IReadOnlyList<Obstacle> obstacles, double clearance, V3? approachDir = null)
    {
        var inflated = obstacles.Select(o => (o.Center, Radius: o.Radius + clearance)).ToList();
        var route = new List<V3>();

        // Leave any obstacle we start in.
        V3 start = from;
        foreach (var (c, r) in inflated)
        {
            if (V3.Distance(from, c) < r && V3.Distance(to, c) >= r)
            {
                V3 outDir = (from - c).Normalized();
                if (outDir.LengthSquared < 0.5)
                    outDir = (to - c).Normalized();
                start = c + outDir * (r * 1.02);
                route.Add(start);
                break;
            }
        }

        // Enter the obstacle holding the target along the approach line.
        V3 end = to;
        var tail = new List<V3>();
        // (Both ends inside the same obstacle: fly straight, the raycasts guard that leg.)
        var containing = inflated.Where(o => V3.Distance(to, o.Center) < o.Radius && V3.Distance(from, o.Center) >= o.Radius).ToList();
        if (containing.Count > 0)
        {
            V3 dir = (approachDir ?? (to - containing[0].Center)).Normalized();
            if (dir.LengthSquared < 0.5)
                dir = (start - to).Normalized();
            double t = containing.Max(o => ExitDistance(to, dir, o.Center, o.Radius));
            t = System.Math.Min(t * 1.02 + 1, 2000);
            V3 entry = to + dir * t;
            if (V3.Distance(start, to) > t)
            {
                end = entry;
                tail.Add(to);
            }
        }

        var active = inflated.Where(o => V3.Distance(start, o.Center) >= o.Radius && V3.Distance(end, o.Center) >= o.Radius).ToList();
        var mid = new List<V3>();
        Route(start, end, active, mid, 0);
        route.AddRange(mid);
        route.Add(end);
        route.AddRange(tail);
        return Simplify(from, route);
    }

    /// <summary>Total length of a route starting at <paramref name="from"/>.</summary>
    public static double Length(V3 from, IReadOnlyList<V3> route)
    {
        double len = 0;
        V3 p = from;
        foreach (var w in route)
        {
            len += V3.Distance(p, w);
            p = w;
        }
        return len;
    }

    /// <summary>Distance along the ray from <paramref name="p"/> (inside the sphere) to the sphere surface.</summary>
    private static double ExitDistance(V3 p, V3 dir, V3 c, double r)
    {
        V3 m = p - c;
        double b = V3.Dot(m, dir);
        double cc = m.LengthSquared - r * r;
        double disc = b * b - cc;
        return disc < 0 ? 0 : -b + System.Math.Sqrt(disc);
    }

    private static void Route(V3 a, V3 b, List<(V3 Center, double Radius)> obstacles, List<V3> output, int depth)
    {
        if (depth > 6 || output.Count >= MaxWaypoints)
            return;
        // The first obstacle the segment runs into.
        double bestT = double.PositiveInfinity;
        int hit = -1;
        for (int i = 0; i < obstacles.Count; i++)
        {
            double t = SegmentSphere(a, b, obstacles[i].Center, obstacles[i].Radius);
            if (t < bestT)
            {
                bestT = t;
                hit = i;
            }
        }
        if (hit < 0)
            return;
        var (c, r) = obstacles[hit];
        V3 ab = b - a;
        double len2 = ab.LengthSquared;
        double s = len2 > 1e-9 ? System.Math.Clamp(V3.Dot(c - a, ab) / len2, 0, 1) : 0;
        V3 closest = a + ab * s;
        V3 side = closest - c;
        if (side.LengthSquared < 1e-6)
            side = ab.AnyPerpendicular();
        // Go round on the side the segment already passes; a little outside so the two new legs clear the sphere.
        V3 w = c + side.Normalized() * (r * 1.3);
        foreach (var (oc, or) in obstacles)
        {
            if (V3.Distance(w, oc) < or)
                w = oc + (w - oc).Normalized() * (or * 1.05);
        }
        Route(a, w, obstacles, output, depth + 1);
        output.Add(w);
        Route(w, b, obstacles, output, depth + 1);
    }

    /// <summary>Segment parameter (0..1) where the segment first enters the sphere, +inf when it misses.</summary>
    internal static double SegmentSphere(V3 a, V3 b, V3 c, double r)
    {
        V3 d = b - a;
        V3 m = a - c;
        double aa = d.LengthSquared;
        if (aa < 1e-12)
            return m.LengthSquared < r * r ? 0 : double.PositiveInfinity;
        double bb = V3.Dot(m, d);
        double cc = m.LengthSquared - r * r;
        if (cc < 0)
            return 0; // starts inside
        double disc = bb * bb - aa * cc;
        if (disc < 0)
            return double.PositiveInfinity;
        double t = (-bb - System.Math.Sqrt(disc)) / aa;
        return t is >= 0 and <= 1 ? t : double.PositiveInfinity;
    }

    private static List<V3> Simplify(V3 from, List<V3> route)
    {
        var result = new List<V3>(route.Count);
        V3 prev = from;
        for (int i = 0; i < route.Count; i++)
        {
            if (V3.Distance(prev, route[i]) < 1 && i < route.Count - 1)
                continue;
            result.Add(route[i]);
            prev = route[i];
        }
        return result;
    }
}
