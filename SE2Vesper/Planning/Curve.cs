using SE2Vesper.Math;
using SE2Vesper.Ships;

namespace SE2Vesper.Planning;

/// <summary>
/// A continuous flight path: a smooth curve sampled every few meters, with the speed the ship can hold at every
/// point (slower only where the curve is too tight for its thrust, and braking to a stop at the end). Flown by
/// <c>CurveFollower</c> without stopping at the points it was built from.
/// </summary>
public sealed class Curve
{
    /// <summary>Most samples one curve keeps (longer curves are sampled more coarsely).</summary>
    public const int MaxSamples = 40000;
    /// <summary>Sample spacing in meters for normal curves.</summary>
    public const double Spacing = 2.5;

    private readonly V3[] _p;
    private readonly double[] _s;
    private double[] _limit = [];

    private Curve(V3[] points, double[] arc)
    {
        _p = points;
        _s = arc;
    }

    public int Count => _p.Length;
    public double Length => _s[^1];
    public V3 Start => _p[0];
    public V3 End => _p[^1];
    public IReadOnlyList<V3> Samples => _p;

    /// <summary>Arc length at sample <paramref name="i"/>.</summary>
    public double ArcAt(int i) => _s[i];
    public V3 this[int i] => _p[i];

    /// <summary>Speed the ship should not exceed at sample <paramref name="i"/> (see <see cref="PlanSpeeds"/>).</summary>
    public double Limit(int i) => _limit.Length == 0 ? double.PositiveInfinity : _limit[i];

    /// <summary>The point <paramref name="s"/> meters along the curve (clamped to its ends).</summary>
    public V3 At(double s)
    {
        if (s <= 0)
            return _p[0];
        if (s >= Length)
            return _p[^1];
        int i = Index(s);
        double seg = _s[i + 1] - _s[i];
        return seg <= 1e-9 ? _p[i] : V3.Lerp(_p[i], _p[i + 1], (s - _s[i]) / seg);
    }

    /// <summary>Unit direction of travel <paramref name="s"/> meters along the curve.</summary>
    public V3 Tangent(double s)
    {
        int i = System.Math.Clamp(Index(s), 0, _p.Length - 2);
        return (_p[i + 1] - _p[i]).Normalized();
    }

    /// <summary>Last sample at or before arc length <paramref name="s"/>.</summary>
    public int Index(double s)
    {
        int i = Array.BinarySearch(_s, s);
        if (i < 0)
            i = ~i - 1;
        return System.Math.Clamp(i, 0, _p.Length - 1);
    }

    /// <summary>
    /// The arc length of the curve point nearest <paramref name="p"/>, searched from <paramref name="from"/> up to
    /// <paramref name="ahead"/> meters further on (and a little behind), so a curve that crosses itself (an orbit
    /// through the same point every loop) is followed in order.
    /// </summary>
    public double Nearest(V3 p, double from, double ahead)
    {
        int i0 = Index(System.Math.Max(0, from - 10)), i1 = Index(System.Math.Min(Length, from + ahead));
        double best = double.PositiveInfinity, bestS = from;
        for (int i = i0; i < System.Math.Min(i1 + 1, _p.Length - 1); i++)
        {
            V3 a = _p[i], ab = _p[i + 1] - a;
            double len2 = ab.LengthSquared;
            double t = len2 < 1e-12 ? 0 : System.Math.Clamp(V3.Dot(p - a, ab) / len2, 0, 1);
            double d = (a + ab * t - p).LengthSquared;
            if (d < best)
            {
                best = d;
                bestS = _s[i] + t * (_s[i + 1] - _s[i]);
            }
        }
        return bestS;
    }

    /// <summary>Curvature (1/m) around sample <paramref name="i"/>, measured over about 10 m to smooth sampling noise.</summary>
    public double Curvature(int i)
    {
        int k = System.Math.Max(1, (int)System.Math.Round(5 / System.Math.Max(0.1, Spacing)));
        int a = System.Math.Max(0, i - k), b = System.Math.Min(_p.Length - 1, i + k);
        if (b - a < 2)
            return 0;
        int m = (a + b) / 2;
        V3 d1 = _p[m] - _p[a], d2 = _p[b] - _p[m];
        double l1 = d1.Length, l2 = d2.Length;
        if (l1 < 1e-6 || l2 < 1e-6)
            return 0;
        double angle = System.Math.Acos(System.Math.Clamp(V3.Dot(d1 / l1, d2 / l2), -1, 1));
        return angle / ((l1 + l2) / 2);
    }

