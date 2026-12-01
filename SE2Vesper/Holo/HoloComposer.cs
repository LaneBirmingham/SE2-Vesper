using System.Globalization;
using SE2Vesper.Math;
using SE2Vesper.Missions;
using SE2Vesper.Ships;

namespace SE2Vesper.Holo;

/// <summary>
/// A holo table as the game binding finds it: a block named "...Holo..." (the emitter), standing on or next to a
/// Table block when there is one. All placement is in the grid's frame so it follows a moving ship.
/// </summary>
public sealed record HoloTableInfo
{
    /// <summary>The emitter block's id.</summary>
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string GridId { get; init; }
    public required string GridName { get; init; }
    public required V3 GridPosition { get; init; }
    public required Q GridOrientation { get; init; }
    /// <summary>Center of the surface the hologram stands on (the table top), grid local meters.</summary>
    public required V3 TopLocal { get; init; }
    /// <summary>Table frame relative to the grid: its Y axis points up out of the table top.</summary>
    public required Q TableLocal { get; init; }
    /// <summary>Hologram radius that fits the table (the style can override it).</summary>
    public double SizeHint { get; init; } = 0.6;
    /// <summary>The hologram stands on a Table block (false: above the emitter block itself).</summary>
    public bool OnTable { get; init; }
    /// <summary>The emitter has a screen for the status board.</summary>
    public bool HasScreen { get; init; }

    public V3 Up => GridOrientation * (TableLocal * V3.UnitY);
    public Q Table => GridOrientation * TableLocal;
    public V3 Top => GridPosition + GridOrientation * TopLocal;
}

/// <summary>A grid in the map. <see cref="Shape"/> null: drawn as a marker.</summary>
public sealed record HoloGrid
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required V3 Position { get; init; }
    public Q Orientation { get; init; } = Q.Identity;
    public double Radius { get; init; } = 5;
    public bool IsStatic { get; init; }
    public GridShape? Shape { get; init; }
}

/// <summary>A mission plan waiting for the go (set by mission.check): at most one per drone.</summary>
public sealed record HoloProposal
{
    public required string Name { get; init; }
    public required PlanGeometry Plan { get; init; }
    public required MissionCheckReport Report { get; init; }
    public double Created { get; init; }
}

/// <summary>A running (or just finished) mission as the hologram shows it.</summary>
public sealed record HoloMission
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string DroneId { get; init; }
    public required MissionState State { get; init; }
    public int Step { get; init; }
    public int StepCount { get; init; }
    public string? Activity { get; init; }
    public string? Progress { get; init; }
    public PlanGeometry? Plan { get; init; }
    public IReadOnlyList<V3> Trail { get; init; } = [];
    public IReadOnlyList<(string Ore, V3 Center)> Finds { get; init; } = [];
    public bool Active => State is MissionState.Starting or MissionState.Running or MissionState.Paused or MissionState.Returning;
}

/// <summary>A fixed view (holo.focus): what the hologram centers on and how far it reaches.</summary>
public sealed record HoloFocus(V3 Center, double Radius, string Label)
{
    /// <summary>Centered on the table itself (it follows the table's ship) instead of <see cref="Center"/>.</summary>
    public bool OnTable { get; init; }
}

public sealed record HoloInput
{
    public required HoloTableInfo Table { get; init; }
    public IReadOnlyList<Obstacle> Bodies { get; init; } = [];
    public IReadOnlyList<HoloGrid> Grids { get; init; } = [];
    /// <summary>Plans waiting for the go, one per drone (several ships can be planned at once).</summary>
    public IReadOnlyList<HoloProposal> Proposals { get; init; } = [];
    public IReadOnlyList<HoloMission> Missions { get; init; } = [];
    public HoloFocus? Focus { get; init; }
    /// <summary>The table's scan range: what Vesper knows of asteroids (drawn as a sphere at its edge).</summary>
    public ScanZone? Zone { get; init; }
    /// <summary>Bodies known from an earlier scan but not in any table's scan now: drawn faint.</summary>
    public IReadOnlySet<string>? Stale { get; init; }
}

