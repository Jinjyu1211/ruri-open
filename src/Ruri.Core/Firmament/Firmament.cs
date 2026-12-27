using System;
using System.Collections.Generic;
using System.Linq;

namespace Ruri.Core.Firmament;

/// <summary>Reward of one 天穹街 hand-in tier (HWDCrafterSupplyReward).</summary>
public sealed record FirmamentReward(int Scrips, int Exp, int Points);

/// <summary>
/// One crafter turn-in of the current (4th) phase (HWDCrafterSupply row = job - 7): level range,
/// collectability tiers and rewards, and the recipe that makes it.
/// </summary>
public sealed record FirmamentSupplyEntry(
    uint JobId,
    uint ItemId,
    string Name,
    uint RecipeId,
    int Level,
    int LevelMax,
    bool Special,
    IReadOnlyList<int> Thresholds,
    IReadOnlyList<FirmamentReward> Rewards,
    int Index)
{
    public int TopThreshold => Thresholds.Count == 0 ? 0 : Thresholds.Max();

    public FirmamentReward Top => Rewards.Count == 0 ? new FirmamentReward(0, 0, 0) : Rewards[^1];

    public bool Fits(int level) => level >= Level && level <= LevelMax;
}

/// <summary>A 弗洛帕桑 inspection: raw Diadem item → approved（检） item (HWDGathererInspection).</summary>
public sealed record FirmamentInspection(uint RawItemId, string RawName, uint ApprovedItemId, string ApprovedName, int AmountRequired, int Scrips, int Points);

/// <summary>A Diadem raw material of one gathering job.</summary>
/// <param name="WeatherOnly">Only at the nodes of an umbral weather.</param>
public sealed record DiademMaterial(FirmamentInspection Inspection, int Level, bool WeatherOnly);

/// <summary>The open inspection window (道具检验).</summary>
/// <param name="Tab">Job tab shown.</param>
/// <param name="Selected">Items put into the slots.</param>
/// <param name="CanAutoSelect">自动选择 can be pressed: the tab's job has items to inspect in the bag.</param>
/// <param name="CanStart">开始检验 can be pressed.</param>
public sealed record FirmamentInspectionWindow(int Tab, int Selected, bool CanAutoSelect, bool CanStart);

public enum FirmamentInspectionAction
{
    Start,
    AutoSelect,
    NextTab,
    Done,
}

/// <summary>What to press in the inspection window.</summary>
public static class FirmamentInspectionPlan
{
    public const int Tabs = 3;

    /// <param name="tabsDone">Tabs that have nothing (more) to inspect or cannot be opened.</param>
    public static (FirmamentInspectionAction Action, int Tab) Next(FirmamentInspectionWindow window, IReadOnlySet<int> tabsDone)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(tabsDone);
        if (!tabsDone.Contains(window.Tab))
        {
            if (window.CanStart && window.Selected > 0)
                return (FirmamentInspectionAction.Start, window.Tab);
            if (window.CanAutoSelect)
                return (FirmamentInspectionAction.AutoSelect, window.Tab);
        }

        for (var tab = 0; tab < Tabs; tab++)
        {
            if (tab != window.Tab && !tabsDone.Contains(tab))
                return (FirmamentInspectionAction.NextTab, tab);
        }

        return (FirmamentInspectionAction.Done, window.Tab);
    }
}

/// <summary>What a 天穹街 hand-in run should do for one job.</summary>
public sealed record FirmamentSupplyPlan(FirmamentSupplyEntry Entry, int Quantity, string Reason);

/// <summary>
/// Pure planning for 天穹街 (Ishgard Restoration).
/// Scrips cap at 10000 (the window warns before passing it).
/// </summary>
public static class FirmamentPlanner
{
    public const uint ScripItemId = 28063;
    public const int ScripCap = 10000;
    public const uint FirmamentTerritory = 886;
    public const uint DiademTerritory = 939;
    public const uint PotkinNpc = 1035536;
    public const uint LizbethNpc = 1035535;
    public const uint EnieNpc = 1035537;
    public const uint FlotpassantNpc = 1035538;
    public const uint UnlockQuest = 69208;

