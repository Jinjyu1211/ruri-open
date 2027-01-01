using System.Numerics;
using Ruri.Cosmic.Data;
using Ruri.Cosmic.Logic;

namespace Ruri.Cosmic.Runtime;

public enum CosmicCondition : byte
{
    Crafting,
    PreparingToCraft,
    ExecutingCraftingAction,
    Gathering,
    ExecutingGatheringAction,
    Fishing,
    Mounted,
    Jumping,
    OccupiedInQuestEvent,
    OccupiedInEvent,
    Occupied39,
    NormalConditions,
    Cosmoliner,
    Casting,
}

public enum ObjectKindFilter : byte
{
    GatheringPoint,
    EventObject,
    EventNpc,
    Any,
}

public readonly record struct CosmicObject(ulong ObjectId, uint BaseId, Vector3 Position, bool Targetable);

public readonly record struct VisibleMission(ushort Id, string Name);

public readonly record struct ExchangeEntry(int Row, uint ItemId, int Quantity, uint CostItemId, int CostAmount);

public readonly record struct MapMarkerInfo(uint IconId, Vector3 Position);

public enum CosmicConsumableKind : byte
{
    /// <summary>ItemUICategory 46（食品）。</summary>
    Food,
    /// <summary>ItemUICategory 44（药品）。</summary>
    Medicine,
    /// <summary>其他使用后获得状态效果的手册/指南类物品（ItemAction.Data[0] 指向有名 Status 行）。</summary>
    Manual,
}

/// <summary>One consumable variant the player holds in the main bags (NQ and HQ are separate entries).</summary>
public sealed record CosmicBagConsumable(uint ItemId, bool IsHq, CosmicConsumableKind Kind, string Name, int Count);

/// <summary>
/// Every observation and command the cosmic engine needs from the client. The production
/// implementation reads FFXIVClientStructs/Dalamud on the framework thread; tests use a fake.
/// All reads fail closed (null/false/0) instead of throwing.
/// </summary>
public interface ICosmicGame
{
    // Player
    bool PlayerAvailable { get; }

    /// <summary>A character is logged in (also during loading screens).</summary>
    bool LoggedIn { get; }
    uint TerritoryId { get; }
    Vector3 Position { get; }
    float Rotation { get; }
    byte JobId { get; }
    int JobLevel(byte job);
    int Gp { get; }
    int MaxGp { get; }
    ulong ContentId { get; }
    string CharacterName { get; }
    bool HasStatus(uint statusId);
    bool Condition(CosmicCondition condition);
    /// <summary>Player cannot act (casting, occupied, loading, cutscene...).</summary>
    bool IsBusy { get; }
    /// <summary>Screen ready: not between areas or in a cutscene.</summary>
    bool ScreenReady { get; }
    bool IsMoving { get; }
    bool RemoveStatus(uint statusId);

    // Cosmic exploration state
    bool WksLoaded { get; }
    ushort CurrentMissionId { get; }
    uint CurrentScore { get; }
    MissionRank CurrentRank { get; }
    bool MissionTimedOut { get; }
    uint CurrentBait { get; }
    CompletionState Completion(ushort missionId);
    int? ClassScore(byte job);
    int? Mastery(byte job);
    ResearchInfo Research(byte job);
    byte AnnounceState { get; }
    /// <summary>WKSEmergencyInfo row/subrow of the current red alert announcement (0/0 when none).</summary>
    (uint Row, uint SubRow) AnnounceInfo { get; }
    bool IsAethernetUnlocked(uint wksAetheryteRow);
    int? HudCosmocredits { get; }
    int DutyActionCharges { get; }
    uint DutyActionId(int slot);

    // Mission board / missions
    bool MissionAgentActive { get; }
    MissionBoards ReadBoards(bool includeMaster);
    bool SetBoardJob(byte job, byte tab);
    /// <summary>Job the mission board is set to (0 when unknown).</summary>
    byte BoardJob { get; }
    /// <summary>Forgets every list read off the board window.</summary>
    void ClearBoards();
    bool InitiateMission(ushort missionId);
    bool ReportMission();
    bool AbandonMission();
    IReadOnlyList<VisibleMission> VisibleMissions();
    int MissionBoardTab();
    /// <summary>
    /// Milliseconds since the board window last showed a settled list of this tab (0 basic,
    /// 1 provisional, 2 critical, 3 master); long.MaxValue when it has none.
    /// </summary>
    long BoardTabAgeMs(int tab);

    // Addons
    bool AddonReady(string name);
    bool Callback(string addon, bool updateState, params object[] values);
    bool ClickButton(string addon, uint nodeId);
    bool ButtonEnabled(string addon, uint nodeId);
    int? ReadAddonInt(string addon, int index);
    string? ReadAddonString(string addon, int index);
    bool AdvanceTalk();
    bool SelectYesno(bool yes);

