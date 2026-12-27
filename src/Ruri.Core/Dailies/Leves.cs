using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Ruri.Core.Dailies;

/// <summary>How a leve is completed.</summary>
public enum LeveKind
{
    /// <summary>Crafting leve: hand the crafted item to the client NPC.</summary>
    Craft,

    /// <summary>Fishing leve: hand the fish to the client NPC (same CraftLeve sheet).</summary>
    Fish,

    /// <summary>Mining / botany leve: done in the field on leve-only nodes.</summary>
    FieldGather,
}

/// <summary>An NPC with a position (leve issuer or client).</summary>
public sealed record LeveNpc(uint NpcId, string Name, uint TerritoryId, Vector3 Position);

/// <summary>One leve, built from the client's Leve / CraftLeve / Level sheets.</summary>
public sealed record LeveInfo
{
    public required uint LeveId { get; init; }
    public required string Name { get; init; }
    public required uint JobId { get; init; }
    public required int Level { get; init; }
    public required LeveKind Kind { get; init; }
    public int AllowanceCost { get; init; } = 1;
    public uint ExpReward { get; init; }
    public uint GilReward { get; init; }

    /// <summary>Hand-in item (craft / fish leves; 0 for field leves).</summary>
    public uint ItemId { get; init; }

    public int ItemCount { get; init; }

    /// <summary>Extra hand-ins after the first (批发委托 = 2, i.e. three in total).</summary>
    public int Repeats { get; init; }

    /// <summary>Where the leve is accepted.</summary>
    public LeveNpc? Issuer { get; init; }

    /// <summary>Who takes the hand-in (Leve.Level{Levemete}); the issuer for field leves.</summary>
    public LeveNpc? Client { get; init; }

    /// <summary>Field leves: where the leve is started (Leve.Level{Start}).</summary>
    public LeveNpc? Start { get; init; }

    /// <summary>Field leves: GatheringLeveRule (search = visit every node, procurance = gather the event item).</summary>
    public FieldLeveRule Rule { get; init; }

    /// <summary>Field leves: every leve node of every route (GatheringPoint ids = object BaseIds).</summary>
    public IReadOnlyList<uint> NodeIds { get; init; } = [];

    /// <summary>Field leves: the event item to gather (procurance) and how many.</summary>
    public uint EventItemId { get; init; }

    public int EventItemCount { get; init; }

    /// <summary>Field leves: nodes to visit on a search leve (GatheringLeve.ItemNumber).</summary>
    public int NodesToVisit { get; init; }

    /// <summary>Minutes allowed once started (Leve.TimeLimit).</summary>
    public int TimeLimitMinutes { get; init; }

    public int HandIns => Repeats + 1;

    /// <summary>Items for every hand-in.</summary>
    public int TotalItems => Math.Max(1, ItemCount) * HandIns;
}

/// <summary>GatheringLeveRule of a mining / botany leve.</summary>
public enum FieldLeveRule
{
    None,
    Search,
    Procurance,
    SearchProcurance,
    Execution,
}

public enum LeveGoal
{
    /// <summary>Most experience per allowance (jobs below the cap).</summary>
    Experience,

    /// <summary>Most gil per allowance after the item cost.</summary>
    Gil,
}

/// <summary>Leve run settings (page / command).</summary>
public sealed record LevePlanRequest
{
    public LeveGoal Goal { get; init; } = LeveGoal.Experience;
    public IReadOnlyCollection<uint> Jobs { get; init; } = [];

    /// <summary>Allowances left unused.</summary>
    public int ReserveAllowances { get; init; }

    /// <summary>Leves accepted per round (the journal holds 16).</summary>
    public int MaxAccepted { get; init; } = LevePlanner.JournalSize;

    /// <summary>Hand in HQ items (double exp and gil on crafting leves).</summary>
    public bool Hq { get; init; } = true;

    /// <summary>Also take the 10-allowance 大规模 leves.</summary>
    public bool AllowLarge { get; init; }

    /// <summary>
    /// Most gil a leve's missing materials may cost (0 = only leves that cost nothing: fishing, field
    /// leves, crafts from what the bag holds). Null = no limit.
    /// </summary>
    public int? MaxSpend { get; init; }

