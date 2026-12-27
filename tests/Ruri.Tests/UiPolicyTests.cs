using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Ruri.Core.Crafting;
using Ruri.Core.Integrations;
using Ruri.Core.Market;
using Ruri.Core.Models;
using Ruri.Core.Modes;
using Ruri.Crafting.Solvers;
using Ruri.Ui.Lumin;
using Ruri.Ui.Policy;
using Xunit;

namespace Ruri.Tests;

public sealed class WorkspaceActionPolicyTests
{
    private static WorkspaceActionInput Idle(
        OperationMode mode = OperationMode.Orders,
        int orders = 2,
        bool? lastResult = null,
        bool running = false,
        bool planCheck = false,
        bool emergency = false,
        bool confirming = false,
        bool dataReady = true,
        bool assistStep = false,
        bool live = false,
        bool questionable = false)
        => new(running, planCheck, emergency, confirming, mode, dataReady, dataReady, orders, lastResult, assistStep, live, questionable);

    [Fact]
    public void OrdersNeedAPassedCheckBeforeExecution()
    {
        var unchecked_ = WorkspaceActionPolicy.Evaluate(Idle());
        Assert.True(unchecked_.CanPlan);
        Assert.False(unchecked_.CanExecute);
        Assert.Equal("请先检查计划；通过后即可开始执行。", unchecked_.Guard);

        var failed = WorkspaceActionPolicy.Evaluate(Idle(lastResult: false));
        Assert.False(failed.CanExecute);
        Assert.Equal("检查未通过，请在“计划”页处理原因后重新检查。", failed.Guard);

        var passed = WorkspaceActionPolicy.Evaluate(Idle(lastResult: true));
        Assert.True(passed.CanExecute);
        Assert.True(passed.PlanVerified);
        Assert.Equal(string.Empty, passed.Guard);
    }

    [Theory]
    [InlineData(OperationMode.Orders)]
    [InlineData(OperationMode.PerpetualOrders)]
    public void EmptyBatchCanNeitherCheckNorExecute(OperationMode mode)
    {
        var state = WorkspaceActionPolicy.Evaluate(Idle(mode, orders: 0, lastResult: true));
        Assert.False(state.CanPlan);
        Assert.False(state.CanExecute);
        Assert.Equal("在“订单”页搜索物品并添加，然后检查计划。", state.Guard);
        Assert.Equal(state.Guard, state.PlanGuard);
    }

    [Fact]
    public void LatchedStopRunningTaskAndConfirmationBlockEverything()
    {
        foreach (var input in new[]
                 {
                     Idle(lastResult: true, emergency: true),
                     Idle(lastResult: true, running: true),
                     Idle(lastResult: true, confirming: true),
                 })
        {
            var state = WorkspaceActionPolicy.Evaluate(input);
            Assert.False(state.CanPlan);
            Assert.False(state.CanExecute);
            Assert.False(string.IsNullOrWhiteSpace(state.Guard));
        }
    }

    [Fact]
    public void EmergencyMessageDependsOnWhetherTheTaskIsStillExiting()
    {
        Assert.Equal(
            "紧急停止已触发，当前任务正在退出；完成后才能确认并复位。",
            WorkspaceActionPolicy.Evaluate(Idle(emergency: true, running: true)).Guard);
        Assert.Equal(
            "自动化已锁定，请确认停止原因后点击“确认并复位”。",
            WorkspaceActionPolicy.Evaluate(Idle(emergency: true)).Guard);
    }

    [Fact]
    public void RunningPlanCheckExplainsItDoesNotBuyOrCraft()
        => Assert.Equal(
            "正在检查材料与执行步骤，不会购买或制作。可以取消检查。",
            WorkspaceActionPolicy.Evaluate(Idle(running: true, planCheck: true)).Guard);

    [Fact]
    public void DataNotReadyBlocksChecking()
    {
        var state = WorkspaceActionPolicy.Evaluate(Idle(dataReady: false));
        Assert.False(state.CanPlan);
        Assert.Equal("正在加载游戏物品与配方数据，完成后才能检查计划。", state.Guard);
    }

