using SE2Vesper.Math;

namespace SE2Vesper.Planning;

/// <summary>A survey pattern: directions out of the body's center, in flying order.</summary>
public sealed record SurveyPattern
{
    public required V3 Center { get; init; }
    /// <summary>Radius of the surface the coverage was computed for.</summary>
    public required double SurfaceRadius { get; init; }
    public required double Standoff { get; init; }
    public required double DetectorRange { get; init; }
    /// <summary>Unit directions from <see cref="Center"/>; waypoint k sits at Center + Directions[k] * (surface + standoff).</summary>
    public required IReadOnlyList<V3> Directions { get; init; }
    /// <summary>Angular radius (radians) of the surface patch one waypoint sees.</summary>
    public required double CoverageAngle { get; init; }
    /// <summary>Estimated share of the requested cap the waypoints cover (below 1 when capped by max waypoints).</summary>
    public required double Coverage { get; init; }
    public string? Warning { get; init; }

    public double ShellRadius => SurfaceRadius + Standoff;
    public V3 Waypoint(int k) => Center + Directions[k] * ShellRadius;
}

/// <summary>
/// Plans a survey as rings of latitude around a pole that points at the drone (or a chosen point), flown as a snake
/// from the near pole outwards, so the tour starts right in front of the drone and neighbouring waypoints are close.
/// </summary>
public static class SurveyPlanner
{
    /// <summary>Share of the detector range planned with (the edge of the range is unreliable).</summary>
    public const double RangeMargin = 0.9;

    public static SurveyPattern Plan(V3 center, double surfaceRadius, double standoff, double detectorRange, V3 pole,
        double capDegrees = 180, int maxWaypoints = 80)
    {
        double R = System.Math.Max(surfaceRadius, 1);
        double s = System.Math.Max(standoff, 1);
        double D = detectorRange * RangeMargin;
        V3 p = (pole - center).Normalized();
        if (p.LengthSquared < 0.5)
            p = V3.Up;
        double cap = System.Math.Clamp(capDegrees, 1, 180) * System.Math.PI / 180;
        string? warning = null;

        if (D <= s)
        {
            // The detector cannot reach the surface from this height: fly the pattern anyway (pointless but harmless)
            // with a tight spacing and say so.
            warning = $"standoff {s:0} m is beyond the detector range {detectorRange:0} m: nothing will be detected";
        }
        double theta = CoverageAngle(R, s, D);
        if (theta >= cap)
        {
            return new SurveyPattern
            {
                Center = center, SurfaceRadius = R, Standoff = s, DetectorRange = detectorRange,
                Directions = [p], CoverageAngle = theta, Coverage = 1, Warning = warning,
            };
        }

        double spacing = System.Math.Max(theta * 1.3, 0.01);
        var dirs = Rings(p, cap, spacing);
        double coverage = 1;
        if (dirs.Count > maxWaypoints)
        {
            // Spread the allowed waypoints wider; coverage drops with the area each one can actually see.
            double lo = spacing, hi = System.Math.PI;
            for (int i = 0; i < 40; i++)
            {
                double m = (lo + hi) / 2;
                if (Rings(p, cap, m).Count > maxWaypoints)
                    lo = m;
                else
                    hi = m;
            }
            spacing = hi;
            dirs = Rings(p, cap, spacing);
            coverage = System.Math.Clamp(System.Math.Pow(theta * 1.3 / spacing, 2), 0, 1);
            warning ??= $"{maxWaypoints} waypoints cover about {coverage * 100:0.#}% of the surface; raise max_waypoints, lower the cap or fly closer for full coverage";
        }
        return new SurveyPattern
        {
            Center = center, SurfaceRadius = R, Standoff = s, DetectorRange = detectorRange,
            Directions = dirs, CoverageAngle = theta, Coverage = coverage, Warning = warning,
        };
    }

    /// <summary>
    /// Half-angle (seen from the center) of the surface patch within range <paramref name="range"/> of a point
    /// <paramref name="standoff"/> above a sphere of radius <paramref name="radius"/>.
    /// </summary>
    public static double CoverageAngle(double radius, double standoff, double range)
    {
        double rs = radius + standoff;
        if (range <= standoff)
            return 0.02; // see SurveyPattern.Warning
        double cos = (rs * rs + radius * radius - range * range) / (2 * rs * radius);
        return System.Math.Acos(System.Math.Clamp(cos, -1, 1));
    }

    private static List<V3> Rings(V3 pole, double cap, double spacing)
    {
        V3 e1 = pole.AnyPerpendicular();
        V3 e2 = V3.Cross(pole, e1);
        int rings = System.Math.Max(1, (int)System.Math.Ceiling(cap / spacing));
        double step = cap / rings;
        var dirs = new List<V3> { pole };
        double lastLon = 0;
        for (int j = 1; j <= rings; j++)
        {
            double phi = j * step;
            if (phi > System.Math.PI - 1e-6)
            {
                dirs.Add(-pole);
                break;
            }
            int n = System.Math.Max(1, (int)System.Math.Ceiling(2 * System.Math.PI * System.Math.Sin(phi) / spacing));
            double dl = 2 * System.Math.PI / n;
            // Start each ring next to where the previous one ended, alternate the direction (snake).
            int sign = j % 2 == 1 ? 1 : -1;
            for (int k = 0; k < n; k++)
            {
                double lon = lastLon + sign * k * dl;
                dirs.Add(System.Math.Cos(phi) * pole + System.Math.Sin(phi) * (System.Math.Cos(lon) * e1 + System.Math.Sin(lon) * e2));
            }
            lastLon += sign * (n - 1) * dl;
        }
        return dirs;
    }

    /// <summary>Length of the tour over the shell (straight legs), from the first waypoint.</summary>
    public static double TourLength(SurveyPattern p)
    {
        double len = 0;
        for (int k = 1; k < p.Directions.Count; k++)
            len += V3.Distance(p.Waypoint(k - 1), p.Waypoint(k));
        return len;
    }
}
