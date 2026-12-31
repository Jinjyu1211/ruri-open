using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Ruri.Core.Crafting;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Core.Timing;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;
using Ruri.Crafting.Solvers;
using Ruri.Ui.Lumin;
using Ruri.Ui.Policy;
using SCS = SirenCraft.Solver;

namespace Ruri.Windows;

// 诊断 → 求解器: standalone item search, kernel visibility, macro generation/import/export
// and local macro cache management. Everything here is offline simulation; no game actions.
public sealed partial class MainWindow
{
    private static string SirenCraftKernelLabel
        => $"SirenCraft 0.1.5（expert.net · {(int)SCS.Knob.Depth.Of(SolverRouter.SirenCraftTuning)} 层期望搜索）";

    private string _solverItemSearch = string.Empty;
    private DebouncedSearch<ItemCatalogEntry>? _solverItemSearchQuery;
    private IReadOnlyList<ItemCatalogEntry> _solverSearchResults = Array.Empty<ItemCatalogEntry>();
    private ItemCatalogEntry? _solverSelectedItem;
    private int _solverSearchHighlight = -1;
    private bool _solverSearchWasActive;
    private bool _solverScrollToHighlight;

    private readonly List<SolverMacroEntry> _solverMacros = [];
    private bool _solverMacrosLoaded;
    private string _solverMacroText = string.Empty;
    private string _solverMacroStatus = string.Empty;
    private SolverMacroOrigin? _solverMacroOrigin;

    private sealed record SolverMacroOrigin(string ItemName, uint ItemId, uint RecipeId, string Algorithm);

    private DebouncedSearch<ItemCatalogEntry> SolverItemSearch
        => _solverItemSearchQuery ??= CreateItemSearch(30);

    private void EnsureSolverMacrosLoaded()
    {
        if (_solverMacrosLoaded)
            return;
        _solverMacrosLoaded = true;
        try
        {
            _solverMacros.Clear();
            _solverMacros.AddRange(_host.LoadSolverMacros());
        }
        catch (Exception ex)
        {
            _solverMacroStatus = $"宏缓存读取失败：{ex.Message}";
        }
    }

    private void PersistSolverMacros()
    {
        try
        {
            _host.SaveSolverMacros(_solverMacros);
        }
        catch (Exception ex)
        {
            _solverMacroStatus = $"宏缓存保存失败：{ex.Message}";
        }
    }

    private void DrawSolverItemSearch()
    {
        using var card = LuminLayout.Card("solver-item-search");
        LuminLayout.CardTitle("搜索物品", FontAwesomeIcon.Search,
            _solverSelectedItem is { } picked ? $"已选 {picked.Name}（#{picked.ItemId}）" : "输入物品名直接模拟");

        var now = MonotonicClock.UtcNowOffset;
        var search = LuminWidgets.SearchField("##solverItemSearch", "输入国服物品名称或 ItemId", ref _solverItemSearch, 128);
        if (search.Changed)
        {
            _notebookRecipeId = null;
            _runNotebookPreview = false;
            _solverSelectedItem = null;
            _solverResult = null;
            _solveError = null;
            _solverMacroText = string.Empty;
            _solverMacroOrigin = null;
            SolverItemSearch.Request(_solverItemSearch, now);
            if (string.IsNullOrWhiteSpace(_solverItemSearch))
                _solverSearchResults = Array.Empty<ItemCatalogEntry>();
        }
        else if (search.Active && !_solverSearchWasActive && _solverSearchResults.Count == 0
                 && !string.IsNullOrWhiteSpace(_solverItemSearch))
        {
            SolverItemSearch.Request(_solverItemSearch, now);
            SolverItemSearch.Flush(now);
        }

        _solverSearchWasActive = search.Active;
        var selectable = Enumerable.Repeat(true, _solverSearchResults.Count).ToArray();
        if (search.Move != 0)
        {
            _solverSearchHighlight = SearchNavigationPolicy.Move(_solverSearchHighlight, search.Move, selectable);
            _solverScrollToHighlight = true;
        }

        if (SolverItemSearch.Poll(now))
            _solverSearchResults = SolverItemSearch.Results;

        if (search.Submitted && _solverSearchResults.Count > 0)
        {
            var index = SearchNavigationPolicy.Pick(_solverSearchHighlight, selectable);
            if (index >= 0)
                SelectSolverItem(_solverSearchResults[index]);
        }

        if (_solverSelectedItem != null)
        {
            LuminLayout.Gap(LuminTheme.SpaceXs);
            LuminWidgets.TextWrapped(LuminTheme.TextSecondary,
                $"当前模拟目标：{_solverSelectedItem.Name}（ItemId {_solverSelectedItem.ItemId}）");
            return;
        }

        if (_solverSearchResults.Count > 0)
        {
            LuminLayout.Gap(LuminTheme.SpaceXs);
            if (ImGui.BeginChild("##solverItemResults", new Vector2(0, LuminTheme.S(170)), false))
            {
                var rowHeight = LuminTheme.SlotHeight(LuminTheme.ResultRowHeight);
                for (var i = 0; i < _solverSearchResults.Count; i++)
                {
                    var item = _solverSearchResults[i];
                    var highlighted = i == _solverSearchHighlight;
                    var clicked = ImGui.Selectable($"{item.Name}  ##solverItem{i}", highlighted,
                        ImGuiSelectableFlags.None, new Vector2(0, rowHeight));
                    if (_solverScrollToHighlight && highlighted)
                        ImGui.SetScrollHereY(0.5f);
                    if (clicked)
                        SelectSolverItem(item);
                }
            }

            ImGui.EndChild();
            _solverScrollToHighlight = false;
            LuminWidgets.Caption("↑↓ 选择 · Enter 确认 · 点击条目直接模拟");
        }
        else if (!string.IsNullOrWhiteSpace(_solverItemSearch) && SolverItemSearch.IsSearching)
        {
            LuminLayout.Gap(LuminTheme.SpaceXs);
            LuminFeedback.Loading("正在搜索…");
        }
        else if (!string.IsNullOrWhiteSpace(_solverItemSearch))
        {
            LuminLayout.Gap(LuminTheme.SpaceXs);
            LuminWidgets.Caption("没有找到匹配的物品，试试国服中文名或精确 ItemId。");
        }
    }

