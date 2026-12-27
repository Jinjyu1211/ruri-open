using System;

namespace Ruri.Core.Models;

public readonly record struct WorldVisitAetheryteProximity(
    bool Nearby,
    bool InInteractRange,
    float Distance3D);

/// <summary>
/// Keeps the wider discovery radius separate from the range where the game accepts
/// an aetheryte interaction. Teleport arrival points can be more than 11 yalms away.
/// </summary>
public static class WorldVisitAetheryteProximityPolicy
{
    public const float DiscoveryDistance3D = 30f;
    public const float InteractDistance2D = 11f;
    public const float InteractDistanceVertical = 15f;

    public static WorldVisitAetheryteProximity Classify(
        float horizontalDistance,
        float verticalDistance)
    {
        var absoluteVerticalDistance = MathF.Abs(verticalDistance);
        var distance3D = MathF.Sqrt(
            horizontalDistance * horizontalDistance
            + absoluteVerticalDistance * absoluteVerticalDistance);

        return new WorldVisitAetheryteProximity(
            Nearby: distance3D <= DiscoveryDistance3D,
            InInteractRange: horizontalDistance <= InteractDistance2D
                && absoluteVerticalDistance <= InteractDistanceVertical,
            Distance3D: distance3D);
    }
}