    /// <summary>The entry a job of <paramref name="level"/> should make: the highest tier it may hand in (特供 at 80+ when asked).</summary>
    public static FirmamentSupplyEntry? EntryFor(IEnumerable<FirmamentSupplyEntry> entries, uint jobId, int level, bool special)
        => entries.Where(e => e.JobId == jobId && e.Fits(level) && (!e.Special || special))
            .OrderByDescending(static e => e.Level)
            .ThenByDescending(e => e.Special == special)
            .FirstOrDefault();

    /// <summary>Hand-ins (best tier) to gain <paramref name="exp"/> experience; 0 when the entry gives none.</summary>
    public static int SuppliesForExp(FirmamentSupplyEntry entry, long exp)
    {
        var per = entry.Top.Exp;
        return exp <= 0 || per <= 0 ? 0 : (int)((exp + per - 1) / per);
    }

    /// <summary>Hand-ins that still fit under the scrip cap.</summary>
    public static int ScripRoom(int scrips, FirmamentSupplyEntry entry)
    {
        var per = Math.Max(1, entry.Top.Scrips);
        return Math.Max(0, (ScripCap - scrips) / per);
    }

    /// <summary>
    /// How many to make: the requested count (or enough to reach the target level), capped by the
    /// scrip room and free bag slots (collectables do not stack; three slots stay free, more when the
    /// materials still to be bought need them: they hold their slots until the last copy is made).
    /// </summary>
    /// <param name="newMaterials">Material stacks the bag does not have yet.</param>
    /// <param name="held">Copies already in the bag that this run may hand in: they need no new slot.</param>
    public static FirmamentSupplyPlan? Plan(FirmamentSupplyEntry? entry, int requested, long expToTarget, int scrips, int freeSlots,
        int newMaterials = 0, int held = 0)
    {
        if (entry is null)
            return null;
        var want = requested > 0 ? requested : SuppliesForExp(entry, expToTarget);
        if (want <= 0)
            return new FirmamentSupplyPlan(entry, 0, "已达到目标");
        var room = ScripRoom(scrips, entry);
        var bag = Math.Max(0, freeSlots - Math.Max(3, newMaterials + 1)) + Math.Max(0, held);
        var quantity = Math.Min(want, Math.Min(room, bag));
        var reason = quantity == want ? $"做 {quantity} 个"
            : quantity == room ? $"振兴票快满了（{scrips}/{ScripCap}），这轮只做 {quantity} 个"
            : $"背包只剩 {freeSlots} 格，这轮做 {quantity} 个";
        return new FirmamentSupplyPlan(entry, quantity, reason);
    }

    /// <summary>Inspections the bag allows for each raw item (one inspection uses AmountRequired).</summary>
    public static IReadOnlyList<(FirmamentInspection Inspection, int Times)> Inspections(IEnumerable<FirmamentInspection> table, Func<uint, int> bagCount)
        => table.Select(i => (i, bagCount(i.RawItemId) / Math.Max(1, i.AmountRequired)))
            .Where(static p => p.Item2 > 0)
            .ToList();

    /// <summary>
    /// What to gather in the Diadem when any material will do: every material of the highest level the
    /// job can gather, without the ones that only grow under an umbral weather.
    /// </summary>
    public static IReadOnlyList<FirmamentInspection> TopTier(IEnumerable<DiademMaterial> materials, int level)
    {
        var usable = materials.Where(m => m.Level <= level && !m.WeatherOnly).ToList();
        if (usable.Count == 0)
            return [];
        var top = usable.Max(static m => m.Level);
        return usable.Where(m => m.Level == top).Select(static m => m.Inspection).ToList();
    }

    /// <summary>Raw Diadem items to gather for <paramref name="approvedNeeded"/> approved items.</summary>
    public static int RawNeeded(FirmamentInspection inspection, int approvedNeeded)
        => Math.Max(0, approvedNeeded) * Math.Max(1, inspection.AmountRequired);
}
