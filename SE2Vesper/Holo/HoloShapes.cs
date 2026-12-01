using SE2Vesper.Math;

namespace SE2Vesper.Holo;

/// <summary>Wireframe building blocks, all in hologram meters.</summary>
public static class HoloShapes
{
    /// <summary>Clips segment ab to the ball of radius r around the origin. False when nothing is left.</summary>
    public static bool ClipToBall(ref V3 a, ref V3 b, double r)
    {
        double r2 = r * r;
        bool ina = a.LengthSquared <= r2, inb = b.LengthSquared <= r2;
        if (ina && inb)
            return true;
        V3 d = b - a;
        double qa = V3.Dot(d, d);
        if (qa < 1e-12)
            return false;
        double qb = 2 * V3.Dot(a, d), qc = a.LengthSquared - r2;
        double disc = qb * qb - 4 * qa * qc;
        if (disc <= 0)
            return false;
        double sq = System.Math.Sqrt(disc);
        double t0 = System.Math.Max(0, (-qb - sq) / (2 * qa)), t1 = System.Math.Min(1, (-qb + sq) / (2 * qa));
        if (t1 <= t0)
            return false;
        V3 na = a + d * t0, nb = a + d * t1;
        a = na;
        b = nb;
        return true;
    }

    /// <summary>Adds a line clipped to the hologram ball (map layer). Returns false when it was fully outside.</summary>
    public static bool Add(List<HoloLine> lines, V3 a, V3 b, HoloColor c, double clip, float width = 1f, float dash = 0f, float flow = 0f)
    {
        if (!ClipToBall(ref a, ref b, clip))
            return false;
        lines.Add(new HoloLine(a, b, c, HoloLayer.Map, width, dash, flow));
        return true;
    }

    public static void Polyline(List<HoloLine> lines, IReadOnlyList<V3> pts, HoloColor c, double clip, float width = 1f, float dash = 0f, float flow = 0f)
    {
        for (int i = 1; i < pts.Count; i++)
            Add(lines, pts[i - 1], pts[i], c, clip, width, dash, flow);
    }

    /// <summary>Circle around <paramref name="center"/> in the plane normal to <paramref name="normal"/>.</summary>
    public static IEnumerable<(V3 A, V3 B)> Circle(V3 center, V3 normal, double r, int segments)
    {
        V3 n = normal.Normalized();
        V3 u = n.AnyPerpendicular().Normalized(), v = V3.Cross(n, u);
        V3 prev = center + u * r;
        for (int i = 1; i <= segments; i++)
        {
            double t = i * 2 * System.Math.PI / segments;
            V3 p = center + (u * System.Math.Cos(t) + v * System.Math.Sin(t)) * r;
            yield return (prev, p);
            prev = p;
        }
    }

    /// <summary>Octahedron outline (a waypoint "gem").</summary>
    public static IEnumerable<(V3 A, V3 B)> Diamond(V3 c, double s)
    {
        V3[] v = [c + new V3(s, 0, 0), c + new V3(0, 0, s), c + new V3(-s, 0, 0), c + new V3(0, 0, -s)];
        V3 top = c + new V3(0, s * 1.4, 0), bottom = c - new V3(0, s * 1.4, 0);
        for (int i = 0; i < 4; i++)
        {
            yield return (v[i], v[(i + 1) % 4]);
            yield return (v[i], top);
            yield return (v[i], bottom);
        }
    }

    /// <summary>Three axis crosshair (something too small to draw).</summary>
    public static IEnumerable<(V3 A, V3 B)> Cross(V3 c, double s)
    {
        yield return (c - new V3(s, 0, 0), c + new V3(s, 0, 0));
        yield return (c - new V3(0, s, 0), c + new V3(0, s, 0));
        yield return (c - new V3(0, 0, s), c + new V3(0, 0, s));
    }

    /// <summary>Box outline of local box [min, max] placed by <paramref name="toMap"/>.</summary>
    public static IEnumerable<(V3 A, V3 B)> Box(V3 min, V3 max, Func<V3, V3> toMap)
    {
        V3 P(int i) => toMap(new V3((i & 1) == 0 ? min.X : max.X, (i & 2) == 0 ? min.Y : max.Y, (i & 4) == 0 ? min.Z : max.Z));
        int[,] e = { { 0, 1 }, { 2, 3 }, { 4, 5 }, { 6, 7 }, { 0, 2 }, { 1, 3 }, { 4, 6 }, { 5, 7 }, { 0, 4 }, { 1, 5 }, { 2, 6 }, { 3, 7 } };
        for (int i = 0; i < 12; i++)
            yield return (P(e[i, 0]), P(e[i, 1]));
    }

    // ------------------------------------------------------------------ rocks

