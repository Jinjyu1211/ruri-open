using Ruri.Cosmic.Config;
using Ruri.Cosmic.Data;
using Ruri.Cosmic.Logic;

namespace Ruri.Cosmic.Runtime;

public sealed partial class CosmicEngine
{
    private int _craftDelayTicks;
    private readonly Dictionary<uint, int> _confirmedProducts = [];
    private int _pendingProductCount;

    private int ProductCount(uint itemId)
        => Math.Max(_game.MissionProductCount(itemId) ?? Held(itemId),
            _confirmedProducts.GetValueOrDefault(itemId));

    private CraftDecision NextCraft(MissionInfo m)
        => CraftPlanner.Next(m, Held, m.Products.Count > 1 ? ProductCount : null);
    private DateTime _craftConditionSince = DateTime.MinValue;
    private bool _craftConditionSeen;
    private static readonly TimeSpan CraftStallTimeout = TimeSpan.FromMinutes(3);

    /// <summary>Crafts in a row that ended with an error before the run stops instead of retrying forever.</summary>
    internal const int MaxCraftFailuresInARow = 5;
    private int _craftFailures;
    private bool _craftResultPending;

    /// <summary>The last craft order and whether it failed (what a synthesis left open belongs to).</summary>
    private (ushort Mission, CraftRecipeInfo? Recipe, bool Failed) _lastCraft;

    /// <summary>
    /// Before giving a mission up for lack of materials: the product and the rating arrive a moment
    /// after the synthesis ends. Longer without any rating, because then the mission would be abandoned.
    /// </summary>
    private static readonly TimeSpan OutOfMaterialsSettle = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan OutOfMaterialsSettleUnrated = TimeSpan.FromSeconds(5);
    private DateTime? _outOfMaterialsSince;

    /// <summary>How long after a craft order the inventory and the rating may still be the old ones.</summary>
    private static readonly TimeSpan CraftResultSettle = TimeSpan.FromSeconds(1);
    private DateTime _craftEndedAt = DateTime.MinValue;

    /// <summary>This mission's crafts aimed for quality, and whether the targets included full quality already.</summary>
    private bool _craftAimed;
    private bool _craftTopTarget;
    private (ushort Mission, uint Score, MissionRank Rank) _loggedScore;

    private void PlanCraftLoop()
    {
        if (_crafter.IsBusy)
            _queue.EnqueueLong("等待求解器（重入）", WaitCrafter);
        _queue.Enqueue("评分检查", LoopScoreCheck);
        _queue.Enqueue("制作数量决策", CraftDecideAndStart);
        _queue.EnqueueLong("等待制作完成", WaitCrafter);
    }

    private StepStatus CraftDecideAndStart()
    {
        if (State != CosmicState.CraftLoop)
            return StepStatus.Done;
        var m = CurrentMission;
        if (m == null)
        {
            SetState(CosmicState.StartCheck);
            return StepStatus.Done;
        }

        if (_crafter.IsBusy)
            return StepStatus.Pending;

        if (LeftoverStep(m, finish: true) is { } leftover)
            return leftover;

        // Nothing left to craft needs no humanised delay, only the time the result takes to show.
        if (NextCraft(m).Kind == CraftDecisionKind.OutOfMaterials)
        {
            _craftDelayTicks = 0;
            return OutOfMaterials(m);
        }

        _outOfMaterialsSince = null;

        // Humanised dispatch: count "craft delay" periods (3 by default) before sending.
        var delayMs = Config.Safety.CraftDelay ? Math.Clamp(Config.Safety.CraftDelayMs, 500, 5000) : 25;
        if (_throttle.Ready("craft-delay", delayMs))
            _craftDelayTicks++;
        if (_craftDelayTicks < 3)
            return StepStatus.Pending;

        // The last craft's product and rating show a moment late: decide on neither before they can.
        if (_clock.UtcNow - _craftEndedAt < CraftResultSettle)
            return StepStatus.Pending;
        var verdict = ScoreVerdictNow(m, out var ready);
        if (!ready)
            return StepStatus.Pending;
        if (ApplyVerdict(m, verdict))
        {
            _craftDelayTicks = 0;
            return StepStatus.Done;
        }

        var decision = NextCraft(m);
        switch (decision.Kind)
        {
            case CraftDecisionKind.OutOfMaterials:
                return StepStatus.Pending;
            case CraftDecisionKind.Nothing:
                SetState(CosmicState.Manual);
                return StepStatus.Done;
        }

        _craftDelayTicks = 0;
        return StartCraft(m, decision.Recipe!, decision.Count) ? StepStatus.Done : StepStatus.Pending;
    }

    private StepStatus OutOfMaterials(MissionInfo m)
    {
        var now = _clock.UtcNow;
        _outOfMaterialsSince ??= now;
        var verdict = ScoreVerdictNow(m, out var ready);
        if (ready && ApplyVerdict(m, verdict))
            return StepStatus.Done;
        var settle = _game.CurrentRank == MissionRank.None ? OutOfMaterialsSettleUnrated : OutOfMaterialsSettle;
        if (now - _outOfMaterialsSince < settle)
            return StepStatus.Pending;
        _outOfMaterialsSince = null;
        _log.Info($"任务 {m} 材料已不足以继续制作，进入放弃流程（有评级会先交付）。");
        SetState(CosmicState.Abandon);
        return StepStatus.Done;
    }

    /// <summary>Score and rating once per change, with the thresholds (what one craft was worth shows as the difference).</summary>
    private void LogScore(MissionInfo m)
    {
        var now = (m.Id, _game.CurrentScore, _game.CurrentRank);
        if (!m.HasCrafterJob || now == _loggedScore)
            return;
        _loggedScore = now;
        _log.Info($"任务 {m} 得分 {now.CurrentScore}（铜 {m.BronzeScore} / 银 {m.SilverScore} / 金 {m.GoldScore}），评级 {now.CurrentRank}。");
    }

