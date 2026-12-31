using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using Ruri.Core.Crafting;
using Ruri.Core.Execution;
using Ruri.Core.Interfaces;
using Ruri.Core.Market;
using Ruri.Core.Models;
using Ruri.Core.Modes;
using Ruri.Core.Safety;
using Ruri.Crafting.Solvers;
using Ruri.Planning;
using Ruri.Ui.Lumin;
using Ruri.UiPreview.Fakes;
using Ruri.UiPreview.Rendering;
using Ruri.Windows;

namespace Ruri.UiPreview;

internal static class Program
{
    private static readonly (string Name, int Width, int Height)[] Sizes =
    [
        ("desktop", 1100, 720),
        ("min", 720, 520),
    ];

    private static int Main(string[] args)
    {
        var output = args.FirstOrDefault(arg => !arg.StartsWith("--", StringComparison.Ordinal))
            ?? Path.Combine(FindRepositoryRoot(), "tools", "Ruri.UiPreview", "screenshots");
        var filter = args.FirstOrDefault(arg => arg.StartsWith("--only=", StringComparison.Ordinal))?["--only=".Length..];
        var scale = args.FirstOrDefault(arg => arg.StartsWith("--font=", StringComparison.Ordinal)) is { } font
            ? float.Parse(font["--font=".Length..], System.Globalization.CultureInfo.InvariantCulture)
            : 17f;
        // --theme=dark | light | both (default): dark keeps the historical file names,
        // light screenshots get a "-light" suffix.
        var themeArg = args.FirstOrDefault(arg => arg.StartsWith("--theme=", StringComparison.Ordinal))?["--theme=".Length..] ?? "both";
        UiThemeMode[] themes = themeArg switch
        {
            "dark" => [UiThemeMode.Dark],
            "light" => [UiThemeMode.Light],
            _ => [UiThemeMode.Dark, UiThemeMode.Light],
        };
        Directory.CreateDirectory(output);

        var body = OffscreenImGui.ResolveDalamudAsset("NotoSansCJKjp-Medium.otf");
        var icons = OffscreenImGui.ResolveDalamudAsset("FontAwesomeFreeSolid.otf");
        var watch = Stopwatch.StartNew();
        var count = 0;
        foreach (var theme in themes)
        {
            Scenes.Theme = theme;
            LuminPalette.Use(theme);
            var themeSuffix = theme == UiThemeMode.Light ? "-light" : string.Empty;
            // Backdrop behind floating windows, close to the game's world behind the UI.
            var clear = theme == UiThemeMode.Light ? new Vector3(0.78f, 0.80f, 0.84f) : new Vector3(0.06f, 0.06f, 0.07f);
            foreach (var scene in Scenes.All)
            {
                if (filter is not null && !scene.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                    continue;
                foreach (var size in scene.Sizes ?? Sizes)
                {
                    using var gui = new OffscreenImGui(scale, body, icons);
                    LuminFonts.UseIconFont(() => gui.IconFont);
                    var suffix = scale == 17f ? string.Empty : $"-font{scale:0}";
                    var path = Path.Combine(output, $"{scene.Name}-{size.Name}{suffix}{themeSuffix}.png");
                    var draw = scene.Build(gui, size.Width, size.Height);
                    gui.Capture(path, size.Width, size.Height, draw.Draw, draw.Mouse, frames: draw.Frames, clearColor: clear);
                    draw.Dispose?.Invoke();
                    Console.WriteLine($"{path}  (missing textures: {gui.LastMissingTextureDraws})");
                    count++;
                }
            }
        }

        LuminPalette.Use(UiThemeMode.Dark);

        Console.WriteLine($"{count} screenshots in {watch.Elapsed.TotalSeconds:0.0}s");
        return 0;
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Ruri.sln")))
            directory = directory.Parent;
        return directory?.FullName ?? Directory.GetCurrentDirectory();
    }
}

/// <summary>One frame callback plus optional mouse position / frame count / cleanup.</summary>
internal sealed record SceneDraw(Action Draw, Vector2? Mouse = null, int Frames = 40, Action? Dispose = null);

internal sealed record Scene(string Name, Func<OffscreenImGui, int, int, SceneDraw> Build, (string Name, int Width, int Height)[]? Sizes = null);

internal static class Scenes
{
    /// <summary>Theme the scenes are built for (main-window scenes apply it through the configuration).</summary>
    public static UiThemeMode Theme { get; set; } = UiThemeMode.Dark;