/// <summary>The part of the world the hologram shows.</summary>
public readonly record struct HoloView(V3 Center, double Radius);

/// <summary>Builds the hologram scene: a stylized scale model of the space around a table, with plans on top.</summary>
public static class HoloComposer
{
    public const double DefaultRange = 1500;
    public const double MinRange = 150;
    /// <summary>Line budget per table (each line is one quad for the renderer).</summary>
    public const int MaxLines = 6000;
    /// <summary>Grids drawn as models (the nearest); farther ones are markers, merged where they crowd.</summary>
    public const int MaxGrids = 40;
    public const int MaxMarkers = 400;
    /// <summary>Markers closer than this on the hologram (times its radius) merge into one.</summary>
    public const double MergeCell = 0.035;
    public const int MaxLabels = 24;

    public static double Radius(HoloTableInfo table, HoloStyle style) =>
        style.Radius > 0 ? System.Math.Clamp(style.Radius, 0.1, 10) : table.SizeHint;

    /// <summary>Distance from the hologram center down to the table top (<see cref="HoloStyle.Height"/>).</summary>
    public static double Base(HoloTableInfo table, HoloStyle style) =>
        style.Height > 0 ? System.Math.Clamp(style.Height, 0.05, 10) : Radius(table, style) * 0.5 + 0.05;

    /// <summary>The hologram center in grid local meters.</summary>
    public static V3 AnchorLocal(HoloTableInfo table, HoloStyle style) =>
        table.TopLocal + table.TableLocal * V3.UnitY * Base(table, style);

    /// <summary>
    /// What to show: the focus when set, otherwise everything that matters (the table's own ship, the proposed plans,
    /// running missions), fitted and rounded to a "nice" range so the view does not breathe while drones fly.
    /// </summary>
    public static HoloView View(HoloTableInfo table, IReadOnlyList<HoloProposal> proposals, IReadOnlyList<HoloMission> missions,
        HoloFocus? focus, double idleRange = DefaultRange)
    {
        if (focus is not null)
            return new HoloView(focus.OnTable ? table.Top : focus.Center, System.Math.Max(MinRange / 10, focus.Radius));
        var items = new List<(V3 P, double R)> { (table.GridPosition, 0) };
        bool any = false;
        foreach (var proposal in proposals)
        {
            any = true;
            items.AddRange(proposal.Plan.AllPoints().Select(p => (p, 0.0)));
            items.AddRange(proposal.Plan.Bodies.Select(b => (b.Center, b.Radius)));
        }
        foreach (var m in missions.Where(m => m.Active))
        {
            any = true;
            if (m.Trail.Count > 0)
                items.Add((m.Trail[^1], 0));
            if (m.Plan is { } plan)
            {
                items.AddRange(plan.AllPoints().Select(p => (p, 0.0)));
                items.AddRange(plan.Bodies.Select(b => (b.Center, b.Radius)));
            }
        }
        if (!any)
            return new HoloView(Snap(table.GridPosition, Nice(idleRange)), Nice(idleRange));
        V3 min = items[0].P, max = items[0].P;
        foreach (var (p, r) in items)
        {
            min = V3.Min(min, p - V3.One * r);
            max = V3.Max(max, p + V3.One * r);
        }
        V3 c = (min + max) / 2;
        double radius = items.Max(i => V3.Distance(c, i.P) + i.R) * 1.15;
        radius = Nice(System.Math.Max(MinRange, radius));
        return new HoloView(Snap(c, radius), radius);
    }

    /// <summary>Rounds up to 1, 1.5, 2, 3, 5 or 7.5 times a power of ten.</summary>
    public static double Nice(double x)
    {
        if (!(x > 0))
            return 1;
        double p = System.Math.Pow(10, System.Math.Floor(System.Math.Log10(x)));
        foreach (double m in (double[])[1, 1.5, 2, 3, 5, 7.5, 10])
        {
            if (m * p >= x * 0.999)
                return m * p;
        }
        return 10 * p;
    }

    private static V3 Snap(V3 c, double radius)
    {
        double g = radius / 16;
        return new V3(System.Math.Round(c.X / g) * g, System.Math.Round(c.Y / g) * g, System.Math.Round(c.Z / g) * g);
    }