    private void SelectSolverItem(ItemCatalogEntry item)
    {
        _notebookRecipeId = null;
        _runNotebookPreview = false;
        _solverSelectedItem = item;
        _solverItemSearch = item.Name;
        _solverSearchResults = Array.Empty<ItemCatalogEntry>();
        _solverSearchHighlight = -1;
        SolverItemSearch.Clear();
        _solverResult = null;
        _solveError = null;
        _solverMacroText = string.Empty;
        _solverMacroOrigin = null;
        _solverMacroStatus = string.Empty;
    }

    private void DrawSolverKernelCard()
    {
        using var card = LuminLayout.Card("solver-kernel");
        LuminLayout.CardTitle("生产内核与缓存", FontAwesomeIcon.Cogs);
        LuminLayout.Gap(LuminTheme.SpaceXs);
        LuminLayout.KeyValue("生产内核", SirenCraftKernelLabel, LuminPalette.ToneText(LuminTone.Accent));
        if (_solverResult != null)
            LuminLayout.KeyValue("上次求解算法", _solverResult.Trace.Algorithm + $"（{_solverResult.Trace.ElapsedMilliseconds:0.0} ms）");
        EnsureSolverMacrosLoaded();
        LuminLayout.KeyValue("缓存条目", $"求解缓存 {_solverRouter.CacheCount} · 宏缓存 {_solverMacros.Count}");
        LuminLayout.Gap(LuminTheme.SpaceXs);
        if (LuminButtons.Button("solver-clear-cache", "清空求解缓存", FontAwesomeIcon.TrashAlt, LuminButtonKind.Secondary,
                tooltip: "清空求解结果、已验证路线与 SirenCraft 估值参谋缓存。"))
        {
            _solverRouter.ClearCache();
            _solverMacroStatus = "已清空求解缓存。";
        }
    }

