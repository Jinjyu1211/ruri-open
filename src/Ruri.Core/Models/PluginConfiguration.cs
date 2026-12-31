using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text.Json.Serialization;
using Ruri.Core.Crafting;
using Ruri.Core.Integrations;
using Ruri.Core.Market;
using Ruri.Core.Modes;

namespace Ruri.Core.Models;

/// <summary>
/// Plugin configuration model.
/// Persisted via Dalamud's PluginInterface.GetPluginConfig().
/// </summary>
public sealed partial class PluginConfiguration
{
    public int Version { get; set; } = 4;

    /// <summary>List settings whose default is not empty.</summary>
    private static readonly Lazy<PropertyInfo[]> SeededLists = new(() =>
    {
        var defaults = new PluginConfiguration();
        return typeof(PluginConfiguration).GetProperties()
            .Where(p => p.PropertyType.IsGenericType && p.PropertyType.GetGenericTypeDefinition() == typeof(List<>)
                        && p.CanWrite && p.GetValue(defaults) is System.Collections.ICollection { Count: > 0 })
            .ToArray();
    });

    /// <summary>
    /// Dalamud loads the configuration with Newtonsoft, which adds saved list entries to the list that
    /// is already there. Lists with defaults are taken away before loading, so a saved list (a
    /// removed job, an own order, nothing ticked) comes back exactly as saved ...
    /// </summary>
    [OnDeserializing]
    private void DropSeededLists(StreamingContext context)
    {
        foreach (var property in SeededLists.Value)
            property.SetValue(this, null);
    }

    /// <summary>... and a configuration from before the setting existed gets the default.</summary>
    [OnDeserialized]
    private void RestoreSeededLists(StreamingContext context)
    {
        PluginConfiguration? defaults = null;
        foreach (var property in SeededLists.Value)
        {
            if (property.GetValue(this) is null)
                property.SetValue(this, property.GetValue(defaults ??= new PluginConfiguration()));
        }
    }

    /// <summary>
    /// Lets the debug verbs of <c>/ruri p</c> run (raw window clicks, dumps, test steps). Not shown in
    /// the settings; debug builds always allow them.
    /// </summary>
    public bool DebugCommands { get; set; }

    /// <summary>
    /// Whether crafting automation is enabled.
    /// </summary>
    public bool CraftingEnabled { get; set; } = true;

    /// <summary>
    /// Default solver name to use for crafting.
    /// </summary>
    public string DefaultSolver { get; set; } = "Standard";

    /// <summary>
    /// Whether to stop crafting when gear durability is low.
    /// </summary>
    public bool StopOnLowDurability { get; set; } = true;

    /// <summary>
    /// Durability threshold percentage to stop crafting.
    /// </summary>
    public int LowDurabilityThreshold { get; set; } = 10;

    /// <summary>Repair equipped gear before an order starts when durability is below the threshold.</summary>
    public bool AutoRepairEnabled { get; set; } = true;

    /// <summary>Threshold used by the automatic repair preparation pass.</summary>
    public int AutoRepairThreshold { get; set; } = 20;

    /// <summary>Allow the repair pass to use an already-open NPC repair window.</summary>
    public bool PreferNpcRepair { get; set; }

    /// <summary>Equip the highest-scoring complete saved gearset for the current job before an order.</summary>
    public bool AutoEquipOptimalEnabled { get; set; } = true;

    /// <summary>Automatically extract materia from spiritbonded equipment before an order.</summary>
    public bool AutoExtractMateriaEnabled { get; set; }

    /// <summary>Named, explicit exchange routes.  Routes only run while their addon is open.</summary>
    public List<ExchangeTarget> ExchangeTargets { get; set; } = [];

    /// <summary>Optional Questionable quest ID used by the Leveling mode.</summary>
    public string LevelingQuestId { get; set; } = string.Empty;

    /// <summary>Optional encoded Questionable priority list for a complete quest chain.</summary>
    public string LevelingQuestPriority { get; set; } = string.Empty;

    /// <summary>Leveling stops once the leveling job reaches this level; 0 = no target.</summary>
    public int LevelingTargetLevel { get; set; }

