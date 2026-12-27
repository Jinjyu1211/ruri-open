using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using Ruri.Gathering.Data;
using Ruri.Core.Models;
using Ruri.Gathering.Game;

namespace Ruri.Gathering.Runtime;

/// <summary>
/// Runs one gather target to completion as an explicit state machine ticked from the
/// framework. Each phase does a bounded amount of work per tick (object scans and window
/// reads are throttled), every wait has a deadline, and anything unexpected stops the run with
/// a reason instead of retrying blindly.
/// </summary>
internal sealed unsafe class GatherController
{
    private enum Phase
    {
        Idle,
        Plan,
        Prepare,
        Routine,
        Teleport,
        Travel,
        Interact,
        Gather,
        Collect,
        Wait,
    }

    private const float InteractRange    = 3.5f;
    private const float ArrivalRange     = 12f;
    private const long  ScanIntervalMs   = 300;
    private const long  ActionGapMs      = 450;
    private const long  StuckWindowMs    = 6000;
    private const int   MaxStuckRetries  = 3;
    private const int   MaxInteractTries = 3;
    private const uint  WellFedStatus    = 48;
    private const uint  MedicatedStatus  = 49;

    private readonly GatheringCatalog _catalog;
    private readonly NodePositions    _positions;
    private readonly SkillBook        _skills;
    private readonly GameClient       _client;
    private readonly Vnavmesh         _nav;
    private readonly IPluginLog       _log;
    private readonly Func<GatheringSettings> _settings;
    private readonly LifestreamBridge   _lifestream;
    private readonly AutoRetainerBridge _retainers;

    private readonly HashSet<Vector3> _visited        = [];

    /// <summary>Diadem chained nodes: the index each route shows now (see <see cref="DiademChains"/>).</summary>
    private readonly Dictionary<int, int> _diademRouteIndex = [];
    private readonly HashSet<uint>    _exhaustedTimed = [];
    // When each exhausted timed node's window ends: it is only skipped for that window.
    private readonly Dictionary<uint, DateTimeOffset> _exhaustedUntil = [];
    /// <summary>Survives <see cref="Start"/>: a run that stopped for other gathering must not come back to a spent node.</summary>
    private readonly TimedNodeMemory _timedMemory = new();
    /// <summary>The open node window was closed by the engine, so the node may still hold items.</summary>
    private bool            _closedNode;
    private int             _hitsWithoutGain;
    private int             _bagAtLastHit = -1;
    private int             _emptyPasses;
    private int             _bagAtPassStart;
    private long            _collectBlockedSince;
    private long            _waypointArrivedAt;
    private long            _windmireSince;
    private Vector3?        _arrivedWaypoint;
    private readonly HashSet<Windmire> _triedWindmires = [];

    // Timed node watch, per node and window (see TimedNodeWatch).
    private (uint BaseId, DateTimeOffset Start) _watched;
    private int             _laps;
    private long            _lookingSince;
    private bool            _nodeSeen;
    private string?         _unavailableReason;
    // Reveal buff (山岳之相 / 丛林之相) attempts for the watched node.
    private long            _revealSince;
    private long            _revealNextAt;
    private bool            _revealGivenUp;

    private Phase           _phase = Phase.Idle;
    private GatherItemInfo? _item;

    /// <summary>Every item that counts for this run (the item alone in ordinary runs).</summary>
    private IReadOnlySet<uint> _wanted = new HashSet<uint>();
    private bool            _stayInDuty;

    /// <summary>Why the run failed, kept while the engine still leaves the Diadem.</summary>
    private string?         _failure;
    private int             _targetCount;
    private int             _floor;
    private NodePlan?       _plan;
    private IGameObject?    _node;
    private Vector3?        _waypoint;
    private Vector3?        _destination;
    private long            _now;
    private long            _deadline;
    private long            _nextActionAt;
    private long            _nextScanAt;
    private long            _phaseStartedAt;
    private Vector3         _stuckAnchor;
    private long            _stuckSince;
    private int             _stuckRetries;
    private int             _interactTries;
    private bool            _solidReasonUsed;
    private bool            _luckUsed;
    private bool            _teleportSent;
    private bool            _teleportInZone;
    private bool            _mountedTeleportTried;
    private bool            _teleportLoaded;
    private bool            _destinationFly;
    private Vector3?        _flightFailedAt;
    private Vector3?        _remountTriedFor;

    /// <summary>Bonus items still wanted (item id → bag count when started) and hits spent on each.</summary>
    private readonly Dictionary<uint, int> _bonus = new();
    private readonly Dictionary<uint, int> _bonusHits = new();
    private int _quickOffTries;
    private long            _mountedSince;
    private long            _nextLandAt;
    private long            _nextBagCheckAt;
    private Routine?        _routine;
    private Phase           _afterRoutine;
    private bool            _finishAfterRoutine;
    private bool            _waitingForWeather;
    private Windmire?       _windmire;
    private int             _gearsetTries;
    private long            _blockedSince;
    private long            _nextBlockLogAt;
    private long            _navIdleSince;
    private int             _teleportTries;
    private long            _teleportSentAt;
    private bool            _teleportStarted;
    private long            _nextCannonAt;
    private NodePlan?       _waitTextPlan;
    private int             _waitTextMinutes = -1;
    private string          _waitText = string.Empty;
    private string?         _travelPlace;
    private float           _travelMetres = float.NaN;
    private string          _travelText = string.Empty;
    private readonly HashSet<uint> _statuses = [];
    private GatherJob       _skillJob;
    private Func<GatherSkill, bool>? _skillReady;
    private Func<GatherSkill, int>?  _skillCost;
    private Func<GatherSkill, int>?  _skillLevel;

    public GatherController(
        GatheringCatalog catalog,
        NodePositions positions,
        SkillBook skills,
        GameClient client,
        Vnavmesh nav,
        IPluginLog log,
        Func<GatheringSettings> settings,
        LifestreamBridge lifestream,
        AutoRetainerBridge retainers)
    {
        _lifestream = lifestream;
        _retainers  = retainers;
        _catalog   = catalog;
        _positions = positions;
        _skills    = skills;
        _client    = client;
        _nav       = nav;
        _log       = log;
        _settings  = settings;
    }

    public bool    Enabled    => _phase != Phase.Idle;
    public bool    Waiting    => _phase == Phase.Wait || _routine is RetainerBreakRoutine;
    public string  Status     { get; private set; } = "空闲";
    public string? LastError  { get; private set; }

    /// <summary>The run is inside the Diadem and leaves it by itself before it ends.</summary>
    public bool LeavesDutyBeforeEnding
        => Enabled && (_routine is DiademLeaveRoutine || !_stayInDuty && _client.TerritoryId == GatheringCatalog.DiademTerritory);

    /// <summary>Why the running item's timed node is skipped for its current window; null when it is not.</summary>
    public string? UnavailableReason => Enabled ? _unavailableReason : null;

    /// <summary>Whether the run can be stopped now for other gathering.</summary>
    public Ruri.Core.Integrations.GatherInterruptState InterruptState
    {
        get
        {
            // The Diadem is a duty: whatever runs next could not teleport out of it.
            if (_phase == Phase.Routine || _phase == Phase.Teleport && _teleportSent
             || _client.BetweenAreas || _client.TerritoryId == GatheringCatalog.DiademTerritory)
                return Ruri.Core.Integrations.GatherInterruptState.Busy;
            return _phase is Phase.Interact or Phase.Gather or Phase.Collect
                ? Ruri.Core.Integrations.GatherInterruptState.AtNode
                : Ruri.Core.Integrations.GatherInterruptState.Free;
        }
    }

    private static ulong CharacterId
    {
        get
        {
            var state = FFXIVClientStructs.FFXIV.Client.Game.UI.PlayerState.Instance();
            return state == null ? 0 : state->ContentId;
        }
    }

    /// <summary>
    /// How long until the item's best node is up: zero when it is up now, null when the item
    /// is not gatherable here. Lets the order layer gather something else instead of waiting.
    /// </summary>
    public TimeSpan? TimeUntilGatherable(uint itemId)
        => PreviewGather(itemId)?.Wait;

    /// <summary>The wait for the item's best node, and whether it is in this zone and for the current job.</summary>
    public Ruri.Core.Integrations.GatherAvailability? PreviewGather(uint itemId)
    {
        if (!_catalog.Items.TryGetValue(itemId, out var item) || !_client.LoggedIn)
            return null;

        var now = DateTimeOffset.UtcNow;
        _timedMemory.SetCharacter(CharacterId);
        var plan = NodePlanner.Choose(item, now, _client.TerritoryId, _client.JobId, JobLevel,
            _timedMemory.ExhaustedFor(itemId, now), _settings().AllowDiadem, out _);
        if (plan == null)
            return null;
        return new Ruri.Core.Integrations.GatherAvailability(
            plan.IsUp(now) ? TimeSpan.Zero : plan.Window.Start - now,
            plan.Node.Territory.Id == _client.TerritoryId,
            (uint)plan.Node.Job == _client.JobId)
        {
            WindowEnd       = plan.Window.IsAlways || plan.Window.IsNever ? null : plan.Window.End,
            Uninterruptible = plan.Node.InDiadem,
        };
    }

