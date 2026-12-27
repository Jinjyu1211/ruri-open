using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Ruri.Core.Progression;

/// <summary>What a facet asks for at one contribution rank.</summary>
/// <param name="Quantity">Items per slot of the delivery window.</param>
/// <param name="Scrips">Per slot; high quality pays <see cref="CrystariumDeliveries.HqPercent"/>.</param>
public sealed record CrystariumRequest(int Rank, uint ItemId, int Quantity, int Level, int Scrips, int Gil, uint Exp);

/// <summary>One of the five departments of the 中庸工艺馆 (row of HugeCraftworksNpc).</summary>
public sealed record CrystariumFacet(int Index, uint NpcId, string NpcName, IReadOnlyList<uint> Jobs, IReadOnlyList<CrystariumRequest> Requests)
{
    public string Name => CrystariumDeliveries.FacetNames[Index];

    public CrystariumRequest? At(int rank) => Requests.FirstOrDefault(request => request.Rank == rank);
}

/// <summary>A story quest of a facet.</summary>
/// <param name="Rank">Contribution rank the NPC gives it at.</param>
public readonly record struct CrystariumStory(int Facet, int Rank, ushort Quest);

/// <summary>The open delivery window.</summary>
/// <param name="Delivered">Slots handed in at this rank so far, of six.</param>
/// <param name="Filled">One entry per slot that is still open.</param>
/// <param name="CurrencyMax">Cap of the scrip it pays in.</param>
/// <param name="Reward">Scrips for what is in the slots.</param>
public sealed record CrystariumWindow(
    int Facet, int Rank, int Delivered, uint ItemId, int Quantity, IReadOnlyList<bool> Filled,
    uint CurrencyId, int CurrencyOwned, int CurrencyMax, int Reward)
{
    public int Open => Filled.Count;
}

/// <summary>Where a facet stands. The exact rank below 4 is only known from its window.</summary>
/// <param name="Delivered">-1 = not known.</param>
public readonly record struct CrystariumStanding(int MinRank, int MaxRank, int Delivered = -1)
{
    public bool Exact => MinRank == MaxRank;
}

public enum CrystariumMove
{
    /// <summary>All ranks are reached.</summary>
    Done,
    Deliver,
    Story,
    Blocked,
}

public readonly record struct CrystariumNext(CrystariumMove Move, ushort Quest = 0, string Why = "");

public enum CrystariumFillAction
{
    Refuse,
    Fill,
    Deliver,
}

public readonly record struct CrystariumFill(CrystariumFillAction Action, int Slot = -1, string Why = "");

/// <summary>An item to have in the bag.</summary>
public readonly record struct CrystariumNeed(CrystariumRequest Request, int Slots);

/// <summary>
/// Crystarium deliveries (水晶都 中庸工艺馆交易). Five facets with four requests (level 70/73/75/78), six slots
/// each; the fourth and fifth contribution rank open the 75 and 80 story quest. Facts from the CN client of
/// 2026-11-24: HugeCraftworksNpc / HugeCraftworksRank, QuestDerivedClass (class 5 = the fifteen story quests,
/// offered only when listed in PlayerState.CompletedCrystariumDeliveryQuests; class 6 = 3242, which needs all
/// five level 80 quests and 3654), custom talks 567-571, agent 342.
/// </summary>
public static class CrystariumDeliveries
{
    public const uint Territory = 819;
    public const ushort UnlockQuest = 3655;
    public const int SlotsPerRank = 6;
    public const int LastRank = 5;
    public const int HqPercent = 150;
    public const uint FisherJob = 18;

    private const ushort FirstStory = 3227;
    private const ushort LastStory = 3241;
    private const int StoriesPerFacet = 3;
    private const string MenuText = "中庸工艺馆交易";

    private static readonly int[] StoryRanks = [1, 4, 5];

    /// <summary>In sheet order (Addon 12577).</summary>
    public static readonly IReadOnlyList<string> FacetNames = ["金属工艺", "手工工艺", "食药工艺", "大地资源", "水生资源"];

    /// <summary>Where the NPCs stand (Level sheet), in sheet order.</summary>
    public static readonly IReadOnlyList<Vector3> NpcPositions =
    [
        new(9.30f, 20.19f, -124.54f), new(10.24f, 20.19f, -138.22f), new(-19.49f, 20.16f, -130.16f),
        new(-3.16f, 20.16f, -148.90f), new(-8.93f, 20.19f, -119.16f),
    ];

