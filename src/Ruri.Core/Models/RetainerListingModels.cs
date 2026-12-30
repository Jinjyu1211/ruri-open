using System;
using System.Collections.Generic;
using System.Linq;

namespace Ruri.Core.Models;

/// <summary>
/// One quality-specific line to place on retainer market slots. <paramref name="RetainerId"/> is the
/// retainer whose own inventory holds the items, or <see cref="RetainerListingSource.PlayerBags"/>.
/// </summary>
public sealed record RetainerListingLine(
    uint ItemId,
    string Name,
    int Quantity,
    bool Hq,
    ulong RetainerId = RetainerListingSource.PlayerBags)
{
    public bool FromRetainer => RetainerId != RetainerListingSource.PlayerBags;
}

/// <summary>A concrete player inventory stack available for retainer listing.</summary>
public readonly record struct RetainerListingSourceStack(
    int Container,
    ushort Slot,
    uint ItemId,
    bool Hq,
    bool Collectable,
    int Quantity,
    bool InstanceUnsellable = false);

/// <summary>
/// Per-instance market rules. The Item sheet only says whether the item kind can be sold; one
/// copy of it is refused by the market board ("不可在市场出售") once it carries spiritbond, a free
/// company crest or a glamour.
/// </summary>
public static class MarketInstancePolicy
{
    public static bool IsSellable(ushort spiritbondOrCollectability, bool collectable, bool crestApplied, uint glamourId)
        => !collectable && spiritbondOrCollectability == 0 && !crestApplied && glamourId == 0;
}

/// <summary>History rows for confirmed retainer listings (shown as 上架 on the 记录 page).</summary>
public static class RetainerListingHistory
{
    /// <summary>A listing confirmed in the market slot at <paramref name="unitPrice"/>; the gil column carries the listed total.</summary>
    public static ProductionHistoryEntry Listed(RetainerListingMove move, string retainerName, uint unitPrice, DateTimeOffset occurredAtUtc)
        => new()
        {
            EventType = ProductionHistoryEventType.Sale,
            ItemId = move.ItemId,
            ItemName = move.Name,
            Quantity = move.Quantity,
            Quality = move.Hq ? ProductionHistoryQuality.Hq : ProductionHistoryQuality.Nq,
            GilCost = (long)unitPrice * move.Quantity,
            TradePartner = $"雇员 {retainerName} · 单价 {unitPrice:N0}",
            OccurredAtUtc = occurredAtUtc,
        };
}

/// <summary>One exact inventory-to-retainer-market movement.</summary>
public readonly record struct RetainerListingMove(
    int SourceContainer,
    ushort SourceSlot,
    ushort MarketSlot,
    uint ItemId,
    string Name,
    bool Hq,
    int Quantity);

public enum RetainerListingState
{
    Idle,
    Preparing,
    ReturningHome,
    Navigating,
    OpeningBell,
    SelectingRetainer,
    Listing,
    Completed,
    Failed,
    Cancelled,
}

public sealed record RetainerListingLineStatus(
    RetainerListingLine Line,
    int Listed,
    int Remaining,
    uint UnitPrice,
    string State);

public sealed record RetainerListingStatusSnapshot(
    RetainerListingState State,
    string Message,
    string? RetainerName,
    bool MarketReady,
    string MarketDetail,
    IReadOnlyList<RetainerListingLineStatus> Lines)
{
    public static RetainerListingStatusSnapshot Idle { get; } = new(
        RetainerListingState.Idle,
        "就绪",
        null,
        false,
        "尚未检查 Omni Toolbox。",
        Array.Empty<RetainerListingLineStatus>());

    public int TotalRequested => Lines.Sum(static line => line.Line.Quantity);
    public int TotalListed => Lines.Sum(static line => line.Listed);
    public double Progress => TotalRequested == 0 ? 0 : (double)TotalListed / TotalRequested;
}

public sealed record RetainerListingResult(
    bool Success,
    RetainerListingState State,
    string Message,
    IReadOnlyList<RetainerListingLineStatus> Lines);

/// <summary>Observable game state required before moving an item to a retainer market slot.</summary>
public readonly record struct RetainerSellUiSnapshot(
    bool RetainerAgentActive,
    bool SellListVisible,
    bool SellListReady,
    bool MarketLoaded,
    int MarketSize);

public static class RetainerListingUiPolicy
{
    /// <summary>The most a listing may cost in total; other plugins submit it as "no price yet".</summary>
    public const uint PlaceholderPrice = 999_999_999;

    /// <summary>
    /// The placeholder is submitted as a unit price but the client caps a listing's total at
    /// 999,999,999, so a stack of 3 reads back as 333,333,333 a piece: any unit price at or
    /// above placeholder / quantity is still the placeholder, not a real price.
    /// </summary>
    public static bool IsPlaceholderPrice(uint unitPrice, int quantity)
        => unitPrice == 0 || unitPrice >= PlaceholderPrice / (uint)System.Math.Max(1, quantity);

