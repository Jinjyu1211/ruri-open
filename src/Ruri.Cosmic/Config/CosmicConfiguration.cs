using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ruri.Cosmic.Data;

namespace Ruri.Cosmic.Config;

public enum RunMode : byte
{
    Standard,
    Research,
    Leveling,
    AllGold,
    Agenda,
    MissionLoop,
}

public enum ProvisionalKind : byte
{
    Weather,
    Sequential,
    Timed,
}

public enum MissionTypeKind : byte
{
    DroneSearch,
    Critical,
    Provisional,
    Standard,
    Master,
}

/// <summary>Per-mission turn-in goal. The master options only apply to master (tool mastery) missions.</summary>
public enum TurnInGoal : byte
{
    Gold,
    Silver,
    Bronze,
    MasterGold,
    MasterScore,
    MasterTimer,
    MasterCraftCount,
}

/// <summary>Solver strategy handed to ruri's own crafting solver.</summary>
public enum CraftStrategy : byte
{
    Default,
    Standard,
    ProgressOnly,
    Expert,
    MaximizeQuality,
}

public enum AgendaGoal : byte
{
    None,
    SinusToolMax,
    PhaennaToolMax,
    OizysToolMax,
    AuxesiaToolMax,
    ToolXpFull,
    Mastery,
    ResearchStage,
    Cosmocredits,
    PlanetCredits,
    Dronebits,
    ClassLevel,
    ClassScore,
    AllGold,
}

public sealed class CraftProfile
{
    public CraftStrategy Strategy { get; set; } = CraftStrategy.Default;
    public uint FoodId { get; set; }
    public bool FoodHq { get; set; } = true;
    public uint MedicineId { get; set; }
    public bool MedicineHq { get; set; }
    public uint ManualId { get; set; }
    public uint SquadronManualId { get; set; }

    public CraftProfile Clone() => (CraftProfile)MemberwiseClone();

    public bool SameAs(CraftProfile? o)
        => o != null && Strategy == o.Strategy && FoodId == o.FoodId && FoodHq == o.FoodHq && MedicineId == o.MedicineId
           && MedicineHq == o.MedicineHq && ManualId == o.ManualId && SquadronManualId == o.SquadronManualId;
}

public sealed class RecipeSettings
{
    public bool UseGlobal { get; set; } = true;
    public CraftProfile Profile { get; set; } = new();
    /// <summary>Max uses of the mission's temporary crafting action; -1 = solver default.</summary>
    public int TemporaryActionMaxUses { get; set; } = -1;
    /// <summary>Minimum step before Material Miracle may be used; -1 = solver default.</summary>
    public int MaterialMiracleMinStep { get; set; } = -1;
}

public sealed class CompletionRecord
{
    public double Seconds { get; set; }
    public TurnInTier Tier { get; set; }

    /// <summary>The mission's crafts aimed for quality (older records say nothing about today's rating).</summary>
    public bool Aimed { get; set; }
}

public sealed class MissionStats
{
    public int Completed { get; set; }
    public int Bronze { get; set; }
    public int Silver { get; set; }
    public int Gold { get; set; }
    public int Critical { get; set; }
    public int Master { get; set; }
    public int Attempts { get; set; }

    /// <summary>Attempts in a row that ended without a rating, since the last completion.</summary>
    public int FailedInARow { get; set; }

    /// <summary>The collectable tiers were met and the mission still missed gold: full quality is tried first.</summary>
    public bool AimMax { get; set; }

    public List<CompletionRecord> Records { get; set; } = [];

    public int CountFor(TurnInTier tier) => tier switch
    {
        TurnInTier.Bronze => Bronze,
        TurnInTier.Silver => Silver,
        TurnInTier.Gold or TurnInTier.SequenceGold => Gold,
        TurnInTier.Critical => Critical,
        TurnInTier.Master => Master,
        _ => 0,
    };
}

public sealed class MissionSettings
{
    public bool Enabled { get; set; }
    public int GatherProfileId { get; set; }
    public TurnInGoal Goal { get; set; } = TurnInGoal.Gold;
    public int MasterScoreTarget { get; set; } = 1000;
    public int MasterCraftTarget { get; set; } = 6;
    public bool ForceRuriFishing { get; set; }
    public bool UseBuiltinFishing { get; set; }
    public string FishingPresetName { get; set; } = string.Empty;
    public MissionStats Stats { get; set; } = new();
    public Dictionary<uint, RecipeSettings> Recipes { get; set; } = [];
}