    /// <summary>When the run is stopped, give up what it accepted and did not finish.</summary>
    public bool AbandonOnStop { get; init; }

    /// <summary>Also plan mining / botany field leves (experimental, default off).</summary>
    public bool IncludeField { get; init; }

    /// <summary>Job caps: a job at the cap earns no exp, so the exp goal leaves it out.</summary>
    public int MaxLevel { get; init; } = 100;

    /// <summary>
    /// With the exp goal, jobs already at <see cref="MaxLevel"/> still do leves for gil (after the
    /// leveling ones). On by default: a character with every DoH/DoL at the cap would otherwise
    /// get nothing.
    /// </summary>
    public bool GilWhenMaxed { get; init; } = true;
}

/// <summary>A leve picked by the planner, with its score.</summary>
/// <param name="ForGil">Picked for gil (gil goal, or a job at the cap under the exp goal).</param>
/// <param name="Spend">Expected gil for its materials, when it was looked at.</param>
public sealed record LevePick(LeveInfo Leve, double ScorePerAllowance, double Exp, double Gil, bool ForGil = false, LeveSpend? Spend = null)
{
    /// <summary>Gil the leve pays (before costs).</summary>
    public double Pay { get; init; }
}

/// <summary>
/// Picks levequests for a run. Pure logic; the
/// leve list is built from the client sheets at runtime.
/// </summary>
public static class LevePlanner
{
    public const int JournalSize = 16;
    public const int AllowanceCap = 100;

    /// <summary>
    /// Leve issuers (ENpc with a GuildleveAssignment event, CN sheets): city and camp
    /// 行会理符发行处 plus the 50–90 hubs. Grand company (battle) issuers are left out.
    /// </summary>
    public static readonly IReadOnlyList<LeveNpc> Issuers =
    [
        new(1000101, "贡特朗", 132, new(25.0f, -8.0f, 108.1f)),
        new(1000105, "蒂尔尼", 148, new(55.0f, -6.0f, 40.8f)),
        new(1000821, "奇娜·莉艾佳", 152, new(-212.7f, 1.0f, 285.6f)),
        new(1000823, "尼埃尔", 153, new(201.5f, 9.7f, -61.4f)),
        new(1000970, "茶·莫克莉", 128, new(-12.3f, 40.0f, -12.1f)),
        new(1001788, "斯威古斯奇夫", 138, new(669.2f, 9.2f, 513.0f)),
        new(1001791, "奥尔温", 138, new(312.6f, -31.9f, 284.0f)),
        new(1001794, "尤斯塔斯", 130, new(42.0f, 8.0f, -107.6f)),
        new(1001796, "托托诺瓦", 140, new(85.2f, 46.0f, -245.8f)),
        new(1001799, "珀珀纳古", 145, new(-378.2f, -57.3f, 129.3f)),
        new(1001866, "米丽奥勒", 148, new(120.2f, -6.8f, -97.2f)),
        new(1002365, "艾斯蒙德", 146, new(-167.3f, 27.4f, -395.4f)),
        new(1002367, "艾琳", 137, new(5.8f, 71.2f, 0.7f)),
        new(1002384, "西莫朗", 155, new(227.6f, 222.0f, 341.7f)),
        new(1002397, "梅尔特兰", 153, new(-238.9f, 22.0f, 344.4f)),
        new(1002398, "鲁鲁巴纳", 147, new(34.9f, 4.9f, 396.7f)),
        new(1002401, "瓦力诺", 155, new(-441.1f, 211.0f, -235.5f)),
        new(1003888, "格瑞斯芙·尚", 140, new(229.9f, 52.0f, 154.0f)),
        new(1004342, "维尔克荷尔斯克", 135, new(499.6f, 79.6f, -74.6f)),
        new(1004344, "纳克特阿厄", 137, new(450.2f, 17.7f, 470.3f)),
        new(1004347, "奥拉凡", 135, new(122.3f, 23.0f, 578.3f)),
        new(1004348, "克·蕾塔伊", 156, new(416.0f, -6.0f, -444.4f)),
        new(1011208, "艾洛因", 418, new(-53.5f, 15.2f, -42.7f)),
        new(1018997, "柯尔特雷恩", 628, new(20.5f, 0f, -80.9f)),
        new(1027847, "埃利库鲁", 819, new(-76.3f, 20.0f, -111.0f)),
        new(1037263, "格里格", 962, new(46.9f, -15.6f, 107.9f)),
        new(1048390, "玛利哈利", 1185, new(15.3f, -14.0f, 85.8f)),
    ];

