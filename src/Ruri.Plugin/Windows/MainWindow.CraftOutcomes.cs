using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Ruri.Core.Models;
using Ruri.Crafting.Solvers;
using Ruri.Ui.Lumin;

namespace Ruri.Windows;

// 诊断 → 制作记录: read-only log of finished / failed crafts, persisted by the plugin host.
// Successful crafts carry step count and elapsed time; failures carry the reason and its category.
public sealed partial class MainWindow
{
    private static readonly string[] CraftOutcomeFilterLabels = ["全部", "制作成功", "制作失败"];
    private static readonly LuminColumn[] CraftOutcomeColumns =
    [
        LuminColumn.Fixed("时间", 116),
        LuminColumn.Fixed("结果", 62),
        LuminColumn.Fill("物品 / 配方", 2f),
        LuminColumn.Fixed("步骤", 54, true),
        LuminColumn.Fixed("制作时长", 90, true),
        LuminColumn.Fixed("进度 / 品质", 130),
        LuminColumn.Fill("失败归类 / 来源", 3f),
    ];

    private static readonly LuminColumn[] CraftOutcomeStepColumns =
    [
        LuminColumn.Fixed("#", 34, true),
        LuminColumn.Fixed("技能", 122),
        LuminColumn.Fixed("球色", 60),
        LuminColumn.Fixed("进度", 102, true),
        LuminColumn.Fixed("品质", 116, true),
        LuminColumn.Fixed("耐久", 56, true),
        LuminColumn.Fixed("CP", 52, true),
        LuminColumn.Fill("增益 / 决策", 2f),
        LuminColumn.Fixed("耗时", 64, true),
    ];

    private const string SectionDetail = "detail";
    private const string SectionSetup = "setup";
    private const string SectionSteps = "steps";
    private const string SectionStepDetail = "stepDetail";

    private readonly List<CraftOutcomeRecord> _craftOutcomes = [];
    private readonly Dictionary<string, bool> _craftOutcomeSections = new(StringComparer.Ordinal)
    {
        [SectionDetail] = true,
        [SectionSetup] = true,
        [SectionSteps] = true,
        [SectionStepDetail] = true,
    };
    private bool _craftOutcomesLoaded;
    private int _craftOutcomeFilter;
    private int _craftOutcomeSelected = -1;
    private int _craftOutcomeStepSelected = -1;
    private string _craftOutcomeStatus = string.Empty;

    private string CraftOutcomeName(CraftOutcomeRecord entry)
        => !string.IsNullOrWhiteSpace(entry.ItemName)
            ? entry.ItemName
            : _itemCatalog.Find(entry.ItemId)?.Name ?? entry.DisplayName;

    private void EnsureCraftOutcomesLoaded()
    {
        if (_craftOutcomesLoaded)
            return;
        ReloadCraftOutcomes();
    }

    private void ReloadCraftOutcomes()
    {
        _craftOutcomesLoaded = true;
        try
        {
            _craftOutcomes.Clear();
            _craftOutcomes.AddRange(_host.LoadCraftOutcomes()
                .OrderByDescending(static entry => entry.OccurredUtc));
            _craftOutcomeStatus = $"已读取 {_craftOutcomes.Count} 条制作记录。";
        }
        catch (Exception ex)
        {
            _craftOutcomeStatus = $"制作记录读取失败：{ex.Message}";
        }
    }

    private void PersistCraftOutcomes()
    {
        try
        {
            _host.SaveCraftOutcomes(_craftOutcomes);
        }
        catch (Exception ex)
        {
            _craftOutcomeStatus = $"制作记录保存失败：{ex.Message}";
        }
    }

