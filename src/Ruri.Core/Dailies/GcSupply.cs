using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Ruri.Core.Dailies;

/// <summary>A grand company's personnel officer (supply / provisioning / expert delivery).</summary>
public sealed record GrandCompanyOffice(
    byte GrandCompany, string Name, uint PersonnelOfficerId, uint QuartermasterId, uint TerritoryId, string Zone, Vector3 Position);

/// <summary>The three tabs of GrandCompanySupplyList (callback 0, tab).</summary>
public enum GcSupplyTab
{
    Supply = 0,
    Provisioning = 1,
    ExpertDelivery = 2,
}

/// <summary>One row of the supply list, read from AgentGrandCompanySupply.ItemArray.</summary>
public sealed record GcSupplyRow(
    int Index,
    uint ItemId,
    string ItemName,
    int Requested,
    int Possessed,
    int Seals,
    int Exp,
    bool Bonus,
    bool TurnInAvailable,
    int ItemLevel = 0,
    int InventoryType = 0,
    int Slot = 0)
{
    /// <summary>The job of a supply / provisioning row (0 on expert delivery rows).</summary>
    public uint JobId { get; init; }

    /// <summary>
    /// Handed in today. The flag read as IsBonusReward turned out to be this one (2026-11-23: it came
    /// on for exactly the missions delivered in the session).
    /// </summary>
    public bool Delivered => Bonus;

    /// <summary>Position in AgentGrandCompanySupply.ItemArray (Index is the row in its own tab).</summary>
    public int ArrayIndex { get; init; } = -1;
}

/// <summary>What one supply / provisioning row needs before it can be handed in.</summary>
public sealed record GcSupplyNeed(GcSupplyRow Row, uint JobId, int Missing, bool PreferHq);

/// <summary>A bag / armoury item offered on the expert delivery tab plus what ruri knows about it.</summary>
public sealed record ExpertCandidate(
    int Index,
    uint ItemId,
    string ItemName,
    int Seals,
    bool Hq,
    int MateriaCount,
    int Rarity,
    bool InGearset,
    bool Equipped);

/// <summary>Expert delivery safety rules. Defaults are the conservative ones.</summary>
public sealed record ExpertDeliveryRules
{
    /// <summary>Hand in HQ gear too (default off: HQ gear is usually kept on purpose).</summary>
    public bool AllowHq { get; init; }

    /// <summary>Hand in gear with melded materia (default off).</summary>
    public bool AllowMateria { get; init; }

    /// <summary>Highest item rarity handed in: 2 = green only (default), 3 = blue too.</summary>
    public int MaxRarity { get; init; } = 2;

    /// <summary>Items never handed in.</summary>
    public IReadOnlyCollection<uint> KeepItems { get; init; } = [];
}

/// <summary>
/// Grand company supply / provisioning (daily, one per crafter / gatherer job) and expert delivery
/// (gear for seals, capped by the rank's seal limit).
/// Office positions and NPC ids from the CN ENpc / Level sheets (appendix D).
/// </summary>
public static class GcSupply
{
    public static readonly IReadOnlyList<GrandCompanyOffice> Offices =
    [
        new(1, "黑涡团", 1002388, 1002387, 128, "利姆萨·罗敏萨上层甲板", new(95.7f, 40.3f, 74.6f)),
        new(2, "双蛇党", 1002394, 1002393, 132, "格里达尼亚新街", new(-69.5f, -0.5f, -10.0f)),
        new(3, "恒辉队", 1002391, 1002390, 130, "乌尔达哈现世回廊", new(-144.4f, 4.1f, -107.2f)),
    ];

    public const int MaxJobLevel = 100;

    /// <summary>Rank 1–11 seal caps (GrandCompanyRank.MaxSeals); used when the sheet cannot be read.</summary>
    public static readonly IReadOnlyList<int> FallbackSealCaps =
        [10000, 15000, 20000, 25000, 30000, 35000, 40000, 45000, 50000, 80000, 90000];

    /// <summary>Expert delivery opens at Second Lieutenant (rank 9, 协牙尉).</summary>
    public const int ExpertDeliveryMinRank = 9;

