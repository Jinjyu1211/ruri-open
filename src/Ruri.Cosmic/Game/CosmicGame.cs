using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.Config;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.Game.WKS;
using FFXIVClientStructs.FFXIV.Client.System.String;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;
using FFXIVClientStructs.FFXIV.Component.GUI;
using FFXIVClientStructs.Interop;
using FFXIVClientStructs.STD;
using InteropGenerator.Runtime;
using Lumina.Excel.Sheets;
using Ruri.Cosmic.Data;
using Ruri.Cosmic.Logic;
using Ruri.Cosmic.Runtime;
using Ruri.Gathering.Game;
using ActionRow = Lumina.Excel.Sheets.Action;
using GameObjectStruct = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using MissionRank = Ruri.Cosmic.Logic.MissionRank;
using MissionInfo = Ruri.Cosmic.Data.MissionInfo;
using MapMarkerInfo = Ruri.Cosmic.Runtime.MapMarkerInfo;

namespace Ruri.Cosmic.Game;

/// <summary>
/// Production <see cref="ICosmicGame"/>: reads FFXIVClientStructs (WKSManager, AgentWKSMission,
/// research module, addons) and sends inputs. Framework thread only. Every read fails closed.
/// Offsets/indices follow the CS build bundled with Dalamud CN; addon AtkValue indices are from
/// the spec and Pending Manual Validation.
/// </summary>
public sealed unsafe class CosmicGame : ICosmicGame
{
    private const int HasSavedTabOffset = 0x35;
    private const int AethernetUnlockOffset = 0xECC;

    private readonly IClientState _clientState;
    private readonly IObjectTable _objects;
    private readonly ICondition _condition;
    private readonly IGameGui _gameGui;
    private readonly IChatGui _chat;
    private readonly IDalamudPluginInterface _pi;
    private readonly IGameConfig? _gameConfig;
    private readonly GameClient _client;
    private readonly Dictionary<uint, (int Level, int Cost)> _actionInfo = [];
    private readonly uint[] _masteryItems = new uint[CosmicJobs.Count];
    private readonly uint _collectUnlockLink;
    private readonly uint _materiaUnlockLink;
    private readonly uint _repairUnlockLink;
    private readonly IDataManager _data;
    private DateTime _lastResearchError = DateTime.MinValue;
    private readonly Action<string>? _logError;

    public CosmicGame(
        IClientState clientState,
        IObjectTable objects,
        ICondition condition,
        IGameGui gameGui,
        ITargetManager targets,
        IChatGui chat,
        IDataManager data,
        IDalamudPluginInterface pi,
        IGameConfig? gameConfig,
        Action<string>? logError = null)
    {
        _clientState = clientState;
        _objects = objects;
        _condition = condition;
        _gameGui = gameGui;
        _chat = chat;
        _pi = pi;
        _gameConfig = gameConfig;
        _data = data;
        _logError = logError;
        _client = new GameClient(clientState, objects, condition, gameGui, targets);

        foreach (var row in data.GetExcelSheet<WKSScoreList>())
            if (row.RowId < CosmicJobs.Count)
                _masteryItems[row.RowId] = row.Unknown5;
        var generalActions = data.GetExcelSheet<GeneralAction>();
        _materiaUnlockLink = generalActions.GetRowOrDefault(14)?.UnlockLink ?? 0;
        _repairUnlockLink = generalActions.GetRowOrDefault(6)?.UnlockLink ?? 0;
        _collectUnlockLink = data.GetExcelSheet<ActionRow>().GetRowOrDefault(240)?.UnlockLink.RowId ?? 0;
    }

    // ------------------------------------------------------------------ player

    public bool PlayerAvailable => _objects.LocalPlayer != null;
    public bool LoggedIn => _clientState.IsLoggedIn;
    public uint TerritoryId => _clientState.TerritoryType;
    public Vector3 Position => _client.Position;
    public float Rotation => _objects.LocalPlayer?.Rotation ?? 0;
    public byte JobId => (byte)_client.JobId;
    public int Gp => _client.CurrentGp;
    public int MaxGp => _client.MaxGp;
    public ulong ContentId => PlayerState.Instance() == null ? 0 : PlayerState.Instance()->ContentId;
    public string CharacterName => _client.CharacterName;

    public int JobLevel(byte job)
    {
        var ps = PlayerState.Instance();
        if (ps == null)
            return 0;
        var row = _data.GetExcelSheet<ClassJob>().GetRowOrDefault(job);
        if (row is not { } cj || cj.ExpArrayIndex < 0)
            return 0;
        return ps->ClassJobLevels[cj.ExpArrayIndex];
    }

    public bool HasStatus(uint statusId) => _client.HasStatus(statusId);

    public bool Condition(CosmicCondition c) => c switch
    {
        CosmicCondition.Crafting => _condition[ConditionFlag.Crafting],
        CosmicCondition.PreparingToCraft => _condition[ConditionFlag.PreparingToCraft],
        CosmicCondition.ExecutingCraftingAction => _condition[ConditionFlag.ExecutingCraftingAction],
        CosmicCondition.Gathering => _condition[ConditionFlag.Gathering],
        CosmicCondition.ExecutingGatheringAction => _condition[ConditionFlag.ExecutingGatheringAction],
        CosmicCondition.Fishing => _condition[ConditionFlag.Fishing],
        CosmicCondition.Mounted => _condition[ConditionFlag.Mounted],
        CosmicCondition.Jumping => _condition[ConditionFlag.Jumping] || _condition[ConditionFlag.Jumping61],
        CosmicCondition.OccupiedInQuestEvent => _condition[ConditionFlag.OccupiedInQuestEvent],
        CosmicCondition.OccupiedInEvent => _condition[ConditionFlag.OccupiedInEvent],
        CosmicCondition.Occupied39 => _condition[ConditionFlag.Occupied39],
        CosmicCondition.NormalConditions => _condition[ConditionFlag.NormalConditions],
        CosmicCondition.Cosmoliner => _condition[(ConditionFlag)101],
        CosmicCondition.Casting => _condition[ConditionFlag.Casting] || _condition[ConditionFlag.Casting87],
        _ => false,
    };

