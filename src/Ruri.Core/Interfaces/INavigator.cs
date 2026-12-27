using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace Ruri.Core.Interfaces;

/// <summary>
/// Navigation interface retained for planning boundaries. The current direct implementation is
/// fail-closed; supported gathering delegates path ownership to GatherBuddyReborn.
/// </summary>
public interface INavigator
{
    /// <summary>Navigate to a world position.</summary>
    Task<bool> TravelTo(
        Vector3 position,
        bool skipLanding = false,
        CancellationToken cancellationToken = default);

    /// <summary>Navigate to a named area.</summary>
    Task<bool> TravelToArea(
        string areaName,
        Vector3 position,
        bool skipLanding = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Teleport through a known major aetheryte before navigating to a local world position.
    /// Implementations without an ID-based teleport surface may fall back to a validated named
    /// Lifestream teleport command.
    /// </summary>
    Task<bool> TravelViaAetheryte(
        uint aetheryteId,
        string aetheryteName,
        uint territoryId,
        Vector3 position,
        bool skipLanding = false,
        CancellationToken cancellationToken = default)
        => TravelToArea(
            $"tp {aetheryteName}",
            position,
            skipLanding,
            cancellationToken);

    /// <summary>
    /// Teleport to an aetheryte and wait for the arrival in <paramref name="territoryId"/>, with no
    /// local path afterwards (the caller moves on its own, e.g. mounted and flying). Null when
    /// the navigator cannot teleport without also pathing.
    /// </summary>
    Task<bool?> TeleportToAetheryte(
        uint aetheryteId,
        string aetheryteName,
        uint territoryId,
        CancellationToken cancellationToken = default)
        => Task.FromResult<bool?>(null);

    /// <summary>
    /// To a place in a city, from anywhere: by teleport and city aethernet, whichever is fastest. Null when the
    /// territory is no city, no way there is known, or the way failed before the territory was reached.
    /// </summary>
    Task<bool?> TravelInCity(uint territoryId, Vector3 position, CancellationToken cancellationToken = default)
        => Task.FromResult<bool?>(null);

    /// <summary>Check if currently navigating.</summary>
    bool IsNavigating { get; }

    /// <summary>Stop current navigation.</summary>
    void Stop();
}
