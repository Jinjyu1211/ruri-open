using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Models;
using Ruri.Core.Travel;
using Ruri.Quests.Logic;
using Ruri.Quests.Model;

namespace Ruri.Quests.Engine;

public enum QuestStepOutcome
{
    /// <summary>Done; the engine goes on (or waits for the game to move the quest on).</summary>
    Done,

    /// <summary>Not needed in the present state.</summary>
    Skipped,

    /// <summary>Was cut off (hit, event cancelled); the whole step is done again.</summary>
    Retry,

    /// <summary>Needs the player (a fight or duty ruri does not do): the run stops with the reason.</summary>
    NeedsPlayer,

    /// <summary>Could not be done: the run stops with the reason.</summary>
    Failed,
}

/// <param name="Detail">Plain Chinese, shown to the player when the run stops.</param>
public readonly record struct QuestStepResult(QuestStepOutcome Outcome, string Detail = "")
{
    /// <summary>A failure that doing the sequence before again does not help (a place that cannot be reached).</summary>
    public bool Final { get; init; }

    /// <summary>For a retry: how often the step may be done again in all; null = the engine's limits.</summary>
    public int? MaxRetries { get; init; }

    public static QuestStepResult Done => new(QuestStepOutcome.Done);

    public static QuestStepResult Skipped(string why = "") => new(QuestStepOutcome.Skipped, why);

    public static QuestStepResult Retry(string why) => new(QuestStepOutcome.Retry, why);

    public static QuestStepResult NeedsPlayer(string why) => new(QuestStepOutcome.NeedsPlayer, why);

    public static QuestStepResult Failed(string why) => new(QuestStepOutcome.Failed, why);
}

/// <summary>What the game says about one quest right now.</summary>
/// <param name="Sequence">0 when the quest is not accepted.</param>
/// <param name="Variables">Six bytes.</param>
/// <param name="AcceptedClassJob">0 = unknown.</param>
public sealed record QuestProgress(bool Accepted, bool Completed, byte Sequence, IReadOnlyList<byte> Variables, uint AcceptedClassJob);

/// <summary>A loaded object.</summary>
public sealed record QuestObject(
    ulong GameObjectId, uint BaseId, QuestObjectKind Kind, Vector3 Position, float HitboxRadius, bool Targetable, uint NamePlateIconId, string Name);

public enum QuestObjectKind
{
    Other,
    Npc,
    EventObject,
    Enemy,
    GatheringPoint,
    Aetheryte,
}

[Flags]
public enum QuestPlayerState
{
    None = 0,
    Mounted = 1 << 0,
    InFlight = 1 << 1,
    Diving = 1 << 2,
    Swimming = 1 << 3,
    InCombat = 1 << 4,
    Casting = 1 << 5,
    Jumping = 1 << 6,

    /// <summary>Talking, in an event or cutscene, loading, mounting, gathering or crafting.</summary>
    Occupied = 1 << 7,
    Loading = 1 << 8,
    Cutscene = 1 << 9,
    InDuty = 1 << 10,
    Gathering = 1 << 11,
    Crafting = 1 << 12,
    Fishing = 1 << 13,
    Dead = 1 << 14,
}

/// <summary>An aetheryte or an aethernet shard.</summary>
public sealed record QuestAetheryte(uint Id, uint Territory, bool IsShard);

/// <summary>A gathering point group (GatheringPointBase row) that has an item, and the class that gathers there.</summary>
public readonly record struct QuestGatherSource(uint Point, uint ClassJob);

/// <summary>A bag item that unlocks something or holds rewards and has not been used up yet.</summary>
/// <param name="NeedsFreeSlot">Opening it puts items into the bags.</param>
public sealed record QuestRewardItem(uint ItemId, int Count, TimeSpan CastTime, bool NeedsFreeSlot);

/// <summary>Everything the steps read from and do in the game. Implementations marshal to the game thread.</summary>
public interface IQuestGame
{
    Task<QuestPlayerState> StateAsync(CancellationToken ct);

