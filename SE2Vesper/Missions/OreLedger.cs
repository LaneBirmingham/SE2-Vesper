using SE2Vesper.Math;
using SE2Vesper.Ships;

namespace SE2Vesper.Missions;

/// <summary>One ore deposit found during a mission (several detections of the same deposit merge into one).</summary>
public sealed class OreFind
{
    public required int Number { get; init; }
    public required string Ore { get; init; }
    public required string MaterialId { get; init; }
    public V3 Center { get; set; }
    public double Size { get; set; }
    public double FirstSeen { get; init; }
    public double LastSeen { get; set; }
    public int Detections { get; set; }
    /// <summary>Distance from the drone when first detected.</summary>
    public double DetectedFrom { get; init; }
}

/// <summary>Merges detections into finds: same ore within <see cref="MergeDistance"/> (or the deposits overlap).</summary>
public sealed class OreLedger
{
    public const double MergeDistance = 30;
    private readonly List<OreFind> _finds = [];

    public IReadOnlyList<OreFind> Finds => _finds;

    /// <summary>Adds a detection. Returns the find when it is new, null when it merged into a known one.</summary>
    public OreFind? Add(OreDeposit d, double time, V3 dronePosition)
    {
        foreach (var f in _finds)
        {
            if (f.Ore != d.Ore)
                continue;
            if (V3.Distance(f.Center, d.Center) <= System.Math.Max(MergeDistance, f.Size + d.Size))
            {
                // Running mean of the centers; keep the largest extent seen.
                f.Detections++;
                f.Center = f.Center + (d.Center - f.Center) / f.Detections;
                f.Size = System.Math.Max(f.Size, d.Size);
                f.LastSeen = time;
                return null;
            }
        }
        var find = new OreFind
        {
            Number = _finds.Count + 1, Ore = d.Ore, MaterialId = d.MaterialId, Center = d.Center, Size = d.Size,
            FirstSeen = time, LastSeen = time, Detections = 1, DetectedFrom = V3.Distance(dronePosition, d.Center),
        };
        _finds.Add(find);
        return find;
    }

    /// <summary>Ore name to number of finds.</summary>
    public IReadOnlyDictionary<string, int> Summary() =>
        _finds.GroupBy(f => f.Ore).OrderByDescending(g => g.Count()).ToDictionary(g => g.Key, g => g.Count());
}