    /// <summary>ClassJob row to level (switched to via its saved gearset); 0 = current job.</summary>
    public uint LevelingJobId { get; set; }

    /// <summary>PromeRotation ACR name per ClassJob row, applied when leveling that job.</summary>
    public Dictionary<uint, string> LevelingAcrByJob { get; set; } = [];

    /// <summary>Minutes without movement or quest change before a run is restarted; 0 = off.</summary>
    public int LevelingStuckMinutes { get; set; } = 5;

    /// <summary>Death/stall recoveries allowed in one leveling run.</summary>
    public int LevelingMaxRecoveries { get; set; } = 3;

    // ---- Crafter / gatherer leveling (练级 → 生产/采集练级) ----

    /// <summary>Jobs the crafter/gatherer leveling run works through, in order (8–17).</summary>
    public List<uint> DohDolLevelingJobs { get; set; } = [];

    public int DohDolTargetLevel { get; set; } = 100;

    /// <summary>From this level on the job levels in cosmic exploration instead of free crafting.</summary>
    public int DohDolCosmicFromLevel { get; set; } = 15;

    public bool DohDolUseCosmic { get; set; } = true;

    public bool DohDolEarlyQuests { get; set; } = true;

    public bool DohDolQuestsAtTarget { get; set; } = true;

    /// <summary>Look for better NPC gear every this many levels; 0 = never.</summary>
    public int DohDolGearCheckLevels { get; set; } = 10;

    public bool DohDolBuyGear { get; set; } = true;

    public int DohDolCraftBatch { get; set; } = 10;

    public int DohDolGatherBatch { get; set; } = 30;

    // ---- Collectables / scrips (票据) ----

    /// <summary>ClassJob the collectable route makes collectables with (8–17).</summary>
    public uint CollectableJobId { get; set; } = 8;

    /// <summary>Scrip item id the route aims for (33913/33914 purple, 41784/41785 orange).</summary>
    public uint CollectableScripId { get; set; } = 41784;

    public int CollectableTargetScrips { get; set; } = 4000;

    /// <summary>Appraiser territory to hand in at (820 Eulmore, 1186 Solution Nine).</summary>
    public uint CollectableAppraiserTerritory { get; set; } = 820;

    /// <summary>After handing in, spend scrips on this item (0 = keep the scrips).</summary>
    public uint CollectableExchangeItemId { get; set; }

    // ---- Gathering log (采集笔记) ----

    public uint GatheringLogJobId { get; set; } = 16;

    public bool GatheringLogIncludeTimed { get; set; } = true;

    public bool GatheringLogIncludeFolklore { get; set; }

    /// <summary>Buy a missing folklore tome with scrips when a gather / fish order needs it.</summary>
    public bool AutoBuyFolklore { get; set; } = true;

    /// <summary>传承录/秘籍: jobs that earn short scrips by collectables (crafter, gatherer).</summary>
    public uint BookEarnCrafterJob { get; set; } = 8;

    public bool BookEarnScrips { get; set; } = true;

    public uint BookEarnGathererJob { get; set; } = 16;

    /// <summary>传承录/秘籍 the player ticked.</summary>
    public List<string> BookSelection { get; set; } = [];

    /// <summary>Buys and reads a missing master recipe book (秘籍) with scrips; off = only tells which one.</summary>
    public bool AutoBuyRecipeBooks { get; set; }

    /// <summary>Throw away items gathered only for the log so the bag never fills.</summary>
    public bool GatheringLogDiscard { get; set; } = true;

    /// <summary>Discard when fewer than this many bag slots are free.</summary>
    public int GatheringLogMinFreeSlots { get; set; } = 10;

    /// <summary>Item ids the log run never discards.</summary>
    public List<uint> GatheringLogKeepItems { get; set; } = [];

    // ---- Retainer inventory (整理) ----

    /// <summary>雇员整理: merge, entrust rules, bag top-ups, sort.</summary>
    public Ruri.Core.Inventory.RetainerOrganizeSettings RetainerOrganize { get; set; } = new();

    /// <summary>
    /// Before an order runs, take missing raw materials out of the retainers (after the bag,
    /// before buying / gathering). Off until validated in game.
    /// </summary>
    public bool RetainerWithdrawBeforeOrder { get; set; }

