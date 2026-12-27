using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Ruri.Core.Crafting;
using Ruri.Core.Interfaces;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;
using Ruri.Crafting.Solvers;
using Ruri.Ui.Lumin;
using Ruri.Ui.Policy;

namespace Ruri.Windows;

// 诊断 → 求解器: offline solve of the selected item (never sends game actions).
public sealed partial class MainWindow
{
    private static readonly SolverGoalKind[] SolverGoals = Enum.GetValues<SolverGoalKind>();
    private static readonly RiskProfile[] RiskProfiles = Enum.GetValues<RiskProfile>();

    // Offline solve preview (background, cancellable, generation-guarded).
    private readonly SolverRouter _solverRouter = new();
    private volatile SolverResult? _solverResult;
    private volatile string? _solveError;
    private volatile bool _solverRunning;
    private long _solveGeneration;
    private CancellationTokenSource? _solveCts;
    private int _solveGoalKind;
    private int _solveRiskProfile;
    private bool _solveAllowStochastic;
    private int _solveMonteCarloRounds;

    private void DrawSolverPreview()
    {
        var selected = _selectedItem;
        if (selected == null)
        {
            if (LuminFeedback.EmptyState(
                    "先在订单页选择物品",
                    "在“工作台 → 订单”搜索并选择一个可制作物品，这里会显示离线求解预览。",
                    FontAwesomeIcon.Brain,
                    "去选择物品",
                    "solver-empty",
                    FontAwesomeIcon.Search))
            {
                ShowWorkspaceTab(WorkspaceOrders);
            }

            return;
        }

        var craft = BuildPreviewCraft(selected);
        if (craft == null)
        {
            LuminFeedback.Banner("solver-context", LuminTone.Warn, "无法构建求解上下文：配方数据未就绪、物品不可制作或角色属性不可用。");
            return;
        }

        using (LuminLayout.Card("solver-settings"))
        {
            LuminLayout.CardTitle("求解设置", FontAwesomeIcon.Brain, $"{selected.Name} · 配方 #{craft.RecipeId}");
            LuminLayout.Gap(LuminTheme.SpaceXs);
            LuminWidgets.TextWrapped(
                LuminTheme.TextMuted,
                $"Lv.{craft.CraftLevel}  耐久 {craft.CraftDurability}  进度 {craft.CraftProgress}  品质 {craft.CraftQualityMax}  ·  "
                + $"作业精度 {craft.StatCraftsmanship}  加工精度 {craft.StatControl}  CP {craft.StatCP}  ·  "
                + (craft.IsExpert ? "专家配方" : "普通配方"));
            LuminLayout.Gap(LuminTheme.SpaceXs);

            var width = LuminLayout.FormRow("目标", 96f);
            ImGui.SetNextItemWidth(MathF.Min(width, LuminTheme.S(280)));
            var goal = (SolverGoalKind)_solveGoalKind;
            if (EnumCombo("##solveGoal", ref goal, SolverGoals, UiText.SolverGoalKind))
                _solveGoalKind = (int)goal;

            width = LuminLayout.FormRow("风险配置", 96f);
            ImGui.SetNextItemWidth(MathF.Min(width, LuminTheme.S(280)));
            var risk = (RiskProfile)_solveRiskProfile;
            if (EnumCombo("##solveRisk", ref risk, RiskProfiles, UiText.RiskProfile))
                _solveRiskProfile = (int)risk;

            LuminLayout.FormRow("随机动作", 96f, "允许成功率小于 100% 的动作参与期望分析。");
            ImGui.Checkbox("允许随机成功动作（期望分析）", ref _solveAllowStochastic);

            LuminLayout.FormRow("蒙特卡洛", 96f, "用固定种子模拟多轮以校验预测；0 表示不校验。");
            LuminInputs.QuantityStepper("monteCarlo", ref _solveMonteCarloRounds, 0, 2000, 70f, 100, 500);

            LuminLayout.Gap(LuminTheme.SpaceXs);
            if (!_solverRunning)
            {
                if (LuminButtons.Button("solver-start", "开始离线求解", FontAwesomeIcon.Play, LuminButtonKind.Primary, tooltip: "后台计算，不阻塞界面，不发送游戏动作"))
                    StartSolverPreview(craft);
                ImGui.SameLine(0, LuminTheme.S(8));
                if (LuminButtons.Button("solver-clear", "清除结果", FontAwesomeIcon.TrashAlt, LuminButtonKind.Ghost, enabled: _solverResult != null || _solveError != null, disabledReason: "没有可清除的结果。"))
                {
                    _solverResult = null;
                    _solveError = null;
                }
            }
            else
            {
                if (LuminButtons.Button("solver-cancel", "取消求解", FontAwesomeIcon.Stop, LuminButtonKind.Secondary))
                {
                    _solveCts?.Cancel();
                    _solverRunning = false;
                }

                ImGui.SameLine(0, LuminTheme.S(10));
                ImGui.AlignTextToFramePadding();
                LuminFeedback.Loading("正在后台求解…");
            }

            if (_solveError != null)
            {
                LuminLayout.Gap(LuminTheme.SpaceXs);
                LuminFeedback.Banner("solver-error", LuminTone.Bad, _solveError);
            }
        }

        LuminLayout.Gap(LuminTheme.SpaceS);
        using (LuminLayout.Card("solver-result"))
        {
            LuminLayout.CardTitle("求解结果", FontAwesomeIcon.ChartBar);
            LuminLayout.Gap(LuminTheme.SpaceXs);
            DrawSolverResult();
        }
    }