    private void DrawCraftOutcomes()
    {
        EnsureCraftOutcomesLoaded();
        var summary = CraftOutcomeSummary.From(_craftOutcomes);
        LuminFeedback.StatTiles("craft-outcome-summary",
        [
            new LuminStat("已制作", summary.Succeeded.ToString(), LuminTone.Good,
                "已完工并记录步骤数与用时的制作次数。"),
            new LuminStat("制作失败", summary.Failed.ToString(),
                summary.Failed == 0 ? LuminTone.Good : LuminTone.Bad,
                summary.StatsFailures == 0 ? null : $"其中属性不足 / 属性未就绪 {summary.StatsFailures} 次"),
            new LuminStat("平均步骤", summary.Succeeded == 0 ? "—" : $"{summary.AverageSteps:0.0} 步"),
            new LuminStat("平均制作时长", summary.Succeeded == 0 ? "—" : $"{summary.AverageSeconds:0.0} 秒"),
        ], 150f);

        LuminLayout.Gap(LuminTheme.SpaceS);
        using (var card = LuminLayout.Card("craft-outcomes"))
        {
            LuminLayout.CardTitle("制作记录", FontAwesomeIcon.ClipboardList,
                $"共 {summary.Total} 条 · 保存在本机 · 最多保留 200 条");
            var allExpanded = _craftOutcomeSections.Values.All(static open => open);
            var foldWidth = LuminButtons.Width(allExpanded ? "折叠详情" : "展开详情",
                allExpanded ? FontAwesomeIcon.Compress : FontAwesomeIcon.Expand);
            var refreshWidth = LuminButtons.Width("刷新", FontAwesomeIcon.Sync);
            var clearWidth = LuminButtons.Width("清空记录", FontAwesomeIcon.TrashAlt);
            LuminLayout.SameLineRight(foldWidth + refreshWidth + clearWidth + LuminTheme.S(16));
            if (LuminButtons.Button("craft-outcome-fold-all", allExpanded ? "折叠详情" : "展开详情",
                    allExpanded ? FontAwesomeIcon.Compress : FontAwesomeIcon.Expand,
                    LuminButtonKind.Secondary, foldWidth,
                    tooltip: "一键收起或展开下方所有详情卡片，方便窗口缩放。"))
            {
                foreach (var key in _craftOutcomeSections.Keys.ToArray())
                    _craftOutcomeSections[key] = !allExpanded;
            }
            ImGui.SameLine(0, LuminTheme.S(8));
            if (LuminButtons.Button("craft-outcome-refresh", "刷新", FontAwesomeIcon.Sync,
                    LuminButtonKind.Secondary, refreshWidth))
                ReloadCraftOutcomes();
            ImGui.SameLine(0, LuminTheme.S(8));
            if (LuminButtons.Button("craft-outcome-clear", "清空记录", FontAwesomeIcon.TrashAlt,
                    LuminButtonKind.Ghost, clearWidth, enabled: _craftOutcomes.Count > 0,
                    disabledReason: "还没有制作记录。"))
            {
                _craftOutcomes.Clear();
                _craftOutcomeSelected = -1;
                _craftOutcomeStepSelected = -1;
                PersistCraftOutcomes();
                _craftOutcomeStatus = "已清空制作记录。";
            }

            LuminLayout.Gap(LuminTheme.SpaceXs);
            var filter = LuminWidgets.ChoicePills("##craftOutcomeFilter", CraftOutcomeFilterLabels,
                _craftOutcomeFilter, width: LuminTheme.S(280));
            if (filter is { } chosen)
            {
                _craftOutcomeFilter = chosen;
                _craftOutcomeSelected = -1;
                _craftOutcomeStepSelected = -1;
            }

            if (!string.IsNullOrWhiteSpace(_craftOutcomeStatus))
            {
                LuminLayout.Gap(LuminTheme.SpaceXs);
                LuminWidgets.Caption(_craftOutcomeStatus);
            }

            LuminLayout.Gap(LuminTheme.SpaceXs);
            var visible = _craftOutcomes
                .Where(entry => _craftOutcomeFilter switch
                {
                    1 => entry.Success,
                    2 => !entry.Success,
                    _ => true,
                })
                .ToArray();
            DrawCraftOutcomeTable(visible);
            DrawCraftOutcomeDetail(visible);
        }
    }

    private void DrawCraftOutcomeTable(IReadOnlyList<CraftOutcomeRecord> entries)
    {
        if (entries.Count == 0)
        {
            LuminWidgets.Caption("还没有符合条件的记录。制作完成后会自动收录步骤数与时长；失败会收录失败原因。");
            return;
        }

        var rowHeight = ImGui.GetTextLineHeight() + LuminTheme.S(14);
        var height = MathF.Min(LuminTheme.S(320), ImGui.GetTextLineHeight() + LuminTheme.S(20) + rowHeight * entries.Count);
        if (!LuminTable.Begin("##craftOutcomes", CraftOutcomeColumns, height))
            return;

        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (LuminTable.Row($"craftOutcome-{i}", rowHeight, i == _craftOutcomeSelected))
                _craftOutcomeSelected = i;
            var tone = entry.Success ? LuminTone.Good : LuminTone.Bad;
            var text = LuminPalette.ToneText(tone);

            ImGui.TextColored(LuminTheme.TextSecondary, entry.OccurredUtc.ToLocalTime().ToString("MM-dd HH:mm:ss"));
            ImGui.TableNextColumn();
            ImGui.TextColored(text, entry.Success ? "成功" : "失败");
            ImGui.TableNextColumn();
            ImGui.TextColored(LuminTheme.TextPrimary, CraftOutcomeName(entry));
            ImGui.TableNextColumn();
            LuminTable.NumberCell(entry.Steps > 0 ? entry.Steps.ToString() : "—");
            ImGui.TableNextColumn();
            LuminTable.NumberCell(entry.DurationText);
            ImGui.TableNextColumn();
            ImGui.TextColored(LuminTheme.TextSecondary,
                entry.MaxProgress > 0 || entry.MaxQuality > 0
                    ? $"{entry.Progress}/{entry.MaxProgress} · {entry.Quality}/{entry.MaxQuality}"
                    : "—");
            ImGui.TableNextColumn();
            ImGui.TextColored(entry.Success ? LuminTheme.TextMuted : LuminPalette.ToneText(LuminTone.Bad),
                entry.Success ? entry.Source : CraftOutcomeDiagnostics.Describe(CraftOutcomeDiagnostics.Classify(entry.FailureReason)));
        }

