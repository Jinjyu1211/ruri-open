using System.Numerics;
using Ruri.Cosmic.Data;
using Ruri.Cosmic.Logic;

namespace Ruri.Cosmic.Runtime;

public sealed partial class CosmicEngine
{
    private const uint CollectorsGloveAction = 4101;
    private const uint MultiHookAction = 42059;
    private const uint MultiHookStatus = 4414;
    private int _yesnoSeen;
    private DateTime? _stillSince;
    private DateTime? _castCheckSince;
    private bool _fishStarted;
    private bool _fishRelocated;

    private void ResetFishingTravel()
    {
        _stillSince = _castCheckSince = null;
        _fishStarted = _fishRelocated = _fishSpotLearned = false;
        _spotFaceTries = _yesnoSeen = 0;
        _fishTarget = null;
    }

    private StepStatus ManualFishing(string reason)
    {
        _game.PrintError($"钓鱼转为手动：{reason}");
        _log.Warn(reason);
        if (_fisher.IsRunning)
            _fisher.Stop();
        SetState(CosmicState.Manual);
        return StepStatus.Done;
    }
    private Vector3? _fishTarget;
    private bool _fishSpotLearned;
    private int _spotFaceTries;

    private void PlanFishLoop()
    {
        var m = CurrentMission;
        _queue.Enqueue("评分检查", LoopScoreCheck);
        _queue.Enqueue("采集食物", () => UseGatherFood(m));
        _queue.EnqueueLong("钓鱼", FishStep);
    }

    /// <summary>First bait the player holds: the mission strategy's baits, then any moon bait.</summary>
    private uint ChooseBait(MissionInfo m)
    {
        var strategy = FishingStrategies.For(m.Id);
        if (strategy?.PreferredBait(Held) is { } b and > 0)
            return b;
        foreach (var bait in Catalog.BaitItemIds)
            if (Held(bait) > 0)
                return bait;
        return 0;
    }

    private bool HasAnyMoonBait() => Catalog.BaitItemIds.Count == 0 || Catalog.BaitItemIds.Any(b => Held(b) > 0);

