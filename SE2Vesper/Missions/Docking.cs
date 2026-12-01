using SE2Vesper.Math;
using SE2Vesper.Ships;

namespace SE2Vesper.Missions;

/// <summary>
/// Connector geometry. Two connectors lock when their pivots meet facing each other (the game allows about 0.1 m
/// and 5 degrees, and a magnet pulls them together over the last stretch), so the drone lines its connector up on the
/// base connector's axis and slides in along it.
/// </summary>
public static class Docking
{
    /// <summary>Where the drone connector waits on the base connector's axis before the final approach.</summary>
    public static double ApproachDistance(ShipState drone) => System.Math.Max(10, drone.Radius + 6);

    /// <summary>Grid-origin position for the drone at the approach point (assuming it already faces the dock).</summary>
    public static V3 ApproachPoint(ConnectorInfo baseConnector, ShipState drone) =>
        baseConnector.Position + baseConnector.Forward.Normalized() * (ApproachDistance(drone) + drone.Radius);

    /// <summary>
    /// Drone orientation that puts its connector (local forward <paramref name="localForward"/>, local up
    /// <paramref name="localUp"/>) facing the base connector, keeping the roll the drone has now as far as possible.
    /// </summary>
    public static Q DockOrientation(ConnectorInfo baseConnector, ShipState drone, V3 localForward, V3 localUp)
    {
        V3 wantForward = -baseConnector.Forward.Normalized();
        V3 currentUp = drone.ToWorld(localUp);
        Q worldFrame = Q.FromForwardUp(wantForward, currentUp.RejectFrom(wantForward).LengthSquared > 1e-4 ? currentUp : baseConnector.Up);
        Q localFrame = Q.FromForwardUp(localForward, localUp);
        return (worldFrame * localFrame.Inverse()).Normalized();
    }

    /// <summary>Connector pose in the drone's local frame: (pivot offset from the grid origin, forward, up).</summary>
    public static (V3 Offset, V3 Forward, V3 Up) Local(ConnectorInfo c, ShipState drone) =>
        (drone.ToLocal(c.Position - drone.Position), drone.ToLocal(c.Forward).Normalized(), drone.ToLocal(c.Up).Normalized());

    /// <summary>The drone connector that needs the least turning to face the base connector.</summary>
    public static ConnectorInfo? BestDroneConnector(IEnumerable<ConnectorInfo> droneConnectors, ConnectorInfo baseConnector, ShipState drone)
    {
        return droneConnectors
            .Where(c => c.Status != ConnectorStatus.Connected)
            .OrderBy(c => V3.Dot(c.Forward.Normalized(), baseConnector.Forward.Normalized())) // -1 = already facing it
            .FirstOrDefault();
    }
}