    /// <param name="quest">Short quest id.</param>
    public static CrystariumStory? StoryOf(uint quest)
        => quest is >= FirstStory and <= LastStory
            ? new CrystariumStory((int)(quest - FirstStory) / StoriesPerFacet, StoryRanks[(quest - FirstStory) % StoriesPerFacet], (ushort)quest)
            : null;

    public static IReadOnlyList<CrystariumStory> Stories(int facet)
        => Enumerable.Range(0, StoriesPerFacet).Select(i => StoryOf((uint)(FirstStory + (facet * StoriesPerFacet) + i))!.Value).ToArray();

    /// <summary>Why the NPC does not give the story quest yet; null = it does, or it is none of these.</summary>
    /// <param name="open">Story quests the server has opened.</param>
    public static string? WhyNotOffered(uint quest, IReadOnlySet<ushort> open)
    {
        ArgumentNullException.ThrowIfNull(open);
        // The first one opens with the unlock quest, which the sheet has as its prerequisite.
        return StoryOf(quest) is { Rank: > 1 } story && !open.Contains(story.Quest)
            ? $"要先在水晶都中庸工艺馆把「{FacetNames[story.Facet]}」交到 {story.Rank} 级"
            : null;
    }

    /// <param name="seen">The facet's window as it was last seen, if it was.</param>
    public static CrystariumStanding Standing(int facet, IReadOnlySet<ushort> open, IReadOnlySet<ushort> completed, CrystariumWindow? seen)
    {
        ArgumentNullException.ThrowIfNull(open);
        ArgumentNullException.ThrowIfNull(completed);
        bool Reached(CrystariumStory story) => open.Contains(story.Quest) || completed.Contains(story.Quest);
        var stories = Stories(facet);
        if (Reached(stories[2]))
            return new CrystariumStanding(LastRank, LastRank);
        if (!completed.Contains(stories[0].Quest))
            return default;
        var known = seen?.Facet == facet ? seen : null;
        if (Reached(stories[1]))
            return new CrystariumStanding(4, 4, known is { Rank: 4 } ? known.Delivered : -1);
        return known is { Rank: >= 1 and <= 3 }
            ? new CrystariumStanding(known.Rank, known.Rank, known.Delivered)
            : new CrystariumStanding(1, 3);
    }

    /// <summary>What comes next for a facet. The NPC takes no delivery while a story quest is waiting.</summary>
    /// <param name="level">Of the job that delivers.</param>
    public static CrystariumNext Next(CrystariumFacet facet, IReadOnlySet<ushort> open, IReadOnlySet<ushort> completed, int level, CrystariumWindow? seen)
    {
        ArgumentNullException.ThrowIfNull(facet);
        var standing = Standing(facet.Index, open, completed, seen);
        if (!completed.Contains(UnlockQuest))
            return new(CrystariumMove.Blocked, Why: "还没完成「中庸工艺馆」");
        var stories = Stories(facet.Index);
        if (standing.MaxRank == 0)
            return new(CrystariumMove.Story, stories[0].Quest);
        foreach (var story in stories.Skip(1))
        {
            if (!open.Contains(story.Quest) || completed.Contains(story.Quest))
                continue;
            var needed = story.Rank == LastRank ? 80 : 75;
            return level >= needed
                ? new(CrystariumMove.Story, story.Quest)
                : new(CrystariumMove.Blocked, story.Quest, $"接下来的剧情任务要 {needed} 级");
        }

        if (standing.MinRank >= LastRank)
            return new(CrystariumMove.Done);
        if (facet.At(standing.MinRank) is not { } request)
            return new(CrystariumMove.Blocked, Why: $"客户端数据里没有 {standing.MinRank} 级的交纳品");
        return level >= request.Level
            ? new(CrystariumMove.Deliver)
            : new(CrystariumMove.Blocked, Why: $"{standing.MinRank} 级的交纳品要 {request.Level} 级才能交");
    }

    /// <summary>
    /// What the open rank still needs and what the ranks after it will, as far as the level reaches: bought and
    /// made in one batch.
    /// </summary>
    public static IReadOnlyList<CrystariumNeed> Batch(CrystariumFacet facet, CrystariumWindow window, int level)
    {
        ArgumentNullException.ThrowIfNull(facet);
        ArgumentNullException.ThrowIfNull(window);
        return facet.Requests.Where(request => request.Rank == window.Rank || (request.Rank > window.Rank && request.Level <= level))
            .OrderBy(static request => request.Rank)
            .Select(request => new CrystariumNeed(request, request.Rank == window.Rank ? window.Open : SlotsPerRank))
            .ToArray();
    }