    Task<Vector3?> PositionAsync(CancellationToken ct);

    Task<uint> TerritoryAsync(CancellationToken ct);

    Task<(uint ClassJob, int Level)> JobAsync(CancellationToken ct);

    Task<QuestProgress> ProgressAsync(QuestElementId quest, CancellationToken ct);

    /// <summary>Snapshot the skip conditions are evaluated against; items are read for <paramref name="itemIds"/> and the objects for <paramref name="objectIds"/>.</summary>
    Task<QuestWorld> WorldAsync(QuestElementId quest, IReadOnlyCollection<uint> itemIds, IReadOnlyCollection<uint> objectIds, CancellationToken ct);

    Task<QuestItemStock> ItemStockAsync(uint itemId, CancellationToken ct);

    /// <summary>The item exists in high quality.</summary>
    Task<bool> CanBeHighQualityAsync(uint itemId, CancellationToken ct) => Task.FromResult(false);

    /// <summary>Nearest loaded object with the base id; untargetable gathering points are left out.</summary>
    Task<QuestObject?> FindObjectAsync(uint baseId, CancellationToken ct);

    Task<IReadOnlyList<QuestObject>> ObjectsAsync(float range, CancellationToken ct);

    /// <summary>Targets and interacts; false when the object is missing or the game refused.</summary>
    Task<bool> InteractAsync(QuestObject target, CancellationToken ct);

    Task<bool> SetTargetAsync(QuestObject? target, CancellationToken ct);

    /// <summary>Uses a bag item (key items too), on a target, on the ground or on the player.</summary>
    Task<bool> UseItemAsync(uint itemId, QuestObject? target, Vector3? ground, CancellationToken ct);

    Task<bool> UseActionAsync(uint actionId, bool generalAction, QuestObject? target, Vector3? ground, CancellationToken ct);

    Task<bool> HasStatusAsync(uint statusId, CancellationToken ct);

    Task<bool> RemoveStatusAsync(uint statusId, CancellationToken ct);

    Task<bool> EmoteAsync(uint emoteId, QuestObject? target, CancellationToken ct);

    Task<bool> SayAsync(string message, CancellationToken ct);

    Task<bool> TeleportAsync(uint aetheryteId, CancellationToken ct);

    /// <summary>City aethernet from one shard to another; the player stands at the first one.</summary>
    Task<bool> AethernetAsync(uint fromShard, uint toShard, CancellationToken ct);

    Task<IReadOnlyDictionary<uint, Vector3>> AetherytePositionsAsync(uint territory, CancellationToken ct);

    Task<bool> IsAetheryteAttunedAsync(uint aetheryteId, CancellationToken ct);

    Task<bool> IsAetherCurrentUnlockedAsync(uint aetherCurrentId, CancellationToken ct);

    /// <summary>Aetheryte of a territory's main aetheryte, 0 when there is none.</summary>
    Task<uint> MainAetheryteAsync(uint territory, CancellationToken ct);

    /// <summary>All crystals of the aethernets that have one in the territory, if it is a city.</summary>
    Task<IReadOnlyList<CityCrystal>> CityCrystalsAsync(uint territory, CancellationToken ct) => Task.FromResult<IReadOnlyList<CityCrystal>>([]);

    Task<bool> SwitchJobAsync(uint classJob, CancellationToken ct);

    Task<bool> EquipItemAsync(uint itemId, CancellationToken ct);

    Task<bool> EquipRecommendedAsync(CancellationToken ct);

    Task<bool> SaveGearsetAsync(bool createNew, CancellationToken ct);

    Task<bool> JumpAsync(CancellationToken ct);

    Task<bool> MountAsync(bool mount, CancellationToken ct);

    /// <summary>Answers the "return to the home point" question when dead.</summary>
    Task<bool> AcceptReviveAsync(CancellationToken ct);

    /// <summary>Why the quest cannot be accepted now (locked, missing in this client, level …), or null.</summary>
    Task<string?> WhyNotAcceptableAsync(QuestElementId quest, CancellationToken ct);