    public bool IsBusy => !_client.CanAct;

    public bool ScreenReady
        => PlayerAvailable
           && !_condition[ConditionFlag.BetweenAreas]
           && !_condition[ConditionFlag.BetweenAreas51]
           && !_condition[ConditionFlag.OccupiedInCutSceneEvent]
           && !_condition[ConditionFlag.WatchingCutscene]
           && !_condition[ConditionFlag.WatchingCutscene78];

    public bool IsMoving
    {
        get
        {
            var map = AgentMap.Instance();
            return map != null && map->IsPlayerMoving;
        }
    }

    public bool RemoveStatus(uint statusId) => StatusManager.ExecuteStatusOff(statusId, 0xE0000000);

    // ------------------------------------------------------------------ WKS state

    private static WKSManager* Wks
    {
        get
        {
            try
            {
                return WKSManager.Instance();
            }
            catch
            {
                return null;
            }
        }
    }

    public bool WksLoaded => Wks != null;

    public ushort CurrentMissionId
    {
        get
        {
            var w = Wks;
            return w == null ? (ushort)0 : w->State.CurrentMission.MissionUnitRowId;
        }
    }

    public uint CurrentScore
    {
        get
        {
            var w = Wks;
            return w == null ? 0u : w->State.CurrentMission.ScoreUInt;
        }
    }

    public MissionRank CurrentRank
    {
        get
        {
            var w = Wks;
            return w == null ? MissionRank.None : (MissionRank)(ushort)w->State.CurrentMission.Rank;
        }
    }

    public bool MissionTimedOut
    {
        get
        {
            var director = UIState.Instance()->MassivePcContentTodo.Director;
            if (director == null)
                return false;
            var todos = director->MassivePcContentTodos;
            if (todos.Length < 2)
                return false;
            ref var set = ref todos[1];
            if (set.LongCount <= 1)
                return false;
            var todo = set[1];
            if (!todo.Enabled)
                return false;
            return todo.EndTimestamp - FFXIVClientStructs.FFXIV.Client.System.Framework.Framework.GetServerTime() <= 0;
        }
    }

    public uint CurrentBait
    {
        get
        {
            var w = Wks;
            return w == null ? 0u : w->State.FishingBait;
        }
    }

    public CompletionState Completion(ushort missionId)
    {
        var w = Wks;
        if (w == null)
            return CompletionState.None;
        if (w->IsMissionGolded(missionId))
            return CompletionState.Gold;
        return w->IsMissionCompleted(missionId) ? CompletionState.Completed : CompletionState.None;
    }

    public int? ClassScore(byte job)
    {
        var w = Wks;
        if (w == null || !CosmicJobs.IsCosmicJob(job))
            return null;
        return w->State.Scores[CosmicJobs.Index(job)];
    }

    public int? Mastery(byte job)
    {
        if (!CosmicJobs.IsCosmicJob(job))
            return null;
        var item = _masteryItems[CosmicJobs.Index(job)];
        return item == 0 ? null : ItemCount(item);
    }

    public ResearchInfo Research(byte job)
    {
        var w = Wks;
        if (w == null || !CosmicJobs.IsCosmicJob(job) || w->ResearchModule == null || !w->ResearchModule->IsLoaded)
        {
            if (DateTime.UtcNow - _lastResearchError > TimeSpan.FromSeconds(3))
            {
                _lastResearchError = DateTime.UtcNow;
                if (w != null && CosmicJobs.IsCosmicJob(job))
                    _logError?.Invoke("研究模块未加载，暂时读不到研究进度。");
            }

            return ResearchInfo.Empty(job);
        }

        var r = w->ResearchModule;
        var toolClass = (byte)(job - 7);
        var stage = r->CurrentStages[CosmicJobs.Index(job)];
        var cap = MoonRegistry.StageCap(TerritoryId);
        var types = new List<ResearchXp>();
        for (byte type = 1; type <= MoonRegistry.MaxResearchTypes; type++)
        {
            if (!r->IsTypeAvailable(toolClass, type))
                break;
            types.Add(new ResearchXp(type, r->GetCurrentAnalysis(toolClass, type), r->GetNeededAnalysis(toolClass, type), r->GetMaxAnalysis(toolClass, type)));
        }

        return new ResearchInfo(job, stage, ResearchInfo.CapNextStage(stage, cap), types);
    }

    public byte AnnounceState
    {
        get
        {
            var agent = AgentWKSAnnounce.Instance();
            return agent == null || agent->Data == null ? (byte)0 : agent->Data->State;
        }
    }

    public (uint Row, uint SubRow) AnnounceInfo
    {
        get
        {
            var agent = AgentWKSAnnounce.Instance();
            return agent == null || agent->Data == null ? (0u, 0u) : (agent->Data->EmergencyInfoRowId, agent->Data->EmergencyInfoSubRowId);
        }
    }

    public bool IsAethernetUnlocked(uint wksAetheryteRow)
    {
        var w = Wks;
        if (w == null || wksAetheryteRow == 0 || wksAetheryteRow > 32)
            return false;
        var bits = *(uint*)((byte*)w + AethernetUnlockOffset);
        return (bits & (1u << (int)(wksAetheryteRow - 1))) != 0;
    }