    /// <summary>Slots the bag fills; a slot takes one quality only.</summary>
    public static int SlotsReady(int hq, int nq, int perSlot)
        => perSlot <= 0 ? 0 : (Math.Max(0, hq) / perSlot) + (Math.Max(0, nq) / perSlot);

    /// <summary>High quality copies still to make (or copies to gather) for a number of slots.</summary>
    public static int Missing(int slots, int hq, int nq, int perSlot)
    {
        var without = slots - SlotsReady(hq, nq, perSlot);
        return without <= 0 ? 0 : (without * perSlot) - (Math.Max(0, hq) % perSlot);
    }

    /// <summary>The same for gathered items, which have no high quality.</summary>
    public static int MissingPlain(int slots, int owned, int perSlot) => Math.Max(0, (slots * perSlot) - owned);

    /// <summary>Most scrips a delivery can pay.</summary>
    public static int MostScrips(CrystariumRequest request, int slots)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Scrips * slots * HqPercent / 100;
    }

    /// <summary>Why the window is not the expected one; null = it is. Anything unknown is left to the player.</summary>
    public static string? WhyNotThisWindow(CrystariumFacet facet, CrystariumWindow window)
    {
        ArgumentNullException.ThrowIfNull(facet);
        ArgumentNullException.ThrowIfNull(window);
        if (window.Facet != facet.Index)
            return $"打开的不是{facet.NpcName}的交纳窗口";
        if (facet.At(window.Rank) is not { } request)
            return $"交纳窗口的贡献等级（{window.Rank}）和客户端数据对不上";
        if (request.ItemId != window.ItemId || request.Quantity != window.Quantity)
            return $"交纳窗口要的物品（{window.ItemId}×{window.Quantity}）和客户端数据（{request.ItemId}×{request.Quantity}）对不上";
        return window.Open is >= 1 and <= SlotsPerRank && window.Delivered + window.Open == SlotsPerRank
            ? null
            : $"交纳窗口的格数（已交 {window.Delivered}，还有 {window.Open}）对不上";
    }

    /// <summary>The next click in the window.</summary>
    /// <param name="hq">Copies in the bag; what lies in the slots still counts.</param>
    public static CrystariumFill NextFill(CrystariumWindow window, int hq, int nq)
    {
        ArgumentNullException.ThrowIfNull(window);
        var ready = SlotsReady(hq, nq, window.Quantity);
        if (ready < window.Open)
            return new(CrystariumFillAction.Refuse, Why: $"要交的物品不够：够交 {ready} 格，要 {window.Open} 格");
        var slot = window.Filled.ToList().IndexOf(false);
        if (slot >= 0)
            return new(CrystariumFillAction.Fill, slot);
        return window.CurrencyMax > 0 && window.CurrencyOwned + window.Reward > window.CurrencyMax
            ? new(CrystariumFillAction.Refuse, Why: CapText(window.CurrencyOwned, window.Reward, window.CurrencyMax))
            : new(CrystariumFillAction.Deliver);
    }

    public static string CapText(int owned, int reward, int cap) => $"票据已有 {owned}，再得 {reward} 会超过上限 {cap}，先花掉一些再交";

    /// <summary>Entry of the NPC's menu that opens the deliveries; -1 = none.</summary>
    public static int MenuEntry(IReadOnlyList<string> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        return entries.ToList().FindIndex(static entry => entry.Contains(MenuText, StringComparison.Ordinal));
    }

    /// <summary>"贡献等级 2 级，这一级交了 3/6 格".</summary>
    public static string Text(CrystariumStanding standing)
    {
        if (standing.MaxRank == 0)
            return "还没开始";
        if (standing.MinRank >= LastRank)
            return "贡献等级 5 级（已满）";
        return (standing.Exact ? $"贡献等级 {standing.MinRank} 级" : $"贡献等级在 {standing.MinRank} 到 {standing.MaxRank} 级之间（打开交纳窗口才读得到准确的）")
               + (standing.Delivered >= 0 ? $"，这一级交了 {standing.Delivered}/{SlotsPerRank} 格" : string.Empty);
    }
}
