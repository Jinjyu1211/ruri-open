using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Ruri.Core.Island;
using Ruri.Ui.Host;
using Ruri.Ui.Lumin;

namespace Ruri.Windows;

// 无人岛 page: state, proposed workshop schedule, suggestions, and the steps the owner allows.
public sealed partial class MainWindow
{
    private const string IslandOperation = "无人岛";

    private static readonly LuminColumn[] IslandScheduleColumns =
    [
        LuminColumn.Fixed("日子", 118),
        LuminColumn.Fixed("工房", 76),
        LuminColumn.Fill("安排"),
        LuminColumn.Fixed("收入", 76, alignRight: true),
    ];

    /// <summary>Texts of one view, made once.</summary>
    private sealed record IslandTexts(
        IslandPageView View, string Today, IReadOnlyList<(string Day, string Workshops, string Products, string Cowries)> Rows, IReadOnlyList<string> Actions);

    private IslandTexts? _islandTexts;
    private string _islandMessage = string.Empty;
    private bool _islandReading;

    private void DrawIslandPage()
    {
        if (_host.Island is not { } board)
        {
            LuminWidgets.EmptyState("无人岛功能没有加载", "看诊断页的日志。", FontAwesomeIcon.UmbrellaBeach);
            return;
        }

        var running = _host.IsOperationRunning;
        var view = board.View;
        DrawIslandStateCard(board, view, running);
        if (view is { State.Rank: > 0 })
        {
            if (!ReferenceEquals(_islandTexts?.View, view))
                _islandTexts = BuildIslandTexts(view);
            LuminLayout.Gap(LuminTheme.SpaceS);
            DrawIslandScheduleCard(view, _islandTexts!);
            LuminLayout.Gap(LuminTheme.SpaceS);
            DrawIslandSuggestionCard(view);
            LuminLayout.Gap(LuminTheme.SpaceS);
            DrawIslandActionsCard(_islandTexts!);
        }

        LuminLayout.Gap(LuminTheme.SpaceS);
        DrawIslandSettingsCard(board, running);
    }