    /// <summary>The plugin-wide handler answers the gear set replacement prompt right now.</summary>
    bool GearsetPromptHandled { get; }

    /// <summary>Presses 作业中止 on the synthesis window (the game asks for confirmation).</summary>
    bool QuitSynthesis();
    bool SelectMenuEntry(string addon, int index);
    bool SelectMenuEntryByText(string addon, Func<string, bool> match);
    /// <summary>Row and unit price of an item in the open ShopExchangeCurrency list, or null.</summary>
    (int Row, int Price)? ShopCurrencyRow(uint itemId);
    /// <summary>Entries of the open ShopExchangeItem list.</summary>
    IReadOnlyList<ExchangeEntry> ExchangeEntries();
    /// <summary>Prizes on the lottery wheels (0 = left, 1 = right).</summary>
    IReadOnlyList<Logic.WheelPrize> LotteryPrizes(int wheel);

    // Actions
    bool UseAction(uint actionId);
    bool UseGeneralAction(uint id);
    bool UseItem(uint itemId, bool hq);
    bool IsActionReady(uint actionId);
    bool IsGeneralActionReady(uint id);
    bool IsItemReady(uint itemId, bool hq);
    (int Level, int Cost) ActionInfo(uint actionId);
    bool UseMount(uint mountId);
    bool EquipJob(byte job, out string detail);
    bool IsUnlocked(UnlockKind kind);

    // Inventory
    int ItemCount(uint itemId);
    int ItemCount(uint itemId, bool hq);
    int? MissionProductCount(uint itemId) => null;
    bool HasReductionItem(uint itemId) => false;
    bool ReduceMissionItem(uint itemId) => false;
    int FreeBagSlots { get; }
    int LowestGearCondition(bool includeArmoury);
    bool SpiritbondReady { get; }
    bool ConsolidateStacks(IReadOnlyList<uint> itemIds);
    bool UseInventoryItem(uint itemId);

    /// <summary>Food/medicine variants held in the main bags, food first (for the craft-profile pickers).</summary>
    IReadOnlyList<CosmicBagConsumable> ListHeldConsumables() => [];

    // World objects
    IReadOnlyList<CosmicObject> Objects(ObjectKindFilter kind);
    bool Interact(ulong objectId);
    CosmicObject? FindNearest(IReadOnlyCollection<uint> baseIds, ObjectKindFilter kind);

    // Gathering / fishing windows
    NodeState? ReadNode();
    GatherPlanner.CollectableState? ReadCollectable();
    uint CollectableItemId { get; }
    bool GatherSlot(int index);
    bool CanCast();
    bool FindCastableHeading(out float heading);
    bool FaceHeading(float heading);

    // Weather / map
    uint CurrentWeatherId { get; }
    uint WeatherAt(uint territoryId, int periodOffset);
    bool OpenMap(uint territoryId);
    IReadOnlyList<MapMarkerInfo> EventMarkers();
    bool ShowMissionCircle(MissionInfo mission, bool critical);

    // Chat / commands
    void Print(string message);
    void PrintError(string message);
    bool ExecuteCommand(string command);
    bool IsPluginLoaded(string internalName);
}

/// <summary>What the lists of the board window depend on; any change makes the recorded ones worthless.</summary>
internal readonly record struct BoardContext(bool WindowOpen, byte Job, byte BoardJob, uint TerritoryId, ushort MissionId);

/// <summary>
/// Lists read off the mission board window, one per tab. The window may switch its tab index before
/// its rows, so a list counts only after the same tab index and identical rows were seen for
/// <see cref="SettleMs"/>; an empty one needs <see cref="EmptySettleMs"/> and a window that has shown
/// rows since it was opened (so it is not still loading). Times are from a monotonic clock.
/// </summary>
internal sealed class BoardTabTracker
{
    public const int TabCount = 4;
    public const int SettleMs = 300;
    public const int EmptySettleMs = 600;

    /// <summary>After an unobserved stretch this long the window may have been closed and reopened.</summary>
    public const int MaxGapMs = 2_000;

    private readonly IReadOnlyList<ushort>?[] _lists = new IReadOnlyList<ushort>?[TabCount];
    private readonly long[] _seenAt = new long[TabCount];
    private BoardContext? _context;
    private long _observedAt;
    private int _tab = -1;
    private int _rowCount;
    private ushort[] _rows = [];
    private long _since;
    private bool _loaded;

    public void Clear()
    {
        Array.Clear(_lists);
        _tab = -1;
        _loaded = false;
    }