    [Fact]
    public void NonOrderModesUseTheirOwnReadiness()
    {
        Assert.True(WorkspaceActionPolicy.Evaluate(Idle(OperationMode.Developer, orders: 0)).CanExecute);
        Assert.False(WorkspaceActionPolicy.Evaluate(Idle(OperationMode.Assist, assistStep: true, live: false)).CanExecute);
        Assert.True(WorkspaceActionPolicy.Evaluate(Idle(OperationMode.Assist, assistStep: true, live: true)).CanExecute);
        Assert.Equal(
            "制作辅助需要先手动开始制作，并启用本地制作。",
            WorkspaceActionPolicy.Evaluate(Idle(OperationMode.Assist)).Guard);
        Assert.False(WorkspaceActionPolicy.Evaluate(Idle(OperationMode.Leveling)).CanExecute);
        Assert.True(WorkspaceActionPolicy.Evaluate(Idle(OperationMode.Leveling, questionable: true)).CanExecute);
        Assert.Equal(
            "当前模式尚未满足运行条件，请查看该模式的设置。",
            WorkspaceActionPolicy.Evaluate(Idle(OperationMode.Leveling)).Guard);
    }

    [Fact]
    public void PlanGuardFallsBackWhenTheExecuteGuardIsEmpty()
    {
        // Developer mode can execute (empty guard) while the plan check still needs orders.
        var state = WorkspaceActionPolicy.Evaluate(Idle(OperationMode.Developer, orders: 0));
        Assert.Equal(string.Empty, state.Guard);
        Assert.Equal("请先添加批量订单，再检查计划。", state.PlanGuard);
    }

    [Fact]
    public void StatusChipFollowsTheSamePriorityAsBefore()
    {
        Assert.Equal(new WorkspaceStatus("紧急停止", LuminTone.Bad, false), WorkspaceActionPolicy.Status(true, true, true, false, true));
        Assert.Equal("等待采购确认", WorkspaceActionPolicy.Status(false, true, true, false, null).Label);
        Assert.Equal(new WorkspaceStatus("检查中", LuminTone.Info, true), WorkspaceActionPolicy.Status(false, false, true, true, null));
        Assert.Equal("执行中", WorkspaceActionPolicy.Status(false, false, true, false, null).Label);
        Assert.Equal(new WorkspaceStatus("需要处理", LuminTone.Warn, false), WorkspaceActionPolicy.Status(false, false, false, false, false));
        Assert.Equal("检查通过", WorkspaceActionPolicy.Status(false, false, false, false, true).Label);
        Assert.Equal("就绪", WorkspaceActionPolicy.Status(false, false, false, false, null).Label);
    }

    [Theory]
    [InlineData(700f, 80f, 380f, 8f, 150f, true)]
    [InlineData(600f, 80f, 380f, 8f, 150f, false)]
    [InlineData(626f, 80f, 380f, 8f, 150f, true)]
    [InlineData(625f, 80f, 380f, 8f, 150f, false)]
    public void HeaderWrapsOnlyWhenTheMessageWouldBeSqueezed(float available, float chip, float actions, float gap, float minimum, bool expected)
        => Assert.Equal(expected, HeaderLayoutPolicy.UseSingleRow(available, chip, actions, gap, minimum));
}

public sealed class PlanWorkflowPolicyTests
{
    [Fact]
    public void EmptyBatchPointsAtAddingOrders()
    {
        var steps = PlanWorkflowPolicy.Steps(0, null, false, false, false);
        Assert.Equal([LuminStepState.Current, LuminStepState.Pending, LuminStepState.Pending], steps.Select(step => step.State));
    }

    [Fact]
    public void UncheckedBatchPointsAtChecking()
    {
        var steps = PlanWorkflowPolicy.Steps(3, null, false, false, false);
        Assert.Equal([LuminStepState.Done, LuminStepState.Current, LuminStepState.Pending], steps.Select(step => step.State));
        Assert.Contains("Ctrl+Enter", steps[1].Hint);
    }

