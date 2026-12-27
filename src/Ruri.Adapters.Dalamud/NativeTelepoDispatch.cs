using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using Ruri.Core.Models;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Unsafe dispatch half of the native teleport. Lives outside the offline test build.
/// </summary>
public static partial class NativeTelepo
{
    /// <summary>
    /// Issues a native teleport to the given aetheryte via the game's own Telepo module —
    /// exactly what the teleport menu calls internally, with no UI addon churn. This is
    /// the same primitive DR/Lifestream wrap, minus their UI stutter.
    /// Must run on the framework thread.
    /// </summary>
    public static unsafe bool Teleport(uint aetheryteId, byte subIndex = 0)
    {
        if (aetheryteId == 0)
            return false;

        var telepo = Telepo.Instance();
        if (telepo == null)
            return false;

        return telepo->Teleport(aetheryteId, subIndex);
    }

    /// <summary>
    /// Dispatches the teleport on the framework thread and returns whether the game
    /// accepted it. Safe to call from async contexts.
    /// </summary>
    public static Task<bool> TeleportAsync(
        IFramework framework,
        uint aetheryteId,
        byte subIndex = 0,
        CancellationToken cancellationToken = default)
        => framework.Run(() => Teleport(aetheryteId, subIndex), cancellationToken);

    /// <summary>
    /// Picks the cheapest attuned starting-city gateway from the game's teleport list.
    /// Only aetherytes 2, 8, and 9 expose the world-visit menu; residential and other
    /// regular destinations must never be selected. Returns 0 when none are available.
    /// Must run on the framework thread.
    /// </summary>
    public static unsafe uint PickCheapestWorldVisitAetheryte()
    {
        var telepo = Telepo.Instance();
        if (telepo == null)
            return 0;

        var entries = telepo->UpdateAetheryteList();
        if (entries == null)
            return 0;

        var candidates = new List<WorldVisitAetheryteCandidate>();
        for (var entry = entries->First; entry != entries->Last; entry++)
        {
            candidates.Add(new WorldVisitAetheryteCandidate(
                entry->AetheryteId,
                entry->GilCost,
                entry->SubIndex,
                entry->IsApartment,
                entry->IsSharedHouse));
        }

        return WorldVisitAetherytePolicy.PickCheapest(candidates);
    }
}
