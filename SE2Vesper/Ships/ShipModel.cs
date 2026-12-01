using SE2Vesper.Math;

namespace SE2Vesper.Ships;

/// <summary>
/// Per local direction force in Newtons, as the game's MaxThrustData.Regular: <see cref="Positive"/> is the force that
/// can push the grid towards local +X/+Y/+Z, <see cref="Negative"/> (positive magnitudes) towards -X/-Y/-Z.
/// </summary>
public readonly record struct Thrust6(V3 Positive, V3 Negative)
{
    public static readonly Thrust6 None = new(V3.Zero, V3.Zero);

    /// <summary>Force available along local axis <paramref name="axis"/> in the sign of <paramref name="sign"/>.</summary>
    public double Along(int axis, double sign) => sign >= 0 ? Positive[axis] : Negative[axis];

    /// <summary>Smallest force over all six directions (0 when a direction has no thrusters).</summary>
    public double Weakest => System.Math.Min(System.Math.Min(System.Math.Min(Positive.X, Positive.Y), Positive.Z),
                                             System.Math.Min(System.Math.Min(Negative.X, Negative.Y), Negative.Z));

    /// <summary>Force available to push in a local direction (any length), assuming axes combine independently.</summary>
    public double InDirection(V3 localDir)
    {
        V3 d = localDir.Normalized();
        if (d.LengthSquared < 0.5)
            return 0;
        // Largest scale s with |s * d_i| <= thrust_i on every axis.
        double s = double.PositiveInfinity;
        for (int i = 0; i < 3; i++)
        {
            double c = System.Math.Abs(d[i]);
            if (c < 1e-9)
                continue;
            s = System.Math.Min(s, Along(i, d[i]) / c);
        }
        return double.IsPositiveInfinity(s) ? 0 : s;
    }
}

/// <summary>Everything the autopilot reads about a ship in one tick. World space unless the name says local.</summary>
public sealed record ShipState
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    /// <summary>Grid origin (the WorldTransform position).</summary>
    public required V3 Position { get; init; }
    public required Q Orientation { get; init; }
    public required V3 LinearVelocity { get; init; }
    public required V3 AngularVelocity { get; init; }
    public required double Mass { get; init; }
    /// <summary>Gravity acceleration at the ship (m/s^2), zero in space.</summary>
    public V3 Gravity { get; init; }
    public required Thrust6 MaxThrust { get; init; }
    public double MaxTorque { get; init; }
    public bool Dampeners { get; init; }
    public bool IsStatic { get; init; }
    /// <summary>A player sits in a cockpit or seat of this ship.</summary>
    public bool Piloted { get; init; }
    public int BlockCount { get; init; }
    /// <summary>Radius of a sphere around <see cref="Position"/> that holds the whole grid.</summary>
    public double Radius { get; init; }
    /// <summary>Battery charge 0..1, null without batteries.</summary>
    public double? Battery { get; init; }
    /// <summary>Hydrogen fill 0..1, null without tanks.</summary>
    public double? Hydrogen { get; init; }
    /// <summary>Cargo fill 0..1, null without cargo.</summary>
    public double? Cargo { get; init; }
    /// <summary>
    /// The cockpit speed limiter (m/s) when it is on: with dampeners on the game trims thrust above it. Missions
    /// suspend it while they fly and put it back when they release the ship. Null when off.
    /// </summary>
    public double? SpeedLimit { get; init; }

    public V3 ToLocal(V3 worldDir) => Orientation.Inverse() * worldDir;
    public V3 ToWorld(V3 localDir) => Orientation * localDir;
}

/// <summary>What the autopilot asks the ship to do this tick (the same inputs a pilot gives).</summary>
/// <param name="Move">Local translation input, each axis -1..1 (X right, Y up, Z backward).</param>
/// <param name="AngularVelocity">Target local angular velocity in rad/s.</param>
/// <param name="Dampeners">Keep the game's inertial dampeners on.</param>
public readonly record struct FlightCommand(V3 Move, V3 AngularVelocity, bool Dampeners = true)
{
    public static readonly FlightCommand Hold = new(V3.Zero, V3.Zero, true);
}

public enum ConnectorStatus { Unconnected, Ready, Connected }

