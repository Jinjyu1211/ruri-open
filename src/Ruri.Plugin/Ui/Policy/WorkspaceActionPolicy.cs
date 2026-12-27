using Ruri.Core.Modes;
using Ruri.Ui.Lumin;

namespace Ruri.Ui.Policy;

/// <summary>Everything the workspace header needs to decide what may run (one frame snapshot).</summary>
internal readonly record struct WorkspaceActionInput(
    bool Running,
    bool PlanCheckRunning,
    bool EmergencyStop,
    bool ConfirmingPurchase,
    OperationMode Mode,
    bool RecipeDataReady,
    bool ItemCatalogReady,
    int OrderCount,
    bool? LastResultSuccess,
    bool AssistHasUsableStep,
    bool LiveExecutionAvailable,
    bool QuestionableAvailable);

/// <summary>Derived enablement plus the human-readable reasons shown on disabled controls.</summary>
internal readonly record struct WorkspaceActionState(
    bool CanPlan,
    bool CanExecute,
    bool PlanVerified,
    string Guard,
    string PlanGuard);

/// <summary>Header status chip content.</summary>
internal readonly record struct WorkspaceStatus(string Label, LuminTone Tone, bool Pulse);

/// <summary>
/// Pure gating for the check / execute commands and the status chip. Execution
/// of order modes requires an idle, non-latched plugin and a plan whose last check passed.
/// </summary>
internal static class WorkspaceActionPolicy
{
    public static WorkspaceActionState Evaluate(in WorkspaceActionInput input)
    {
        var idle = !input.Running && !input.EmergencyStop && !input.ConfirmingPurchase;
        var canPlan = idle && input.RecipeDataReady && input.ItemCatalogReady && input.OrderCount > 0;
        var verified = input.LastResultSuccess == true;
        var canExecute = idle && input.Mode switch
        {
            OperationMode.Orders or OperationMode.PerpetualOrders => canPlan && verified,
            OperationMode.Assist => input.AssistHasUsableStep && input.LiveExecutionAvailable,
            OperationMode.Developer => true,
            OperationMode.Leveling => input.QuestionableAvailable,
            _ => false,
        };

        var guard = GuardMessage(input, canPlan, canExecute, verified);
        var planGuard = string.IsNullOrWhiteSpace(guard)
            ? input.OrderCount == 0 ? "请先添加批量订单，再检查计划。" : "物品或配方数据尚未就绪。"
            : guard;
        return new WorkspaceActionState(canPlan, canExecute, verified, guard, planGuard);
    }

    private static string GuardMessage(in WorkspaceActionInput input, bool canPlan, bool canExecute, bool planVerified)
    {
        if (input.EmergencyStop)
        {
            return input.Running
                ? "紧急停止已触发，当前任务正在退出；完成后才能确认并复位。"
                : "自动化已锁定，请确认停止原因后点击“确认并复位”。";
        }

        if (input.ConfirmingPurchase)
            return "等待采购确认；可在清单中确认开始，或返回修改订单。";
        if (input.Running)
        {
            return input.PlanCheckRunning
                ? "正在检查材料与执行步骤，不会购买或制作。可以取消检查。"
                : "任务正在执行，订单与设置暂时锁定。详细进度见“运行状态”。";
        }

        if (input.Mode is OperationMode.Orders or OperationMode.PerpetualOrders)
        {
            if (!input.ItemCatalogReady || !input.RecipeDataReady)
                return "正在加载游戏物品与配方数据，完成后才能检查计划。";
            if (input.OrderCount == 0)
                return "在“订单”页搜索物品并添加，然后检查计划。";
            if (!canPlan)
                return "当前计划还不能检查，请查看订单和数据状态。";
            if (!planVerified)
            {
                return input.LastResultSuccess == false
                    ? "检查未通过，请在“计划”页处理原因后重新检查。"
                    : "请先检查计划；通过后即可开始执行。";
            }
        }

        if (!canExecute)
        {
            return input.Mode == OperationMode.Assist
                ? "制作辅助需要先手动开始制作，并启用本地制作。"
                : "当前模式尚未满足运行条件，请查看该模式的设置。";
        }

        return string.Empty;
    }

    /// <summary>Status chip label/tone (identical vocabulary to the previous header).</summary>
    public static WorkspaceStatus Status(bool emergency, bool confirming, bool running, bool planCheckRunning, bool? lastResultSuccess)
    {
        if (emergency)
            return new WorkspaceStatus("紧急停止", LuminTone.Bad, false);
        if (confirming)
            return new WorkspaceStatus("等待采购确认", LuminTone.Warn, true);
        if (running)
            return new WorkspaceStatus(planCheckRunning ? "检查中" : "执行中", LuminTone.Info, true);
        return lastResultSuccess switch
        {
            false => new WorkspaceStatus("需要处理", LuminTone.Warn, false),
            true => new WorkspaceStatus("检查通过", LuminTone.Good, false),
            _ => new WorkspaceStatus("就绪", LuminTone.Good, false),
        };
    }
}

/// <summary>Header layout: one row when the status text keeps a usable width, else two rows.</summary>
internal static class HeaderLayoutPolicy
{
    /// <summary>Minimum width (design px) the status message keeps before the header wraps.</summary>
    public const float MinimumMessageWidth = 150f;

    public static bool UseSingleRow(float available, float chipWidth, float actionsWidth, float gap, float minimumMessageWidth)
        => chipWidth + gap + minimumMessageWidth + gap + actionsWidth <= available;
}
