using System.Numerics;
using Ruri.Cosmic.Config;
using Ruri.Cosmic.Data;
using Ruri.Cosmic.Logic;
using Ruri.Cosmic.Runtime;

namespace Ruri.Tests;

/// <summary>Builders shared by the cosmic exploration tests.</summary>
internal static class CosmicTestData
{
    public const ushort Sinus = 1237;
    public const ushort Phaenna = 1291;
    public const ushort Oizys = 1310;

    public static MissionInfo Mission(
        ushort id,
        byte[] jobs,
        byte rank = 1,
        MissionTraits traits = MissionTraits.None,
        ushort territory = Sinus,
        uint bronze = 0,
        IReadOnlyList<CraftRecipeInfo>? products = null,
        IReadOnlyList<CraftRecipeInfo>? preCrafts = null,
        IReadOnlyList<ItemAmount>? gatherMinimums = null,
        IReadOnlyList<ResearchReward>? research = null,
        ushort previous = 0,
        ushort sortKey = 0,
        uint marker = 0)
        => new()
        {
            Id = id,
            Name = $"M{id}",
            TerritoryId = territory,
            Jobs = jobs,
            Rank = rank,
            Traits = traits,
            BronzeScore = bronze,
            Products = products ?? [],
            PreCrafts = preCrafts ?? [],
            GatherMinimums = gatherMinimums ?? [],
            Research = research ?? [],
            PreviousMissionId = previous,
            SortKey = sortKey,
            GatherMarkerId = marker,
        };

    public static CraftRecipeInfo Recipe(uint recipeId, uint itemId, int required, params ItemAmount[] ingredients)
        => new(recipeId, itemId, required, false, false, ingredients, 1000, 80, 5000, 100);

    public static Func<uint, int> Held(params (uint Item, int Count)[] items)
    {
        var d = items.ToDictionary(i => i.Item, i => i.Count);
        return id => d.TryGetValue(id, out var c) ? c : 0;
    }

    public static SelectionInput Input(
        MissionCatalog catalog,
        CosmicConfiguration cfg,
        RunMode mode = RunMode.Standard,
        byte job = CosmicJobs.Carpenter,
        int level = 100,
        Func<ushort, CompletionState>? completion = null,
        ResearchInfo? research = null,
        bool collectablesUnlocked = true,
        bool hasCosmodrome = false,
        Func<byte, int>? jobLevel = null,
        ushort territory = Sinus)
        => new()
        {
            Mode = mode,
            SelectedJob = job,
            Config = cfg,
            Catalog = catalog,
            TerritoryId = territory,
            JobLevel = jobLevel ?? (_ => level),
            Completion = completion ?? (_ => CompletionState.None),
            Research = research,
            CollectablesUnlocked = collectablesUnlocked,
            HasCosmodrome = hasCosmodrome,
        };

    public static CosmicConfiguration ConfigWith(IEnumerable<MissionInfo> missions, params ushort[] enabled)
    {
        var cfg = new CosmicConfiguration();
        foreach (var m in missions)
            cfg.Missions[m.Id] = new MissionSettings { Enabled = enabled.Contains(m.Id) };
        return cfg;
    }

    public static MissionBoards Boards(IEnumerable<ushort>? basic = null, IEnumerable<ushort>? provisional = null, IEnumerable<ushort>? critical = null, IEnumerable<ushort>? master = null)
        => new(basic ?? [], provisional ?? [], critical ?? [], master ?? []);
}

internal sealed class FakeCosmicClock : ICosmicClock
{
    public DateTime UtcNow { get; set; } = new(2026, 10, 20, 12, 0, 0, DateTimeKind.Utc);
    public long Frame { get; set; }

    public void Advance(TimeSpan by, int frames = 1)
    {
        UtcNow += by;
        Frame += frames;
    }
}

internal sealed class FakeCosmicLog : ICosmicLog
{
    public List<string> Infos { get; } = [];
    public List<string> Warnings { get; } = [];
    public List<string> Errors { get; } = [];
    public void Info(string message) => Infos.Add(message);
    public void Warn(string message) => Warnings.Add(message);
    public void Error(string message) => Errors.Add(message);
}