public sealed class GatherSkillSettings
{
    public bool Enabled { get; set; }
    public int MinGp { get; set; }
    /// <summary>Maximum uses per mission; -1 = unlimited.</summary>
    public int MaxUses { get; set; } = -1;
    public int MinIntegrity { get; set; }
}

public enum CosmicGatherSkill : byte
{
    GiftII,
    GiftI,
    Tidings,
    YieldII,
    YieldI,
    BountifulII,
    WiseToTheWorld,
    AgelessWords,
    FieldMasteryIII,
    FieldMasteryII,
    FieldMasteryI,
    ClearVision,
}

public sealed class GatherProfile
{
    public int Id { get; set; }
    public string Name { get; set; } = "默认";
    /// <summary>Wait for this much GP before starting a mission; -1 = do not wait.</summary>
    public int StartMissionMinGp { get; set; } = -1;
    public Dictionary<CosmicGatherSkill, GatherSkillSettings> Skills { get; set; } = DefaultSkills();

    public static Dictionary<CosmicGatherSkill, GatherSkillSettings> DefaultSkills() => new()
    {
        [CosmicGatherSkill.GiftII] = new() { MinGp = 100 },
        [CosmicGatherSkill.GiftI] = new() { MinGp = 50 },
        [CosmicGatherSkill.Tidings] = new() { MinGp = 200 },
        [CosmicGatherSkill.YieldII] = new() { MinGp = 500 },
        [CosmicGatherSkill.YieldI] = new() { MinGp = 400 },
        [CosmicGatherSkill.BountifulII] = new() { MinGp = 100 },
        [CosmicGatherSkill.WiseToTheWorld] = new() { Enabled = true },
        [CosmicGatherSkill.AgelessWords] = new() { MinGp = 300 },
        [CosmicGatherSkill.FieldMasteryIII] = new() { MinGp = 250 },
        [CosmicGatherSkill.FieldMasteryII] = new() { MinGp = 100 },
        [CosmicGatherSkill.FieldMasteryI] = new() { MinGp = 50 },
        [CosmicGatherSkill.ClearVision] = new() { MinGp = 50 },
    };

    public GatherSkillSettings Skill(CosmicGatherSkill s)
    {
        if (!Skills.TryGetValue(s, out var v))
            Skills[s] = v = DefaultSkills()[s];
        return v;
    }

    public GatherProfile Clone()
    {
        var json = JsonSerializer.Serialize(this, CosmicConfigStore.JsonOptions);
        return JsonSerializer.Deserialize<GatherProfile>(json, CosmicConfigStore.JsonOptions)!;
    }
}

public sealed class FishingSpotRecord
{
    public ushort TerritoryId { get; set; }
    public uint MarkerId { get; set; }
    public float X { get; set; }
    public float Y { get; set; }
    public float Z { get; set; }
    [JsonIgnore] public Vector3 Position => new(X, Y, Z);
}

public sealed class ShopEntry
{
    public uint ItemId { get; set; }
    public int KeepStock { get; set; }
    public int BuyCount { get; set; }
    public bool Continuous { get; set; }
}

public sealed record MissionLoopEntry(byte Job, ushort MissionId, int Count = 1, bool SkipUnavailable = false);

public sealed class MissionLoopProfile
{
    public string Name { get; set; } = "默认方案";
    public int Rounds { get; set; } = 1;
    public List<MissionLoopEntry> Entries { get; set; } = [];
}

public sealed class AgendaEntry
{
    public AgendaGoal Goal { get; set; }
    public RunMode Mode { get; set; } = RunMode.Standard;
    public byte Job { get; set; } = CosmicJobs.Carpenter;
    public int ResearchStage { get; set; } = 17;
    public int Cosmocredits { get; set; } = 30000;
    public int PlanetCredits { get; set; } = 10000;
    public int Dronebits { get; set; } = 5000;
    public int ClassLevel { get; set; } = 100;
    public int ClassScore { get; set; } = 500000;
    public int Mastery { get; set; } = 500000;

    public AgendaEntry Clone() => (AgendaEntry)MemberwiseClone();
}

public sealed class AgendaProfile
{
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public List<AgendaEntry> Entries { get; set; } = [];
}

public sealed class PostCommand
{
    public string Command { get; set; } = string.Empty;
    public int DelayMs { get; set; } = 500;
}