    public static IEnumerable<Scene> All =>
    [
        new("01-orders", (gui, w, h) => MainScene(gui, w, h, (window, _) =>
        {
            window.PreviewNavigate(0, 0);
            window.PreviewSelectItem(SampleData.Hammer, "钛铜");
            window.PreviewSetStatus("已添加 钛铜锭 x12。");
        })),
        new("02-orders-empty", (gui, w, h) => MainScene(gui, w, h, (window, _) => window.PreviewNavigate(0, 0))),
        new("03-plan-checked", (gui, w, h) => MainScene(gui, w, h, (window, _) =>
        {
            window.PreviewSeedOrders(checkedPlan: true);
            window.PreviewNavigate(0, 1);
        })),
        new("04-plan-blocked", (gui, w, h) => MainScene(gui, w, h, (window, _) =>
        {
            window.PreviewSeedOrders(checkedPlan: true, blocked: true);
            window.PreviewNavigate(0, 1);
        })),
        // Tall captures: the whole plan page including the check-result card and its
        // next-step button (检查计划 / 开始执行 / 重新检查).
        new("04b-plan-full", (gui, w, h) => MainScene(gui, w, h, (window, _) =>
        {
            window.PreviewSeedOrders(checkedPlan: true);
            window.PreviewNavigate(0, 1);
        }), [("tall", 1100, 1500)]),
        new("04c-plan-unchecked", (gui, w, h) => MainScene(gui, w, h, (window, _) =>
        {
            window.PreviewSeedOrders(checkedPlan: false);
            window.PreviewNavigate(0, 1);
        }), [("tall", 1100, 1500)]),
        new("05-monitor-running", (gui, w, h) => MainScene(gui, w, h, (window, host) =>
        {
            window.PreviewSeedOrders(checkedPlan: true);
            host.IsOperationRunning = true;
            host.ActiveOperationName = "order execution";
            host.ActiveOperationKind = PluginOperationKind.Execution;
            host.Observer.Snapshot = FakeCraftObserver.Crafting();
            host.OrderMetrics = new OrderExecutionMetricsSnapshot(true, false, 184_600, TimeSpan.FromMinutes(23), 52_300, TimeSpan.FromMinutes(6.5), 1, 3, DateTimeOffset.UtcNow.AddMinutes(-6.5), null);
            window.PreviewSetStatus("正在制作 暗星锻铁锤（第 2/3 次）");
            window.PreviewNavigate(0, 2);
        })),
        new("05b-monitor-stalled", (gui, w, h) => MainScene(gui, w, h, (window, host) =>
        {
            window.PreviewSeedOrders(checkedPlan: true);
            host.IsOperationRunning = true;
            host.ActiveOperationName = "order execution";
            host.ActiveOperationKind = PluginOperationKind.Execution;
            host.ActiveOperationStatus = new PluginOperationStatus(
                "order execution", PluginOperationKind.Execution, "采集：等待 GatherBuddy 完成 钛铜矿",
                DateTimeOffset.UtcNow.AddMinutes(-30), DateTimeOffset.UtcNow.AddMinutes(-11),
                TimeSpan.FromMinutes(11), false, null, true);
            window.PreviewSetStatus("正在采集 钛铜矿");
            window.PreviewNavigate(0, 2);
        })),
        new("05c-monitor-stopping", (gui, w, h) => MainScene(gui, w, h, (window, host) =>
        {
            window.PreviewSeedOrders(checkedPlan: true);
            host.IsOperationRunning = true;
            host.ActiveOperationName = "order execution";
            host.ActiveOperationKind = PluginOperationKind.Execution;
            host.ActiveOperationStatus = new PluginOperationStatus(
                "order execution", PluginOperationKind.Execution, "制作：配方 35001 第 9 步",
                DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddSeconds(-14),
                TimeSpan.FromSeconds(14), true, TimeSpan.FromSeconds(8), false);
            window.PreviewSetStatus("已请求停止，正在等待当前操作退出…");
            window.PreviewNavigate(0, 2);
        })),
        new("06-emergency", (gui, w, h) => MainScene(gui, w, h, (window, _) =>
        {
            window.PreviewSeedOrders(checkedPlan: false);
            window.PreviewEmergency("User triggered from UI");
            window.PreviewSetStatus("紧急停止已触发。");
            window.PreviewNavigate(0, 1);
        })),
        new("07-purchase-confirm", (gui, w, h) => MainScene(gui, w, h, (window, _) =>
        {
            window.PreviewSeedOrders(checkedPlan: true);
            window.PreviewNavigate(0, 1);
            window.PreviewPurchaseConfirmation();
        })),
        new("08-presets", (gui, w, h) => MainScene(gui, w, h, (window, _) =>
        {
            window.PreviewPresets(0);
            window.PreviewNavigate(1);
        })),
        new("09-preset-editor", (gui, w, h) => MainScene(gui, w, h, (window, _) =>
        {
            window.PreviewPresets(0, editor: true);
            window.PreviewNavigate(1);
        })),
        new("10-delivery", (gui, w, h) => MainScene(gui, w, h, (window, _) =>
        {
            window.PreviewDelivery();
            window.PreviewNavigate(3);
        })),
        new("10b-delivery-no-target", (gui, w, h) => MainScene(gui, w, h, (window, _) =>
        {
            window.PreviewDelivery(withTarget: false);
            window.PreviewNavigate(3);
        }), [("desktop", 1100, 720), ("tall", 1100, 1100)]),
        new("10c-retainer-picker", (gui, w, h) => MainScene(gui, w, h, (window, _) =>
        {
            window.PreviewRetainerListing(withSelection: false);
            window.PreviewNavigate(3);
        })),
        new("10d-retainer-selected", (gui, w, h) => MainScene(gui, w, h, (window, _) =>
        {
            window.PreviewRetainerListing(withSelection: true);
            window.PreviewNavigate(3);
        }), [("tall", 1100, 1700), ("min", 720, 520)]),
        new("24-profit", (gui, w, h) => MainScene(gui, w, h, (window, _) =>
        {
            window.PreviewSeedOrders(checkedPlan: true);
            window.PreviewNavigate(2);
        }), [("desktop", 1100, 720), ("tall", 1100, 1300), ("min", 720, 520)]),
        new("24b-profit-map", (gui, w, h) => MainScene(gui, w, h, (window, _) =>
        {
            window.PreviewSeedOrders(checkedPlan: true);
            window.PreviewProfitFocus(Fakes.SampleData.Hammer.ItemId, true);
            window.PreviewNavigate(2);
        }), [("tall", 1100, 1300), ("min", 720, 520)]),
        new("11-history", (gui, w, h) => MainScene(gui, w, h, (window, _) => window.PreviewNavigate(4))),
        new("12b-inventory", (gui, w, h) => MainScene(gui, w, h, (window, _) => window.PreviewNavigate(9)), [("tall", 1100, 1500)]),
        new("13-settings", (gui, w, h) => MainScene(gui, w, h, (window, _) => window.PreviewNavigate(12, settingsTab: 0))),
        new("13b-settings-crafting", (gui, w, h) => MainScene(gui, w, h, (window, _) => window.PreviewNavigate(12, settingsTab: 1))),
        new("13b2-consumable-setup", (gui, w, h) => MainScene(gui, w, h, (window, _) => window.PreviewConsumableSetup())),
        new("13c-settings-gathering", (gui, w, h) => MainScene(gui, w, h, (window, _) => window.PreviewNavigate(12, settingsTab: 2)),
            [("desktop", 1100, 720), ("tall", 1100, 1700), ("min", 720, 520)]),
        new("13d-settings-fishing", (gui, w, h) => MainScene(gui, w, h, (window, _) => window.PreviewNavigate(12, settingsTab: 3))),
        new("13e-settings-leveling", (gui, w, h) => MainScene(gui, w, h, (window, host) =>
        {
            host.QuestionableAvailable = true;
            window.PreviewNavigate(12, settingsTab: 4);
        })),
        new("13f-settings-cosmic", (gui, w, h) => MainScene(gui, w, h, (window, _) => window.PreviewNavigate(12, settingsTab: 5))),
        new("14b-settings-interface", (gui, w, h) => MainScene(gui, w, h, (window, _) => window.PreviewNavigate(12, settingsTab: 6))),
        new("15-diagnostics", (gui, w, h) => MainScene(gui, w, h, (window, _) => window.PreviewNavigate(13, diagnosticsTab: 0)),
            [("desktop", 1100, 720), ("tall", 1100, 1100), ("min", 720, 520)]),
        new("15b-craft-outcomes", (gui, w, h) => MainScene(gui, w, h, (window, host) =>
        {
            SeedCraftOutcomes(host);
            window.PreviewNavigate(13, diagnosticsTab: 3);
            window.PreviewSelectCraftOutcome(0, 2);
        }), [("desktop", 1100, 720), ("tall", 1100, 1100), ("full", 1100, 1900)]),
        new("15c-craft-outcomes-folded", (gui, w, h) => MainScene(gui, w, h, (window, host) =>
        {
            SeedCraftOutcomes(host);
            window.PreviewNavigate(13, diagnosticsTab: 3);
            window.PreviewSelectCraftOutcome(0, 2);
            window.PreviewFoldCraftOutcomeSections(false);
        }), [("desktop", 1100, 720)]),
        new("22-cosmic", (gui, w, h) => MainScene(gui, w, h, (window, _) => window.PreviewNavigate(5))),
        new("23-leveling", (gui, w, h) => MainScene(gui, w, h, (window, _) => window.PreviewNavigate(6)),
            [("tall", 1100, 1500), ("min", 720, 520)]),
        new("27-island", (gui, w, h) => MainScene(gui, w, h, (window, host) =>
        {
            host.FakeIsland.Seed();
            window.PreviewNavigate(11);
        }), [("desktop", 1100, 720), ("tall", 1100, 1900), ("min", 720, 520)]),
        new("27b-island-empty", (gui, w, h) => MainScene(gui, w, h, (window, _) => window.PreviewNavigate(11))),
        new("26-quests", (gui, w, h) => MainScene(gui, w, h, (window, host) =>
        {
            host.FakeQuests.Seed(running: false);
            window.PreviewQuests("暖阳");
        }), [("tall", 1100, 1500), ("min", 720, 520)]),
        new("26b-quests-running", (gui, w, h) => MainScene(gui, w, h, (window, host) =>
        {
            host.IsOperationRunning = true;
            host.ActiveOperationName = "任务";
            host.ActiveOperationKind = PluginOperationKind.Execution;
            host.FakeQuests.Seed(running: true);
            window.PreviewQuests(string.Empty);
        }), [("desktop", 1100, 720)]),
        new("24-scrips", (gui, w, h) => MainScene(gui, w, h, (window, _) => window.PreviewNavigate(8)),
            [("tall", 1100, 1300), ("min", 720, 520)]),
        new("22b-cosmic-running", (gui, w, h) => MainScene(gui, w, h, (window, host) =>
        {
            host.CosmicStatus = host.CosmicStatus! with { Running = true, LiveEnabled = true, StatusText = "制作中：A级 任务 · 第 2/5 次" };
            window.PreviewNavigate(5);
        })),
        new("23-workspace-leveling-mode", (gui, w, h) => MainScene(gui, w, h, (window, host) =>
        {
            host.QuestionableAvailable = true;
            window.PreviewSetMode(OperationMode.Leveling);
            window.PreviewNavigate(0, 0);
        })),
        new("30-overview", (gui, w, h) => MainScene(gui, w, h, (window, host) =>
        {
            SeedOverview(host);
            window.PreviewOverview(seen: false);
        }), [("desktop", 1100, 720), ("tall", 1100, 1250), ("wide", 1500, 900), ("min", 720, 520)]),
        new("30b-overview-running", (gui, w, h) => MainScene(gui, w, h, (window, host) =>
        {
            SeedOverview(host);
            host.Progression!.LogRun = new("gather", 16, 37, 120, "钛铜矿", 35, 1, 0, false);
            host.IsOperationRunning = true;
            host.ActiveOperationName = "采集笔记补全";
            host.ActiveOperationKind = PluginOperationKind.Execution;
            host.ActiveOperationStatus = new PluginOperationStatus(
                "采集笔记补全", PluginOperationKind.Execution, "采矿工 37/120 钛铜矿：前往采集点，途中经过一个名字特别长的地方再继续往前飞",
                DateTimeOffset.UtcNow.AddMinutes(-12), DateTimeOffset.UtcNow, TimeSpan.Zero, false, null, false);
            host.CosmicStatus = host.CosmicStatus! with { Running = true, LiveEnabled = true, StatusText = "制作中：A级 任务 · 第 2/5 次" };
            window.PreviewOverview();
        }), [("desktop", 1100, 720), ("min", 720, 520)]),
        new("30c-overview-missing", (gui, w, h) => MainScene(gui, w, h, (window, host) =>
        {
            host.VnavmeshStatus = Ruri.Core.Integrations.IntegrationStatus.Unavailable("vnavmesh", "未安装或未启用");
            window.PreviewOverview();
        }), [("tall", 1100, 1250)]),
        new("30d-overview-search", (gui, w, h) => MainScene(gui, w, h, (window, host) =>
        {
            SeedOverview(host);
            window.PreviewOverview(query: "工票");
        }), [("desktop", 1100, 720), ("min", 720, 520)]),
        new("30e-overview-empty", (gui, w, h) => MainScene(gui, w, h, (window, host) =>
        {
            SeedOverview(host);
            window.PreviewOverview(query: "不存在的功能");
        }), [("min", 720, 520)]),
        new("31-changelog", (gui, w, h) => MainScene(gui, w, h, (window, host) =>
        {
            SeedOverview(host);
            window.PreviewOverview(changelog: true);
        }), [("desktop", 1100, 720), ("tall", 1100, 1500), ("min", 720, 520)]),
        new("32-feature-jump", (gui, w, h) => MainScene(gui, w, h, (window, host) =>
        {
            SeedOverview(host);
            window.PreviewOverview();
            window.PreviewFeature("craft-log");
        }), [("desktop", 1100, 720)]),
        new("33-custom-delivery", (gui, w, h) => MainScene(gui, w, h, (window, host) =>
        {
            SeedCards(host, window);
            window.PreviewFeature("custom-delivery");
        }), [("tall", 1100, 1700), ("min", 720, 520)]),
        new("33b-custom-delivery-running", (gui, w, h) => MainScene(gui, w, h, (window, host) =>
        {
            SeedCards(host, window);
            host.IsOperationRunning = true;
            host.ActiveOperationName = "老主顾";
            host.ActiveOperationKind = PluginOperationKind.Execution;
            host.ActiveOperationStatus = new PluginOperationStatus(
                "老主顾", PluginOperationKind.Execution, "老主顾：给缇索加做 收藏用的旅行鞄 ×4（收藏价值 ≥900），背包只剩 6 格（材料也要占格），这轮先做 4 个，做完交给她再做剩下的",
                DateTimeOffset.UtcNow.AddMinutes(-3), DateTimeOffset.UtcNow, TimeSpan.Zero, false, null, false);
            window.PreviewFeature("custom-delivery");
        }), [("desktop", 1100, 720), ("min", 720, 520)]),
        new("34-inventory-cards", (gui, w, h) => MainScene(gui, w, h, (window, host) =>
        {
            SeedCards(host, window);
            window.PreviewNavigate(9);
        }), [("tall", 1100, 2000)]),
        new("34b-reprice-jump", (gui, w, h) => MainScene(gui, w, h, (window, host) =>
        {
            SeedCards(host, window);
            window.PreviewRepriceItem(SampleData.Ingot.ItemId);
            window.PreviewFeature("reprice");
        }), [("desktop", 1100, 720), ("min", 720, 520)]),
        new("34c-gains-jump", (gui, w, h) => MainScene(gui, w, h, (window, host) =>
        {
            SeedCards(host, window);
            window.PreviewFeature("clean-gains");
        }), [("desktop", 1100, 720), ("min", 720, 520)]),
        new("34d-inventory-cards-empty", (gui, w, h) => MainScene(gui, w, h, (window, host) =>
        {
            SeedOverview(host);
            window.PreviewNavigate(9);
        }), [("tall", 1100, 1700)]),
        new("16-solver", (gui, w, h) => MainScene(gui, w, h, (window, _) =>
        {
            window.PreviewSelectItem(SampleData.Hammer);
            window.PreviewSolve();
            window.PreviewNavigate(13, diagnosticsTab: 2);
        }), [("desktop", 1100, 720), ("tall", 1100, 1250)]),
        new("20-craft-progress", CraftProgress, [("desktop", 420, 560)]),
        new("21-gallery", Gallery.Build, [("desktop", 1100, 900)]),
        new("25-task-overlay", TaskOverlay, [("desktop", 380, 560)]),
    ];