/// <summary>Minimal game fake: every read returns a safe default, commands are counted.</summary>
internal sealed class FakeCosmicGame : ICosmicGame
{
    public bool PlayerAvailable { get; set; } = true;
    public bool LoggedIn { get; set; } = true;
    public uint TerritoryId { get; set; } = CosmicTestData.Sinus;
    public Vector3 Position { get; set; }
    public float Rotation { get; set; }
    public byte JobId { get; set; } = CosmicJobs.Carpenter;
    public Dictionary<byte, int> Levels { get; } = [];
    public int JobLevel(byte job) => Levels.TryGetValue(job, out var l) ? l : 100;
    public int Gp { get; set; }
    public int MaxGp { get; set; }
    public ulong ContentId { get; set; } = 1;
    public string CharacterName { get; set; } = "Tester";
    public HashSet<uint> Statuses { get; } = [];
    public bool HasStatus(uint statusId) => Statuses.Contains(statusId);
    public HashSet<CosmicCondition> Conditions { get; } = [];
    public bool Condition(CosmicCondition condition) => Conditions.Contains(condition);
    public bool IsBusy { get; set; }
    public bool ScreenReady { get; set; } = true;
    public bool IsMoving { get; set; }
    public bool RemoveStatus(uint statusId) => Statuses.Remove(statusId);

    public bool WksLoaded { get; set; } = true;
    public ushort CurrentMissionId { get; set; }
    public uint CurrentScore { get; set; }
    public MissionRank CurrentRank { get; set; }
    public bool MissionTimedOut { get; set; }
    public uint CurrentBait { get; set; }
    public Dictionary<ushort, CompletionState> CompletionStates { get; } = [];
    public CompletionState Completion(ushort missionId) => CompletionStates.TryGetValue(missionId, out var c) ? c : CompletionState.None;
    public int? ClassScore(byte job) => 1000;
    public int? Mastery(byte job) => 0;
    public ResearchInfo? ResearchState { get; set; }
    public ResearchInfo Research(byte job) => ResearchState ?? ResearchInfo.Empty(job);
    public byte AnnounceState { get; set; }
    public (uint Row, uint SubRow) AnnounceInfo { get; set; }
    public bool IsAethernetUnlocked(uint wksAetheryteRow) => false;
    public int? HudCosmocredits { get; set; }
    public int DutyActionCharges { get; set; }
    public uint DutyActionId(int slot) => 0;

    public bool MissionAgentActive { get; set; }

    // Board window: what each tab offers, the tab index shown, and how long after a tab switch the
    // rows of the previous tab stay on screen. Read through the production tracker.
    public const string BoardAddon = "WKSMission";
    private readonly BoardTabTracker _tabs = new();
    private IReadOnlyList<ushort> _staleRows = [];
    private DateTime _rowsSwitchAt = DateTime.MinValue;
    public Dictionary<int, ushort[]> BoardTabs { get; } = [];

    /// <summary>Tabs whose button does nothing.</summary>
    public HashSet<int> DeadBoardTabs { get; } = [];
    public int BoardTab { get; set; }
    public TimeSpan StaleRowsFor { get; set; }
    public bool BoardAvailable { get; set; }
    public byte BoardJob { get; set; }
    public List<(byte Job, byte Tab)> SetBoardJobCalls { get; } = [];
    private DateTime GameNow => Now?.Invoke() ?? DateTime.MinValue;
    private long BoardMs => GameNow.Ticks / TimeSpan.TicksPerMillisecond;

    private IReadOnlyList<ushort> BoardRows
        => !AddonReady(BoardAddon) ? []
            : GameNow < _rowsSwitchAt ? _staleRows
            : BoardTabs.TryGetValue(BoardTab, out var rows) ? rows : [];

    public void ShowBoardTab(int tab)
    {
        if (tab == BoardTab || DeadBoardTabs.Contains(tab))
            return;
        _staleRows = BoardRows;
        _rowsSwitchAt = GameNow + StaleRowsFor;
        BoardTab = tab;
    }

    private void ObserveBoard()
        => _tabs.Observe(BoardMs, new BoardContext(AddonReady(BoardAddon), JobId, BoardJob, TerritoryId, CurrentMissionId),
            MissionBoardTab(), BoardRows.Count, BoardRows.ToArray());

    public MissionBoards ReadBoards(bool includeMaster)
    {
        ObserveBoard();
        IReadOnlyList<ushort> List(int tab) => _tabs.List(tab, BoardMs, 30_000);
        return new MissionBoards(List(0), List(1), List(2), includeMaster ? List(3) : []);
    }