        LuminTable.End();
    }

    private void DrawCraftOutcomeDetail(IReadOnlyList<CraftOutcomeRecord> entries)
    {
        if (_craftOutcomeSelected < 0 || _craftOutcomeSelected >= entries.Count)
            return;
        var entry = entries[_craftOutcomeSelected];
        LuminLayout.Gap(LuminTheme.SpaceXs);
        using (LuminLayout.Card("craft-outcome-detail"))
        {
            if (CraftOutcomeSection(SectionDetail, "记录详情", FontAwesomeIcon.InfoCircle))
            {
                LuminLayout.KeyValue("结果", entry.Success ? "制作成功" : "制作失败",
                    entry.Success ? LuminPalette.ToneText(LuminTone.Good) : LuminPalette.ToneText(LuminTone.Bad));
                LuminLayout.KeyValue("来源", entry.Source);
                LuminLayout.KeyValue("配方 / 物品", $"#{entry.RecipeId} · {CraftOutcomeName(entry)}（#{entry.ItemId}）");
                LuminLayout.KeyValue("步骤数 / 制作时长", $"{entry.Steps} 步 · {entry.DurationText}");
                if (entry.MaxProgress > 0 || entry.MaxQuality > 0)
                    LuminLayout.KeyValue("进度 / 品质",
                        $"{entry.Progress}/{entry.MaxProgress} · {entry.Quality}/{entry.MaxQuality}");
                if (!entry.Success)
                {
                    LuminLayout.KeyValue("失败归类",
                        CraftOutcomeDiagnostics.Describe(CraftOutcomeDiagnostics.Classify(entry.FailureReason)));
                    LuminWidgets.TextWrapped(LuminPalette.ToneText(LuminTone.Bad),
                        entry.FailureReason ?? "未记录失败原因");
                }

                var copyMacroWidth = LuminButtons.Width("复制宏", FontAwesomeIcon.Copy);
                var exportJsonlWidth = LuminButtons.Width("导出 JSONL", FontAwesomeIcon.FileCode);
                LuminLayout.Gap(LuminTheme.SpaceXs);
                if (LuminButtons.Button("craft-outcome-copy-macro", "复制宏", FontAwesomeIcon.Copy,
                        LuminButtonKind.Secondary, copyMacroWidth, enabled: entry.StepLog.Count > 0,
                        disabledReason: "这条记录没有可复现的操作步骤。"))
                    ImGui.SetClipboardText(CraftOutcomeMacroText(entry));
                ImGui.SameLine(0, LuminTheme.S(8));
                if (LuminButtons.Button("craft-outcome-export-jsonl", "导出 JSONL", FontAwesomeIcon.FileCode,
                        LuminButtonKind.Secondary, exportJsonlWidth,
                        tooltip: "按 SirenCraft 制作记录格式（CraftRecord）追加写入\n下载文件夹 \\ Ruri制作记录-yyyy-MM.jsonl，\n可直接被 SirenCraft 的复盘与统计工具读取。"))
                {
                    try
                    {
                        var path = Ruri.Crafting.Execution.CraftOutcomeJsonl.Append(
                            [entry], $"Ruri {VersionLabel}", SolverRouter.SirenCraftTuning);
                        _craftOutcomeStatus = $"已写入 {path}";
                    }
                    catch (Exception ex)
                    {
                        _craftOutcomeStatus = $"JSONL 写入失败：{ex.Message}";
                    }
                }
            }
        }

        if (entry.Setup is { } setup)
        {
            LuminLayout.Gap(LuminTheme.SpaceXs);
            using (LuminLayout.Card("craft-outcome-setup"))
            {
                if (CraftOutcomeSection(SectionSetup, "复现条件", FontAwesomeIcon.SlidersH))
                {
                    LuminLayout.KeyValue("内核 / 规则",
                        $"{setup.Kernel} · {setup.Ruleset} · 条件标志 {setup.ConditionFlags}");
                    LuminLayout.KeyValue("制作属性",
                        $"Lv.{setup.CrafterLevel} · 作业 {setup.Craftsmanship} · 加工 {setup.Control} · CP {setup.CP}"
                        + (setup.Specialist ? " · 专家" : string.Empty)
                        + (setup.ManipulationUnlocked ? " · 精修解锁" : string.Empty)
                        + (setup.EnhancedGood ? " · 优质工具" : string.Empty));
                    LuminLayout.KeyValue("配方参数",
                        $"配方 Lv.{setup.CraftLevel} · 耐久 {setup.CraftDurability} · 进度 {setup.CraftProgress}"
                        + $" · 品质 {setup.CraftQualityMax} · 要求品质 {setup.RequiredQuality}");
                    LuminLayout.KeyValue("初始观测",
                        $"第 {setup.InitialState.Index} 步 · 球色 {setup.InitialState.Condition}"
                        + $" · 进度 {setup.InitialState.Progress} · 品质 {setup.InitialState.Quality}"
                        + $" · 耐久 {setup.InitialState.Durability} · CP {setup.InitialState.RemainingCP}"
                        + (setup.InitialState.BuffSummary == "—" ? string.Empty : $" · {setup.InitialState.BuffSummary}"));
                }
            }
        }

        if (entry.StepLog.Count > 0)
        {
            LuminLayout.Gap(LuminTheme.SpaceXs);
            using (LuminLayout.Card("craft-outcome-steps"))
            {
                if (CraftOutcomeSection(SectionSteps, "可复现操作步骤", FontAwesomeIcon.ListOl,
                        $"共 {entry.StepLog.Count} 步 · 点击任意行查看前后完整状态与决策依据"))
                {
                    DrawCraftOutcomeStepTable(entry.StepLog);
                    DrawCraftOutcomeStepDetail(entry.StepLog);
                }
            }
        }
    }

    /// <summary>Collapsible card header; individual sections and the global fold button share this state.</summary>
    private bool CraftOutcomeSection(string key, string title, FontAwesomeIcon icon, string? subtitle = null)
    {
        var open = _craftOutcomeSections.GetValueOrDefault(key, true);
        var caret = open ? FontAwesomeIcon.ChevronDown : FontAwesomeIcon.ChevronRight;
        var caretWidth = LuminButtons.Width(string.Empty, caret);
        if (LuminButtons.Button($"craft-outcome-section-{key}", string.Empty, caret,
                LuminButtonKind.Ghost, caretWidth, tooltip: open ? "收起此卡片" : "展开此卡片"))
        {
            open = !open;
            _craftOutcomeSections[key] = open;
        }
        ImGui.SameLine(0, LuminTheme.S(6));
        LuminLayout.CardTitle(title, icon, subtitle);
        return open;
    }

    private void DrawCraftOutcomeStepTable(IReadOnlyList<CraftOutcomeStep> steps)
    {
        var rowHeight = ImGui.GetTextLineHeight() + LuminTheme.S(10);
        var height = MathF.Min(LuminTheme.S(300), ImGui.GetTextLineHeight() + LuminTheme.S(20) + rowHeight * steps.Count);
        if (!LuminTable.Begin("##craftOutcomeSteps", CraftOutcomeStepColumns, height))
            return;

        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            if (LuminTable.Row($"craftOutcomeStep-{i}", rowHeight, i == _craftOutcomeStepSelected))
                _craftOutcomeStepSelected = i;
            var after = step.After;

            ImGui.TextColored(LuminTheme.TextSecondary, step.Index.ToString());
            ImGui.TableNextColumn();
            ImGui.TextColored(LuminTheme.TextPrimary,
                string.IsNullOrEmpty(step.ActionName) ? step.Action.ToString() : step.ActionName);
            ImGui.TableNextColumn();
            ImGui.TextColored(ConditionToneText(step.Before.Condition), step.Before.Condition.ToString());
            ImGui.TableNextColumn();
            LuminTable.NumberCell(DeltaText(step.Before.Progress, after?.Progress, step.Action == Ruri.Core.Crafting.CraftAction.None));
            ImGui.TableNextColumn();
            LuminTable.NumberCell(DeltaText(step.Before.Quality, after?.Quality, step.Action == Ruri.Core.Crafting.CraftAction.None));
            ImGui.TableNextColumn();
            LuminTable.NumberCell(after is null ? $"{step.Before.Durability}" : $"{after.Durability}");
            ImGui.TableNextColumn();
            LuminTable.NumberCell(after is null ? $"{step.Before.RemainingCP}" : $"{after.RemainingCP}");
            ImGui.TableNextColumn();
            ImGui.TextColored(LuminTheme.TextSecondary,
                string.IsNullOrEmpty(step.Decision) ? step.Before.BuffSummary : $"{step.Before.BuffSummary} · {step.Decision}");
            ImGui.TableNextColumn();
            LuminTable.NumberCell(step.ElapsedSeconds > 0 ? $"{step.ElapsedSeconds:0.0}s" : "—");
        }

        LuminTable.End();
    }

    private static Vector4 ConditionToneText(Ruri.Core.Crafting.CraftCondition condition) => condition switch
    {
        Ruri.Core.Crafting.CraftCondition.Poor => LuminPalette.ToneText(LuminTone.Bad),
        Ruri.Core.Crafting.CraftCondition.Normal => LuminTheme.TextSecondary,
        _ => LuminPalette.ToneText(LuminTone.Good),
    };

    private static string DeltaText(int before, int? after, bool unknown)
    {
        if (unknown || after is null)
            return $"{before}";
        return after.Value == before ? $"{before}" : $"{before}→{after.Value}";
    }

    private void DrawCraftOutcomeStepDetail(IReadOnlyList<CraftOutcomeStep> steps)
    {
        if (_craftOutcomeStepSelected < 0 || _craftOutcomeStepSelected >= steps.Count)
            return;
        var step = steps[_craftOutcomeStepSelected];
        var after = step.After;
        LuminLayout.Gap(LuminTheme.SpaceXs);
        using (LuminLayout.Card("craft-outcome-step-detail"))
        {
            if (CraftOutcomeSection(SectionStepDetail, $"第 {step.Index} 步 · {step.ActionName}",
                    FontAwesomeIcon.InfoCircle,
                    $"第 {step.StepNumber} 个观测步 · 宏等待 <wait.{step.MacroWait}> · 已过 {step.ElapsedSeconds:0.0} 秒"))
            {
                if (!string.IsNullOrWhiteSpace(step.Decision))
                    LuminWidgets.TextWrapped(LuminTheme.TextSecondary, $"决策：{step.Decision}");
                LuminLayout.KeyValue("执行前状态",
                    $"球色 {step.Before.Condition} · 进度 {step.Before.Progress} · 品质 {step.Before.Quality}"
                    + $" · 耐久 {step.Before.Durability} · CP {step.Before.RemainingCP} · {step.Before.BuffSummary}");
                if (after is not null)
                    LuminLayout.KeyValue("执行后状态",
                        $"球色 {after.Condition} · 进度 {after.Progress} · 品质 {after.Quality}"
                        + $" · 耐久 {after.Durability} · CP {after.RemainingCP} · {after.BuffSummary}");
                LuminLayout.KeyValue("特殊状态（前）",
                    $"悉心观察 {step.Before.CarefulObservationLeft} · 心魂 {step.Before.HasHeartAndSoul}"
                    + $" · 训练完美 {step.Before.TrainedPerfectionAvailable} · 快速创新 {step.Before.QuickInnovationAvailable}"
                    + $" · 稳手 {step.Before.SteadyHandLeft}/{step.Before.SteadyHandSteps} · 奇迹之材 {step.Before.MaterialMiracleLeft}");
                if (after is not null)
                    LuminLayout.KeyValue("特殊状态（后）",
                        $"悉心观察 {after.CarefulObservationLeft} · 心魂 {after.HasHeartAndSoul}"
                        + $" · 训练完美 {after.TrainedPerfectionAvailable} · 快速创新 {after.QuickInnovationAvailable}"
                        + $" · 稳手 {after.SteadyHandLeft}/{after.SteadyHandSteps} · 奇迹之材 {after.MaterialMiracleLeft}");
            }
        }
    }

    private static string CraftOutcomeMacroText(CraftOutcomeRecord entry)
        => string.Join(Environment.NewLine,
            entry.StepLog.Select(static step => SirenCraftCraftSolver.MacroLine(step.Action))
                .Where(static line => line.Length > 0));
}