    private IReadOnlyList<int> QualityTargets(MissionInfo m, CraftRecipeInfo recipe)
    {
        var settings = Config.MissionOrDefault(m.Id);
        var strategy = CraftPlanner.Resolve(recipe, settings, Effective, SelectionMode).Strategy;
        return CraftQuality.Targets(recipe, settings.Goal, strategy, settings.Stats.AimMax).Select(static t => t.Quality).ToArray();
    }

    /// <summary>
    /// A rated completion of a mission whose crafts aimed for quality. Below gold although no target was
    /// full quality: the tiers are worth less than expected, so the next run tries full quality first.
    /// </summary>
    private void NoteAimedResult(MissionInfo m, MissionSettings settings, TurnInTier tier)
    {
        if (_craftAimed && !_craftTopTarget && settings.Goal == TurnInGoal.Gold && tier is TurnInTier.Bronze or TurnInTier.Silver
            && !settings.Stats.AimMax)
        {
            settings.Stats.AimMax = true;
            _log.Info($"任务 {m} 做到收藏价值目标档仍未到金，下次先试满品质。");
        }
    }

    private bool StartCraft(MissionInfo m, CraftRecipeInfo recipe, int count, bool completionOnly = false)
    {
        if (!Live("下发制作"))
            return false;
        if (SwitchJobStep(CraftJobFor(m), 500) != StepStatus.Done)
            return false;
        var settings = Config.MissionOrDefault(m.Id);
        var profile = CraftPlanner.Resolve(recipe, settings, Effective, SelectionMode);
        settings.Recipes.TryGetValue(recipe.RecipeId, out var rs);
        var request = new CraftRequest(recipe.RecipeId, recipe.ItemId, count, recipe.IsCollectable || m.Has(MissionTraits.Collectable),
            recipe.IsExpert, profile, rs?.TemporaryActionMaxUses ?? -1, rs?.MaterialMiracleMinStep ?? -1, m.TemporaryActionId)
        {
            QualityTargets = completionOnly ? [] : QualityTargets(m, recipe),
        };
        var pendingCount = m.Products.Count > 1 && m.Products.Contains(recipe)
            ? ProductCount(recipe.ItemId) + count : 0;
        if (!_crafter.TryStart(request, out var detail))
        {
            if (_throttle.Ready("craft-start-fail", 3000))
                _log.Warn($"制作下发失败：{detail}");
            return false;
        }

        _craftConditionSince = _clock.UtcNow;
        _craftConditionSeen = false;
        _pendingProductCount = pendingCount;
        _craftResultPending = true;
        _lastCraft = (m.Id, recipe, false);
        _outOfMaterialsSince = null;
        if (request.QualityTargets.Count > 0)
        {
            _craftAimed = true;
            _craftTopTarget &= request.QualityTargets[0] >= recipe.Quality;
        }

        var targets = request.QualityTargets.Count == 0 ? "仅进展" : string.Join("/", request.QualityTargets);
        _log.Info($"制作 {recipe.ItemId} × {count}（配方 {recipe.RecipeId}），策略 {profile.Strategy}，品质目标 {targets}。");
        return true;
    }

    private byte CraftJobFor(MissionInfo m) => m.Jobs.FirstOrDefault(CosmicJobs.IsCrafter);

    /// <summary>Wait for the solver to go idle, keeping the info window open; fail closed on a stalled craft state.</summary>
    private StepStatus WaitCrafter()
    {
        EnsureMissionInfo();
        if (_crafter.IsBusy)
        {
            var crafting = _game.Condition(CosmicCondition.Crafting) || _game.Condition(CosmicCondition.PreparingToCraft);
            // An action in progress is progress too: several crafts in a row never leave the crafting state.
            if (crafting != _craftConditionSeen || _game.Condition(CosmicCondition.ExecutingCraftingAction))
            {
                _craftConditionSeen = crafting;
                _craftConditionSince = _clock.UtcNow;
            }
            else if (_clock.UtcNow - _craftConditionSince > CraftStallTimeout)
            {
                _crafter.Stop();
                StopWithNotice("制作状态长时间没有变化，已停止以免卡死。");
            }

            return StepStatus.Pending;
        }

        var error = _crafter.LastError;
        if (error is { } err && _throttle.Ready("craft-err", 2000))
            _log.Warn($"制作结束：{err}");
        if (_craftResultPending)
        {
            if (error == null && _pendingProductCount > 0 && _lastCraft.Mission == _game.CurrentMissionId
                && _lastCraft.Recipe is { } product)
            {
                _confirmedProducts[product.ItemId] = _pendingProductCount;
                _log.Info($"任务 {_lastCraft.Mission} 已完成物品 {product.ItemId}，累计 {_pendingProductCount}/{product.Required}。");
            }
            _pendingProductCount = 0;
            _craftResultPending = false;
            _craftEndedAt = _clock.UtcNow;
            _lastCraft.Failed = error is not null;
            // Finishing what a failed craft left open is part of that failure, not another one.
            if (error is null)
                _craftFailures = 0;
            else if (!_leftoverCraft)
                _craftFailures++;
            _leftoverCraft = false;
            if (_craftFailures >= MaxCraftFailuresInARow)
            {
                _craftFailures = 0;
                StopWithNotice($"制作连续失败 {MaxCraftFailuresInARow} 次，已停止：{error}");
            }
        }

        return StepStatus.Done;
    }
}