    /// <summary>
    /// Territories whose clients take leves issued in another territory of the same city
    /// (利姆萨下层甲板 129 → 上层甲板 128).
    /// </summary>
    private static readonly IReadOnlyDictionary<uint, uint> IssuerTerritory = new Dictionary<uint, uint> { [129] = 128 };

    /// <summary>Districts of one city count as one place (the issuing district).</summary>
    public static uint CityOf(uint territoryId) => IssuerTerritory.TryGetValue(territoryId, out var mapped) ? mapped : territoryId;

    /// <summary>
    /// The issuer for a leve whose client stands at <paramref name="client"/>: the client itself
    /// when it issues leves (field leves, the camp issuers), otherwise the nearest issuer in the
    /// client's territory (or its city's issuing territory). Null when none is known.
    /// </summary>
    public static LeveNpc? IssuerFor(LeveNpc client)
    {
        ArgumentNullException.ThrowIfNull(client);
        var self = Issuers.FirstOrDefault(i => i.NpcId == client.NpcId);
        if (self is not null)
            return self;
        var territory = CityOf(client.TerritoryId);
        return Issuers.Where(i => i.TerritoryId == territory)
            .OrderBy(i => territory == client.TerritoryId ? Vector3.Distance(i.Position, client.Position) : 0f)
            .FirstOrDefault();
    }

    /// <summary>Exp the leve pays in total (HQ doubles it on crafting leves).</summary>
    public static double Exp(LeveInfo leve, bool hq)
        => leve.ExpReward * (hq && leve.Kind == LeveKind.Craft ? 2.0 : 1.0) * (leve.Kind == LeveKind.FieldGather ? 1 : leve.HandIns);

    /// <summary>Gil the leve pays in total (HQ doubles it on crafting leves).</summary>
    public static double Gil(LeveInfo leve, bool hq)
        => leve.GilReward * (hq && leve.Kind == LeveKind.Craft ? 2.0 : 1.0) * (leve.Kind == LeveKind.FieldGather ? 1 : leve.HandIns);

    /// <summary>Issuers visited per round to read what they offer (each costs a trip).</summary>
    public const int MaxIssuersPerRound = 4;

    /// <summary>Allowances a round may spend.</summary>
    public static int Budget(int allowances, LevePlanRequest request) => Math.Max(0, allowances - Math.Max(0, request.ReserveAllowances));

    /// <summary>Leves a round may still take into the journal.</summary>
    public static int Slots(int alreadyAccepted, LevePlanRequest request)
        => Math.Max(0, Math.Min(request.MaxAccepted, JournalSize) - Math.Max(0, alreadyAccepted));

    /// <summary>True when the plan uses up the allowances or the journal.</summary>
    public static bool IsFull(IReadOnlyCollection<LevePick> picks, int allowances, int alreadyAccepted, LevePlanRequest request)
        => picks.Count >= Slots(alreadyAccepted, request) || picks.Sum(static p => p.Leve.AllowanceCost) >= Budget(allowances, request);

    /// <summary>
    /// The player could do the leve at all: job enabled and its level reached, not in the journal
    /// yet, the kind supported, and worth something for the goal. Costs are not looked at.
    /// </summary>
    public static bool IsPlayable(LeveInfo leve, IReadOnlyDictionary<uint, int> jobLevels, IReadOnlySet<uint> acceptedLeveIds, LevePlanRequest request)
    {
        ArgumentNullException.ThrowIfNull(leve);
        ArgumentNullException.ThrowIfNull(jobLevels);
        ArgumentNullException.ThrowIfNull(acceptedLeveIds);
        ArgumentNullException.ThrowIfNull(request);
        if (leve.Issuer is null || leve.Client is null)
            return false;
        if (leve.Kind == LeveKind.FieldGather ? !request.IncludeField || !IsPlayableField(leve) : leve.ItemId == 0)
            return false;
        if (acceptedLeveIds.Contains(leve.LeveId) || !request.Jobs.Contains(leve.JobId))
            return false;
        if (!jobLevels.TryGetValue(leve.JobId, out var level) || level < leve.Level)
            return false;
        if (!request.AllowLarge && leve.AllowanceCost > 1)
            return false;
        return request.Goal != LeveGoal.Experience || level < request.MaxLevel || request.GilWhenMaxed;
    }

