using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Ruri.Core.Market;

public sealed record MarketListing(
    int UnitPrice,
    int Quantity,
    bool Hq,
    uint WorldId,
    string WorldName,
    DateTimeOffset ReviewedAt);

public sealed record MarketPriceQuote(
    uint ItemId,
    string DataCenter,
    DateTimeOffset FetchedAt,
    DateTimeOffset LastUploadAt,
    IReadOnlyList<MarketListing> Listings)
{
    /// <summary>Returns a quote containing only listings from one world.</summary>
    public MarketPriceQuote RestrictToWorld(string worldName)
    {
        if (string.IsNullOrWhiteSpace(worldName))
            throw new ArgumentException("A world name is required.", nameof(worldName));

        var normalized = worldName.Trim();
        return this with
        {
            Listings = Listings
                .Where(listing => string.Equals(
                    listing.WorldName?.Trim(), normalized, StringComparison.OrdinalIgnoreCase))
                .ToArray(),
        };
    }

    public bool TryCalculateCost(
        int quantity,
        bool hq,
        DateTimeOffset now,
        TimeSpan maximumAge,
        out MarketPurchaseCost cost)
        => TryCalculateCostCore(ScopedListings(), quantity, hq, now, maximumAge, out cost);

    public bool TryCalculateCostForWorld(
        int quantity,
        bool hq,
        uint worldId,
        string worldName,
        DateTimeOffset now,
        TimeSpan maximumAge,
        out MarketPurchaseCost cost)
    {
        var selected = ScopedListings().Where(listing => WorldMatches(listing, worldId, worldName));
        return TryCalculateCostCore(selected, quantity, hq, now, maximumAge, out cost);
    }

    public bool TryCalculateCheapestWorldCost(
        int quantity,
        bool hq,
        DateTimeOffset now,
        TimeSpan maximumAge,
        out MarketPurchaseCost cost,
        out uint worldId,
        out string worldName)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(quantity);
        var candidates = new List<(MarketPurchaseCost Cost, uint WorldId, string WorldName)>();
        var scopedListings = ScopedListings().ToArray();
        foreach (var group in scopedListings
                     .Where(listing => listing.WorldId != 0 || !string.IsNullOrWhiteSpace(listing.WorldName))
                     .GroupBy(listing => new { listing.WorldId, WorldName = listing.WorldName.Trim() }))
        {
            if (TryCalculateCostCore(group, quantity, hq, now, maximumAge, out var candidate))
                candidates.Add((candidate, group.Key.WorldId, group.Key.WorldName));
        }

        var selected = candidates
            .OrderBy(candidate => candidate.Cost.TotalPrice)
            .ThenBy(candidate => candidate.Cost.MaximumUnitPrice)
            .ThenBy(candidate => candidate.Cost.ListingCount)
            .ThenBy(candidate => candidate.WorldId)
            .ThenBy(candidate => candidate.WorldName, StringComparer.Ordinal)
            .FirstOrDefault();
        if (selected.WorldId != 0 || !string.IsNullOrWhiteSpace(selected.WorldName))
        {
            cost = selected.Cost;
            worldId = selected.WorldId;
            worldName = selected.WorldName;
            return true;
        }

        // Preserve the most useful failure (stale before insufficient) for diagnostics.
        var matching = scopedListings.Where(listing => listing.Hq == hq).ToArray();
        var available = matching.Sum(listing => Math.Max(0, listing.Quantity));
        DateTimeOffset? oldest = matching.Length == 0 ? null : matching.Min(listing => listing.ReviewedAt);
        cost = MarketPurchaseCost.Unavailable(
            quantity,
            hq,
            available,
            MarketQuoteFailure.InsufficientQuantity,
            oldest);
        worldId = 0;
        worldName = string.Empty;
        return false;
    }

    /// <summary>
    /// Gil per unit when <paramref name="count"/> are bought on the cheapest world, whole listings included; the lowest
    /// unit price when nothing fresh enough is listed. Null when nothing is listed.
    /// </summary>
    public int? EffectiveUnitPrice(int count, DateTimeOffset now)
    {
        if (!Listings.Any(static l => !l.Hq && l.UnitPrice > 0))
            return null;
        return TryCalculateCheapestWorldCost(Math.Max(1, count), false, now, TimeSpan.FromDays(30), out var cost, out _, out _)
            ? (int)Math.Ceiling(cost.TotalPrice / (double)Math.Max(1, count))
            : Listings.Where(static l => !l.Hq && l.UnitPrice > 0).Min(static l => l.UnitPrice);
    }

    private bool TryCalculateCostCore(
        IEnumerable<MarketListing> listings,
        int quantity,
        bool hq,
        DateTimeOffset now,
        TimeSpan maximumAge,
        out MarketPurchaseCost cost)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(quantity);
        if (maximumAge <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(maximumAge));

        var candidates = listings
            .Where(listing => listing.Hq == hq && listing.Quantity > 0 && listing.UnitPrice > 0)
            .OrderBy(listing => listing.UnitPrice)
            .ThenByDescending(listing => listing.Quantity)
            .ThenBy(listing => listing.WorldId)
            .ToArray();

        var remaining = quantity;
        var available = 0;
        var total = 0;
        var maximumUnitPrice = 0;
        var listingCount = 0;
        DateTimeOffset? oldestReview = null;

        foreach (var listing in candidates)
        {
            available = checked(available + listing.Quantity);
            if (remaining <= 0)
                continue;

            // A listing is bought whole (2026-11-29 理符: 2 needed, a stack of 99 bought, the round lost ~95,000 gil):
            // the cost is what the cheapest-first purchase really pays, so worlds with small stacks win.
            total = checked(total + checked(listing.Quantity * listing.UnitPrice));
            remaining -= listing.Quantity;
            listingCount++;
            maximumUnitPrice = Math.Max(maximumUnitPrice, listing.UnitPrice);
            oldestReview = oldestReview is null || listing.ReviewedAt < oldestReview
                ? listing.ReviewedAt
                : oldestReview;
        }

        if (remaining > 0)
        {
            cost = MarketPurchaseCost.Unavailable(
                quantity,
                hq,
                available,
                MarketQuoteFailure.InsufficientQuantity,
                oldestReview);
            return false;
        }

        if (IsOlderThan(LastUploadAt, now, maximumAge)
            || oldestReview is { } reviewedAt && IsOlderThan(reviewedAt, now, maximumAge))
        {
            cost = MarketPurchaseCost.Unavailable(
                quantity,
                hq,
                available,
                MarketQuoteFailure.Stale,
                oldestReview);
            return false;
        }

        cost = new MarketPurchaseCost(
            total,
            listingCount,
            maximumUnitPrice,
            quantity,
            hq,
            available,
            oldestReview,
            MarketQuoteFailure.None);
        return true;
    }

    private static bool WorldMatches(MarketListing listing, uint worldId, string worldName)
        => worldId != 0 && listing.WorldId == worldId
           || worldId == 0
           && !string.IsNullOrWhiteSpace(worldName)
           && string.Equals(listing.WorldName.Trim(), worldName.Trim(), StringComparison.OrdinalIgnoreCase);

    private IEnumerable<MarketListing> ScopedListings()
        => ChinaDataCenterCatalog.IsKnownDataCenter(DataCenter)
            ? Listings.Where(listing =>
                ChinaDataCenterCatalog.IsWorldInDataCenter(listing.WorldName, DataCenter))
            : Listings;

    private static bool IsOlderThan(DateTimeOffset timestamp, DateTimeOffset now, TimeSpan maximumAge)
        => now > timestamp && now - timestamp > maximumAge;
}