    [Fact]
    public void FailedCheckIsMarkedBlocked()
    {
        var steps = PlanWorkflowPolicy.Steps(3, false, false, false, false);
        Assert.Equal(LuminStepState.Blocked, steps[1].State);
        Assert.Equal(LuminStepState.Pending, steps[2].State);
    }

    [Fact]
    public void PassedCheckPointsAtExecutionAndRunningShowsProgress()
    {
        var passed = PlanWorkflowPolicy.Steps(3, true, false, false, false);
        Assert.Equal([LuminStepState.Done, LuminStepState.Done, LuminStepState.Current], passed.Select(step => step.State));
        Assert.Contains("Ctrl+Shift+Enter", passed[2].Hint);

        Assert.Equal("执行中…", PlanWorkflowPolicy.Steps(3, true, false, true, false)[2].Label);
        Assert.Equal("等待采购确认", PlanWorkflowPolicy.Steps(3, true, false, false, true)[2].Label);
        Assert.Equal("检查中…", PlanWorkflowPolicy.Steps(3, null, true, false, false)[1].Label);
    }
}

public sealed class SearchNavigationPolicyTests
{
    private static readonly bool[] Rows = [false, true, true, false, true];

    [Fact]
    public void ArrowsSkipRowsWithoutAnAutomatedSource()
    {
        Assert.Equal(1, SearchNavigationPolicy.Move(-1, 1, Rows));
        Assert.Equal(2, SearchNavigationPolicy.Move(1, 1, Rows));
        Assert.Equal(4, SearchNavigationPolicy.Move(2, 1, Rows));
        Assert.Equal(2, SearchNavigationPolicy.Move(4, -1, Rows));
        Assert.Equal(4, SearchNavigationPolicy.Move(-1, -1, Rows));
    }

    [Fact]
    public void ArrowsStopAtTheEnds()
    {
        Assert.Equal(4, SearchNavigationPolicy.Move(4, 1, Rows));
        Assert.Equal(1, SearchNavigationPolicy.Move(1, -1, Rows));
    }

    [Fact]
    public void EnterPicksTheHighlightOrTheFirstSelectableRow()
    {
        Assert.Equal(2, SearchNavigationPolicy.Pick(2, Rows));
        Assert.Equal(1, SearchNavigationPolicy.Pick(0, Rows));
        Assert.Equal(1, SearchNavigationPolicy.Pick(-1, Rows));
        Assert.Equal(-1, SearchNavigationPolicy.Pick(-1, [false, false]));
        Assert.Equal(-1, SearchNavigationPolicy.Move(-1, 1, Array.Empty<bool>()));
    }
}

public sealed class QuantityPolicyTests
{
    [Theory]
    [InlineData(5, 1, 6)]
    [InlineData(5, -10, 1)]
    [InlineData(999_998, 10, 999_999)]
    [InlineData(int.MaxValue, 1000, 999_999)]
    public void StepsStayWithinBounds(int value, int delta, int expected)
        => Assert.Equal(expected, QuantityPolicy.Step(value, delta, QuantityPolicy.OrderMinimum, QuantityPolicy.OrderMaximum));

    [Fact]
    public void ClampToleratesSwappedBounds()
        => Assert.Equal(5, QuantityPolicy.Clamp(9, 5, 1));

    [Fact]
    public void AbsoluteModeAddsOnTopOfInventory()
    {
        var explanation = QuantityIntentPolicy.Explain(false, 3, 2);
        Assert.Equal(3, explanation.ToProduce);
        Assert.Equal("库存已有 2个，本次再新增 3个（完成后共 5个）。", explanation.Text);
        Assert.Equal("本次新增 3个。", QuantityIntentPolicy.Explain(false, 3, 0).Text);
    }

    [Fact]
    public void RestockModeOnlyFillsTheGap()
    {
        var gap = QuantityIntentPolicy.Explain(true, 12, 7);
        Assert.Equal(5, gap.ToProduce);
        Assert.False(gap.AlreadySatisfied);
        Assert.Equal("库存已有 7个，补到 12个 还需新增 5个。", gap.Text);

        var satisfied = QuantityIntentPolicy.Explain(true, 5, 9);
        Assert.Equal(0, satisfied.ToProduce);
        Assert.True(satisfied.AlreadySatisfied);
    }
}

