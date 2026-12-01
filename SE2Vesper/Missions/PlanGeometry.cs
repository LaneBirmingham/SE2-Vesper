using SE2Vesper.Math;

namespace SE2Vesper.Missions;

/// <summary>What a leg is; <see cref="Coast"/> is drifting with dampeners off (no input), drawn as a fading line.</summary>
public enum PlanLegKind { Transit, Approach, Survey, Return, Dock, Undock, Coast }

public enum PlanPointKind { Waypoint, Target, Dock, Hold, Mark, Home }

/// <summary>A flown polyline of one mission step (the first point is where the step starts).</summary>
public sealed record PlanLeg(int Step, PlanLegKind Kind, IReadOnlyList<V3> Points);

public sealed record PlanPoint(int Step, PlanPointKind Kind, V3 Position, string? Label = null);

/// <summary>A body the mission works on (the surveyed asteroid), drawn highlighted.</summary>
public sealed record PlanBody(int Step, string Name, V3 Center, double Radius, V3? HalfExtents = null);

/// <summary>
/// Where a mission goes, as planned by <see cref="MissionCheck"/>: what the hologram shows before (proposal) and
/// during (active) a mission. The runner can deviate where it measures the real surface or re-routes.
/// </summary>
public sealed record PlanGeometry
{
    public required string DroneId { get; init; }
    public required V3 Start { get; init; }
    public List<PlanLeg> Legs { get; init; } = [];
    public List<PlanPoint> Points { get; init; } = [];
    public List<PlanBody> Bodies { get; init; } = [];

    public IEnumerable<V3> AllPoints() =>
        Legs.SelectMany(l => l.Points).Concat(Points.Select(p => p.Position)).Append(Start);

    /// <summary>The survey arc between two waypoints on a shell (keeps the line off the rock), as points after a.</summary>
    public static IEnumerable<V3> Arc(V3 center, V3 a, V3 b, double maxStepRad = 0.15)
    {
        V3 da = a - center, db = b - center;
        double ra = da.Length, rb = db.Length;
        if (ra < 1e-6 || rb < 1e-6)
        {
            yield return b;
            yield break;
        }
        V3 ua = da / ra, ub = db / rb;
        double angle = System.Math.Acos(System.Math.Clamp(V3.Dot(ua, ub), -1, 1));
        int n = System.Math.Max(1, (int)System.Math.Ceiling(angle / maxStepRad));
        double sin = System.Math.Sin(angle);
        for (int i = 1; i <= n; i++)
        {
            double t = (double)i / n;
            V3 u = sin < 1e-6 ? V3.Lerp(ua, ub, t).Normalized()
                : ua * (System.Math.Sin((1 - t) * angle) / sin) + ub * (System.Math.Sin(t * angle) / sin);
            yield return center + u * (ra + (rb - ra) * t);
        }
    }
}
