using System;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Ruri.Core.Crafting;
using Ruri.Crafting.Execution;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Solvers;
using Ruri.Ui.Lumin;
using Ruri.Ui.Policy;

namespace Ruri.Windows;

public sealed partial class MainWindow
{
    private bool _solverLiveTracking;
    private SolverGoalKind _liveGoal = SolverGoalKind.MaximizeExpectedQuality;
    private long _liveSession;
    private int _liveIndex;
    private string _liveHistory = string.Empty;
    private bool _liveHistoryIncomplete;
    private (CraftState Craft, StepState Step, SolverGoal Goal)? _liveInput;
    private Task<SolverResult>? _liveSolve;
    private CancellationTokenSource? _liveCts;

    private void StopLiveSolve()
    {
        _liveCts?.Cancel();
        _liveCts?.Dispose();
        _liveCts = null;
        _liveInput = null;
        _liveSolve = null;
    }

    private void DrawSolverLive()
    {
        using var card = LuminLayout.Card("solver-live");
        LuminLayout.CardTitle("实时制作建议", FontAwesomeIcon.Cogs,
            "自动识别当前配方，使用角色实际属性。只读跟踪，不发送动作。");
        LuminWidgets.Switch("启用实时调整跟踪", "每次状态变化后重新计算下一步。", ref _solverLiveTracking);
        if (!_solverLiveTracking)
        {
            StopLiveSolve();
            return;
        }

        LuminLayout.FormRow("实时目标", 96f);
        EnumCombo("##liveGoal", ref _liveGoal, SolverGoals, UiText.SolverGoalKind);
        var snapshot = _host.CraftStateObserver.GetCurrentState();
        if (!snapshot.HasUsableStep || snapshot.Step is not { } step || snapshot.IsComplete
            || snapshot.IsFailed || snapshot.IsAborted)
        {
            StopLiveSolve();
            LuminWidgets.Caption(snapshot.ErrorMessage ?? "等待游戏内开始制作…");
            DrawLiveHistory();
            return;
        }

        if (snapshot.SessionId != _liveSession)
        {
            StopLiveSolve();
            _liveSession = snapshot.SessionId;
            _liveIndex = step.Index;
            _liveHistory = string.Empty;
            _liveHistoryIncomplete = step.Index > 1;
        }
        if (step.Index > _liveIndex)
        {
            var line = snapshot.HasObservedPreviousAction
                ? SirenCraftCraftSolver.MacroLine(step.PreviousAction) : string.Empty;
            if (step.Index != _liveIndex + 1 || line.Length == 0)
                _liveHistoryIncomplete = true;
            if (line.Length > 0)
                _liveHistory += (_liveHistory.Length == 0 ? "" : Environment.NewLine) + line;
            _liveIndex = step.Index;
        }

        var player = GetUiGameState();
        if (!_host.IsRecipeDataReady || snapshot.RecipeId is not uint id
            || _recipeProvider.GetRecipe(id) is not { } recipe
            || recipe.ClassJobId != player.CurrentClassJobId
            || snapshot.ClassJobId is uint job && job != recipe.ClassJobId
            || snapshot.Bounds is not { } bounds || bounds.MaxProgress != recipe.CraftProgress
            || bounds.MaxQuality != recipe.CraftQualityMax || bounds.MaxDurability != recipe.CraftDurability
            || bounds.MaxCP != player.MaxCraftingPoints || player.Craftsmanship <= 0 || player.Control <= 0)
        {
            StopLiveSolve();
            LuminWidgets.Caption("等待配方、职业、制作上限与角色属性同步…");
            return;
        }

        var craft = CreateSolverCraft(recipe, player,
            new PlayerCraftingStats(player.Craftsmanship, player.Control, bounds.MaxCP), 0, live: true);
        LuminLayout.KeyValue(_itemCatalog.Find(recipe.ItemResultId)?.Name ?? $"配方 #{id}",
            $"第 {step.Index} 步 · {UiText.CraftCondition(step.Condition)} · 耐久 {step.Durability} · CP {step.RemainingCP} · 内静 {step.InnerQuietStacks}");
        DrawMacroGauge("进度", step.Progress, bounds.MaxProgress, new(0.18f, 0.66f, 0.49f, 1f));
        DrawMacroGauge("品质", step.Quality, bounds.MaxQuality, new(0.22f, 0.52f, 0.84f, 1f));
        if (snapshot.IsActionExecuting || !snapshot.CanExecuteAction)
        {
            StopLiveSolve();
            LuminWidgets.Caption("正在等待动作结算…");
            return;
        }

        // Preview quality is a preference. Production orders keep their hard contract.
        var goal = _liveGoal == SolverGoalKind.MaximizeHqQuality
            ? new SolverGoal(SolverGoalKind.MaximizeExpectedQuality) : PreviewGoal(craft, _liveGoal);
        var observed = CraftingExecutor.ForSolver(craft, step);
        var input = (craft, observed, goal);
        if (_liveInput != input)
        {
            StopLiveSolve();
            _liveInput = input;
            _liveCts = new CancellationTokenSource();
            _liveSolve = _solverRouter.SolveAsync(CraftContext.CreateDefault(craft), observed,
                SolverOptions.ForLive() with
                {
                    Goal = goal,
                    AllowStochastic = craft.IsExpert || (goal.Kind == SolverGoalKind.MaximizeExpectedQuality
                        && craft.CanHq && !craft.IsCollectable && craft.RequiredQuality == 0),
                }, _liveCts.Token);
        }

        // Only consume the current task on the UI thread. Superseded tasks cannot publish.
        if (_liveSolve is { IsCompletedSuccessfully: true } done)
        {
            var advice = done.Result;
            if (advice.RecommendedAction != CraftAction.None
                && (SirenCraftCraftSolver.IsLiveKernelStep(advice) || advice.Status == SolverStatus.Solved))
            {
                LuminLayout.KeyValue("推荐下一步", ActionDisplayName(advice.RecommendedAction),
                    LuminPalette.ToneText(LuminTone.Accent));
                LuminWidgets.Caption($"{advice.Trace.Algorithm} · 计算耗时 {advice.Trace.ElapsedMilliseconds:0.0} ms");
                if (advice.LiveGoalQuality is int target)
                    LuminWidgets.Caption($"当前估值目标 {target} / {bounds.MaxQuality} · 概率为模型估计");
                foreach (var choice in advice.LiveChoices)
                    LuminLayout.KeyValue(ActionDisplayName(choice.Action),
                        $"预计达标 {choice.Chance:0.0%} · 预计剩余 {choice.Seconds:0.0} 秒");
            }
            else
                LuminWidgets.TextWrapped(LuminTheme.TextMuted, advice.Reason ?? "当前没有可验证的建议。");
        }
        else if (_liveSolve is { IsFaulted: true } failed)
            LuminWidgets.Caption(failed.Exception!.GetBaseException().Message);
        else
            LuminFeedback.Loading("正在按实时状态重算…");
        DrawLiveHistory();
    }

    private void DrawLiveHistory()
    {
        if (_liveHistoryIncomplete)
            LuminWidgets.Caption("部分步骤未观测到实际动作，记录不完整。");
        if (_liveHistory.Length > 0 && LuminButtons.Button("solver-live-to-macro", "写入宏指令框",
                FontAwesomeIcon.FileExport, LuminButtonKind.Secondary))
        {
            _solverMacroText = _liveHistory;
            _solverMacroOrigin = null;
            _solverMacroStatus = "仅含观测到的动作，随机条件可能不同，请重新解析。";
        }
        if ((_liveHistory.Length > 0 || _liveHistoryIncomplete)
            && LuminButtons.Button("solver-live-clear", "清空记录", FontAwesomeIcon.Eraser, LuminButtonKind.Ghost))
        {
            _liveHistory = string.Empty;
            _liveHistoryIncomplete = false;
        }
    }
}