    public bool SetBoardJob(byte job, byte tab)
    {
        if (!BoardAvailable)
            return false;
        SetBoardJobCalls.Add((job, tab));
        BoardJob = job;
        ShowBoardTab(tab);
        return true;
    }

    public int ClearBoardsCalls { get; private set; }
    public void ClearBoards()
    {
        ClearBoardsCalls++;
        _tabs.Clear();
    }

    public int InitiateCalls { get; private set; }
    public List<ushort> Initiated { get; } = [];

    /// <summary>InitiateMission takes the mission at once.</summary>
    public bool AcceptMissions { get; set; }
    public bool InitiateMission(ushort missionId)
    {
        InitiateCalls++;
        Initiated.Add(missionId);
        if (AcceptMissions)
            CurrentMissionId = missionId;
        return AcceptMissions;
    }

    public List<DateTime> ReportCalls { get; } = [];
    public List<DateTime> AbandonCalls { get; } = [];
    public Func<DateTime>? Now { get; set; }

    public bool ReportMission()
    {
        ReportCalls.Add(Now?.Invoke() ?? DateTime.MinValue);
        return true;
    }

    public bool AbandonMission()
    {
        AbandonCalls.Add(Now?.Invoke() ?? DateTime.MinValue);
        return true;
    }

    public IReadOnlyList<VisibleMission> VisibleMissions() => [];
    public int MissionBoardTab() => AddonReady(BoardAddon) ? BoardTab : -1;
    public long BoardTabAgeMs(int tab)
    {
        ObserveBoard();
        return _tabs.AgeMs(tab, BoardMs);
    }

    public HashSet<string> ReadyAddons { get; } = [];
    public bool AddonReady(string name) => ReadyAddons.Contains(name);
    public bool Callback(string addon, bool updateState, params object[] values) => false;
    public List<(string Addon, uint Node)> Clicks { get; } = [];
    public bool ClickButton(string addon, uint nodeId)
    {
        Clicks.Add((addon, nodeId));
        if (addon == BoardAddon && nodeId is >= 17 and <= 20)
            ShowBoardTab((int)nodeId - 17);
        return true;
    }

    public bool ButtonEnabled(string addon, uint nodeId) => false;
    public int? ReadAddonInt(string addon, int index) => null;
    public Dictionary<(string Addon, int Index), string> AddonStrings { get; } = [];
    public string? ReadAddonString(string addon, int index) => AddonStrings.GetValueOrDefault((addon, index));
    public bool AdvanceTalk() => false;
    public List<bool> YesnoAnswers { get; } = [];
    public bool SelectYesno(bool yes)
    {
        YesnoAnswers.Add(yes);
        OnYesno?.Invoke();
        return true;
    }

    public Action? OnYesno { get; set; }
    public bool GearsetPromptHandled { get; set; }
    public int QuitSynthesisCalls { get; private set; }
    public Action? OnQuitSynthesis { get; set; }
    public bool QuitSynthesis()
    {
        QuitSynthesisCalls++;
        OnQuitSynthesis?.Invoke();
        return true;
    }

    public bool SelectMenuEntry(string addon, int index) => false;
    public bool SelectMenuEntryByText(string addon, Func<string, bool> match) => false;
    public (int Row, int Price)? ShopCurrencyRow(uint itemId) => null;
    public IReadOnlyList<ExchangeEntry> ExchangeEntries() => [];
    public IReadOnlyList<WheelPrize> LotteryPrizes(int wheel) => [];

    public bool UseAction(uint actionId) => false;
    public bool UseGeneralAction(uint id) => false;
    public bool UseItem(uint itemId, bool hq) => false;
    public bool CastReady { get; set; }
    public bool IsActionReady(uint actionId) => actionId == Ruri.Fishing.FishingActions.Cast && CastReady;
    public bool IsGeneralActionReady(uint id) => false;
    public bool IsItemReady(uint itemId, bool hq) => false;
    public (int Level, int Cost) ActionInfo(uint actionId) => (1, 0);
    public bool UseMount(uint mountId) => false;
    /// <summary>EquipJob changes the job at once.</summary>
    public bool EquipWorks { get; set; }
    public int EquipCalls { get; private set; }
    public bool EquipJob(byte job, out string detail)
    {
        EquipCalls++;
        detail = string.Empty;
        if (EquipWorks)
            JobId = job;
        return EquipWorks;
    }

    public bool IsUnlocked(UnlockKind kind) => true;

