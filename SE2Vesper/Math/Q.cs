namespace SE2Vesper.Math;

/// <summary>
/// Double precision rotation quaternion, Hamilton product convention like the game's
/// Keen.VRage.Library.Mathematics.Quaternion: <c>a * b</c> applies <c>b</c> first, then <c>a</c>.
/// </summary>
public readonly record struct Q(double X, double Y, double Z, double W)
{
    public static readonly Q Identity = new(0, 0, 0, 1);

    public static Q operator *(Q a, Q b) => new(
        a.X * b.W + b.X * a.W + (a.Y * b.Z - a.Z * b.Y),
        a.Y * b.W + b.Y * a.W + (a.Z * b.X - a.X * b.Z),
        a.Z * b.W + b.Z * a.W + (a.X * b.Y - a.Y * b.X),
        a.W * b.W - (a.X * b.X + a.Y * b.Y + a.Z * b.Z));

    /// <summary>Rotates a vector.</summary>
    public static V3 operator *(Q q, V3 v)
    {
        // v' = v + 2w (u x v) + 2 u x (u x v)
        var u = new V3(q.X, q.Y, q.Z);
        V3 t = 2.0 * V3.Cross(u, v);
        return v + q.W * t + V3.Cross(u, t);
    }

    public double Length => System.Math.Sqrt(X * X + Y * Y + Z * Z + W * W);

    public Q Normalized()
    {
        double l = Length;
        return l > 1e-12 ? new Q(X / l, Y / l, Z / l, W / l) : Identity;
    }

    public Q Conjugate() => new(-X, -Y, -Z, W);

    /// <summary>Inverse of a unit quaternion.</summary>
    public Q Inverse() => Normalized().Conjugate();

    public V3 Forward => this * V3.Forward;
    public V3 Up => this * V3.Up;
    public V3 Right => this * V3.Right;

    public static Q FromAxisAngle(V3 axis, double angle)
    {
        V3 a = axis.Normalized();
        double s = System.Math.Sin(angle / 2);
        return new Q(a.X * s, a.Y * s, a.Z * s, System.Math.Cos(angle / 2));
    }

    /// <summary>
    /// Rotation whose forward (-Z) is <paramref name="forward"/> and whose up is as close to <paramref name="up"/> as
    /// possible. Falls back to any perpendicular up when the two are parallel.
    /// </summary>
    public static Q FromForwardUp(V3 forward, V3 up)
    {
        V3 f = forward.Normalized();
        if (f.LengthSquared < 0.5)
            return Identity;
        V3 u = up.RejectFrom(f).Normalized();
        if (u.LengthSquared < 0.5)
            u = f.AnyPerpendicular();
        V3 r = V3.Cross(f, u); // right = forward x up (VRage: forward = -Z, up = +Y, right = +X)
        // Columns of the rotation matrix are the images of the local axes: X -> r, Y -> u, Z -> -f.
        return FromBasis(r, u, -f);
    }

    /// <summary>Quaternion from an orthonormal basis (images of local X, Y and Z).</summary>
    public static Q FromBasis(V3 x, V3 y, V3 z)
    {
        double m00 = x.X, m01 = y.X, m02 = z.X;
        double m10 = x.Y, m11 = y.Y, m12 = z.Y;
        double m20 = x.Z, m21 = y.Z, m22 = z.Z;
        double trace = m00 + m11 + m22;
        Q q;
        if (trace > 0)
        {
            double s = System.Math.Sqrt(trace + 1.0) * 2;
            q = new Q((m21 - m12) / s, (m02 - m20) / s, (m10 - m01) / s, 0.25 * s);
        }
        else if (m00 > m11 && m00 > m22)
        {
            double s = System.Math.Sqrt(1.0 + m00 - m11 - m22) * 2;
            q = new Q(0.25 * s, (m01 + m10) / s, (m02 + m20) / s, (m21 - m12) / s);
        }
        else if (m11 > m22)
        {
            double s = System.Math.Sqrt(1.0 + m11 - m00 - m22) * 2;
            q = new Q((m01 + m10) / s, 0.25 * s, (m12 + m21) / s, (m02 - m20) / s);
        }
        else
        {
            double s = System.Math.Sqrt(1.0 + m22 - m00 - m11) * 2;
            q = new Q((m02 + m20) / s, (m12 + m21) / s, 0.25 * s, (m10 - m01) / s);
        }
        return q.Normalized();
    }

    /// <summary>
    /// The rotation from <paramref name="from"/> to <paramref name="to"/> as an axis scaled by its angle (radians),
    /// expressed in world space, taking the short way round.
    /// </summary>
    public static V3 RotationVector(Q from, Q to)
    {
        Q d = (to * from.Inverse()).Normalized();
        if (d.W < 0)
            d = new Q(-d.X, -d.Y, -d.Z, -d.W);
        var v = new V3(d.X, d.Y, d.Z);
        double s = v.Length;
        if (s < 1e-12)
            return V3.Zero;
        double angle = 2 * System.Math.Atan2(s, d.W);
        return v * (angle / s);
    }

    /// <summary>Angle in radians between two orientations.</summary>
    public static double Angle(Q a, Q b) => RotationVector(a, b).Length;
}
