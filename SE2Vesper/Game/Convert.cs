using SE2Vesper.Math;
using Keen.VRage.Library.Mathematics;

namespace SE2Vesper.Game;

/// <summary>Between the game's math types and the core's doubles. The game's Quaternion is Hamilton like Q.</summary>
internal static class Convert
{
    public static V3 ToV3(this Vector3 v) => new(v.X, v.Y, v.Z);
    public static V3 ToV3(this Vector3D v) => new(v.X, v.Y, v.Z);
    public static Vector3 ToF(this V3 v) => new((float)v.X, (float)v.Y, (float)v.Z);
    public static Vector3D ToD(this V3 v) => new(v.X, v.Y, v.Z);
    public static Q ToQ(this Quaternion q) => new Q(q.X, q.Y, q.Z, q.W).Normalized();

    public static V3 Finite(this V3 v) => v.IsFinite ? v : V3.Zero;
}
