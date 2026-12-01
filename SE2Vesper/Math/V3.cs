using System.Globalization;
using System.Text.Json.Serialization;

namespace SE2Vesper.Math;

/// <summary>
/// Double precision 3D vector. World positions in SE2 can be millions of meters from the origin, where single
/// precision loses centimeters, so the core works in doubles and the game layer converts at the boundary.
/// Axes follow VRage: +X right, +Y up, -Z forward.
/// </summary>
[JsonConverter(typeof(V3JsonConverter))]
public readonly record struct V3(double X, double Y, double Z)
{
    public static readonly V3 Zero = new(0, 0, 0);
    public static readonly V3 One = new(1, 1, 1);
    public static readonly V3 UnitX = new(1, 0, 0);
    public static readonly V3 UnitY = new(0, 1, 0);
    public static readonly V3 UnitZ = new(0, 0, 1);
    /// <summary>VRage forward (-Z).</summary>
    public static readonly V3 Forward = new(0, 0, -1);
    public static readonly V3 Up = new(0, 1, 0);
    public static readonly V3 Right = new(1, 0, 0);

    public double Length => System.Math.Sqrt(X * X + Y * Y + Z * Z);
    public double LengthSquared => X * X + Y * Y + Z * Z;
    public bool IsFinite => double.IsFinite(X) && double.IsFinite(Y) && double.IsFinite(Z);

    public double this[int axis] => axis switch { 0 => X, 1 => Y, 2 => Z, _ => throw new ArgumentOutOfRangeException(nameof(axis)) };

    public static V3 operator +(V3 a, V3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static V3 operator -(V3 a, V3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static V3 operator -(V3 a) => new(-a.X, -a.Y, -a.Z);
    public static V3 operator *(V3 a, double s) => new(a.X * s, a.Y * s, a.Z * s);
    public static V3 operator *(double s, V3 a) => new(a.X * s, a.Y * s, a.Z * s);
    public static V3 operator /(V3 a, double s) => new(a.X / s, a.Y / s, a.Z / s);

    public static double Dot(V3 a, V3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
    public static V3 Cross(V3 a, V3 b) => new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
    public static V3 Mul(V3 a, V3 b) => new(a.X * b.X, a.Y * b.Y, a.Z * b.Z);
    public static double Distance(V3 a, V3 b) => (a - b).Length;
    public static V3 Lerp(V3 a, V3 b, double t) => a + (b - a) * t;
    public static V3 Min(V3 a, V3 b) => new(System.Math.Min(a.X, b.X), System.Math.Min(a.Y, b.Y), System.Math.Min(a.Z, b.Z));
    public static V3 Max(V3 a, V3 b) => new(System.Math.Max(a.X, b.X), System.Math.Max(a.Y, b.Y), System.Math.Max(a.Z, b.Z));

    public V3 Normalized()
    {
        double l = Length;
        return l > 1e-12 ? this / l : Zero;
    }

    /// <summary>This vector shortened to at most <paramref name="max"/> length.</summary>
    public V3 ClampLength(double max)
    {
        double l = Length;
        return l > max && l > 1e-12 ? this * (max / l) : this;
    }

    public V3 Clamp(double min, double max) => new(System.Math.Clamp(X, min, max), System.Math.Clamp(Y, min, max), System.Math.Clamp(Z, min, max));

    /// <summary>The part of this vector perpendicular to <paramref name="n"/> (n need not be normalized).</summary>
    public V3 RejectFrom(V3 n)
    {
        double nn = n.LengthSquared;
        return nn < 1e-24 ? this : this - n * (Dot(this, n) / nn);
    }

    /// <summary>Any unit vector perpendicular to this one.</summary>
    public V3 AnyPerpendicular()
    {
        V3 a = System.Math.Abs(X) < 0.9 ? UnitX : UnitY;
        return Cross(this, a).Normalized();
    }

    public double[] ToArray() => [X, Y, Z];
    public static V3 FromArray(IReadOnlyList<double> a) => a.Count == 3 ? new V3(a[0], a[1], a[2]) : throw new FormatException("a vector needs 3 numbers");

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"[{X:0.###}, {Y:0.###}, {Z:0.###}]");
}
