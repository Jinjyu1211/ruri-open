using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Ruri.Ui.Lumin;
using Ruri.UiPreview.Rendering;

namespace Ruri.UiPreview;

/// <summary>Lumin component gallery: every building block in its main states.</summary>
internal static class Gallery
{
    private static int _segment = 1;
    private static int _quantity = 12;
    private static bool _switchOn = true;
    private static bool _switchOff;
    private static string _search = "钛铜";
    private static string _filter = "锻铁";

    public static SceneDraw Build(OffscreenImGui gui, int width, int height)
        => new(() =>
        {
            ImGui.SetNextWindowPos(Vector2.Zero, ImGuiCond.Always);
            ImGui.SetNextWindowSize(new Vector2(width, height), ImGuiCond.Always);
            using var theme = LuminTheme.PushGlobalStyle();
            if (ImGui.Begin("Lumin 组件###gallery"))
                Draw();
            ImGui.End();
        });

    private static void Draw()
    {
        using (LuminLayout.Card("g-buttons"))
        {
            LuminLayout.CardTitle("按钮", FontAwesomeIcon.Hammer, "主要 / 次要 / 危险 / 紧急 / 警示 / 幽灵 / 禁用");
            LuminLayout.Gap(LuminTheme.SpaceXs);
            LuminButtons.Button("p", "执行批量订单", FontAwesomeIcon.Play, LuminButtonKind.Primary);
            ImGui.SameLine(0, LuminTheme.S(8));
            LuminButtons.Button("s", "检查计划", FontAwesomeIcon.ClipboardList);
            ImGui.SameLine(0, LuminTheme.S(8));
            LuminButtons.Button("d", "清空", FontAwesomeIcon.TrashAlt, LuminButtonKind.Danger);
            ImGui.SameLine(0, LuminTheme.S(8));
            LuminButtons.Button("e", "紧急停止", FontAwesomeIcon.StopCircle, LuminButtonKind.Emergency);
            ImGui.SameLine(0, LuminTheme.S(8));
            LuminButtons.Button("w", "确认并复位", FontAwesomeIcon.Undo, LuminButtonKind.Warning);
            ImGui.SameLine(0, LuminTheme.S(8));
            LuminButtons.Button("g", "刷新", FontAwesomeIcon.Sync, LuminButtonKind.Ghost);
            ImGui.SameLine(0, LuminTheme.S(8));
            LuminButtons.Button("x", "执行（禁用）", FontAwesomeIcon.Play, LuminButtonKind.Primary, enabled: false);
            ImGui.SameLine(0, LuminTheme.S(8));
            LuminButtons.IconButton("i1", FontAwesomeIcon.ArrowUp, "上移");
            ImGui.SameLine(0, LuminTheme.S(2));
            LuminButtons.IconButton("i2", FontAwesomeIcon.ArrowDown, "下移");
            ImGui.SameLine(0, LuminTheme.S(2));
            LuminButtons.IconButton("i3", FontAwesomeIcon.TrashAlt, "删除");
            ImGui.SameLine(0, LuminTheme.S(10));
            LuminButtons.Link("l", "查看计划", FontAwesomeIcon.ArrowRight);
        }

        LuminLayout.Gap(LuminTheme.SpaceS);
        using (LuminLayout.Card("g-feedback"))
        {
            LuminLayout.CardTitle("状态与反馈", FontAwesomeIcon.InfoCircle);
            LuminLayout.Gap(LuminTheme.SpaceXs);
            LuminShell.StatusChip("执行中", LuminTheme.StatusInfo, true);
            ImGui.SameLine(0, LuminTheme.S(8));
            LuminShell.StatusChip("检查通过", LuminTheme.StatusGood);
            ImGui.SameLine(0, LuminTheme.S(8));
            LuminShell.StatusChip("紧急停止", LuminTheme.StatusBad);
            ImGui.SameLine(0, LuminTheme.S(14));
            LuminFeedback.Chip("HQ", LuminTone.Accent);
            ImGui.SameLine(0, LuminTheme.S(6));
            LuminFeedback.Chip("收藏品", LuminTone.Accent, FontAwesomeIcon.Leaf);
            ImGui.SameLine(0, LuminTheme.S(6));
            LuminFeedback.Chip("制作", LuminTone.Info);
            ImGui.SameLine(0, LuminTheme.S(6));
            LuminFeedback.Chip("采集", LuminTone.Good);
            ImGui.SameLine(0, LuminTheme.S(6));
            LuminFeedback.Chip("缺口 3", LuminTone.Warn);
            ImGui.SameLine(0, LuminTheme.S(6));
            LuminFeedback.Chip("失败", LuminTone.Bad);
            ImGui.SameLine(0, LuminTheme.S(6));
            LuminFeedback.Chip("自动", LuminTone.Neutral);
            LuminLayout.Gap(LuminTheme.SpaceXs);
            LuminFeedback.Banner("b1", LuminTone.Info, "请先检查计划；通过后即可开始执行。");
            LuminLayout.Gap(LuminTheme.SpaceXs);
            LuminFeedback.Banner("b2", LuminTone.Warn, "任务执行中：订单编辑已锁定。", "查看运行状态", actionIcon: FontAwesomeIcon.ChartBar);
            LuminLayout.Gap(LuminTheme.SpaceXs);
            LuminFeedback.Banner("b3", LuminTone.Bad, "计划存在阻塞：钛铜矿 缺少 24 个且没有可用采集路线。");
            LuminLayout.Gap(LuminTheme.SpaceXs);
            LuminFeedback.Banner("b4", LuminTone.Good, "计划验证通过，可以在顶部开始执行（Ctrl+Shift+Enter）。");
            LuminLayout.Gap(LuminTheme.SpaceXs);
            LuminFeedback.Stepper("st",
            [
                new LuminStep("添加订单", LuminStepState.Done),
                new LuminStep("检查计划", LuminStepState.Done),
                new LuminStep("开始执行", LuminStepState.Current),
            ]);
            LuminLayout.Gap(LuminTheme.SpaceXs);
            LuminFeedback.StatTiles("tiles",
            [
                new LuminStat("预计金币", "至少 184,600 金币", LuminTone.Warn),
                new LuminStat("预计耗时", "23分30秒"),
                new LuminStat("步骤", "购 3 · 制 9 · 采 2"),
                new LuminStat("报价时间", "4分00秒前"),
            ]);
            LuminLayout.Gap(LuminTheme.SpaceXs);
            LuminFeedback.Meter("进度", 2940, 6600, LuminTheme.Accent);
            LuminFeedback.Meter("品质", 7385, 12000, LuminPalette.Current.CraftQuality);
            LuminFeedback.ChipColored("高品质", LuminPalette.Current.ConditionGood);
            ImGui.SameLine(0, LuminTheme.S(6));
            LuminFeedback.ChipColored("结实", LuminPalette.Current.ConditionSturdy);
            ImGui.SameLine(0, LuminTheme.S(6));
            LuminFeedback.ChipColored("安定", LuminPalette.Current.ConditionCentered);
            LuminFeedback.Loading("正在更新市场估算…");
        }

        LuminLayout.Gap(LuminTheme.SpaceS);
        using (LuminLayout.Card("g-inputs"))
        {
            LuminLayout.CardTitle("输入", FontAwesomeIcon.Pen);
            LuminLayout.Gap(LuminTheme.SpaceXs);
            LuminWidgets.SearchField("##gsearch", "输入国服物品名称或 ItemId", ref _search);
            LuminInputs.Filter("gfilter", "按物品、交易对象或服务器筛选", ref _filter, 64, LuminTheme.S(320));
            LuminLayout.FormRow("数量");
            LuminInputs.QuantityStepper("gq", ref _quantity, 1, 999_999, quickPicks: [1, 5, 10, 20, 99]);
            var width = LuminLayout.FormRow("数量含义");
            var chosen = LuminWidgets.ChoicePills("##gseg", ["本次新增", "补到库存总量"], _segment, width: System.MathF.Min(width, LuminTheme.S(300)));
            if (chosen is { } c)
                _segment = c;
            LuminLayout.FormHint("库存已有 7个，补到 12个 还需新增 5个。");
            LuminWidgets.Switch("启用本地制作", "说明", ref _switchOn);
            LuminWidgets.Switch("自动提取魔晶石", "说明", ref _switchOff);
            LuminButtons.Button("gpub", "发布需求", FontAwesomeIcon.Upload, LuminButtonKind.Primary, enabled: false);
            LuminWidgets.DisabledHint("请先搜索并选择物品。");
        }

        LuminLayout.Gap(LuminTheme.SpaceS);
        LuminFeedback.EmptyState("计划为空", "在“订单”页搜索物品，设置数量和来源后点击“添加到批量订单”。", FontAwesomeIcon.ClipboardList, "去添加订单", "g-empty", FontAwesomeIcon.Plus);
    }
}
