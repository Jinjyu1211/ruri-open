using System;
using System.Collections.Generic;

namespace Ruri.Core.Dailies;

/// <summary>One bag item the 上交 window offers for a slot, in the order its menu lists them.</summary>
public readonly record struct HandInCandidate(uint ItemId, bool Hq, int MateriaCount);

/// <summary>Which quality the caller hands in.</summary>
public enum HandInQuality
{
    /// <summary>The game only lists what fits; the first unmelded one is taken.</summary>
    Any,

    /// <summary>Only normal quality.</summary>
    Nq,

    /// <summary>HQ first, normal quality when there is no HQ.</summary>
    PreferHq,
}

/// <summary>What may be put into a 上交 slot.</summary>
public readonly record struct HandInChoice(HandInQuality Quality, bool AllowMateria = false)
{
    public static HandInChoice Any => new(HandInQuality.Any);

    /// <summary>
    /// Index of the candidate to take, or -1 when none may be taken. When the candidates could not
    /// be told apart (null, or not as many as the menu offers) only a single offered row is taken;
    /// the confirmation that follows is then the guard.
    /// </summary>
    public int Pick(IReadOnlyList<HandInCandidate>? candidates, int offered)
    {
        if (offered <= 0)
            return -1;
        if (candidates is null || candidates.Count != offered)
            return offered == 1 ? 0 : -1;
        if (Quality == HandInQuality.PreferHq)
        {
            var hq = Find(candidates, true);
            return hq >= 0 ? hq : Find(candidates, false);
        }

        return Find(candidates, Quality == HandInQuality.Nq ? false : null);
    }

    /// <summary>
    /// Whether HQ copies may be handed in: only those beyond what the player had before the run
    /// (<see cref="GcDelivery.HqMadeByRun"/>, or that many more HQ in the bag than before).
    /// </summary>
    public static bool HqAllowed(bool preferHq, int hqOwnedBefore, int hqNow, int needed)
        => GcDelivery.HqMadeByRun(preferHq, hqOwnedBefore) || hqNow - Math.Max(0, hqOwnedBefore) >= Math.Max(1, needed);

    private int Find(IReadOnlyList<HandInCandidate> candidates, bool? hq)
    {
        for (var i = 0; i < candidates.Count; i++)
        {
            if (candidates[i].ItemId != 0 && (hq is null || candidates[i].Hq == hq) && (AllowMateria || candidates[i].MateriaCount == 0))
                return i;
        }

        return -1;
    }
}