    private static readonly (V3[] Verts, (int, int)[] Edges)[] Spheres = [Icosphere(0), Icosphere(1)];

    /// <summary>
    /// A low poly rock: an icosphere (level 0: 30 edges, 1: 120 edges) with every vertex pushed in or out by a noise
    /// that depends on <paramref name="seed"/>, so each asteroid keeps its own shape between frames.
    /// </summary>
    public static IEnumerable<(V3 A, V3 B)> Rock(V3 center, V3 radii, int level, int seed, double roughness = 0.2)
    {
        var (verts, edges) = Spheres[System.Math.Clamp(level, 0, Spheres.Length - 1)];
        var p = new V3[verts.Length];
        for (int i = 0; i < verts.Length; i++)
        {
            double k = 1 + roughness * (Hash01(seed, i) * 2 - 1);
            p[i] = center + V3.Mul(verts[i], radii) * k;
        }
        foreach (var (a, b) in edges)
            yield return (p[a], p[b]);
    }

    /// <summary>Latitude and longitude lines of a sphere (planets).</summary>
    public static IEnumerable<(V3 A, V3 B)> Globe(V3 center, double r, int meridians, int parallels, int segments)
    {
        for (int m = 0; m < meridians; m++)
        {
            double phi = m * System.Math.PI / meridians;
            V3 n = new(System.Math.Cos(phi), 0, System.Math.Sin(phi));
            foreach (var s in Circle(center, n, r, segments))
                yield return s;
        }
        for (int k = 1; k <= parallels; k++)
        {
            double lat = -System.Math.PI / 2 + k * System.Math.PI / (parallels + 1);
            foreach (var s in Circle(center + new V3(0, r * System.Math.Sin(lat), 0), V3.UnitY, r * System.Math.Cos(lat), segments))
                yield return s;
        }
    }

    public static int Seed(string id)
    {
        unchecked
        {
            int h = (int)2166136261;
            foreach (char c in id)
                h = (h ^ c) * 16777619;
            return h;
        }
    }

    private static double Hash01(int seed, int i)
    {
        unchecked
        {
            uint h = (uint)seed * 0x9E3779B1u ^ (uint)i * 0x85EBCA77u;
            h ^= h >> 15;
            h *= 0x2C1B3C6Du;
            h ^= h >> 12;
            h *= 0x297A2D39u;
            h ^= h >> 15;
            return (h & 0xFFFFFF) / (double)0x1000000;
        }
    }

    private static (V3[] Verts, (int, int)[] Edges) Icosphere(int level)
    {
        double t = (1 + System.Math.Sqrt(5)) / 2;
        var verts = new List<V3>
        {
            new(-1, t, 0), new(1, t, 0), new(-1, -t, 0), new(1, -t, 0),
            new(0, -1, t), new(0, 1, t), new(0, -1, -t), new(0, 1, -t),
            new(t, 0, -1), new(t, 0, 1), new(-t, 0, -1), new(-t, 0, 1),
        };
        for (int i = 0; i < verts.Count; i++)
            verts[i] = verts[i].Normalized();
        var faces = new List<(int, int, int)>
        {
            (0, 11, 5), (0, 5, 1), (0, 1, 7), (0, 7, 10), (0, 10, 11), (1, 5, 9), (5, 11, 4), (11, 10, 2), (10, 7, 6), (7, 1, 8),
            (3, 9, 4), (3, 4, 2), (3, 2, 6), (3, 6, 8), (3, 8, 9), (4, 9, 5), (2, 4, 11), (6, 2, 10), (8, 6, 7), (9, 8, 1),
        };
        for (int l = 0; l < level; l++)
        {
            var mid = new Dictionary<(int, int), int>();
            int Mid(int a, int b)
            {
                var key = a < b ? (a, b) : (b, a);
                if (!mid.TryGetValue(key, out int m))
                {
                    m = verts.Count;
                    verts.Add(((verts[a] + verts[b]) / 2).Normalized());
                    mid[key] = m;
                }
                return m;
            }
            var next = new List<(int, int, int)>();
            foreach (var (a, b, c) in faces)
            {
                int ab = Mid(a, b), bc = Mid(b, c), ca = Mid(c, a);
                next.Add((a, ab, ca));
                next.Add((b, bc, ab));
                next.Add((c, ca, bc));
                next.Add((ab, bc, ca));
            }
            faces = next;
        }
        var edges = new HashSet<(int, int)>();
        foreach (var (a, b, c) in faces)
        {
            edges.Add(a < b ? (a, b) : (b, a));
            edges.Add(b < c ? (b, c) : (c, b));
            edges.Add(c < a ? (c, a) : (a, c));
        }
        return (verts.ToArray(), edges.ToArray());
    }
}
