using SE2Vesper.Math;

namespace SE2Vesper.Holo;

/// <summary>An axis aligned box in a grid's local frame (meters), one per block.</summary>
public readonly record struct LocalBox(V3 Min, V3 Max)
{
    public V3 Center => (Min + Max) / 2;
}

/// <summary>A grid's blocks as the game reports them; <see cref="Version"/> changes when blocks change.</summary>
public sealed record GridShape(long Version, IReadOnlyList<LocalBox> Boxes);

/// <summary>
/// A stylized wireframe of a grid: its blocks rasterized into a coarse voxel grid, drawn as the creases of that
/// voxel solid (edges where the surface turns), with collinear runs merged. Reads as a clean "scale model" at any
/// size: a small ship gets a few boxes, a station its silhouette, never one box per block.
/// </summary>
public sealed class GridModel
{
    public required IReadOnlyList<(V3 A, V3 B)> Edges { get; init; }
    public required V3 Min { get; init; }
    public required V3 Max { get; init; }
    /// <summary>Voxel size in meters.</summary>
    public required double Cell { get; init; }
    public int Cells { get; init; }

    public const int MaxCellsPerAxis = 32;

    public static GridModel Build(IReadOnlyList<LocalBox> boxes, int cellsPerAxis)
    {
        if (boxes.Count == 0)
            return new GridModel { Edges = [], Min = V3.Zero, Max = V3.Zero, Cell = 1 };
        V3 min = boxes[0].Min, max = boxes[0].Max;
        foreach (var b in boxes)
        {
            min = V3.Min(min, b.Min);
            max = V3.Max(max, b.Max);
        }
        V3 size = max - min;
        double longest = System.Math.Max(size.X, System.Math.Max(size.Y, size.Z));
        cellsPerAxis = System.Math.Clamp(cellsPerAxis, 1, MaxCellsPerAxis);
        double cell = System.Math.Max(0.25, longest / cellsPerAxis);
        int nx = Dim(size.X, cell), ny = Dim(size.Y, cell), nz = Dim(size.Z, cell);
        // Center the lattice on the bounds so a symmetric ship stays symmetric.
        V3 origin = (min + max) / 2 - new V3(nx, ny, nz) * (cell / 2);
        var occ = new bool[nx, ny, nz];
        int filled = 0;
        foreach (var b in boxes)
        {
            int x0 = Lo(b.Min.X - origin.X, cell), x1 = Hi(b.Max.X - origin.X, cell, nx);
            int y0 = Lo(b.Min.Y - origin.Y, cell), y1 = Hi(b.Max.Y - origin.Y, cell, ny);
            int z0 = Lo(b.Min.Z - origin.Z, cell), z1 = Hi(b.Max.Z - origin.Z, cell, nz);
            bool any = false;
            for (int x = x0; x <= x1; x++)
                for (int y = y0; y <= y1; y++)
                    for (int z = z0; z <= z1; z++)
                    {
                        any = true;
                        if (!occ[x, y, z])
                        {
                            occ[x, y, z] = true;
                            filled++;
                        }
                    }
            if (!any)
            {
                // Smaller than a voxel: the voxel holding its center.
                V3 c = b.Center - origin;
                int x = System.Math.Clamp((int)(c.X / cell), 0, nx - 1), y = System.Math.Clamp((int)(c.Y / cell), 0, ny - 1), z = System.Math.Clamp((int)(c.Z / cell), 0, nz - 1);
                if (!occ[x, y, z])
                {
                    occ[x, y, z] = true;
                    filled++;
                }
            }
        }

        bool O(int x, int y, int z) => x >= 0 && y >= 0 && z >= 0 && x < nx && y < ny && z < nz && occ[x, y, z];
        V3 L(int x, int y, int z) => origin + new V3(x, y, z) * cell;
        var edges = new List<(V3, V3)>();
        // An edge of the lattice is a crease when the four voxels around it are not a flat arrangement:
        // one or three filled (convex / concave corner) or two diagonal ones.
        static bool Crease(bool a, bool b, bool c, bool d)
        {
            int n = (a ? 1 : 0) + (b ? 1 : 0) + (c ? 1 : 0) + (d ? 1 : 0);
            return n == 1 || n == 3 || (n == 2 && a == d);
        }
        // Edges along X: around them voxels (y-1|y, z-1|z), a=(y-1,z-1) b=(y,z-1) c=(y-1,z) d=(y,z).
        for (int y = 0; y <= ny; y++)
            for (int z = 0; z <= nz; z++)
            {
                int start = -1;
                for (int x = 0; x <= nx; x++)
                {
                    bool on = x < nx && Crease(O(x, y - 1, z - 1), O(x, y, z - 1), O(x, y - 1, z), O(x, y, z));
                    if (on && start < 0)
                        start = x;
                    else if (!on && start >= 0)
                    {
                        edges.Add((L(start, y, z), L(x, y, z)));
                        start = -1;
                    }
                }
            }
        for (int x = 0; x <= nx; x++)
            for (int z = 0; z <= nz; z++)
            {
                int start = -1;
                for (int y = 0; y <= ny; y++)
                {
                    bool on = y < ny && Crease(O(x - 1, y, z - 1), O(x, y, z - 1), O(x - 1, y, z), O(x, y, z));
                    if (on && start < 0)
                        start = y;
                    else if (!on && start >= 0)
                    {
                        edges.Add((L(x, start, z), L(x, y, z)));
                        start = -1;
                    }
                }
            }
        for (int x = 0; x <= nx; x++)
            for (int y = 0; y <= ny; y++)
            {
                int start = -1;
                for (int z = 0; z <= nz; z++)
                {
                    bool on = z < nz && Crease(O(x - 1, y - 1, z), O(x, y - 1, z), O(x - 1, y, z), O(x, y, z));
                    if (on && start < 0)
                        start = z;
                    else if (!on && start >= 0)
                    {
                        edges.Add((L(x, y, start), L(x, y, z)));
                        start = -1;
                    }
                }
            }
        return new GridModel { Edges = edges, Min = min, Max = max, Cell = cell, Cells = filled };
    }

    private static int Dim(double extent, double cell) => System.Math.Clamp((int)System.Math.Ceiling(extent / cell - 1e-6), 1, MaxCellsPerAxis + 1);

    // Voxels whose centers lie inside [lo, hi] (relative to the lattice origin).
    private static int Lo(double lo, double cell) => System.Math.Max(0, (int)System.Math.Ceiling(lo / cell - 0.5));
    private static int Hi(double hi, double cell, int n) => System.Math.Min(n - 1, (int)System.Math.Floor(hi / cell - 0.5));
}