    /// <summary>Also open retainers whose inventory was never seen when withdrawing for an order.</summary>
    public bool RetainerWithdrawVisitUncached { get; set; } = true;

    // ---- 雇员改价 ----

    /// <summary>Only this retainer's listings (empty = every retainer).</summary>
    public string RepriceRetainer { get; set; } = string.Empty;

    /// <summary>Only this item (0 = every item).</summary>
    public uint RepriceItemId { get; set; }

    /// <summary>Prices one run may change.</summary>
    public int RepriceMaxChanges { get; set; } = Ruri.Core.Inventory.RepriceRunPolicy.DefaultMaxChanges;

    internal bool RepairRepriceSettings()
    {
        var before = (RepriceRetainer, RepriceMaxChanges);
        RepriceRetainer = (RepriceRetainer ?? string.Empty).Trim();
        RepriceMaxChanges = RepriceMaxChanges < 1
            ? Ruri.Core.Inventory.RepriceRunPolicy.DefaultMaxChanges
            : System.Math.Min(RepriceMaxChanges, Ruri.Core.Inventory.RepriceRunPolicy.MaxChangesLimit);
        return before != (RepriceRetainer, RepriceMaxChanges);
    }

    // ---- 精选 / 分解 ----

    /// <summary>Collectables never reduced (for example ones kept for a turn-in).</summary>
    public List<uint> ReductionKeepItems { get; set; } = [];

    /// <summary>Collectables 精选 may take even when they were in the bag before the recent task runs.</summary>
    public List<uint> ReductionSelectedItems { get; set; } = [];

    /// <summary>Items desynthesized on request (still subject to the protections).</summary>
    public List<uint> DesynthWhitelist { get; set; } = [];

    /// <summary>Also any NQ gear at or below this item level (0 = off).</summary>
    public int DesynthMaxItemLevel { get; set; }

    /// <summary>Skip when the desynthesis level is more than this below the item level.</summary>
    public int DesynthMaxLevelGap { get; set; } = 50;

    public bool DesynthAllowHq { get; set; }

    public List<uint> DesynthKeepItems { get; set; } = [];

    public int DesynthMinFreeSlots { get; set; } = 5;

    /// <summary>天穹同庆: the DoH/DoL job to play on (the rewards need it at the end).</summary>
    public uint FeteJobId { get; set; } = 17;

    /// <summary>天穹同庆: how long to wait / play.</summary>
    public int FeteMinutes { get; set; } = 40;

    /// <summary>Also look at the armoury chest when desynthesizing.</summary>
    public bool DesynthIncludeArmoury { get; set; } = true;

    // ---- Crafting log (制作笔记) ----

    public uint CraftingLogJobId { get; set; } = 8;

    public bool CraftingLogIncludeExpert { get; set; }

    public bool CraftingLogIncludeMasterBooks { get; set; } = true;

    /// <summary>Throw away items crafted only for the log when the bag runs low.</summary>
    public bool CraftingLogDiscard { get; set; } = true;

    public int CraftingLogMinFreeSlots { get; set; } = 5;

    /// <summary>Near-full bag before a task run: hand in / list / throw away what earlier task runs brought in (nothing owned before).</summary>
    public bool CleanRunGains { get; set; }

    /// <summary>Recipes per run (lowest level first).</summary>
    public int CraftingLogMaxItems { get; set; } = 20;

    /// <summary>肝武 job order (miner, botanist, fisher, then the crafters by default).</summary>
    public List<uint> CosmicRelicOrder { get; set; } = [16, 17, 18, 8, 9, 10, 11, 12, 13, 14, 15];

    /// <summary>肝武 ticked jobs.</summary>
    public List<uint> CosmicRelicSelected { get; set; } = [16, 17, 18, 8, 9, 10, 11, 12, 13, 14, 15];

    public List<uint> CraftingLogKeepItems { get; set; } = [];

    // ---- World travel ----

    /// <summary>
    /// Same-data-center world changes go through Omni Toolbox when it is
    /// installed; otherwise (or when it refuses) the native aetheryte menu chain is used.
    /// </summary>
    public bool UseOmniWorldTravel { get; set; } = true;