    /// <summary>
    /// Sets the speed limits: at most <paramref name="cruise"/>, at most what <paramref name="lateral"/> m/s² can turn
    /// (v² κ), slow enough to brake (<paramref name="brake"/> m/s²) for every tighter part ahead, and
    /// <paramref name="endSpeed"/> at the end.
    /// </summary>
    public void PlanSpeeds(double cruise, double lateral, double brake, double endSpeed = 0)
    {
        var v = new double[_p.Length];
        for (int i = 0; i < v.Length; i++)
        {
            double k = Curvature(i);
            v[i] = k > 1e-9 ? System.Math.Min(cruise, System.Math.Sqrt(System.Math.Max(0.05, lateral) / k)) : cruise;
        }
        v[^1] = System.Math.Min(v[^1], endSpeed);
        for (int i = v.Length - 2; i >= 0; i--)
            v[i] = System.Math.Min(v[i], System.Math.Sqrt(v[i + 1] * v[i + 1] + 2 * System.Math.Max(0.05, brake) * (_s[i + 1] - _s[i])));
        _limit = v;
    }

    /// <summary>
    /// Speed the ship can have at the end, starting at <paramref name="startSpeed"/> and accelerating at
    /// <paramref name="accel"/> m/s² wherever the limits let it (ignoring the end's own limit).
    /// </summary>
    public double ReachableEndSpeed(double accel, double startSpeed = 0)
    {
        double v = startSpeed;
        for (int i = 0; i < _p.Length - 1; i++)
        {
            double cap = i + 1 < _p.Length - 1 ? Limit(i + 1) : double.PositiveInfinity;
            v = System.Math.Min(cap, System.Math.Sqrt(v * v + 2 * System.Math.Max(0.05, accel) * (_s[i + 1] - _s[i])));
        }
        return v;
    }

    /// <summary>Seconds to fly the curve from <paramref name="startSpeed"/>, accelerating at <paramref name="accel"/> m/s² at most.</summary>
    public double EstimateSeconds(double accel, double startSpeed = 0)
    {
        double t = 0, v = startSpeed;
        for (int i = 0; i < _p.Length - 1; i++)
        {
            double ds = _s[i + 1] - _s[i];
            double next = System.Math.Min(Limit(i + 1), System.Math.Sqrt(v * v + 2 * System.Math.Max(0.05, accel) * ds));
            double avg = System.Math.Max(0.5, (v + next) / 2);
            t += ds / avg;
            v = next;
        }
        return t;
    }

    /// <summary>The first sample closer than <paramref name="clearance"/> + its radius to an obstacle, if any.</summary>
    /// <param name="leaving">The curve starts where the ship is: an obstacle it is already too close to (just
    /// undocked from) only counts where the curve closes in on it.</param>
    public (Obstacle Obstacle, V3 Point, double Distance)? FirstConflict(IReadOnlyList<Obstacle> obstacles, double clearance, double fromArc = 0, bool leaving = false)
    {
        int i0 = Index(fromArc);
        foreach (var o in obstacles)
        {
            double r = o.Radius + clearance;
            // Quick reject: the whole curve is far from this obstacle.
            if (V3.Distance(o.Center, _p[_p.Length / 2]) - r > Length)
                continue;
            // Starting inside the clearance (just undocked from it): fine while moving away, not when closing in.
            double start = V3.Distance(_p[i0], o.Center);
            bool inside = leaving && start < r;
            for (int i = i0; i < _p.Length; i++)
            {
                double d = V3.Distance(_p[i], o.Center);
                if (inside)
                {
                    if (d >= r)
                        inside = false;
                    else if (d < start - 1)
                        return (o, _p[i], d - o.Radius);
                    continue;
                }
                if (d < r)
                    return (o, _p[i], d - o.Radius);
            }
        }
        return null;
    }