public sealed record ConnectorInfo
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string GridId { get; init; }
    public required string GridName { get; init; }
    /// <summary>Connection pivot (where two connectors meet).</summary>
    public required V3 Position { get; init; }
    /// <summary>Direction the connector faces (out of the block).</summary>
    public required V3 Forward { get; init; }
    public required V3 Up { get; init; }
    public ConnectorStatus Status { get; init; }
    public bool Enabled { get; init; }
    /// <summary>The connector this one is locked to (Connected) or in range of (Ready), when known.</summary>
    public string? OtherId { get; init; }
    public string? OtherGridId { get; init; }
}

public sealed record OreDetectorInfo
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required V3 Position { get; init; }
    /// <summary>Detection range in meters (200 for the small detector, 350 for the large one in vanilla).</summary>
    public required double Range { get; init; }
    public bool Working { get; init; }
}

/// <summary>An ore deposit as an ore detector reports it.</summary>
public sealed record OreDeposit
{
    public required string Ore { get; init; }
    public required string MaterialId { get; init; }
    public required V3 Center { get; init; }
    /// <summary>Half the diagonal of the deposit's bounding box.</summary>
    public double Size { get; init; }
}

public enum ObstacleKind { Asteroid, Planet, Grid }

/// <summary>Something to keep away from, approximated by a bounding sphere.</summary>
public sealed record Obstacle
{
    public required string Id { get; init; }
    public required ObstacleKind Kind { get; init; }
    public required V3 Center { get; init; }
    public required double Radius { get; init; }
    public string? Name { get; init; }
    /// <summary>Half extents of the bounding box (voxel bodies), when known.</summary>
    public V3? HalfExtents { get; init; }
    /// <summary>A static grid (a station).</summary>
    public bool IsStatic { get; init; }
}

public readonly record struct RayHit(V3 Position, double Distance, string? EntityId);

/// <summary>A ship the autopilot flies. Implemented over the game's entities, and by a simulator in tests.</summary>
public interface IDrone
{
    string Id { get; }
    /// <summary>False once the grid is gone (destroyed, merged, unloaded).</summary>
    bool Exists { get; }
    ShipState Read();
    void Command(in FlightCommand command);
    /// <summary>
    /// Stop commanding: zero inputs, dampeners on (they stop the ship) - or left off, so the ship keeps coasting at
    /// the speed it has (a mission that ends on a dampeners-off step).
    /// </summary>
    void Release(bool dampeners = true);
    IReadOnlyList<ConnectorInfo> Connectors();
    /// <summary>Try to lock (connect) or unlock a connector of this ship.</summary>
    bool SetConnector(string connectorId, bool connect, out string? error);
    IReadOnlyList<OreDetectorInfo> OreDetectors();
    /// <summary>Start or stop receiving ore detections from this ship's detectors.</summary>
    void SetOreScanning(bool on);
    /// <summary>Deposits currently in range of this ship's working ore detectors (empty while scanning is off).</summary>
    IReadOnlyList<OreDeposit> DetectedOre();
}

/// <summary>World queries the autopilot needs.</summary>
public interface IWorld
{
    /// <summary>Seconds of game time since the plugin started (advances only while the game simulates).</summary>
    double Time { get; }
    /// <summary>
    /// The game's top speed for ships and stations in m/s (PhysicsSessionConfiguration.MaximumSpeedLinear: 300 in
    /// vanilla SE2, not Space Engineers 1's 100).
    /// </summary>
    double MaxSpeed => GameMaxSpeed;
    public const double GameMaxSpeed = 300;
    IReadOnlyList<Obstacle> Obstacles(V3 near, double radius, string? excludeGridId);
    /// <summary>False when the game's physics raycasts could not be bound; flights then rely on bounding spheres only.</summary>
    bool CanRaycast { get; }
    /// <summary>First thing a ray hits, ignoring the given grid. Null when nothing is hit (or raycasts are unavailable).</summary>
    RayHit? CastRay(V3 from, V3 to, string? ignoreGridId);
    /// <summary>Find a connector by "ship/connector name" or connector id, on any grid.</summary>
    ConnectorInfo? FindConnector(string reference);
    /// <summary>Show a marker (GPS) to the player. Returns false when markers are unavailable.</summary>
    bool AddMarker(string name, string description, V3 position);
}
