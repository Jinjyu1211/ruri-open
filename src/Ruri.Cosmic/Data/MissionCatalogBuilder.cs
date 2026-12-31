namespace Ruri.Cosmic.Data;

/// <summary>Plain sheet row data the builder needs (filled from Lumina by the game layer).</summary>
public sealed record RawRecipe(
    uint RecipeId,
    uint ResultItemId,
    IReadOnlyList<ItemAmount> Ingredients,
    bool IsExpert,
    byte CollectableMetadataKey,
    int Difficulty,
    int Durability,
    int Quality,
    int Level)
{
    /// <summary>Low/mid/high collectable tiers (percent of the maximum quality) of a cosmic collectable.</summary>
    public IReadOnlyList<int> QualityTierPercents { get; init; } = [];
}

public sealed record RawMarker(uint RowId, uint Icon, int X, int Y, int Radius)
{
    public float WorldX => X - 1024f;
    public float WorldZ => Y - 1024f;
}

public sealed record RawToDo(
    uint RowId,
    uint BronzeScore,
    RawMarker? Marker,
    uint TextId,
    uint TemporaryActionId,
    int TemporaryActionCharges,
    IReadOnlyList<ItemAmount> RequiredItems,
    int FishVariety,
    int FishQuantity);

public sealed record RawMission
{
    public required uint RowId { get; init; }
    public required string Name { get; init; }
    public uint ClassJobCategory0 { get; init; }
    public uint ClassJobCategory1 { get; init; }
    public byte LevelGroup { get; init; }
    public bool IsSpecialQuest { get; init; }
    public int MissionTime { get; init; }
    public uint SilverStarRequirement { get; init; }
    public uint GoldStarRequirement { get; init; }
    public uint LockedBehind { get; init; }
    public uint SpecialConditionRow { get; init; }
    public uint WeatherId { get; init; }
    public uint WeatherIconId { get; init; }
    public byte StartHour { get; init; }
    public byte EndHour { get; init; }
    public uint PlaceNameId { get; init; }
    public RawToDo? ToDo { get; init; }
    public RawMarker? CriticalMarker { get; init; }
    public uint CriticalToDoRow { get; init; }
    public IReadOnlyList<RawRecipe> Recipes { get; init; } = [];
    public IReadOnlyList<ItemAmount> Supplies { get; init; } = [];
    public int CosmoCredits { get; init; }
    public int PlanetCredits { get; init; }
    public int Dronebits { get; init; }
    public IReadOnlyList<int> ExpModifiers { get; init; } = [];
    public IReadOnlyList<ResearchReward> Research { get; init; } = [];
    public uint RewardItemId { get; init; }
    public int RewardItemCount { get; init; }
    public ushort SortKey { get; init; }
}

/// <summary>Frozen mission dictionary with O(1) lookup by mission id.</summary>
public sealed class MissionCatalog
{
    private readonly MissionInfo?[] _byId;

    public MissionCatalog(IEnumerable<MissionInfo> missions, IReadOnlyList<string>? warnings = null)
    {
        All = missions.OrderBy(m => m.Id).ToArray();
        var max = All.Count == 0 ? 0 : All[^1].Id;
        _byId = new MissionInfo?[max + 1];
        foreach (var m in All)
            _byId[m.Id] = m;
        ByTerritory = All.GroupBy(m => m.TerritoryId).ToDictionary(g => g.Key, g => (IReadOnlyList<MissionInfo>)g.ToArray());
        Warnings = warnings ?? [];
    }

    public static MissionCatalog Empty { get; } = new([]);

    public IReadOnlyList<MissionInfo> All { get; }
    public IReadOnlyDictionary<ushort, IReadOnlyList<MissionInfo>> ByTerritory { get; }
    public IReadOnlyList<string> Warnings { get; }

    /// <summary>Moon bait items (WKSItemInfo sub-category 5), in sheet order.</summary>
    public IReadOnlyList<uint> BaitItemIds { get; init; } = [];