    private void DrawIslandStateCard(IIslandBoard board, IslandPageView? view, bool running)
    {
        using var card = LuminLayout.Card("island-state");
        LuminLayout.CardTitle("无人岛开拓（测试）", FontAwesomeIcon.UmbrellaBeach, view is null ? null : $"{view.ReadAt.ToLocalTime():HH:mm} 读取");
        LuminLayout.Gap(LuminTheme.SpaceXs);

        if (LuminButtons.Button("island-refresh", "刷新", FontAwesomeIcon.Sync, LuminButtonKind.Secondary, enabled: !running && !_islandReading,
                tooltip: "读取现在的状态并重新计算方案。在岛上时会更新供需表、打开一下开拓包；不改变任何东西。"))
            ReadIsland(board);
        ImGui.SameLine(0, LuminTheme.S(8));
        if (LuminButtons.Button("island-preview", "预览", FontAwesomeIcon.Eye, LuminButtonKind.Secondary, enabled: !running && !_islandReading,
                tooltip: "走到监工小员和采集小员那里打开窗口读取，再列出「执行」会做的事。要先在岛上，不改变任何东西。"))
            StartIsland("无人岛预览", board.ReadPanelsAsync);
        ImGui.SameLine(0, LuminTheme.S(8));
        if (LuminButtons.Button("island-run", "执行", FontAwesomeIcon.Play, LuminButtonKind.Primary, enabled: !running && _configuration.IslandActions,
                tooltip: "按下面的设置做（每一步都核对结果，对不上就停）。",
                disabledReason: running ? "已有任务在运行。" : "先打开下面的「允许操作无人岛」。"))
            StartIsland(IslandOperation, board.RunAsync);
        ImGui.SameLine(0, LuminTheme.S(16));
        if (LuminButtons.Button("island-go", "去岛上", FontAwesomeIcon.Ship, LuminButtonKind.Ghost, enabled: !running))
            StartIsland("去无人岛", board.GoAsync);
        ImGui.SameLine(0, LuminTheme.S(8));
        if (LuminButtons.Button("island-leave", "离岛", FontAwesomeIcon.SignOutAlt, LuminButtonKind.Ghost, enabled: !running))
            StartIsland("离开无人岛", board.LeaveAsync);
        if (running)
        {
            ImGui.SameLine(0, LuminTheme.S(8));
            if (LuminButtons.Button("island-stop", "停止", FontAwesomeIcon.Stop, LuminButtonKind.Warning))
                _host.CancelActiveOperation();
        }

        var message = running ? _host.Progression?.Status ?? _host.ActiveOperationName : _islandMessage;
        if (!string.IsNullOrEmpty(message))
        {
            LuminLayout.Gap(LuminTheme.SpaceXs);
            LuminWidgets.TextWrapped(LuminTheme.TextSecondary, message);
        }

        if (view is null)
        {
            LuminLayout.Gap(LuminTheme.SpaceXs);
            LuminWidgets.Caption("还没有读取。到岛上以后点「刷新」。");
            return;
        }

        var state = view.State;
        if (state.Rank == 0)
        {
            LuminLayout.Gap(LuminTheme.SpaceXs);
            LuminFeedback.Banner("island-unread", LuminTone.Warn, $"岛屿数据没有载入，要先到岛上一次。{string.Join(" ", state.Problems)}");
            return;
        }

        LuminLayout.Gap(LuminTheme.SpaceXs);
        LuminFeedback.StatTiles("island-tiles", IslandTiles(view));
        LuminLayout.Gap(LuminTheme.SpaceXs);
        LuminLayout.KeyValue("开拓工房", IslandBuildings(state.Workshops));
        LuminLayout.KeyValue("屯货仓库", IslandBuildings(state.Granaries));
        LuminLayout.KeyValue("耕地", $"{state.FarmLevel} 级，{state.FarmSlots?.ToString() ?? "?"} 块"
            + (state.Farm is { } farm ? $"，种了 {farm.Count(static s => s.SeedPouchId != 0)}，托管 {farm.Count(static s => s.UnderCare)}" : "，没有读到"));
        LuminLayout.KeyValue("牧场", $"{state.PastureLevel} 级，{state.PastureSlots?.ToString() ?? "?"} 只"
            + (state.Animals is { } animals ? $"，养了 {animals.Count}，托管 {animals.Count(static a => a.UnderCare)}" : "，没有读到"));
        if (state.RestDays is { } rest)
            LuminLayout.KeyValue("休息日", string.Join("、", rest.Select(static d => d < 7 ? $"本季第 {d + 1} 天" : $"下季第 {d - 6} 天")));
        foreach (var problem in state.Problems)
            LuminWidgets.Caption(problem);
        if (view.Clock is { } clock)
            LuminFeedback.Banner("island-clock", LuminTone.Warn, clock);
    }

    private static LuminStat[] IslandTiles(IslandPageView view)
    {
        var state = view.State;
        return
        [
            new LuminStat("开拓等级", $"{state.Rank}"),
            new LuminStat("本季", state.Day is { } day ? $"第 {day + 1} / 7 天" : "没有读到", state.Day is null ? LuminTone.Warn : LuminTone.Neutral, "每季周二 16:00（北京时间）开始。"),
            new LuminStat("干劲", state.Groove is { } groove ? $"{groove} / {view.Catalog.Rates.GrooveCap(state.Landmarks)}" : "没有读到"),
            new LuminStat("地标", $"{state.Landmarks} / 5"),
            new LuminStat("青船币", view.Seafarer?.ToString() ?? "?"),
            new LuminStat("绿岛币", view.Islander?.ToString() ?? "?"),
        ];
    }

    private static string IslandBuildings(IReadOnlyList<IslandBuilding> buildings)
    {
        var built = buildings.Where(static b => b.Level > 0 || b.UnderConstruction).ToArray();
        return built.Length == 0 ? "还没有" : string.Join("、", built.Select(static b => b.AwaitsConfirmation ? "建好了，要去据点设施管理板确认"
            : b.UnderConstruction ? $"{(b.Level > 0 ? $"{b.Level} 级，" : string.Empty)}施工中剩 {b.HoursLeft} 小时"
            : $"{b.Level} 级"));
    }