public readonly record struct MarketPurchaseCost(
    int TotalPrice,
    int ListingCount,
    int MaximumUnitPrice,
    int Quantity,
    bool Hq,
    int AvailableQuantity,
    DateTimeOffset? OldestListingReviewAt,
    MarketQuoteFailure Failure)
{
    public bool IsAvailable => Failure == MarketQuoteFailure.None;

    internal static MarketPurchaseCost Unavailable(
        int quantity,
        bool hq,
        int availableQuantity,
        MarketQuoteFailure failure,
        DateTimeOffset? oldestListingReviewAt)
        => new(
            0,
            0,
            0,
            quantity,
            hq,
            availableQuantity,
            oldestListingReviewAt,
            failure);
}

public enum MarketQuoteFailure
{
    None,
    InsufficientQuantity,
    Stale,
}

public interface IMarketPriceService
{
    Task<IReadOnlyDictionary<uint, MarketPriceQuote>> GetQuotesAsync(
        string dataCenter,
        IReadOnlyCollection<uint> itemIds,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyDictionary<uint, MarketPriceQuote>> GetQuotesAsync(
        string dataCenter,
        IReadOnlyCollection<uint> itemIds,
        bool forceRefresh,
        CancellationToken cancellationToken = default)
        => GetQuotesAsync(dataCenter, itemIds, cancellationToken);
}