    public static GrandCompanyOffice? Office(byte grandCompany) => Offices.FirstOrDefault(o => o.GrandCompany == grandCompany);

    public static int SealCap(int rank)
        => rank <= 0 ? 0 : FallbackSealCaps[Math.Min(rank, FallbackSealCaps.Count) - 1];

    /// <summary>
    /// The job a supply / provisioning row belongs to: the list shows one row per job in class
    /// order (supply 刻木匠…烹调师, provisioning 采矿工 园艺工 捕鱼人). 0 when the index is out of range.
    /// </summary>
    public static uint JobForRow(GcSupplyTab tab, int index) => tab switch
    {
        GcSupplyTab.Supply when index is >= 0 and < 8 => (uint)(8 + index),
        GcSupplyTab.Provisioning when index is >= 0 and < 3 => (uint)(16 + index),
        _ => 0,
    };

    /// <summary>
    /// What to obtain for today's supply / provisioning rows: rows still open (turn-in available or
    /// not yet owned), skipping jobs below the requested level is the window's job. Crafted items
    /// prefer HQ (double seals and exp); gathered items have no HQ bonus.
    /// </summary>
    /// <summary>
    /// The row number the window expects: delivered missions leave its list but stay in the agent's
    /// array, so only the open ones before it count (-1 when the row is not open).
    /// </summary>
    public static int WindowRow(IReadOnlyList<GcSupplyRow> tabRows, uint itemId)
    {
        ArgumentNullException.ThrowIfNull(tabRows);
        var position = 0;
        foreach (var row in tabRows)
        {
            if (row.Delivered)
                continue;
            if (row.ItemId == itemId)
                return position;
            position++;
        }

        return -1;
    }

    /// <summary>
    /// The needs whose seals still fit under the cap, most seals first; the others would be made for nothing.
    /// Jobs that still gain experience from the mission are always kept.
    /// </summary>
    public static IReadOnlyList<GcSupplyNeed> FitSeals(IEnumerable<GcSupplyNeed> needs, int seals, int cap, ISet<uint> maxedJobs)
    {
        ArgumentNullException.ThrowIfNull(needs);
        ArgumentNullException.ThrowIfNull(maxedJobs);
        var all = needs.ToList();
        if (cap <= 0)
            return all;
        var room = cap - seals;
        var kept = new HashSet<GcSupplyNeed>();
        foreach (var need in all.OrderBy(n => maxedJobs.Contains(n.JobId)).ThenByDescending(SealsOf))
        {
            if (maxedJobs.Contains(need.JobId) && SealsOf(need) > room)
                continue;
            kept.Add(need);
            room -= SealsOf(need);
        }

        return all.Where(kept.Contains).ToList();
    }

    /// <summary>HQ crafts give double seals.</summary>
    private static int SealsOf(GcSupplyNeed need) => need.Row.Seals * (need.PreferHq ? 2 : 1);

    public static IReadOnlyList<GcSupplyNeed> Needs(GcSupplyTab tab, IEnumerable<GcSupplyRow> rows, ISet<uint> enabledJobs, bool craftHq)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(enabledJobs);
        var list = new List<GcSupplyNeed>();
        foreach (var row in rows)
        {
            if (row.ItemId == 0 || row.Requested <= 0 || row.Delivered)
                continue;
            var job = row.JobId != 0 ? row.JobId : JobForRow(tab, row.Index);
            if (job == 0 || !enabledJobs.Contains(job))
                continue;
            var missing = Math.Max(0, row.Requested - row.Possessed);
            list.Add(new GcSupplyNeed(row, job, missing, tab == GcSupplyTab.Supply && craftHq));
        }

