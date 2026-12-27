using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Adapters.Dalamud;
using Ruri.Core.Integrations;
using Ruri.Core.Models;
using Ruri.Core.Progression;
using Ruri.Core.Timing;
using Ruri.Fishing;

namespace Ruri.ProgressionRuns;

/// <summary>
/// The fisher's part of the collectable route: fishes whatever collectable pays most per hour now
/// (<see cref="FishScripRules"/>) until the held ones reach the goal or the bag is full. Pending Manual Validation.
/// </summary>
internal sealed partial class ProgressionHub
{
    /// <summary>Bag slots fishing leaves free: what else bites lies in the bag as well.</summary>
    private const int FishBagReserve = 4;

    private const int MaxFishVisits = 60;

    /// <summary>Visits of one fish that did not even get to the water.</summary>
    private const int MaxFishFailures = 2;

    /// <summary>Ruri's fisher; set by the plugin.</summary>
    public FishingAutomationService? Fishing { get; set; }

    /// <summary>For /ruri p fishroute: the fish the route would choose from, best first.</summary>
    public async Task<string> DescribeFishRouteAsync(uint scripItemId, CancellationToken cancellationToken)
    {
        var catalogs = await _catalogTask.ConfigureAwait(false);
        var level = (await _game.ReadJobLevelsAsync([JobNames.Fisher], cancellationToken).ConfigureAwait(false)).GetValueOrDefault(JobNames.Fisher);
        var (offers, skipped) = await FishOffersAsync(catalogs, level, scripItemId, new HashSet<uint>(), cancellationToken).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        var ranked = FishScripRules.Rank(offers, new Dictionary<uint, FishTally>(), now);
        foreach (var reason in skipped)
            _log.Information($"[FishScrips] Left out: {reason}");
        return ranked.Count == 0
            ? $"捕鱼人 {level} 级现在没有能钓的{ScripIds.Name(scripItemId)}收藏鱼（{skipped.Count} 种排除，看日志）"
            : string.Join("；", ranked.Take(10).Select(move =>
                $"{move.Offer.Entry.Name} 约 {move.ScripsPerHour:0}/时{(move.Offer.Wait > TimeSpan.Zero ? $" 等{move.Offer.Wait.TotalMinutes:0}分" : "")}"))
              + $"（共 {ranked.Count} 种，排除 {skipped.Count} 种）";
    }