    public int? HudCosmocredits
    {
        get
        {
            var agent = AgentWKSHud.Instance();
            return agent == null || agent->Info == null ? null : agent->Info->CosmoCredits;
        }
    }

    public int DutyActionCharges
    {
        get
        {
            var m = DutyActionManager.GetInstanceIfReady();
            if (m == null)
                return 0;
            return m->CurCharges[0] + m->CurCharges[1];
        }
    }

    public uint DutyActionId(int slot)
    {
        var m = DutyActionManager.GetInstanceIfReady();
        if (m == null || slot < 0 || slot >= m->NumValidSlots)
            return 0;
        return m->ActionId[slot];
    }

    // ------------------------------------------------------------------ mission board

    public bool MissionAgentActive
    {
        get
        {
            var agent = AgentWKSMission.Instance();
            return agent != null && agent->IsAgentActive();
        }
    }

    /// <summary>How long a tab's list read off the board window stays usable.</summary>
    public const int BoardTabFreshMs = 30_000;

    private readonly BoardTabTracker _tabs = new();

    /// <summary>
    /// The boards as last seen in the board window, one list per tab (0 basic, 1 provisional,
    /// 2 critical), see <see cref="BoardTabTracker"/>. The agent list calls are not used: on the CN client they crashed the game
    /// (2026-11-23: GetProvisionalMissions repeatedly, then GetCriticalMissions the moment a
    /// red alert began), so every list comes from what the window itself shows.
    /// </summary>
    public MissionBoards ReadBoards(bool includeMaster)
    {
        ObserveBoardTab();
        var now = Environment.TickCount64;
        IReadOnlyList<ushort> Fresh(int tab) => _tabs.List(tab, now, BoardTabFreshMs);
        // Master missions (奥克塞西亚): the fourth tab, read the same way (no agent call).
        return new MissionBoards(Fresh(0), Fresh(1), Fresh(2), includeMaster ? Fresh(3) : []);
    }

    /// <summary>Milliseconds since the board window last showed a settled list of tab <paramref name="tab"/> (long.MaxValue when never).</summary>
    public long BoardTabAgeMs(int tab)
    {
        ObserveBoardTab();
        return _tabs.AgeMs(tab, Environment.TickCount64);
    }

    public void ClearBoards() => _tabs.Clear();

    private readonly List<ushort> _boardIds = [];
    private long _boardObservedAt = -1;

    /// <summary>Feeds the tracker with the tab and rows the board window is showing right now (the reads of one frame look once).</summary>
    private void ObserveBoardTab()
    {
        var addon = Ready("WKSMission");
        if (addon == null)
        {
            _tabs.WindowClosed();
            return;
        }

        var now = Environment.TickCount64;
        if (now == _boardObservedAt)
            return;
        _boardObservedAt = now;
        var context = new BoardContext(true, JobId, BoardJob, TerritoryId, CurrentMissionId);
        // A tab index that cannot be read is no tab (the window is still filling), not the basic tab.
        var tab = GameClient.ReadUInt(addon, 27) is { } t and < BoardTabTracker.TabCount ? (int)t : -1;
        var rows = (int)(GameClient.ReadUInt(addon, 33) ?? 0);
        _boardIds.Clear();
        for (var i = 0; i < rows && i < MaxBoardRows; i++)
        {
            if (BoardRowId(addon, i) is var id and > 0)
                _boardIds.Add(id);
        }

        _tabs.Observe(now, context, tab, rows, _boardIds);
    }

    public byte BoardJob
    {
        get
        {
            var agent = AgentWKSMission.Instance();
            return agent == null || agent->Data == null || agent->Data->SelectedJobIndex >= 12
                ? (byte)0
                : (byte)agent->JobIndexToClassJobId(agent->Data->SelectedJobIndex);
        }
    }

    public bool SetBoardJob(byte job, byte tab)
    {
        var agent = AgentWKSMission.Instance();
        if (agent == null || agent->Data == null)
            return false;
        byte index = 0;
        for (byte i = 0; i < 12; i++)
        {
            if (agent->JobIndexToClassJobId(i) == job)
            {
                index = i;
                break;
            }
        }

        agent->SelectedTab = tab;
        agent->Data->SelectedJobIndex = index;
        agent->Data->UpdateFlags = 1;
        *((byte*)agent + HasSavedTabOffset) = 0;
        return true;
    }

    public bool InitiateMission(ushort missionId)
    {
        var w = Wks;
        if (w == null || w->MissionModule == null)
            return false;
        w->MissionModule->InitiateMission(missionId);
        return true;
    }

    public bool ReportMission()
    {
        var w = Wks;
        if (w == null || w->MissionModule == null)
            return false;
        w->MissionModule->ReportMission();
        return true;
    }

    public bool AbandonMission()
    {
        var w = Wks;
        if (w == null || w->MissionModule == null)
            return false;
        w->MissionModule->AbandonMission();
        return true;
    }

    public IReadOnlyList<VisibleMission> VisibleMissions()
    {
        var addon = Ready("WKSMission");
        if (addon == null)
            return [];
        var list = new List<VisibleMission>();
        var count = (int)(GameClient.ReadUInt(addon, 33) ?? 0);
        for (var i = 0; i < count && i < MaxBoardRows; i++)
        {
            if (BoardRowId(addon, i) is var id and > 0)
                list.Add(new VisibleMission(id, ReadString(addon, 802 + 2 * i) ?? string.Empty));
        }

        return list;
    }

    private const int MaxBoardRows = 64;

    /// <summary>Mission id of a board row; 0 for group headers and rows without a name.</summary>
    private static ushort BoardRowId(AtkUnitBase* addon, int row)
    {
        var name = 802 + 2 * row;
        return name < addon->AtkValuesCount && IsString(addon->AtkValues[name].Type)
               && GameClient.ReadUInt(addon, 36 + 6 * row) is { } id and <= ushort.MaxValue
            ? (ushort)id
            : (ushort)0;
    }