    private static void SeedOverview(FakeHost host)
    {
        host.Progression = new Ruri.ProgressionRuns.ProgressionHub();
        host.CompletedQuests = new HashSet<uint> { Ruri.Ui.Policy.FeatureCatalog.CollectablesQuest, Ruri.Ui.Policy.FeatureCatalog.FirmamentQuest };
    }

    private static void SeedCraftOutcomes(FakeHost host)
    {
        var now = DateTimeOffset.UtcNow;
        CraftOutcomeStepState State(int index, CraftCondition condition, int progress, int quality,
            int durability, int cp, int iq = 0, int innovation = 0, int veneration = 0,
            int wasteNot = 0, int manipulation = 0, int steady = 0) => new()
            {
                Index = index,
                Condition = condition,
                Progress = progress,
                Quality = quality,
                Durability = durability,
                RemainingCP = cp,
                InnerQuietStacks = iq,
                InnovationSteps = innovation,
                VenerationSteps = veneration,
                WasteNotSteps = wasteNot,
                ManipulationSteps = manipulation,
                SteadyHandLeft = steady,
                SteadyHandSteps = steady,
            };

        CraftOutcomeStep Step(int index, CraftAction action, string decision, double elapsed,
            CraftOutcomeStepState before, CraftOutcomeStepState after) => new()
            {
                Index = index,
                StepNumber = before.Index,
                Action = action,
                ActionName = SirenCraftCraftSolver.ActionChineseName(action),
                Decision = decision,
                ElapsedSeconds = elapsed,
                MacroWait = SirenCraftCraftSolver.MacroWait(action),
                Before = before,
                After = after,
            };

        var sampleSetup = new CraftOutcomeSetup
        {
            Kernel = "SirenCraft",
            Ruleset = "7.x",
            CrafterLevel = 100,
            Craftsmanship = 4278,
            Control = 4124,
            CP = 708,
            Specialist = true,
            ManipulationUnlocked = true,
            EnhancedGood = true,
            CraftLevel = 100,
            CraftDurability = 80,
            CraftProgress = 6600,
            CraftQualityMax = 12000,
            CraftProgressDivider = 130,
            CraftProgressModifier = 90,
            CraftQualityDivider = 115,
            CraftQualityModifier = 80,
            CanHq = true,
            ConditionFlags = 0,
            RequiredQuality = 0,
            InitialState = State(1, CraftCondition.Normal, 0, 0, 80, 708),
        };

        var sampleSteps = new List<CraftOutcomeStep>
        {
            Step(1, CraftAction.MuscleMemory, "SirenCraft: 起手 300% 进度", 1.3,
                State(1, CraftCondition.Normal, 0, 0, 80, 708),
                State(2, CraftCondition.Normal, 0, 0, 70, 693)),
            Step(2, CraftAction.InnerQuiet, "SirenCraft: 积攒内静", 2.6,
                State(2, CraftCondition.Normal, 0, 0, 70, 693),
                State(3, CraftCondition.Good, 0, 0, 65, 687, iq: 1)),
            Step(3, CraftAction.Innovation, "SirenCraft: 球色 Good，先开创新", 3.9,
                State(3, CraftCondition.Good, 0, 0, 65, 687, iq: 1),
                State(4, CraftCondition.Normal, 0, 0, 60, 681, iq: 1, innovation: 4)),
            Step(4, CraftAction.PreciseTouch, "SirenCraft: Good + 创新高品质效率", 5.4,
                State(4, CraftCondition.Good, 0, 0, 60, 681, iq: 1, innovation: 4),
                State(5, CraftCondition.Normal, 0, 1460, 50, 673, iq: 2, innovation: 3)),
            Step(5, CraftAction.MastersMend, "SirenCraft: 回复耐久", 7.0,
                State(5, CraftCondition.Normal, 0, 1460, 50, 673, iq: 2, innovation: 3),
                State(6, CraftCondition.Normal, 0, 1460, 70, 653, iq: 2, innovation: 2)),
            Step(6, CraftAction.RefinedTouch, "SirenCraft: 内静叠层", 8.5,
                State(6, CraftCondition.Normal, 0, 1460, 70, 653, iq: 2, innovation: 2),
                State(7, CraftCondition.Normal, 0, 2890, 60, 632, iq: 3, innovation: 1)),
        };

        CraftOutcomeRecord Entry(int minutesAgo, bool success, ItemCatalogEntry item, uint recipeId,
            int steps, double seconds, string? reason = null, string source = "订单自动制作",
            int progress = 0, int maxProgress = 0, int quality = 0, int maxQuality = 0,
            CraftOutcomeSetup? setup = null, List<CraftOutcomeStep>? stepLog = null)
            => new()
            {
                OccurredUtc = now.AddMinutes(-minutesAgo),
                Success = success,
                Source = source,
                RecipeId = recipeId,
                ItemId = item.ItemId,
                ItemName = item.Name,
                Steps = steps,
                DurationSeconds = seconds,
                Progress = progress,
                MaxProgress = maxProgress,
                Quality = quality,
                MaxQuality = maxQuality,
                FailureReason = reason,
                Setup = setup,
                StepLog = stepLog ?? [],
            };

        host.CraftOutcomes.Clear();
        host.CraftOutcomes.AddRange(
        [
            Entry(2, true, SampleData.Hammer, 35001, 21, 47.3, progress: 6600, maxProgress: 6600,
                quality: 12000, maxQuality: 12000, setup: sampleSetup, stepLog: sampleSteps),
            Entry(6, false, SampleData.Ring3, 35024, 0, 0,
                "制作前检查未通过（材料未消耗）：按当前属性品质最多约 16184，达不到要求"),
            Entry(11, true, SampleData.Ingot, 35010, 14, 31.8, progress: 3900, maxProgress: 3900, quality: 7400, maxQuality: 8200),
            Entry(18, false, SampleData.Lumber, 35018, 0, 0,
                "制作职业或属性未就绪，未接管：作业精度 / 加工精度 / CP 读取为 0", source: "制作笔记接管"),
            Entry(24, true, SampleData.Cloth, 35021, 18, 40.1, progress: 5800, maxProgress: 5800, quality: 10900, maxQuality: 11000),
            Entry(31, false, SampleData.Potion, 35031, 7, 16.2,
                "制作停止，紧急停止已触发", progress: 1200, maxProgress: 4900, quality: 800, maxQuality: 9000),
            Entry(45, true, SampleData.Ring, 35012, 16, 36.9, progress: 5100, maxProgress: 5100, quality: 9800, maxQuality: 9800),
        ]);
    }