    Task<string> QuestNameAsync(QuestElementId quest, CancellationToken ct);

    // Members below have a default that means "not known", so that fakes need not answer them; the
    // game adapter implements all of them.

    /// <summary>Territory and kind of an aetheryte or shard row; null = unknown.</summary>
    Task<QuestAetheryte?> AetheryteAsync(uint aetheryteId, CancellationToken ct) => Task.FromResult<QuestAetheryte?>(null);

    /// <summary>Owned items of at least this collectability.</summary>
    Task<int> CollectableStockAsync(uint itemId, int minimumCollectability, CancellationToken ct) => Task.FromResult(0);

    /// <summary>Gathering point groups of the client's data that have the item, quest items included.</summary>
    Task<IReadOnlyList<QuestGatherSource>> GatherSourcesAsync(uint itemId, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<QuestGatherSource>>([]);

    /// <summary>
    /// Classes that can accept the quest and that the player has a gear set for (all of the quest's classes when there
    /// are no gear sets at all); null = any class, or unknown.
    /// </summary>
    Task<IReadOnlyList<uint>?> AcceptJobsAsync(QuestElementId quest, CancellationToken ct) => Task.FromResult<IReadOnlyList<uint>?>(null);

    /// <summary>Moves the equipped job crystal to the armoury, which turns a job into its base class.</summary>
    Task<bool> RemoveJobCrystalAsync(CancellationToken ct) => Task.FromResult(false);

    /// <summary>Bag items worth using (mounts, minions, scrolls, cards, coffers …) that are not unlocked yet.</summary>
    Task<IReadOnlyList<QuestRewardItem>> RewardItemsAsync(QuestElementId quest, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<QuestRewardItem>>([]);

    Task<int> FreeBagSlotsAsync(CancellationToken ct) => Task.FromResult(0);

    /// <summary>Mount row the player sits on; 0 = none or unknown.</summary>
    Task<uint> MountIdAsync(CancellationToken ct) => Task.FromResult(0u);

    /// <summary>Closes an open gathering window; false when none is open.</summary>
    Task<bool> CloseGatheringAsync(CancellationToken ct) => Task.FromResult(false);
}

/// <summary>Ruri's own engines for quest work.</summary>
public interface IQuestWork
{
    /// <summary>Crafts <paramref name="count"/> more, changing to a class that can. Null on success, otherwise why not.</summary>
    Task<string?> CraftAsync(uint itemId, int count, bool highQuality, CancellationToken ct);

    /// <summary>
    /// Gathers until <paramref name="item"/> is owned in full. The player is in the territory of the point's last step;
    /// <paramref name="point"/> is null when ruri has no own data for it.
    /// </summary>
    Task<string?> GatherAsync(QuestGatherItem item, QuestGatheringPoint? point, uint classJob, CancellationToken ct);

    /// <summary>Fishes at the present place until the item is owned in full; item 0 = until cancelled.</summary>
    Task<string?> FishAsync(QuestGatherItem item, CancellationToken ct);

    Task<string?> BuyAsync(uint shopNpc, uint itemId, int count, QuestPurchaseMenu? menu, CancellationToken ct);

    /// <summary>Fights until the step's enemies are done; null on success.</summary>
    Task<string?> FightAsync(QuestStepContext context, CancellationToken ct);
}

/// <summary>Travel used by the steps (the movement part implements it).</summary>
public interface IQuestTravel
{
    /// <summary>Null on arrival, otherwise why not.</summary>
    Task<string?> MoveToAsync(QuestStep step, Vector3 position, uint? target, float stopDistance, bool fly, CancellationToken ct);

    Task<string?> DirectAsync(IReadOnlyList<Vector3> waypoints, bool fly, float stopDistance, CancellationToken ct);

    Task<bool> LandAsync(CancellationToken ct);

    Task StopAsync();

    /// <summary>Length of the way on foot in the present territory; null = not known, infinite = there is none.</summary>
    Task<float?> PathLengthAsync(Vector3 from, Vector3 to, CancellationToken ct) => Task.FromResult<float?>(null);

    /// <summary>Yalms per second on the ground here, mounted where that is allowed.</summary>
    Task<float> GroundSpeedAsync(CancellationToken ct) => Task.FromResult(CityTravelPlanner.WalkSpeed);

    /// <summary>Trips can be made at all (the navigation plugin answers).</summary>
    Task<bool> IsUsableAsync(CancellationToken ct) => Task.FromResult(true);
}

/// <summary>Answers game windows while a step runs (the dialogue part implements it).</summary>
public interface IQuestWindows
{
    /// <summary>The step whose windows are answered; null = answer nothing.</summary>
    void SetStep(QuestStepContext? context);

    /// <summary>True while a window of the step is open or being answered.</summary>
    Task<bool> IsBusyAsync(CancellationToken ct);

    /// <summary>Why the last window was not answered, or null.</summary>
    string? LastRefusal { get; }
}

/// <summary>One step being run.</summary>
public sealed record QuestStepContext
{
    public required QuestElementId Quest { get; init; }

    public required string QuestName { get; init; }

    public required byte Sequence { get; init; }

    public required int StepIndex { get; init; }

    public required QuestStep Step { get; init; }

    /// <summary>All steps of the sequence (dialogue choices of later steps count too).</summary>
    public required IReadOnlyList<QuestStep> SequenceSteps { get; init; }

    public bool IsLastStep => StepIndex >= SequenceSteps.Count - 1;

    public required IQuestGame Game { get; init; }

    public required IQuestTravel Travel { get; init; }

    public required IQuestWindows Windows { get; init; }

    public required IQuestWork Work { get; init; }

    public required IQuestNameResolver Names { get; init; }

    public required QuestEngineOptions Options { get; init; }

    public required Action<string> Report { get; init; }

    /// <summary>Delay used by all waits, so tests run without real time.</summary>
    public required Func<TimeSpan, CancellationToken, Task> Delay { get; init; }

    public required Func<DateTimeOffset> Now { get; init; }
}

public sealed record QuestEngineOptions
{
    public uint CombatJob { get; init; }

    public uint CraftingJob { get; init; }

    public uint GatheringJob { get; init; }

    public bool NeverFly { get; init; }

    public bool UseAetheryteTickets { get; init; }

    public bool SkipCutscenes { get; init; } = true;

    /// <summary>Leaves out aether current steps.</summary>
    public bool SkipAetherCurrents { get; init; }

    /// <summary>Leaves out the hard mode primal quests of A Realm Reborn.</summary>
    public bool SkipHardModePrimals { get; init; }

    /// <summary>Uses reward items (mounts, minions, coffers …) when a quest is accepted or handed in.</summary>
    public bool UseRewardItems { get; init; }

    /// <summary>1 twin adder / 2 maelstrom order follows the game's GrandCompany rows; 0 = ask the player.</summary>
    public byte GrandCompany { get; init; }

    /// <summary>Name for the company chocobo (quests 700 to 702); null = the player types it.</summary>
    public string? ChocoboName { get; init; }

    /// <summary>Who plays solo duties.</summary>
    public QuestSoloDutyPlugin SoloDutyPlugin { get; init; }

    /// <summary>Makes the sniping minigame of a step succeed by a hook; off = the player plays it.</summary>
    public bool AutoSnipe { get; init; }
}

/// <summary>A handler that leaves something running for later parts of the step.</summary>
public interface IQuestStepCleanup
{
    /// <summary>Called whenever the parts of a step it handles ended, however they did. Safe to call when nothing runs.</summary>
    Task StepEndedAsync();
}

/// <summary>Runs one kind of work of a step; the step runner calls the handlers in their order.</summary>
public interface IQuestStepHandler
{
    /// <summary>Position in the fixed order of a step's parts.</summary>
    int Order { get; }

    bool Handles(QuestStepContext context);

    Task<QuestStepResult> RunAsync(QuestStepContext context, CancellationToken ct);
}