    /// <summary>Returns why it stopped short, or null.</summary>
    private async Task<string?> FishCollectablesAsync(
        ProgressionCatalogs catalogs, CollectableRouteRequest request, int level, Dictionary<uint, FishTally> tallies, HashSet<uint> excluded,
        CancellationToken cancellationToken)
    {
        var fishing = Fishing ?? throw new ProgressionException("钓鱼不可用。");
        var failures = new Dictionary<uint, int>();
        for (var visit = 0; visit < MaxFishVisits; visit++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var free = await _game.ReadFreeBagSlotsAsync(cancellationToken).ConfigureAwait(false);
            var held = await HeldCollectablesAsync(catalogs, request, cancellationToken).ConfigureAwait(false);
            var scrips = Balance(request.ScripItemId) + held.Scrips;
            if (scrips >= Math.Min(request.TargetScrips, ScripIds.Cap))
                return null;
            if (free <= FishBagReserve)
                return held.Count > 0 ? null : $"背包只剩 {free} 格，放不下收藏品，先清一下背包。";

            var (offers, skipped) = await FishOffersAsync(catalogs, level, request.ScripItemId, excluded, cancellationToken).ConfigureAwait(false);
            // A catch that would pass the cap cannot be handed in.
            offers.RemoveAll(offer => FishScripRules.Quantity(offer.Entry, scrips, request.TargetScrips, ScripIds.Cap, free - FishBagReserve) == 0);
            var now = DateTimeOffset.UtcNow;
            var move = FishScripRules.Next(offers, tallies, now);
            _log.Information($"[FishScrips] {offers.Count} fish, {skipped.Count} left out; "
                + string.Join("、", FishScripRules.Rank(offers, tallies, now).Take(6).Select(static m => $"{m.Offer.Entry.Name} {m.ScripsPerHour:0}/h wait {m.Offer.Wait.TotalMinutes:0}m"))
                + $" → {(move is null ? "none" : $"{move.Offer.Entry.Name} {move.Slice.TotalMinutes:0} min{(move.WaitingFor is { } w ? $" until {w.Entry.Name}" : "")}")}");
            if (move is null)
                return held.Count > 0 ? null : "现在没有能钓的收藏鱼（等级、天气/时间、传承录或钓场不满足）。";

            var entry = move.Offer.Entry;
            if (move.Offer.Wait > FishScripRules.MaxWait)
            {
                if (held.Count > 0)
                    return null;
                return $"现在没有能钓的收藏鱼，最近的是 {entry.Name}（还要等 {move.Offer.Wait.TotalMinutes:0} 分钟）。";
            }

            var quantity = FishScripRules.Quantity(entry, scrips, request.TargetScrips, ScripIds.Cap, free - FishBagReserve);
            Report($"钓收藏品 {entry.Name}（每个 {entry.LowReward}–{Math.Max(entry.HighReward, entry.LowReward)} 票，约 {move.ScripsPerHour:0} 票/小时），票据 {scrips}/{request.TargetScrips}");
            var before = await CollectableCountAsync(entry.ItemId, cancellationToken).ConfigureAwait(false);
            var started = MonotonicClock.UtcNow;
            var result = await fishing.ExecuteFishingOrderAsync(
                entry.ItemId,
                quantity,
                new FishingExecutionOptions
                {
                    Collectable = true,
                    MinimumCollectability = entry.LowCollectability,
                    MinimumFreeSlots = FishBagReserve - 1,
                    Timeout = move.Slice,
                },
                cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var minutes = (MonotonicClock.UtcNow - started - move.Offer.Wait).TotalMinutes;
            var gained = await CollectableCountAsync(entry.ItemId, cancellationToken).ConfigureAwait(false) - before;
            await RefreshBalancesAsync(cancellationToken).ConfigureAwait(false);
            var earned = (await HeldCollectablesAsync(catalogs, request, cancellationToken).ConfigureAwait(false)).Scrips - held.Scrips;
            _log.Information($"[FishScrips] {entry.Name}: +{gained} ({earned} scrips) in {minutes:0.0} min, {result.Disposition} {result.Detail}");
            if (result.Disposition == ExternalRunDisposition.Cancelled)
                return "钓鱼被停下了。";
            if (result.Disposition == ExternalRunDisposition.Rejected || (gained <= 0 && minutes < FishScripRules.ShortestVisit.TotalMinutes))
            {
                // Did not get to fish: no level, no bait, no way there. The other fish may still work.
                failures[entry.ItemId] = failures.GetValueOrDefault(entry.ItemId) + 1;
                if (result.Disposition == ExternalRunDisposition.Rejected || failures[entry.ItemId] >= MaxFishFailures)
                {
                    excluded.Add(entry.ItemId);
                    Report($"{entry.Name} 这次不钓了：{result.Detail}");
                }

                if (failures.Values.Sum() >= MaxFishFailures * 3)
                    return $"钓鱼一直没成：{result.Detail}";
                continue;
            }

            tallies[entry.ItemId] = tallies.GetValueOrDefault(entry.ItemId).Add(Math.Max(0.5, minutes), Math.Max(0, gained), Math.Max(0, earned));
        }

        return null;
    }

    private async Task<(List<FishOffer> Offers, IReadOnlyList<string> Skipped)> FishOffersAsync(
        ProgressionCatalogs catalogs, int level, uint scripItemId, IReadOnlySet<uint> excluded, CancellationToken cancellationToken)
    {
        var fishing = Fishing ?? throw new ProgressionException("钓鱼不可用。");
        var offers = new List<FishOffer>();
        var skipped = new List<string>();
        var now = DateTimeOffset.UtcNow;
        var territory = fishing.CurrentTerritory;
        foreach (var entry in CollectableRoutePlanner.FishCandidates(catalogs.Collectables, level, scripItemId))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (excluded.Contains(entry.ItemId))
                continue;
            var outlook = await fishing.OutlookAsync(entry.ItemId, cancellationToken).ConfigureAwait(false);
            if (await WhyNotFishAsync(entry, outlook?.Profile, cancellationToken).ConfigureAwait(false) is { } why)
            {
                skipped.Add($"{entry.Name}：{why}");
                continue;
            }

            if (outlook?.Location.BestSpot is not { HasWorldPosition: true } spot)
            {
                skipped.Add($"{entry.Name}：没有钓场坐标");
                continue;
            }

            if (spot.TerritoryId != territory && spot.ClosestAetheryteId == 0)
            {
                skipped.Add($"{entry.Name}：{spot.Name} 没有以太之光");
                continue;
            }

            if (spot.Window is { Start: null })
            {
                skipped.Add($"{entry.Name}：近期没有可钓的天气/时间");
                continue;
            }

            var profile = outlook.Profile;
            offers.Add(new FishOffer(entry)
            {
                Wait = spot.Window is { Start: { } start } && start > now ? start - now : TimeSpan.Zero,
                WindowEnd = spot.Window?.End,
                InCurrentZone = spot.TerritoryId == territory,
                MoochSteps = profile?.MoochChain.Count ?? 0,
                Predators = profile?.Predators.Sum(static predator => predator.Count) ?? 0,
                Legendary = profile?.Tug == FishTug.Legendary,
                NeedsLure = profile is { Lure: not FishLureKind.None },
            });
        }

        return (offers, skipped);
    }

    private readonly Dictionary<uint, (uint BookItemId, uint TomeId, string Name)?> _fishTomes = [];

    private async Task<string?> WhyNotFishAsync(CollectableEntry entry, FishProfile? profile, CancellationToken cancellationToken)
    {
        // Glove and gig: not known to work together here, and a gig catch pays little.
        if (profile is { IsSpearfish: true })
            return "要刺鱼";
        // Buying a tome only to earn scrips makes no sense.
        if (!_fishTomes.TryGetValue(entry.ItemId, out var tome))
            _fishTomes[entry.ItemId] = tome = FolkloreFor(entry.ItemId);
        return tome is { } needed && !await _game.IsFolkloreUnlockedAsync(needed.TomeId, cancellationToken).ConfigureAwait(false)
            ? $"没读 {needed.Name}"
            : null;
    }
}