public sealed class ListEditPolicyTests
{
    [Fact]
    public void UndoRestoresTheExactListOnce()
    {
        var list = new List<string> { "a", "b", "c" };
        var undo = new UndoBuffer<string>();
        var now = DateTimeOffset.UnixEpoch;
        undo.Capture(list, "恢复 b", now);
        list.RemoveAt(1);

        Assert.True(undo.CanUndo(now));
        Assert.True(undo.TryUndo(list, now.AddSeconds(1)));
        Assert.Equal(["a", "b", "c"], list);
        Assert.False(undo.TryUndo(list, now.AddSeconds(2)));
    }

    [Fact]
    public void UndoExpiresAndCanBeInvalidated()
    {
        var list = new List<int> { 1, 2 };
        var undo = new UndoBuffer<int>();
        var now = DateTimeOffset.UnixEpoch;
        undo.Capture(list, "清空", now);
        list.Clear();
        Assert.False(undo.CanUndo(now + UndoBuffer<int>.Lifetime));
        Assert.False(undo.TryUndo(list, now + UndoBuffer<int>.Lifetime));
        Assert.Empty(list);

        undo.Capture([3], "x", now);
        undo.Invalidate();
        Assert.False(undo.CanUndo(now));
        Assert.Equal(string.Empty, undo.Description);
    }

    [Fact]
    public void ReorderGuardsTheEdges()
    {
        Assert.False(ListReorderPolicy.CanMoveUp(0, 3));
        Assert.True(ListReorderPolicy.CanMoveUp(2, 3));
        Assert.False(ListReorderPolicy.CanMoveDown(2, 3));
        var list = new List<char> { 'a', 'b', 'c' };
        Assert.True(ListReorderPolicy.Move(list, 2, 1));
        Assert.Equal(['a', 'c', 'b'], list);
        Assert.False(ListReorderPolicy.Move(list, 0, 3));
        Assert.False(ListReorderPolicy.Move(list, 1, 1));
    }

    [Fact]
    public void LoadingAPresetAsksOnlyWhenTheBatchHasOrders()
    {
        Assert.False(PresetLoadPolicy.NeedsConfirmation(0));
        Assert.True(PresetLoadPolicy.NeedsConfirmation(1));
    }

    [Fact]
    public void HistoryFilterMatchesItemPartnerWorldAndId()
    {
        var entries = new[]
        {
            new ProductionHistoryEntry { ItemId = 5057, ItemName = "钛铜锭", WorldName = "神意之地" },
            new ProductionHistoryEntry { ItemId = 12, ItemName = "火之晶簇", TradePartner = "露露雅" },
        };
        Assert.Single(HistoryFilterPolicy.Filter(entries, "钛铜"));
        Assert.Single(HistoryFilterPolicy.Filter(entries, "露露"));
        Assert.Single(HistoryFilterPolicy.Filter(entries, "神意"));
        Assert.Single(HistoryFilterPolicy.Filter(entries, "5057"));
        Assert.Same(entries, HistoryFilterPolicy.Filter(entries, "  "));
        Assert.Empty(HistoryFilterPolicy.Filter(entries, "不存在"));
    }

    [Fact]
    public void PurchaseTotalsNeverPresentAPartialSumAsTheBudget()
    {
        var totals = PurchaseSummaryPolicy.Summarize(
        [
            new PurchaseConfirmationItem { Quantity = 6, MaxUnitPrice = 1_200 },
            new PurchaseConfirmationItem { Quantity = 99, MaxUnitPrice = 0 },
            new PurchaseConfirmationItem { Quantity = 4, MaxUnitPrice = 8_500, RequireHq = true },
        ]);
        Assert.Equal(3, totals.ItemCount);
        Assert.Equal(109, totals.Units);
        Assert.Equal(6 * 1_200 + 4 * 8_500, totals.BudgetUpperBound);
        Assert.Equal(1, totals.UnboundedCount);
        Assert.Equal(1, totals.HqCount);
    }
}

