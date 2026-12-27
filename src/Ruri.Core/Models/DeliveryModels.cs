using System;
using System.Collections.Generic;
using System.Linq;

namespace Ruri.Core.Models;

/// <summary>A real player currently visible in the local object table.</summary>
public sealed record NearbyPlayer(
    ulong GameObjectId,
    uint EntityId,
    string Name,
    string World,
    float Distance,
    bool IsTargetable);

/// <summary>One quality-specific line to place in a player trade.</summary>
public sealed record DeliveryLine(
    uint ItemId,
    string Name,
    int Quantity,
    bool Hq);

public enum DeliveryState
{
    Idle,
    Preparing,
    OpeningTrade,
    AddingItems,
    WaitingForPartner,
    Confirming,
    Completed,
    Failed,
    Cancelled,
}

public sealed record DeliveryLineStatus(
    DeliveryLine Line,
    int Sent,
    int Remaining,
    string State);

public sealed record DeliveryStatusSnapshot(
    DeliveryState State,
    string Message,
    string? TargetName,
    IReadOnlyList<DeliveryLineStatus> Lines)
{
    public static DeliveryStatusSnapshot Idle { get; } = new(
        DeliveryState.Idle,
        "就绪",
        null,
        Array.Empty<DeliveryLineStatus>());
}

public sealed record DeliveryResult(
    bool Success,
    DeliveryState State,
    string Message,
    IReadOnlyList<DeliveryLineStatus> Lines);

/// <summary>
/// Converts a preset into a deterministic, quality-aware delivery list before any game
/// interaction occurs. Invalid lines fail closed instead of sending a partial package.
/// </summary>
public static class DeliveryPlanBuilder
{
    public static bool TryBuild(
        PresetDocument preset,
        out IReadOnlyList<DeliveryLine> lines,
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
                lines = Array.Empty<DeliveryLine>();
                error = $"方案包含无效订单（物品 {order.ItemId}，数量 {order.Quantity}）。";
                return false;
            }

            // Collectables cannot be placed in a player trade. They are deliberately
            // rejected rather than silently treating collectability as ordinary quantity.
            if (order.Collectable)
            {
                lines = Array.Empty<DeliveryLine>();
                error = $"「{DisplayName(order)}」是收藏品，游戏交易不支持收藏品发货。";
                return false;
            }

            var key = (order.ItemId, order.Hq);
            aggregate.TryGetValue(key, out var current);
            var name = string.IsNullOrWhiteSpace(order.Name)
                ? $"Item {order.ItemId}"
                : order.Name.Trim();
            aggregate[key] = (
                string.IsNullOrWhiteSpace(current.Name) || current.Name.StartsWith("Item ", StringComparison.Ordinal)
                    ? name
                    : current.Name,
                checked(current.Quantity + order.Quantity));
        }

        lines = aggregate
            .OrderBy(static pair => pair.Key.ItemId)
            .ThenByDescending(static pair => pair.Key.Hq)
            .Select(static pair => new DeliveryLine(
                pair.Key.ItemId,
                pair.Value.Name,
                pair.Value.Quantity,
                pair.Key.Hq))
            .ToArray();
        error = lines.Count == 0 ? "方案没有可发货的订单。" : null;
        return lines.Count > 0;
    }

    private static string DisplayName(OrderImport order)
        => string.IsNullOrWhiteSpace(order.Name) ? $"Item {order.ItemId}" : order.Name.Trim();
}
