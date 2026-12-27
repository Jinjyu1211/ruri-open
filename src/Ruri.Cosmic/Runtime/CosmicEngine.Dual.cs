using Ruri.Cosmic.Data;
using Ruri.Cosmic.Logic;

namespace Ruri.Cosmic.Runtime;

public sealed partial class CosmicEngine
{
    private void PlanDualLoop()
    {
        if (_crafter.IsBusy)
            _queue.EnqueueLong("等待求解器", WaitCrafter);
        _queue.Enqueue("评分检查", LoopScoreCheck);
        _queue.EnqueueLong("双职决策", DualStep);
    }

    private StepStatus DualStep()
    {
        var m = CurrentMission;
        if (m == null)
            return StepStatus.Done;
        if (LeftoverStep(m, finish: true) is { } leftover)
            return leftover;
        var settings = Config.MissionOrDefault(m.Id);
        var decision = DualClassPlanner.Next(m, settings.Goal, Held, _crafter.IsBusy);
        switch (decision.Action)
        {
            case DualAction.Wait:
                return StepStatus.Pending;
            case DualAction.Abandon:
                _log.Info($"任务 {m} 的宇宙货箱已用完，进入放弃流程。");
                SetState(CosmicState.Abandon);
                return StepStatus.Done;
            case DualAction.Craft:
                return DualCraft(m, decision.Pieces);
            default:
                return DualGather(m);
        }
    }

    private StepStatus DualCraft(MissionInfo m, int pieces)
    {
        if (_game.AddonReady(GatheringAddon))
        {
            if (_throttle.Ready("close-gathering", 500) && Live("关闭采集窗"))
                _game.Callback(GatheringAddon, true, -1);
            return StepStatus.Pending;
        }

        if (_game.Condition(CosmicCondition.Fishing))
        {
            if (_throttle.Ready("quit-fish", 2000) && Live("收竿"))
                _game.UseAction(QuitFishingAction);
            return StepStatus.Pending;
        }

        if (_game.Condition(CosmicCondition.Gathering))
            return StepStatus.Pending;
        var job = CraftJobFor(m);
        if (SwitchJobStep(job, 500) != StepStatus.Done)
            return StepStatus.Pending;

        var product = m.Products[0];
        var count = Math.Max(1, Math.Min(pieces, product.CraftableCount(Held)));
        if (!StartCraft(m, product, count))
            return StepStatus.Pending;
        _queue.Clear();
        _queue.EnqueueLong("等待求解器", WaitCrafter);
        return StepStatus.Done;
    }

    private StepStatus DualGather(MissionInfo m)
    {
        if (_game.AddonReady("WKSRecipeNotebook") || _game.Condition(CosmicCondition.PreparingToCraft))
        {
            if (_game.AddonReady("WKSRecipeNotebook") && _throttle.Ready("close-notebook", 500) && Live("关闭制作笔记"))
                _game.Callback("WKSRecipeNotebook", true, -1);
            return StepStatus.Pending;
        }

        if (_game.Condition(CosmicCondition.Crafting))
            return StepStatus.Pending;

        var gatherJob = m.FirstJob;
        if (SwitchJobStep(gatherJob, 500) != StepStatus.Done)
            return StepStatus.Pending;

        var e = Effective;
        if (e.SelfRepairGatherer && !e.NpcRepair && HubPlanner.NeedsRepair(_game.LowestGearCondition(false), e.RepairThreshold)
            && Held(MoonRegistry.DarkMatterItemId) > 0)
        {
            _queue.Clear();
            EnqueueSelfRepairSteps();
            return StepStatus.Done;
        }

        _queue.Clear();
        if (CosmicJobs.IsFisher(gatherJob))
        {
            _queue.EnqueueLong("钓鱼", FishStep);
        }
        else if (_game.Condition(CosmicCondition.Gathering))
        {
            _queue.EnqueueLong("节点采集", GatherAtNode);
        }
        else
        {
            _queue.Enqueue("前往节点", MoveToNode, TimeSpan.FromMinutes(5));
            _queue.EnqueueLong("节点采集", () => _game.Condition(CosmicCondition.Gathering) ? GatherAtNode() : StepStatus.Done);
        }

        return StepStatus.Done;
    }
}