    private static bool IsString(AtkValueType type) => type is AtkValueType.String or AtkValueType.ManagedString or AtkValueType.ConstString;

    public int MissionBoardTab()
    {
        var addon = Ready("WKSMission");
        return addon == null ? -1 : (int)(GameClient.ReadUInt(addon, 27) ?? 0);
    }

    // ------------------------------------------------------------------ addons

    private AtkUnitBase* Ready(string name)
    {
        var addon = (AtkUnitBase*)(nint)_gameGui.GetAddonByName(name, 1);
        return addon != null && addon->IsVisible && addon->IsReady ? addon : null;
    }

    public bool AddonReady(string name) => Ready(name) != null;

    public bool Callback(string addonName, bool updateState, params object[] values)
    {
        var addon = Ready(addonName);
        if (addon == null)
            return false;
        var atk = stackalloc AtkValue[values.Length];
        for (var i = 0; i < values.Length; i++)
        {
            atk[i] = default;
            switch (values[i])
            {
                case int v:
                    atk[i].Type = AtkValueType.Int;
                    atk[i].Int = v;
                    break;
                case uint u:
                    atk[i].Type = AtkValueType.UInt;
                    atk[i].UInt = u;
                    break;
                case bool b:
                    atk[i].Type = AtkValueType.Bool;
                    atk[i].Byte = (byte)(b ? 1 : 0);
                    break;
                case string s:
                    atk[i].SetManagedString(s);
                    break;
                default:
                    atk[i].Type = AtkValueType.Int;
                    atk[i].Int = Convert.ToInt32(values[i]);
                    break;
            }
        }

        addon->FireCallback((uint)values.Length, atk, updateState);
        return true;
    }

    public bool ClickButton(string addonName, uint nodeId)
    {
        var addon = Ready(addonName);
        if (addon == null)
            return false;
        var button = addon->GetComponentButtonById(nodeId);
        if (button == null || !button->IsEnabled)
            return false;
        var owner = button->AtkComponentBase.OwnerNode;
        if (owner == null || !owner->AtkResNode.IsVisible())
            return false;
        var evt = owner->AtkResNode.AtkEventManager.Event;
        if (evt == null)
            return false;
        var data = default(AtkEventData);
        addon->ReceiveEvent(evt->State.EventType, (int)evt->Param, evt, &data);
        return true;
    }

    public bool ButtonEnabled(string addonName, uint nodeId)
    {
        var addon = Ready(addonName);
        if (addon == null)
            return false;
        var button = addon->GetComponentButtonById(nodeId);
        return button != null && button->IsEnabled && button->AtkComponentBase.OwnerNode != null
               && button->AtkComponentBase.OwnerNode->AtkResNode.IsVisible();
    }

    public int? ReadAddonInt(string addonName, int index)
    {
        var addon = Ready(addonName);
        return addon == null ? null : (int?)GameClient.ReadUInt(addon, index);
    }

    public string? ReadAddonString(string addonName, int index)
    {
        var addon = Ready(addonName);
        return addon == null ? null : ReadString(addon, index);
    }

    private static string? ReadString(AtkUnitBase* addon, int index)
    {
        if (addon == null || index < 0 || index >= addon->AtkValuesCount)
            return null;
        var v = addon->AtkValues[index];
        return IsString(v.Type) ? v.GetValueAsString() : null;
    }

    public bool AdvanceTalk() => _client.DismissTalk();

    public bool SelectYesno(bool yes) => Callback("SelectYesno", true, yes ? 0 : 1);

    public bool GearsetPromptHandled => Ruri.Core.Automation.GearsetReplacePrompt.IsArmed;

    /// <summary>ui/uld/Synthesis.uld of the CN client (read 2026-11-23): the button labelled Addon 212 作业中止.</summary>
    private const uint SynthesisQuitButton = 40;

    public bool QuitSynthesis()
    {
        var addon = Ready("Synthesis");
        var button = addon == null ? null : addon->GetComponentButtonById(SynthesisQuitButton);
        return button != null && button->ButtonTextNode != null
               && button->ButtonTextNode->NodeText.ToString().Contains("中止", StringComparison.Ordinal)
               && ClickButton("Synthesis", SynthesisQuitButton);
    }

    public bool SelectMenuEntry(string addonName, int index) => Callback(addonName, true, index);

    public bool SelectMenuEntryByText(string addonName, Func<string, bool> match)
    {
        var addon = Ready(addonName);
        if (addon == null)
            return false;
        CStringPointer* names;
        int count;
        if (addonName == "SelectString")
        {
            var s = (AddonSelectString*)addon;
            names = s->PopupMenu.PopupMenu.EntryNames;
            count = s->PopupMenu.PopupMenu.EntryCount;
        }
        else if (addonName == "SelectIconString")
        {
            var s = (AddonSelectIconString*)addon;
            names = s->PopupMenu.PopupMenu.EntryNames;
            count = s->PopupMenu.PopupMenu.EntryCount;
        }
        else
        {
            return false;
        }

        if (names == null)
            return false;
        for (var i = 0; i < count && i < 32; i++)
        {
            var text = names[i].ToString();
            if (!string.IsNullOrEmpty(text) && match(text))
                return Callback(addonName, true, i);
        }

        return false;
    }

