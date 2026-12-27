using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Models;

namespace Ruri.Core.Inventory;

/// <summary>One of the character's own listings, read from the open retainer's market slots.</summary>
public sealed record OwnListing(ulong RetainerId, string RetainerName, int Slot, uint ItemId, string Name, bool Hq, int Quantity, uint Price)
{
    /// <summary>What a vendor pays for one; a listing below it is worse than the vendor.</summary>
    public uint VendorPrice { get; init; }
}

/// <summary>One offer on the home world's market board.</summary>
public readonly record struct MarketOffer(bool Hq, uint UnitPrice, int Quantity, ulong RetainerId, bool Mannequin = false);

/// <summary>A market answer received in this run. <paramref name="Complete"/> is false when the board may hold more than was read.</summary>
public sealed record MarketSnapshot(uint ItemId, DateTimeOffset ReadAt, bool Complete, IReadOnlyList<MarketOffer> Offers);

public enum RepriceAction
{
    Keep,
    Set,
}

public sealed record RepriceDecision(OwnListing Listing, RepriceAction Action, uint NewPrice, string Reason);

/// <summary>改价 rules.</summary>
public sealed record RepriceRules
{
    /// <summary>Gil below the cheapest other seller.</summary>
    public uint Undercut { get; init; } = 1;

    /// <summary>A single change may not take more than this share off the current price (0–1).</summary>
    public double MaxDrop { get; init; } = 0.5;

    /// <summary>Never below this, whatever the vendor pays.</summary>
    public uint MinimumPrice { get; init; } = 1;

    /// <summary>Older market answers are not used.</summary>
    public TimeSpan MaxAge { get; init; } = TimeSpan.FromMinutes(5);
}

/// <summary>
/// Decides the new price of own listings. HQ and NQ are separate markets, own retainers never count
/// as competition, a listing that is already the cheapest stays, and nothing goes below the vendor
/// price. Anything unknown keeps the current price.
/// </summary>
public static class RetainerRepricePolicy
{
    public static RepriceDecision Decide(
        OwnListing listing, MarketSnapshot? market, IReadOnlySet<ulong> ownRetainers, RepriceRules rules, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(listing);
        ArgumentNullException.ThrowIfNull(ownRetainers);
        ArgumentNullException.ThrowIfNull(rules);
        RepriceDecision Keep(string reason) => new(listing, RepriceAction.Keep, listing.Price, reason);
        if (market is null || market.ItemId != listing.ItemId)
            return Keep("没查到市场价");
        if (now - market.ReadAt > rules.MaxAge)
            return Keep("市场价太旧");
        if (ownRetainers.Count == 0)
            return Keep("不知道哪些是自己的雇员");
        var others = market.Offers
            .Where(o => o.Hq == listing.Hq && !o.Mannequin && o.UnitPrice > 0 && !ownRetainers.Contains(o.RetainerId))
            .Select(static o => o.UnitPrice).ToArray();
        if (others.Length == 0)
            return Keep(market.Complete ? "没有别人在卖" : "市场数据没读全");
        var lowest = others.Min();
        var placeholder = RetainerListingUiPolicy.IsPlaceholderPrice(listing.Price, listing.Quantity);
        if (!placeholder && listing.Price < lowest)
            return Keep(listing.Price * 2L < lowest ? $"已经最低（别人最低 {lowest:N0}，可以手动提价）" : "已经最低");
        var floor = Math.Max(NewListingPriceGuard.VendorPrice(listing.VendorPrice, listing.Hq), Math.Max(1u, rules.MinimumPrice));
        if (lowest <= floor)
            return Keep($"别人卖 {lowest:N0}，低于底价 {floor:N0}，不跟");
        var target = Math.Max(floor, lowest > rules.Undercut ? lowest - rules.Undercut : 1);
        if (target == listing.Price)
            return Keep("价格不变");
        if (!placeholder && target < listing.Price * (1 - rules.MaxDrop))
            return Keep($"要从 {listing.Price:N0} 降到 {target:N0}，降太多，没改");
        return new RepriceDecision(listing, RepriceAction.Set, target, $"别人最低 {lowest:N0}");
    }
}