/// <summary>Settings that can be overridden per character; null = inherit the global value.</summary>
public sealed class CharacterOverrides
{
    public string Name { get; set; } = string.Empty;
    public bool? NpcRepair { get; set; }
    public bool? SelfRepairGatherer { get; set; }
    public bool? SelfRepairCrafter { get; set; }
    public int? RepairThreshold { get; set; }
    public bool? RepairAllGear { get; set; }
    public bool? StopOnLowDarkMatter { get; set; }
    public int? MinDarkMatter { get; set; }
    public bool? AutoExtractMateria { get; set; }
    public CraftProfile? StandardCraft { get; set; }
    public CraftProfile? ExpertCraft { get; set; }
    public uint? MountId { get; set; }
    public bool? SwitchJobForResearch { get; set; }
    public byte? ResearchCombatJob { get; set; }
    public bool? StylistAfterResearch { get; set; }
}

/// <summary>Repair/maintenance settings (global layer).</summary>
public sealed class MaintenanceSettings
{
    public bool NpcRepair { get; set; }
    public bool SelfRepairGatherer { get; set; } = true;
    public bool SelfRepairCrafter { get; set; }
    public int RepairThreshold { get; set; } = 50;
    public bool RepairAllGear { get; set; } = true;
    public bool StopOnLowDarkMatter { get; set; } = true;
    public int MinDarkMatter { get; set; } = 12;
    public bool AutoExtractMateria { get; set; } = true;
}

public sealed class StopSettings
{
    public bool Level { get; set; }
    public int LevelTarget { get; set; } = 100;
    public bool Cosmocredits { get; set; }
    public int CosmocreditCap { get; set; } = 30000;
    public bool PlanetCredits { get; set; }
    public int PlanetCreditCap { get; set; } = 10000;
    public bool ClassScore { get; set; }
    public int ClassScoreCap { get; set; } = 500000;
    public bool ResearchComplete { get; set; }
    public bool AllStandardGold { get; set; }
    public bool Mastery { get; set; }
    public int MasteryCap { get; set; } = 500000;
    public bool ResearchStage { get; set; }
    public int ResearchStageTarget { get; set; } = 20;
    public bool PlaySound { get; set; }
    public float Volume { get; set; } = 0.5f;
}

public sealed class GatheringOptions
{
    public bool AutoCordial { get; set; }
    public bool ReverseCordialPriority { get; set; }
    public int CordialGpThreshold { get; set; }
    public bool PreventCordialOvercap { get; set; }
    public int CordialMinRank { get; set; }
    public bool UseFood { get; set; }
    public uint FoodId { get; set; }
    public int FoodMinRank { get; set; }
    public int SectorRange { get; set; } = 360;
    public bool DisableNodeTravel { get; set; }
    public bool PreferNearestNode { get; set; }
    public bool HumanDelay { get; set; }
    public List<GatherProfile> Profiles { get; set; } = [];
}

public sealed class MovementSettings
{
    public bool AutoSprint { get; set; } = true;
    public uint MountId { get; set; }
    public float MountDistance { get; set; } = 15;
    public float DismountDistance { get; set; } = 7;
    public bool MountOutsideMission { get; set; } = true;
    public bool MountInMission { get; set; } = true;
    public bool RandomizeWaypoints { get; set; }
    public float WaypointRadius { get; set; } = 1.0f;
    public bool UseHubReturn { get; set; } = true;
    public bool UseAethernet { get; set; } = true;
    public bool UseRedAlertNpc { get; set; }
    public bool AvoidHubReturn { get; set; }
    public bool HubActivityExempt { get; set; }
    public float HubReturnDistance { get; set; } = 75;
    public bool DisableCriticalPathing { get; set; }
    public bool RandomTravelDelay { get; set; }
    public bool StuckDetection { get; set; } = true;
    public bool StuckJump { get; set; } = true;
    public int StuckMs { get; set; } = 1000;
    public bool PersonalReturnPoint { get; set; }
    public Dictionary<ushort, FishingSpotRecord> CraftPoints { get; set; } = [];
    public bool ShowDebugTargets { get; set; }
    public bool ShowNavigationArrow { get; set; }
    public bool ShowFishingRays { get; set; }
}

public sealed class DroneSettings
{
    public bool AutoBuyBoxes { get; set; } = true;
    public int BuyThreshold { get; set; } = 4000;
    public int BoxCap { get; set; }
    public bool AutomateCosmodrome { get; set; }
}