    public bool Start(uint itemId, int quantity, int minimumCollectability, out string detail)
        => Start(itemId, quantity, minimumCollectability, [], out detail);

    public bool Start(uint itemId, int quantity, int minimumCollectability, IReadOnlyCollection<uint> bonusItemIds, out string detail)
        => Start(itemId, quantity, minimumCollectability, new Ruri.Core.Integrations.GatherStartOptions { BonusItemIds = bonusItemIds }, out detail);

    public bool Start(uint itemId, int quantity, int minimumCollectability, Ruri.Core.Integrations.GatherStartOptions options, out string detail)
    {
        var bonusItemIds = options.BonusItemIds;
        if (Enabled)
        {
            detail = "内置采集引擎正在执行其他任务。";
            return false;
        }

        if (!_catalog.Items.TryGetValue(itemId, out var item))
        {
            detail = $"物品 {itemId} 不在采集数据中（可能是鱼类或不可采集）。";
            return false;
        }

        if (!_client.LoggedIn)
        {
            detail = "角色未登录。";
            return false;
        }

        if (!_nav.IsLoaded)
        {
            detail = "内置采集需要寻路插件，请安装并启用 Navex 或 vnavmesh。";
            return false;
        }

        _wanted = new HashSet<uint> { item.ItemId };
        if (options.AlternativeItemIds.Count > 0)
        {
            var others = options.AlternativeItemIds.Where(id => id != itemId)
                .Select(id => _catalog.Items.GetValueOrDefault(id)).OfType<GatherItemInfo>().ToArray();
            if (GatherAlternatives.Merge(item, others, out var used) is { } merged)
            {
                item = merged;
                _wanted = used;
            }
        }

        _item          = item;
        var bag        = OwnedCount();
        _stayInDuty    = options.StayInDuty;
        _failure       = null;
        _targetCount   = bag + Math.Max(1, quantity);
        _floor         = Math.Max(0, minimumCollectability);
        _plan          = null;
        LastError      = null;
        _visited.Clear();
        _exhaustedTimed.Clear();
        _exhaustedUntil.Clear();
        _timedMemory.SetCharacter(CharacterId);
        _closedNode      = false;
        _waypoint        = null;
        _windmire        = null;
        _gearsetTries    = 0;
        _blockedSince    = 0;
        _luckUsed        = false;
        _solidReasonUsed = false;
        _hitsWithoutGain = 0;
        _bagAtLastHit    = -1;
        _emptyPasses     = 0;
        _bagAtPassStart  = bag;
        _collectBlockedSince = 0;
        _teleportInZone  = false;
        _arrivedWaypoint = null;
        _triedWindmires.Clear();
        _unavailableReason = null;
        ResetWatch(default);
        _bonus.Clear();
        _bonusHits.Clear();
        foreach (var bonusId in bonusItemIds)
        {
            if (bonusId != item.ItemId && _catalog.Items.TryGetValue(bonusId, out var bonusItem) && !bonusItem.Collectable)
                _bonus[bonusId] = _client.BagCount(bonusId, false);
        }
        _client.DisableQuickGathering();
        Enter(Phase.Plan, "规划采集点");
        detail = $"{item.Name}{(_wanted.Count > 1 ? $" 等 {_wanted.Count} 种" : string.Empty)}：背包 {bag} → 目标 {_targetCount}"
          + (_floor > 0 ? $"，收藏价值 ≥ {_floor}" : string.Empty)
          + (_bonus.Count > 0 ? $"，顺带 {_bonus.Count} 种" : string.Empty)
          + (bonusItemIds.Count > _bonus.Count ? $"（{bonusItemIds.Count - _bonus.Count} 种不在采集数据里或是收藏品）" : string.Empty);
        _log.Information($"[RuriGather] Start {detail}");
        return true;
    }

    public void Stop()
    {
        if (_phase == Phase.Idle)
            return;
        _nav.Stop();
        _phase   = Phase.Idle;
        _item    = null;
        _node    = null;
        _routine = null;
        _failure = null;
        Status = "空闲";
        _positions.SaveLearned();
    }

    public void Tick()
    {
        if (_phase == Phase.Idle || _item == null)
            return;

        _now = Environment.TickCount64;
        try
        {
            if (!_client.LoggedIn)
            {
                Status = "等待角色登录";
                return;
            }

            if (_phase is not (Phase.Gather or Phase.Collect or Phase.Routine) && _now >= _nextBagCheckAt)
            {
                _nextBagCheckAt = _now + 250;
                if (OwnedCount() >= _targetCount)
                {
                    // The Diadem is a duty: leave it before handing control back.
                    if (_client.TerritoryId == GatheringCatalog.DiademTerritory && !_stayInDuty)
                        StartRoutine(new DiademLeaveRoutine(_client), Phase.Idle, finishAfter: true);
                    else
                        Finish();
                    return;
                }

                if (_client.FreeBagSlots == 0 && _phase != Phase.Prepare)
                {
                    if (CanReduce())
                    {
                        StartRoutine(new ReductionRoutine(_client, HasReducible), Phase.Plan);
                        return;
                    }

                    Fail("背包已满，无法继续采集。");
                    return;
                }
            }

            switch (_phase)
            {
                case Phase.Plan:     TickPlan(); break;
                case Phase.Wait:     TickWait(); break;
                case Phase.Prepare:  TickPrepare(); break;
                case Phase.Routine:  TickRoutine(); break;
                case Phase.Teleport: TickTeleport(); break;
                case Phase.Travel:   TickTravel(); break;
                case Phase.Interact: TickInteract(); break;
                case Phase.Gather:   TickGather(); break;
                case Phase.Collect:  TickCollect(); break;
            }
        }
        catch (Exception ex)
        {
            _log.Error(ex, "[RuriGather] Tick failed.");
            Fail($"采集引擎内部错误：{ex.GetType().Name}: {ex.Message}");
        }
    }

    // ---------------------------------------------------------------- phases

    private void TickPlan()
    {
        var inDiadem = _client.TerritoryId == GatheringCatalog.DiademTerritory;
        var nowUtc = DateTimeOffset.UtcNow;
        _exhaustedTimed.Clear();
        foreach (var (baseId, until) in _exhaustedUntil)
            if (until > nowUtc)
                _exhaustedTimed.Add(baseId);
        _exhaustedTimed.UnionWith(_timedMemory.ExhaustedFor(_item!.ItemId, nowUtc));
        var plan = NodePlanner.Choose(
            _item!,
            DateTimeOffset.UtcNow,
            _client.TerritoryId,
            _client.JobId,
            JobLevel,
            _exhaustedTimed,
            _settings().AllowDiadem,
            out var detail,
            inDiadem ? Math.Max(1u, _client.CurrentWeatherId) : 0);
        if (plan == null)
        {
            if (inDiadem && _item!.Nodes.Any(n => n.Kind == NodeKind.Clouded))
            {
                _waitingForWeather = true;
                Enter(Phase.Wait, "等待云冠群岛灵风天气");
                return;
            }

            Fail($"{_item!.Name} 无法采集：{detail}");
            return;
        }

        _waitingForWeather = false;

        if (!ReferenceEquals(plan.Node, _plan?.Node))
        {
            _visited.Clear();
            _waypoint       = null;
            _arrivedWaypoint = null;
            _triedWindmires.Clear();
            _emptyPasses    = 0;
            _bagAtPassStart = OwnedCount();
        }

        _plan = plan;
        _node = null;
        if (_watched != (plan.Node.BaseId, plan.Window.Start))
            ResetWatch((plan.Node.BaseId, plan.Window.Start));
        // Shown while the run waits for the next window of a node it gave up on.
        _unavailableReason = _item!.Nodes
            .Select(n => _timedMemory.UnavailableReason(n.BaseId, nowUtc))
            .FirstOrDefault(static reason => reason != null);
        _waitTextPlan = null;
        if (!plan.IsUp(DateTimeOffset.UtcNow) && plan.Window.Start - DateTimeOffset.UtcNow > LeadFor(plan))
            Enter(Phase.Wait, WaitText(plan));
        else
            Enter(Phase.Prepare, $"前往 {detail}");
    }

    private void TickWait()
    {
        if (_waitingForWeather)
        {
            if (_now - _phaseStartedAt > 10_000)
                Enter(Phase.Plan, "检查灵风天气");
            return;
        }

        var plan = _plan!;
        if (plan.Window.Start - DateTimeOffset.UtcNow <= LeadFor(plan))
            Enter(Phase.Plan, "限时点即将出现，重新规划");
        else
            Status = WaitText(plan);
    }