    public (int Row, int Price)? ShopCurrencyRow(uint itemId)
    {
        // ShopExchangeCurrency lists item ids in a contiguous block of UInt values; the row is the
        // position inside that block and the price sits in the block that follows (Pending Manual Validation).
        var addon = Ready("ShopExchangeCurrency");
        if (addon == null || itemId == 0)
            return null;
        var count = addon->AtkValuesCount;
        for (var i = 0; i < count; i++)
        {
            if (GameClient.ReadUInt(addon, i) != itemId)
                continue;
            var start = i;
            while (start > 0 && GameClient.ReadUInt(addon, start - 1) is { } prev && prev > 1000 && prev < 100000)
                start--;
            var row = i - start;
            var len = i - start + 1;
            while (start + len < count && GameClient.ReadUInt(addon, start + len) is { } nxt && nxt > 1000 && nxt < 100000)
                len++;
            var price = (int)(GameClient.ReadUInt(addon, start + len + row) ?? 0);
            return (row, price);
        }

        return null;
    }

    public IReadOnlyList<ExchangeEntry> ExchangeEntries()
    {
        var addon = Ready("ShopExchangeItem");
        if (addon == null)
            return [];
        var count = (int)(GameClient.ReadUInt(addon, 3) ?? 0);
        var list = new List<ExchangeEntry>();
        for (var i = 0; i < count && i < 60; i++)
        {
            var item = GameClient.ReadUInt(addon, 1066 + i) ?? 0;
            var qty = (int)(GameClient.ReadUInt(addon, 700 + i) ?? 0);
            var row = (int)(GameClient.ReadUInt(addon, 1310 + i) ?? (uint)i);
            var costItem = GameClient.ReadUInt(addon, 3141 + i * 3) ?? 0;
            var costAmount = (int)(GameClient.ReadUInt(addon, 2775 + i * 3) ?? 0);
            list.Add(new ExchangeEntry(row, item, qty, costItem, costAmount));
        }

        return list;
    }

    public IReadOnlyList<WheelPrize> LotteryPrizes(int wheel)
    {
        var addon = Ready("WKSLottery");
        if (addon == null)
            return [];
        var baseId = wheel == 0 ? 89 : 138;
        var baseQty = wheel == 0 ? 92 : 141;
        var list = new List<WheelPrize>();
        for (var i = 0; i < 7; i++)
        {
            var item = GameClient.ReadUInt(addon, baseId + 7 * i) ?? 0;
            var qty = (int)(GameClient.ReadUInt(addon, baseQty + 7 * i) ?? 0);
            list.Add(new WheelPrize(item, qty));
        }

        return list;
    }

    // ------------------------------------------------------------------ actions

    public bool UseAction(uint actionId) => _client.UseAction(actionId);

    public bool UseGeneralAction(uint id)
    {
        var am = ActionManager.Instance();
        return am->GetActionStatus(ActionType.GeneralAction, id) == 0 && am->UseAction(ActionType.GeneralAction, id);
    }

    public bool UseItem(uint itemId, bool hq) => _client.UseItem(itemId, hq);

    public bool IsActionReady(uint actionId) => _client.IsActionReady(actionId);

    public bool IsGeneralActionReady(uint id) => ActionManager.Instance()->GetActionStatus(ActionType.GeneralAction, id) == 0;

    public bool IsItemReady(uint itemId, bool hq)
        => ActionManager.Instance()->GetActionStatus(ActionType.Item, hq ? itemId + 1_000_000 : itemId) == 0;

    public (int Level, int Cost) ActionInfo(uint actionId)
    {
        if (_actionInfo.TryGetValue(actionId, out var info))
            return info;
        var row = _data.GetExcelSheet<ActionRow>().GetRowOrDefault(actionId);
        info = row is { } r ? (r.ClassJobLevel, r.PrimaryCostValue) : (int.MaxValue, int.MaxValue);
        _actionInfo[actionId] = info;
        return info;
    }

    public bool UseMount(uint mountId) => _client.Mount(mountId);

    public bool EquipJob(byte job, out string detail) => _client.EquipGearset(job, null, out detail);

    public bool IsUnlocked(UnlockKind kind)
    {
        var ui = UIState.Instance();
        if (ui == null)
            return false;
        var link = kind switch
        {
            UnlockKind.Collectables => _collectUnlockLink,
            UnlockKind.MateriaExtraction => _materiaUnlockLink,
            _ => _repairUnlockLink,
        };
        return link == 0 || ui->IsUnlockLinkUnlockedOrQuestCompleted(link, 0, true);
    }

    // ------------------------------------------------------------------ inventory

    public int? MissionProductCount(uint itemId)
    {
        var director = UIState.Instance()->MassivePcContentTodo.Director;
        if (director == null || director->MassivePcContentTodos.Length < 2)
            return null;
        var name = _data.GetExcelSheet<Lumina.Excel.Sheets.Item>().GetRowOrDefault(itemId)?.Name.ToString();
        if (string.IsNullOrEmpty(name))
            return null;
        ref var todos = ref director->MassivePcContentTodos[1];
        for (var i = 0; i < todos.LongCount; i++)
        {
            var entry = todos[i];
            if (entry.Enabled && entry.NeededCount > 0 && entry.CurrentCount >= 0
                && entry.Text.ToString().Contains(name, StringComparison.Ordinal))
                return entry.CurrentCount;
        }
        return null;
    }

    public bool HasReductionItem(uint itemId) => FindReductionItem(itemId, false);
    public bool ReduceMissionItem(uint itemId) => FindReductionItem(itemId, true);