    /// <summary>Points for drawing, at most <paramref name="max"/>.</summary>
    public List<V3> Decimate(int max = 400)
    {
        int step = System.Math.Max(1, (int)System.Math.Ceiling(_p.Length / (double)max));
        var list = new List<V3>();
        for (int i = 0; i < _p.Length; i += step)
            list.Add(_p[i]);
        if (list[^1] != _p[^1])
            list.Add(_p[^1]);
        return list;
    }

    /// <summary>A curve sampled from points that are already dense (a generated shape): only resampled evenly.</summary>
    public static Curve FromDense(IReadOnlyList<V3> points)
    {
        if (points.Count < 2)
            throw new ArgumentException("a curve needs at least two points");
        return Resample(points);
    }

    /// <summary>
    /// A smooth curve through <paramref name="points"/> (centripetal Catmull-Rom: passes every point, no overshoot
    /// loops). With <paramref name="startDirection"/> the curve leaves the first point that way (the ship's motion).
    /// </summary>
    public static Curve Through(IReadOnlyList<V3> points, V3? startDirection = null)
    {
        var pts = new List<V3>();
        foreach (var p in points)
        {
            if (pts.Count == 0 || V3.Distance(pts[^1], p) > 0.5)
                pts.Add(p);
        }
        if (pts.Count < 2)
            throw new ArgumentException("a path needs at least two distinct points");
        // Phantom end points: mirror the neighbors, or lead in along the given start direction.
        V3 first = startDirection is { } dir && dir.LengthSquared > 1e-6
            ? pts[0] - dir.Normalized() * V3.Distance(pts[0], pts[1])
            : pts[0] * 2 - pts[1];
        V3 last = pts[^1] * 2 - pts[^2];
        var ctrl = new List<V3>(pts.Count + 2) { first };
        ctrl.AddRange(pts);
        ctrl.Add(last);

        var dense = new List<V3> { pts[0] };
        for (int i = 1; i < ctrl.Count - 2; i++)
        {
            V3 p0 = ctrl[i - 1], p1 = ctrl[i], p2 = ctrl[i + 1], p3 = ctrl[i + 2];
            double seg = V3.Distance(p1, p2);
            int n = System.Math.Max(2, (int)System.Math.Ceiling(seg / Spacing));
            for (int k = 1; k <= n; k++)
                dense.Add(CatmullRom(p0, p1, p2, p3, (double)k / n));
        }
        return Resample(dense);
    }

    /// <summary>Centripetal Catmull-Rom between p1 and p2 (Barry-Goldman form).</summary>
    private static V3 CatmullRom(V3 p0, V3 p1, V3 p2, V3 p3, double u)
    {
        static double Knot(double t, V3 a, V3 b) => t + System.Math.Max(1e-4, System.Math.Sqrt(V3.Distance(a, b)));
        double t0 = 0, t1 = Knot(t0, p0, p1), t2 = Knot(t1, p1, p2), t3 = Knot(t2, p2, p3);
        double t = t1 + (t2 - t1) * u;
        V3 a1 = p0 * ((t1 - t) / (t1 - t0)) + p1 * ((t - t0) / (t1 - t0));
        V3 a2 = p1 * ((t2 - t) / (t2 - t1)) + p2 * ((t - t1) / (t2 - t1));
        V3 a3 = p2 * ((t3 - t) / (t3 - t2)) + p3 * ((t - t2) / (t3 - t2));
        V3 b1 = a1 * ((t2 - t) / (t2 - t0)) + a2 * ((t - t0) / (t2 - t0));
        V3 b2 = a2 * ((t3 - t) / (t3 - t1)) + a3 * ((t - t1) / (t3 - t1));
        return b1 * ((t2 - t) / (t2 - t1)) + b2 * ((t - t1) / (t2 - t1));
    }

