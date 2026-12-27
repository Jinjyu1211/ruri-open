using System;
using System.Collections.Generic;
using System.Linq;

namespace Ruri.Core.Progression;

/// <summary>
/// One collectable the appraiser accepts (CollectablesShopItem), with its collectability tiers
/// and scrip rewards. <see cref="TabIndex"/> is the appraiser tab (0 CRP … 7 CUL, 8 MIN,
/// 9 BTN, 10 FSH), which is also the job order of the turn-in window.
/// </summary>
public sealed record CollectableEntry
{
    public required uint ItemId { get; init; }
    public string Name { get; init; } = string.Empty;
    public required int TabIndex { get; init; }
    public int LevelMin { get; init; }
    public int LevelMax { get; init; }
    public int LowCollectability { get; init; }
    public int MidCollectability { get; init; }
    public int HighCollectability { get; init; }
    public uint RewardItemId { get; init; }
    public int LowReward { get; init; }
    public int MidReward { get; init; }
    public int HighReward { get; init; }

    /// <summary>Difficulty stars (★ in the turn-in window).</summary>
    public int Stars { get; init; }

    /// <summary>ClassJob id of the tab (8–18).</summary>
    public uint ClassJobId => (uint)(TabIndex + 8);

    public bool IsCrafted => TabIndex <= 7;

    public bool IsFish => TabIndex == 10;

    /// <summary>Reward for a turn-in of the given collectability (0 below the lowest tier).</summary>
    public int RewardFor(int collectability)
        => collectability >= HighCollectability && HighCollectability > 0 ? HighReward
            : collectability >= MidCollectability && MidCollectability > 0 ? MidReward
            : collectability >= LowCollectability ? LowReward
            : 0;
}

public sealed class CollectableCatalog
{
    public static CollectableCatalog Empty { get; } = new([]);

    public CollectableCatalog(IEnumerable<CollectableEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        Entries = entries.Where(static entry => entry.ItemId != 0)
            .GroupBy(static entry => entry.ItemId)
            .Select(static group => group.First())
            .OrderBy(static entry => entry.TabIndex)
            .ThenBy(static entry => entry.LevelMin)
            .ToArray();
        _byItem = Entries.ToDictionary(static entry => entry.ItemId);
    }

    private readonly Dictionary<uint, CollectableEntry> _byItem;

    public IReadOnlyList<CollectableEntry> Entries { get; }

    public CollectableEntry? Get(uint itemId) => _byItem.GetValueOrDefault(itemId);

    /// <summary>
    /// Row index the turn-in window's "select item" callback expects. The window shows held
    /// items first (of their level group), but the callback counts rows in the natural order: highest lower level first, then highest upper level,
    /// starred rows first, then item id (verified in game 2026-11-22: 收藏用钛金矿 = 5 in the
    /// miner tab). -1 when the item is not in the tab.
    /// </summary>
    public int TurnInRowIndex(uint itemId)
        => TurnInOrder(itemId).FindIndex(e => e.ItemId == itemId);

    /// <summary>The rows of the item's tab in natural order.</summary>
    public List<CollectableEntry> TurnInOrder(uint itemId)
    {
        if (Get(itemId) is not { } entry)
            return [];
        return Entries.Where(e => e.TabIndex == entry.TabIndex)
            .OrderByDescending(static e => e.LevelMin)
            .ThenByDescending(static e => e.LevelMax)
            .ThenByDescending(static e => e.Stars)
            .ThenBy(static e => e.ItemId)
            .ToList();
    }
}

/// <summary>What a collectable run should produce and hand in.</summary>
public sealed record CollectableRoutePlan(
    CollectableEntry Entry,
    int Quantity,
    int ExpectedScrips,
    int TargetCollectability,
    string Summary);

public static class CollectableRoutePlanner
{
    /// <summary>
    /// Picks the collectable a job should make for a scrip: the best-paying entry the job can
    /// make (fish are left to the fisher). Ties go to the higher level.
    /// </summary>
    public static CollectableEntry? BestFor(CollectableCatalog catalog, uint classJobId, int jobLevel, uint scripItemId)
        => Candidates(catalog, classJobId, jobLevel, scripItemId).FirstOrDefault();