    /// <summary>
    /// Whether to stop when inventory is full.
    /// </summary>
    public bool StopOnFullInventory { get; set; } = true;

    /// <summary>
    /// Whether to use food/potion buffs when available.
    /// </summary>
    public bool UseConsumables { get; set; } = true;

    /// <summary>Which crafting food to eat (auto best / a chosen item / none) and HQ preference.</summary>
    public CraftingConsumablePreference CraftFood { get; set; } = new();

    /// <summary>Which crafting medicine to drink (auto best / a chosen item / none) and HQ preference.</summary>
    public CraftingConsumablePreference CraftMedicine { get; set; } = new();

    /// <summary>
    /// False until the player has picked food/medicine once. Until then nothing is eaten and
    /// the first crafting start asks for the choice.
    /// </summary>
    public bool ConsumablesChosen { get; set; }

    /// <summary>
    /// Delay between crafting actions in milliseconds.
    /// </summary>
    public int ActionDelayMs { get; set; } = 500;

    /// <summary>
    /// Maximum number of crafting attempts before giving up.
    /// </summary>
    public int MaxCraftAttempts { get; set; } = 3;

    /// <summary>
    /// Whether to log detailed action information.
    /// </summary>
    public bool VerboseLogging { get; set; } = false;

    /// <summary>
    /// Custom macro definitions (macro name → action list).
    /// </summary>
    public Dictionary<string, List<string>> CustomMacros { get; set; } = new();

    /// <summary>
    /// Whether to skip items already in inventory if SkipIfEnough is set.
    /// </summary>
    public bool RespectSkipIfEnough { get; set; } = true;

    /// <summary>Resolved quantity behavior used when an imported order specifies Default.</summary>
    public AmountMode DefaultAmountMode { get; set; } = AmountMode.Absolute;

    /// <summary>Main operation workflow selected in the plan page.</summary>
    public OperationMode OperationMode { get; set; } = OperationMode.Orders;

    /// <summary>Material acquisition policy used before order expansion.</summary>
    public AcquisitionStrategy AcquisitionStrategy { get; set; } = AcquisitionStrategy.ValueFirst;

    /// <summary>Location used before the first craft step of an order execution.</summary>
    public CraftingLocation CraftingLocation { get; set; } = CraftingLocation.Current;

    /// <summary>Go home before crafting in a city, or before a long batch. 天穹 / 宇宙 craft on site.</summary>
    public bool CraftAwayFromCities { get; set; } = true;

    /// <summary>A step of this many crafts or more is made at home; 0 = only the city rule.</summary>
    public int CraftHomeLongBatch { get; set; } = 10;

    /// <summary>World range allowed when market-board materials are purchased.</summary>
    public MarketPurchaseScope MarketPurchaseScope { get; set; } = MarketPurchaseScope.SameDataCenter;

    /// <summary>
    /// Whether the local per-action live executor may send crafting actions in the game.
    /// When false, <c>IsLiveExecutionAvailable</c> stays off regardless of the action mapping.
    /// </summary>
    public bool LiveCraftingEnabled { get; set; } = true;

    /// <summary>
    /// AutoDelay in milliseconds inserted before every live crafting action send
    /// (0..1000). Editable live from the crafting progress window.
    /// </summary>
    public int CraftActionDelayMs { get; set; } = 0;

    /// <summary>
    /// Replicates in-game macro pacing instead of the AutoDelay: 3s after long-animation
    /// actions (synthesis/touches), 2s after short buff actions.
    /// </summary>
    public bool ReplicateMacroDelay { get; set; } = false;

    /// <summary>
    /// Whether the live crafting progress panel appears while a craft session is running.
    /// </summary>
    public bool ShowCraftProgressPanel { get; set; } = true;

    /// <summary>Whether the small task overlay (current action and item progress) appears while a task runs.</summary>
    public bool ShowTaskOverlay { get; set; } = true;

    /// <summary>Pins the task overlay in place: no dragging, resizing or focus stealing.</summary>
    public bool LockTaskOverlay { get; set; }