        return list;
    }

    /// <summary>
    /// The expert delivery hand-ins, in order, that keep the seals at or under the cap.
    /// <paramref name="bonusPercent"/> is the active seal bonus (e.g. 15 for a 军票提升 buff).
    /// </summary>
    public static IReadOnlyList<ExpertCandidate> PlanExpert(
        IEnumerable<ExpertCandidate> candidates, int currentSeals, int sealCap, int bonusPercent, ExpertDeliveryRules rules)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(rules);
        var seals = Math.Max(0, currentSeals);
        var picked = new List<ExpertCandidate>();
        foreach (var candidate in candidates.Where(c => SkipReason(c, rules) is null).OrderByDescending(static c => c.Seals).ThenBy(static c => c.Index))
        {
            var gain = SealsWithBonus(candidate.Seals, bonusPercent);
            if (seals + gain > sealCap)
                continue;
            seals += gain;
            picked.Add(candidate);
        }

        return picked;
    }

    /// <summary>Why a candidate is skipped, or null when it may be handed in.</summary>
    public static string? SkipReason(ExpertCandidate candidate, ExpertDeliveryRules rules)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(rules);
        if (candidate.ItemId == 0 || candidate.Seals <= 0)
            return "没有军票";
        if (candidate.Equipped)
            return "正穿着";
        if (candidate.InGearset)
            return "在套装里";
        if (rules.KeepItems.Contains(candidate.ItemId))
            return "在不交列表里";
        if (candidate.Hq && !rules.AllowHq)
            return "HQ";
        if (candidate.MateriaCount > 0 && !rules.AllowMateria)
            return "镶了魔晶石";
        if (candidate.Rarity > rules.MaxRarity)
            return candidate.Rarity >= 4 ? "稀有装备" : "蓝装";
        return null;
    }

    /// <summary>Requested counts at or above this are not daily missions (expert rows hold garbage there).</summary>
    public const int MaxDailyRequested = 1000;

    /// <summary>
    /// Splits AgentGrandCompanySupply.ItemArray into the three tabs. In game (CN, 2026-11-23) the
    /// array holds every tab at once whatever tab is shown: first the daily missions (8 crafter
    /// rows then 3 gatherer rows), then the expert delivery gear, whose NumRequested is garbage.
    /// Daily rows are the leading rows with a sane requested count; their job comes from the
    /// item (recipe / gathering / fish), falling back to the class order. Each row's Index becomes
    /// its row in its own tab (what the window's callback takes).
    /// </summary>
    public static (IReadOnlyList<GcSupplyRow> Supply, IReadOnlyList<GcSupplyRow> Provisioning, IReadOnlyList<GcSupplyRow> Expert) Split(
        IReadOnlyList<GcSupplyRow> all, Func<uint, uint> jobOfItem)
    {
        ArgumentNullException.ThrowIfNull(all);
        ArgumentNullException.ThrowIfNull(jobOfItem);
        var daily = 0;
        while (daily < all.Count && daily < 11 && all[daily].Requested is >= 0 and < MaxDailyRequested)
            daily++;
        var supply = new List<GcSupplyRow>();
        var provisioning = new List<GcSupplyRow>();
        for (var i = 0; i < daily; i++)
        {
            var row = all[i];
            var job = row.ItemId == 0 ? 0 : jobOfItem(row.ItemId);
            if (job is not (>= 8 and <= 18))
                job = i < 8 ? JobForRow(GcSupplyTab.Supply, i) : JobForRow(GcSupplyTab.Provisioning, i - 8);
            var target = job <= 15 ? supply : provisioning;
            target.Add(row with { Index = target.Count, ArrayIndex = i, JobId = job });
        }

        var expert = new List<GcSupplyRow>();
        for (var i = daily; i < all.Count; i++)
        {
            if (all[i].ItemId != 0)
                expert.Add(all[i] with { Index = expert.Count, ArrayIndex = i, JobId = 0 });
        }

        return (supply, provisioning, expert);
    }

    /// <summary>The supply missions reset at 20:00 UTC: the game day a moment belongs to.</summary>
    public static string GameDay(DateTimeOffset utc) => utc.ToUniversalTime().AddHours(-20).ToString("yyyy-MM-dd");

    public static int SealsWithBonus(int seals, int bonusPercent)
        => (int)Math.Floor(seals * (100 + Math.Max(0, bonusPercent)) / 100.0);
}