    private static IslandTexts BuildIslandTexts(IslandPageView view)
    {
        var names = view.Catalog.Products.ToDictionary(static p => p.Id, static p => p.Name);
        var today = view.State.Today is not { } t ? string.Empty
            : t.Output.Count == 0 ? "空"
            : string.Join("，", t.Output.Select(o => $"{names.GetValueOrDefault(o.Key, $"#{o.Key}")} × {o.Value}"));
        var rows = new List<(string, string, string, string)>();
        foreach (var day in view.Plan.Workshop.Days)
        {
            var first = true;
            foreach (var (workshops, products) in IslandReport.Rows(view.Catalog, day))
            {
                rows.Add((first ? IslandReport.DayName(day.Day, view.State.Day) : string.Empty, workshops, products, first ? $"{day.Cowries:0}" : string.Empty));
                first = false;
            }
        }

        return new IslandTexts(view, today, rows, IslandReport.Actions(view.Catalog, view.Actions));
    }

    private static void DrawIslandScheduleCard(IslandPageView view, IslandTexts texts)
    {
        using var card = LuminLayout.Card("island-schedule");
        var plan = view.Plan;
        LuminLayout.CardTitle("工房方案", FontAwesomeIcon.CalendarAlt,
            plan.Workshop.Days.Count == 0 ? null : $"{plan.Workshop.Days.Count} 天约 {plan.Workshop.Cowries:0} 青船币（材料值 {plan.Workshop.MaterialCost:0}）");
        LuminLayout.Gap(LuminTheme.SpaceXs);
        LuminFeedback.Chip($"已看 {view.DemandDays} 天供需", view.DemandDays > 0 ? LuminTone.Good : LuminTone.Warn, alignToFrame: true);
        ImGui.SameLine(0, LuminTheme.S(6));
        LuminFeedback.Chip(
            plan.Workshop.Days.Count == 0 ? "需求没有算" : plan.UncertainProducts == 0 ? "需求全部确定" : $"{plan.UncertainProducts} 种产品的需求还不确定",
            plan.UncertainProducts == 0 && plan.Workshop.Days.Count > 0 ? LuminTone.Good : LuminTone.Warn,
            tooltip: "每天打开一次供需表，第 4 天后基本都能确定；不确定的按可能性平均估算。",
            alignToFrame: true);
        LuminLayout.Gap(LuminTheme.SpaceXs);
        if (texts.Today.Length > 0)
            LuminLayout.KeyValue("今天已排", texts.Today);
        else
            LuminLayout.KeyValue("今天已排", "没有读到（点「预览」会打开工房窗口读）", LuminTheme.TextMuted);

        if (texts.Rows.Count > 0 && LuminTable.Begin("##islandSchedule", IslandScheduleColumns))
        {
            foreach (var (day, workshops, products, cowries) in texts.Rows)
            {
                LuminTable.PlainRow();
                ImGui.TableNextColumn();
                ImGui.TextColored(LuminTheme.TextPrimary, day);
                ImGui.TableNextColumn();
                ImGui.TextColored(LuminTheme.TextSecondary, workshops);
                ImGui.TableNextColumn();
                LuminWidgets.TextWrapped(LuminTheme.TextSecondary, products);
                ImGui.TableNextColumn();
                LuminTable.NumberCell(cowries, LuminTheme.TextPrimary);
            }

            LuminTable.End();
        }

        foreach (var note in plan.Notes)
            LuminWidgets.Caption(note);
    }

    private static void DrawIslandSuggestionCard(IslandPageView view)
    {
        using var card = LuminLayout.Card("island-suggest");
        LuminLayout.CardTitle("仓库、耕地、牧场", FontAwesomeIcon.Seedling, "按方案缺的材料建议");
        LuminLayout.Gap(LuminTheme.SpaceXs);
        var plan = view.Plan;
        var catalog = view.Catalog;
        LuminLayout.KeyValue("缺材料", plan.Missing.Count == 0
            ? "不缺"
            : string.Join("，", plan.Missing.OrderByDescending(static m => m.Value).Select(m => $"{catalog.PouchName(m.Key)} {m.Value}")));
        LuminLayout.KeyValue("仓库探索", plan.Granary is { Areas.Count: > 0 } granary
            ? string.Join("、", granary.Areas.Select(a => $"{a.Name}（{catalog.PouchName(a.RarePouchId)}）"))
            : "没有建议");
        if (view.State.GranaryRuns is { } runs)
        {
            foreach (var run in runs)
            {
                var area = catalog.Expeditions.FirstOrDefault(e => e.Id == run.AreaId)?.Name ?? $"区域 {run.AreaId}";
                LuminLayout.KeyValue($"仓库 {run.Slot + 1}", (run.DaysLeft > 0 ? $"在{area}，剩 {run.DaysLeft} 天" : "没有在探索")
                    + (run.HasResources ? $"，待领 {run.RareCount + run.Normal.Values.Sum()} 个" : string.Empty));
            }
        }

        LuminLayout.KeyValue("耕地", plan.Crops is { Changes.Count: > 0 } crops
            ? string.Join("，", crops.Changes.GroupBy(static c => c.ToSeed).Select(g => $"{catalog.PouchName(g.Key)} × {g.Count()}"))
            : plan.Crops is null ? "没有读到" : "不用改种");
        LuminLayout.KeyValue("牧场", plan.Animals.Count == 0
            ? "不用换"
            : string.Join("，", plan.Animals.Select(a => a.ReleaseKind == 0 ? $"捕 {IslandAnimal(catalog, a.CatchKind)}" : $"{IslandAnimal(catalog, a.ReleaseKind)} 换 {IslandAnimal(catalog, a.CatchKind)}")));
        if (plan.Route.Count > 0)
            LuminLayout.KeyValue("采集路线", string.Join(" → ", plan.Route.Select(s => $"({s.X:0},{s.Z:0}) {string.Join("/", s.Wanted.Keys.Select(catalog.PouchName))}")));
    }

    private static string IslandAnimal(IslandCatalog catalog, int kind)
        => catalog.Animals.FirstOrDefault(a => a.Id == kind) is { } found ? $"{catalog.PouchName(found.Leaving1PouchId)}的动物" : $"#{kind}";

    private void DrawIslandActionsCard(IslandTexts texts)
    {
        using var card = LuminLayout.Card("island-actions");
        LuminLayout.CardTitle("「执行」会做的事", FontAwesomeIcon.ListOl, _configuration.IslandActions ? "按现在的设置" : "还没有允许操作，只是列出来");
        LuminLayout.Gap(LuminTheme.SpaceXs);
        foreach (var line in texts.Actions)
            LuminWidgets.TextWrapped(line.StartsWith("不做：", StringComparison.Ordinal) ? LuminTheme.TextMuted : LuminTheme.TextSecondary, line);
    }

    private void DrawIslandSettingsCard(IIslandBoard board, bool running)
    {
        using var card = LuminLayout.Card("island-settings");
        LuminLayout.CardTitle("设置", FontAwesomeIcon.Cog);
        LuminLayout.Gap(LuminTheme.SpaceXs);
        var c = _configuration;
        void Set(string label, string help, Func<bool> get, Action<bool> set)
        {
            var before = get();
            SwitchSetting(label, help, get, set);
            if (get() != before)
                board.Rebuild();
        }

        void Number(string label, string help, string id, Func<int> get, Action<int> set, int min, int max, string format)
        {
            var before = get();
            SliderSetting(label, help, id, get, set, min, max, format);
            if (get() != before)
                board.Rebuild();
        }

        using (LuminScope.Disabled(running))
        {
            Set("允许操作无人岛", "默认关：只读取和算方案。打开后「执行」才会按下面的设置操作。",
                () => c.IslandActions, v => c.IslandActions = v);
            Set("排工房", "按方案给后面的工作日排班。那天已经有别的安排就不动；材料不够就不排。",
                () => c.IslandSchedule, v => c.IslandSchedule = v);
            if (c.IslandSchedule)
            {
                Number("排几个工作日", "从明天起。越后面的需求越不确定，一般每天排 1 天。", "##islandDays",
                    () => c.IslandScheduleDays, v => c.IslandScheduleDays = v, 1, 5, "%d 天");
            }

            Set("收仓库", "领屯货仓库探索回来的素材（会超过 999 的不领）。", () => c.IslandCollectGranary, v => c.IslandCollectGranary = v);
            Set("收牧场", "领托管动物的畜牧素材（会超过 999 的不领）。", () => c.IslandCollectPasture, v => c.IslandCollectPasture = v);
            Set("收托管的作物", "领耕种小员收好的作物。", () => c.IslandCollectFarm, v => c.IslandCollectFarm = v);
            Set("手动收获和播种", "没托管的地：熟了就收，空地按建议种（不浇水）。会切换开拓模式。", () => c.IslandManualFarm, v => c.IslandManualFarm = v);
            Set("允许花青船币", "默认关。探索和托管都要花青船币，关着就都不做。", () => c.IslandSpendCowries, v => c.IslandSpendCowries = v);
            if (c.IslandSpendCowries)
            {
                Number("至少留多少青船币", "花到这个数就停。", "##islandReserve",
                    () => c.IslandCowryReserve, v => c.IslandCowryReserve = v, 0, 30000, "%d");
                Set("派仓库探索", "按建议派到 7 天，每多一天 50 青船币。", () => c.IslandExpeditions, v => c.IslandExpeditions = v);
                Set("空地托管播种", "把空地按建议交给耕种小员，每块每天 5 青船币。", () => c.IslandFarmCare, v => c.IslandFarmCare = v);
            }

            Set("出口多余的素材", "默认关。到收购小员那里把多的开拓素材换绿岛币；稀少素材从不出口。", () => c.IslandExport, v => c.IslandExport = v);
            if (c.IslandExport)
            {
                Number("每种至少留", "另外再留工房方案要用的。", "##islandExportReserve",
                    () => c.IslandExportReserve, v => c.IslandExportReserve = v, 0, 998, "%d 个");
                Set("也出口作物", "换青船币。", () => c.IslandExportProduce, v => c.IslandExportProduce = v);
                Set("也出口畜牧素材", "换青船币。", () => c.IslandExportLeavings, v => c.IslandExportLeavings = v);
            }
        }
    }

    private void ReadIsland(IIslandBoard board)
    {
        _islandReading = true;
        _islandMessage = "正在读取和计算…";
        _ = Task.Run(async () =>
        {
            string message;
            try
            {
                message = await board.RefreshAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                message = $"读取失败：{ex.Message}";
            }

            _uiThreadQueue.Enqueue(() =>
            {
                _islandReading = false;
                _islandMessage = message;
            });
        });
    }

    private void StartIsland(string name, Func<CancellationToken, Task<string>> run)
    {
        var started = _host.TryStartOperation(name, OffUiThread(async cancellationToken =>
        {
            try
            {
                var result = await run(cancellationToken).ConfigureAwait(false);
                _uiThreadQueue.Enqueue(() =>
                {
                    _islandMessage = result;
                    LuminShell.ToastShow(result.Split('\n')[0], LuminShell.ToastKind.Success);
                });
            }
            catch (OperationCanceledException)
            {
                _uiThreadQueue.Enqueue(() => _islandMessage = $"{name}已停止。");
            }
            catch (Exception ex)
            {
                _uiThreadQueue.Enqueue(() =>
                {
                    _islandMessage = $"{name}失败：{ex.Message}";
                    LuminShell.ToastShow(_islandMessage, LuminShell.ToastKind.Error);
                });
            }
        }));
        if (!started)
            _islandMessage = $"无法启动：{_host.ActiveOperationName ?? "插件正在关闭"}。";
    }
}
