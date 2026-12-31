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
using Ruri.Core.Models;
using Ruri.Crafting.Execution;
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
    private SolverResult? _displayedPreview;
    private CraftState? _previewCraft;
    private CancellationTokenSource? _solveCts;
    private int _solveGoalKind;
    private uint? _materialRecipe;
    private bool _useBagHq = true;
    private readonly Dictionary<uint, int> _plannedHq = new();
    private int _solveRiskProfile;
    private bool _solveAllowStochastic;
    private int _solveMonteCarloRounds;
    private bool _solverUseConsumables;
    private string _solverFoodSearch = string.Empty;
    private string _solverMedicineSearch = string.Empty;
    private CraftingConsumablePreference _solverFood = CraftingConsumablePreference.Default;
    private CraftingConsumablePreference _solverMedicine = CraftingConsumablePreference.Default;
    private SolverConsumableBoost? _solverBoost;
    private string? _solverUsedBoost;

    private uint? _notebookRecipeId;
    private bool _runNotebookPreview;

    private bool _usingNotebookAmounts;

    internal void SimulateNotebookRecipe(CraftRecipe recipe, ItemCatalogEntry item, IReadOnlyDictionary<uint, int> assigned)
    {
        Interlocked.Increment(ref _solveGeneration);
        _solveCts?.Cancel();
        _solverRunning = false;
        _previewCraft = null;
        _cachedUiGameState = null;
        SelectSolverItem(item);
        _notebookRecipeId = recipe.RecipeId;
        _materialRecipe = recipe.RecipeId;
        _plannedHq.Clear();
        foreach (var ingredient in recipe.IngredientQuality)
            if (ingredient.CanBeHq)
                _plannedHq[ingredient.ItemId] = Math.Clamp(assigned.GetValueOrDefault(ingredient.ItemId), 0, ingredient.Quantity);
        _useBagHq = false;
        _usingNotebookAmounts = true;
        _solverUseConsumables = false;
        _solverBoost = null;
        _solveGoalKind = (int)(recipe.CanHq || recipe.IsCollectable ? SolverGoalKind.MaximizeHqQuality
            : recipe.RequiredQuality > 0 ? SolverGoalKind.MeetCollectableThreshold : SolverGoalKind.CompleteOnly);
        _runNotebookPreview = true;
        _selectedNavTab = NavDiagnostics;
        _diagnosticsTab = 2;
        IsOpen = true;
    }

    private void DrawSolverPreview()
    {
        DrawSolverLive();
        DrawSolverItemSearch();
        DrawSolverKernelCard();
        DrawSolverTuningCard();

        var selected = _solverSelectedItem ?? _selectedItem;
        if (selected == null)
        {
            LuminFeedback.EmptyState(
                "搜索一个可制作物品",
                "在上方输入物品名或 ItemId 即可直接离线模拟；也可在“工作台 → 订单”先选物品。",
                FontAwesomeIcon.Brain);
            return;
        }

        DrawSolverConsumables(GetUiGameState());
        var craft = BuildPreviewCraft(selected, usePreferredRecipe: _solverSelectedItem is null);
        if (craft == null)
        {
            LuminFeedback.Banner("solver-context", LuminTone.Warn, "无法构建求解上下文：配方数据未就绪、物品不可制作或角色属性不可用。");
            return;
        }

        if (_runNotebookPreview)
        {
            _runNotebookPreview = false;
            StartSolverPreview(craft);
        }
        if (_previewCraft != null && _previewCraft != craft)
        {
            Interlocked.Increment(ref _solveGeneration);
            _solveCts?.Cancel();
            _solverRunning = false;
            _solverResult = null;
            _previewCraft = null;
            _solverMacroText = string.Empty;
            _solverMacroOrigin = null;
            _solverMacroStatus = string.Empty;
        }
        if (_solverResult is { } ready && !ReferenceEquals(ready, _displayedPreview))
        {
            _displayedPreview = ready;
            if (ready.Status == SolverStatus.Solved)
                GenerateSolverMacro(craft);
            else
                _solverMacroStatus = "未得到完整固定路线，无法生成宏。";
        }

        using (LuminLayout.Card("solver-settings"))
        {
            LuminLayout.CardTitle("求解设置", FontAwesomeIcon.Brain, $"{selected.Name} · 配方 #{craft.RecipeId}");
            LuminLayout.Gap(LuminTheme.SpaceXs);
            LuminWidgets.TextWrapped(
                LuminTheme.TextMuted,
                $"Lv.{craft.CraftLevel}  耐久 {craft.CraftDurability}  进度 {craft.CraftProgress}  品质 {craft.CraftQualityMax}  ·  "
                + $"作业精度 {craft.StatCraftsmanship}  加工精度 {craft.StatControl}  CP {craft.StatCP}  ·  "
                + (craft.IsExpert ? "专家配方" : "普通配方") + (craft.HasEnhancedGoodCondition ? " · 高品质倍率 1.75（主手特效）" : " · 高品质倍率 1.50"));
            LuminLayout.Gap(LuminTheme.SpaceXs);

            var width = LuminLayout.FormRow("目标", 96f);
            ImGui.SetNextItemWidth(MathF.Min(width, LuminTheme.S(280)));
            var goal = (SolverGoalKind)_solveGoalKind;
            if (EnumCombo("##solveGoal", ref goal, SolverGoals, UiText.SolverGoalKind))
            {
                _solveGoalKind = (int)goal;
                _previewCraft = null;
                Interlocked.Increment(ref _solveGeneration);
                _solveCts?.Cancel();
                _solverRunning = false;
                _solverResult = null;
                _solverMacroText = _solverMacroStatus = string.Empty;
                _solverMacroOrigin = null;
            }
            if (goal == SolverGoalKind.CompleteOnly && (craft.CanHq || craft.IsCollectable))
                LuminWidgets.Caption("仅完成进度允许生成不增加品质的宏。");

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

        LuminLayout.Gap(LuminTheme.SpaceS);

        DrawSolverMacroPanel(craft);
    }

    private void DrawSolverConsumables(GameState state)
    {
        using var card = LuminLayout.Card("solver-consumables");
        LuminLayout.CardTitle("属性加成（食物 / 药酒）", FontAwesomeIcon.Utensils,
            "离线模拟可指定食物与药酒拓展三维属性；按无增益基础属性计算，不会与当前已生效增益重复叠加");
        LuminLayout.Gap(LuminTheme.SpaceXs);

        var use = _solverUseConsumables;
        if (LuminWidgets.Switch("启用食物/药酒模拟加成", "关闭时沿用当前角色面板属性。", ref use))
            _solverUseConsumables = use;

        RefreshConsumablePickerItems();
        var catalog = _host.CraftingConsumableCatalog;
        using (LuminScope.Disabled(!_solverUseConsumables || catalog is null))
        {
            DrawConsumableChoice("食物", "solver-food", _solverFood, _foodPickerItems, ref _solverFoodSearch, save: false);
            DrawConsumableChoice("药酒", "solver-medicine", _solverMedicine, _medicinePickerItems, ref _solverMedicineSearch, save: false);
            LuminLayout.Gap(LuminTheme.SpaceXs);
            if (LuminButtons.Button("solver-consumables-from-settings", "应用设置页选择", null, LuminButtonKind.Ghost,
                    tooltip: "把 设置 › 制作 的食物/药酒偏好复制到本次模拟。"))
            {
                _solverFood = ClonePreference(_configuration.CraftFood);
                _solverMedicine = ClonePreference(_configuration.CraftMedicine);
            }
        }

        if (_solverUseConsumables && catalog is null)
        {
            LuminLayout.Gap(LuminTheme.SpaceXs);
            LuminWidgets.TextWrapped(LuminTheme.TextMuted, "食物/药酒目录加载中…");
        }

        _solverBoost = _solverUseConsumables
            ? SolverConsumableResolver.Resolve(state, catalog, _solverFood, _solverMedicine)
            : null;

        var current = new PlayerCraftingStats(state.Craftsmanship, state.Control, state.MaxCraftingPoints);
        var shownBase = _solverBoost is { IsEmpty: false } ? _solverBoost.BaseStats : current;
        var effective = _solverBoost?.EffectiveStats ?? current;
        LuminLayout.Gap(LuminTheme.SpaceXs);
        LuminWidgets.TextWrapped(
            LuminTheme.TextMuted,
            $"作业精度 {shownBase.Craftsmanship} → {effective.Craftsmanship}  ·  "
            + $"加工精度 {shownBase.Control} → {effective.Control}  ·  "
            + $"CP {shownBase.CraftingPoints} → {effective.CraftingPoints}"
            + (_solverBoost is { IsEmpty: false } boost ? $"  （{boost.Describe()}）" : string.Empty));
        if (_solverUseConsumables && _solverBoost is { BaseStatsKnown: false })
            LuminWidgets.TextWrapped(
                LuminPalette.ToneText(LuminTone.Warn),
                "当前游戏内的食物/药酒增益无法解析，未加成基础属性未知；模拟结果可能偏高。");
    }

    private static CraftingConsumablePreference ClonePreference(CraftingConsumablePreference source)
        => new()
        {
            Mode = source.Mode,
            ItemId = source.ItemId,
            Quality = source.Quality,
        };

    private static SolverGoal PreviewGoal(CraftState craft, SolverGoalKind kind)
        => new(kind, kind switch
        {
            SolverGoalKind.MaximizeHqQuality => craft.CraftQualityMax,
            SolverGoalKind.MeetCollectableThreshold => craft.RequiredQuality,
            _ => null,
        });

    private void StartSolverPreview(CraftState craft)
    {
        _solveCts?.Cancel();
        _solveCts?.Dispose();
        var cts = new CancellationTokenSource();
        _solveCts = cts;
        var generation = Interlocked.Increment(ref _solveGeneration);
        _previewCraft = craft;
        _displayedPreview = null;
        _solverMacroText = string.Empty;
        _solverMacroOrigin = null;
        _solverMacroStatus = string.Empty;
        _solverRunning = true;
        _solverResult = null;
        _solveError = null;
        _solverUsedBoost = _solverBoost is { IsEmpty: false } ? _solverBoost.Describe() : null;
        var goalKind = (SolverGoalKind)_solveGoalKind;
        var options = SolverOptions.ForUi() with
        {
            Goal = PreviewGoal(craft, goalKind),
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
                .SolveMacroAsync(
                    context,
                    simulator.CreateInitial(Math.Max(0, craft.InitialQuality)),
                    options,
                    cancellationToken)
                .ConfigureAwait(false);

            if (generation != Interlocked.Read(ref _solveGeneration))
                return;
            cancellationToken.ThrowIfCancellationRequested();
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

    private int DrawStartingQuality(CraftRecipe recipe)
    {
        if (_materialRecipe != recipe.RecipeId)
        {
            _materialRecipe = recipe.RecipeId;
            _plannedHq.Clear();
            _useBagHq = true;
            _usingNotebookAmounts = false;
            _solveGoalKind = (int)(recipe.CanHq || recipe.IsCollectable ? SolverGoalKind.MaximizeHqQuality
                : recipe.RequiredQuality > 0 ? SolverGoalKind.MeetCollectableThreshold : SolverGoalKind.CompleteOnly);
        }
        if (recipe.MaterialQualityFactor <= 0 || recipe.IngredientQuality.Length == 0)
            return 0;

        EnsureInventorySnapshot();
        using var card = LuminLayout.Card("solver-hq-materials");
        LuminLayout.CardTitle("HQ 素材", FontAwesomeIcon.Box, "按一次制作计算，NQ 素材贡献 0 品质");
        if (ImGui.Checkbox("按背包可用 HQ 数量计算（取消勾选可模拟配比）", ref _useBagHq))
            _usingNotebookAmounts = false;
        if (_usingNotebookAmounts)
            LuminWidgets.Caption("取自右键模拟时制作笔记已分配的 HQ 数量。材料调整后请重新右键模拟。");
        foreach (var ingredient in recipe.IngredientQuality)
        {
            if (!ingredient.CanBeHq || ingredient.ItemLevel <= 0 || ingredient.Quantity <= 0)
                continue;
            var id = ingredient.ItemId;
            var stock = _inventorySnapshot?.GetItemCount(id).Hq ?? 0;
            var count = _useBagHq ? Math.Min(stock, ingredient.Quantity) : _plannedHq.GetValueOrDefault(id);
            var name = _itemCatalog.Find(id)?.Name ?? $"物品 #{id}";
            if (!_useBagHq)
            {
                LuminLayout.FormRow(name, 150f);
                if (LuminInputs.QuantityStepper($"hq-{id}", ref count, 0, ingredient.Quantity, 60f))
                    _usingNotebookAmounts = false;
            }
            _plannedHq[id] = count;
            var contribution = CraftStartingQualityCalculator.Calculate(recipe, item => item == id ? count : 0);
            LuminWidgets.Caption($"{name}  HQ {count}/{ingredient.Quantity} · 背包 HQ {stock} · 单独贡献 {contribution}"
                + (count > stock ? $" · 缺 HQ {count - stock}" : ""));
        }
        var start = CraftStartingQualityCalculator.Calculate(recipe, id => _plannedHq.GetValueOrDefault(id));
        var maximum = CraftStartingQualityCalculator.Calculate(recipe, _ => int.MaxValue);
        LuminLayout.KeyValue("起始品质", $"{start} / {recipe.CraftQualityMax} · 全 HQ 素材上限 {maximum} · 距满品质 {recipe.CraftQualityMax - start}");
        return start;
    }

    private CraftState? BuildPreviewCraft(ItemCatalogEntry selected, bool usePreferredRecipe = true)
    {
        if (!_host.IsRecipeDataReady)
            return null;

        var recipe = _notebookRecipeId is uint pinned ? _recipeProvider.GetRecipe(pinned)
            : usePreferredRecipe && _newPreferredRecipeId.HasValue
            ? _recipeProvider.GetRecipe(_newPreferredRecipeId.Value)
            : null;
        if (_notebookRecipeId.HasValue && recipe?.ItemResultId != selected.ItemId)
            return null;
        recipe ??= _recipeProvider.FindRecipes(selected.ItemId).FirstOrDefault();
        if (recipe == null)
            return null;

        var startingQuality = DrawStartingQuality(recipe);
        var state = GetUiGameState();
        var stats = _solverBoost?.EffectiveStats
            ?? new PlayerCraftingStats(state.Craftsmanship, state.Control, state.MaxCraftingPoints);
        if (stats.Craftsmanship <= 0 || stats.Control <= 0 || stats.CraftingPoints <= 0)
            return null;

        return CreateSolverCraft(recipe, state, stats, startingQuality, live: _notebookRecipeId.HasValue);
    }

    internal static CraftState CreateSolverCraft(CraftRecipe recipe, GameState state, PlayerCraftingStats stats,
        int startingQuality, bool live)
        => new()
        {
            ItemId = recipe.ItemResultId,
            RecipeId = recipe.RecipeId,
            ClassJobId = recipe.ClassJobId,
            StatCraftsmanship = stats.Craftsmanship,
            StatControl = stats.Control,
            StatCP = stats.CraftingPoints,
            StatLevel = state.CurrentLevel,
            UnlockedManipulation = live ? state.UnlockedManipulation : state.CurrentLevel >= 65,
            Specialist = live && state.Specialist,
            HasEnhancedGoodCondition = state.CurrentClassJobId == recipe.ClassJobId && state.HasEnhancedGoodCondition,
            CraftLevel = recipe.CraftLevel,
            CraftDurability = recipe.CraftDurability,
            CraftProgress = recipe.CraftProgress,
            CraftQualityMax = recipe.CraftQualityMax,
            InitialQuality = startingQuality,
            CraftProgressDivider = Math.Max(1, recipe.CraftProgressDivider),
            CraftProgressModifier = recipe.CraftProgressModifier > 0 ? recipe.CraftProgressModifier : 100,
            CraftQualityDivider = Math.Max(1, recipe.CraftQualityDivider),
            CraftQualityModifier = recipe.CraftQualityModifier > 0 ? recipe.CraftQualityModifier : 100,
            CanHq = recipe.CanHq,
            RequireHq = false,
            IsExpert = recipe.IsExpert,
            ConditionFlags = recipe.ConditionFlags,
            IsCollectable = recipe.IsCollectable,
            RequiredQuality = recipe.RequiredQuality,
        };

    private static void DrawMacroGauge(string label, int value, int maximum, Vector4 color)
    {
        var ratio = maximum > 0 ? Math.Clamp((float)value / maximum, 0f, 1f) : 0f;
        ImGui.PushStyleColor(ImGuiCol.PlotHistogram, color);
        try
        {
            ImGui.ProgressBar(ratio, new Vector2(-1, 0), $"{label}  {value} / {maximum}  ({ratio:P1})");
        }
        finally
        {
            ImGui.PopStyleColor();
        }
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
        if (!string.IsNullOrWhiteSpace(_solverUsedBoost))
            LuminLayout.KeyValue("模拟加成", _solverUsedBoost);
        if (result.NominalQualityUpperBound is int bound && _previewCraft is { } limited)
            LuminWidgets.TextWrapped(LuminTheme.TextSecondary,
                $"普通状态品质理论上界 {bound} / {limited.CraftQualityMax}，至少还差 {limited.CraftQualityMax - bound}。");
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
        if (result.Status == SolverStatus.Solved)
        {
            if (result.ReplayedProgress is int progress && result.ReplayedQuality is int quality && _previewCraft is { } preview)
            {
                LuminLayout.KeyValue("固定宏 · 普通状态回放", $"初始品质 {preview.InitialQuality} · 加工增加 {quality - preview.InitialQuality} · "
                    + (quality >= preview.CraftQualityMax ? "已满品质" : $"距满品质 {preview.CraftQualityMax - quality}"));
                DrawMacroGauge("进度", progress, preview.CraftProgress, new Vector4(0.18f, 0.66f, 0.49f, 1f));
                DrawMacroGauge("品质", quality, preview.CraftQualityMax, new Vector4(0.22f, 0.52f, 0.84f, 1f));
            }
            LuminWidgets.Caption("这里显示固定宏回放。实时制作会随球色和剩余资源重新选动作，最终品质可能不同。");
            var metrics = result.Metrics;
            var mcReport = result.MonteCarlo;
            var completion = mcReport?.CompletionRate ?? metrics.CompletionProbability;
            LuminFeedback.StatTiles("solver-metrics",
            [
                new LuminStat(mcReport == null ? "预计完成率" : "模拟完成率", $"{completion:0.0%}", completion >= 0.999 ? LuminTone.Good : LuminTone.Warn),
                new LuminStat("模拟满品质率", mcReport == null ? "—" : $"{mcReport.HqRate:0.0%}"),
                new LuminStat("品质目标达标", (SolverGoalKind)_solveGoalKind is SolverGoalKind.CompleteOnly or SolverGoalKind.MaximizeExpectedQuality
                    ? "—" : $"{mcReport?.ThresholdRate ?? metrics.ThresholdProbability:0.0%}"),
                new LuminStat("期望品质", $"{mcReport?.AvgQuality ?? metrics.ExpectedQuality:0}"),
                new LuminStat("宏步骤", result.PrimaryPlan.Count.ToString()),
                new LuminStat("剩余 CP / 耐久", $"{metrics.ExpectedRemainingCp} / {metrics.ExpectedRemainingDurability}"),
            ], 120f);
        }
        else
        {
            LuminWidgets.Caption("没有完整宏路线，无法计算宏完成率及步数。");
        }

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

        if (result.Status == SolverStatus.Solved && result.MonteCarlo != null)
        {
            var mc = result.MonteCarlo;
            LuminLayout.Gap(LuminTheme.SpaceXs);
            ImGui.TextColored(LuminTheme.TextPrimary, $"蒙特卡洛校验（{mc.Rounds} 轮，seed 固定）");
            LuminWidgets.TextWrapped(
                LuminTheme.TextSecondary,
                $"完成率 {mc.CompletionRate:0.0%} · 品质目标达标 {mc.ThresholdRate:0.0%} · 满品质 {mc.HqRate:0.0%} · "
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