    public Dictionary<uint, int> Items { get; } = [];
    public int ItemCount(uint itemId) => Items.TryGetValue(itemId, out var c) ? c : 0;
    public int ItemCount(uint itemId, bool hq) => ItemCount(itemId);
    public int FreeBagSlots { get; set; } = 100;
    public int LowestGearCondition(bool includeArmoury) => 100;
    public bool SpiritbondReady { get; set; }
    public bool ConsolidateStacks(IReadOnlyList<uint> itemIds) => false;
    public bool UseInventoryItem(uint itemId) => false;

    public IReadOnlyList<CosmicObject> Objects(ObjectKindFilter kind) => [];
    public bool Interact(ulong objectId) => false;
    public CosmicObject? FindNearest(IReadOnlyCollection<uint> baseIds, ObjectKindFilter kind) => null;

    public NodeState? Node { get; set; }
    public NodeState? ReadNode() => Node;
    public Dictionary<uint, int> MissionCounts { get; } = [];
    public int? MissionProductCount(uint itemId) => MissionCounts.TryGetValue(itemId, out var n) ? n : null;
    public HashSet<uint> Reducible { get; } = [];
    public bool HasReductionItem(uint itemId) => Reducible.Contains(itemId);
    public bool ReduceMissionItem(uint itemId) => Reducible.Remove(itemId);
    public GatherPlanner.CollectableState? ReadCollectable() => null;
    public uint CollectableItemId { get; set; }
    public bool GatherSlot(int index) => false;
    public bool CanCast() => false;
    public bool FindCastableHeading(out float heading)
    {
        heading = 0;
        return false;
    }

    public bool FaceHeading(float heading) => false;

    public uint CurrentWeatherId { get; set; }
    public uint WeatherAt(uint territoryId, int periodOffset) => 0;
    public bool OpenMap(uint territoryId) => false;
    public IReadOnlyList<MapMarkerInfo> EventMarkers() => [];
    public bool ShowMissionCircle(MissionInfo mission, bool critical) => false;

    public List<string> Printed { get; } = [];
    public List<string> Errors { get; } = [];
    public void Print(string message) => Printed.Add(message);
    public void PrintError(string message) => Errors.Add(message);
    public List<string> Commands { get; } = [];
    public bool ExecuteCommand(string command)
    {
        Commands.Add(command);
        return true;
    }

    public bool IsPluginLoaded(string internalName) => false;
}

internal sealed class FakeCosmicNavigation : ICosmicNavigation
{
    public bool IsAvailable { get; set; } = true;
    public bool IsReady { get; set; } = true;
    public float BuildProgress => 1;
    public bool IsRunning { get; set; }
    public int StopCalls { get; private set; }
    public bool MoveTo(Vector3 destination) => false;
    public bool AllowMovement { get; set; }
    public bool MoveCloseTo(Vector3 destination, float range) => IsRunning = AllowMovement;
    public void Stop()
    {
        StopCalls++;
        IsRunning = false;
    }

    public void SetTolerance(float tolerance) { }
    public Vector3? NearestPoint(Vector3 position, float horizontal, float vertical) => null;
    public float? PathLength(Vector3 from, Vector3 to) => -1;
}

internal sealed class FakeCosmicCrafter : ICosmicCrafter
{
    public string? UnavailableReason { get; set; }
    public bool IsBusy { get; set; }
    public string? LastError { get; set; }
    public bool StartSucceeds { get; set; }
    public List<CraftRequest> Requests { get; } = [];
    public Action<CraftRequest>? OnStart { get; set; }

    /// <summary>When <see cref="StartSucceeds"/> the fake "craft" completes instantly (never busy).</summary>
    public bool TryStart(CraftRequest request, out string detail)
    {
        detail = StartSucceeds ? "ok" : "fake";
        if (StartSucceeds)
        {
            Requests.Add(request);
            OnStart?.Invoke(request);
        }

        return StartSucceeds;
    }

    public void Stop() => IsBusy = false;
}

internal sealed class FakeCosmicFisher : ICosmicFisher
{
    public string? UnavailableReason { get; set; }
    public bool IsRunning { get; set; }
    public string Status => "idle";
    public int Starts { get; private set; }
    public string? Fault { get; set; }
    public bool TryStart(MissionInfo mission, uint baitId, bool collectable, out string detail)
    {
        Starts++;
        detail = "fake";
        return IsRunning = true;
    }

    public void Stop() => IsRunning = false;
    public bool ChangeBait(uint baitId) => false;
}