    private void TickPrepare()
    {
        var node = _plan!.Node;
        var job  = (uint)node.Job;
        if (_client.JobId != job)
        {
            SwitchJob(node.Job);
            return;
        }

        _gearsetTries = 0;
        _deadline     = 0;
        if (!WaitUntilCanAct("准备"))
            return;

        if (StartMaintenance())
            return;

        if (UseConsumables())
            return;

        if (EnsureReveal(node, mayDismount: false))
            return;

        var inDiadem = _client.TerritoryId == GatheringCatalog.DiademTerritory;
        if (node.InDiadem && !inDiadem)
        {
            // A new Diadem instance starts its chains anywhere.
            _diademRouteIndex.Clear();
            StartRoutine(new DiademEnterRoutine(_client, _nav, _lifestream), Phase.Plan);
            return;
        }

        if (!node.InDiadem && inDiadem)
        {
            StartRoutine(new DiademLeaveRoutine(_client), Phase.Plan);
            return;
        }

        if (_client.TerritoryId != node.Territory.Id)
        {
            _teleportInZone = false;
            Enter(Phase.Teleport, $"传送到 {node.Territory.Name}");
        }
        else if (TeleportBeatsFlying(node) is { } closer)
        {
            _teleportInZone = true;
            Enter(Phase.Teleport, $"传送到更近的 {closer.Name}");
        }
        else
        {
            Enter(Phase.Travel, $"前往 {node.PlaceName}");
        }
    }

    /// <summary>
    /// Teleporting costs a cast, a load and remounting (roughly what flying this far takes), so
    /// within the same zone it only pays off when an aetheryte is much closer to the node.
    /// </summary>
    private const float TeleportOverheadYalms = 250f;

    /// <summary>The attuned aetheryte to teleport to when that is faster than flying from here; null to fly.</summary>
    private AetheryteInfo? TeleportBeatsFlying(NodeInfo node)
    {
        if (NodeTarget(node) is not { } target || ResolveAetheryte(node) is not { WorldPosition: { } aetheryte } closest)
            return null;

        var player = new Vector2(_client.Position.X, _client.Position.Z);
        return Vector2.Distance(player, target) > Vector2.Distance(aetheryte, target) + TeleportOverheadYalms
            ? closest
            : null;
    }

    /// <summary>
    /// Where the node really is (X/Z): the average of its known point positions, else the exported
    /// centre. The exported centre can be far from the points (a node with several areas).
    /// </summary>
    private Vector2? NodeTarget(NodeInfo node)
    {
        var sum = Vector2.Zero;
        var count = 0;
        foreach (var pointId in node.PointIds)
        {
            foreach (var position in _positions.Get(pointId))
            {
                sum += new Vector2(position.X, position.Z);
                count++;
            }
        }

        return count > 0 ? sum / count : node.Center;
    }

    /// <summary>
    /// Switches to the gathering job with its saved gearset. Only states that really block a
    /// gearset change are waited on (an open menu does not); the crafting log is closed first.
    /// Each attempt is verified against the player's job and retried, and a switch that never
    /// lands stops the run with the reason.
    /// </summary>
    private void SwitchJob(GatherJob target)
    {
        var jobName = NodePlanner.JobName(target);
        if (_client.CraftingLogOpen)
        {
            if (_now >= _nextActionAt)
            {
                _client.CloseCraftingLog();
                _nextActionAt = _now + 800;
            }

            Status = $"关闭制作笔记后切换为{jobName}";
            return;
        }

        if (!_client.CanChangeGearset)
        {
            ReportBlocked($"切换为{jobName}", _client.GearsetBlocker);
            return;
        }

        _blockedSince = 0;
        if (_now < _nextActionAt)
            return;

        if (_gearsetTries >= 3)
        {
            Fail($"切换为{jobName}失败：已尝试 3 次套装切换，当前职业仍是 {_client.JobId}。请检查{jobName}套装。");
            return;
        }

        var settings = _settings();
        var name = target == GatherJob.Miner ? settings.MinerGearset : settings.BotanistGearset;
        if (!_client.EquipGearset((uint)target, name, out var detail))
        {
            Fail(detail);
            return;
        }

        _gearsetTries++;
        _nextActionAt = _now + 2500;
        Status = $"切换为{jobName}（{detail}）";
        _log.Information($"[RuriGather] Job switch to {target} attempt {_gearsetTries}: {detail} (current job {_client.JobId}).");
    }

    /// <summary>False while something stops the player from acting; surfaces what it is after a few seconds.</summary>
    private bool WaitUntilCanAct(string what)
    {
        if (_client.CanAct)
        {
            _blockedSince = 0;
            return true;
        }

        ReportBlocked(what, _client.ActBlocker);
        return false;
    }

    private void ReportBlocked(string what, ConditionFlag? flag)
    {
        if (_blockedSince == 0)
            _blockedSince = _now;
        if (_now - _blockedSince < 3000)
            return;

        Status = $"{what}：等待游戏状态 {flag} 结束";
        if (_now >= _nextBlockLogAt)
        {
            _nextBlockLogAt = _now + 10_000;
            _log.Information($"[RuriGather] {what} blocked for {(_now - _blockedSince) / 1000}s by condition {flag}.");
        }
    }

    /// <summary>Repair, materia, reduction and retainer breaks, checked once per node between gathers.</summary>
    private bool StartMaintenance()
    {
        if (_client.Mounted)
            return false;

        var settings = _settings();
        if (settings.RepairBelowPercent > 0 && _client.LowestGearConditionPercent() < settings.RepairBelowPercent)
        {
            StartRoutine(new RepairRoutine(_client, settings.RepairBelowPercent), Phase.Prepare);
            return true;
        }

        if (settings.ExtractMateria && _client.FullySpiritboundPieces() > 0 && _client.IsQuestComplete(66174))
        {
            StartRoutine(new MateriaRoutine(_client), Phase.Prepare);
            return true;
        }

        if (settings.ReduceCollectables && _client.FreeBagSlots < settings.ReduceBelowFreeSlots && CanReduce())
        {
            StartRoutine(new ReductionRoutine(_client, HasReducible), Phase.Prepare);
            return true;
        }

        if (settings.RetainerBreaks && _client.TerritoryId != GatheringCatalog.DiademTerritory
         && _retainers.IsLoaded && _lifestream.IsLoaded
         && _retainers.SecondsUntilNextVenture(DateTimeOffset.UtcNow) is { } due && due <= settings.RetainerBreakLeadSeconds)
        {
            StartRoutine(new RetainerBreakRoutine(_client, _retainers, _lifestream, settings.RetainerBreakLeadSeconds), Phase.Plan);
            return true;
        }

        return false;
    }

    /// <summary>Reduction never runs while the order's own collectable is in the bag.</summary>
    private bool CanReduce()
        => _settings().ReduceCollectables
         && _client.IsQuestComplete(67633)
         && HasReducible()
         && !(_item!.Collectable && _client.BagHasCollectable(id => id == _item.ItemId));

    private bool HasReducible()
        => _client.BagHasCollectable(id => _catalog.ReducibleItems.Contains(id) && id != _item?.ItemId);

    private void StartRoutine(Routine routine, Phase after, bool finishAfter = false)
    {
        _routine            = routine;
        _afterRoutine       = after;
        _finishAfterRoutine = finishAfter;
        _nav.Stop();
        Enter(Phase.Routine, routine.Status);
    }

    private void TickRoutine()
    {
        var routine = _routine!;
        var state   = routine.Tick(_now);
        Status = routine.Status;
        if (state == RoutineState.Running)
            return;

        _routine = null;
        if (state == RoutineState.Failed)
        {
            var error = routine.Error ?? $"{routine.Status}失败。";
            EndFailed(_failure is { } cause ? $"{cause} 之后也没能{routine.Status}：{error}" : error);
            return;
        }

        if (_finishAfterRoutine)
        {
            if (_failure is { } failure)
                EndFailed(failure);
            else
                Finish();
            return;
        }

        Enter(_afterRoutine, "继续采集");
    }

