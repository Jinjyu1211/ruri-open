using System;
using System.Linq;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Ruri.Crafting.Solvers;
using Ruri.Core.Models;
using Ruri.Ui.Lumin;
using SCS = SirenCraft.Solver;

namespace Ruri.Windows;

// 诊断 → 求解器: exposes SirenCraft 0.1.5's Tuning knobs (pace, safe-below,
// timed pace, search depth) with upstream presets, custom values and reset.
public sealed partial class MainWindow
{
    private bool _solverTuningOpen = true;

    internal static SCS.Tuning ToKernelTuning(SirenCraftTuningSettings settings) => new()
    {
        Pace = settings.Pace,
        SafeBelow = settings.SafeBelow,
        TimedPace = settings.TimedPace,
        Depth = settings.Depth,
    };

    private void DrawSolverTuningCard()
    {
        using var card = LuminLayout.Card("solver-tuning");
        var caret = _solverTuningOpen ? FontAwesomeIcon.ChevronDown : FontAwesomeIcon.ChevronRight;
        var caretWidth = LuminButtons.Width(string.Empty, caret);
        if (LuminButtons.Button("solver-tuning-fold", string.Empty, caret,
                LuminButtonKind.Ghost, caretWidth, tooltip: _solverTuningOpen ? "收起求解参数" : "展开求解参数"))
            _solverTuningOpen = !_solverTuningOpen;
        ImGui.SameLine(0, LuminTheme.S(6));
        LuminLayout.CardTitle("求解参数", FontAwesomeIcon.SlidersH,
            "SirenCraft 0.1.6 · 默认适合大多数配方，不确定就不用动");
        if (!_solverTuningOpen)
            return;

        var tuning = ToKernelTuning(_configuration.SirenCraftTuning);
        LuminLayout.Gap(LuminTheme.SpaceXs);
        LuminWidgets.Caption("百分数与档位说明来自上游实测，具体效果随装备与配方变化；目标选“只冲最高”时，求稳时机与限时任务节奏不起作用。");

        foreach (var knob in SCS.Knob.All)
        {
            var preset = knob.PresetOf(tuning);
            var preview = preset?.Name ?? $"自己填的 {knob.Text(knob.Of(tuning))}";
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(LuminTheme.TextPrimary, knob.Name);
            ImGui.SameLine(0, LuminTheme.S(8));
            ImGui.SetNextItemWidth(LuminTheme.S(220));
            if (ImGui.BeginCombo($"##solverTuning-{knob.Id}", preview))
            {
                foreach (var option in knob.Presets)
                {
                    var label = Math.Abs(option.Value - knob.Default) < knob.Step / 2
                        ? $"{option.Name}（默认）" : option.Name;
                    if (ImGui.Selectable(label, option == preset))
                        ApplySolverTuning(knob.Set(tuning, option.Value));
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip(option.Note);
                }
                ImGui.EndCombo();
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(knob.About);
            LuminWidgets.Caption(preset?.Note ?? knob.About);
        }

        LuminLayout.Gap(LuminTheme.SpaceXs);
        if (ImGui.TreeNode("自己填数值##solverTuningCustom"))
        {
            foreach (var knob in SCS.Knob.All.Where(static k => k.Presets.Count > 2))
            {
                var value = knob.Of(tuning);
                LuminLayout.Gap(LuminTheme.SpaceXs);
                ImGui.TextColored(LuminTheme.TextPrimary, knob.Name);
                ImGui.SetNextItemWidth(LuminTheme.S(200));
                if (ImGui.SliderFloat($"##solverTuningSlide-{knob.Id}", ref value, knob.Min, knob.Max, string.Empty))
                    ApplySolverTuning(knob.Set(tuning, value));
                ImGui.SameLine(0, LuminTheme.S(8));
                ImGui.SetNextItemWidth(LuminTheme.S(140));
                if (ImGui.InputFloat($"{knob.Unit}##solverTuningType-{knob.Id}", ref value,
                        knob.Step, knob.Step * 10, $"%.{knob.Digits}f"))
                    ApplySolverTuning(knob.Set(tuning, value));
                LuminWidgets.Caption($"{knob.About} 范围 {knob.Min:0.##}～{knob.Text(knob.Max)}，默认 {knob.Text(knob.Default)}。");
            }
            ImGui.TreePop();
        }

        LuminLayout.Gap(LuminTheme.SpaceXs);
        if (LuminButtons.Button("solver-tuning-reset", "全部恢复默认", FontAwesomeIcon.Undo,
                LuminButtonKind.Secondary, enabled: !tuning.IsDefault(),
                disabledReason: "当前已经是上游默认值。"))
            ApplySolverTuning(new SCS.Tuning());
    }

    private void ApplySolverTuning(SCS.Tuning tuning)
    {
        var settings = new SirenCraftTuningSettings
        {
            Pace = tuning.Pace,
            SafeBelow = tuning.SafeBelow,
            TimedPace = tuning.TimedPace,
            Depth = tuning.Depth,
        };
        _configuration.SirenCraftTuning = settings;
        _host.ApplySirenCraftTuning(settings);
        _host.SaveConfiguration();
    }
}