    /// <summary>What the client keeps of a unit price for this stack.</summary>
    public static uint CapUnitPrice(uint unitPrice, int quantity)
        => System.Math.Min(unitPrice, PlaceholderPrice / (uint)System.Math.Max(1, quantity));

    public static bool IsSellInventoryReady(RetainerSellUiSnapshot snapshot)
        => snapshot.RetainerAgentActive
            && snapshot.SellListVisible
            && snapshot.SellListReady
            && snapshot.MarketLoaded
            && snapshot.MarketSize >= RetainerListingAllocationPlanner.MaximumMarketSlots;
}

/// <summary>Builds a deterministic, quality-aware listing plan before game interaction.</summary>
public static class RetainerListingPlanBuilder
{
    public static bool TryBuild(
        PresetDocument preset,
        out IReadOnlyList<RetainerListingLine> lines,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(preset);
        var aggregate = new Dictionary<(uint ItemId, bool Hq), (string Name, int Quantity)>();

        foreach (var order in preset.Orders)
        {
            if (!order.Enabled)
                continue;
            if (order.ItemId == 0 || order.Quantity <= 0)
            {
                lines = Array.Empty<RetainerListingLine>();
                error = $"方案包含无效订单（物品 {order.ItemId}，数量 {order.Quantity}）。";
                return false;
            }
            if (order.Collectable)
            {
                lines = Array.Empty<RetainerListingLine>();
                error = $"「{DisplayName(order)}」是收藏品，不能通过雇员市场上架。";
                return false;
            }

            var key = (order.ItemId, order.Hq);
            aggregate.TryGetValue(key, out var current);
            var name = DisplayName(order);
            aggregate[key] = (
                string.IsNullOrWhiteSpace(current.Name)
                    || current.Name.StartsWith("Item ", StringComparison.Ordinal)
                        ? name
                        : current.Name,
                checked(current.Quantity + order.Quantity));
        }

        lines = aggregate
            .OrderBy(static pair => pair.Key.ItemId)
            .ThenByDescending(static pair => pair.Key.Hq)
            .Select(static pair => new RetainerListingLine(
                pair.Key.ItemId,
                pair.Value.Name,
                pair.Value.Quantity,
                pair.Key.Hq))
            .ToArray();
        error = lines.Count == 0 ? "方案没有可上架的订单。" : null;
        return lines.Count > 0;
    }

    private static string DisplayName(OrderImport order)
        => string.IsNullOrWhiteSpace(order.Name) ? $"Item {order.ItemId}" : order.Name.Trim();
}

/// <summary>
/// Allocates source stacks to one active retainer's actual empty market slots. The
/// returned quantity is exact: it is what MoveToRetainerMarket is asked to move.
/// </summary>
public static class RetainerListingAllocationPlanner
{
    public const int MaximumMarketSlots = 20;

    public static IReadOnlyList<RetainerListingMove> BuildBatch(
        IReadOnlyList<RetainerListingLine> lines,
        IReadOnlyDictionary<(uint ItemId, bool Hq), int> remaining,
        IReadOnlyList<RetainerListingSourceStack> sources,
        IReadOnlyList<ushort> emptyMarketSlots)
    {
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentNullException.ThrowIfNull(remaining);
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(emptyMarketSlots);

        var freeSlots = emptyMarketSlots
            .Where(static slot => slot < MaximumMarketSlots)
            .Distinct()
            .Order()
            .Take(MaximumMarketSlots)
            .ToArray();
        if (freeSlots.Length == 0)
            return Array.Empty<RetainerListingMove>();

        var moves = new List<RetainerListingMove>(freeSlots.Length);
        var nextMarketSlot = 0;
        foreach (var line in lines)
        {
            if (!remaining.TryGetValue((line.ItemId, line.Hq), out var needed) || needed <= 0)
                continue;

            foreach (var source in sources
                         .Where(source => source.ItemId == line.ItemId
                             && source.Hq == line.Hq
                             && !source.Collectable
                             && !source.InstanceUnsellable
                             && source.Quantity > 0)
                         .OrderBy(static source => source.Container)
                         .ThenBy(static source => source.Slot))
            {
                if (needed <= 0 || nextMarketSlot >= freeSlots.Length)
                    break;

                var quantity = Math.Min(needed, source.Quantity);
                moves.Add(new RetainerListingMove(
                    source.Container,
                    source.Slot,
                    freeSlots[nextMarketSlot++],
                    line.ItemId,
                    line.Name,
                    line.Hq,
                    quantity));
                needed -= quantity;
            }

            if (nextMarketSlot >= freeSlots.Length)
                break;
        }

        return moves;
    }
}