    /// <summary>Moon fish items (WKSItemInfo sub-category 2).</summary>
    public IReadOnlyList<uint> FishItemIds { get; init; } = [];

    public int Count => All.Count;

    public MissionInfo? Get(uint id) => id < (uint)_byId.Length ? _byId[id] : null;

    public bool TryGet(uint id, out MissionInfo mission)
    {
        mission = Get(id)!;
        return mission != null;
    }

    public IReadOnlyList<MissionInfo> OnTerritory(uint territoryId)
        => ByTerritory.TryGetValue((ushort)territoryId, out var list) ? list : [];
}

/// <summary>
/// Builds <see cref="MissionCatalog"/> from raw sheet rows: cleans names, maps job categories,
/// derives the trait flags, splits recipes into products and pre-crafts, resolves the planet and
/// expands sequential chains.
/// </summary>
public static class MissionCatalogBuilder
{
    /// <summary>Greater Reach temporary action id (CN Action row "扩展研究").</summary>
    public const uint GreaterReachActionId = 42060;

    /// <summary>Material Miracle temporary crafting action (CN Action row "奇迹之材").</summary>
    public const uint MaterialMiracleActionId = 41269;

    /// <summary>
    /// Build the catalog. <paramref name="placeNameToTerritory"/> maps an unambiguous PlaceName row
    /// to its planet territory (ambiguous names must already be removed by the caller).
    /// </summary>
    public static MissionCatalog Build(IEnumerable<RawMission> rows, IReadOnlyDictionary<uint, ushort>? placeNameToTerritory = null)
    {
        var warnings = new List<string>();
        var missions = new List<MissionInfo>();
        foreach (var row in rows)
        {
            if (row.RowId == 0 || row.RowId > ushort.MaxValue || row.ClassJobCategory0 == 0)
                continue;

            var territory = ResolveTerritory(row, placeNameToTerritory, warnings);
            if (territory == 0)
            {
                warnings.Add($"任务 {row.RowId} 无法判定所属星球，已跳过。");
                continue;
            }

            missions.Add(BuildOne(row, territory));
        }

        ExpandChains(missions);
        return new MissionCatalog(missions, warnings);
    }

    public static string CleanName(string raw)
    {
        if (string.IsNullOrEmpty(raw))
            return string.Empty;
        var s = raw.Replace(' ', ' ').Replace("<->", string.Empty).Replace("", string.Empty);
        return s.Trim();
    }

    public static byte JobFromCategory(uint classJobCategoryRow) => classJobCategoryRow == 0 ? (byte)0 : (byte)(classJobCategoryRow - 1);

    public static ushort ResolveTerritory(RawMission row, IReadOnlyDictionary<uint, ushort>? placeNames, List<string>? warnings)
    {
        var byRange = MoonRegistry.ByMissionRow(row.RowId)?.TerritoryId ?? 0;
        if (row.PlaceNameId != 0 && placeNames != null && placeNames.TryGetValue(row.PlaceNameId, out var byPlace) && byPlace != 0)
        {
            if (byRange != 0 && byRange != byPlace)
                warnings?.Add($"任务 {row.RowId} 地名指向 {byPlace}，行号区段指向 {byRange}，按地名处理。");
            return byPlace;
        }

        return byRange;
    }