    private void TickTeleport()
    {
        var node = _plan!.Node;
        // A teleport inside the zone has no zone change to wait for: it is done once its loading
        // screen has come and gone (the cast ending is not enough; the load starts after it).
        _teleportLoaded |= _teleportSent && _client.BetweenAreas;
        var arrived = _teleportInZone
            ? _teleportLoaded && !_client.BetweenAreas
            : _client.TerritoryId == node.Territory.Id && !_client.BetweenAreas;
        if (arrived)
        {
            if (_client.CanAct)
            {
                _teleportInZone = false;
                _teleportLoaded = false;
                _nav.Stop();
                Enter(Phase.Travel, $"前往 {node.PlaceName}");
            }

            return;
        }

        if (!_teleportSent)
        {
            if (!WaitUntilCanAct("传送"))
                return;
            var aetheryte = ResolveAetheryte(node);
            if (aetheryte == null)
            {
                Fail($"{node.Territory.Name} 没有已解锁的以太之光，无法传送。");
                return;
            }

            if (_client.Mounted && _mountedTeleportTried)
            {
                // The teleport was refused on the mount. Get off; in the air (over water, against
                // a cliff) dismounting alone does nothing, so fly down to the floor below first.
                if (_mountedSince == 0)
                    _mountedSince = _now;
                if (_now - _mountedSince > 30_000)
                {
                    Fail("无法下坐骑传送：角色停在空中或无法降落的位置，请手动落地后重试。");
                    return;
                }

                if (_client.InFlight && _now >= _nextLandAt)
                {
                    _nextLandAt = _now + 3000;
                    var position = _client.Position;
                    if ((_nav.PointOnFloor(position, 40f) ?? _nav.NearestPoint(position, 40f, 120f)) is { } floor)
                        _nav.MoveTo(floor, true);
                }

                if (_now >= _nextActionAt)
                {
                    _client.Dismount();
                    _nextActionAt = _now + 1500;
                }

                Status = _client.InFlight ? "降落后传送" : "下坐骑后传送";
                return;
            }

            _nav.Stop();
            if (_now < _nextActionAt)
                return;

            // Try straight from the mount first (the client accepts it on most mounts); if the
            // cast does not start, the next attempt gets off the mount first.
            _mountedTeleportTried = _client.Mounted;
            _mountedSince = 0;

            var accepted = _client.Teleport(aetheryte.Id);
            _teleportTries++;
            _log.Information($"[RuriGather] Teleport to {aetheryte.Name} ({aetheryte.Id}) attempt {_teleportTries}: accepted={accepted}.");
            if (!accepted && _teleportTries >= 3)
            {
                Fail($"传送到 {aetheryte.Name} 失败（游戏拒绝了传送）。");
                return;
            }

            _teleportSent    = accepted;
            _teleportLoaded  = false;
            _teleportSentAt  = _now;
            _teleportStarted = false;
            _deadline        = _now + 45_000;
            _nextActionAt    = _now + 1500;
            Status           = $"传送到 {aetheryte.Name}";
            return;
        }

        // The game can accept the call without starting the cast; verify it really began.
        _teleportStarted |= _client[ConditionFlag.Casting] || _client[ConditionFlag.Casting87] || _client.BetweenAreas;
        if (!_teleportStarted && _now - _teleportSentAt > 4000)
        {
            if (_teleportTries >= 3)
            {
                Fail("传送没有开始：已尝试 3 次，游戏没有开始读条。");
                return;
            }

            _log.Warning("[RuriGather] Teleport accepted but no cast started; retrying.");
            _teleportSent = false;
            return;
        }

        if (_now > _deadline)
            Fail("传送超时。");
    }

    private void TickTravel()
    {
        var node = _plan!.Node;
        if (_client.TerritoryId != node.Territory.Id)
        {
            Enter(Phase.Plan, "区域已变化，重新规划");
            return;
        }

        if (_client.Gathering && _client.Addon(GatheringWindows.GatheringAddon) != null)
        {
            _solidReasonUsed = false;
            _luckUsed        = false;
            _hitsWithoutGain = 0;
            _bagAtLastHit    = -1;
            _closedNode      = false;
            Enter(Phase.Gather, "采集中");
            return;
        }

        if (_now >= _nextScanAt)
        {
            _nextScanAt = _now + ScanIntervalMs;
            var found = FindNodeObject(node);
            // Keep the current node unless it is gone or another is clearly closer, so the
            // destination does not flip between two nodes and restart the path each scan.
            if (_node == null || found == null || !_node.IsTargetable || _visited.Contains(_node.Position)
             || Vector3.Distance(_client.Position, found.Position) + 15f < Vector3.Distance(_client.Position, _node.Position))
                _node = found;
        }

        if (TryFireAetherCannon())
            return;

        if (_destination == null && EnsureReveal(node, mayDismount: false))
            return;

        var player = _client.Position;
        if (_node != null)
        {
            _nodeSeen = true;
            var target = _node.Position;
            var stand  = _positions.StandingSpot(target);
            var inReach = Horizontal(player, target) <= InteractRange
             || Horizontal(player, stand) <= 1.5f && Horizontal(player, target) <= 7f;
            if (inReach && MathF.Abs(player.Y - target.Y) < 3.5f)
            {
                _nav.Stop();
                if (_client.Mounted)
                {
                    if ((_client.CanAct || _client.InFlight) && _now >= _nextActionAt)
                    {
                        _client.Dismount();
                        _nextActionAt = _now + 1000;
                    }

                    Status = "下坐骑";
                    return;
                }

                if (!_client.CanAct)
                    return;
                EnsureNodeBuffs(node);
                _interactTries = 0;
                Enter(Phase.Interact, "与采集点交互");
                return;
            }

            MoveTowards(stand, TravelText(null, Horizontal(player, target)), finalApproach: true);
            return;
        }

        // No node visible yet: walk the known point positions of this node.
        if (_waypoint is not { } waypoint || _visited.Contains(waypoint))
        {
            _waypoint = NextWaypoint(node, player);
            if (_waypoint == null)
            {
                if (_plan.IsUp(DateTimeOffset.UtcNow) || node.Kind == NodeKind.Regular)
                {
                    if (_visited.Count == 0)
                    {
                        Fail($"{node.PlaceName} 缺少采集点坐标，无法寻路。");
                        return;
                    }

                    // All known spots checked without seeing the node. A timed node is only marked
                    // done when it was actually gathered (NodeFinished); not seeing it means it has
                    // not spawned yet (it appears a little after its window opens) or another spot
                    // is used this window, so keep circling its spots until it shows or the window
                    // closes; but not for the whole window: after two laps it is skipped until the next.
                    if (node.IsTimed && !_plan.Window.IsAlways)
                    {
                        TimedLapDone(node);
                        return;
                    }

                    // A full pass over the node that gained nothing: the item is not obtainable
                    // here (hidden item without Luck, perception too low). Stop instead of circling.
                    var bagNow = OwnedCount();
                    _emptyPasses = bagNow > _bagAtPassStart ? 0 : _emptyPasses + 1;
                    _bagAtPassStart = bagNow;
                    if (_emptyPasses >= 2)
                    {
                        Fail($"{_item!.Name} 在 {node.PlaceName} 连续两轮都没采到，可能需要更高的获得力、等级或技能。");
                        return;
                    }

                    _visited.Clear();
                    Enter(Phase.Plan, "已检查全部采集点，重新规划");
                }
                else if (WindowClosed())
                {
                    Enter(Phase.Plan, "限时点已结束，重新规划");
                }
                else
                {
                    Status = WaitText(_plan);
                }

                return;
            }

            waypoint = _waypoint.Value;
        }

        if (Horizontal(player, waypoint) <= ArrivalRange)
        {
            if (EnsureReveal(node, mayDismount: true))
                return;

            if (!_plan.IsUp(DateTimeOffset.UtcNow))
            {
                _nav.Stop();
                if (WindowClosed())
                    Enter(Phase.Plan, "限时点已结束，重新规划");
                else
                    Status = WaitText(_plan);
                return;
            }

            if (_lookingSince == 0)
                _lookingSince = _now;

            // Give the server a moment to stream the node in before giving up on this spot, counted
            // from arriving here (not from when the trip started). In the first seconds of a timed
            // window the node may not have spawned yet: give it longer.
            if (_arrivedWaypoint != waypoint)
            {
                _arrivedWaypoint   = waypoint;
                _waypointArrivedAt = _now;
                _nav.Stop();
                _destination = null;
            }

            var grace = node.IsTimed && !_plan.Window.IsAlways
                && DateTimeOffset.UtcNow - _plan.Window.Start < TimeSpan.FromSeconds(20)
                    ? 5000
                    : 1500;
            if (_now - _waypointArrivedAt > grace && _node == null)
                _visited.Add(waypoint);
            return;
        }

        MoveTowards(waypoint, TravelText(node.PlaceName, Horizontal(player, waypoint)), finalApproach: false);
    }

    private void ResetWatch((uint BaseId, DateTimeOffset Start) watched)
    {
        _watched       = watched;
        _laps          = 0;
        _lookingSince  = 0;
        _nodeSeen      = false;
        _revealSince   = 0;
        _revealNextAt  = 0;
        _revealGivenUp = false;
    }