    private static void SeedCards(FakeHost host, MainWindow window)
    {
        SeedOverview(host);
        var hub = host.Progression!;
        var now = DateTimeOffset.UtcNow;
        hub.RetainersAvailable = true;
        hub.RepriceAvailable = true;
        int[] used = [0, 0, 0, 6, 0, 0, 0, 0, 0, 0, 0, 2];
        int[] ranks = [1, 1, 1, 5, 1, 5, 4, 1, 1, 3, 2, 3];
        var unlocked = new HashSet<int> { 4, 6, 7, 10, 11, 12 };
        hub.LastCustomDeliveries = Ruri.Core.Dailies.CustomDeliveries.View(
            9, used, unlocked, ranks, Ruri.Core.Dailies.CustomDeliveries.Plan(9, used, unlocked, ranks), now);
        Ruri.Core.Inventory.OwnListing Own(ulong retainer, string name, int slot, Ruri.Core.Interfaces.ItemCatalogEntry item, bool hq, int quantity, uint price)
            => new(retainer, name, slot, item.ItemId, item.Name, hq, quantity, price);
        hub.LastReprice = new(false, new(0, string.Empty), true,
        [
            new(Own(101, "阿尔菲诺", 0, SampleData.Ingot, true, 20, 8_500), Ruri.Core.Inventory.RepriceAction.Set, 7_999, "别人最低 8,000"),
            new(Own(101, "阿尔菲诺", 1, SampleData.Lumber, false, 99, 2_800), Ruri.Core.Inventory.RepriceAction.Keep, 2_800, "已经最低"),
            new(Own(102, "一个名字很长的雇员", 0, SampleData.Hammer, true, 1, 142_000), Ruri.Core.Inventory.RepriceAction.Set, 127_999, "别人最低 128,000"),
            new(Own(102, "一个名字很长的雇员", 3, SampleData.Abrasive, false, 40, 999_999_999), Ruri.Core.Inventory.RepriceAction.Set, 1_149, "别人最低 1,150"),
            new(Own(102, "一个名字很长的雇员", 4, SampleData.Potion, true, 30, 600), Ruri.Core.Inventory.RepriceAction.Keep, 600, "别人卖 52，低于底价 60，不跟"),
        ], 0, now);
        hub.LastGainPreview =
        [
            new(SampleData.Ingot.Name + "HQ", 12, Ruri.Core.Inventory.GainDisposition.List, "市场价 8000，上架"),
            new(SampleData.CollectableOre.Name, 3, Ruri.Core.Inventory.GainDisposition.TurnIn, "收藏品，交掉"),
            new(SampleData.Shard.Name, 2, Ruri.Core.Inventory.GainDisposition.Discard, "没人卖，最近 30 天也没有成交，丢弃"),
            new(SampleData.Lumber.Name, 6, Ruri.Core.Inventory.GainDisposition.Keep, "套装或保留名单要用"),
        ];
        window.PreviewProgressionResult("读取老主顾", "本周还剩 9 次，会去 艾尔·图×6、狄兰达尔伯爵×3。");
        window.PreviewProgressionResult("改价预览", "改价预览：看了 5 个出售栏位，会改 3 个（没有改）。");
        window.PreviewProgressionResult("清理新物品预览", "会处理 3 种，保留 1 种。");
    }