public sealed class UiFormatTests
{
    [Theory]
    [InlineData(0, "0秒")]
    [InlineData(1.2, "2秒")]
    [InlineData(65, "1分05秒")]
    [InlineData(3_725, "1小时02分")]
    [InlineData(-5, "0秒")]
    public void DurationsUseTheCompactChineseForm(double seconds, string expected)
        => Assert.Equal(expected, UiFormat.Duration(TimeSpan.FromSeconds(seconds)));

    [Fact]
    public void GilAndAge()
    {
        Assert.Equal("184,600 金币", UiFormat.Gil(184_600));
        Assert.Equal("至少 1,000 金币", UiFormat.Gil(1_000, atLeast: true));
        var now = DateTimeOffset.UnixEpoch.AddHours(1);
        Assert.Equal("刚刚", UiFormat.Age(now.AddSeconds(-2), now));
        Assert.Equal("4分00秒前", UiFormat.Age(now.AddMinutes(-4), now));
    }
}

public sealed class UiTextTests
{
    private static void AllLabelled<T>(Func<T, string> label)
        where T : struct, Enum
    {
        foreach (var value in Enum.GetValues<T>())
        {
            var text = label(value);
            Assert.False(string.IsNullOrWhiteSpace(text), $"{typeof(T).Name}.{value} has no label");
            Assert.NotEqual(value.ToString(), text);
        }
    }

    [Fact]
    public void EveryEnumShownInTheUiHasAChineseLabel()
    {
        AllLabelled<OperationMode>(UiText.OperationMode);
        AllLabelled<OrderSourceIntent>(UiText.SourceIntent);
        AllLabelled<MaterialSourceType>(UiText.MaterialSource);
        AllLabelled<StepType>(UiText.PlanStep);
        AllLabelled<StepStatus>(UiText.PlanStepStatus);
        AllLabelled<CraftingLocation>(UiText.CraftingLocation);
        AllLabelled<MarketPurchaseScope>(UiText.MarketPurchaseScope);
        AllLabelled<GatherCompletionDestination>(UiText.GatherCompletionDestination);
        AllLabelled<AcquisitionStrategy>(UiText.AcquisitionStrategy);
        AllLabelled<SolverGoalKind>(UiText.SolverGoalKind);
        AllLabelled<RiskProfile>(UiText.RiskProfile);
        AllLabelled<SolverStatus>(UiText.SolverStatus);
        AllLabelled<CraftCondition>(UiText.CraftCondition);
        AllLabelled<ProductionHistoryEventType>(UiText.HistoryEvent);
        AllLabelled<ProductionHistoryQuality>(UiText.HistoryQuality);
        AllLabelled<DeliveryState>(UiText.DeliveryState);
        AllLabelled<RetainerListingState>(UiText.RetainerListingState);
    }

    [Fact]
    public void ConditionsUseTheClientNames()
    {
        Assert.Equal("安定", UiText.CraftCondition(CraftCondition.Centered));
        Assert.Equal("结实", UiText.CraftCondition(CraftCondition.Sturdy));
        Assert.Equal("高效", UiText.CraftCondition(CraftCondition.Pliant));
        Assert.Equal("大进展", UiText.CraftCondition(CraftCondition.Malleable));
        Assert.Equal("长持续", UiText.CraftCondition(CraftCondition.Primed));
        Assert.Equal("好兆头", UiText.CraftCondition(CraftCondition.GoodOmen));
        Assert.Equal("强韧", UiText.CraftCondition(CraftCondition.Robust));
    }

    [Fact]
    public void InternalOperationIdsAreShownInChinese()
    {
        Assert.Equal("订单执行", UiText.OperationName("order execution"));
        Assert.Equal("雇员上架", UiText.OperationName("retainer listing"));
        Assert.Equal("正在执行任务", UiText.OperationName(null));
        Assert.Equal("停止外部插件", UiText.OperationName("stop PromeRotation"));
        Assert.Equal("计划检查", UiText.OperationName("计划检查"));
    }

