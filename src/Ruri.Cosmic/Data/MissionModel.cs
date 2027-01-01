namespace Ruri.Cosmic.Data;

/// <summary>Class/job ids used by cosmic exploration (ClassJob rows 8..18).</summary>
public static class CosmicJobs
{
    public const byte Carpenter = 8;
    public const byte Culinarian = 15;
    public const byte Miner = 16;
    public const byte Botanist = 17;
    public const byte Fisher = 18;
    public const int Count = 11;

    public static bool IsCrafter(byte job) => job is >= Carpenter and <= Culinarian;
    public static bool IsLandGatherer(byte job) => job is Miner or Botanist;
    public static bool IsFisher(byte job) => job == Fisher;
    public static bool IsCosmicJob(byte job) => job is >= Carpenter and <= Fisher;
    public static int Index(byte job) => job - Carpenter;

    public static readonly string[] ChineseNames =
        ["刻木匠", "锻铁匠", "铸甲匠", "雕金匠", "制革匠", "裁衣匠", "炼金术士", "烹调师", "采矿工", "园艺工", "捕鱼人"];

    public static readonly string[] Abbreviations =
        ["CRP", "BSM", "ARM", "GSM", "LTW", "WVR", "ALC", "CUL", "MIN", "BTN", "FSH"];

    public static string Name(byte job) => IsCosmicJob(job) ? ChineseNames[Index(job)] : $"#{job}";
    public static string Abbreviation(byte job) => IsCosmicJob(job) ? Abbreviations[Index(job)] : $"#{job}";
}

/// <summary>Scoring/type traits of a mission, derived from the sheet (ruri's own flag set).</summary>
[Flags]
public enum MissionTraits : ulong
{
    None = 0,
    Craft = 1UL << 0,
    Gather = 1UL << 1,
    Fish = 1UL << 2,
    Collectable = 1UL << 3,
    ExpertRecipe = 1UL << 4,
    LimitedNodes = 1UL << 5,
    TimeScored = 1UL << 6,
    QuantityScored = 1UL << 7,
    ChainScored = 1UL << 8,
    BoonScored = 1UL << 9,
    Reduction = 1UL << 10,
    VarietyScored = 1UL << 11,
    MaxSizeScored = 1UL << 12,
    LimitedBait = 1UL << 13,
    Critical = 1UL << 14,
    WeatherBound = 1UL << 15,
    TimeBound = 1UL << 16,
    Sequential = 1UL << 17,
    Master = 1UL << 18,
    GreaterReachBoonChain = 1UL << 19,
    GreaterReachBoon = 1UL << 20,
    GreaterReachChain = 1UL << 21,
    GreaterReachQuantity = 1UL << 22,
    DualClass = 1UL << 23,

    Provisional = WeatherBound | TimeBound | Sequential,
    GreaterReach = GreaterReachBoonChain | GreaterReachBoon | GreaterReachChain | GreaterReachQuantity,
}

/// <summary>Selection bucket (priority order: weather, timed, sequential, critical, master, rank).</summary>
public enum MissionBucket : byte
{
    Weather,
    Timed,
    Sequential,
    Critical,
    Master,
    Ex,
    A,
    B,
    C,
    D,
    Unknown,
}

public enum CompletionState : byte
{
    None,
    Completed,
    Gold,
}

public readonly record struct ItemAmount(uint ItemId, int Amount);

public readonly record struct ResearchReward(byte Type, int Amount);

/// <summary>One recipe a craft mission needs (keyed by Recipe row id).</summary>
public sealed record CraftRecipeInfo(
    uint RecipeId,
    uint ItemId,
    int Required,
    bool IsExpert,
    bool IsCollectable,
    IReadOnlyList<ItemAmount> Ingredients,
    int Difficulty,
    int Durability,
    int Quality,
    int Level)
{
    /// <summary>
    /// Low/mid/high collectable tiers in percent of the maximum quality (sheet
    /// WKSMissionToDoEvalutionRefin); empty for products that are not cosmic collectables.
    /// </summary>
    public IReadOnlyList<int> QualityTierPercents { get; init; } = [];

    /// <summary>Base material for a pre-craft (the first ingredient), 0 for finished products.</summary>
    public uint BaseMaterialItemId { get; init; }

    /// <summary>How many crafts the given inventory allows, using the real per-craft amounts.</summary>
    public int CraftableCount(Func<uint, int> held)
    {
        var best = int.MaxValue;
        foreach (var ing in Ingredients)
        {
            if (ing.ItemId == 0 || ing.Amount <= 0)
                continue;
            best = Math.Min(best, held(ing.ItemId) / ing.Amount);
        }

        return best == int.MaxValue ? 0 : best;
    }
}

/// <summary>Immutable mission record built from the client's WKS sheets.</summary>
public sealed class MissionInfo
{
    public required ushort Id { get; init; }
    public required string Name { get; init; }
    public required ushort TerritoryId { get; init; }
    public required IReadOnlyList<byte> Jobs { get; init; }
    public required byte Rank { get; init; }
    public required MissionTraits Traits { get; init; }

