using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Ruri.Core.Crafting;
using Ruri.Ui.Lumin;
using Ruri.Ui.Policy;

namespace Ruri.Ui.Views;

/// <summary>
/// Read-only view of a live craft observation: status, progress/quality/durability/CP
/// meters, the current condition and active buffs. Shared by the floating
/// CraftProgressWindow and the 工作台 → 运行状态 page so both always agree.
/// </summary>
internal static class CraftProgressView
{
    public static void Draw(CraftSnapshot snapshot, bool showHeader, string? recipeName = null)
    {
        if (showHeader && recipeName is not null)
            LuminWidgets.TextWrapped(LuminTheme.TextPrimary, recipeName);

        var (label, tone, icon) = snapshot.IsComplete ? ("制作完成", LuminTone.Good, FontAwesomeIcon.CheckCircle)
            : snapshot.IsFailed ? ("制作失败", LuminTone.Bad, FontAwesomeIcon.TimesCircle)
            : snapshot.IsPreparingToCraft ? ("准备开始…", LuminTone.Warn, FontAwesomeIcon.HourglassHalf)
            : snapshot.IsActionExecuting ? ("动作执行中…", LuminTone.Info, FontAwesomeIcon.Bolt)
            : ("等待下一步", LuminTone.Info, FontAwesomeIcon.Clock);
        LuminFeedback.Chip(label, tone, icon);

        if (snapshot.Step is not { } step || snapshot.Bounds is not { } bounds)
        {
            LuminWidgets.TextWrapped(LuminTheme.TextSecondary, snapshot.ErrorMessage ?? "正在读取制作状态…");
            return;
        }

        ImGui.SameLine(0, LuminTheme.S(6));
        LuminFeedback.Chip($"第 {step.Index} 步", LuminTone.Neutral);
        ImGui.SameLine(0, LuminTheme.S(6));
        ConditionChip(step.Condition);

        LuminLayout.Gap(LuminTheme.SpaceXs);
        LuminFeedback.Meter("进度", step.Progress, bounds.MaxProgress, LuminTheme.Accent);
        LuminFeedback.Meter("品质", step.Quality, bounds.MaxQuality, LuminPalette.Current.CraftQuality);
        var durabilityMax = Math.Max(1, bounds.MaxDurability);
        LuminFeedback.Meter("耐久", step.Durability, durabilityMax, step.Durability <= 10 ? LuminTheme.StatusBad : LuminTheme.StatusWarn);
        LuminFeedback.Meter("CP", step.RemainingCP, Math.Max(1, bounds.MaxCP), LuminTheme.StatusInfo);

        var first = true;
        BuffChip("内静", step.InnerQuietStacks, true, ref first);
        BuffChip("俭约", step.WasteNotSteps, false, ref first);
        BuffChip("掌握", step.ManipulationSteps, false, ref first);
        BuffChip("崇敬", step.VenerationSteps, false, ref first);
        BuffChip("改革", step.InnovationSteps, false, ref first);
        BuffChip("阔步", step.GreatStridesSteps, false, ref first);
        BuffChip("最终确认", step.FinalAppraisalSteps, false, ref first);
        BuffChip("坚信", step.MuscleMemorySteps, false, ref first);
        if (first)
            LuminWidgets.Caption("当前没有增益效果。");
    }

    /// <summary>Condition badge coloured like the in-game status orb.</summary>
    public static void ConditionChip(CraftCondition condition)
    {
        var color = LuminPalette.Current.Condition(condition);
        LuminFeedback.ChipColored(UiText.CraftCondition(condition), color, tooltip: "当前制作状态");
    }

    private static void BuffChip(string name, int value, bool stacks, ref bool first)
    {
        if (value <= 0)
            return;
        var text = stacks ? $"{name} {value} 层" : $"{name} {value} 步";
        if (!first)
        {
            ImGui.SameLine(0, LuminTheme.S(6));
            if (ImGui.GetContentRegionAvail().X < LuminFeedback.ChipWidth(text))
                ImGui.NewLine();
        }

        LuminFeedback.Chip(text, LuminTone.Accent, tooltip: stacks ? $"{name}：{value} 层" : $"{name}：剩余 {value} 步");
        first = false;
    }
}
