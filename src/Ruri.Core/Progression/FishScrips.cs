using System;
using System.Collections.Generic;
using System.Linq;

namespace Ruri.Core.Progression;

/// <summary>A collectable fish and how it is caught (fish guide, weather forecast).</summary>
public sealed record FishOffer(CollectableEntry Entry)
{
    /// <summary>Until it bites; zero = now.</summary>
    public TimeSpan Wait { get; init; }

    /// <summary>When it stops biting; null = always.</summary>
    public DateTimeOffset? WindowEnd { get; init; }

    public bool InCurrentZone { get; init; }

    /// <summary>Fish to catch and put on the hook before it.</summary>
    public int MoochSteps { get; init; }

    /// <summary>Fish to catch first for Fisher's Intuition.</summary>
    public int Predators { get; init; }

    /// <summary>Three exclamation marks: rare.</summary>
    public bool Legendary { get; init; }

    public bool NeedsLure { get; init; }
}

/// <summary>What fishing for it brought in this run.</summary>
public readonly record struct FishTally(double Minutes, int Catches, int Scrips)
{
    public FishTally Add(double minutes, int catches, int scrips) => new(Minutes + minutes, Catches + catches, Scrips + scrips);
}

/// <summary>What to fish next, for at most how long.</summary>
/// <param name="WaitingFor">A better fish the slice ends for.</param>
public sealed record FishMove(FishOffer Offer, TimeSpan Slice, double ScripsPerHour, FishOffer? WaitingFor = null);

/// <summary>
/// Which collectable fish earns most per hour right now. Fishing is chance: before anything was measured the estimate
/// comes from how the fish is caught, afterwards from what this run really brought in. Pure; the runner asks again
/// after every slice.
/// </summary>
public static class FishScripRules
{
    /// <summary>The catch is worth its size, which cannot be chosen: share of low, middle and top catches.</summary>
    private const double LowShare = 0.35, MidShare = 0.35, HighShare = 0.3;

    private const double MinutesPerBite = 1.2;

    /// <summary>Nothing is assumed to pay more than this a minute: the appraiser pays for rarity.</summary>
    private const double MaxTopScripsPerMinute = 90;

    private const double TravelMinutes = 3, SameZoneMinutes = 0.7;

    /// <summary>From here on the run's own numbers count.</summary>
    public const double MeasuredMinutes = 8;

    /// <summary>Without a catch in this time the fish is given up.</summary>
    public const double HopelessMinutes = 12;

    /// <summary>One visit; then the choice is made again.</summary>
    public static readonly TimeSpan Slice = TimeSpan.FromMinutes(20);

    public static readonly TimeSpan ShortestVisit = TimeSpan.FromMinutes(4);

    /// <summary>Windows further off are only waited for when nothing else bites.</summary>
    public static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(25);

    /// <summary>Travel and bait for the fish the slice ends for.</summary>
    private static readonly TimeSpan SliceMargin = TimeSpan.FromMinutes(3);

    private const double WorthSwitching = 1.25;

    /// <summary>Scrips of an average catch.</summary>
    public static double ExpectedScrips(CollectableEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var mid = entry.MidReward > 0 ? entry.MidReward : entry.LowReward;
        var high = entry.HighReward > 0 ? entry.HighReward : mid;
        return (entry.LowReward * LowShare) + (mid * MidShare) + (high * HighShare);
    }

    public static double MinutesPerCatch(FishOffer offer)
    {
        ArgumentNullException.ThrowIfNull(offer);
        var minutes = MinutesPerBite;
        for (var step = 0; step < offer.MoochSteps; step++)
            minutes = (minutes * 1.3) + MinutesPerBite;
        if (offer.Legendary)
            minutes *= 4;
        if (offer.NeedsLure)
            minutes *= 1.3;
        minutes += offer.Predators * MinutesPerBite * 2;
        return Math.Max(minutes, offer.Entry.HighReward / MaxTopScripsPerMinute);
    }

    public static double ScripsPerHour(FishOffer offer, FishTally tally)
    {
        ArgumentNullException.ThrowIfNull(offer);
        return tally.Minutes >= MeasuredMinutes ? tally.Scrips / tally.Minutes * 60 : ExpectedScrips(offer.Entry) / MinutesPerCatch(offer) * 60;
    }

    public static FishMove? Next(IReadOnlyList<FishOffer> offers, IReadOnlyDictionary<uint, FishTally> tallies, DateTimeOffset now)
    {
        var ranked = Rank(offers, tallies, now);
        if (ranked.Count == 0)
            return null;
        var best = ranked.FirstOrDefault(static move => move.Offer.Wait <= MaxWait) ?? ranked[0];
        var better = ranked
            .Where(move => move.Offer.Wait > TimeSpan.Zero && move.Offer.Wait > best.Offer.Wait && move.Offer.Wait < best.Slice + SliceMargin
                && move.ScripsPerHour > best.ScripsPerHour * WorthSwitching)
            .MinBy(static move => move.Offer.Wait);
        if (better is null)
            return best;
        var slice = better.Offer.Wait - SliceMargin;
        // Nothing sensible fits in between: go there and wait.
        return slice < ShortestVisit
            ? better
            : best with { Slice = slice < best.Slice ? slice : best.Slice, WaitingFor = better.Offer };
    }

    /// <summary>All that can be fished, best first; the rate of a visit counts the trip and the wait.</summary>
    public static IReadOnlyList<FishMove> Rank(
        IReadOnlyList<FishOffer> offers, IReadOnlyDictionary<uint, FishTally> tallies, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(offers);
        ArgumentNullException.ThrowIfNull(tallies);
        var result = new List<(FishMove Move, double Value)>();
        foreach (var offer in offers)
        {
            var tally = tallies.GetValueOrDefault(offer.Entry.ItemId);
            if (tally is { Minutes: >= HopelessMinutes, Catches: 0 })
                continue;
            var rate = ScripsPerHour(offer, tally);
            if (rate <= 0)
                continue;
            var visit = Slice;
            if (offer.WindowEnd is { } end)
            {
                var open = end - now - (offer.Wait > TimeSpan.Zero ? offer.Wait : TimeSpan.Zero)
                    - TimeSpan.FromMinutes(offer.Wait > TimeSpan.Zero ? 0 : Travel(offer));
                visit = open < visit ? open : visit;
            }

            if (visit < ShortestVisit)
                continue;
            var waiting = Math.Max(Math.Max(0, offer.Wait.TotalMinutes), Travel(offer));
            result.Add((new FishMove(offer, visit, rate), rate * visit.TotalMinutes / (waiting + visit.TotalMinutes)));
        }

        return result.OrderByDescending(static entry => entry.Value)
            .ThenBy(static entry => entry.Move.Offer.MoochSteps)
            .ThenByDescending(static entry => entry.Move.Offer.Entry.LevelMin)
            .Select(static entry => entry.Move)
            .ToArray();
    }

    /// <summary>How many to catch: what is still missing at the average, never more than the cap or the bag has room for.</summary>
    public static int Quantity(CollectableEntry entry, int scrips, int target, int cap, int slots)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var expected = ExpectedScrips(entry);
        var missing = Math.Min(target, cap) - scrips;
        if (missing <= 0 || expected <= 0 || slots <= 0)
            return 0;
        var top = Math.Max(1, Math.Max(entry.HighReward, entry.LowReward));
        return Math.Min(Math.Min((int)Math.Ceiling(missing / expected), (cap - scrips) / top), slots);
    }

    private static double Travel(FishOffer offer) => offer.InCurrentZone ? SameZoneMinutes : TravelMinutes;
}
