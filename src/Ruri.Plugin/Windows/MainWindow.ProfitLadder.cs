using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Bindings.ImGui;
using Ruri.Core.Market;
using Ruri.Core.Models;
using Ruri.Planning.Market;
using Ruri.Ui.Lumin;

namespace Ruri.Windows;

// 收益 · 自给滑杆: one slider from "buy everything" to "make everything that can be made". Each
// level is a set of source pins (SourceLadder); releasing the slider writes them to the orders /
// plan through the same path as a manual source change, which triggers the recalculation.
public sealed partial class MainWindow
{
    private const string LadderLeftLabel = "全部购买";
    private const string LadderRightLabel = "尽量自给";

    private int? _profitLadderDrag;

    private void DrawProfitLadder(SourceLadder ladder, bool locked)
    {
        if (ladder.Count == 0)
            return;

        var pins = ProfitSubjectPins();
        var current = ladder.LevelOf(pins);
        var level = _profitLadderDrag ?? current ?? ladder.NearestLevel(pins);

        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(LuminTheme.TextSecondary, LadderLeftLabel);
        ImGui.SameLine(0, LuminTheme.S(8));
        var spacing = LuminTheme.S(8);
        var sliderWidth = MathF.Max(LuminTheme.S(120), ImGui.GetContentRegionAvail().X - ImGui.CalcTextSize(LadderRightLabel).X - spacing);
        ImGui.SetNextItemWidth(sliderWidth);
        using (LuminScope.Disabled(locked))
        {
            if (ImGui.SliderInt("##profit-ladder", ref level, 0, ladder.Count, LadderFormat(level, ladder.Count)))
                _profitLadderDrag = level;
            if (ImGui.IsItemDeactivatedAfterEdit())
                ApplyProfitLadder(ladder, level);
            if (!ImGui.IsItemActive())
                _profitLadderDrag = null;
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            ImGui.SetTooltip(locked
                ? "正在运行，暂时不能改来源。"
                : "往右：更多材料自己采集 / 制作；往左：更多材料直接买。\n松开后自动重新计算，并保存到订单 / 方案。");
        }

        ImGui.SameLine(0, spacing);
        ImGui.TextColored(LuminTheme.TextSecondary, LadderRightLabel);

        LuminWidgets.Caption(LadderSummary(ladder, level));
        if (current is null && _profitLadderDrag is null)
            LuminWidgets.Caption("来源手动改过，和滑杆的档位对不上；拖动滑杆会按档位重新设置。");
        if (_configuration.AcquisitionStrategy == AcquisitionStrategy.SelfSufficient && level < ladder.Count)
            LuminFeedback.Banner("profit-ladder-strategy", LuminTone.Warn, "材料策略是“自给自足”，不允许购买。要按滑杆买材料，请先在设置里换一个材料策略。");
        LuminLayout.Gap(LuminTheme.SpaceXs);
    }

    private static string LadderFormat(int level, int count)
        => level <= 0 ? LadderLeftLabel : level >= count ? "全部自给" : $"自己做 {level} / {count} 种";

    private string LadderSummary(SourceLadder ladder, int level)
    {
        if (level <= 0)
            return "能买的材料都从交易板买；买不到的才自己做。";
        if (level >= ladder.Count)
            return "能采集、制作的都自己来；只能买的材料和水晶照样买。";

        var names = ladder.Steps.Take(level).Select(step => _itemCatalog.Find(step.ItemId)?.Name ?? $"物品 {step.ItemId}").ToArray();
        var shown = string.Join("、", names.Take(3));
        var more = names.Length > 3 ? $" 等 {names.Length} 种" : string.Empty;
        return $"自己做：{shown}{more}，其余购买。先做每分钟省钱最多的。";
    }

    private void ApplyProfitLadder(SourceLadder ladder, int level)
    {
        var pins = ladder.PinsAt(level).ToDictionary(static p => p.Key, static p => (MaterialSourceType?)p.Value);
        ApplyProfitPins(pins);
        _statusMessage = $"材料来源已按滑杆设置：{LadderFormat(level, ladder.Count)}。";
    }
}