    private void StartSolverPreview(CraftState craft)
    {
        _solveCts?.Cancel();
        _solveCts?.Dispose();
        var cts = new CancellationTokenSource();
        _solveCts = cts;
        var generation = Interlocked.Increment(ref _solveGeneration);
        _solverRunning = true;
        _solverResult = null;
        _solveError = null;
        var goalKind = (SolverGoalKind)_solveGoalKind;
        var options = SolverOptions.ForUi() with
        {
            Goal = new SolverGoal(goalKind, goalKind == SolverGoalKind.MaximizeHqQuality
                ? craft.CraftQualityMax
                : goalKind == SolverGoalKind.MeetCollectableThreshold
                    ? craft.RequiredQuality
                    : (int?)null),
            RiskProfile = (RiskProfile)_solveRiskProfile,
            AllowStochastic = _solveAllowStochastic,
            MonteCarloRounds = _solveMonteCarloRounds,
        };
        _ = SolvePreviewAsync(craft, options, generation, cts.Token);
    }

    private async Task SolvePreviewAsync(CraftState craft, SolverOptions options, long generation, CancellationToken cancellationToken)
    {
        try
        {
            var context = CraftContext.CreateDefault(craft);
            var simulator = new CraftSimulator(context);
            var result = await _solverRouter
                .SolveAsync(
                    context,
                    simulator.CreateInitial(Math.Max(0, craft.InitialQuality)),
                    options,
                    cancellationToken)
                .ConfigureAwait(false);

            if (generation != Interlocked.Read(ref _solveGeneration))
                return;
            _solverResult = result;
            _solverRunning = false;
        }
        catch (OperationCanceledException)
        {
            if (generation != Interlocked.Read(ref _solveGeneration))
                return;
            _solverRunning = false;
            _solveError = "求解已取消。";
        }
        catch (Exception ex)
        {
            if (generation != Interlocked.Read(ref _solveGeneration))
                return;
            _solverRunning = false;
            _solveError = $"求解失败：{ex.Message}";
        }
    }

    private CraftState? BuildPreviewCraft(ItemCatalogEntry selected)
    {
        if (!_host.IsRecipeDataReady)
            return null;

        var recipe = _newPreferredRecipeId.HasValue
            ? _recipeProvider.GetRecipe(_newPreferredRecipeId.Value)
            : null;
        recipe ??= _recipeProvider.FindRecipes(selected.ItemId).FirstOrDefault();
        if (recipe == null)
            return null;

        var state = GetUiGameState();
        if (state.Craftsmanship <= 0 || state.Control <= 0 || state.MaxCraftingPoints <= 0)
            return null;

        return new CraftState
        {
            ItemId = selected.ItemId,
            RecipeId = recipe.RecipeId,
            ClassJobId = recipe.ClassJobId,
            StatCraftsmanship = state.Craftsmanship,
            StatControl = state.Control,
            StatCP = state.MaxCraftingPoints,
            StatLevel = state.CurrentLevel,
            // Manipulation is a level-65 trait; the specialist flag is not exposed by the
            // current client, so the preview assumes non-specialist (fail-closed).
            UnlockedManipulation = state.CurrentLevel >= 65,
            Specialist = false,
            CraftLevel = recipe.CraftLevel,
            CraftDurability = recipe.CraftDurability,
            CraftProgress = recipe.CraftProgress,
            CraftQualityMax = recipe.CraftQualityMax,
            CraftProgressDivider = Math.Max(1, recipe.CraftProgressDivider),
            CraftProgressModifier = recipe.CraftProgressModifier > 0 ? recipe.CraftProgressModifier : 100,
            CraftQualityDivider = Math.Max(1, recipe.CraftQualityDivider),
            CraftQualityModifier = recipe.CraftQualityModifier > 0 ? recipe.CraftQualityModifier : 100,
            CanHq = recipe.CanHq,
            RequireHq = false,
            IsExpert = recipe.IsExpert,
            ConditionFlags = recipe.ConditionFlags,
            IsCollectable = false,
            RequiredQuality = recipe.RequiredQuality,
        };
    }