    private static bool FindReductionItem(uint itemId, bool reduce)
    {
        var inv = InventoryManager.Instance();
        if (inv == null || itemId == 0)
            return false;
        var agent = AgentPurify.Instance();
        if (reduce && (agent == null || !agent->IsAgentActive()))
            return false;
        foreach (var type in ReductionBags)
        {
            var bag = inv->GetInventoryContainer(type);
            if (bag == null || !bag->IsLoaded)
                continue;
            for (var i = 0; i < bag->Size; i++)
            {
                var item = bag->GetInventorySlot(i);
                if (item == null || item->ItemId != itemId || !item->IsCollectable())
                    continue;
                if (!reduce)
                    return true;
                for (var j = 0; j < agent->ReducibleItems.Count; j++)
                {
                    ref var row = ref agent->ReducibleItems[j];
                    if (row.Inventory != type || row.Slot != i)
                        continue;
                    agent->ReduceItem(item);
                    return true;
                }
            }
        }
        return false;
    }

    private static readonly InventoryType[] ReductionBags =
        [InventoryType.Inventory1, InventoryType.Inventory2, InventoryType.Inventory3,
         InventoryType.Inventory4, InventoryType.Cosmopouch1, InventoryType.Cosmopouch2];

    public int ItemCount(uint itemId)
    {
        if (itemId == 0)
            return 0;
        var inv = InventoryManager.Instance();
        var count = inv->GetInventoryItemCount(itemId, false, false, false, 0) + inv->GetInventoryItemCount(itemId, true, false, false, 0);
        count += PouchCount(itemId);
        return count;
    }

    public int ItemCount(uint itemId, bool hq)
    {
        if (itemId == 0)
            return 0;
        var inv = InventoryManager.Instance();
        var count = inv->GetInventoryItemCount(itemId, hq, false, false, (short)(hq ? 1 : 0));
        if (!hq)
            count += PouchCount(itemId);
        return count;
    }

    /// <summary>Mission items held in the cosmo pouch (InventoryType 5000/5001).</summary>
    private static readonly InventoryType[] PouchTypes = [InventoryType.Cosmopouch1, InventoryType.Cosmopouch2];

    private static readonly InventoryType[] MainBagTypes =
        [InventoryType.Inventory1, InventoryType.Inventory2, InventoryType.Inventory3, InventoryType.Inventory4];

    private const uint FoodUICategoryId = 46;
    private const uint MedicineUICategoryId = 44;

    /// <summary>
    /// Held consumable variants in the main bags: food (46), medicine (44), and manual/guide items
    /// (everything else whose ItemAction grants a named Status — the same rule CosmicHost uses to
    /// recognise the craft manuals). Food first, then medicine, then manuals, each by name.
    /// </summary>
    public IReadOnlyList<CosmicBagConsumable> ListHeldConsumables()
    {
        var inv = InventoryManager.Instance();
        var sheet = _data.GetExcelSheet<Item>();
        var statusSheet = _data.GetExcelSheet<Lumina.Excel.Sheets.Status>();
        if (inv == null || sheet == null || statusSheet == null)
            return [];

        var held = new Dictionary<(uint ItemId, bool IsHq), int>();
        foreach (var type in MainBagTypes)
        {
            var bag = inv->GetInventoryContainer(type);
            if (bag == null || !bag->IsLoaded)
                continue;
            for (var i = 0; i < bag->Size; i++)
            {
                var item = bag->GetInventorySlot(i);
                if (item == null || item->ItemId == 0 || item->Quantity <= 0)
                    continue;
                var key = (item->ItemId, item->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality));
                held[key] = held.GetValueOrDefault(key) + item->Quantity;
            }
        }

        var list = new List<(CosmicBagConsumable Entry, CosmicConsumableKind Kind)>(held.Count);
        foreach (var (key, count) in held)
        {
            if (sheet.GetRowOrDefault(key.ItemId) is not { } row)
                continue;
            var kind = row.ItemUICategory.RowId switch
            {
                FoodUICategoryId => CosmicConsumableKind.Food,
                MedicineUICategoryId => CosmicConsumableKind.Medicine,
                _ when row.ItemAction.IsValid
                    && statusSheet.GetRowOrDefault(row.ItemAction.Value.Data[0]) is { Name.IsEmpty: false }
                    => CosmicConsumableKind.Manual,
                _ => (CosmicConsumableKind?)null,
            };
            if (kind is not { } resolved)
                continue;
            list.Add((new CosmicBagConsumable(key.ItemId, key.IsHq, resolved, row.Name.ExtractText(), count), resolved));
        }