    private static SceneDraw MainScene(OffscreenImGui gui, int width, int height, Action<MainWindow, FakeHost> setup)
    {
        LuminLayout.FocusCard(null);
        var logger = new FakeLogger();
        var host = new FakeHost();
        var gameState = new FakeGameState();
        var catalog = new FakeCatalog();
        var recipes = new FakeRecipes();
        var emergency = new EmergencyStop(logger);
        var guard = new SecurityGuard(gameState, logger);
        var orchestrator = new OrderOrchestrator(new OrderExpander(recipes), recipes, host.InventoryProvider, logger);
        var configuration = new PluginConfiguration { LiveCraftingEnabled = true, AcquisitionStrategy = AcquisitionStrategy.ValueFirst, UiTheme = Theme, CraftMedicine = new() { Mode = Ruri.Core.Crafting.CraftingConsumableChoiceMode.Specific, ItemId = 44169 } };
        var window = new MainWindow(
            emergency, guard, gameState, catalog, recipes, orchestrator, logger,
            host, new FakeIcons(gui), new FakeExecutor(), configuration, new FakeHistory());
        setup(window, host);
        return new SceneDraw(() => DrawWindow(window, Vector2.Zero, new Vector2(width, height), true), Dispose: window.Dispose);
    }

    private static SceneDraw CraftProgress(OffscreenImGui gui, int width, int height)
    {
        var observer = new FakeCraftObserver { Snapshot = FakeCraftObserver.Crafting() };
        var configuration = new PluginConfiguration { UiTheme = Theme };
        var window = new CraftProgressWindow(() => observer, new FakeRecipes(), new FakeCatalog(), () => configuration, () => { }, () => 0.4f);
        return new SceneDraw(() =>
        {
            ImGui.SetNextWindowPos(new Vector2(20, 20), ImGuiCond.Always);
            ImGui.SetNextWindowSize(new Vector2(width - 40, 0), ImGuiCond.Always);
            window.PreDraw();
            if (ImGui.Begin(window.WindowName, window.Flags & ~ImGuiWindowFlags.AlwaysAutoResize))
            {
                window.Draw();
                // Expand the pacing section for the screenshot.
            }

            ImGui.End();
            window.PostDraw();
        }, Dispose: window.Dispose);
    }