    private void DrawSolverMacroPanel(CraftState craft)
    {
        EnsureSolverMacrosLoaded();
        LuminLayout.Gap(LuminTheme.SpaceS);
        using (LuminLayout.Card("solver-macro"))
        {
            LuminLayout.CardTitle("宏指令", FontAwesomeIcon.FileCode,
                "离线方案生成的国服宏，可编辑、导入与导出；游戏内单条宏最多 15 行");
            LuminLayout.Gap(LuminTheme.SpaceXs);
            ImGui.InputTextMultiline("##solverMacroText", ref _solverMacroText, 64 * 1024,
                new Vector2(-1, LuminTheme.S(150)));

            LuminLayout.Gap(LuminTheme.SpaceXs);
            var canGenerate = _solverResult is { Status: SolverStatus.Solved } && _solverResult.PrimaryPlan.Count > 0;
            if (LuminButtons.Button("solver-macro-generate", "生成宏", FontAwesomeIcon.Play,
                    LuminButtonKind.Primary, enabled: canGenerate,
                    disabledReason: "先点击“开始离线求解”得到完整主路径。"))
                GenerateSolverMacro(craft);
            ImGui.SameLine(0, LuminTheme.S(6));
            if (LuminButtons.Button("solver-macro-parse", "导入解析", FontAwesomeIcon.FileImport,
                    LuminButtonKind.Secondary, enabled: !string.IsNullOrWhiteSpace(_solverMacroText)))
                ParseSolverMacro(craft);
            ImGui.SameLine(0, LuminTheme.S(6));
            if (LuminButtons.Button("solver-macro-copy", "复制宏", FontAwesomeIcon.Copy,
                    LuminButtonKind.Secondary, enabled: !string.IsNullOrWhiteSpace(_solverMacroText)))
            {
                try
                {
                    ImGui.SetClipboardText(_solverMacroText);
                    _solverMacroStatus = "宏文本已复制到剪贴板。";
                }
                catch (Exception ex)
                {
                    _solverMacroStatus = $"复制失败：{ex.Message}";
                }
            }
            ImGui.SameLine(0, LuminTheme.S(6));
            if (LuminButtons.Button("solver-macro-save", "存入缓存", FontAwesomeIcon.Save,
                    LuminButtonKind.Secondary, enabled: !string.IsNullOrWhiteSpace(_solverMacroText)))
                SaveSolverMacro(craft);
            ImGui.SameLine(0, LuminTheme.S(6));
            if (LuminButtons.Button("solver-macro-clear", "清空文本", FontAwesomeIcon.Eraser,
                    LuminButtonKind.Ghost, enabled: _solverMacroText.Length > 0))
            {
                _solverMacroText = string.Empty;
                _solverMacroStatus = string.Empty;
            }

            if (!string.IsNullOrWhiteSpace(_solverMacroStatus))
            {
                LuminLayout.Gap(LuminTheme.SpaceXs);
                LuminWidgets.TextWrapped(LuminTheme.TextMuted, _solverMacroStatus);
            }
        }

        LuminLayout.Gap(LuminTheme.SpaceS);
        using (LuminLayout.Card("solver-macro-cache"))
        {
            LuminLayout.CardTitle("宏缓存", FontAwesomeIcon.Archive, $"{_solverMacros.Count} 条 · 保存在本机");
            if (_solverMacros.Count == 0)
            {
                LuminWidgets.Caption("还没有保存的宏。生成或粘贴宏文本后点“存入缓存”。");
                return;
            }

            if (ImGui.BeginChild("##solverMacroCacheList", new Vector2(0, LuminTheme.S(200)), false))
            {
                for (var i = _solverMacros.Count - 1; i >= 0; i--)
                {
                    var entry = _solverMacros[i];
                    using (LuminLayout.Card($"solverMacroEntry{i}"))
                    {
                        LuminWidgets.TextWrapped(LuminTheme.TextPrimary,
                            $"{entry.Name} · {entry.StepCount} 步 · {entry.Algorithm}");
                        LuminWidgets.TextWrapped(LuminTheme.TextMuted,
                            $"配方 #{entry.RecipeId} · {entry.SavedUtc:yyyy-MM-dd HH:mm}");
                        LuminLayout.Gap(LuminTheme.SpaceXs);
                        if (LuminButtons.Button($"solver-macro-load-{i}", "导出到文本框", FontAwesomeIcon.FileExport,
                                LuminButtonKind.Secondary))
                        {
                            _solverMacroText = entry.MacroText;
                            _solverMacroOrigin = new(entry.Name, entry.ItemId, entry.RecipeId, entry.Algorithm);
                            _solverMacroStatus = $"已导出“{entry.Name}”的宏到文本框，可复制或再次编辑。";
                        }
                        ImGui.SameLine(0, LuminTheme.S(6));
                        if (LuminButtons.Button($"solver-macro-copy-{i}", "复制", FontAwesomeIcon.Copy, LuminButtonKind.Ghost))
                        {
                            try
                            {
                                ImGui.SetClipboardText(entry.MacroText);
                                _solverMacroStatus = $"已复制“{entry.Name}”的宏。";
                            }
                            catch (Exception ex)
                            {
                                _solverMacroStatus = $"复制失败：{ex.Message}";
                            }
                        }
                        ImGui.SameLine(0, LuminTheme.S(6));
                        if (LuminButtons.Button($"solver-macro-delete-{i}", "删除", FontAwesomeIcon.TrashAlt,
                                LuminButtonKind.Ghost))
                        {
                            _solverMacros.RemoveAt(i);
                            PersistSolverMacros();
                            _solverMacroStatus = $"已删除缓存宏“{entry.Name}”。";
                        }
                    }

                    LuminLayout.Gap(LuminTheme.SpaceXs);
                }
            }

            ImGui.EndChild();
            LuminLayout.Gap(LuminTheme.SpaceXs);
            if (LuminButtons.Button("solver-macro-delete-all", "清空全部宏缓存", FontAwesomeIcon.TrashAlt,
                    LuminButtonKind.Ghost))
            {
                _solverMacros.Clear();
                PersistSolverMacros();
                _solverMacroStatus = "已清空宏缓存。";
            }
        }
    }