    public static HoloScene Compose(HoloInput input, HoloView view, HoloStyle style, GridModelCache? models = null)
    {
        var table = input.Table;
        double R = Radius(table, style);
        double s = R / view.Radius;
        V3 c = view.Center;
        V3 M(V3 world) => (world - c) * s;
        var lines = new List<HoloLine>();
        var labels = new List<HoloLabel>();
        bool Room() => lines.Count < MaxLines;
        void Label(V3 p, string text, HoloColor color, HoloLayer layer = HoloLayer.Map, float scale = 1f)
        {
            if (labels.Count < MaxLabels)
                labels.Add(new HoloLabel(p, text, color, layer, scale));
        }
        void AddAll(IEnumerable<(V3 A, V3 B)> segs, HoloColor col, float width = 1f, float dash = 0f, float flow = 0f)
        {
            foreach (var (a, b) in segs)
            {
                if (!Room())
                    return;
                HoloShapes.Add(lines, a, b, col, R, width, dash, flow);
            }
        }

        var active = input.Missions.Where(m => m.Active).ToList();
        // (plan, its proposal when it waits for the go: null for a flying mission's plan)
        var plans = new List<(PlanGeometry Plan, HoloProposal? Proposal)>();
        plans.AddRange(input.Proposals.Select(p => (p.Plan, (HoloProposal?)p)));
        plans.AddRange(active.Where(m => m.Plan is not null).Select(m => (m.Plan!, (HoloProposal?)null)));
        var droneIds = plans.Select(p => p.Plan.DroneId).Concat(input.Missions.Select(m => m.DroneId)).ToHashSet();

        // ---- the frame: emitter rings, beams, glass
        DrawFrame(lines, R, Base(table, style));

        // ---- plans first: they matter most when the budget runs out
        foreach (var (plan, prop) in plans)
        {
            bool proposed = prop is not null;
            var mission = proposed ? null : active.FirstOrDefault(m => ReferenceEquals(m.Plan, plan));
            bool ok = prop is null || prop.Report.Ok;
            foreach (var leg in plan.Legs)
            {
                HoloColor col;
                float width = 1.3f, dash = 0, flow = 0;
                if (proposed)
                {
                    col = ok ? HoloPalette.Proposed : HoloPalette.Warning;
                    dash = (float)(R * 0.06);
                    flow = (float)(R * 0.08);
                    if (leg.Kind == PlanLegKind.Survey)
                        width = 1.0f;
                }
                else if (leg.Step < mission!.Step)
                {
                    col = HoloPalette.Done;
                    width = 0.8f;
                }
                else if (leg.Step == mission.Step)
                {
                    col = HoloPalette.Active;
                    width = 1.5f;
                }
                else
                {
                    col = HoloPalette.Active.Fade(0.55);
                    dash = (float)(R * 0.05);
                }
                if (leg.Kind == PlanLegKind.Coast)
                {
                    // Drifting with dampeners off: a thin, fine-dashed, fainter line (nothing flies it).
                    col = col.Fade(0.6);
                    width = 0.8f;
                    dash = (float)(R * 0.025);
                    flow = 0;
                }
                var pts = leg.Points.Select(M).ToList();
                for (int i = 1; i < pts.Count && Room(); i++)
                    HoloShapes.Add(lines, pts[i - 1], pts[i], col, R, width, dash, flow);
            }
            var pointColor = proposed ? (ok ? HoloPalette.Proposed : HoloPalette.Warning) : HoloPalette.Active;
            foreach (var pt in plan.Points)
            {
                double size = pt.Kind == PlanPointKind.Waypoint ? R * 0.01 : R * 0.022;
                var col = pt.Kind == PlanPointKind.Waypoint ? pointColor.Fade(0.6) : pointColor;
                if (!proposed && pt.Step < mission!.Step)
                    col = HoloPalette.Done;
                V3 m = M(pt.Position);
                if (m.Length > R)
                    continue;
                AddAll(HoloShapes.Diamond(m, size), col, 0.9f);
                if (pt.Kind is PlanPointKind.Mark && pt.Label is { } l)
                    Label(m + new V3(0, R * 0.05, 0), l.ToUpperInvariant(), col, HoloLayer.Map, 0.8f);
            }
        }

        // ---- trails of the drones out flying
        foreach (var m in active)
        {
            var t = m.Trail;
            for (int i = 1; i < t.Count && Room(); i++)
            {
                double age = (double)i / t.Count; // 0 old .. 1 new
                HoloShapes.Add(lines, M(t[i - 1]), M(t[i]), HoloPalette.Trail.Fade(0.2 + 0.8 * age), R, 1.1f);
            }
        }

        // ---- ore finds
        int oreLabels = 0;
        foreach (var m in input.Missions)
        {
            foreach (var (ore, center) in m.Finds)
            {
                V3 p = M(center);
                if (p.Length > R || !Room())
                    continue;
                AddAll(HoloShapes.Diamond(p, R * 0.014), HoloPalette.Ore, 1.1f);
                if (oreLabels++ < 10)
                    Label(p + new V3(0, R * 0.035, 0), ore.ToUpperInvariant(), HoloPalette.Ore, HoloLayer.Map, 0.75f);
            }
        }

        // ---- the scan range: a sphere around the table, where its edge crosses the view
        var zone = input.Zone;
        if (zone is not null)
        {
            double dz = V3.Distance(zone.Center, c);
            if (dz - view.Radius < zone.Radius && dz + view.Radius > zone.Radius)
            {
                V3 mz = M(zone.Center);
                double rz = zone.Radius * s;
                AddAll(HoloShapes.Globe(mz, rz, 6, 3, 72), HoloPalette.Range, 0.8f, (float)(R * 0.03));
                AddAll(HoloShapes.Circle(mz, V3.UnitY, rz, 144), HoloPalette.Range.Fade(1.6), 1.0f);
                V3 flat = new(-mz.X, 0, -mz.Z);
                V3[] spots = [mz + new V3(0, rz, 0), mz + (flat.LengthSquared > 1e-12 ? flat.Normalized() : V3.UnitX) * rz];
                foreach (var spot in spots)
                {
                    if (spot.Length < R * 0.95)
                    {
                        Label(spot + new V3(0, R * 0.03, 0), $"SCAN RANGE {Distance(zone.Radius).ToUpperInvariant()}", HoloPalette.Range.Fade(3), HoloLayer.Map, 0.7f);
                        break;
                    }
                }
            }
        }
        var stale = input.Stale;

        // ---- bodies: asteroids as low poly rocks, planets as globes; small far rocks as crosses, merged where they crowd
        var targets = plans.SelectMany(p => p.Plan.Bodies.Select(b => (b, p.Proposal))).ToList();
        var rockMarks = new Markers(R * MergeCell);
        foreach (var body in input.Bodies.OrderBy(b => V3.Distance(b.Center, c) - b.Radius))
        {
            if (!Room())
                break;
            if (V3.Distance(body.Center, c) - body.Radius > view.Radius * 1.05)
                continue;
            V3 m = M(body.Center);
            var target = targets.FirstOrDefault(t => V3.Distance(t.b.Center, body.Center) < System.Math.Max(1, body.Radius * 0.05));
            double outside = stale is not null && stale.Contains(body.Id) ? 0.4 : 1;
            HoloColor col = target.b is null ? HoloPalette.Rock.Fade(outside)
                : target.Proposal is { } tp ? (tp.Report.Ok ? HoloPalette.Proposed : HoloPalette.Warning).Fade(0.85)
                : HoloPalette.Active.Fade(0.85);
            if (body.Kind == ObstacleKind.Planet)
            {
                AddAll(HoloShapes.Globe(m, body.Radius * s, 12, 7, 72), target.b is null ? HoloPalette.Planet.Fade(outside) : col, 0.8f);
                continue;
            }
            V3 radii = body.HalfExtents is { } he ? he * 0.8 : V3.One * (body.Radius * 0.5);
            double rh = System.Math.Max(radii.X, System.Math.Max(radii.Y, radii.Z)) * s;
            if (rh < R * 0.012)
            {
                if (target.b is null)
                {
                    if (m.Length <= R)
                        rockMarks.Add(m, outside < 1);
                }
                else
                {
                    AddAll(HoloShapes.Cross(m, R * 0.008), col, 0.8f);
                }
                continue;
            }
            AddAll(HoloShapes.Rock(m, radii * s, rh > R * 0.05 ? 1 : 0, HoloShapes.Seed(body.Id), 0.28), col, target.b is null ? 0.9f : 1.2f);
            if (target.b is not null)
                Label(m + new V3(0, rh * 1.15 + R * 0.03, 0), BodyName(target.b.Name), col, HoloLayer.Map, 0.85f);
        }

        foreach (var mk in rockMarks.All())
        {
            if (!Room())
                break;
            var col = (mk.Count > 1 ? HoloPalette.Rock : HoloPalette.RockFar).Fade(mk.Outside ? 0.4 : 1);
            AddAll(HoloShapes.Cross(mk.Center, R * 0.008 * (1 + 0.45 * System.Math.Log2(mk.Count))), col, mk.Count > 1 ? 1f : 0.8f);
        }

        // ---- grids: the table's own ship, drones, stations, other ships; small far ones merge where they crowd
        V3 ownOffset = M(table.GridPosition);
        var gridMarks = new Markers(R * MergeCell);
        int drawn = 0;
        foreach (var g in input.Grids.OrderBy(g => g.Id == table.GridId ? -1 : V3.Distance(g.Position, c)).Take(MaxMarkers))
        {
            if (!Room())
                break;
            bool own = g.Id == table.GridId;
            if (!own && V3.Distance(g.Position, c) - g.Radius > view.Radius)
                continue;
            bool drone = droneIds.Contains(g.Id);
            HoloColor col = own ? HoloPalette.Own : drone ? HoloPalette.Drone : g.IsStatic ? HoloPalette.Station : HoloPalette.Ship;
            double display = g.Radius * 2 * s;
            V3 m = M(g.Position);
            if (!own && !drone && (drawn >= MaxGrids || display < R * 0.02))
            {
                if (m.Length <= R)
                    gridMarks.Add(m, false, g.IsStatic);
                continue;
            }
            drawn++;
            GridModel? model = null;
            if (g.Shape is { } shape && display >= R * 0.02)
            {
                int cells = (int)System.Math.Clamp(display / (R * 0.03), 1, GridModel.MaxCellsPerAxis);
                model = models is not null ? models.Get(g.Id, shape, cells) : GridModel.Build(shape.Boxes, cells);
            }
            if (model is null || model.Edges.Count == 0)
            {
                AddAll(HoloShapes.Diamond(m, R * (own ? 0.018 : 0.012)), col, own ? 1.3f : 1f);
            }
            else if (own)
            {
                // Grid local edges, drawn with the grid's live orientation (no jitter against the table).
                foreach (var (a, b) in model.Edges)
                {
                    if (!Room())
                        break;
                    lines.Add(new HoloLine(a * s, b * s, col, HoloLayer.Own, 1.1f));
                }
            }
            else
            {
                Q q = g.Orientation;
                V3 pos = g.Position;
                AddAll(model.Edges.Select(e => (M(pos + q * e.A), M(pos + q * e.B))), col, droneIds.Contains(g.Id) ? 1.2f : 0.9f);
            }
            if (own)
                Label(m + new V3(0, System.Math.Max(display * 0.6, R * 0.04), 0), g.Name.ToUpperInvariant(), col, HoloLayer.Map, 0.8f);
            else if (droneIds.Contains(g.Id))
                Label(m + new V3(0, System.Math.Max(display * 0.6, R * 0.04), 0), g.Name.ToUpperInvariant(), col, HoloLayer.Map, 0.8f);
        }
        foreach (var mk in gridMarks.All())
        {
            if (!Room())
                break;
            var col = (mk.Static ? HoloPalette.Station : HoloPalette.Ship).Fade(mk.Outside ? 0.4 : 1);
            AddAll(HoloShapes.Diamond(mk.Center, R * (mk.Count > 1 ? 0.016 : 0.012)), col, mk.Count > 1 ? 1.1f : 1f);
            if (mk.Count > 1)
                Label(mk.Center + new V3(0, R * 0.035, 0), $"{mk.Count} GRIDS", col, HoloLayer.Map, 0.6f);
        }

        // ---- titles (table frame, above the hologram) and the scale
        var (headline, detail, status) = Describe(input, view, active, zone);
        double b0 = Base(table, style);
        var headColor = input.Proposals.Count > 0 ? (input.Proposals.All(p => p.Report.Ok) ? HoloPalette.Proposed : HoloPalette.Warning)
            : active.Count > 0 ? HoloPalette.Active : HoloPalette.Text;
        Label(new V3(0, R * 1.14, 0), "VESPER  //  TACTICAL", HoloPalette.Text, HoloLayer.Frame, 1.0f);
        Label(new V3(0, R * 1.04, 0), headline, headColor, HoloLayer.Frame, 0.9f);
        if (detail.Length > 0)
            Label(new V3(0, R * 0.95, 0), detail, HoloPalette.Text.Fade(0.8), HoloLayer.Frame, 0.75f);
        Label(new V3(R * 0.97, -b0 + 0.03, 0), $"R {Distance(view.Radius)}", HoloPalette.Frame, HoloLayer.Frame, 0.7f);

        // Nothing below the table top: the ball dips into the table when the hologram sits low.
        CutBelowTable(lines, labels, table.Up, b0);

        var scene = new HoloScene
        {
            Radius = R, Scale = s, Center = c, ViewRadius = view.Radius, OwnOffset = ownOffset, Base = b0,
            Summary = $"{headline}{(detail.Length > 0 ? " | " + detail : "")} | range {Distance(view.Radius)} | {lines.Count} lines",
            Status = status,
        };
        scene.Lines.AddRange(lines);
        scene.Labels.AddRange(labels);
        return scene;
    }