    private void DrawSolverResult()
    {
        var result = _solverResult;
        if (result == null)
        {
            LuminWidgets.Caption("尚未求解。所有建议均为离线模拟，不会发送任何游戏动作。");
            return;
        }

        var tone = result.Status switch
        {
            SolverStatus.Solved => LuminTone.Good,
            SolverStatus.Infeasible or SolverStatus.Unsupported => LuminTone.Bad,
            _ => LuminTone.Warn,
        };
        LuminFeedback.Chip(UiText.SolverStatus(result.Status), tone);
        ImGui.SameLine(0, LuminTheme.S(8));
        ImGui.TextColored(LuminTheme.TextMuted, $"算法 {result.Trace.Algorithm} · 规则 {result.Trace.RuleVersion}");
        if (!string.IsNullOrWhiteSpace(result.Reason))
            LuminWidgets.TextWrapped(LuminTheme.TextSecondary, result.Reason);

        if (result.RecommendedAction != CraftAction.None)
        {
            var name = ActionDisplayName(result.RecommendedAction);
            var id = result.RecommendedAction.ToString();
            LuminLayout.KeyValue("推荐下一步", string.Equals(name, id, StringComparison.Ordinal) ? name : $"{name}（{id}）", LuminPalette.ToneText(LuminTone.Accent));
        }

        if (result.PrimaryPlan.Count > 0)
        {
            LuminLayout.Gap(LuminTheme.SpaceXs);
            ImGui.TextColored(LuminTheme.TextMuted, $"主路径（{result.PrimaryPlan.Count} 步）");
            LuminWidgets.TextWrapped(LuminTheme.TextPrimary, string.Join(" → ", result.PrimaryPlan.Select(ActionDisplayName)));
        }

        LuminLayout.Gap(LuminTheme.SpaceXs);
        var metrics = result.Metrics;
        LuminFeedback.StatTiles("solver-metrics",
        [
            new LuminStat("完成率", $"{metrics.CompletionProbability:0.0%}", metrics.CompletionProbability >= 0.999 ? LuminTone.Good : LuminTone.Warn),
            new LuminStat("HQ 概率", $"{metrics.HqProbability:0.0%}"),
            new LuminStat("收藏品达标", $"{metrics.ThresholdProbability:0.0%}"),
            new LuminStat("期望品质", $"{metrics.ExpectedQuality:0}"),
            new LuminStat("预计步骤", $"{metrics.ExpectedSteps:0.0}"),
            new LuminStat("剩余 CP / 耐久", $"{metrics.ExpectedRemainingCp} / {metrics.ExpectedRemainingDurability}"),
        ], 120f);

        if (result.Explanation != null)
        {
            LuminLayout.Gap(LuminTheme.SpaceXs);
            ImGui.TextColored(LuminTheme.TextPrimary, "解释");
            LuminWidgets.TextWrapped(
                LuminTheme.TextSecondary,
                $"缺口进度 {result.Explanation.ProgressMissing} / 缺口品质 {result.Explanation.QualityMissing} · "
                + $"保留耐久 {result.Explanation.ReservedDurability} / 保留 CP {result.Explanation.ReservedCp}");
            if (!string.IsNullOrWhiteSpace(result.Explanation.ConservativeFinishPath))
                LuminWidgets.TextWrapped(LuminTheme.TextSecondary, $"保守完成路径：{result.Explanation.ConservativeFinishPath}");
            if (!string.IsNullOrWhiteSpace(result.Explanation.WhyNotHighValueAction))
                LuminWidgets.TextWrapped(LuminTheme.TextSecondary, result.Explanation.WhyNotHighValueAction);
        }

        if (result.PolicyTree != null && ImGui.CollapsingHeader($"条件策略树（{result.PolicyTree.TotalNodes} 节点{(result.PolicyTree.Truncated ? "，已截断" : string.Empty)}）"))
        {
            if (ImGui.BeginChild("##policyTree", new Vector2(0, LuminTheme.S(180)), true))
            {
                var rows = 0;
                DrawPolicyRows(result.PolicyTree.Children, 0, ref rows);
                if (result.PolicyTree.Truncated)
                    LuminWidgets.TextWrapped(LuminPalette.ToneText(LuminTone.Warn), $"策略树被截断：{result.PolicyTree.TruncationReason}");
            }

            ImGui.EndChild();
        }

        if (result.MonteCarlo != null)
        {
            var mc = result.MonteCarlo;
            LuminLayout.Gap(LuminTheme.SpaceXs);
            ImGui.TextColored(LuminTheme.TextPrimary, $"蒙特卡洛校验（{mc.Rounds} 轮，seed 固定）");
            LuminWidgets.TextWrapped(
                LuminTheme.TextSecondary,
                $"完成率 {mc.CompletionRate:0.0%} · 收藏品达标 {mc.ThresholdRate:0.0%} · HQ {mc.HqRate:0.0%} · "
                + $"平均品质 {mc.AvgQuality:0} · p50 {mc.P50Quality:0} · 平均步骤 {mc.AvgSteps:0.0}");
            LuminWidgets.TextWrapped(
                LuminPalette.ToneText(mc.Flagged ? LuminTone.Bad : LuminTone.Good),
                $"与预测差异：完成率 {mc.CompletionDelta:+0.0%;-0.0%}，品质 {mc.QualityDelta:+0;-0}"
                + (mc.Flagged ? "（差异过大，需调查规则）" : string.Empty));
            if (mc.FailureDistribution.Count > 0)
                LuminWidgets.TextWrapped(LuminTheme.TextMuted, "失败分布：" + string.Join(", ", mc.FailureDistribution.Select(pair => $"{pair.Key}={pair.Value}")));
        }

        LuminLayout.Gap(LuminTheme.SpaceXs);
        LuminWidgets.TextWrapped(
            LuminTheme.TextMuted,
            $"追踪：扩展节点 {result.Trace.ExpandedNodes} · 剪枝 {result.Trace.PrunedNodes} · 支配命中 {result.Trace.DominanceHits} · "
            + $"缓存命中 {result.Trace.CacheHits} · 耗时 {result.Trace.ElapsedMilliseconds:0} ms");
        if (result.Trace.TruncatedProbability > 0d)
        {
            LuminWidgets.TextWrapped(
                LuminPalette.ToneText(LuminTone.Warn),
                $"截断概率 {result.Trace.TruncatedProbability:0.000}（上界 {result.Trace.TruncatedBound:0.000}）");
        }

        LuminWidgets.TextWrapped(
            LuminPalette.ToneText(LuminTone.Info),
            "验证：离线模拟，未与真实客户端核对；规则指纹 " + result.Validation.Fingerprint[..Math.Min(12, result.Validation.Fingerprint.Length)]);
        if (result.Validation.PendingValidationFields.Count > 0)
            LuminWidgets.TextWrapped(LuminTheme.TextMuted, "待实机核对字段：" + string.Join("、", result.Validation.PendingValidationFields));
    }

    private void DrawPolicyRows(IReadOnlyList<PolicyNode> nodes, int depth, ref int rows)
    {
        var indent = new string('　', Math.Min(depth, 4));
        foreach (var node in nodes)
        {
            if (rows >= 20)
            {
                ImGui.TextColored(LuminTheme.TextMuted, "…更多策略节点未展开显示");
                return;
            }

            rows++;
            var actionName = node.RecommendedAction == CraftAction.None
                ? "无安全动作"
                : ActionDisplayName(node.RecommendedAction);
            ImGui.TextColored(
                LuminTheme.TextSecondary,
                $"{indent}{UiText.CraftCondition(node.Condition)} ({node.Probability:0.00}) → {actionName}"
                + (string.IsNullOrWhiteSpace(node.ActionReason) ? string.Empty : $"  [{node.ActionReason}]"));
            DrawPolicyRows(node.Children, depth + 1, ref rows);
        }
    }

    private static string ActionDisplayName(CraftAction action)
        => CraftRuleset.Current.TryGet(action, out var definition) ? definition.Name : action.ToString();
}
