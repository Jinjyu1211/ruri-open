using System.Numerics;
using Ruri.Cosmic.Config;
using Ruri.Cosmic.Data;
using Ruri.Cosmic.Logic;

namespace Ruri.Cosmic.Runtime;

public sealed partial class CosmicEngine
{
    private const string GatheringAddon = "Gathering";
    private const string MasterpieceAddon = "GatheringMasterpiece";
    private const string PurifyAddon = "PurifyItemSelector";
    private const uint InfoReductionButton = 36;

    private Vector3? _stance;
    private RouteNode? _stanceNode;

    private void EndGatherTravel()
    {
        if (_navTarget.HasValue && _nav.IsRunning)
            _nav.Stop();
        _navTarget = null;
        _plan = null;
        _stance = null;
        _stanceNode = null;
        _jumpedForStuck = false;
    }
    private int _chargesAtNodeEntry;
    private uint _collectableItem;
    private ushort _collectableMission;
    private DateTime _awaitReductionUntil;
    private bool _gatherProfileWaitDone;
    private bool _nodeCounted;
    private DateTime _humanDelayUntil = DateTime.MinValue;
    private int _humanDelayCount;
    private readonly GatherPlanner.CollectableStallTracker _stall = new();
    private bool _wasExecutingGather;
    private SectorRecorder? _recorder;

    private void PlanGatherLoop()
    {
        if (_game.Condition(CosmicCondition.Gathering))
        {
            _queue.Enqueue("评分检查", LoopScoreCheck);
            _queue.EnqueueLong("节点采集", GatherAtNode);
            return;
        }

        var m = CurrentMission;
        if (m != null && m.Has(MissionTraits.Reduction))
            _queue.EnqueueLong("精选", () => ReductionStep(m));
        _queue.Enqueue("评分检查", LoopScoreCheck);
        _queue.Enqueue("准备", () =>
        {
            _collectableItem = 0;
            _skillUses.GreaterReachUses = 0;
            return StepStatus.Done;
        });
        _queue.Enqueue("采集食物", () => UseGatherFood(m));
        _queue.Enqueue("开任务最低 GP", () => WaitStartGp(m));
        if (!Config.Gathering.DisableNodeTravel)
            _queue.Enqueue("前往节点", MoveToNode, TimeSpan.FromMinutes(5));
        else
            _queue.Enqueue("等待玩家开节点", () => _game.Condition(CosmicCondition.Gathering) ? StepStatus.Done : StepStatus.Pending, StepQueue.LongTimeout);
    }

    private StepStatus WaitStartGp(MissionInfo? m)
    {
        if (m == null || _gatherProfileWaitDone)
            return StepStatus.Done;
        var profile = Config.GatherProfile(Config.MissionOrDefault(m.Id).GatherProfileId);
        if (profile.StartMissionMinGp < 0 || _game.Gp >= Math.Min(profile.StartMissionMinGp, _game.MaxGp))
        {
            _gatherProfileWaitDone = true;
            return StepStatus.Done;
        }

        return StepStatus.Pending;
    }

    private void LearnNodes(MissionInfo m)
    {
        if (m.GatherMarkerId == 0 || m.MarkerRadius <= 0 || !_throttle.Ready("learn-nodes", 1000))
            return;
        var found = _game.Objects(ObjectKindFilter.GatheringPoint)
            .Where(o => Dist2D(o.Position, m.MarkerX, m.MarkerZ) <= m.MarkerRadius + 10)
            .Select(o => (o.BaseId, o.Position))
            .ToArray();
        if (found.Length > 0 && Routes.Learn(m.GatherMarkerId, m.TerritoryId, m.FirstJob, found))
            _log.Info($"已记录任务区域 {m.GatherMarkerId} 的采集点（共 {Routes.Get(m.GatherMarkerId)?.Nodes?.Count ?? 0} 个）。");
    }