    /// <summary>Clips the map (world aligned) to the half space above the table top plane.</summary>
    private static void CutBelowTable(List<HoloLine> lines, List<HoloLabel> labels, V3 up, double b)
    {
        V3 n = up.Normalized();
        double min = -b + 0.015;
        for (int i = lines.Count - 1; i >= 0; i--)
        {
            var l = lines[i];
            if (l.Layer != HoloLayer.Map)
                continue;
            double da = V3.Dot(l.A, n) - min, db = V3.Dot(l.B, n) - min;
            if (da >= 0 && db >= 0)
                continue;
            if (da < 0 && db < 0)
            {
                lines.RemoveAt(i);
                continue;
            }
            V3 cut = V3.Lerp(l.A, l.B, da / (da - db));
            lines[i] = da < 0 ? l with { A = cut } : l with { B = cut };
        }
        labels.RemoveAll(t => t.Layer == HoloLayer.Map && V3.Dot(t.P, n) < min);
    }

    /// <summary>Emitter rings on the table top, beams up into the hologram, its "glass".</summary>
    private static void DrawFrame(List<HoloLine> lines, double R, double b)
    {
        void Ring(double y, double r, HoloColor col, int segs, float width = 1f, float dash = 0f)
        {
            foreach (var (p, q) in HoloShapes.Circle(new V3(0, y, 0), V3.UnitY, r, segs))
                lines.Add(new HoloLine(p, q, col, HoloLayer.Frame, width, dash));
        }
        double top = -b + 0.01;
        Ring(top, R * 0.95, HoloPalette.Frame, 72, 1.2f);
        Ring(top, R * 0.55, HoloPalette.FrameDim, 48);
        Ring(top, R * 0.2, HoloPalette.Frame, 24);
        for (int i = 0; i < 36; i++)
        {
            double t = i * System.Math.PI * 2 / 36;
            double len = i % 9 == 0 ? 0.09 : 0.04;
            V3 d = new(System.Math.Cos(t), 0, System.Math.Sin(t));
            lines.Add(new HoloLine(new V3(0, top, 0) + d * (R * 0.95), new V3(0, top, 0) + d * (R * (0.95 + len)), HoloPalette.Frame, HoloLayer.Frame, 1f));
        }
        // Beams from the emitter up to the bottom of the hologram.
        for (int i = 0; i < 6; i++)
        {
            double t = i * System.Math.PI * 2 / 6 + 0.3;
            V3 d = new(System.Math.Cos(t), 0, System.Math.Sin(t));
            V3 from = new V3(0, top, 0) + d * (R * 0.2);
            double y = -b * 0.45;
            V3 to = new V3(0, y, 0) + d * System.Math.Sqrt(System.Math.Max(0, R * R - y * y));
            lines.Add(new HoloLine(from, to, HoloPalette.FrameDim, HoloLayer.Frame, 0.7f));
        }
        Ring(0, R, HoloPalette.FrameDim, 96, 0.7f, (float)(R * 0.05));
    }