    /// <summary>All recorded positions of an open timed node were checked without gathering it: go round again or skip this window.</summary>
    private void TimedLapDone(NodeInfo node)
    {
        var plan    = _plan!;
        var openFor = DateTimeOffset.UtcNow - plan.Window.Start;
        var looked  = TimeSpan.FromMilliseconds(_lookingSince == 0 ? 0 : _now - _lookingSince);
        _laps++;
        LogTimedLap(node, openFor);
        _visited.Clear();
        // Every lap waits its grace at each position again (a node with one position would spin otherwise).
        _arrivedWaypoint = null;
        if (!TimedNodeWatch.ShouldGiveUp(_laps, openFor, looked))
        {
            Status = $"等待 {node.PlaceName} 的采集点刷新";
            return;
        }

        var positions = node.PointIds.Sum(id => _positions.Get(id).Count);
        var reason = TimedNodeWatch.Reason(node.PlaceName, positions, _nodeSeen, HasReveal(node.Job), RevealName(node.Job));
        _timedMemory.RecordUnavailable(node.BaseId, plan.Window.End, reason);
        MarkExhausted(plan);
        _nav.Stop();
        _log.Warning($"[RuriGather] {_item!.Name}: {reason}（base {node.BaseId}, {_laps} laps, window open {openFor.TotalSeconds:0} s, looked {looked.TotalSeconds:0} s）");
        Enter(Phase.Plan, reason);
    }

    /// <summary>One line per lap: what is really loaded around the recorded positions, and whether the reveal buffs are on.</summary>
    private void LogTimedLap(NodeInfo node, TimeSpan openFor)
    {
        var player  = _client.Position;
        var known   = node.PointIds.SelectMany(id => _positions.Get(id)).ToArray();
        var objects = _client.Objects
            .Where(obj => obj.ObjectKind == ObjectKind.GatheringPoint
                && (Array.IndexOf(node.PointIds, obj.BaseId) >= 0 || known.Any(p => Horizontal(p, obj.Position) <= 60f)))
            .Select(obj => $"{obj.BaseId}{(Array.IndexOf(node.PointIds, obj.BaseId) >= 0 ? "*" : string.Empty)}@{obj.Position:0.0} "
                + $"targetable={obj.IsTargetable} {Vector3.Distance(player, obj.Position):0}y")
            .ToArray();
        _log.Information(
            $"[RuriGather] Timed lap {_laps} for {_item!.Name}: {node.Kind} base {node.BaseId} points [{string.Join(",", node.PointIds)}], "
            + $"window open {openFor.TotalSeconds:0} s, recorded [{string.Join("; ", known.Select(p => p.ToString("0.0")))}], "
            + $"player {player:0.0} job {_client.JobId} lv {_client.Level} mounted={_client.Mounted}, "
            + $"{RevealName(node.Job)}={HasReveal(node.Job)}, {ProspectName(node.Job)}={_client.HasStatus(ProspectStatus(node.Job))}, "
            + $"loaded gathering points nearby ({objects.Length}): {(objects.Length == 0 ? "none" : string.Join("; ", objects))}.");
    }

    private bool HasReveal(GatherJob job) => _client.HasStatus(RevealStatus(job));

    private static uint RevealStatus(GatherJob job)
        => job == GatherJob.Miner ? SkillBook.TruthMountainsStatus : SkillBook.TruthForestsStatus;

    private static uint ProspectStatus(GatherJob job)
        => job == GatherJob.Miner ? SkillBook.ProspectStatus : SkillBook.TriangulateStatus;

    private static string RevealName(GatherJob job) => job == GatherJob.Miner ? "山岳之相" : "丛林之相";

    private static string ProspectName(GatherJob job) => job == GatherJob.Miner ? "矿脉勘探" : "三角测量";

    private const long RevealTimeoutMs = 12_000;

    /// <summary>
    /// Timed nodes are invisible without 山岳之相 / 丛林之相, so it goes up before looking for one (it used
    /// to be used only next to a node already seen: 2026-11-23 an open node was circled for five
    /// minutes). Off the mount only; at a recorded position the engine lands for it. True while busy.
    /// </summary>
    private bool EnsureReveal(NodeInfo node, bool mayDismount)
    {
        if (!TimedNodeWatch.NeedsReveal(node.Kind) || _revealGivenUp || _client.JobId != (uint)node.Job)
            return false;
        if (HasReveal(node.Job))
        {
            _revealSince = 0;
            return false;
        }

        if (_client.Mounted && !mayDismount)
        {
            _revealSince = 0;
            return false;
        }

        if (_revealSince == 0)
            _revealSince = _now;
        if (_now - _revealSince > RevealTimeoutMs)
        {
            _revealGivenUp = true;
            _log.Warning($"[RuriGather] {RevealName(node.Job)} did not come up within {RevealTimeoutMs / 1000} s; looking for the node without it.");
            return false;
        }

        Status = $"开启{RevealName(node.Job)}";
        if (_now < _revealNextAt)
            return true;
        if (_client.Mounted)
        {
            _nav.Stop();
            _destination = null;
            if (_client.CanAct || _client.InFlight)
            {
                _client.Dismount();
                _revealNextAt = _now + 1000;
            }

            return true;
        }

        // The buff's own state decides; the action is not sent again before that had time to change.
        if (_client.CanAct && _client.UseAction(SkillBook.For(SkillBook.Truth, node.Job)))
        {
            _log.Information($"[RuriGather] Using {RevealName(node.Job)} before looking for a {node.Kind} node.");
            _revealNextAt = _now + 2500;
        }

        return true;
    }

    private void TickInteract()
    {
        if (_client.Addon(GatheringWindows.GatheringAddon) != null)
        {
            _solidReasonUsed = false;
            _luckUsed        = false;
            _hitsWithoutGain = 0;
            _bagAtLastHit    = -1;
            _closedNode      = false;
            Enter(Phase.Gather, "采集中");
            return;
        }

        if (_now < _nextActionAt)
            return;
        if (_node == null || !_node.IsTargetable)
        {
            Enter(Phase.Travel, "采集点已消失");
            return;
        }

        if (_interactTries >= MaxInteractTries)
        {
            _visited.Add(_node.Position);
            _node = null;
            Enter(Phase.Travel, "无法与采集点交互，换下一个");
            return;
        }

        if (!_client.CanAct)
            return;
        _client.Interact(_node);
        _interactTries++;
        _nextActionAt = _now + 1500;
    }

    private void TickGather()
    {
        if (_client.Addon(GatheringWindows.MasterpieceAddon) != null)
        {
            Enter(Phase.Collect, "收藏品采集中");
            return;
        }

        var addon = _client.Addon(GatheringWindows.GatheringAddon);
        if (addon == null)
        {
            if (_client.Gathering || _client[ConditionFlag.ExecutingGatheringAction])
                return;
            NodeFinished();
            return;
        }

        if (_now < _nextActionAt || _client[ConditionFlag.ExecutingGatheringAction])
            return;

        var window = GatheringWindows.ReadGathering(addon);
        if (window == null)
            return;

        // Quick gathering keeps hitting the first chosen item until the node is empty, so a node
        // holding a second wanted item closed after the first one (2026-11-22). The module flag
        // cleared at start does not stick once the window opens: clear it again here.
        if (TurnQuickGatheringOff(addon))
        {
            _nextActionAt = _now + 800;
            return;
        }

        var bag = OwnedCount();
        if (bag >= _targetCount)
        {
            // Other wanted items on this node come first: the node closes only when none is left.
            if (NextBonusSlot(window) is { } bonusSlot)
            {
                unsafe { GatheringWindows.GatherSlot(addon, bonusSlot.Index); }
                Status        = $"顺带采集 {_catalog.Items[bonusSlot.ItemId].Name}";
                _nextActionAt = _now + ActionGapMs;
                return;
            }

            _closedNode = true;
            unsafe { GatheringWindows.Close(addon); }
            _nextActionAt = _now + 1000;
            return;
        }

        var slot = _wanted.Count > 1
            ? GatherAlternatives.Pick(window.Slots, _wanted, id => _client.BagCount(id, false))
            : window.Slots.FirstOrDefault(s => s.ItemId == _item!.ItemId);
        if (slot.ItemId == 0)
        {
            var settings = _settings().Rotation;
            if (!_luckUsed && settings.UseLuck && window.Untouched && (_item!.Hidden || _item.TreasureMap)
             && UseSkill(GatherSkill.Luck))
            {
                _luckUsed = true;
                return;
            }

            if (NextBonusSlot(window) is { } bonusSlot)
            {
                unsafe { GatheringWindows.GatherSlot(addon, bonusSlot.Index); }
                Status        = $"顺带采集 {_catalog.Items[bonusSlot.ItemId].Name}";
                _nextActionAt = _now + ActionGapMs;
                return;
            }

            _log.Information($"[RuriGather] {_item!.Name} not in this node; leaving it.");
            _closedNode = true;
            unsafe { GatheringWindows.Close(addon); }
            _nextActionAt = _now + 1000;
            return;
        }

        var skill = GatherRotation.BeforeGather(
            window,
            slot,
            _targetCount - bag,
            _item!.Crystal,
            BuildSkillState(),
            _settings().Rotation,
            _solidReasonUsed);
        if (skill != GatherSkill.None && UseSkill(skill))
        {
            _solidReasonUsed |= skill == GatherSkill.SolidReason;
            return;
        }

        _hitsWithoutGain = bag > _bagAtLastHit && _bagAtLastHit >= 0 ? 0 : _hitsWithoutGain + 1;
        _bagAtLastHit = bag;
        if (_hitsWithoutGain > 4)
        {
            // Five hits in a row added nothing to the bag.
            if (_client.FreeBagSlots == 0)
            {
                unsafe { GatheringWindows.Close(addon); }
                Fail("背包已满，采到的物品放不进背包。");
                return;
            }

            _log.Warning($"[RuriGather] {_item.Name}: {_hitsWithoutGain} hits without gain; leaving the node.");
            _hitsWithoutGain = 0;
            _closedNode = true;
            unsafe { GatheringWindows.Close(addon); }
            _nextActionAt = _now + 1000;
            return;
        }

        unsafe { GatheringWindows.GatherSlot(addon, slot.Index); }
        Status        = $"采集 {(_wanted.Count > 1 ? _catalog.Items[slot.ItemId].Name : _item.Name)}（{bag}/{_targetCount}）";
        _nextActionAt = _now + ActionGapMs;
    }

