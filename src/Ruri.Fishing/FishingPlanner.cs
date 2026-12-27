using System;
using System.Collections.Generic;

namespace Ruri.Fishing;

/// <summary>
/// Turns catch facts into a <see cref="FishingPlan"/>. Same decisions GatherBuddyReborn makes
/// when it builds AutoHook presets: hook only the target's tug from each bait or mooch fish,
/// mooch along the chain, and fish predators first (switching on Fisher's Intuition) when
/// the target needs them.
/// </summary>
public static class FishingPlanner
{
    /// <summary>Plan for a fish the catalog knows. <paramref name="resolve"/> looks up chain and predator fish.</summary>
    public static FishingPlan Build(
        FishProfile target, Func<uint, FishProfile?> resolve, FishingActionSettings settings, int minimumCollectability = 0)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(resolve);
        ArgumentNullException.ThrowIfNull(settings);

        var targetPhase = BuildPhase([target], resolve, target.IsCollectable);

        FishingPhase? predatorPhase = null;
        if (target.Predators.Count > 0)
        {
            var predators = new List<FishProfile>(target.Predators.Count);
            foreach (var (itemId, _) in target.Predators)
            {
                // A spearfish predator cannot be caught with a rod; fish the target without it.
                if (resolve(itemId) is { IsSpearfish: false } predator)
                    predators.Add(predator);
            }

            if (predators.Count == target.Predators.Count)
                predatorPhase = BuildPhase(predators, resolve, collectable: false);
        }

        return new FishingPlan(
            target.ItemId, target.Name, predatorPhase ?? targetPhase, predatorPhase == null ? null : targetPhase, target.IsCollectable, settings)
        {
            AnswersCollectablePrompt = target.IsCollectable,
            MinimumCollectability = minimumCollectability,
        };
    }

    /// <summary>Plan when no catch facts exist: keep <paramref name="baitId"/> on and hook every bite.</summary>
    public static FishingPlan BuildGeneric(uint itemId, string name, uint baitId, FishingActionSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var phase = new FishingPhase(baitId, [], [], wantsPatience: false, hookAnything: true);
        return new FishingPlan(itemId, name, phase, null, collectable: false, settings);
    }

    private static FishingPhase BuildPhase(IReadOnlyList<FishProfile> fish, Func<uint, FishProfile?> resolve, bool collectable)
    {
        var lines = new List<(uint Source, List<HookRule> Rules)>();
        var mooch = new List<uint>();
        var planned = new List<uint>();
        uint bait = 0;

        foreach (var target in fish)
        {
            // Chain sources are positional: the first chain fish bites the bait, each later
            // fish bites the one before it, and the target bites the last chain fish.
            var source = target.InitialBaitId;
            if (bait == 0)
                bait = source;

            foreach (var chainId in target.MoochChain)
            {
                var chainFish = resolve(chainId);
                AddRule(lines, source, new HookRule(chainFish?.Tug ?? FishTug.Unknown, chainFish?.Hookset ?? FishHookset.Unknown, FishLureKind.None, chainId));
                if (!mooch.Contains(chainId))
                    mooch.Add(chainId);
                source = chainId;
            }

            AddRule(lines, source, new HookRule(target.Tug, target.Hookset, target.Lure, target.ItemId));
            if (!planned.Contains(target.ItemId))
                planned.Add(target.ItemId);
        }

        foreach (var id in mooch)
            if (!planned.Contains(id))
                planned.Add(id);

        var lineRules = new LineRules[lines.Count];
        for (var i = 0; i < lines.Count; i++)
            lineRules[i] = new LineRules(lines[i].Source, lines[i].Rules.ToArray());

        var hasMooch = mooch.Count > 0;
        return new FishingPhase(
            bait,
            lineRules,
            mooch.ToArray(),
            wantsPatience: hasMooch || collectable,
            hookAnything: false,
            planned.ToArray(),
            multiHookEligible: !hasMooch && !collectable);
    }

    private static void AddRule(List<(uint Source, List<HookRule> Rules)> lines, uint source, HookRule rule)
    {
        foreach (var line in lines)
        {
            if (line.Source != source)
                continue;
            if (!line.Rules.Contains(rule))
                line.Rules.Add(rule);
            return;
        }

        lines.Add((source, [rule]));
    }
}