    public uint ToDoId { get; init; }
    public uint GatherMarkerId { get; init; }
    public uint CriticalMarkerId { get; init; }
    public float MarkerX { get; init; }
    public float MarkerZ { get; init; }
    public float MarkerRadius { get; init; }
    public uint TextId { get; init; }

    public uint WeatherId { get; init; }
    public uint WeatherIconId { get; init; }
    public byte StartHour { get; init; }
    public byte EndHour { get; init; }

    public ushort PreviousMissionId { get; init; }
    public ushort[] Predecessors { get; internal set; } = [];
    public ushort[] Successors { get; internal set; } = [];

    public uint BronzeScore { get; init; }
    public uint SilverScore { get; init; }
    public uint GoldScore { get; init; }
    public int TimeLimitSeconds { get; init; }

    public int CosmoCredits { get; init; }
    public int PlanetCredits { get; init; }
    public int Dronebits { get; init; }
    public IReadOnlyList<int> ExpModifiers { get; init; } = [];
    public IReadOnlyList<ResearchReward> Research { get; init; } = [];
    public uint TokenItemId { get; init; }
    public int TokenCount { get; init; }

    public IReadOnlyList<ItemAmount> GatherMinimums { get; init; } = [];
    public int FishVariety { get; init; }
    public int FishQuantity { get; init; }

    public IReadOnlyList<CraftRecipeInfo> Products { get; init; } = [];
    public IReadOnlyList<CraftRecipeInfo> PreCrafts { get; init; } = [];

    public uint TemporaryActionId { get; init; }
    public int TemporaryActionCharges { get; init; }
    public IReadOnlyList<ItemAmount> Supplies { get; init; } = [];
    public ushort SortKey { get; init; }

    public byte DerivedLevel => CosmicRules.DerivedLevel(Rank);
    public byte FirstJob => Jobs[0];
    public byte LastJob => Jobs[^1];
    public bool IsDualClass => Jobs.Count > 1;
    public bool IsCritical => (Traits & MissionTraits.Critical) != 0;
    public bool RequiresLoopCheck => IsProvisional || IsCritical || IsMaster;
    public bool IsProvisional => (Traits & MissionTraits.Provisional) != 0;
    public bool IsMaster => (Traits & MissionTraits.Master) != 0;
    public bool Has(MissionTraits t) => (Traits & t) != 0;

    /// <summary>Gathering or fishing is decided by the mission's jobs, never by the text-derived traits.</summary>
    public bool HasLandGatherJob => Jobs.Any(CosmicJobs.IsLandGatherer);
    public bool HasFisherJob => Jobs.Any(CosmicJobs.IsFisher);
    public bool HasCrafterJob => Jobs.Any(CosmicJobs.IsCrafter);
    public bool InvolvesJob(byte job) => Jobs.Contains(job);

    /// <summary>A=rank 4/5, B=3, C=2, D=rank 1 non-critical.</summary>
    public char Grade => Rank switch
    {
        4 or 5 => 'A',
        3 => 'B',
        2 => 'C',
        1 when !IsCritical => 'D',
        6 => 'M',
        _ => '?',
    };

    public MissionBucket Bucket => CosmicRules.BucketOf(this);

    public IEnumerable<ushort> Chain => Predecessors.Concat([Id]).Concat(Successors);

    public override string ToString() => $"[{Id}] {Name}";
}

public static class CosmicRules
{
    /// <summary>Rank (LevelGroup 1..6) to the level gate ruri uses.</summary>
    public static byte DerivedLevel(byte rank) => rank switch
    {
        <= 0 => 0,
        1 => 10,
        2 => 50,
        3 => 90,
        _ => 100,
    };

    public static MissionBucket BucketOf(MissionInfo m)
    {
        if (m.Has(MissionTraits.WeatherBound)) return MissionBucket.Weather;
        if (m.Has(MissionTraits.TimeBound)) return MissionBucket.Timed;
        if (m.Has(MissionTraits.Sequential)) return MissionBucket.Sequential;
        if (m.IsCritical) return MissionBucket.Critical;
        if (m.IsMaster) return MissionBucket.Master;
        return m.Rank switch
        {
            5 => MissionBucket.Ex,
            4 => MissionBucket.A,
            3 => MissionBucket.B,
            2 => MissionBucket.C,
            1 => MissionBucket.D,
            _ => MissionBucket.Unknown,
        };
    }

    /// <summary>Score multiplier ruri assumes per tier (Bronze 1, Silver 4, Gold 5).</summary>
    public static int TierMultiplier(TurnInTier tier) => tier switch
    {
        TurnInTier.Gold => 5,
        TurnInTier.Silver => 4,
        _ => 1,
    };

    /// <summary>Eorzea hour window check, half open [start, end), wrapping midnight.</summary>
    public static bool IsHourInWindow(int hour, int start, int end)
    {
        if (start == end)
            return true;
        return start < end ? hour >= start && hour < end : hour >= start || hour < end;
    }
}

/// <summary>Turn-in tier recorded for statistics.</summary>
public enum TurnInTier : byte
{
    None,
    Bronze,
    Silver,
    Gold,
    Critical,
    Master,
    SequenceGold,
}