    private void TickCollect()
    {
        var addon = _client.Addon(GatheringWindows.MasterpieceAddon);
        if (addon == null)
        {
            Enter(Phase.Gather, "采集中");
            return;
        }

        if (_now < _nextActionAt || _client[ConditionFlag.ExecutingGatheringAction])
            return;

        var state = GatheringWindows.ReadMasterpiece(addon);
        if (state == null)
            return;

        var skill = GatherRotation.Collectable(state, BuildSkillState(), _settings().Rotation, _floor);
        if (!UseSkill(skill))
        {
            // Nothing usable (e.g. skills not learned): collect as is rather than stall.
            if (skill != GatherSkill.Collect && UseSkill(GatherSkill.Collect))
            {
                _collectBlockedSince = 0;
                return;
            }

            // Actions are briefly refused right after the previous one (animation lock).
            if (_collectBlockedSince == 0)
                _collectBlockedSince = _now;
            if (_now - _collectBlockedSince < 3000)
                return;
            Fail("收藏品采集技能不可用（等级或技能未解锁）。");
            return;
        }

        _collectBlockedSince = 0;

        Status = $"收藏品 {state.Collectability}/{GatherRotation.CollectableScores(state, _floor).Target}";
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>
    /// Quick gathering off for this window: true while a change was just made (wait a moment
    /// before gathering). The window's box is what counts; the module flag alone does not stick
    /// and a bare replayed click only toggles from a state the addon reads off the box. So the
    /// box is set unticked first and the click then makes the window apply it (2026-11-23).
    /// </summary>
    private bool TurnQuickGatheringOff(FFXIVClientStructs.FFXIV.Component.GUI.AtkUnitBase* addon)
    {
        var box = ((FFXIVClientStructs.FFXIV.Client.UI.AddonGathering*)addon)->QuickGatheringComponentCheckBox;
        if (box == null || !box->IsChecked || _quickOffTries >= 3)
            return false;
        _quickOffTries++;
        var owner = (FFXIVClientStructs.FFXIV.Component.GUI.AtkResNode*)box->AtkComponentButton.AtkComponentBase.OwnerNode;
        FFXIVClientStructs.FFXIV.Component.GUI.AtkEvent* click = null;
        for (var e = owner == null ? null : owner->AtkEventManager.Event; e != null; e = e->NextEvent)
        {
            if (e->State.EventType == FFXIVClientStructs.FFXIV.Component.GUI.AtkEventType.ButtonClick)
            {
                click = e;
                break;
            }
        }

        box->SetChecked(false);
        if (click != null)
        {
            var data = default(FFXIVClientStructs.FFXIV.Component.GUI.AtkEventData);
            addon->ReceiveEvent(click->State.EventType, (int)click->Param, click, &data);
        }

        _log.Information($"[RuriGather] Quick gathering was ticked; unticking it (try {_quickOffTries}).");
        return true;
    }

    /// <summary>
    /// A slot of this node holding a bonus item that has not reached the bag yet. An item is
    /// dropped once it shows up in the bag, or after three hits that brought nothing (gathering
    /// rate 0, bag full).
    /// </summary>
    private GatheringSlot? NextBonusSlot(GatheringSnapshot window)
    {
        if (_bonus.Count == 0)
            return null;
        foreach (var (id, start) in _bonus.ToArray())
        {
            if (_client.BagCount(id, false) > start)
            {
                _bonus.Remove(id);
                _log.Information($"[RuriGather] Also gathered {_catalog.Items[id].Name} from this node.");
            }
        }

        foreach (var slot in window.Slots)
        {
            if (slot.ItemId == 0 || !_bonus.ContainsKey(slot.ItemId))
                continue;
            var hits = _bonusHits.GetValueOrDefault(slot.ItemId);
            if (hits >= 3)
            {
                _bonus.Remove(slot.ItemId);
                _log.Warning($"[RuriGather] {_catalog.Items[slot.ItemId].Name}: three hits without gain; not taking it here.");
                continue;
            }

            _bonusHits[slot.ItemId] = hits + 1;
            return slot;
        }

        if (_bonus.Count > 0)
        {
            _log.Information(
                $"[RuriGather] No wanted bonus item on this node (node offers {string.Join(",", window.Slots.Where(static s => s.ItemId != 0).Select(static s => s.ItemId))}; "
                + $"wanted {string.Join(",", _bonus.Keys.Take(8))}{(_bonus.Count > 8 ? "…" : "")}).");
        }

        return null;
    }

    private void NodeFinished()
    {
        if (_node != null)
        {
            _visited.Add(_node.Position);
            if (_client.TerritoryId == GatheringCatalog.DiademTerritory)
                DiademChains.Record(_diademRouteIndex, _node.BaseId);
        }
        if (_plan!.Node.IsTimed)
        {
            MarkExhausted(_plan);
            if (!_plan.Window.IsAlways && !_plan.Node.InDiadem)
            {
                var missing = OwnedCount() < _targetCount;
                _timedMemory.Record(_item!.ItemId, _plan.Node.BaseId, _plan.Window.End, _closedNode, missing);
            }
        }

        _closedNode = false;
        _node     = null;
        _waypoint = null;
        Enter(Phase.Plan, "采集点已采完");
    }

    private void MarkExhausted(NodePlan plan)
        => _exhaustedUntil[plan.Node.BaseId] = plan.Window.IsAlways ? DateTimeOffset.MaxValue : plan.Window.End;

    /// <param name="destination">Where to go.</param>
    /// <param name="status">Shown while moving.</param>
    /// <param name="finalApproach">The destination is a loaded node, not a recorded position to look at.</param>
    private void MoveTowards(Vector3 destination, string status, bool finalApproach)
    {
        Status = status;
        if (!_client.Mounted && !WaitUntilCanAct("移动"))
            return;

        var settings = _settings();
        var distance = Vector3.Distance(_client.Position, destination);
        // A flight path keeps running after the mount is gone (teleport, knock-off) and the
        // character just stands under it: drop it and set off again (mounting first).
        if (_destination != null && _destinationFly && !_client.Mounted)
        {
            _nav.Stop();
            _destination = null;
        }

        // A walk that began short but now heads somewhere far (the next spot, or a stand point
        // well past the waypoint) is not finished on foot: stop once and mount (the
        // gathering log often ran along the ground). Once per destination, so a zone that
        // refuses mounts does not flap between stopping and walking.
        var remountTried = _remountTriedFor is { } tried && Vector3.DistanceSquared(tried, destination) <= 4f;
        if (!_client.Mounted && _destination != null && !_destinationFly && !remountTried
            && Horizontal(_client.Position, destination) > settings.MountDistance * 2
            && _client.CanAct && _now >= _nextActionAt)
        {
            _remountTriedFor = destination;
            _log.Information($"[RuriGather] Walking toward a far destination ({Horizontal(_client.Position, destination):0} y); stopping to mount.");
            _nav.Stop();
            _destination = null;
        }

        // Mount before setting off, not by stopping a walk that is already under way. Right after
        // a teleport the player cannot act for a moment: wait for that instead of walking off.
        if (!_client.Mounted && distance > settings.MountDistance && _destination == null && !WaitUntilCanAct("上坐骑"))
            return;
        if (!_client.Mounted && distance > settings.MountDistance && _client.CanAct && _destination == null)
        {
            if (_now >= _nextActionAt && _client.Mount(settings.MountId))
            {
                _nav.Stop();
                _destination  = null;
                _nextActionAt = _now + 2500;
                Status        = "上坐骑";
                return;
            }
        }

        if (_client[ConditionFlag.Mounting] || _client[ConditionFlag.Mounting71])
            return;

        if (FollowWindmire(destination, settings))
            return;

        // A destination whose flight path already failed is walked to; the rest is TravelRules.
        // (2026-11-22, 黑衣森林北部林区: a flight path to a ground point under trees can search ~45 s and fail.)
        var flat = Horizontal(_client.Position, destination);
        var flightFailedHere = _flightFailedAt is { } failed && Vector3.DistanceSquared(failed, destination) <= 4f;
        var zoneAllowsFlight = _client.TerritoryId == GatheringCatalog.DiademTerritory || _client.FlightUnlocked(_plan!.Node.Territory.AetherCurrentSet);
        var choice = TravelRules.Choose(new TravelSituation(
            settings.UseFlight, zoneAllowsFlight, _client.Mounted, _client.InFlight, finalApproach, flat, distance,
            settings.MountDistance, flightFailedHere));
        var fly = choice.Fly;

        // Path state costs two IPC calls; only query it when the re-path check actually needs it.
        // A path is only re-issued after vnavmesh has been idle for a while, not on a single idle
        // sample (it briefly reports idle between finding a path and walking it).
        var idleLongEnough = false;
        if (_destination is { } issued && Vector3.DistanceSquared(issued, destination) <= 4f && _now - _phaseStartedAt > 1500)
        {
            if (_nav.IsBusy)
            {
                _navIdleSince = 0;
            }
            else
            {
                if (_navIdleSince == 0)
                    _navIdleSince = _now;
                idleLongEnough = _now - _navIdleSince > 1200 && Vector3.Distance(_client.Position, destination) > 1.5f;
            }
        }

        if (_destination is not { } current || Vector3.DistanceSquared(current, destination) > 4f || idleLongEnough)
        {
            _navIdleSince = 0;
            if (idleLongEnough)
            {
                _stuckRetries++;
                if (_destinationFly)
                {
                    _flightFailedAt = destination;
                    fly = false;
                    choice = new TravelChoice(false, "flight path ended short");
                    _log.Information($"[RuriGather] Flight path to {destination} ended short; walking there instead.");
                }
            }
            if (_stuckRetries > MaxStuckRetries)
            {
                GiveUpOn(destination);
                return;
            }

            // A long flight can take vnavmesh seconds to compute; asking again meanwhile is
            // refused ("already pathfinding") and only floods it, so wait for it.
            if (_now >= _nextActionAt && !_nav.PathfindInProgress())
            {
                if (!fly && flat > settings.MountDistance)
                {
                    _log.Information(
                        $"[RuriGather] Walking {flat:0} y to {destination}: mounted={_client.Mounted}, useFlight={settings.UseFlight}, "
                        + $"flightFailedHere={flightFailedHere}, flightUnlocked={zoneAllowsFlight}.");
                }

                _log.Debug(
                    $"[RuriGather] {(fly ? "Fly" : "Ground")} {flat:0.0} y ({distance:0.0} straight) to {destination:0.0}: {choice.Why}; "
                    + $"final={finalApproach}, mounted={_client.Mounted}, inFlight={_client.InFlight}, zoneFlight={zoneAllowsFlight}.");

                if (_nav.MoveTo(destination, fly))
                {
                    _destination    = destination;
                    _destinationFly = fly;
                    _stuckAnchor    = _client.Position;
                    _stuckSince     = _now;
                    _phaseStartedAt = _now;
                }

                _nextActionAt = _now + 500;
            }

            return;
        }

        // Stuck detection: path running but no real movement. Time spent computing the path
        // is not being stuck.
        if (Vector3.DistanceSquared(_stuckAnchor, _client.Position) > 1f || _nav.PathfindInProgress())
        {
            _stuckAnchor = _client.Position;
            _stuckSince  = _now;
        }
        else if (_now - _stuckSince > StuckWindowMs)
        {
            _log.Warning($"[RuriGather] Stuck near {_client.Position}; re-pathing.");
            _nav.Stop();
            _destination = null;
            _stuckRetries++;
            if (_client.CanAct)
                _client.UseGeneralAction(2); // jump to break free
            _stuckSince = _now;
        }
    }

    /// <summary>
    /// Diadem only: when a windmire halves the trip, fly straight into it; while it throws the
    /// player (jumping condition) the path is stopped, and normal movement resumes on landing.
    /// </summary>
    private bool FollowWindmire(Vector3 destination, GatheringSettings settings)
    {
        if (_client.TerritoryId != GatheringCatalog.DiademTerritory || !settings.DiademWindmireJumps)
        {
            _windmire = null;
            return false;
        }

        if (_client[ConditionFlag.Jumping61])
        {
            _nav.Stop();
            _destination = null;
            Status       = "风脉跳跃中";
            return true;
        }

        var player = _client.Position;
        if (_windmire is { } current)
        {
            // Landed (near the far end) or gave up: back to normal routing.
            if (Vector3.Distance(player, current.To) < 40f || _now - _windmireSince > 60_000)
            {
                _windmire    = null;
                _destination = null;
                return false;
            }

            if (!_client.Mounted)
                return false;
            if (!_nav.IsBusy && _now >= _nextActionAt)
            {
                _nav.MoveDirect(current.From, fly: true);
                _nextActionAt = _now + 1000;
            }

            Status = "飞向风脉";
            return true;
        }

        if (!_client.Mounted)
            return false;
        // Each windmire is tried once per target: a dead or misplaced one is not picked again
        // from the spot the player is left at after giving up on it.
        if (DiademWindmires.Shortcut(player, destination, _triedWindmires.Count == 0 ? DiademWindmires.All : DiademWindmires.All.Where(w => !_triedWindmires.Contains(w)).ToArray()) is not { } shortcut)
            return false;

        _windmire       = shortcut;
        _windmireSince  = _now;
        _triedWindmires.Add(shortcut);
        _nav.Stop();
        _destination = null;
        _log.Information($"[RuriGather] Taking windmire {shortcut.From} -> {shortcut.To}.");
        return true;
    }

    /// <summary>Diadem only: fire the aethercannon at a nearby enemy when the gauge is full.</summary>
    private bool TryFireAetherCannon()
    {
        if (_client.TerritoryId != GatheringCatalog.DiademTerritory || !_settings().DiademAetherCannon)
            return false;
        if (_now < _nextCannonAt || _client.Mounted || _nav.IsBusy || !_client.CanAct || !_client.AetherGaugeReady())
            return false;

        _nextCannonAt = _now + 2000;
        if (_client.NearestEnemy(25f) is not { } enemy)
            return false;
        if (!_client.FireAetherCannon(enemy))
            return false;

        Status        = $"以太炮攻击 {enemy.Name}";
        _nextActionAt = _now + 1500;
        return true;
    }

    private void GiveUpOn(Vector3 destination)
    {
        _log.Warning($"[RuriGather] Cannot reach {destination}; skipping it.");
        _nav.Stop();
        _visited.Add(destination);
        if (_waypoint is { } w && Vector3.DistanceSquared(w, destination) < 100f)
            _visited.Add(w);
        if (_node != null)
            _visited.Add(_node.Position);
        _node         = null;
        _waypoint     = null;
        _destination  = null;
        _stuckRetries = 0;
    }

    private IGameObject? FindNodeObject(NodeInfo node)
    {
        IGameObject? best = null;
        var bestDistance  = float.MaxValue;
        var player        = _client.Position;
        foreach (var obj in _client.Objects)
        {
            if (obj.ObjectKind != ObjectKind.GatheringPoint)
                continue;

            var baseId = obj.BaseId;
            if (_catalog.NodesByPoint.ContainsKey(baseId))
                _positions.Learn(baseId, obj.Position);
            if (obj.IsTargetable && _client.TerritoryId == GatheringCatalog.DiademTerritory)
                DiademChains.Observe(_diademRouteIndex, baseId);
            if (!obj.IsTargetable || Array.IndexOf(node.PointIds, baseId) < 0 || _visited.Contains(obj.Position))
                continue;

            var distance = Vector3.DistanceSquared(player, obj.Position);
            if (distance < bestDistance)
            {
                best         = obj;
                bestDistance = distance;
            }
        }

        return best;
    }

    private Vector3? NextWaypoint(NodeInfo node, Vector3 player)
    {
        Vector3? best = null;
        var bestDistance = float.MaxValue;
        // Diadem chains: only the route's current index is up; skip the other spots while one of
        // those is known (falls back to every spot when none is).
        var chained = _client.TerritoryId == GatheringCatalog.DiademTerritory
                      && Array.Exists(node.PointIds, id => DiademChains.MayBeVisible(_diademRouteIndex, id) && DiademChains.TryDecode(id, out _, out _, out _)
                                                           && _positions.Get(id).Any(p => !_visited.Contains(p)));
        foreach (var pointId in node.PointIds)
        foreach (var position in _positions.Get(pointId))
        {
            if (_visited.Contains(position))
                continue;
            if (chained && !DiademChains.MayBeVisible(_diademRouteIndex, pointId))
                continue;
            var d = Vector3.DistanceSquared(player, position);
            if (d < bestDistance)
            {
                best         = position;
                bestDistance = d;
            }
        }

        if (best != null || node.Center is not { } center || _visited.Count > 0)
            return best;

        // Nothing recorded for this node: head for its exported centre on the navmesh.
        var guess = new Vector3(center.X, player.Y, center.Y);
        return _nav.NearestPoint(guess, 50f, 200f) ?? _nav.PointOnFloor(guess, 200f);
    }

    private AetheryteInfo? ResolveAetheryte(NodeInfo node)
    {
        // The nearest attuned aetheryte to the node's real position (in world units); the
        // catalog's choice comes from the exported centre, which can be in another part of the zone.
        var target = NodeTarget(node);
        AetheryteInfo? best = null;
        var bestDistance = float.MaxValue;
        var refresh = true;
        foreach (var aetheryte in node.Territory.Aetherytes)
        {
            if (!_client.IsAttuned(aetheryte.Id, refresh))
            {
                refresh = false;
                continue;
            }

            refresh = false;
            var distance = target is { } t && aetheryte.WorldPosition is { } a
                ? Vector2.Distance(a, t)
                : ReferenceEquals(aetheryte, node.ClosestAetheryte) ? 0f : float.MaxValue / 2;
            if (best == null || distance < bestDistance)
            {
                best = aetheryte;
                bestDistance = distance;
            }
        }

        return best;
    }

    private void EnsureNodeBuffs(NodeInfo node)
    {
        if (_client.Level < 1)
            return;
        var job = node.Job;
        if (!_client.HasStatus(ProspectStatus(job)))
            _client.UseAction(SkillBook.For(SkillBook.Prospect, job));
        if (TimedNodeWatch.NeedsReveal(node.Kind) && !HasReveal(job))
            _client.UseAction(SkillBook.For(SkillBook.Truth, job));
    }

    private bool UseConsumables()
    {
        if (_now < _nextActionAt || _client.Mounted)
            return false;
        var settings = _settings();
        if (settings.FoodItemId != 0 && !_client.HasStatus(WellFedStatus) && TryUseItem(settings.FoodItemId))
            return true;
        if (settings.MedicineItemId != 0 && !_client.HasStatus(MedicatedStatus) && TryUseItem(settings.MedicineItemId))
            return true;
        if (settings.CordialItemId != 0 && _client.CurrentGp < settings.CordialBelowGp && _client.MaxGp - _client.CurrentGp >= 150
         && TryUseItem(settings.CordialItemId))
            return true;
        return false;
    }

    private bool TryUseItem(uint itemId)
    {
        if (!_client.UseItem(itemId, highQuality: true) && !_client.UseItem(itemId, highQuality: false))
            return false;
        _nextActionAt = _now + 3000;
        return true;
    }

    private bool UseSkill(GatherSkill skill)
    {
        var job = CurrentGatherJob;
        if (job == null || !_skills.TryGet(skill, job.Value, out var id, out _, out _))
            return false;
        if (!_client.UseAction(id))
            return false;
        _nextActionAt = _now + ActionGapMs;
        return true;
    }

    private SkillState BuildSkillState()
    {
        _skillJob = CurrentGatherJob ?? GatherJob.Miner;
        _skillReady ??= skill => _skills.TryGet(skill, _skillJob, out var id, out _, out _) && _client.IsActionReady(id);
        _skillCost  ??= skill => _skills.TryGet(skill, _skillJob, out _, out _, out var cost) ? cost : int.MaxValue;
        _skillLevel ??= skill => _skills.TryGet(skill, _skillJob, out _, out var level, out _) ? level : int.MaxValue;
        _client.ReadStatuses(_statuses);
        return new SkillState(
            _client.CurrentGp,
            _client.Level,
            _skillReady,
            _skillCost,
            _skillLevel,
            _statuses.Contains(SkillBook.YieldBuffStatus),
            _statuses.Contains(SkillBook.BountifulBuffStatus),
            _statuses.Contains(SkillBook.ScrutinyStatus),
            _statuses.Contains(SkillBook.CollectorsStandard),
            _statuses.Contains(SkillBook.CollectorsHighStandard));
    }

    private GatherJob? CurrentGatherJob
        => _client.JobId switch
        {
            16 => GatherJob.Miner,
            17 => GatherJob.Botanist,
            _  => null,
        };

    private unsafe int JobLevel(GatherJob job)
    {
        var state = FFXIVClientStructs.FFXIV.Client.Game.UI.PlayerState.Instance();
        if (state == null)
            return 0;
        var index = job == GatherJob.Miner ? _skills.MinerLevelIndex : _skills.BotanistLevelIndex;
        return index < 0 ? 0 : state->ClassJobLevels[index];
    }

    /// <summary>How early to set off for a timed node: the setting, plus the teleport and load when it is in another zone.</summary>
    private TimeSpan LeadFor(NodePlan plan)
        => LeadTime + (plan.Node.Territory.Id == _client.TerritoryId ? TimeSpan.Zero : TimeSpan.FromSeconds(30));

    private TimeSpan LeadTime
        => TimeSpan.FromSeconds(Math.Max(0, _settings().TimedNodeLeadSeconds));

    /// <summary>
    /// The planned window already ended (it was open when chosen but closed on the way); waiting
    /// on it would never finish, so the item is planned again for its next window.
    /// </summary>
    private bool WindowClosed()
        => _plan is { } plan && !plan.Window.IsAlways && DateTimeOffset.UtcNow >= plan.Window.End;

    /// <summary>
    /// Wait status with the minutes left. The text changes every minute, which the order layer
    /// reports as progress, so a long but expected timed-node wait is not flagged as a stall.
    /// </summary>
    private string WaitText(NodePlan plan)
    {
        var minutes = (int)Math.Ceiling(Math.Max(0, (plan.Window.Start - DateTimeOffset.UtcNow).TotalMinutes));
        if (!ReferenceEquals(plan, _waitTextPlan) || minutes != _waitTextMinutes)
        {
            _waitTextPlan    = plan;
            _waitTextMinutes = minutes;
            _waitText        = (_unavailableReason is { } skipped ? skipped + "；" : string.Empty)
              + $"等待限时点 {plan.Node.PlaceName} 于 {plan.Window.Start.ToLocalTime():HH:mm:ss} 出现（还有 {minutes} 分钟）";
        }

        return _waitText;
    }

    /// <summary>Travel status with whole-metre distance; the string is only rebuilt when the shown value can change.</summary>
    private string TravelText(string? placeName, float metres)
    {
        // Near a .5 boundary (or far away) float formatting may round differently from MathF.Round, so rebuild there.
        var fraction = metres - MathF.Floor(metres);
        var key = metres < 10_000f && MathF.Abs(fraction - 0.5f) > 0.01f
            ? MathF.Round(metres, MidpointRounding.AwayFromZero)
            : float.NaN;
        if (key == _travelMetres && ReferenceEquals(placeName, _travelPlace))
            return _travelText;

        _travelPlace  = placeName;
        _travelMetres = key;
        _travelText   = placeName == null ? $"移动到采集点（{metres:0}m）" : $"前往 {placeName}（{metres:0}m）";
        return _travelText;
    }

    private static float Horizontal(Vector3 a, Vector3 b)
        => Vector2.Distance(new Vector2(a.X, a.Z), new Vector2(b.X, b.Z));

    private void Enter(Phase phase, string status)
    {
        if (phase != _phase)
            _log.Information($"[RuriGather] {_phase} -> {phase}: {status}");
        if (phase is Phase.Plan or Phase.Prepare)
        {
            _teleportTries        = 0;
            _mountedTeleportTried = false;
            _mountedSince         = 0;
        }
        _phase          = phase;
        _phaseStartedAt = Environment.TickCount64;
        _deadline       = 0;
        _teleportSent   = false;
        _destination    = null;
        _stuckRetries   = 0;
        // Per-phase clocks: a value left over from the previous phase would make the new one
        // report "blocked", re-path, or give up at once.
        _blockedSince        = 0;
        _navIdleSince        = 0;
        _collectBlockedSince = 0;
        _arrivedWaypoint     = null;
        _quickOffTries       = 0;
        Status          = status;
    }

    private void Finish()
    {
        _log.Information($"[RuriGather] Target reached for {_item?.Name}.");
        Stop();
        Status = "已完成";
    }

    private int OwnedCount()
    {
        if (_wanted.Count <= 1)
            return _client.BagCount(_item!.ItemId, _item.Collectable);
        var total = 0;
        foreach (var id in _wanted)
            total += _client.BagCount(id, false);
        return total;
    }

    /// <summary>Ends the run with a reason; out of the Diadem first, so that nothing is left inside the duty.</summary>
    private void Fail(string reason)
    {
        if (_failure == null && _item != null && _phase != Phase.Idle && _client.TerritoryId == GatheringCatalog.DiademTerritory)
        {
            _log.Warning($"[RuriGather] {reason}（先退出云冠群岛）");
            _failure = reason;
            StartRoutine(new DiademLeaveRoutine(_client), Phase.Idle, finishAfter: true);
            return;
        }

        EndFailed(_failure ?? reason);
    }

    private void EndFailed(string reason)
    {
        _log.Warning($"[RuriGather] Stopped: {reason}");
        LastError = reason;
        Stop();
        Status = reason;
    }
}