    private static SceneDraw TaskOverlay(OffscreenImGui gui, int width, int height)
    {
        var configuration = new PluginConfiguration { UiTheme = Theme, ShowTaskOverlay = true };
        PlanStep[] plan =
        [
            new() { Type = StepType.Purchase, ItemId = SampleData.Abrasive.ItemId, Quantity = 6, Status = StepStatus.Completed },
            new() { Type = StepType.Gather, ItemId = SampleData.Cluster.ItemId, Quantity = 18, Status = StepStatus.Completed },
            new() { Type = StepType.Gather, ItemId = SampleData.Ore.ItemId, Quantity = 30, Status = StepStatus.InProgress },
            new() { Type = StepType.Gather, ItemId = SampleData.Log.ItemId, Quantity = 24 },
            new() { Type = StepType.TravelToCraftArea },
            new() { Type = StepType.Craft, ItemId = SampleData.Ingot.ItemId, RecipeId = 1, Quantity = 4, OutputQuantity = 12, RequireHq = true },
            new() { Type = StepType.Craft, ItemId = SampleData.Lumber.ItemId, RecipeId = 2, Quantity = 6, OutputQuantity = 6 },
            new() { Type = StepType.Craft, ItemId = SampleData.Hammer.ItemId, RecipeId = 3, Quantity = 3, OutputQuantity = 3, RequireHq = true },
        ];
        var active = new ActiveStepInfo(plan[2], 2, plan.Length, BaselineCount: 16, DateTimeOffset.UtcNow.AddMinutes(-3), plan);
        var status = new PluginOperationStatus("order execution", PluginOperationKind.Execution, "采集：前往 钛铜矿 采集点",
            DateTimeOffset.UtcNow.AddMinutes(-12), DateTimeOffset.UtcNow, TimeSpan.Zero, false, null, false);
        var window = new TaskOverlayWindow(() => status, () => active, new FakeInventory(), new FakeCatalog(), new FakeRecipes(), () => configuration);
        return new SceneDraw(() =>
        {
            window.UpdateVisibility();
            ImGui.SetNextWindowPos(new Vector2(20, 20), ImGuiCond.Always);
            window.PreDraw();
            if (ImGui.Begin(window.WindowName, window.Flags))
                window.Draw();
            ImGui.End();
            window.PostDraw();
        }, Dispose: window.Dispose);
    }

    internal static void DrawWindow(Window window, Vector2 pos, Vector2 size, bool closeButton)
    {
        ImGui.SetNextWindowPos(pos, ImGuiCond.Always);
        ImGui.SetNextWindowSize(size, ImGuiCond.Always);
        window.PreDraw();
        var open = true;
        var visible = closeButton
            ? ImGui.Begin(window.WindowName, ref open, window.Flags)
            : ImGui.Begin(window.WindowName, window.Flags);
        if (visible)
            window.Draw();
        ImGui.End();
        window.PostDraw();
    }
}
