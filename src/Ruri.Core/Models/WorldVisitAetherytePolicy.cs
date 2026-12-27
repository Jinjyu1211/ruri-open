using System;
using System.Collections.Generic;

namespace Ruri.Core.Models;

/// <summary>A teleport-list entry considered for the world-visit UI chain.</summary>
public readonly record struct WorldVisitAetheryteCandidate(
    uint AetheryteId,
    uint GilCost,
    byte SubIndex,
    bool IsApartment,
    bool IsSharedHouse);

/// <summary>
/// Selects a gateway that actually exposes the game's world-visit menu. World visits
/// are only available at the three starting-city aetherytes.
/// </summary>
public static class WorldVisitAetherytePolicy
{
    public static bool IsGateway(uint aetheryteId) => aetheryteId is 2 or 8 or 9;

    public static uint PickCheapest(IEnumerable<WorldVisitAetheryteCandidate> candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);

        var found = false;
        uint bestId = 0;
        uint bestCost = 0;

        foreach (var candidate in candidates)
        {
            if (!IsGateway(candidate.AetheryteId)
                || candidate.SubIndex != 0
                || candidate.IsApartment
                || candidate.IsSharedHouse)
                continue;

            if (!found || candidate.GilCost < bestCost)
            {
                found = true;
                bestId = candidate.AetheryteId;
                bestCost = candidate.GilCost;
            }
        }

        return bestId;
    }
}