public sealed class LotterySettings
{
    public Dictionary<uint, int> Weights { get; set; } = [];
    public bool AutoLottery { get; set; }
    public bool PreferSmallWheel { get; set; }
    public int ReserveCredits { get; set; }
    public bool BetweenRuns { get; set; }
    public int StartThreshold { get; set; } = 1000;
}

public sealed class ShopSettings
{
    public bool BuyItems { get; set; }
    public int BuyThreshold { get; set; } = 10000;
    public int Reserve { get; set; }
    public List<ShopEntry> GearList { get; set; } = [];
    public List<ShopEntry> MaterialList { get; set; } = [];
    public bool TokenToBooklet { get; set; }
    public int TokenThreshold { get; set; } = 900;
    public bool BookletToMount { get; set; }
    public int BookletThreshold { get; set; } = 60;
}

public sealed class SafetySettings
{
    public bool AcceptDelay { get; set; } = true;
    public int AcceptDelayMs { get; set; } = 500;
    public bool CraftDelay { get; set; } = true;
    public int CraftDelayMs { get; set; } = 2500;
    public int ResearchTurnInDelayMs { get; set; }
    public bool AutoCloseReward { get; set; } = true;
}

public sealed class OverlaySettings
{
    public bool AutoOpen { get; set; }
    public bool GearIcon { get; set; }
    public bool ShowXp { get; set; } = true;
    public bool HideXpWhenFull { get; set; }
    public bool ShowClassScore { get; set; } = true;
    public bool ShowTotalScore { get; set; } = true;
    public bool ShowMastery { get; set; } = true;
    public bool AutoSize { get; set; } = true;
    public bool HighlightTokenWeather { get; set; } = true;
    public bool WeatherHoverEnabledMissions { get; set; } = true;
    public bool OnlyCurrentJob { get; set; }
    public List<byte> JobFilter { get; set; } = [];
    public bool ResearchExpanded { get; set; }
}

public sealed class UiSettings
{
    public string Page { get; set; } = "missions";
    public HashSet<string> CollapsedGroups { get; set; } = [];
    public bool MoonAuto { get; set; } = true;
    public HashSet<ushort> MoonFilter { get; set; } = [];
    public bool JobAuto { get; set; } = true;
    public HashSet<byte> JobFilter { get; set; } = [];
    public HashSet<string> TypeChips { get; set; } = [];
    public bool HideUnsupported { get; set; }
    public HashSet<string> TableFilters { get; set; } = [];
    public bool HideCompletedInLog { get; set; }
}

/// <summary>Everything the cosmic module persists, in its own file (ruri-cosmic.json).</summary>
public enum CosmicFishingEngine { PreferMissFisher, MissFisherOnly, BuiltIn }

public sealed class CosmicConfiguration
{
    public CosmicFishingEngine FishingEngine { get; set; } = CosmicFishingEngine.PreferMissFisher;
    public const int CurrentVersion = 1;

    public int Version { get; set; } = CurrentVersion;

    /// <summary>Owner switch for in-game inputs; off until validated on the CN client.</summary>
    public bool LiveEnabled { get; set; }

    public RunMode Mode { get; set; } = RunMode.Standard;
    public bool AcceptOnly { get; set; }
    public StopSettings Stop { get; set; } = new();
    public List<ProvisionalKind> ProvisionalPriority { get; set; } = [ProvisionalKind.Weather, ProvisionalKind.Sequential, ProvisionalKind.Timed];
    public List<MissionTypeKind> TypePriority { get; set; } = [MissionTypeKind.DroneSearch, MissionTypeKind.Critical, MissionTypeKind.Provisional, MissionTypeKind.Standard, MissionTypeKind.Master];
    public List<byte> JobPriority { get; set; } = [8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18];
    public bool DisableAfterGold { get; set; }
    public bool KeepRankAAndBelow { get; set; }
    public bool ProvisionalAllJobs { get; set; } = true;
    public bool CriticalAllJobs { get; set; }
    public bool ResearchAllowsCritical { get; set; } = true;
    public bool ResearchOnlyEnabled { get; set; }
    public bool NoHubDuringRedAlert { get; set; }
    public Dictionary<ushort, int> LearnedScores { get; set; } = [];
    public Dictionary<ushort, MissionSettings> Missions { get; set; } = [];
    public Dictionary<string, List<ushort>> EnablePresets { get; set; } = [];
    public List<FishingSpotRecord> PersonalFishingSpots { get; set; } = [];