    private StepStatus FishStep()
    {
        var m = CurrentMission;
        if (m == null)
        {
            SetState(CosmicState.StartCheck);
            return StepStatus.Done;
        }

        if (_fisher is MissFisherRouter mf)
        {
            if (mf.Owned)
            {
                _fishStarted = true;
                if (_game.Condition(CosmicCondition.Fishing)) mf.CastObserved();
            }
            if (mf.RetryBeforeCast && !_game.Condition(CosmicCondition.Fishing))
            {
                mf.PrepareRetry();
                _fishStarted = false;
                _fishRelocated = true;
                _stillSince = _castCheckSince = null;
            }
            if (!_fishStarted && !mf.Owned && mf.BlockReason(m) is { } blocked)
                return ManualFishing(blocked);
            if (mf.ExternalBusy)
                return ManualFishing("检测到其他 MF 会话，请先手动停止。");
            if (_fishStarted && mf.Fault is { } error)
            {
                if (!m.IsDualClass)
                {
                    var result = ScoreVerdictNow(m, out var readyNow);
                    if (readyNow && ApplyVerdict(m, result)) return StepStatus.Done;
                }
                else if (DualClassPlanner.FishingDone(m, Config.MissionOrDefault(m.Id).Goal, Held))
                {
                    mf.Stop();
                    ResetFishingTravel();
                    return StepStatus.Done;
                }
                return ManualFishing(error);
            }
            if (mf.Owned && !_game.Condition(CosmicCondition.Fishing))
            {
                if (m.IsDualClass && DualClassPlanner.FishingDone(m, Config.MissionOrDefault(m.Id).Goal, Held))
                {
                    mf.Stop();
                    ResetFishingTravel();
                    return StepStatus.Done;
                }
                if (!m.IsDualClass && _throttle.Ready("fish-score", 2000))
                {
                    var result = ScoreVerdictNow(m, out var readyNow);
                    if (readyNow && ApplyVerdict(m, result)) return StepStatus.Done;
                }
                return StepStatus.Pending;
            }
        }

        if (_game.Condition(CosmicCondition.Fishing))
        {
            if (_fishTarget != null)
                EndGatherTravel();
            _stillSince = _castCheckSince = null;
            _fishTarget = null;
            _spotFaceTries = 0;
            if (!_fishSpotLearned && _fisher.IsRunning)
            {
                _fishSpotLearned = true;
                var face = _game.Position + new Vector3(MathF.Sin(_game.Rotation), 0, MathF.Cos(_game.Rotation)) * 10;
                FishingSpots.Learn(m, _game.Position, face);
            }

            // Mission temporary action 加钩 (doubles the next catch): keep it up while charges last.
            if (m.TemporaryActionId == MultiHookAction && !_game.HasStatus(MultiHookStatus) && _game.DutyActionCharges > 0
                && _throttle.Ready("multihook", 3000))
            {
                var slot = _game.DutyActionId(0) == MultiHookAction ? 0 : _game.DutyActionId(1) == MultiHookAction ? 1 : -1;
                if (slot >= 0 && Live("加钩"))
                    _game.UseGeneralAction(CosmicGatherActions.DutyActionSlot1 + (uint)slot);
            }

            if (_game.AddonReady("SelectYesno"))
            {
                if (_throttle.Ready("fish-yesno", 250) && ++_yesnoSeen >= 2 && Live("确认收藏品"))
                {
                    _game.SelectYesno(true);
                    _yesnoSeen = 0;
                }
            }
            else
            {
                _yesnoSeen = 0;
            }

            if (m.IsDualClass)
            {
                if (DualClassPlanner.FishingDone(m, Config.MissionOrDefault(m.Id).Goal, Held))
                {
                    _fisher.Stop();
                    _fishStarted = false;
                    if (_throttle.Ready("quit-fish", 2000) && Live("收竿"))
                        _game.UseAction(QuitFishingAction);
                }
            }
            else if (_throttle.Ready("fish-score", 2000))
            {
                // The fisher keeps casting; the score decides when to stop.
                var verdict = ScoreVerdictNow(m, out var ready);
                if (ready && verdict is ScoreVerdict.TurnIn or ScoreVerdict.Abandon)
                {
                    _fisher.Stop();
                    ApplyVerdict(m, verdict);
                    return StepStatus.Done;
                }
            }

            return StepStatus.Pending;
        }

        if (_fisher is not MissFisherRouter && (_fishStarted || _fisher.IsRunning) && _fisher.Fault is { } fault)
            return ManualFishing(fault);

        if (_fishSpotLearned)
        {
            _fishSpotLearned = false;
            return StepStatus.Done;
        }

        // The in-place fisher owns the interval before the first cast and between casts.
        if (_fisher.IsRunning)
            return StepStatus.Pending;
        if (_fishStarted)
            return ManualFishing("钓鱼引擎已停止，请检查钓位和鱼饵。");

        if (_fishTarget is { } target)
        {
            if (Vector3.Distance(target, _game.Position) > 1.5f)
            {
                TravelTo(target, 1.5f, inMission: true);
                return StepStatus.Pending;
            }
            _fishTarget = null;
            EndGatherTravel();
        }
        if (_nav.IsRunning)
        {
            _nav.Stop();
            _stillSince = null;
            return StepStatus.Pending;
        }
        if (_game.Condition(CosmicCondition.Mounted) || _game.Condition(CosmicCondition.Jumping))
        {
            _stillSince = null;
            if (_game.Condition(CosmicCondition.Mounted) && _throttle.Ready("dismount", 1000) && Live("下坐骑"))
                _game.UseGeneralAction(23);
            return StepStatus.Pending;
        }

        if (_game.IsMoving || _game.IsBusy || _game.Condition(CosmicCondition.ExecutingGatheringAction))
        {
            _stillSince = _castCheckSince = null;
            return StepStatus.Pending;
        }
        _stillSince ??= _clock.UtcNow;
        if (_clock.UtcNow - _stillSince.Value < TimeSpan.FromMilliseconds(600))
            return StepStatus.Pending;

        if (SwitchJobStep(CosmicJobs.Fisher, 500) != StepStatus.Done)
            return StepStatus.Pending;

        if (!HasAnyMoonBait())
        {
            _log.Warn("背包里没有任何月面鱼饵，进入放弃流程。");
            _fisher.Stop();
            SetState(CosmicState.Abandon);
            return StepStatus.Done;
        }

        var bait = ChooseBait(m);
        if (bait != 0 && _game.CurrentBait != bait)
        {
            if (_clock.UtcNow - _stillSince.Value > TimeSpan.FromSeconds(8))
                return ManualFishing($"未能确认鱼饵 {bait}，请检查背包。");
            if (_throttle.Ready("bait", 1000) && Live("换饵"))
                _fisher.ChangeBait(bait);
            return StepStatus.Pending;
        }

        var collectable = m.Has(MissionTraits.Collectable);
        if (collectable && !_game.HasStatus(GatherStatus.CollectorsGlove))
        {
            if (_throttle.Ready("glove", 1000) && _game.IsActionReady(CollectorsGloveAction) && Live("收藏品采集"))
                _game.UseAction(CollectorsGloveAction);
            return StepStatus.Pending;
        }

        _castCheckSince ??= _clock.UtcNow;
        var elapsed = _clock.UtcNow - _castCheckSince.Value;
        if (_game.IsActionReady(Ruri.Fishing.FishingActions.Cast))
        {
            if (_throttle.Ready("fish-start", 1000) && Live("开始钓鱼"))
            {
                if (!_fisher.TryStart(m, bait, collectable, out var detail))
                    return ManualFishing($"钓鱼启动失败：{detail}");
                _fishStarted = true;
            }
            return StepStatus.Pending;
        }

        var area = FishingSpots.Get(m.GatherMarkerId);
        if (area?.Territory != m.TerritoryId)
            area = null;
        var pos = _game.Position;
        if (elapsed < TimeSpan.FromSeconds(6))
        {
            if (!_throttle.Ready("face", 500))
                return StepStatus.Pending;
            var spot = area?.Spots.FirstOrDefault(s => Vector3.Distance(s.Stand.V, pos) <= 3);
            if (spot != null && _spotFaceTries++ < 2
                && MathF.Abs(MathF.IEEERemainder(spot.Heading - _game.Rotation, MathF.Tau)) > Math.Max(0.05f, spot.Tolerance))
            {
                if (Live("转向钓位"))
                    _game.FaceHeading(spot.Heading);
            }
            else if (!_game.CanCast() && _game.FindCastableHeading(out var heading) && Live("转向水面"))
                _game.FaceHeading(heading);
            return StepStatus.Pending;
        }

        // Never probe random shore positions or cycle through the same set of spots.
        if (!_fishRelocated && !_game.CanCast() && !_game.FindCastableHeading(out _))
        {
            var personal = FishingSpotStore.Personal(Config, m);
            var next = personal?.Position;
            if (personal == null && area != null)
                next = area.Spots.Select(s => s.Stand.V)
                    .Where(p => Vector3.Distance(p, pos) > 1.5f)
                    .OrderBy(p => Vector3.DistanceSquared(p, pos))
                    .Select(p => (Vector3?)p).FirstOrDefault();
            if (next is { } destination && Vector3.Distance(destination, pos) > 1.5f)
            {
                _fishRelocated = true;
                _fishTarget = destination;
                _stillSince = _castCheckSince = null;
                _spotFaceTries = 0;
                _log.Info($"任务 {m.Id} 当前无可抛竿方向，前往已记录钓位 {destination}。");
                return StepStatus.Pending;
            }
        }
        return ManualFishing($"任务 {m.Id} 的抛竿技能仍不可用，请检查面向、鱼饵和技能状态。");
    }
}
