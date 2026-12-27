using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Quests;
using Ruri.Quests.Combat;
using Ruri.Quests.Dialogue;
using Ruri.Quests.Engine;
using Ruri.Quests.Logic;
using Ruri.Quests.Model;
using Ruri.Quests.Steps.Interactions;
using Xunit;

namespace Ruri.Tests;

/// <summary>Game, plugins and clock of one quest step.</summary>
internal sealed class QuestStepFake : IQuestGame, IQuestTravel, IQuestWindows, IQuestWork, IQuestNameResolver, IQuestInteractionGame, IQuestFight,
    IQuestDuty, IQuestSoloDuty, IQuestTextSource, IQuestNextSink, IQuestNotifier, IQuestCombatGame, IQuestSnipe
{
    public static readonly QuestElementId Quest = QuestElementId.Quest(4601);

    /// <summary>The rows ruri ships.</summary>
    private static readonly QuestNameTable Data = QuestNameTable.Load();

    private static readonly DateTimeOffset Start = new(2026, 11, 24, 0, 0, 0, TimeSpan.Zero);
    private readonly List<(DateTimeOffset At, Action Event)> _events = [];
    private readonly Dictionary<uint, QuestObject> _objects = [];
    private DateTimeOffset _now = Start;

    public double Seconds => (_now - Start).TotalSeconds;

    public QuestPlayerState State { get; set; }

    public Vector3 Position { get; set; }

    public uint Territory { get; set; } = 100;

    public uint Job { get; set; } = 19;

    public int Level { get; set; } = 100;

    public uint AcceptedJob { get; set; }

    public byte Sequence { get; set; } = 1;

    public byte[] Variables { get; set; } = new byte[6];

    public IReadOnlyList<QuestStep> Others { get; init; } = [];

    public QuestInteractionSettings Settings { get; init; } = new();

    public IReadOnlyList<uint>? AcceptJobs { get; init; }

    public Dictionary<uint, int> Stock { get; } = [];

    public Dictionary<string, uint> Names { get; } = [];

    public Dictionary<string, string> Texts { get; } = [];

    public HashSet<uint> Attuned { get; } = [];

    public HashSet<uint> Currents { get; } = [];

    public HashSet<uint> TaxiStands { get; } = [];

    public HashSet<uint> Statuses { get; } = [];

    public HashSet<uint> Worn { get; } = [];

    public HashSet<QuestSoloDutyCondition> SoloConditions { get; } = [];

    public List<uint> Interacted { get; } = [];

    public List<(uint Id, bool General)> Actions { get; } = [];

    public List<(uint Emote, uint? Target)> Emotes { get; } = [];

    public List<string> Said { get; } = [];

    public List<(uint Target, Vector3? Ground)> UsedItems { get; } = [];

    public List<(uint Npc, uint Item, int Count)> Bought { get; } = [];

    public List<uint> OpenedFinder { get; } = [];

    public List<QuestSoloDutyAi> Ais { get; } = [];

    public List<QuestElementId> Next { get; } = [];

    public List<string> Notified { get; } = [];

    public bool AutoSnipe { get; init; }

    /// <summary>The client allows the sniping hook.</summary>
    public bool CanSnipe { get; init; }

    public bool SnipeArmed { get; private set; }

    public QuestActionProgress Progress { get; set; }

    public uint Adjusted { get; set; }

    public bool StatusStays { get; set; }

    public bool GearStuck { get; set; }

    public bool CanRegister { get; set; }

    public string? BuyRefusal { get; set; }

    public string? FightRefusal { get; set; }

    public int Jumps { get; private set; }

    public int Dives { get; private set; }

    public int Directs { get; private set; }

    public int Aethernets { get; private set; }

    public int Recommended { get; private set; }

    public int SavedSets { get; private set; }

    public int FoughtOff { get; private set; }

    public int Fights { get; private set; }

    public int PartyLeaves { get; private set; }

    public int DutyStops { get; private set; }

    public bool AiOff { get; private set; }

    public uint? Target { get; private set; }

    public QuestDutyInfo? Duty { get; set; }

    public QuestDutyInfo? SoloDuty { get; set; }

    public QuestDutyMode? DutyMode { get; private set; }

    public bool CanRunDuty { get; set; }

    public bool DutyRunning { get; set; }

    public bool SoloAvailable { get; set; }

    /// <summary>Solo duties the plugin was told to wait for.</summary>
    public List<uint> SoloArmed { get; } = [];

    public bool PlaysWholeDuty { get; set; }

    public int SoloPauses { get; private set; }

    public Func<QuestSoloDutyPulse> SoloPulse { get; set; } = static () => default;

    public uint CurrentDuty { get; set; }

    public int ItemLevel { get; set; }

    public Func<uint, bool> OnInteract { get; set; } = static _ => true;

    public Func<uint, bool> OnAction { get; set; } = static _ => true;

    public Func<bool> OnUseItem { get; set; } = static () => true;

    public Action OnDirect { get; set; } = static () => { };

    public Action OnJump { get; set; } = static () => { };

    public Action OnDive { get; set; } = static () => { };

    public Action OnStartDuty { get; set; } = static () => { };

    public Action<uint> OnTeleport { get; set; } = static _ => { };

    public Action<uint> OnEquip { get; set; } = static _ => { };

    public string? LastRefusal { get; set; }

    public void After(double seconds, Action action) => _events.Add((_now + TimeSpan.FromSeconds(seconds), action));

    public void Add(uint id, QuestObjectKind kind = QuestObjectKind.Npc, bool targetable = true, uint icon = 0, Vector3 position = default) =>
        _objects[id] = new QuestObject(id, id, kind, position, 0.5f, targetable, icon, "x");

    public void Talk()
    {
        State |= QuestPlayerState.Occupied;
        After(2, () => State &= ~QuestPlayerState.Occupied);
    }

    public void TalkOnInteract() => OnInteract = _ =>
    {
        Talk();
        return true;
    };

    public IReadOnlyList<IQuestStepHandler> Handlers() => QuestInteractionHandlers.Create(new QuestInteractionServices
    {
        Game = this,
        CombatGame = this,
        Fight = this,
        Duties = this,
        SoloDuty = this,
        Texts = this,
        Next = this,
        Notifier = this,
        Snipe = this,
        Settings = () => Settings,
    });

    public QuestStepContext Context(QuestStep step) => new()
    {
        Quest = Quest,
        QuestName = "测试任务",
        Sequence = 1,
        StepIndex = 0,
        Step = step,
        SequenceSteps = [step, .. Others],
        Game = this,
        Travel = this,
        Windows = this,
        Work = this,
        Names = this,
        Options = new QuestEngineOptions { AutoSnipe = AutoSnipe },
        Report = Reports.Add,
        Delay = DelayAsync,
        Now = () => _now,
    };

    /// <summary>Runs the step's handlers in order, as the runner does.</summary>
    public async Task<QuestStepResult> RunAsync(QuestStep step, IReadOnlyList<IQuestStepHandler>? handlers = null)
    {
        var context = Context(step);
        foreach (var handler in handlers ?? Handlers())
        {
            if (!handler.Handles(context))
                continue;
            var result = await handler.RunAsync(context, CancellationToken.None);
            if (result.Outcome is not QuestStepOutcome.Done)
                return result;
        }

        return QuestStepResult.Done;
    }

    public List<string> Reports { get; } = [];

    public Task DelayAsync(TimeSpan time, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _now += time;
        Assert.True(Seconds < 6 * 3600, "endless");
        foreach (var due in _events.Where(entry => entry.At <= _now).OrderBy(static entry => entry.At).ToArray())
        {
            _events.Remove(due);
            due.Event();
        }

        return Task.CompletedTask;
    }

    // Game

    public Task<QuestPlayerState> StateAsync(CancellationToken ct) => Task.FromResult(State);

    public Task<Vector3?> PositionAsync(CancellationToken ct) => Task.FromResult<Vector3?>(Position);

    public Task<uint> TerritoryAsync(CancellationToken ct) => Task.FromResult(Territory);

    public Task<(uint ClassJob, int Level)> JobAsync(CancellationToken ct) => Task.FromResult((Job, Level));

    public Task<QuestProgress> ProgressAsync(QuestElementId quest, CancellationToken ct) =>
        Task.FromResult(new QuestProgress(true, false, Sequence, Variables, AcceptedJob));

    public Task<QuestWorld> WorldAsync(QuestElementId quest, IReadOnlyCollection<uint> itemIds, IReadOnlyCollection<uint> objectIds, CancellationToken ct) =>
        Task.FromResult(new QuestWorld());

    public Task<QuestItemStock> ItemStockAsync(uint itemId, CancellationToken ct) => Task.FromResult(new QuestItemStock(Stock.GetValueOrDefault(itemId)));

    public Task<QuestObject?> FindObjectAsync(uint baseId, CancellationToken ct) => Task.FromResult(_objects.GetValueOrDefault(baseId));

    public Task<IReadOnlyList<QuestObject>> ObjectsAsync(float range, CancellationToken ct) => Task.FromResult<IReadOnlyList<QuestObject>>([.. _objects.Values]);

    public Task<bool> InteractAsync(QuestObject target, CancellationToken ct)
    {
        Interacted.Add(target.BaseId);
        return Task.FromResult(OnInteract(target.BaseId));
    }

    public Task<bool> SetTargetAsync(QuestObject? target, CancellationToken ct)
    {
        Target = target?.BaseId;
        return Task.FromResult(true);
    }

    public Task<bool> UseItemAsync(uint itemId, QuestObject? target, Vector3? ground, CancellationToken ct)
    {
        UsedItems.Add((target?.BaseId ?? 0, ground));
        return Task.FromResult(OnUseItem());
    }

    public Task<bool> UseActionAsync(uint actionId, bool generalAction, QuestObject? target, Vector3? ground, CancellationToken ct)
    {
        Actions.Add((actionId, generalAction));
        return Task.FromResult(OnAction(actionId));
    }

    public Task<bool> HasStatusAsync(uint statusId, CancellationToken ct) => Task.FromResult(Statuses.Contains(statusId));

    public Task<bool> RemoveStatusAsync(uint statusId, CancellationToken ct) => Task.FromResult(!StatusStays && Statuses.Remove(statusId));

    public Task<bool> EmoteAsync(uint emoteId, QuestObject? target, CancellationToken ct)
    {
        Emotes.Add((emoteId, target?.BaseId));
        return Task.FromResult(true);
    }

    public Task<bool> SayAsync(string message, CancellationToken ct)
    {
        Said.Add(message);
        return Task.FromResult(true);
    }

    public Task<bool> TeleportAsync(uint aetheryteId, CancellationToken ct)
    {
        OnTeleport(aetheryteId);
        return Task.FromResult(true);
    }

    public Task<bool> AethernetAsync(uint fromShard, uint toShard, CancellationToken ct)
    {
        Aethernets++;
        return Task.FromResult(true);
    }

    public Task<IReadOnlyDictionary<uint, Vector3>> AetherytePositionsAsync(uint territory, CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<uint, Vector3>>(new Dictionary<uint, Vector3>());

    public Task<bool> IsAetheryteAttunedAsync(uint aetheryteId, CancellationToken ct) => Task.FromResult(Attuned.Contains(aetheryteId));

    public Task<bool> IsAetherCurrentUnlockedAsync(uint aetherCurrentId, CancellationToken ct) => Task.FromResult(Currents.Contains(aetherCurrentId));

    public Task<uint> MainAetheryteAsync(uint territory, CancellationToken ct) => Task.FromResult(0u);

    public Task<bool> SwitchJobAsync(uint classJob, CancellationToken ct)
    {
        Job = classJob;
        return Task.FromResult(true);
    }

    public Task<IReadOnlyList<uint>?> AcceptJobsAsync(QuestElementId quest, CancellationToken ct) => Task.FromResult(AcceptJobs);

    public Task<bool> EquipItemAsync(uint itemId, CancellationToken ct)
    {
        OnEquip(itemId);
        return Task.FromResult(!GearStuck && Worn.Add(itemId));
    }

    public Task<bool> EquipRecommendedAsync(CancellationToken ct)
    {
        Recommended++;
        return Task.FromResult(true);
    }

    public Task<bool> SaveGearsetAsync(bool createNew, CancellationToken ct)
    {
        SavedSets++;
        return Task.FromResult(true);
    }

    public Task<bool> JumpAsync(CancellationToken ct)
    {
        Jumps++;
        OnJump();
        return Task.FromResult(true);
    }

    public Task<bool> MountAsync(bool mount, CancellationToken ct)
    {
        State = mount ? State | QuestPlayerState.Mounted : State & ~QuestPlayerState.Mounted;
        return Task.FromResult(true);
    }

    public Task<bool> AcceptReviveAsync(CancellationToken ct) => Task.FromResult(false);

    public Task<string?> WhyNotAcceptableAsync(QuestElementId quest, CancellationToken ct) => Task.FromResult<string?>(null);

    public Task<string> QuestNameAsync(QuestElementId quest, CancellationToken ct) => Task.FromResult("测试任务");

    public Task<QuestActionProgress> ActionProgressAsync(CancellationToken ct) => Task.FromResult(Progress);

    public Task<uint> AdjustedActionAsync(uint actionId, CancellationToken ct) => Task.FromResult(Adjusted);

    public Task<bool> DiveAsync(CancellationToken ct)
    {
        Dives++;
        OnDive();
        return Task.FromResult(true);
    }

    public Task<bool> IsEquippedAsync(uint itemId, CancellationToken ct) => Task.FromResult(Worn.Contains(itemId));

    public Task<bool> UnequipItemAsync(uint itemId, CancellationToken ct) => Task.FromResult(Worn.Remove(itemId));

    public Task<bool> IsTaxiStandUnlockedAsync(uint taxiStandId, CancellationToken ct) => Task.FromResult(TaxiStands.Contains(taxiStandId));

    public Task<bool> CanRegisterAetheryteAsync(uint aetheryteId, CancellationToken ct) => Task.FromResult(CanRegister);

    // Travel, windows, work

    public Task<string?> MoveToAsync(QuestStep step, Vector3 position, uint? target, float stopDistance, bool fly, CancellationToken ct)
    {
        Position = position;
        return Task.FromResult<string?>(null);
    }

    public Task<string?> DirectAsync(IReadOnlyList<Vector3> waypoints, bool fly, float stopDistance, CancellationToken ct)
    {
        Directs++;
        OnDirect();
        return Task.FromResult<string?>(null);
    }

    public Task<bool> LandAsync(CancellationToken ct) => Task.FromResult(true);

    public Task StopAsync() => Task.CompletedTask;

    Task IQuestDuty.StopAsync()
    {
        DutyStops++;
        DutyRunning = false;
        return Task.CompletedTask;
    }

    public void SetStep(QuestStepContext? context)
    {
    }

    public Task<bool> IsBusyAsync(CancellationToken ct) => Task.FromResult(false);

    public Task<string?> CraftAsync(uint itemId, int count, bool highQuality, CancellationToken ct) => throw new NotSupportedException();

    public Task<string?> GatherAsync(QuestGatherItem item, QuestGatheringPoint? point, uint classJob, CancellationToken ct) => throw new NotSupportedException();

    public Task<string?> FishAsync(QuestGatherItem item, CancellationToken ct) => throw new NotSupportedException();

    public Task<string?> BuyAsync(uint shopNpc, uint itemId, int count, QuestPurchaseMenu? menu, CancellationToken ct)
    {
        Bought.Add((shopNpc, itemId, count));
        return Task.FromResult(BuyRefusal);
    }

    public Task<string?> FightAsync(QuestStepContext context, CancellationToken ct) => throw new NotSupportedException();

    // Names and texts

    public uint? Aetheryte(string name) => Find(name);

    public uint? AethernetShard(string name) => Find(name);

    public uint? AethernetTerritory(string name) => null;

    public IReadOnlyList<uint> ClassJobs(string name) => [];

    public uint? Emote(string name) => Find(name);

    public uint? Action(string name) => Find(name) ?? Data.Action(name);

    public uint? Status(string name) => Find(name) ?? Data.Status(name);

    private uint? Find(string name) => Names.TryGetValue(name, out var row) ? row : null;

    public string? QuestSheet(QuestElementId quest) => "quest/046/x";

    public string? QuestName(QuestElementId quest) => null;

    public QuestGameText? Key(string sheet, string key) => Texts.TryGetValue(key, out var text) ? QuestGameText.Plain(text) : null;

    public QuestGameText? Row(string sheet, uint rowId) => null;

    public IReadOnlyList<QuestGameText> KeysContaining(string sheet, string keyPart) => [];

    public IReadOnlyList<QuestWarpText> WarpsTo(uint territory) => [];

    public string? TerritoryName(uint territory) => null;

    public void SetNext(QuestElementId current, QuestElementId next) => Next.Add(next);

    public void NeedsPlayer(string text) => Notified.Add(text);

    public Task<IDisposable?> ArmAsync(CancellationToken ct)
    {
        SnipeArmed = CanSnipe;
        return Task.FromResult<IDisposable?>(CanSnipe ? new Disarm(this) : null);
    }

    private sealed class Disarm(QuestStepFake fake) : IDisposable
    {
        public void Dispose() => fake.SnipeArmed = false;
    }

    // Fights

    public Task<string?> WhyNotAsync(CancellationToken ct) => Task.FromResult(FightRefusal);

    public Task<QuestStepResult> FightStepAsync(QuestStepContext context, CancellationToken ct)
    {
        Fights++;
        return Task.FromResult(QuestStepResult.Done);
    }

    public Task<QuestStepResult> FightOffAsync(QuestStepContext context, CancellationToken ct)
    {
        FoughtOff++;
        State &= ~QuestPlayerState.InCombat;
        return Task.FromResult(QuestStepResult.Done);
    }

    public Task<QuestCombatView?> ViewAsync(CancellationToken ct) => Task.FromResult<QuestCombatView?>(new QuestCombatView { Position = Position });

    Task<bool> IQuestCombatGame.SetTargetAsync(ulong? unitId, CancellationToken ct) => throw new NotSupportedException();

    public Task<bool> HasLineOfSightAsync(ulong unitId, CancellationToken ct) => throw new NotSupportedException();

    public Task<bool> UseItemOnTargetAsync(uint itemId, CancellationToken ct) => throw new NotSupportedException();

    public Task<bool> StartMoveAsync(Vector3 position, float stopDistance, bool findPath, CancellationToken ct) => throw new NotSupportedException();

    public Task<bool> IsMovingAsync(CancellationToken ct) => throw new NotSupportedException();

    public Task StopMoveAsync() => throw new NotSupportedException();

    public Task<bool> AttackAsync(CancellationToken ct) => throw new NotSupportedException();

    public Task<bool> LevelSyncAsync(CancellationToken ct) => throw new NotSupportedException();

    // Duties

    public Task<QuestDutyInfo?> FindAsync(uint dutyId, CancellationToken ct) => Task.FromResult(Duty);

    public Task<QuestDutyInfo?> FindSoloAsync(QuestElementId quest, int index, CancellationToken ct) => Task.FromResult(SoloDuty);

    public Task<uint> CurrentAsync(CancellationToken ct) => Task.FromResult(CurrentDuty);

    public Task<int> PlayerItemLevelAsync(CancellationToken ct) => Task.FromResult(ItemLevel);

    public Task<bool> CanRunAsync(QuestDutyInfo duty, CancellationToken ct) => Task.FromResult(CanRunDuty);

    public Task<string?> StartAsync(QuestDutyInfo duty, QuestDutyMode mode, CancellationToken ct)
    {
        DutyMode = mode;
        OnStartDuty();
        return Task.FromResult<string?>(null);
    }

    public Task<bool> IsRunningAsync(CancellationToken ct) => Task.FromResult(DutyRunning);

    public Task<bool> OpenFinderAsync(uint dutyId, CancellationToken ct)
    {
        OpenedFinder.Add(dutyId);
        return Task.FromResult(true);
    }

    public Task<string?> WhyNotAsync(QuestSoloDutyRequest request, CancellationToken ct) =>
        Task.FromResult(SoloAvailable ? null : $"请自己打单人任务「{request.Duty.Name}」");

    public Task<string?> ArmAsync(QuestSoloDutyRequest request, CancellationToken ct)
    {
        if (!SoloArmed.Contains(request.Duty.Id))
            SoloArmed.Add(request.Duty.Id);
        return Task.FromResult<string?>(null);
    }

    public Task<string?> EnableAsync(QuestSoloDutyAi mode, CancellationToken ct)
    {
        Ais.Add(mode);
        return Task.FromResult<string?>(null);
    }

    public Task<QuestSoloDutyPulse> KeepAsync(bool busy, CancellationToken ct) => Task.FromResult(SoloPulse());

    public Task PauseAsync()
    {
        SoloPauses++;
        return Task.CompletedTask;
    }

    public Task DisableAsync()
    {
        AiOff = true;
        SoloArmed.Clear();
        return Task.CompletedTask;
    }

    public Task<bool> HasConditionAsync(QuestSoloDutyCondition condition, CancellationToken ct) => Task.FromResult(SoloConditions.Contains(condition));

    public Task<bool> LeavePartyAsync(CancellationToken ct)
    {
        PartyLeaves++;
        return Task.FromResult(true);
    }

    public Task<bool> CommenceAsync(CancellationToken ct) => Task.FromResult(false);
}
