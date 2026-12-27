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
    private int _stableTicks;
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
            return StepStatus.Done;

        if (_game.Condition(CosmicCondition.Fishing))
        {
            _stableTicks = 0;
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

        if (_fisher.IsRunning && _fisher.Fault is { } fault)
        {
            _log.Warn($"钓鱼引擎：{fault}");
            _fisher.Stop();
        }

        // Fishing just ended: back to the score check.
        if (_fishSpotLearned)
        {
            _fishSpotLearned = false;
            return StepStatus.Done;
        }

        if (_stableTicks < 2)
        {
            if (_throttle.Ready("fish-stable", 200))
                _stableTicks++;
            return StepStatus.Pending;
        }

        if (_game.Condition(CosmicCondition.Mounted) || _game.Condition(CosmicCondition.Jumping))
        {
            if (_game.Condition(CosmicCondition.Mounted) && _throttle.Ready("dismount", 1000) && Live("下坐骑"))
                _game.UseGeneralAction(23);
            return StepStatus.Pending;
        }

        if (_game.IsBusy || _game.Condition(CosmicCondition.ExecutingGatheringAction))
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
        if (bait != 0 && _game.CurrentBait != bait && _throttle.Ready("bait", 1000) && Live("换饵"))
            _fisher.ChangeBait(bait);

        var collectable = m.Has(MissionTraits.Collectable);
        if (collectable && !_game.HasStatus(GatherStatus.CollectorsGlove))
        {
            if (_throttle.Ready("glove", 1000) && _game.IsActionReady(CollectorsGloveAction) && Live("收藏品采集"))
                _game.UseAction(CollectorsGloveAction);
            return StepStatus.Pending;
        }

        // At a recorded spot: face its water point first (within its tolerance).
        if (FishingSpots.Get(m.GatherMarkerId)?.Spots.FirstOrDefault(s => Vector3.Distance(s.Stand.V, _game.Position) <= 2) is { } spot
            && _spotFaceTries < 10
            && MathF.Abs(MathF.IEEERemainder(spot.Heading - _game.Rotation, MathF.Tau)) > Math.Max(0.05f, spot.Tolerance))
        {
            if (_throttle.Ready("face-spot", 300) && Live("转向钓位"))
            {
                _spotFaceTries++;
                _game.FaceHeading(spot.Heading);
            }

            return StepStatus.Pending;
        }

        if (_game.CanCast())
        {
            if (_nav.IsRunning)
                _nav.Stop();
            if (_throttle.Ready("fish-start", 500) && Live("开始钓鱼"))
            {
                if (!_fisher.TryStart(m, bait, collectable, out var detail) && _throttle.Ready("fish-fail", 3000))
                    _log.Warn($"钓鱼启动失败：{detail}");
            }

            return StepStatus.Pending;
        }

        if (_game.FindCastableHeading(out var heading))
        {
            if (_throttle.Ready("face", 300) && Live("转向水面"))
                _game.FaceHeading(heading);
            return StepStatus.Pending;
        }

        return MoveToNextFishingSpot(m);
    }

    private StepStatus MoveToNextFishingSpot(MissionInfo m)
    {
        var pos = _game.Position;
        if (_fishTarget is { } t && Vector3.Distance(t, pos) > 3)
        {
            TravelTo(t, 2, inMission: true);
            return StepStatus.Pending;
        }

        Vector3? next = null;
        if (FishingSpotStore.Personal(Config, m) is { } personal && Vector3.Distance(personal.Position, pos) > 3)
            next = personal.Position;
        else if (FishingSpots.Get(m.GatherMarkerId) is { Spots.Count: > 0 } area)
            next = FishingSpotStore.NextSpot(area, pos)?.Stand.V;

        if (next == null)
        {
            // No recorded spot: probe the shore of the mission circle (learned once a cast works).
            var angle = (float)(_rng.NextDouble() * Math.PI * 2);
            var radius = Math.Max(5, m.MarkerRadius * 0.8f);
            var probe = new Vector3(m.MarkerX + MathF.Cos(angle) * radius, pos.Y, m.MarkerZ + MathF.Sin(angle) * radius);
            next = _nav.NearestPoint(probe, 15, 50) ?? probe;
        }

        _fishTarget = next;
        if (Vector3.Distance(next.Value, pos) <= 3)
        {
            _fishTarget = null;
            if (_throttle.Ready("no-cast", 5000))
                _log.Warn("当前位置找不到可抛竿的朝向，换一个钓位。");
        }

        return StepStatus.Pending;
    }
}