    private static (string Headline, string Detail, string Status) Describe(HoloInput input, HoloView view, List<HoloMission> active, ScanZone? zone)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("# VESPER // TACTICAL");
        string headline, detail = "";
        var props = input.Proposals;
        if (props.Count > 0)
        {
            var blocked = props.FirstOrDefault(p => !p.Report.Ok);
            if (blocked is not null)
            {
                var r = blocked.Report;
                headline = $"PLAN BLOCKED: {blocked.Name.ToUpperInvariant()}";
                detail = r.Errors.Count > 0 ? Clip(r.Errors[0], 60).ToUpperInvariant() : "";
            }
            else if (props.Count == 1)
            {
                var r = props[0].Report;
                headline = $"PROPOSED: {props[0].Name.ToUpperInvariant()}";
                detail = $"{Distance(r.Distance)}  -  ETA {Duration(r.Seconds)}  -  AWAITING YOUR GO";
            }
            else
            {
                headline = $"PROPOSED: {props.Count} PLANS";
                detail = Clip(string.Join(", ", props.Select(p => p.Report.Drone.ToUpperInvariant())), 40)
                         + $"  -  ETA {Duration(props.Max(p => p.Report.Seconds))}  -  AWAITING YOUR GO";
            }
            foreach (var p in props)
            {
                var r = p.Report;
                if (r.Ok)
                {
                    sb.AppendLine($"## PROPOSED: {p.Name}");
                    sb.AppendLine($"**{r.Drone}** - {Distance(r.Distance)}, about {Duration(r.Seconds)}");
                    foreach (var st in r.Steps)
                        sb.AppendLine($"{st.Step}. {st.Summary}");
                    foreach (var w in r.Warnings.Take(3))
                        sb.AppendLine($"- warning: {w}");
                }
                else
                {
                    sb.AppendLine($"## PLAN BLOCKED: {p.Name}");
                    foreach (var e in r.Errors.Take(4))
                        sb.AppendLine($"- {e}");
                }
                sb.AppendLine();
            }
            sb.AppendLine(props.Count > 1 ? "*Awaiting your go: GO flies them all.*" : "*Awaiting your go.*");
        }
        else if (active.Count > 0)
        {
            var m = active[0];
            headline = $"ACTIVE: {m.Name.ToUpperInvariant()}{(active.Count > 1 ? $" +{active.Count - 1}" : "")}";
            detail = $"STEP {m.Step}/{m.StepCount}  -  {(m.Activity ?? m.State.ToString()).ToUpperInvariant()}{(m.Progress is { } pr ? "  -  " + pr.ToUpperInvariant() : "")}";
            foreach (var a in active)
            {
                sb.AppendLine($"## {a.Name} ({a.Id}): {a.State.ToString().ToLowerInvariant()}");
                sb.AppendLine($"Step {a.Step}/{a.StepCount}: {a.Activity}{(a.Progress is { } pp ? $" ({pp})" : "")}");
                if (a.Finds.Count > 0)
                    sb.AppendLine($"Ore found: {string.Join(", ", a.Finds.GroupBy(f => f.Ore).Select(g => $"{g.Key} x{g.Count()}"))}");
            }
        }
        else
        {
            headline = input.Focus is { } f ? $"VIEW: {f.Label.ToUpperInvariant()}" : "STANDING BY";
            var done = input.Missions.LastOrDefault();
            if (done is not null)
            {
                detail = $"LAST: {done.Name.ToUpperInvariant()} {done.State.ToString().ToUpperInvariant()}{(done.Finds.Count > 0 ? $"  -  {done.Finds.Count} ORE FINDS" : "")}";
                sb.AppendLine($"Last mission: {done.Name}, {done.State.ToString().ToLowerInvariant()}");
            }
            sb.AppendLine("## Standing by");
        }
        sb.AppendLine();
        sb.AppendLine($"Range {Distance(view.Radius)}, {input.Bodies.Count(b => b.Kind == ObstacleKind.Asteroid)} asteroids, {input.Grids.Count} grids in view");
        if (zone is not null)
            sb.AppendLine($"Scan range {Distance(zone.Radius)}: asteroids are known only this far from a table (or where one scanned before).");
        return (headline, detail, sb.ToString());
    }

    /// <summary>Asteroids are named by a GUID in the game: show "ASTEROID" for those.</summary>
    /// <summary>A rock's label: its own name when someone gave it one, else "ASTEROID". The game names generated
    /// rocks after what made them (a GUID, "ProceduralAsteroidPrefabGenerator_ServerComposition"...).</summary>
    public static string BodyName(string name) => IsMachineName(name) ? "ASTEROID" : name.ToUpperInvariant();

    private static bool IsMachineName(string name) =>
        string.IsNullOrWhiteSpace(name) || Guid.TryParse(name, out _)
        || name.Contains("Procedural", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith("Composition", StringComparison.OrdinalIgnoreCase)
        || (!name.Contains(' ') && name.Contains('_'));

    private static string Clip(string s, int n) => s.Length <= n ? s : s[..(n - 3)] + "...";

    public static string Distance(double m) => m >= 1000
        ? (m / 1000).ToString(m >= 10_000 ? "0" : "0.#", CultureInfo.InvariantCulture) + " km"
        : m.ToString("0", CultureInfo.InvariantCulture) + " m";

    public static string Duration(double s)
    {
        if (s < 60)
            return $"{s:0} s";
        if (s < 3600)
            return $"{(int)(s / 60)} min {(int)(s % 60)} s";
        return $"{(int)(s / 3600)} h {(int)(s % 3600 / 60)} min";
    }
}