    /// <summary>
    /// The leves to accept this round: playable (job enabled, level reached, not a field leve,
    /// supported issuer known), best score per allowance first, within the allowances left and
    /// the journal size. <paramref name="itemCost"/> prices one hand-in item (gil goal);
    /// return null for "cannot be obtained" to skip the leve. With <paramref name="spending"/> and a
    /// limit in the request, leves whose missing materials cost more are left out; when a price is not
    /// known, so are the ones done for gil.
    /// </summary>
    public static IReadOnlyList<LevePick> Plan(
        IEnumerable<LeveInfo> leves,
        IReadOnlyDictionary<uint, int> jobLevels,
        int allowances,
        int alreadyAccepted,
        IReadOnlySet<uint> acceptedLeveIds,
        LevePlanRequest request,
        Func<LeveInfo, double?>? itemCost = null,
        LeveSpending? spending = null)
    {
        ArgumentNullException.ThrowIfNull(leves);
        ArgumentNullException.ThrowIfNull(jobLevels);
        ArgumentNullException.ThrowIfNull(acceptedLeveIds);
        ArgumentNullException.ThrowIfNull(request);
        var budget = Budget(allowances, request);
        var slots = Slots(alreadyAccepted, request);
        var scored = new List<LevePick>();
        foreach (var leve in leves)
        {
            if (!IsPlayable(leve, jobLevels, acceptedLeveIds, request))
                continue;
            var maxed = jobLevels[leve.JobId] >= request.MaxLevel;
            var forGil = request.Goal == LeveGoal.Gil || maxed;
            var cost = itemCost?.Invoke(leve);
            if (itemCost is not null && cost is null)
                continue;
            // Field leves carry no exp in the sheet (it scales with the level): rank them by level.
            var exp = leve.Kind == LeveKind.FieldGather && leve.ExpReward == 0 ? leve.Level * 1000.0 : Exp(leve, request.Hq);
            var gil = Gil(leve, request.Hq) - (cost ?? 0) * leve.TotalItems;
            var perAllowance = (forGil ? gil : exp) / Math.Max(1, leve.AllowanceCost);
            if (forGil && perAllowance <= 0)
                continue;
            scored.Add(new LevePick(leve, perAllowance, exp, gil, forGil) { Pay = Gil(leve, request.Hq) });
        }

        // Highest level leves of a job pay best; per job keep the best few, then fill by score.
        var picks = new List<LevePick>();
        // Leveling picks first (exp goal), then gil picks; best per allowance within each.
        foreach (var pick in scored.OrderBy(static p => p.ForGil).ThenByDescending(static p => p.ScorePerAllowance)
                     .ThenByDescending(static p => p.Leve.Level).ThenBy(static p => p.Leve.TotalItems).ThenBy(static p => p.Leve.LeveId))
        {
            if (picks.Count >= slots)
                break;
            if (pick.Leve.AllowanceCost > budget)
                continue;
            var spend = spending?.Estimate(pick.Leve);
            // Bait keeps to a limit of its own (LeveBait).
            if (request.MaxSpend is { } limit && pick.Leve.Kind == LeveKind.Craft && (spend is null || !Affordable(spend, limit, pick.ForGil)))
                continue;
            spending?.Take(pick.Leve);
            budget -= pick.Leve.AllowanceCost;
            picks.Add(pick with { Spend = spend });
        }

        return picks;
    }

    /// <summary>Within the limit; unknown costs are only accepted for leveling (they may be anything).</summary>
    public static bool Affordable(LeveSpend spend, int limit, bool forGil)
        => spend.Gil <= Math.Max(0, limit) && (spend.Known || (!forGil && limit > 0));