    /// <summary>
    /// Lifestream shortcut executed after gathering reaches the inventory-confirmed target.
    /// Auto follows Lifestream's property priority.
    /// </summary>
    public GatherCompletionDestination GatherCompletionDestination { get; set; }
        = GatherCompletionDestination.Auto;

    /// <summary>Built-in fisher: GP actions it may use (Thaliak's Favor and Patience on by default).</summary>
    public bool FishingUsePatience { get; set; } = true;

    public bool FishingUseThaliaksFavor { get; set; } = true;

    public bool FishingUseCordial { get; set; }

    public bool FishingUseChum { get; set; }

    public bool FishingUsePrizeCatch { get; set; }

    public bool FishingUseIdenticalCast { get; set; }

    public bool FishingUseSurfaceSlap { get; set; }

    /// <summary>Double/Triple Hook on confirmed target bites (plain fish only; triple wins when both are on).</summary>
    public bool FishingUseDoubleHook { get; set; }

    public bool FishingUseTripleHook { get; set; }

    /// <summary>Nature's Bounty once per spearfishing window.</summary>
    public bool FishingUseNaturesBounty { get; set; }

    /// <summary>Reel in right-tug bites whose wait is outside the times learned from earlier catches.</summary>
    public bool FishingUseBiteTimers { get; set; }

    /// <summary>
    /// Emergency stop key binding.
    /// </summary>
    public string EmergencyStopKey { get; set; } = "Ctrl+Shift+Escape";

    /// <summary>
    /// Minutes without any reported progress before the operation watchdog logs a
    /// "possibly stuck" warning naming the current phase. Diagnostic only: the watchdog
    /// never cancels work by itself, because fishing windows and timed nodes can legitimately
    /// wait a long time. Values below 1 fall back to the default of 10 minutes.
    /// </summary>
    public int OperationStallWarningMinutes { get; set; } = 10;

    /// <summary>Which turn-in tier collectable crafts aim for (default: highest guaranteed).</summary>
    public CollectableTierPreference CollectableTier { get; set; } = CollectableTierPreference.Highest;

    /// <summary>
    /// Last observed stats per character and crafting job (ClassJob 8–15), refreshed
    /// automatically whenever that character is on that job. Planning uses them to estimate
    /// other jobs' recipes.
    /// </summary>
    public List<CrafterStatsSnapshot> KnownCrafterStats { get; set; } = new();

    // ---- Interface ----

    /// <summary>
    /// Colour theme of every Ruri window (夜间 / 日间). Missing in configurations written
    /// before 2026-10-18, which therefore keep the original dark look; unknown values are
    /// treated as dark by the UI.
    /// </summary>
    public UiThemeMode UiTheme { get; set; } = UiThemeMode.Dark;

    /// <summary>Version whose changelog was opened ("0.1.9.1", "0.1.9.1+" with unreleased notes); empty = never.</summary>
    public string ChangelogSeen { get; set; } = string.Empty;

    // ---- 友好部族日常 / 古武 (relic tools) ----

    /// <summary>Crafter used for allied society dailies when the current job cannot (0 = first allowed).</summary>
    public uint AlliedSocietyCrafter { get; set; } = 8;

    /// <summary>BeastTribe rows run first, in this order.</summary>
    public List<uint> AlliedSocietyPriority { get; set; } = [];

    /// <summary>BeastTribe rows never run.</summary>
    public List<uint> AlliedSocietyExcluded { get; set; } = [];

    /// <summary>Relic tool line on the 古武 page: 0 莫雯卓越, 1 天钢, 2 辉煌.</summary>
    public int RelicToolLine { get; set; }

    /// <summary>Relic tools: stop before buying scrip materials beyond what the bag holds.</summary>
    public bool RelicToolBuyMaterials { get; set; } = true;

    /// <summary>User-adjusted SirenCraft 0.1.5 solver parameters (null = upstream default).</summary>
    public SirenCraftTuningSettings SirenCraftTuning { get; set; } = new();
}

/// <summary>Colour theme of the Ruri windows. Persisted as a number; Dark is the default.</summary>
public enum UiThemeMode
{
    /// <summary>夜间：the original dark Lumin palette.</summary>
    Dark = 0,

    /// <summary>日间：light surfaces with dark text.</summary>
    Light = 1,
}