/// <summary>
/// Markers on the hologram that merge where they crowd: points in the same cell (hologram meters) become one, at their
/// centroid, with a count. Keeps a 20 km view of a busy field readable and inside the line budget.
/// </summary>
internal sealed class Markers(double cell)
{
    public sealed record Mark(V3 Center, int Count, bool Outside, bool Static);

    private readonly Dictionary<(long, long, long), (V3 Sum, int Count, bool Outside, bool Static)> _cells = [];

    public void Add(V3 p, bool outside, bool isStatic = false)
    {
        var key = ((long)System.Math.Floor(p.X / cell), (long)System.Math.Floor(p.Y / cell), (long)System.Math.Floor(p.Z / cell));
        _cells[key] = _cells.TryGetValue(key, out var c)
            ? (c.Sum + p, c.Count + 1, c.Outside && outside, c.Static || isStatic)
            : (p, 1, outside, isStatic);
    }

    public IEnumerable<Mark> All() => _cells.Values.Select(c => new Mark(c.Sum / c.Count, c.Count, c.Outside, c.Static));
}

/// <summary>Built grid models by grid, block version and level of detail.</summary>
public sealed class GridModelCache
{
    private readonly Dictionary<(string Id, int Cells), (long Version, GridModel Model)> _cache = [];

    public GridModel Get(string gridId, GridShape shape, int cells)
    {
        // Few LOD steps, so a drone flying away does not rebuild every frame.
        cells = cells <= 2 ? cells : cells <= 4 ? 4 : cells <= 8 ? 8 : cells <= 16 ? 16 : GridModel.MaxCellsPerAxis;
        if (_cache.TryGetValue((gridId, cells), out var hit) && hit.Version == shape.Version)
            return hit.Model;
        var model = GridModel.Build(shape.Boxes, cells);
        _cache[(gridId, cells)] = (shape.Version, model);
        return model;
    }

    public void Clear() => _cache.Clear();
}
