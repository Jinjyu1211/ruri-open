using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Quests.Model;

namespace Ruri.Quests.Dialogue;

/// <summary>The open delivery window of the Studium, the Crystalline Mean or Wachumeqimeqi.</summary>
/// <param name="ItemId">Item it asks for, collectable mark removed.</param>
/// <param name="Filled">One entry per slot.</param>
/// <param name="Owned">Copies of the item in the bags.</param>
public sealed record QuestCraftworksWindow(uint ItemId, IReadOnlyList<bool> Filled, int Owned, bool CanDeliver);

public enum QuestCraftworksAction
{
    Refuse,
    Fill,
    Deliver,
    Wait,
}

/// <param name="Slot">Slot to fill.</param>
/// <param name="Why">Plain Chinese, when refused.</param>
public readonly record struct QuestCraftworksStep(QuestCraftworksAction Action, int Slot = -1, string Why = "");

/// <summary>What to do with the delivery window.</summary>
public static class QuestCraftworksPlan
{
    private const uint CollectableOffset = 500_000;

    /// <summary>Item id as the sheets have it.</summary>
    public static uint BaseItem(uint itemId) => itemId is > CollectableOffset and < CollectableOffset * 2 ? itemId - CollectableOffset : itemId;

    /// <summary>Only the items the sequence's own steps make, gather, catch or name are handed over.</summary>
    public static IReadOnlySet<uint> ItemsOf(IReadOnlyList<QuestStep> steps)
    {
        ArgumentNullException.ThrowIfNull(steps);
        return steps.SelectMany(static step => step.ItemsToGather.Select(static item => item.ItemId).Append(step.ItemId ?? 0))
            .Where(static id => id != 0)
            .ToHashSet();
    }

    public static QuestCraftworksStep Next(QuestCraftworksWindow window, IReadOnlyList<QuestStep> steps)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (!ItemsOf(steps).Contains(BaseItem(window.ItemId)))
            return new(QuestCraftworksAction.Refuse, Why: $"交纳窗口要的物品（{window.ItemId}）不是这一步准备的，请自己交");
        if (window.Filled.Count == 0)
            return new(QuestCraftworksAction.Refuse, Why: "读不到交纳窗口的格子，请自己交");
        var slot = window.Filled.ToList().IndexOf(false);
        if (slot >= 0)
        {
            var missing = window.Filled.Count(static filled => !filled);
            // Items in the slots stay in the bags until they are delivered.
            return window.Owned < window.Filled.Count
                ? new(QuestCraftworksAction.Refuse, Why: $"要交的物品不够：有 {window.Owned} 个，要 {window.Filled.Count} 个（还空 {missing} 格）")
                : new(QuestCraftworksAction.Fill, slot);
        }

        return new(window.CanDeliver ? QuestCraftworksAction.Deliver : QuestCraftworksAction.Wait);
    }
}

/// <summary>Name of the company chocobo.</summary>
public static class QuestChocoboName
{
    private const int MinimumLength = 2;
    private const int MaximumLength = 20;

    /// <summary>Quests that end with naming it.</summary>
    public static bool IsNamedBy(QuestElementId quest) => quest is { Kind: QuestElementKind.Quest, Value: >= 700 and <= 702 };

    /// <summary>The name as it is typed, or null when it cannot be one.</summary>
    public static string? Clean(string? name)
    {
        var text = name?.Trim() ?? string.Empty;
        return text.Length is >= MinimumLength and <= MaximumLength && text.All(char.IsLetter) ? text : null;
    }
}
