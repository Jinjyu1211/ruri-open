using System;
using System.Collections.Generic;
using System.Linq;

namespace Ruri.Fishing;

/// <summary>A fish somebody asks for at the place the player stands (quest fish: often in no fish guide).</summary>
/// <param name="ItemId">Item or key item; 0 = whatever bites.</param>
public sealed record InPlaceFish(uint ItemId, string Name)
{
    /// <summary>Bait the asker names; 0 = none.</summary>
    public uint BaitId { get; init; }

    /// <summary>Bites the asker names; empty = not stated.</summary>
    public IReadOnlyList<FishTug> Bites { get; init; } = [];

    /// <summary>Collector's Glove on, and lower catches are let go; 0 = not a collectable.</summary>
    public int MinimumCollectability { get; init; }

    public bool Collectable => MinimumCollectability > 0;
}

/// <summary>Bait and bites for a fish at the present place. Pure.</summary>
public static class InPlaceFishPlanner
{
    /// <summary>
    /// Baits to fish with, best first. A fish that is only mooched (or needs Fisher's Intuition) has to start from
    /// its own bait, otherwise the asker's bait fits the place; the Versatile Lure stands in for any of them.
    /// </summary>
    public static IReadOnlyList<uint> Baits(InPlaceFish fish, FishProfile? profile)
    {
        ArgumentNullException.ThrowIfNull(fish);
        var own = profile is { IsSpearfish: false } ? profile.InitialBaitId : 0;
        uint[] order = HasChain(profile) ? [own, fish.BaitId, FishingItems.VersatileLure] : [fish.BaitId, own, FishingItems.VersatileLure];
        return order.Where(static id => id != 0).Distinct().ToArray();
    }

    /// <summary>The first bait the player has, or 0 and what to buy (in order).</summary>
    public static (uint Use, IReadOnlyList<uint> Buy) ChooseBait(IReadOnlyList<uint> baits, Func<uint, int> count)
    {
        ArgumentNullException.ThrowIfNull(baits);
        ArgumentNullException.ThrowIfNull(count);
        foreach (var bait in baits)
        {
            if (count(bait) > 0)
                return (bait, []);
        }

        return (0, baits);
    }

    /// <summary>
    /// The plan: a fish with a known mooch chain or predators by its own data, any other by the named bites (and its
    /// own, when known); with neither every bite is hooked.
    /// </summary>
    /// <param name="baitId">The bait that is there (0 = leave what is on).</param>
    public static FishingPlan Build(
        InPlaceFish fish, uint baitId, FishProfile? profile, Func<uint, FishProfile?> resolve, FishingActionSettings settings)
    {
        ArgumentNullException.ThrowIfNull(fish);
        ArgumentNullException.ThrowIfNull(resolve);
        ArgumentNullException.ThrowIfNull(settings);
        if (profile is { IsSpearfish: true })
            profile = null;
        if (profile is not null && HasChain(profile))
        {
            return FishingPlanner.Build(
                profile with { InitialBaitId = baitId != 0 ? baitId : profile.InitialBaitId, IsCollectable = fish.Collectable },
                resolve, settings, fish.MinimumCollectability);
        }

        var bites = fish.Bites.Where(static tug => tug != FishTug.Unknown).ToList();
        if (profile is { Tug: not FishTug.Unknown } && !bites.Contains(profile.Tug))
            bites.Add(profile.Tug);
        var lure = profile?.Lure ?? FishLureKind.None;
        var rules = bites.Select(tug => new HookRule(
            tug, profile is not null && tug == profile.Tug ? profile.Hookset : FishHookset.Unknown, lure, fish.ItemId)).ToArray();
        var phase = new FishingPhase(
            baitId,
            rules.Length == 0 ? [] : [new LineRules(baitId, rules)],
            [],
            wantsPatience: fish.Collectable,
            hookAnything: rules.Length == 0,
            fish.ItemId == 0 ? [] : [fish.ItemId],
            multiHookEligible: !fish.Collectable && rules.Length > 0);
        return new FishingPlan(fish.ItemId, fish.Name, phase, null, fish.Collectable, settings)
        {
            AnswersCollectablePrompt = true,
            MinimumCollectability = fish.MinimumCollectability,
        };
    }

    private static bool HasChain(FishProfile? profile) =>
        profile is { IsSpearfish: false } && (profile.MoochChain.Count > 0 || profile.Predators.Count > 0);
}

/// <summary>Directions to try when a cast is refused where the player stands.</summary>
public static class FishingFacings
{
    private const int Count = 8;

    /// <summary>All around in steps of 45°, the present direction first, then the nearest ones to both sides.</summary>
    public static IEnumerable<float> Around(float current)
    {
        const float step = MathF.Tau / Count;
        yield return Normalize(current);
        for (var i = 1; i <= Count / 2; i++)
        {
            yield return Normalize(current + (step * i));
            if (i < Count / 2)
                yield return Normalize(current - (step * i));
        }
    }

    private static float Normalize(float radians) => MathF.IEEERemainder(radians, MathF.Tau);
}