    /// <summary>Every collectable the job can make for the scrip, best first.</summary>
    public static IEnumerable<CollectableEntry> Candidates(CollectableCatalog catalog, uint classJobId, int jobLevel, uint scripItemId)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        return catalog.Entries
            .Where(entry => entry.ClassJobId == classJobId && !entry.IsFish
                && entry.RewardItemId == scripItemId && entry.LevelMin <= jobLevel)
            .OrderByDescending(static entry => entry.HighReward)
            .ThenByDescending(static entry => entry.LevelMin);
    }

    /// <summary>Every fish the appraiser pays the scrip for; which one to go for is chosen by <see cref="FishScripRules"/>.</summary>
    public static IEnumerable<CollectableEntry> FishCandidates(CollectableCatalog catalog, int jobLevel, uint scripItemId)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        return catalog.Entries.Where(entry => entry.IsFish && entry.RewardItemId == scripItemId && entry.LevelMin <= jobLevel && entry.LowReward > 0);
    }

    /// <summary>The fisher's goal; the fish are chosen while fishing.</summary>
    private static (CollectableRoutePlan? Plan, string Reason) PlanFish(
        CollectableCatalog catalog, int jobLevel, uint scripItemId, int currentScrips, int targetScrips, int maxItems)
    {
        var fish = FishCandidates(catalog, jobLevel, scripItemId).OrderBy(FishScripRules.ExpectedScrips).ToArray();
        if (fish.Length == 0)
            return (null, $"捕鱼人 {jobLevel} 级没有能换{ScripIds.Name(scripItemId)}的收藏鱼"
                + (scripItemId == ScripIds.OrangeGatherer ? "（橙票需要 100 级）。" : "。"));
        var target = Math.Min(Math.Max(0, targetScrips), ScripIds.Cap);
        if (currentScrips >= target)
            return (null, $"{ScripIds.Name(scripItemId)}已有 {currentScrips}，已达到目标 {target}。");
        var fitting = fish.Where(entry => currentScrips + Math.Max(entry.HighReward, entry.LowReward) <= ScripIds.Cap).ToArray();
        if (fitting.Length == 0)
            return (null, $"{ScripIds.Name(scripItemId)}已有 {currentScrips}，再交一个就超过上限 {ScripIds.Cap}。");
        var typical = fitting[fitting.Length / 2];
        var quantity = Math.Max(1, FishScripRules.Quantity(typical, currentScrips, target, ScripIds.Cap, maxItems));
        var expected = (int)(quantity * FishScripRules.ExpectedScrips(typical));
        return (new CollectableRoutePlan(typical, quantity, expected, typical.LowCollectability,
                $"捕鱼人钓收藏品：按天气、时间挑每小时票数最高的鱼（{fitting.Length} 种能换），{ScripIds.Name(scripItemId)} {currentScrips} → {target}。"),
            $"还差 {target - currentScrips}。");
    }

    /// <summary>Scrips the held copies pay, counted as "at least the low / mid / high collectability".</summary>
    public static int HeldValue(CollectableEntry entry, int low, int mid, int high)
    {
        ArgumentNullException.ThrowIfNull(entry);
        high = Math.Max(0, high);
        mid = Math.Max(high, mid);
        low = Math.Max(mid, low);
        return high * entry.HighReward + (mid - high) * entry.MidReward + (low - mid) * entry.LowReward;
    }

    /// <summary>
    /// How many to craft before handing in: collectables do not stack, and the materials of the
    /// batch lie in the bag first (one slot each, plus two for intermediates). 0 = no room.
    /// </summary>
    public static int CraftBatch(int wanted, int freeSlots, int materialKinds)
    {
        if (wanted <= 0 || freeSlots < 2)
            return 0;
        return Math.Min(wanted, Math.Max(1, freeSlots - Math.Max(1, materialKinds) - 2));
    }

    /// <summary>
    /// How many of the best collectable to make so the scrip balance reaches the target (capped at
    /// the 4000 scrip cap), planned at the top tier the player asked for. Null with a reason when
    /// the job has nothing to make or the balance is already there.
    /// </summary>
    public static (CollectableRoutePlan? Plan, string Reason) Plan(
        CollectableCatalog catalog,
        uint classJobId,
        int jobLevel,
        uint scripItemId,
        int currentScrips,
        int targetScrips,
        bool aimHighestTier = true,
        int maxItems = 60,
        CollectableEntry? chosen = null)
    {
        if (classJobId == JobNames.Fisher && chosen is null)
            return PlanFish(catalog, jobLevel, scripItemId, currentScrips, targetScrips, maxItems);
        var entry = chosen ?? BestFor(catalog, classJobId, jobLevel, scripItemId);
        if (entry is null)
            return (null, $"{JobNames.Name(classJobId)} {jobLevel} 级没有能换{ScripIds.Name(scripItemId)}的收藏品"
                + (scripItemId is ScripIds.OrangeCrafter or ScripIds.OrangeGatherer ? "（橙票需要该职业 100 级）。" : "。"));

        var target = Math.Min(Math.Max(0, targetScrips), ScripIds.Cap);
        var needed = target - currentScrips;
        if (needed <= 0)
            return (null, $"{ScripIds.Name(scripItemId)}已有 {currentScrips}，已达到目标 {target}。");

        var collectability = aimHighestTier && entry.HighCollectability > 0 ? entry.HighCollectability : entry.LowCollectability;
        var perItem = entry.RewardFor(collectability);
        if (perItem <= 0)
            return (null, $"{entry.Name} 没有读到票据奖励。");
        // The appraiser refuses a hand-in that would pass the cap: one more would only be wasted.
        var room = (ScripIds.Cap - currentScrips) / perItem;
        if (room <= 0)
            return (null, $"{ScripIds.Name(scripItemId)}已有 {currentScrips}，再交一个（{perItem}）就超过上限 {ScripIds.Cap}。");
        var quantity = Math.Clamp(Math.Min(room, (needed + perItem - 1) / perItem), 1, Math.Max(1, maxItems));
        var what = entry.IsCrafted ? $"制作 {entry.Name}" : $"采集收藏品（限时点轮流采，优先 {entry.Name}）";
        var summary = $"{JobNames.Name(classJobId)}{what} ×{quantity}（收藏价值 ≥{collectability}，每个 {perItem}），"
            + $"预计 {ScripIds.Name(scripItemId)} {currentScrips} → {Math.Min(ScripIds.Cap, currentScrips + quantity * perItem)}。";
        return (new CollectableRoutePlan(entry, quantity, quantity * perItem, collectability, summary), summary);
    }
}