    /// <summary>Even samples along a dense polyline.</summary>
    private static Curve Resample(IReadOnlyList<V3> dense)
    {
        double total = 0;
        for (int i = 1; i < dense.Count; i++)
            total += V3.Distance(dense[i - 1], dense[i]);
        double spacing = System.Math.Max(Spacing, total / MaxSamples);
        int n = System.Math.Max(2, (int)System.Math.Ceiling(total / spacing) + 1);
        var pts = new V3[n];
        var arc = new double[n];
        pts[0] = dense[0];
        int j = 1;
        double walked = 0; // arc length at dense[j - 1]
        for (int k = 1; k < n; k++)
        {
            double want = System.Math.Min(total, k * total / (n - 1));
            while (j < dense.Count - 1 && walked + V3.Distance(dense[j - 1], dense[j]) < want)
            {
                walked += V3.Distance(dense[j - 1], dense[j]);
                j++;
            }
            double seg = V3.Distance(dense[j - 1], dense[j]);
            pts[k] = seg < 1e-9 ? dense[j] : V3.Lerp(dense[j - 1], dense[j], System.Math.Clamp((want - walked) / seg, 0, 1));
            arc[k] = arc[k - 1] + V3.Distance(pts[k - 1], pts[k]);
        }
        return new Curve(pts, arc);
    }
}

/// <summary>
/// An orbit that turns its plane a little every loop: the ship circles <see cref="Center"/> at <see cref="Radius"/>,
/// starting at <see cref="Entry"/>, and the plane of the circle turns about the entry line by <see cref="TurnPerLoop"/>
/// radians per loop, so every loop crosses the entry point (and its opposite) on a different heading: an atom pattern.
/// </summary>
public sealed class OrbitShape
{
    public required V3 Center { get; init; }
    public required double Radius { get; init; }
    /// <summary>Unit direction from the center to the entry point.</summary>
    public required V3 Entry { get; init; }
    /// <summary>Unit direction of travel at the entry point (perpendicular to <see cref="Entry"/>).</summary>
    public required V3 Heading { get; init; }
    public required double Loops { get; init; }
    public required double TurnPerLoop { get; init; }

    public V3 EntryPoint => Center + Entry * Radius;

    /// <summary>
    /// The orbit entered from <paramref name="from"/> (the entry point is the nearest point of the orbit sphere).
    /// The first loop's plane is perpendicular to <paramref name="axis"/> as far as it can be (default: world up,
    /// or against gravity); the ship sets off counterclockwise seen from the axis.
    /// </summary>
    public static OrbitShape Create(V3 center, double radius, V3 from, V3? axis, double loops, double turnPerLoopDeg)
    {
        V3 entry = (from - center).Normalized();
        if (entry.LengthSquared < 0.5)
            entry = V3.UnitX;
        V3 n = (axis ?? V3.Up).Normalized();
        V3 heading = V3.Cross(n, entry).Normalized();
        if (heading.LengthSquared < 0.5)
            heading = entry.AnyPerpendicular();
        return new OrbitShape
        {
            Center = center, Radius = radius, Entry = entry, Heading = heading, Loops = loops,
            TurnPerLoop = turnPerLoopDeg * System.Math.PI / 180,
        };
    }

    public double TotalAngle => Loops * 2 * System.Math.PI;

    /// <summary>The in-plane direction of travel at the entry line after the orbit angle <paramref name="phi"/>.</summary>
    private V3 HeadingAt(double phi) => Q.FromAxisAngle(Entry, TurnPerLoop * phi / (2 * System.Math.PI)) * Heading;

    public V3 At(double phi) => Center + (Entry * System.Math.Cos(phi) + HeadingAt(phi) * System.Math.Sin(phi)) * Radius;

    /// <summary>Normal of the orbit plane at <paramref name="phi"/> (the ship's up when it faces the center).</summary>
    public V3 Normal(double phi) => V3.Cross(Entry, HeadingAt(phi)).Normalized();

    /// <summary>The whole orbit as a curve.</summary>
    public Curve ToCurve()
    {
        double step = System.Math.Min(0.02, Curve.Spacing / Radius);
        int n = System.Math.Max(8, (int)System.Math.Ceiling(TotalAngle / step));
        var pts = new List<V3>(n + 1);
        for (int i = 0; i <= n; i++)
            pts.Add(At(TotalAngle * i / n));
        return Curve.FromDense(pts);
    }

    /// <summary>The orbit angle at arc length <paramref name="s"/> (the orbit is close to constant speed in phi).</summary>
    public double PhiAt(Curve c, double s) => c.Length <= 0 ? 0 : TotalAngle * System.Math.Clamp(s / c.Length, 0, 1);
}