    private static MissionInfo BuildOne(RawMission row, ushort territory)
    {
        var job0 = JobFromCategory(row.ClassJobCategory0);
        var job1 = JobFromCategory(row.ClassJobCategory1);
        byte[] jobs = job1 != 0 ? [job0, job1] : [job0];
        // Dual-class: the gathering/fishing job is switched to first.
        if (jobs.Length == 2 && CosmicJobs.IsCrafter(jobs[0]) && !CosmicJobs.IsCrafter(jobs[1]))
            jobs = [jobs[1], jobs[0]];

        var todo = row.ToDo;
        var (products, preCrafts) = SplitRecipes(row, territory);
        var traits = DeriveTraits(row, jobs, products.Concat(preCrafts).ToArray());

        var marker = todo?.Marker;
        return new MissionInfo
        {
            Id = (ushort)row.RowId,
            Name = CleanName(row.Name),
            TerritoryId = territory,
            Jobs = jobs,
            Rank = row.LevelGroup,
            Traits = traits,
            ToDoId = todo?.RowId ?? 0,
            GatherMarkerId = marker?.RowId ?? 0,
            CriticalMarkerId = row.CriticalMarker?.RowId ?? 0,
            MarkerX = marker?.WorldX ?? row.CriticalMarker?.WorldX ?? 0,
            MarkerZ = marker?.WorldZ ?? row.CriticalMarker?.WorldZ ?? 0,
            MarkerRadius = marker?.Radius ?? row.CriticalMarker?.Radius ?? 0,
            TextId = todo?.TextId ?? 0,
            WeatherId = row.WeatherId,
            WeatherIconId = row.WeatherIconId,
            StartHour = row.WeatherId != 0 ? (byte)0 : row.StartHour,
            EndHour = row.WeatherId != 0 ? (byte)0 : row.EndHour,
            PreviousMissionId = row.LockedBehind <= ushort.MaxValue ? (ushort)row.LockedBehind : (ushort)0,
            BronzeScore = todo?.BronzeScore ?? 0,
            SilverScore = row.SilverStarRequirement,
            GoldScore = row.GoldStarRequirement,
            TimeLimitSeconds = row.MissionTime,
            CosmoCredits = row.CosmoCredits,
            PlanetCredits = row.PlanetCredits,
            Dronebits = row.Dronebits,
            ExpModifiers = row.ExpModifiers,
            Research = row.Research.Where(r => r.Type is >= 1 and <= MoonRegistry.MaxResearchTypes && r.Amount > 0).ToArray(),
            // The token reward's item is the reward row's Item column; ItemCount is only the amount.
            TokenItemId = row.RewardItemCount > 0 ? row.RewardItemId : 0,
            TokenCount = row.RewardItemId != 0 ? row.RewardItemCount : 0,
            GatherMinimums = (todo?.RequiredItems ?? []).Where(i => i.ItemId != 0).Select(i => i with { Amount = Math.Max(1, i.Amount) }).ToArray(),
            FishVariety = todo?.FishVariety ?? 0,
            FishQuantity = todo?.FishVariety > 0 ? 0 : todo?.FishQuantity ?? 0,
            Products = products,
            PreCrafts = preCrafts,
            TemporaryActionId = todo?.TemporaryActionId ?? 0,
            TemporaryActionCharges = todo?.TemporaryActionCharges ?? 0,
            Supplies = row.Supplies.Where(s => s.ItemId != 0).ToArray(),
            SortKey = row.SortKey,
        };
    }

    /// <summary>Trait derivation from jobs, the to-do text type, recipes and special conditions.</summary>
    public static MissionTraits DeriveTraits(RawMission row, IReadOnlyList<byte> jobs, IReadOnlyList<CraftRecipeInfo> recipes)
    {
        var t = MissionTraits.None;
        var textId = row.ToDo?.TextId ?? 0;
        var hasFisher = jobs.Any(CosmicJobs.IsFisher);
        var hasCrafter = jobs.Any(CosmicJobs.IsCrafter);

        if (jobs.Count > 1)
        {
            t |= MissionTraits.DualClass | MissionTraits.Craft | (hasFisher ? MissionTraits.Fish : MissionTraits.Gather);
        }
        else if (hasCrafter)
        {
            t |= MissionTraits.Craft;
            if (textId is 100 or 147)
                t |= MissionTraits.Collectable;
            if (recipes.Any(r => r.IsExpert))
                t |= MissionTraits.ExpertRecipe;
            if (recipes.Any(r => r.IsCollectable))
                t |= MissionTraits.Collectable;
        }
        else
        {
            t |= hasFisher ? MissionTraits.Fish : MissionTraits.Gather;
            t |= TextTraits(textId, hasFisher);
        }

        if (row.IsSpecialQuest)
            t |= MissionTraits.Critical;
        if (row.WeatherId != 0)
            t |= MissionTraits.WeatherBound;
        else if (row.StartHour != 0 || row.EndHour != 0)
            t |= MissionTraits.TimeBound;
        if (row.LockedBehind != 0)
            t |= MissionTraits.Sequential;

        if (row.LevelGroup == 6 && (t & (MissionTraits.Critical | MissionTraits.Provisional)) == 0)
            t |= MissionTraits.Master;

        if ((row.ToDo?.TemporaryActionId ?? 0) == GreaterReachActionId)
            t = ApplyGreaterReach(t);

        return t;
    }