    private void GenerateSolverMacro(CraftState craft)
    {
        var result = _solverResult;
        if (result is not { Status: SolverStatus.Solved } || result.PrimaryPlan.Count == 0)
            return;
        _solverMacroText = SirenCraftCraftSolver.ToMacroText(result.PrimaryPlan);
        _solverMacroOrigin = new(
            _solverSelectedItem?.Name ?? _selectedItem?.Name ?? $"配方 #{craft.RecipeId}",
            craft.ItemId,
            craft.RecipeId,
            result.Trace.Algorithm);
        var chunks = SirenCraftCraftSolver.ToMacroChunks(result.PrimaryPlan).Count;
        _solverMacroStatus = $"已生成 {result.PrimaryPlan.Count} 步宏（需 {chunks} 条游戏宏，每条 ≤15 行）。";
    }

    private void ParseSolverMacro(CraftState craft)
    {
        var actions = SirenCraftCraftSolver.ParseMacroText(_solverMacroText);
        if (actions.Count == 0)
        {
            _solverMacroStatus = "未识别到 /ac 或 /action 指令，未导入。";
            return;
        }

        var context = CraftContext.CreateDefault(craft);
        var simulator = new CraftSimulator(context);
        var state = simulator.CreateInitial(Math.Max(0, craft.InitialQuality));
        var steps = 0;
        foreach (var action in actions)
        {
            if (!simulator.CanUseAction(state, action))
                break;
            state = simulator.SimulateDeterministic(state, action).State;
            steps++;
            if (simulator.GetResult(state) != CraftResult.InProgress)
                break;
        }

        var terminal = simulator.GetResult(state);
        var goal = PreviewGoal(craft, (SolverGoalKind)_solveGoalKind);
        var complete = steps == actions.Count && state.Progress >= craft.CraftProgress
            && state.Quality >= craft.RequiredQuality;
        var outcome = !complete ? $"未完成（已执行 {steps}/{actions.Count} 步，{terminal}）"
            : HeuristicScorer.GoalSatisfied(state, goal) ? "已完工并达到目标" : "已完工，品质目标未达成";
        _solverMacroStatus = $"普通状态回放：{outcome} · 进度 {state.Progress}/{craft.CraftProgress} · 品质 {state.Quality}/{craft.CraftQualityMax}";
    }

    private void SaveSolverMacro(CraftState craft)
    {
        if (string.IsNullOrWhiteSpace(_solverMacroText))
            return;
        var origin = _solverMacroOrigin ?? new(
            _solverSelectedItem?.Name ?? _selectedItem?.Name ?? $"配方 #{craft.RecipeId}",
            craft.ItemId,
            craft.RecipeId,
            _solverResult?.Trace.Algorithm ?? SirenCraftCraftSolver.AlgorithmName);
        var entry = new SolverMacroEntry(
            Guid.NewGuid().ToString("N"),
            origin.ItemName,
            origin.ItemId,
            origin.RecipeId,
            origin.Algorithm,
            _solverMacroText.Trim(),
            MonotonicClock.UtcNowOffset);
        _solverMacros.Add(entry);
        while (_solverMacros.Count > 200)
            _solverMacros.RemoveAt(0);
        PersistSolverMacros();
        _solverMacroStatus = $"已存入宏缓存：{entry.Name}（{entry.StepCount} 步）。";
    }
}