    private StepStatus MoveToNode()
    {
        var m = CurrentMission;
        if (m == null || State != CosmicState.GatherLoop && State != CosmicState.DualLoop)
            return StepStatus.Done;
        if (_game.Condition(CosmicCondition.Gathering) || _game.AddonReady(GatheringAddon) || _game.AddonReady(MasterpieceAddon))
        {
            EndGatherTravel();
            if (!_nodeCounted)
            {
                _nodes.Visited++;
                _nodeCounted = true;
            }

            return StepStatus.Done;
        }

        LearnNodes(m);
        if ((_recorder ??= new SectorRecorder(_nav)).Tick(Routes, m.GatherMarkerId) is { } recorded)
            Routes.Save(recorded);
        var route = Routes.Get(m.GatherMarkerId);
        if (route is not { HasNodes: true })
        {
            // No recorded nodes yet: go to the circle and wait for nodes to load (they are learned).
            var radius = Math.Max(5, m.MarkerRadius * 0.3f);
            if (Dist2D(_game.Position, m.MarkerX, m.MarkerZ) > radius)
                TravelTo(MarkerPoint(m), radius, inMission: true);
            else
            {
                EndGatherTravel();
                if (_throttle.Ready("no-route", 10000))
                    _log.Warn($"任务区域 {m.GatherMarkerId} 还没有采集点数据，正在区域中心等待节点加载。");
            }
            return StepStatus.Pending;
        }

        var raw = _game.Objects(ObjectKindFilter.GatheringPoint);
        var objects = _nodeObjects;
        objects.Clear();
        foreach (var x in raw)
            objects.Add((x.BaseId, x.Position, x.Targetable));
        var index = _nodes.Choose(route, _game.Position, objects, Config.Gathering.PreferNearestNode);
        var node = route.Nodes![index];
        // Learning can reorder the list without changing the selected index.
        if (!ReferenceEquals(node, _stanceNode))
        {
            EndGatherTravel();
            _stanceNode = node;
            _nodeCounted = false;
        }
        var obj = NodeCursor.Match(node, objects);
        if (obj is { Targetable: false })
        {
            EndGatherTravel();
            return StepStatus.Pending;
        }
        TryCordial(m);
        var distance = Vector3.Distance(_game.Position, node.Position.V);
        if (distance > 3.5f)
        {
            _stance ??= Config.Movement.RandomizeWaypoints
                ? SectorGeometry.Stance(node, _game.Position, Config.Gathering.SectorRange, _rng) + RandomOffset(Config.Movement.WaypointRadius)
                : SectorGeometry.Stance(node, _game.Position, Config.Gathering.SectorRange, _rng);
            TravelTo(_stance.Value, 3.5f, inMission: true, reference: node.Position.V);
            return StepStatus.Pending;
        }

        _stance = null;
        if (obj is not { Targetable: true } o)
        {
            // Depleted or not loaded: move on (a skipped node is not counted as visited).
            _nodes.Index = (index + 1) % route.Nodes.Count;
            EndGatherTravel();
            return StepStatus.Done;
        }

        if (_nav.IsRunning)
            _nav.Stop();
        if (_game.Condition(CosmicCondition.Mounted))
        {
            if (_throttle.Ready("dismount", 1000) && Live("下坐骑"))
                _game.UseGeneralAction(23);
            return StepStatus.Pending;
        }

        if (!_game.Condition(CosmicCondition.Jumping) && _throttle.Ready("node-interact", 800))
        {
            _chargesAtNodeEntry = _game.DutyActionCharges;
            if (Live("交互采集点"))
                _game.Interact(FindObjectId(raw, o));
        }

        return StepStatus.Pending;
    }

    private readonly List<(uint BaseId, Vector3 Position, bool Targetable)> _nodeObjects = [];

    private static ulong FindObjectId(IReadOnlyList<CosmicObject> objects, (uint BaseId, Vector3 Position, bool Targetable) o)
    {
        foreach (var x in objects)
            if (x.BaseId == o.BaseId && Vector3.DistanceSquared(x.Position, o.Position) < 0.25f)
                return x.ObjectId;
        return 0;
    }

    private Vector3 RandomOffset(float radius)
    {
        var a = _rng.NextDouble() * Math.PI * 2;
        var r = _rng.NextDouble() * Math.Clamp(radius, 0.5f, 1.0f);
        return new Vector3((float)(Math.Cos(a) * r), 0, (float)(Math.Sin(a) * r));
    }

