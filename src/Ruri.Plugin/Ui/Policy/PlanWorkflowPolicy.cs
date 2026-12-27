using System.Collections.Generic;
using Ruri.Ui.Lumin;

namespace Ruri.Ui.Policy;

/// <summary>
/// The three-step order workflow (添加订单 → 检查计划 → 开始执行) shown as a stepper so the
/// player always sees which step comes next and why execution is not yet available.
/// </summary>
internal static class PlanWorkflowPolicy
{
    public static IReadOnlyList<LuminStep> Steps(
        int orderCount,
        bool? lastResultSuccess,
        bool planCheckRunning,
        bool executing,
        bool confirmingPurchase)
    {
        var hasOrders = orderCount > 0;
        var add = hasOrders
            ? new LuminStep("添加订单", LuminStepState.Done)
            : new LuminStep("添加订单", LuminStepState.Current, "在“订单”页搜索物品并加入批量订单。");

        LuminStep check;
        if (!hasOrders)
            check = new LuminStep("检查计划", LuminStepState.Pending);
        else if (planCheckRunning)
            check = new LuminStep("检查中…", LuminStepState.Current, "正在检查材料与执行步骤。");
        else if (lastResultSuccess == true)
            check = new LuminStep("检查计划", LuminStepState.Done);
        else if (lastResultSuccess == false)
            check = new LuminStep("检查未通过", LuminStepState.Blocked, "处理下方原因后重新检查（Ctrl+Enter）。");
        else
            check = new LuminStep("检查计划", LuminStepState.Current, "检查材料和步骤，不购买、不制作（Ctrl+Enter）。");

        LuminStep run;
        if (executing)
            run = new LuminStep("执行中…", LuminStepState.Current, "实时进度见“运行状态”。");
        else if (confirmingPurchase)
            run = new LuminStep("等待采购确认", LuminStepState.Current, "核对采购清单后确认开始。");
        else if (lastResultSuccess == true && hasOrders)
            run = new LuminStep("开始执行", LuminStepState.Current, "计划已通过检查（Ctrl+Shift+Enter 执行）。");
        else
            run = new LuminStep("开始执行", LuminStepState.Pending);

        return [add, check, run];
    }
}

/// <summary>
/// Keyboard navigation over search results: arrows move the highlight across selectable
/// rows only, Enter picks the highlight (or the first selectable row).
/// </summary>
internal static class SearchNavigationPolicy
{
    public static int Move(int current, int delta, IReadOnlyList<bool> selectable)
    {
        if (selectable.Count == 0 || delta == 0)
            return Normalize(current, selectable);

        var step = delta > 0 ? 1 : -1;
        var index = current < 0 || current >= selectable.Count
            ? (step > 0 ? -1 : selectable.Count)
            : current;
        for (var i = 0; i < selectable.Count; i++)
        {
            index += step;
            if (index < 0 || index >= selectable.Count)
                return Normalize(current, selectable);
            if (selectable[index])
                return index;
        }

        return Normalize(current, selectable);
    }

    /// <summary>Index Enter should pick: the highlighted row if selectable, else the first selectable row, else -1.</summary>
    public static int Pick(int current, IReadOnlyList<bool> selectable)
    {
        if (current >= 0 && current < selectable.Count && selectable[current])
            return current;
        for (var i = 0; i < selectable.Count; i++)
        {
            if (selectable[i])
                return i;
        }

        return -1;
    }

    private static int Normalize(int current, IReadOnlyList<bool> selectable)
        => current >= 0 && current < selectable.Count && selectable[current] ? current : -1;
}