    public static MissionTraits TextTraits(uint textId, bool fisher) => textId switch
    {
        103 => MissionTraits.LimitedNodes,
        104 => MissionTraits.TimeScored,
        105 => MissionTraits.QuantityScored,
        106 => MissionTraits.ChainScored,
        107 => MissionTraits.BoonScored,
        108 or 312 or 313 => MissionTraits.ChainScored | MissionTraits.BoonScored,
        109 or 111 or 372 or 314 => MissionTraits.Collectable,
        110 => MissionTraits.Reduction | MissionTraits.TimeScored,
        112 => MissionTraits.Reduction,
        113 => MissionTraits.VarietyScored | MissionTraits.TimeScored,
        114 or 115 => MissionTraits.TimeScored,
        116 => MissionTraits.LimitedBait | MissionTraits.VarietyScored,
        117 => MissionTraits.LimitedBait | MissionTraits.MaxSizeScored,
        118 => MissionTraits.LimitedBait | MissionTraits.Collectable,
        120 => MissionTraits.MaxSizeScored,
        122 => MissionTraits.Collectable,
        _ => MissionTraits.None,
    };

    public static MissionTraits ApplyGreaterReach(MissionTraits t)
    {
        var boon = (t & MissionTraits.BoonScored) != 0;
        var chain = (t & MissionTraits.ChainScored) != 0;
        var quantity = (t & MissionTraits.QuantityScored) != 0;
        t &= ~(MissionTraits.BoonScored | MissionTraits.ChainScored | MissionTraits.QuantityScored);
        if (boon && chain)
            return t | MissionTraits.GreaterReachBoonChain;
        if (boon)
            return t | MissionTraits.GreaterReachBoon;
        if (chain)
            return t | MissionTraits.GreaterReachChain;
        _ = quantity;
        return t | MissionTraits.GreaterReachQuantity;
    }