    /// <summary>
    /// What making one hand-in item costs at market prices; the price of the item itself when a
    /// material has none. Null when neither is known.
    /// </summary>
    /// <param name="materials">Unit price (null = unknown) and quantity of each material of one craft.</param>
    public static double? ItemCost(double? productPrice, IReadOnlyCollection<(double? Price, int Quantity)> materials, int yield)
    {
        ArgumentNullException.ThrowIfNull(materials);
        double? crafted = materials.Count > 0 && materials.All(static m => m.Price is not null)
            ? materials.Sum(static m => m.Price!.Value * m.Quantity) / Math.Max(1, yield)
            : null;
        return crafted ?? productPrice;
    }

    /// <summary>Leves done for gil whose item has to be priced: the best-paying ones (prices come from the web, so only those).</summary>
    public static IReadOnlyList<LeveInfo> WorthPricing(
        IEnumerable<LeveInfo> leves, IReadOnlyDictionary<uint, int> jobLevels, LevePlanRequest request, int maximum)
        => leves.Where(l => l.ItemId != 0 && l.Issuer is not null && l.Client is not null && request.Jobs.Contains(l.JobId)
                            && (request.AllowLarge || l.AllowanceCost <= 1)
                            && jobLevels.TryGetValue(l.JobId, out var level) && level >= l.Level
                            && (request.Goal == LeveGoal.Gil || (level >= request.MaxLevel && request.GilWhenMaxed)))
            .OrderByDescending(l => Gil(l, request.Hq) / Math.Max(1, l.AllowanceCost))
            .Take(Math.Max(0, maximum))
            .ToList();

    /// <summary>
    /// A field leve ruri can run: search or procurance, with a start point and leve nodes
    /// (execution leves spawn monsters and are left out).
    /// </summary>
    public static bool IsPlayableField(LeveInfo leve)
        => leve.Kind == LeveKind.FieldGather && leve.Start is not null && leve.NodeIds.Count > 0
           && leve.Rule is FieldLeveRule.Search or FieldLeveRule.Procurance or FieldLeveRule.SearchProcurance
           && (leve.Rule == FieldLeveRule.Search || leve.EventItemId != 0);

    /// <summary>
    /// Points around the leve start to look for nodes when none is in sight: two rings
    /// (80 y and 160 y), six points each, nearest ring first.
    /// </summary>
    public static IReadOnlyList<Vector3> ExplorePoints(Vector3 start)
    {
        var points = new List<Vector3>();
        foreach (var radius in new[] { 80f, 160f })
        {
            for (var i = 0; i < 6; i++)
            {
                var angle = i * MathF.PI / 3f;
                points.Add(new Vector3(start.X + radius * MathF.Cos(angle), start.Y, start.Z + radius * MathF.Sin(angle)));
            }
        }

        return points;
    }

    /// <summary>
    /// Visit order: picks grouped by issuer (one talk accepts all of an issuer's leves), the
    /// issuer with the most picks first.
    /// </summary>
    public static IReadOnlyList<IGrouping<uint, LevePick>> ByIssuer(IEnumerable<LevePick> picks)
        => picks.GroupBy(static p => p.Leve.Issuer!.NpcId).OrderByDescending(static g => g.Count()).ThenBy(static g => g.Key).ToList();
}

/// <summary>Sheet value mappings for leves (kept here so they are testable without the client).</summary>
public static class LeveSheets
{
    /// <summary>LeveAssignmentType → class job: 2 采矿工, 3 园艺工, 4 捕鱼人, 5–12 the eight crafters in class order.</summary>
    public static uint JobForAssignment(uint assignmentType) => assignmentType switch
    {
        2 => 16,
        3 => 17,
        4 => 18,
        >= 5 and <= 12 => assignmentType + 3,
        _ => 0,
    };

    /// <summary>GatheringLeveRule text → rule (sheet values: GatheringLeveSearch, GatheringLeveProcurance, …).</summary>
    public static FieldLeveRule ParseRule(string rule)
        => rule.Contains("SearchProcurance", StringComparison.Ordinal) ? FieldLeveRule.SearchProcurance
            : rule.Contains("Procurance", StringComparison.Ordinal) ? FieldLeveRule.Procurance
            : rule.Contains("Search", StringComparison.Ordinal) ? FieldLeveRule.Search
            : rule.Contains("Execution", StringComparison.Ordinal) ? FieldLeveRule.Execution
            : FieldLeveRule.None;
}