    /// <summary>Inside the gathering window: one decision per call until the node closes.</summary>
    private StepStatus GatherAtNode()
    {
        var m = CurrentMission;
        if (m == null)
            return StepStatus.Done;
        if (!_game.Condition(CosmicCondition.Gathering))
        {
            _skillUses.GreaterReachUses = 0;
            _stall.Reset();
            if (m.Has(MissionTraits.Reduction))
                _awaitReductionUntil = _clock.UtcNow.AddSeconds(1);
            return StepStatus.Done;
        }

        if (!_nodeCounted)
        {
            _nodes.Visited++;
            _nodeCounted = true;
        }

        if (_game.Condition(CosmicCondition.ExecutingGatheringAction))
        {
            _wasExecutingGather = true;
            return StepStatus.Pending;
        }

        if (Config.Gathering.HumanDelay && !HumanDelayElapsed())
            return StepStatus.Pending;

        if (_game.AddonReady(MasterpieceAddon))
            return CollectableStep(m);

        if (!_game.AddonReady(GatheringAddon))
            return StepStatus.Pending;
        var node = _game.ReadNode();
        if (node == null)
            return StepStatus.Pending;

        // Collectable / reduction missions: enter the first collectable slot.
        if ((m.Has(MissionTraits.Collectable) || m.Has(MissionTraits.Reduction)) && node.Slots.FirstOrDefault(s => s.Collectable && s.Available) is { ItemId: > 0 } cs)
        {
            if (_throttle.Ready("gather-slot", 600) && Live("采集收藏品格"))
            {
                _chargesAtNodeEntry = Math.Max(_chargesAtNodeEntry, _game.DutyActionCharges);
                _collectableMission = m.Id;
                _collectableItem = cs.ItemId;
                _game.GatherSlot(cs.Index);
            }

            return StepStatus.Pending;
        }

        var settings = Config.MissionOrDefault(m.Id);
        var profile = Config.GatherProfile(settings.GatherProfileId);
        var generated = settings.GatherProfileId == 0 ? GatherPlanner.DefaultEnabled(m, SelectionMode) : null;
        var slot = GatherPlanner.ChooseSlot(node, m.GatherMinimums, Held, firstNonEmpty: m.IsDualClass);
        var greaterReach = _game.DutyActionId(1) == MissionCatalogBuilder.GreaterReachActionId
            || m.TemporaryActionId == MissionCatalogBuilder.GreaterReachActionId;
        var step = GatherPlanner.NextNormal(m, node, slot, SkillContext(), profile, generated, _skillUses, greaterReach);
        if (m.Has(MissionTraits.Reduction) && step.Kind == GatherStepKind.GatherSlot
            && node.Slots.FirstOrDefault(s => s.Index == step.Slot) is { ItemId: > 0 } selected)
        {
            _collectableMission = m.Id;
            _collectableItem = selected.ItemId;
        }
        return ExecuteGatherStep(step);
    }

    private bool HumanDelayElapsed()
    {
        if (!_wasExecutingGather)
            return true;
        if (_humanDelayUntil == DateTime.MinValue)
            _humanDelayUntil = _clock.UtcNow + TimeSpan.FromMilliseconds(_rng.Next(500, 1000));
        if (_clock.UtcNow < _humanDelayUntil)
            return false;
        _humanDelayUntil = DateTime.MinValue;
        if (++_humanDelayCount < 2)
            return false;
        _humanDelayCount = 0;
        _wasExecutingGather = false;
        return true;
    }

    private SkillContext SkillContext()
        => new()
        {
            Job = _game.JobId,
            Gp = _game.Gp,
            MaxGp = _game.MaxGp,
            Level = _game.JobLevel(_game.JobId),
            HasStatus = _game.HasStatus,
            ActionReady = _game.IsActionReady,
            ActionInfo = _game.ActionInfo,
        };

    private StepStatus ExecuteGatherStep(GatherStep step)
    {
        if (!_throttle.Ready("gather-input", 300))
            return StepStatus.Pending;
        switch (step.Kind)
        {
            case GatherStepKind.UseAction:
                if (Live("采集技能") && _game.UseAction(step.ActionId) && step.Skill is { } s)
                    _skillUses.Add(s);
                break;
            case GatherStepKind.UseDutyAction:
                if (Live("任务临时技能") && _game.UseGeneralAction(step.ActionId))
                    _skillUses.GreaterReachUses++;
                break;
            case GatherStepKind.GatherSlot:
                if (Live("采集"))
                    _game.GatherSlot(step.Slot);
                break;
            case GatherStepKind.Collect:
                if (Live("提交收藏品"))
                    _game.UseAction(step.ActionId);
                break;
        }

        return StepStatus.Pending;
    }