    /// <summary>Products vs pre-crafts. All recipe ids are Recipe rows (never the WKSMissionRecipe row).</summary>
    public static (CraftRecipeInfo[] Products, CraftRecipeInfo[] PreCrafts) SplitRecipes(RawMission row, ushort territory)
    {
        if (row.Recipes.Count == 0)
            return ([], []);
        var todo = row.ToDo;
        // Required amount: the to-do entry naming the product's item, else the same index, else 1.
        int RequiredFor(RawRecipe recipe, int i)
        {
            if (todo == null)
                return 1;
            foreach (var req in todo.RequiredItems)
                if (req.ItemId != 0 && req.ItemId == recipe.ResultItemId)
                    return Math.Max(1, req.Amount);
            return i < todo.RequiredItems.Count ? Math.Max(1, todo.RequiredItems[i].Amount) : 1;
        }

        if (row.IsSpecialQuest)
        {
            var first = row.Recipes.FirstOrDefault(r => r.RecipeId != 0);
            if (first == null)
                return ([], []);
            var required = territory == MoonRegistry.Sinus.TerritoryId ? 3 : 2;
            return ([ToInfo(first, required)], []);
        }

        // Recipe[2] -> Recipe[0], distinct, non-zero.
        var ordered = new List<RawRecipe>();
        for (var i = row.Recipes.Count - 1; i >= 0; i--)
        {
            var r = row.Recipes[i];
            if (r.RecipeId != 0 && ordered.All(o => o.RecipeId != r.RecipeId))
                ordered.Add(r);
        }

        switch (ordered.Count)
        {
            case 0:
                return ([], []);
            case 1:
                return ([ToInfo(ordered[0], NamesNoAmount(row) ? ItemsForGold(row) : RequiredFor(ordered[0], 0))], []);
            case 2 when ordered[0].Ingredients.Any(i => i.ItemId == ordered[1].ResultItemId):
            {
                var main = ToInfo(ordered[0], RequiredFor(ordered[0], 0));
                var preRequired = Math.Max(1, ordered[0].Ingredients.First(i => i.ItemId == ordered[1].ResultItemId).Amount);
                var pre = ToInfo(ordered[1], preRequired) with
                {
                    BaseMaterialItemId = ordered[1].Ingredients.Count > 0 ? ordered[1].Ingredients[0].ItemId : 0,
                };
                return ([main], [pre]);
            }
            default:
                return (ordered.Select((r, i) => ToInfo(r, RequiredFor(r, i))).ToArray(), []);
        }
    }

    /// <summary>
    /// A score-only mission ("用有限的材料制作道具": a bronze score and no required item): one order
    /// makes as many items as gold needs at full score each, instead of one item per order.
    /// </summary>
    private static bool NamesNoAmount(RawMission row)
        => row.GoldStarRequirement > 0 && row.ToDo is { BronzeScore: > 0 } todo && todo.RequiredItems.All(static i => i.ItemId == 0);

    private static int ItemsForGold(RawMission row)
        => Math.Max(1, ((int)row.GoldStarRequirement + Logic.CraftQuality.ItemScore - 1) / Logic.CraftQuality.ItemScore);

    private static CraftRecipeInfo ToInfo(RawRecipe r, int required)
        => new(r.RecipeId, r.ResultItemId, Math.Max(1, required), r.IsExpert, r.CollectableMetadataKey == 1,
            r.Ingredients.Where(i => i.ItemId != 0 && i.Amount > 0).ToArray(), r.Difficulty, r.Durability, r.Quality, r.Level)
        {
            QualityTierPercents = r.QualityTierPercents,
        };

    /// <summary>Two passes: direct links, then full ancestor/descendant walk.</summary>
    public static void ExpandChains(IReadOnlyList<MissionInfo> missions)
    {
        var byId = missions.ToDictionary(m => m.Id);
        var direct = new Dictionary<ushort, List<ushort>>();
        foreach (var m in missions)
        {
            if (m.PreviousMissionId == 0 || !byId.ContainsKey(m.PreviousMissionId))
                continue;
            if (!direct.TryGetValue(m.PreviousMissionId, out var next))
                direct[m.PreviousMissionId] = next = [];
            next.Add(m.Id);
        }

        foreach (var m in missions)
        {
            var ancestors = new List<ushort>();
            var seen = new HashSet<ushort> { m.Id };
            var cur = m.PreviousMissionId;
            while (cur != 0 && byId.TryGetValue(cur, out var prev) && seen.Add(cur))
            {
                ancestors.Insert(0, cur);
                cur = prev.PreviousMissionId;
            }

            var descendants = new List<ushort>();
            var walk = m.Id;
            while (direct.TryGetValue(walk, out var nexts) && nexts.Count > 0 && seen.Add(nexts[0]))
            {
                descendants.Add(nexts[0]);
                walk = nexts[0];
            }

            m.Predecessors = ancestors.ToArray();
            m.Successors = descendants.ToArray();
        }
    }
}