/// <summary>Which listings 改价 looks at.</summary>
/// <param name="ItemId">0 = every item.</param>
/// <param name="Retainer">Empty = every retainer.</param>
public readonly record struct RepriceFilter(uint ItemId, string Retainer);

/// <summary>A listing as the preview showed it (slots move when something sells, so not the slot).</summary>
public readonly record struct RepriceKey(ulong RetainerId, uint ItemId, bool Hq, int Quantity, uint Price)
{
    public static RepriceKey Of(OwnListing listing)
        => new(listing.RetainerId, listing.ItemId, listing.Hq, listing.Quantity, listing.Price);
}

/// <summary>The last 改价 preview or run.</summary>
/// <param name="Go">False: a preview.</param>
public sealed record RepriceReport(bool Go, RepriceFilter Filter, bool Success, IReadOnlyList<RepriceDecision> Decisions, int Changed, DateTimeOffset At);

/// <summary>Prices are only changed after a preview of the same listings, and only those it showed as changing.</summary>
public static class RepriceRunPolicy
{
    public const int DefaultMaxChanges = 20;

    /// <summary>Ten retainers with twenty listings each.</summary>
    public const int MaxChangesLimit = 200;

    /// <summary>Older previews have to be made again.</summary>
    public static readonly TimeSpan PreviewMaxAge = TimeSpan.FromMinutes(30);

    /// <summary>Why prices must not be changed now; null when they may.</summary>
    public static string? BlockReason(RepriceReport? last, RepriceFilter filter, DateTimeOffset now)
    {
        if (last is null || last.Go)
            return "先预览。";
        if (last.Filter != filter)
            return "条件改过了，再预览一次。";
        if (!last.Success)
            return "预览没有做完，再预览一次。";
        if (now < last.At || now - last.At > PreviewMaxAge)
            return "预览太旧了，再预览一次。";
        return last.Decisions.Any(static d => d.Action == RepriceAction.Set) ? null : "没有要改的。";
    }

    /// <summary>The listings a run may change.</summary>
    public static IReadOnlySet<RepriceKey> Approved(RepriceReport preview)
    {
        ArgumentNullException.ThrowIfNull(preview);
        return preview.Go || !preview.Success
            ? new HashSet<RepriceKey>()
            : preview.Decisions.Where(static d => d.Action == RepriceAction.Set).Select(static d => RepriceKey.Of(d.Listing)).ToHashSet();
    }
}

/// <summary>Checks the price DailyRoutines gave a new listing before ruri leaves it up.</summary>
public static class NewListingPriceGuard
{
    /// <summary>What a vendor pays for one copy: a tenth more for HQ (rounded up).</summary>
    public static uint VendorPrice(uint sheetPrice, bool hq) => hq ? sheetPrice + (sheetPrice + 9) / 10 : sheetPrice;

    /// <summary>Reason the listing must come back, or null.</summary>
    public static string? Refuse(uint unitPrice, uint vendorPrice, bool hq)
    {
        var vendor = VendorPrice(vendorPrice, hq);
        return unitPrice < vendor ? $"市场价 {unitPrice:N0} 低于商店收购价 {vendor:N0}" : null;
    }
}

/// <summary>Keeps one copy of a gear set piece out of a listing unless another copy is worn or in the armoury.</summary>
public static class ListingGearGuard
{
    /// <param name="bagCount">Copies in the main bag.</param>
    /// <param name="copyElsewhere">A copy of the same quality is worn or in the armoury chest.</param>
    public static int Listable(bool inGearset, int bagCount, bool copyElsewhere)
        => !inGearset || copyElsewhere ? bagCount : Math.Max(0, bagCount - 1);
}