    [Fact]
    public void TimelinePhasesAreShownInChinese()
    {
        Assert.Equal("安全检查", UiText.TimelinePhase("PreFlight"));
        Assert.Equal("核对背包", UiText.TimelinePhase("VerifyInventory"));
        Assert.Equal("简易制作", UiText.TimelinePhase(nameof(StepType.QuickSynth)));
        Assert.Equal(string.Empty, UiText.TimelinePhase(null));
    }

    [Theory]
    [InlineData(SolverStatus.Unsupported, null, "暂不支持")]
    [InlineData(SolverStatus.Infeasible, "Progress is not reachable from this state", "无法完成进展")]
    [InlineData(SolverStatus.Infeasible, "Quality target 21200 is not reachable: admissible upper bound 16619", "16619")]
    [InlineData(SolverStatus.TimedOut, null, "超时")]
    public void SolverFailuresAreShownInChinese(SolverStatus status, string? reason, string expected)
    {
        var text = SolverFailureText.Describe(status, reason);
        Assert.Contains(expected, text, StringComparison.Ordinal);
        Assert.DoesNotContain("reachable", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ExecuteButtonFollowsTheConfiguredMode()
    {
        Assert.Equal("执行批量订单", UiText.OperationModeAction(OperationMode.Orders));
        Assert.Equal("附着当前制作", UiText.OperationModeAction(OperationMode.Assist));
        Assert.All(Enum.GetValues<OperationMode>(), mode => Assert.False(string.IsNullOrWhiteSpace(UiText.OperationModeAction(mode))));
    }
}

// Reads the active scheme through the static tokens (夜间 by default); shares a
// collection with the tests that switch schemes.
[Collection(LuminPaletteCollection.Name)]
public sealed class LuminPaletteTests
{
    private static readonly (string Name, Vector4 Color)[] Surfaces =
    [
        (nameof(LuminPalette.Background), LuminPalette.Background),
        (nameof(LuminPalette.Panel), LuminPalette.Panel),
        (nameof(LuminPalette.Card), LuminPalette.Card),
        (nameof(LuminPalette.Widget), LuminPalette.Widget),
    ];

    [Theory]
    [InlineData(nameof(LuminPalette.TextPrimary))]
    [InlineData(nameof(LuminPalette.TextSecondary))]
    [InlineData(nameof(LuminPalette.TextMuted))]
    public void TextTokensStayReadableOnEverySurface(string token)
    {
        var color = token switch
        {
            nameof(LuminPalette.TextPrimary) => LuminPalette.TextPrimary,
            nameof(LuminPalette.TextSecondary) => LuminPalette.TextSecondary,
            _ => LuminPalette.TextMuted,
        };
        foreach (var (name, surface) in Surfaces)
            Assert.True(LuminPalette.ContrastRatio(color, surface) >= 4.5, $"{token} on {name}: {LuminPalette.ContrastRatio(color, surface):0.00}");
    }

    [Fact]
    public void OldCaptionGreyWasBelowTheBodyTextThreshold()
    {
        // The pre-redesign Text token (110,110,129) on the window background: kept as the
        // disabled colour only.
        var old = LuminPalette.Rgb(110, 110, 129);
        Assert.True(LuminPalette.ContrastRatio(old, LuminPalette.Rgb(25, 25, 28)) < 4.5);
        Assert.True(LuminPalette.ContrastRatio(LuminPalette.TextDisabled, LuminPalette.Card) < 4.5);
    }

    [Fact]
    public void StatusAndAccentTextIsReadableOnCards()
    {
        foreach (var tone in Enum.GetValues<LuminTone>())
        {
            Assert.True(LuminPalette.ContrastRatio(LuminPalette.Tone(tone), LuminPalette.Card) >= 4.5, $"{tone} tone");
            Assert.True(LuminPalette.ContrastRatio(LuminPalette.ToneText(tone), LuminPalette.Soft(tone, 0.18f)) >= 4.5, $"{tone} chip text");
        }
    }

    [Fact]
    public void FilledButtonsKeepTheirLabelsReadable()
    {
        Assert.True(LuminPalette.ContrastRatio(LuminPalette.OnAccent, LuminPalette.Accent) >= 4.5);
        Assert.True(LuminPalette.ContrastRatio(LuminPalette.Rgb(255, 255, 255), LuminPalette.Emergency) >= 4.5);
    }

    [Fact]
    public void ContrastMathMatchesKnownValues()
    {
        Assert.Equal(21.0, LuminPalette.ContrastRatio(LuminPalette.Rgb(255, 255, 255), LuminPalette.Rgb(0, 0, 0)), 3);
        Assert.Equal(1.0, LuminPalette.ContrastRatio(LuminPalette.Card, LuminPalette.Card), 6);
        // A half-transparent white over black composites before measuring.
        Assert.True(LuminPalette.ContrastRatio(new Vector4(1, 1, 1, 0.5f), LuminPalette.Rgb(0, 0, 0)) < 21.0);
    }
}

public sealed class DebouncedSearchTests
{
    private static DebouncedSearch<string> Create(List<string> calls)
        => new(
            (query, limit) =>
            {
                calls.Add(query);
                return new[] { "钛铜锭", "钛铜矿", "火之晶簇" }.Where(name => name.Contains(query)).Take(limit).ToArray();
            },
            limit: 10,
            delay: TimeSpan.FromMilliseconds(200),
            schedule: work => work());

    [Fact]
    public void TypingBurstRunsOneSearchAfterTheDelay()
    {
        var calls = new List<string>();
        var search = Create(calls);
        var t0 = DateTimeOffset.UnixEpoch;
        search.Request("钛", t0);
        search.Request("钛铜", t0.AddMilliseconds(50));
        Assert.False(search.Poll(t0.AddMilliseconds(100)));
        Assert.True(search.IsSearching);
        Assert.Empty(calls);

        search.Poll(t0.AddMilliseconds(260));
        Assert.Equal(["钛铜"], calls);
        Assert.True(search.Poll(t0.AddMilliseconds(270)));
        Assert.Equal("钛铜", search.ResultsQuery);
        Assert.Equal(2, search.Results.Count);
        Assert.False(search.IsSearching);
    }

    [Fact]
    public void ClearingDropsPendingWorkAndStaleResults()
    {
        var calls = new List<string>();
        var search = Create(calls);
        var t0 = DateTimeOffset.UnixEpoch;
        search.Request("钛铜", t0);
        search.Request("   ", t0.AddMilliseconds(10));
        search.Poll(t0.AddSeconds(1));
        Assert.Empty(calls);
        Assert.Empty(search.Results);
        Assert.False(search.IsSearching);
    }

    [Fact]
    public void FlushRunsImmediatelyForEnter()
    {
        var calls = new List<string>();
        var search = Create(calls);
        var t0 = DateTimeOffset.UnixEpoch;
        search.Request("火", t0);
        search.Flush(t0);
        Assert.Equal(["火"], calls);
        Assert.True(search.Poll(t0));
        Assert.Equal(["火之晶簇"], search.Results);
    }

    [Fact]
    public void ResultsOfAnOlderRequestAreNeverPublished()
    {
        var pending = new List<Func<Task>>();
        var search = new DebouncedSearch<string>((query, _) => [query], 5, TimeSpan.Zero, work =>
        {
            pending.Add(work);
            return Task.CompletedTask;
        });
        var t0 = DateTimeOffset.UnixEpoch;
        search.Request("old", t0);
        search.Poll(t0);
        search.Request("new", t0);
        search.Poll(t0);
        Assert.Equal(2, pending.Count);

        pending[1]();
        pending[0]();
        Assert.True(search.Poll(t0));
        Assert.Equal(["new"], search.Results);
        Assert.False(search.Poll(t0));
    }

    [Fact]
    public void SearchFailuresBecomeAnErrorInsteadOfThrowing()
    {
        var search = new DebouncedSearch<string>((_, _) => throw new InvalidOperationException("boom"), 5, TimeSpan.Zero, work => work());
        var t0 = DateTimeOffset.UnixEpoch;
        search.Request("x", t0);
        search.Poll(t0);
        Assert.True(search.Poll(t0));
        Assert.Empty(search.Results);
        Assert.Equal("boom", search.Error);
    }
}