    /// <summary>One look at the window (the ids are copied). <paramref name="rowCount"/> includes group headers, <paramref name="ids"/> does not.</summary>
    public void Observe(long now, BoardContext context, int tab, int rowCount, IReadOnlyList<ushort> ids)
    {
        if (_context != context || now - _observedAt > MaxGapMs)
        {
            Clear();
            _context = context;
        }

        _observedAt = now;
        if (!context.WindowOpen || tab is < 0 or >= TabCount)
        {
            _tab = -1;
            return;
        }

        if (tab != _tab || rowCount != _rowCount || !SameRows(ids))
        {
            _tab = tab;
            _rowCount = rowCount;
            _rows = [.. ids];
            _since = now;
        }

        var empty = ids.Count == 0;
        _loaded |= !empty;
        if (!_loaded || now - _since < (empty ? EmptySettleMs : SettleMs))
            return;
        _lists[tab] = _rows;
        _seenAt[tab] = now;
    }

    /// <summary>The window is closed: nothing recorded counts any more (and nothing else needs reading).</summary>
    public void WindowClosed()
    {
        if (_context == null)
            return;
        _context = null;
        Clear();
    }

    private bool SameRows(IReadOnlyList<ushort> ids)
    {
        if (ids.Count != _rows.Length)
            return false;
        for (var i = 0; i < _rows.Length; i++)
            if (ids[i] != _rows[i])
                return false;
        return true;
    }

    public long AgeMs(int tab, long now)
        => tab is < 0 or >= TabCount || _lists[tab] == null ? long.MaxValue : now - _seenAt[tab];

    /// <summary>The recorded list when it is at most <paramref name="maxAgeMs"/> old, else empty.</summary>
    public IReadOnlyList<ushort> List(int tab, long now, long maxAgeMs)
        => AgeMs(tab, now) <= maxAgeMs ? _lists[tab]! : [];
}

public enum UnlockKind : byte
{
    Collectables,
    MateriaExtraction,
    Repair,
}

/// <summary>Navigation (vnavmesh). Never flies.</summary>
public interface ICosmicNavigation
{
    bool IsAvailable { get; }
    bool IsReady { get; }
    float BuildProgress { get; }
    bool IsRunning { get; }
    bool MoveTo(Vector3 destination);
    bool MoveCloseTo(Vector3 destination, float range);
    void Stop();
    void SetTolerance(float tolerance);
    Vector3? NearestPoint(Vector3 position, float horizontal, float vertical);
    /// <summary>Starts or polls a path-length query. Null while pending; negative when no path.</summary>
    float? PathLength(Vector3 from, Vector3 to);
}

/// <summary>
/// One cosmic craft order. <see cref="TemporaryActionId"/> is the mission's temporary crafting action
/// (奇迹之材 41269 / 宇宙稳手 46843); the executor spends at most <see cref="TemporaryActionMaxUses"/>
/// charges (-1 = all) and not before step <see cref="MaterialMiracleMinStep"/> (-1 = from the first step).
/// </summary>
public sealed record CraftRequest(uint RecipeId, uint ItemId, int Count, bool Collectable, bool IsExpert, Config.CraftProfile Profile, int TemporaryActionMaxUses, int MaterialMiracleMinStep, uint TemporaryActionId = 0)
{
    /// <summary>Qualities to aim for, best first; the first one the preflight proves is used. Empty = completion only.</summary>
    public IReadOnlyList<int> QualityTargets { get; init; } = [];
}

/// <summary>A recipe whose reachable quality the selection wants to know (<see cref="ICosmicCrafter.RequestProofs"/>).</summary>
public sealed record CraftProofRequest(uint RecipeId, uint ItemId, IReadOnlyList<int> QualityTargets);

/// <summary>Bridge to ruri's own crafting solver (WKS recipe notebook).</summary>
public interface ICosmicCrafter
{
    string? UnavailableReason { get; }
    bool IsBusy { get; }
    string? LastError { get; }
    bool TryStart(CraftRequest request, out string detail);
    void Stop();

    /// <summary>Evaluates the recipes with the current stats in the background, in the given order; known ones are skipped.</summary>
    void RequestProofs(IReadOnlyList<CraftProofRequest> requests) { }

    /// <summary>Highest target proven for a recipe with the stats of the last <see cref="RequestProofs"/> (0 = completion only, -1 = not even that); null = unknown.</summary>
    int? ProvenQuality(uint recipeId) => null;
}

/// <summary>Bridge to ruri's built-in fisher (fishes where the player stands).</summary>
public interface ICosmicFisher
{
    string? UnavailableReason { get; }
    bool IsRunning { get; }
    string Status { get; }
    string? Fault { get; }
    bool TryStart(MissionInfo mission, uint baitId, bool collectable, out string detail);
    void Stop();
    bool ChangeBait(uint baitId);
}