/// <summary>A collectable and when its node can be gathered (<see cref="WindowEnd"/> null = always up).</summary>
public sealed record CollectableSpot(CollectableEntry Entry, TimeSpan Wait, DateTimeOffset? WindowEnd, bool InCurrentZone = false)
{
    public bool IsTimed => Wait > TimeSpan.Zero || WindowEnd is not null;
}

/// <summary>What to gather next; <see cref="YieldAt"/> ends a fill in time for <see cref="WaitingFor"/>.</summary>
public sealed record CollectableMove(CollectableSpot Spot, DateTimeOffset? YieldAt = null, CollectableSpot? WaitingFor = null);

/// <summary>
/// Which collectable a gatherer goes to next. A timed node gives only a handful of items per
/// window and opens twice a day, so waiting for the next window of one item (what the route did
/// until 2026-11-23) earns a visit per 35 minutes; going round all well-paying timed nodes earns
/// one per window. Pure: the runner asks again after every visit.
/// </summary>
public static class CollectableRotation
{
    /// <summary>Timed nodes paying less than this share of the best one are not worth a teleport.</summary>
    public const double WorthShare = 0.6;

    /// <summary>A gap longer than this is filled with an always-up node; shorter ones are waited out (GP comes back).</summary>
    public static readonly TimeSpan FillGap = TimeSpan.FromMinutes(10);

    /// <summary>The fill ends this long before the window: travel and GP.</summary>
    public static readonly TimeSpan FillMargin = TimeSpan.FromMinutes(3);

    private static readonly TimeSpan MinimumOpen = TimeSpan.FromSeconds(75);
    private static readonly TimeSpan MinimumOpenInZone = TimeSpan.FromSeconds(20);

    public static CollectableMove? Next(IReadOnlyList<CollectableSpot> spots, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(spots);
        var paying = spots.Where(static spot => spot.Entry.HighReward > 0).ToArray();
        if (paying.Length == 0)
            return null;
        var best = paying.Max(static spot => spot.Entry.HighReward);
        var always = paying.Where(static spot => !spot.IsTimed)
            .OrderByDescending(static spot => spot.Entry.HighReward).ThenByDescending(static spot => spot.InCurrentZone)
            .FirstOrDefault();
        var floor = always?.Entry.HighReward ?? 0;
        var timed = paying.Where(spot => spot.IsTimed && spot.Entry.HighReward >= best * WorthShare && spot.Entry.HighReward > floor).ToArray();

        var open = timed.Where(spot => spot.Wait <= TimeSpan.Zero && Reachable(spot, now))
            .OrderByDescending(static spot => spot.Entry.HighReward)
            .ThenByDescending(static spot => spot.InCurrentZone)
            .ThenBy(static spot => spot.WindowEnd)
            .FirstOrDefault();
        if (open is not null)
            return new CollectableMove(open);

        var next = timed.Where(static spot => spot.Wait > TimeSpan.Zero)
            .OrderBy(static spot => spot.Wait).ThenByDescending(static spot => spot.Entry.HighReward).FirstOrDefault();
        if (always is not null && (next is null || next.Wait > FillGap))
            return new CollectableMove(always, next is null ? null : now + next.Wait - FillMargin, next);
        return next is null ? null : new CollectableMove(next);
    }

    private static bool Reachable(CollectableSpot spot, DateTimeOffset now)
        => spot.WindowEnd is not { } end || end - now >= (spot.InCurrentZone ? MinimumOpenInZone : MinimumOpen);
}

/// <summary>CN names of the Disciples of the Hand / Land.</summary>
public static class JobNames
{
    public static string Name(uint classJobId) => classJobId switch
    {
        8 => "刻木匠",
        9 => "锻铁匠",
        10 => "铸甲匠",
        11 => "雕金匠",
        12 => "制革匠",
        13 => "裁衣匠",
        14 => "炼金术士",
        15 => "烹调师",
        16 => "采矿工",
        17 => "园艺工",
        18 => "捕鱼人",
        _ => $"职业{classJobId}",
    };

    public static bool IsCrafter(uint classJobId) => classJobId is >= 8 and <= 15;

    public static bool IsGatherer(uint classJobId) => classJobId is >= 16 and <= 18;

    public const uint Fisher = 18;

    public static readonly uint[] Crafters = [8, 9, 10, 11, 12, 13, 14, 15];
    public static readonly uint[] LandGatherers = [16, 17];
    public static readonly uint[] All = [8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18];
}