    private StepStatus CollectableStep(MissionInfo m)
    {
        var state = _game.ReadCollectable();
        if (state == null)
            return StepStatus.Pending;
        if (_game.CollectableItemId is var id && id != 0)
        {
            _collectableMission = m.Id;
            _collectableItem = id;
        }
        if (_wasExecutingGather)
        {
            _wasExecutingGather = false;
            _stall.ActionCompleted(state.Collectability, _clock.UtcNow);
        }

        var settings = Config.MissionOrDefault(m.Id);
        var alwaysHigh = m.IsMaster && settings.Goal == TurnInGoal.MasterGold;
        var step = GatherPlanner.NextCollectable(state, SkillContext(), _game.DutyActionCharges, _chargesAtNodeEntry, alwaysHigh, _stall.IsStalled(_clock.UtcNow));
        if (step.Kind == GatherStepKind.Collect)
            _stall.Reset();
        return ExecuteGatherStep(step);
    }

    // ---------------------------------------------------------------- reduction (精选)

    private StepStatus ReductionStep(MissionInfo m)
    {
        if (_game.CurrentMissionId != m.Id || _collectableMission != m.Id || _collectableItem == 0)
            return StepStatus.Done;
        if (_game.AddonReady("PurifyResult"))
        {
            if (_throttle.Ready("purify-result", 500) && Live("关闭精选结果"))
                _game.Callback("PurifyResult", true, -1);
            return StepStatus.Pending;
        }
        var hasItem = _game.HasReductionItem(_collectableItem);
        if (!hasItem && !_game.AddonReady(PurifyAddon))
            return _clock.UtcNow < _awaitReductionUntil ? StepStatus.Pending : StepStatus.Done;
        if (_game.Condition(CosmicCondition.Mounted))
        {
            if (_throttle.Ready("dismount", 1000) && Live("下坐骑"))
                _game.UseGeneralAction(23);
            return StepStatus.Pending;
        }

        if (_game.Condition(CosmicCondition.Occupied39))
            return StepStatus.Pending;

        if (!hasItem)
        {
            if (_game.AddonReady(PurifyAddon))
            {
                if (_throttle.Ready("purify-close", 500) && Live("关闭精选窗"))
                    _game.Callback(PurifyAddon, true, -1);
                return StepStatus.Pending;
            }

            _collectableItem = 0;
            var verdict = ScoreVerdictNow(m, out var ready);
            if (ready)
                ApplyVerdict(m, verdict);
            return StepStatus.Done;
        }

        if (_game.AddonReady(PurifyAddon))
        {
            if (!_game.IsBusy && _throttle.Ready("purify", 1500) && Live("精选")
                && _game.ReduceMissionItem(_collectableItem))
                _log.Info($"任务 {m.Id} 精选收藏品 {_collectableItem}。");
            return StepStatus.Pending;
        }

        if (_game.AddonReady(MissionInfoAddon))
        {
            if (_throttle.Ready("purify-open", 1000) && Live("打开精选窗")
                && !_game.ClickButton(MissionInfoAddon, InfoReductionButton) && !_game.IsBusy)
                _game.UseGeneralAction(21);
            return StepStatus.Pending;
        }

        EnsureMissionInfo();
        return StepStatus.Pending;
    }


    // ---------------------------------------------------------------- cordial / food

    private void TryCordial(MissionInfo m)
    {
        var g = Config.Gathering;
        if (!g.AutoCordial || _game.IsBusy || m.Rank < g.CordialMinRank || _game.Gp > g.CordialGpThreshold)
            return;
        if (!_game.IsItemReady(12669, false) || !_throttle.Ready("cordial", 2000))
            return;
        var pick = GatherPlanner.ChooseCordial(_game.Gp, _game.MaxGp, g.ReverseCordialPriority, g.PreventCordialOvercap,
            (id, hq) => _game.ItemCount(id, hq) > 0);
        if (pick is { } c && Live("强心剂"))
            _game.UseItem(c.ItemId, c.Hq);
    }

    private StepStatus UseGatherFood(MissionInfo? m)
    {
        var g = Config.Gathering;
        if (m == null || !g.UseFood || g.FoodId == 0 || m.Rank < g.FoodMinRank || _game.HasStatus(GatherStatus.WellFed))
            return StepStatus.Done;
        if (!_throttle.Ready("gather-food", 3000))
            return StepStatus.Done;
        var hq = _game.ItemCount(g.FoodId, true) > 0;
        if ((hq || _game.ItemCount(g.FoodId, false) > 0) && Live("采集食物"))
            _game.UseItem(g.FoodId, hq);
        return StepStatus.Done;
    }
}