        return list
            .OrderBy(x => x.Kind)
            .ThenBy(x => x.Entry.Name)
            .ThenByDescending(x => x.Entry.IsHq)
            .Select(x => x.Entry)
            .ToList();
    }

    private static readonly InventoryType[] ArmouryTypes =
    [
        InventoryType.ArmoryMainHand, InventoryType.ArmoryOffHand, InventoryType.ArmoryHead, InventoryType.ArmoryBody,
        InventoryType.ArmoryHands, InventoryType.ArmoryLegs, InventoryType.ArmoryFeets, InventoryType.ArmoryEar,
        InventoryType.ArmoryNeck, InventoryType.ArmoryWrist, InventoryType.ArmoryRings,
    ];

    private static int PouchCount(uint itemId)
    {
        var inv = InventoryManager.Instance();
        var total = 0;
        foreach (var type in PouchTypes)
        {
            var container = inv->GetInventoryContainer(type);
            if (container == null || !container->IsLoaded)
                continue;
            for (var i = 0; i < container->Size; i++)
            {
                var slot = container->GetInventorySlot(i);
                if (slot != null && slot->ItemId == itemId)
                    total += slot->Quantity;
            }
        }

        return total;
    }

    public int FreeBagSlots => _client.FreeBagSlots;

    public int LowestGearCondition(bool includeArmoury)
    {
        var inv = InventoryManager.Instance();
        var lowest = 100;
        void Scan(InventoryType type)
        {
            var c = inv->GetInventoryContainer(type);
            if (c == null)
                return;
            for (var i = 0; i < c->Size; i++)
            {
                var slot = c->GetInventorySlot(i);
                // Empty slots are skipped (they would otherwise read as 0% condition).
                if (slot == null || slot->ItemId == 0)
                    continue;
                lowest = Math.Min(lowest, slot->Condition * 100 / 30000);
            }
        }

        Scan(InventoryType.EquippedItems);
        if (includeArmoury)
        {
            foreach (var t in ArmouryTypes)
                Scan(t);
        }

        return lowest;
    }

    public bool SpiritbondReady => _client.FullySpiritboundPieces() > 0;

    public bool ConsolidateStacks(IReadOnlyList<uint> itemIds)
    {
        var inv = InventoryManager.Instance();
        foreach (var id in itemIds)
        {
            InventoryItem* first = null;
            for (var type = InventoryType.Inventory1; type <= InventoryType.Inventory4; type++)
            {
                var c = inv->GetInventoryContainer(type);
                if (c == null)
                    continue;
                for (var i = 0; i < c->Size; i++)
                {
                    var slot = c->GetInventorySlot(i);
                    if (slot == null || slot->ItemId != id || slot->Flags.HasFlag(InventoryItem.ItemFlags.Collectable))
                        continue;
                    if (first == null)
                    {
                        first = slot;
                        continue;
                    }

                    if (first->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality) != slot->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality))
                        continue;
                    inv->MoveItemSlot(slot->Container, (ushort)slot->Slot, first->Container, (ushort)first->Slot, true);
                    return true;
                }
            }
        }

        return false;
    }

    public bool UseInventoryItem(uint itemId)
    {
        var inv = InventoryManager.Instance();
        var ctx = AgentInventoryContext.Instance();
        if (ctx == null)
            return false;
        for (var type = InventoryType.Inventory1; type <= InventoryType.Inventory4; type++)
        {
            var c = inv->GetInventoryContainer(type);
            if (c == null)
                continue;
            for (var i = 0; i < c->Size; i++)
            {
                var slot = c->GetInventorySlot(i);
                if (slot != null && slot->ItemId == itemId)
                {
                    ctx->UseItem(itemId, type, (uint)i, 0);
                    return true;
                }
            }
        }

        return false;
    }

    // ------------------------------------------------------------------ objects

    public IReadOnlyList<CosmicObject> Objects(ObjectKindFilter kind)
    {
        var list = new List<CosmicObject>();
        foreach (var o in _objects)
        {
            var ok = kind switch
            {
                ObjectKindFilter.GatheringPoint => o.ObjectKind == ObjectKind.GatheringPoint,
                ObjectKindFilter.EventObject => o.ObjectKind == ObjectKind.EventObj,
                ObjectKindFilter.EventNpc => o.ObjectKind == ObjectKind.EventNpc,
                _ => true,
            };
            if (ok)
                list.Add(new CosmicObject(o.GameObjectId, o.BaseId, o.Position, o.IsTargetable));
        }

        return list;
    }

    public bool Interact(ulong objectId)
    {
        if (objectId == 0)
            return false;
        var obj = _objects.SearchById(objectId);
        if (obj == null)
            return false;
        var ts = TargetSystem.Instance();
        if (ts == null)
            return false;
        ts->Target = (GameObjectStruct*)obj.Address;
        ts->InteractWithObject((GameObjectStruct*)obj.Address, false);
        return true;
    }

    public CosmicObject? FindNearest(IReadOnlyCollection<uint> baseIds, ObjectKindFilter kind)
    {
        CosmicObject? best = null;
        var bestD = float.MaxValue;
        var pos = Position;
        foreach (var o in Objects(kind))
        {
            if (!baseIds.Contains(o.BaseId))
                continue;
            var d = Vector3.DistanceSquared(o.Position, pos);
            if (d < bestD)
            {
                bestD = d;
                best = o;
            }
        }

        return best;
    }

    // ------------------------------------------------------------------ gathering windows

    public NodeState? ReadNode()
    {
        var snap = GatheringWindows.ReadGathering(Ready("Gathering"));
        if (snap == null)
            return null;
        var slots = snap.Slots.Select(s => new NodeSlot(s.Index, s.ItemId, s.Chance, s.BoonChance, s.Collectable, s.ItemId != 0 && !s.Hidden)).ToArray();
        return new NodeState(slots, snap.IntegrityRemaining, snap.IntegrityMax);
    }

    public GatherPlanner.CollectableState? ReadCollectable()
    {
        var s = GatheringWindows.ReadMasterpiece(Ready("GatheringMasterpiece"));
        if (s == null)
            return null;
        var high = s.HighThreshold > 0 ? s.HighThreshold : s.MidThreshold > 0 ? s.MidThreshold : s.LowThreshold;
        return new GatherPlanner.CollectableState(s.Collectability, s.MaxCollectability, s.Integrity, s.MaxIntegrity, high, s.MeticulousGain);
    }

    public uint CollectableItemId => GatheringWindows.ReadMasterpiece(Ready("GatheringMasterpiece"))?.ItemId ?? 0;

    public bool GatherSlot(int index)
    {
        var addon = Ready("Gathering");
        if (addon == null || index < 0)
            return false;
        GatheringWindows.GatherSlot(addon, index);
        return true;
    }

    // ------------------------------------------------------------------ fishing raycasts

    private static Vector3 Forward(float heading) => new(MathF.Sin(heading), 0, MathF.Cos(heading));

    /// <summary>Line of sight to the rod tip, then a forward-down ray must land on a water material.</summary>
    private bool CastableAt(float heading)
    {
        var pos = Position;
        var fwd = Forward(heading);
        var eye = pos + new Vector3(0, 1.6f, 0);
        var tip = pos + fwd * 2f + new Vector3(0, 2f, 0);
        var toTip = tip - eye;
        var len = toTip.Length();
        if (len > 0 && BGCollisionModule.RaycastMaterialFilter(eye, Vector3.Normalize(toTip), out _, len))
            return false;

        var dir = Vector3.Normalize(fwd + new Vector3(0, -1f, 0));
        if (!BGCollisionModule.RaycastMaterialFilter(tip, dir, out var hit, 50f))
            return false;
        if ((hit.Material & 0x8000) != 0)
            return true;
        if (hit.Material == 0x2000)
        {
            var again = hit.Point + dir * 0.01f;
            if (BGCollisionModule.RaycastMaterialFilter(again, dir, out var hit2, 50f))
                return (hit2.Material & 0x8000) != 0;
        }

        return false;
    }

    public bool CanCast() => PlayerAvailable && CastableAt(Rotation);

    /// <summary>Castable test for <paramref name="steps"/> headings around the player (debug visualisation).</summary>
    public bool[] CastableHeadings(int steps)
    {
        var result = new bool[steps];
        if (!PlayerAvailable)
            return result;
        for (var i = 0; i < steps; i++)
            result[i] = CastableAt(i * MathF.Tau / steps);
        return result;
    }

    public bool FindCastableHeading(out float heading)
    {
        heading = 0;
        if (!PlayerAvailable)
            return false;
        const int steps = 64;
        var ok = new bool[steps];
        for (var i = 0; i < steps; i++)
            ok[i] = CastableAt(i * MathF.Tau / steps);
        var arc = SectorGeometry.LongestArc(ok);
        if (arc is not { } a)
            return false;
        var span = SectorGeometry.Span(a.Start, a.End);
        heading = SectorGeometry.Normalize(a.Start + span / 2) * MathF.PI / 180f;
        return true;
    }

    public bool FaceHeading(float heading)
    {
        var current = Rotation;
        var diff = MathF.Abs(MathF.IEEERemainder(heading - current, MathF.Tau));
        if (diff < 0.1f)
            return true;
        bool? previous = null;
        if (_gameConfig != null && _gameConfig.UiControl.TryGet("AutoFaceTargetOnAction", out bool value))
        {
            previous = value;
            if (!value)
                _gameConfig.UiControl.Set("AutoFaceTargetOnAction", true);
        }

        var target = Position + Forward(heading) * 5f;
        ActionManager.Instance()->AutoFaceTargetPosition(&target, 0xE0000000);
        if (previous == false)
            _gameConfig!.UiControl.Set("AutoFaceTargetOnAction", false);
        return false;
    }

    // ------------------------------------------------------------------ weather / map

    public uint CurrentWeatherId => _client.CurrentWeatherId;

    public uint WeatherAt(uint territoryId, int periodOffset)
    {
        var wm = WeatherManager.Instance();
        return wm == null ? 0u : wm->GetWeatherForDaytime((ushort)territoryId, periodOffset);
    }

    public bool OpenMap(uint territoryId)
    {
        var map = AgentMap.Instance();
        var tt = _data.GetExcelSheet<TerritoryType>().GetRowOrDefault(territoryId);
        if (map == null || tt == null)
            return false;
        map->OpenMapByMapId(tt.Value.Map.RowId, territoryId, true);
        return true;
    }

    public IReadOnlyList<MapMarkerInfo> EventMarkers()
    {
        var map = AgentMap.Instance();
        if (map == null)
            return [];
        var list = new List<MapMarkerInfo>();
        foreach (var m in map->EventMarkers)
            list.Add(new MapMarkerInfo(m.IconId, m.Position));
        return list;
    }

    public bool ShowMissionCircle(MissionInfo mission, bool critical)
    {
        var map = AgentMap.Instance();
        var tt = _data.GetExcelSheet<TerritoryType>().GetRowOrDefault(mission.TerritoryId);
        if (map == null || tt == null || mission.MarkerRadius <= 0)
            return false;
        var mapRow = tt.Value.Map.Value;
        var scale = mapRow.SizeFactor / 100f;
        int ToMap(float world, short offset) => (int)((world + offset) * scale);
        map->ResetMapMarkers();
        map->AddGatheringTempMarker(ToMap(mission.MarkerX, mapRow.OffsetX), ToMap(mission.MarkerZ, mapRow.OffsetY),
            (int)(mission.MarkerRadius * scale), critical ? 60501u : 60441u, 4, mission.Name);
        map->OpenMap(tt.Value.Map.RowId, mission.TerritoryId, mission.Name, FFXIVClientStructs.FFXIV.Client.UI.Agent.MapType.GatheringLog);
        return true;
    }

    // ------------------------------------------------------------------ chat

    private string? _lastPrinted;
    private DateTime _lastPrintedAt;

    /// <summary>Chat output with ruri's prefix; the same text within 1 s is printed once.</summary>
    public void Print(string message)
    {
        var now = DateTime.UtcNow;
        if (message == _lastPrinted && now - _lastPrintedAt < TimeSpan.FromSeconds(1))
            return;
        _lastPrinted = message;
        _lastPrintedAt = now;
        _chat.Print(message, "琉璃宇宙");
    }

    public void PrintError(string message) => _chat.PrintError(message, "琉璃宇宙");

    public bool ExecuteCommand(string command)
    {
        if (string.IsNullOrWhiteSpace(command) || !command.StartsWith('/'))
            return false;
        var ui = UIModule.Instance();
        if (ui == null)
            return false;
        var s = Utf8String.FromString(command);
        try
        {
            ui->ProcessChatBoxEntry(s, IntPtr.Zero, false);
        }
        finally
        {
            s->Dtor(true);
        }

        return true;
    }

    public bool IsPluginLoaded(string internalName)
        => PluginPresence.IsLoadedIgnoreCase(_pi, internalName);

}