    public bool AutoResearchTurnIn { get; set; }
    public bool SwitchJobForResearch { get; set; }
    public byte ResearchCombatJob { get; set; }
    public bool StylistAfterResearch { get; set; } = true;
    public List<MissionLoopProfile> MissionLoops { get; set; } = [new()];
    public int MissionLoopIndex { get; set; }
    [JsonIgnore] public MissionLoopProfile? SelectedLoop => MissionLoops.ElementAtOrDefault(MissionLoopIndex);

    public List<AgendaEntry> Agenda { get; set; } = [];
    public List<AgendaProfile> SavedAgendas { get; set; } = [];

    public CraftProfile StandardCraft { get; set; } = new() { Strategy = CraftStrategy.Default };
    public CraftProfile ExpertCraft { get; set; } = new() { Strategy = CraftStrategy.Expert };
    public GatheringOptions Gathering { get; set; } = new();
    public MaintenanceSettings Maintenance { get; set; } = new();
    public MovementSettings Movement { get; set; } = new();
    public DroneSettings Drone { get; set; } = new();
    public LotterySettings Lottery { get; set; } = new();
    public ShopSettings Shop { get; set; } = new();
    public SafetySettings Safety { get; set; } = new();
    public OverlaySettings Overlay { get; set; } = new();
    public UiSettings Ui { get; set; } = new();

    public bool RemoveStellarBuff { get; set; }
    public bool AutoStartOnEnter { get; set; }
    public int HistoryLimit { get; set; } = 100;
    public List<PostCommand> PostCommands { get; set; } = [];
    public bool NotifyFocusWindow { get; set; }
    public bool NotifyToast { get; set; }
    public bool NotifyFlashTaskbar { get; set; }

    public Dictionary<ulong, CharacterOverrides> Characters { get; set; } = [];

    public MissionSettings MissionOrDefault(ushort id)
    {
        if (!Missions.TryGetValue(id, out var s))
            Missions[id] = s = new MissionSettings();
        return s;
    }

    public bool IsEnabled(ushort id) => Missions.TryGetValue(id, out var s) && s.Enabled;

    public GatherProfile GatherProfile(int id)
        => Gathering.Profiles.FirstOrDefault(p => p.Id == id) ?? Gathering.Profiles.FirstOrDefault(p => p.Id == 0) ?? new GatherProfile();

    /// <summary>Settings with the character's overrides applied (runtime always reads these).</summary>
    public EffectiveSettings Effective(ulong contentId)
    {
        Characters.TryGetValue(contentId, out var o);
        var m = Maintenance;
        return new EffectiveSettings(
            o?.NpcRepair ?? m.NpcRepair,
            o?.SelfRepairGatherer ?? m.SelfRepairGatherer,
            o?.SelfRepairCrafter ?? m.SelfRepairCrafter,
            o?.RepairThreshold ?? m.RepairThreshold,
            o?.RepairAllGear ?? m.RepairAllGear,
            o?.StopOnLowDarkMatter ?? m.StopOnLowDarkMatter,
            o?.MinDarkMatter ?? m.MinDarkMatter,
            o?.AutoExtractMateria ?? m.AutoExtractMateria,
            o?.StandardCraft ?? StandardCraft,
            o?.ExpertCraft ?? ExpertCraft,
            o?.MountId ?? Movement.MountId,
            o?.SwitchJobForResearch ?? SwitchJobForResearch,
            o?.ResearchCombatJob ?? ResearchCombatJob,
            o?.StylistAfterResearch ?? StylistAfterResearch);
    }
}

/// <summary>
/// Settings of a run another module started (练级 / 肝武). They apply on top of the configuration and
/// the character overrides and never reach the config store. Null = the configured value.
/// </summary>
public sealed record CosmicRunOverrides(
    RunMode? Mode = null,
    bool? AutoResearchTurnIn = null,
    bool? StylistAfterResearch = null,
    bool? SwitchJobForResearch = null,
    byte? ResearchCombatJob = null);

public sealed record EffectiveSettings(
    bool NpcRepair,
    bool SelfRepairGatherer,
    bool SelfRepairCrafter,
    int RepairThreshold,
    bool RepairAllGear,
    bool StopOnLowDarkMatter,
    int MinDarkMatter,
    bool AutoExtractMateria,
    CraftProfile StandardCraft,
    CraftProfile ExpertCraft,
    uint MountId,
    bool SwitchJobForResearch,
    byte ResearchCombatJob,
    bool StylistAfterResearch);
