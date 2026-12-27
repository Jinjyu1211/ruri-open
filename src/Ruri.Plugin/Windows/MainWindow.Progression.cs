using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Ruri.Core.Progression;
using Ruri.ProgressionRuns;
using Ruri.Ui.Lumin;
using Ruri.Ui.Policy;

namespace Ruri.Windows;

// 练级: crafter / gatherer leveling, gathering log, link to combat quest leveling.
// 票据: scrip / tomestone balances, collectable route, NPC exchange.
public sealed partial class MainWindow
{
    private static readonly (uint Id, string Name)[] LevelingJobChoices =
        JobNames.Crafters.Concat(JobNames.LandGatherers).Select(static id => (id, JobNames.Name(id))).ToArray();

    /// <summary>Collectables can also be fished.</summary>
    private static readonly (uint Id, string Name)[] RouteJobChoices =
        JobNames.All.Select(static id => (id, JobNames.Name(id))).ToArray();

    private static readonly (uint Id, string Name)[] ScripChoices =
    [
        (ScripIds.OrangeCrafter, ScripIds.Name(ScripIds.OrangeCrafter)),
        (ScripIds.PurpleCrafter, ScripIds.Name(ScripIds.PurpleCrafter)),
        (ScripIds.OrangeGatherer, ScripIds.Name(ScripIds.OrangeGatherer)),
        (ScripIds.PurpleGatherer, ScripIds.Name(ScripIds.PurpleGatherer)),
    ];

    private string _progressionMessage = string.Empty;

    /// <summary>Last result of each operation (UI thread).</summary>
    private readonly Dictionary<string, (string Text, DateTimeOffset At)> _progressionResults = new(StringComparer.Ordinal);
    private uint _exchangeCurrency = ScripIds.OrangeCrafter;
    private string _exchangeSearch = string.Empty;
    private int _exchangeQuantity = 1;
    private string _keepItemsText = string.Empty;
    private bool _keepItemsLoaded;

    private void SetProgressionResult(string name, string text)
    {
        _progressionMessage = text;
        _progressionResults[name] = (text, DateTimeOffset.Now);
    }

    private bool TryStartProgression(string name, Func<ProgressionHub, CancellationToken, Task<string>> run)
    {
        if (_host.Progression is not { } hub)
        {
            _progressionMessage = "练级/票据功能没有加载（看诊断页的日志）。";
            return false;
        }

        var started = _host.TryStartOperation(name, OffUiThread(async cancellationToken =>
        {
            try
            {
                var result = await hub.TrackGainsAsync(name, ct => run(hub, ct), cancellationToken).ConfigureAwait(false);
                _uiThreadQueue.Enqueue(() =>
                {
                    SetProgressionResult(name, result);
                    LuminShell.ToastShow(result.Split('\n')[0], LuminShell.ToastKind.Success);
                });
            }
            catch (OperationCanceledException)
            {
                _uiThreadQueue.Enqueue(() => SetProgressionResult(name, $"{name}已停止。"));
            }
            catch (Exception ex)
            {
                _uiThreadQueue.Enqueue(() =>
                {
                    SetProgressionResult(name, $"{name}失败：{ex.Message}");
                    LuminShell.ToastShow(_progressionMessage, LuminShell.ToastKind.Error);
                });
            }
        }));
        if (!started)
            SetProgressionResult(name, $"无法启动：{_host.ActiveOperationName ?? "插件正在关闭"}。");
        return started;
    }

    /// <param name="operations">Operations whose last result is shown while idle; none = the last message of any.</param>
    private void DrawProgressionRunBar(string id, params string[] operations)
    {
        var running = _host.IsOperationRunning;
        if (running)
        {
            ImGui.AlignTextToFramePadding();
            LuminFeedback.Chip("运行中", LuminTone.Info, alignToFrame: true);
            ImGui.SameLine(0, LuminTheme.S(8));
            // Some services report to the operation only, so its phase comes first.
            var text = _host.ActiveOperationStatus?.Phase is { Length: > 0 } phase ? phase
                : _host.Progression?.Status ?? _host.ActiveOperationName ?? string.Empty;
            var room = ImGui.GetContentRegionAvail().X - LuminButtons.Width("停止", FontAwesomeIcon.Stop) - LuminTheme.S(10);
            LuminWidgets.TextEllipsis(LuminTheme.TextSecondary, text, MathF.Max(LuminTheme.S(40), room));
            ImGui.SameLine(0, LuminTheme.S(8));
            if (LuminButtons.Button(id + "-stop", "停止", FontAwesomeIcon.Stop, LuminButtonKind.Warning, height: LuminTheme.SmallButtonHeight))
                _host.CancelActiveOperation();
        }
        else if (operations.Length > 0)
        {
            (string Text, DateTimeOffset At)? last = null;
            foreach (var operation in operations)
            {
                if (_progressionResults.TryGetValue(operation, out var result) && (last is null || result.At > last.Value.At))
                    last = result;
            }

            if (last is { } shown)
                LuminWidgets.TextWrapped(LuminTheme.TextSecondary, $"{shown.At:HH:mm} {shown.Text}");
        }
        else if (!string.IsNullOrEmpty(_progressionMessage))
        {
            LuminWidgets.TextWrapped(LuminTheme.TextSecondary, _progressionMessage);
        }
    }

    /// <summary>Progress bar of the running (or just finished) log run of this kind.</summary>
    private static void DrawLogRunProgress(string kind, string unit, bool running, ProgressionHub? hub)
    {
        if (hub?.LogRun is not { } run || run.Kind != kind || (!running && !run.Finished))
            return;
        LuminLayout.Gap(LuminTheme.SpaceXs);
        var fraction = run.Total <= 0 ? 0f : Math.Clamp((float)run.Index / run.Total, 0f, 1f);
        ImGui.ProgressBar(fraction, new System.Numerics.Vector2(-1, 0), $"{run.Index}/{run.Total} {unit}");
        var state = run.Finished && !running ? "上次" : "本轮";
        LuminWidgets.Caption($"{state}：{JobNames.Name(run.JobId)} {run.Current} · 完成 {run.Completed} · 失败 {run.Failed} · 丢弃 {run.Discarded} 组");
    }

    private bool JobCombo(string id, uint value, IReadOnlyList<(uint Id, string Name)> choices, out uint selected)
    {
        selected = value;
        var changed = false;
        if (ImGui.BeginCombo(id, choices.FirstOrDefault(choice => choice.Id == value).Name ?? JobNames.Name(value)))
        {
            foreach (var (choiceId, name) in choices)
            {
                if (ImGui.Selectable(name, choiceId == value) && choiceId != value)
                {
                    selected = choiceId;
                    changed = true;
                }
            }

            ImGui.EndCombo();
        }

        return changed;
    }

    private void SliderSetting(string label, string help, string id, Func<int> get, Action<int> set, int min, int max, string format)
    {
        var width = LuminLayout.FormRow(label, SettingsLabelWidth, help);
        ImGui.SetNextItemWidth(MathF.Min(width, LuminTheme.S(260)));
        var value = get();
        if (ImGui.SliderInt(id, ref value, min, max, format))
            set(Math.Clamp(value, min, max));
        if (ImGui.IsItemDeactivatedAfterEdit())
            _host.SaveConfiguration();
    }

    private void SwitchSetting(string label, string help, Func<bool> get, Action<bool> set)
    {
        var value = get();
        if (LuminWidgets.Switch(label, help, ref value))
        {
            set(value);
            _host.SaveConfiguration();
        }
    }

    // ===================== 练级 =====================

    private void DrawLevelingPage()
    {
        var running = _host.IsOperationRunning;
        var hub = _host.Progression;
        using (LuminLayout.Card("lv-dohdol"))
        {
            LuminLayout.CardTitle("生产 / 采集练级（测试）", FontAwesomeIcon.Hammer, "低级随便做 → 宇宙探索升级 → 职业任务");
            LuminLayout.Gap(LuminTheme.SpaceXs);
            LuminWidgets.Caption(
                $"1 到 {_configuration.DohDolCosmicFromLevel} 级制作本职业当前等级的配方（材料按工作台的采购规则买）、采集职业采当前等级的素材；"
                + "之后进宇宙探索接任务升级，每隔几级回来从 NPC 买更好的装备。会解锁技能/功能的职业任务一到等级就先做，"
                + "其余职业任务到目标等级后再做。");
            LuminLayout.Gap(LuminTheme.SpaceXs);

            using (LuminScope.Disabled(running))
            {
                LuminLayout.FormRow("练级职业", SettingsLabelWidth, "按顺序一个一个练；每个职业要有保存好的套装。");
                var jobs = _configuration.DohDolLevelingJobs;
                for (var i = 0; i < LevelingJobChoices.Length; i++)
                {
                    var (jobId, name) = LevelingJobChoices[i];
                    var on = jobs.Contains(jobId);
                    if (i > 0)
                        LuminWidgets.SameLineIfFits(LuminTheme.S(72));
                    if (ImGui.Checkbox($"{name}##lvjob{jobId}", ref on))
                    {
                        if (on && !jobs.Contains(jobId))
                            jobs.Add(jobId);
                        else if (!on)
                            jobs.Remove(jobId);
                        _host.SaveConfiguration();
                    }
                }

                SliderSetting("目标等级", "练到这个等级为止。", "##dohdolTarget",
                    () => _configuration.DohDolTargetLevel, v => _configuration.DohDolTargetLevel = v, 1, 100, "%d 级");
                SliderSetting("进宇宙探索", "从这个等级起去宇宙探索升级（最低 10 级）。", "##dohdolCosmic",
                    () => _configuration.DohDolCosmicFromLevel, v => _configuration.DohDolCosmicFromLevel = v, 10, 100, "%d 级起");
                SliderSetting("每批制作", "普通制作阶段每次做多少个再重新检查等级。", "##dohdolCraft",
                    () => _configuration.DohDolCraftBatch, v => _configuration.DohDolCraftBatch = v, 1, 99, "%d 个");
                SliderSetting("每批采集", "普通采集阶段每次采多少个再重新检查等级。", "##dohdolGather",
                    () => _configuration.DohDolGatherBatch, v => _configuration.DohDolGatherBatch = v, 1, 200, "%d 个");
                SliderSetting("装备检查", "每升这么多级检查一次 NPC 装备；0 不检查。", "##dohdolGear",
                    () => _configuration.DohDolGearCheckLevels, v => _configuration.DohDolGearCheckLevels = v, 0, 30, "每 %d 级");
                SwitchSetting("用宇宙探索升级", "关掉就一直普通制作/采集。宇宙探索不能用时（不在星球上、没开 Live）也会自动改回普通制作/采集。",
                    () => _configuration.DohDolUseCosmic, v => _configuration.DohDolUseCosmic = v);
                SwitchSetting("前期必做任务先做", "会解锁技能、配方或功能的职业任务一到等级就做。",
                    () => _configuration.DohDolEarlyQuests, v => _configuration.DohDolEarlyQuests = v);
                SwitchSetting("到目标等级后做完职业任务", "到目标等级后把剩下能做的职业任务都做了。",
                    () => _configuration.DohDolQuestsAtTarget, v => _configuration.DohDolQuestsAtTarget = v);
                SwitchSetting("70 级起做交易职业任务", "水晶都、萨雷安魔法大学、图莱尤拉的工匠任务线：一到等级就做（经验很多）。",
                    () => _configuration.DohDolTradeQuests, v => _configuration.DohDolTradeQuests = v);
                SwitchSetting("自动买 NPC 装备", "装备检查时从 NPC 买更好的装备并换上，保存到当前套装。",
                    () => _configuration.DohDolBuyGear, v => _configuration.DohDolBuyGear = v);
            }

            LuminLayout.Gap(LuminTheme.SpaceS);
            if (LuminButtons.Button("lv-start", "开始练级", FontAwesomeIcon.Play, LuminButtonKind.Primary,
                    enabled: !running && hub is not null && _configuration.DohDolLevelingJobs.Count > 0,
                    disabledReason: hub is null ? "练级功能没有加载。" : running ? "已有任务在运行。" : "先勾选要练的职业。"))
            {
                var settings = new DohDolLevelingSettings
                {
                    Jobs = _configuration.DohDolLevelingJobs.ToArray(),
                    TargetLevel = _configuration.DohDolTargetLevel,
                    CosmicFromLevel = _configuration.DohDolCosmicFromLevel,
                    UseCosmic = _configuration.DohDolUseCosmic,
                    EarlyRequiredQuests = _configuration.DohDolEarlyQuests,
                    ClassQuestsAtTarget = _configuration.DohDolQuestsAtTarget,
                    TradeQuests = _configuration.DohDolTradeQuests,
                    GearCheckEveryLevels = _configuration.DohDolGearCheckLevels,
                    CraftBatch = _configuration.DohDolCraftBatch,
                    GatherBatch = _configuration.DohDolGatherBatch,
                };
                var buyGear = _configuration.DohDolBuyGear;
                TryStartProgression("生产/采集练级", (h, ct) => h.RunDohDolLevelingAsync(settings, buyGear, ct));
            }

            ImGui.SameLine(0, LuminTheme.S(8));
            DrawProgressionRunBar("lv");
        }

        LuminLayout.Gap(LuminTheme.SpaceS);
        DrawGatheringLogCard(running, hub);

        LuminLayout.Gap(LuminTheme.SpaceS);
        DrawCraftingLogCard(running, hub);
        LuminLayout.Gap(LuminTheme.SpaceS);
        DrawBooksCard(running, hub);

        LuminLayout.Gap(LuminTheme.SpaceS);
        using (LuminLayout.Card("lv-combat"))
        {
            LuminLayout.CardTitle("战斗职业任务练级", FontAwesomeIcon.ArrowUp, "ruri 做任务，PromeRotation 负责战斗");
            LuminLayout.Gap(LuminTheme.SpaceXs);
            LuminWidgets.Caption("在工作台把模式切到「任务练级」后开始；具体设置在设置页。");
            if (LuminButtons.Button("lv-combat-open", "打开任务练级设置", FontAwesomeIcon.ArrowRight, LuminButtonKind.Ghost, height: LuminTheme.SmallButtonHeight))
                ShowSettingsSection(SettingsSection.Leveling);
        }
    }

    private void DrawGatheringLogCard(bool running, ProgressionHub? hub)
    {
        using var card = LuminLayout.Card("lv-log");
        LuminLayout.CardTitle("采集笔记补全", FontAwesomeIcon.BookOpen, "逐条采一次没完成的笔记条目");
        LuminLayout.Gap(LuminTheme.SpaceXs);
        if (!_keepItemsLoaded)
        {
            _keepItemsText = string.Join(",", _configuration.GatheringLogKeepItems);
            _keepItemsLoaded = true;
        }

        using (LuminScope.Disabled(running))
        {
            var width = LuminLayout.FormRow("职业", SettingsLabelWidth);
            ImGui.SetNextItemWidth(MathF.Min(width, LuminTheme.S(260)));
            if (JobCombo("##logJob", _configuration.GatheringLogJobId, [(16u, JobNames.Name(16)), (17u, JobNames.Name(17))], out var logJob))
            {
                _configuration.GatheringLogJobId = logJob;
                _host.SaveConfiguration();
            }

            SwitchSetting("包含限时采集点", "限时点没刷出来时先跳过，其余采完后再等它。",
                () => _configuration.GatheringLogIncludeTimed, v => _configuration.GatheringLogIncludeTimed = v);
            SwitchSetting("包含传承录采集点", "需要先读过对应的传承录。",
                () => _configuration.GatheringLogIncludeFolklore, v => _configuration.GatheringLogIncludeFolklore = v);
            SwitchSetting("自动买传承录", "采集或钓鱼的东西必须读过传承录时，用工票买来读（买完剩的工票不会少于一本的价格）。所有采集、钓鱼订单通用。",
                () => _configuration.AutoBuyFolklore, v => _configuration.AutoBuyFolklore = v);
            SwitchSetting("自动丢弃采集物", "背包空格不够时，把这次为笔记采到的东西丢掉（开始前背包里已有的数量不会动）。",
                () => _configuration.GatheringLogDiscard, v => _configuration.GatheringLogDiscard = v);
            SliderSetting("最少空格", "空格少于这个数就丢弃。", "##logSlots",
                () => _configuration.GatheringLogMinFreeSlots, v => _configuration.GatheringLogMinFreeSlots = v, 1, 60, "%d 格");
            width = LuminLayout.FormRow("不丢弃的物品", SettingsLabelWidth, "物品 ID，用逗号分隔。");
            ImGui.SetNextItemWidth(MathF.Min(width, LuminTheme.S(260)));
            if (ImGui.InputText("##logKeep", ref _keepItemsText, 512))
            {
                _configuration.GatheringLogKeepItems = _keepItemsText.Split([',', '，', ' '], StringSplitOptions.RemoveEmptyEntries)
                    .Select(static part => uint.TryParse(part, out var id) ? id : 0u).Where(static id => id != 0).Distinct().ToList();
            }

            if (ImGui.IsItemDeactivatedAfterEdit())
                _host.SaveConfiguration();
        }

        var request = new ProgressionHub.GatheringLogRequest(
            _configuration.GatheringLogJobId,
            _configuration.GatheringLogIncludeTimed,
            _configuration.GatheringLogIncludeFolklore,
            _configuration.GatheringLogDiscard,
            _configuration.GatheringLogMinFreeSlots,
            _configuration.GatheringLogKeepItems.ToArray());
        // Progress shows by itself: the log state is read in the background (refreshed every
        // minute while the page is open) and a run publishes where it is.
        // Reads only: fine while another kind of run is going; this kind's own run keeps it current.
        if (!running || hub?.LogRun is not { Kind: "gather", Finished: false })
            hub?.RefreshGatheringLogPreview(request);
        DrawLogRunProgress("gather", "条", running, hub);
        if (hub?.LastLogPreview is not { } shown || shown.JobId != request.JobId)
        {
            LuminLayout.Gap(LuminTheme.SpaceXs);
            LuminWidgets.Caption(hub is null ? "游戏数据还没准备好。" : "正在读取笔记进度…");
        }
        else if (hub.LastLogPreview is { } preview)
        {
            LuminLayout.Gap(LuminTheme.SpaceXs);
            LuminFeedback.StatTiles("log-stats",
            [
                new LuminStat("已完成", $"{preview.Done}/{preview.Total}"),
                new LuminStat("这次要采", preview.Plan.Count.ToString(), preview.Plan.Count > 0 ? LuminTone.Info : LuminTone.Neutral),
                new LuminStat("跳过", preview.Plan.Skipped.Count.ToString(), Tooltip: string.Join("\n",
                    preview.Plan.Skipped.GroupBy(static skip => skip.Reason).Select(static group => $"{group.Key}：{group.Count()} 条"))),
            ]);
        }

        LuminLayout.Gap(LuminTheme.SpaceS);
        if (LuminButtons.Button("log-preview", "检查进度", FontAwesomeIcon.Search, LuminButtonKind.Secondary, enabled: !running && hub is not null))
            TryStartProgression("采集笔记检查", async (h, ct) =>
            {
                var result = await h.PreviewGatheringLogAsync(request, ct).ConfigureAwait(false);
                return $"{JobNames.Name(request.JobId)}采集笔记已完成 {result.Done}/{result.Total}，这次能补 {result.Plan.Count} 条。";
            });
        ImGui.SameLine(0, LuminTheme.S(8));
        if (LuminButtons.Button("log-start", "开始补全", FontAwesomeIcon.Play, LuminButtonKind.Primary, enabled: !running && hub is not null))
            TryStartProgression("采集笔记补全", (h, ct) => h.RunGatheringLogAsync(request, ct));
        ImGui.SameLine(0, LuminTheme.S(8));
        DrawProgressionRunBar("log");
    }

    private void DrawCraftingLogCard(bool running, ProgressionHub? hub)
    {
        using var card = LuminLayout.Card("lv-clog");
        LuminLayout.CardTitle("制作笔记补全", FontAwesomeIcon.Hammer, "没做过的配方逐个做一次（材料按工作台的采购规则买）");
        LuminLayout.Gap(LuminTheme.SpaceXs);
        using (LuminScope.Disabled(running))
        {
            var width = LuminLayout.FormRow("职业", SettingsLabelWidth);
            ImGui.SetNextItemWidth(MathF.Min(width, LuminTheme.S(260)));
            var crafters = LevelingJobChoices.Where(static choice => JobNames.IsCrafter(choice.Id)).ToArray();
            if (JobCombo("##clogJob", _configuration.CraftingLogJobId, crafters, out var job))
            {
                _configuration.CraftingLogJobId = job;
                _host.SaveConfiguration();
            }

            SliderSetting("每次最多", "一次补多少个配方（从低等级开始，每 10 个一起买材料）。", "##clogMax",
                () => _configuration.CraftingLogMaxItems, v => _configuration.CraftingLogMaxItems = v, 1, 200, "%d 个");
            SwitchSetting("包含秘籍配方", "只做已经读过的秘籍。",
                () => _configuration.CraftingLogIncludeMasterBooks, v => _configuration.CraftingLogIncludeMasterBooks = v);
            SwitchSetting("自动换秘籍（测试）", "要做的配方缺秘籍时，用工票换来读（古武也按这个）。默认关。",
                () => _configuration.AutoBuyRecipeBooks, v => _configuration.AutoBuyRecipeBooks = v);
            SwitchSetting("包含高难度配方", "高难度配方容易失败，默认不做。",
                () => _configuration.CraftingLogIncludeExpert, v => _configuration.CraftingLogIncludeExpert = v);
            SwitchSetting("自动丢弃", "背包空格不够时，丢掉这次补笔记做出来的东西和为它买的材料（开始前背包里已有的不动）。",
                () => _configuration.CraftingLogDiscard, v => _configuration.CraftingLogDiscard = v);
            SliderSetting("最少空格", "空格少于这个数就丢弃。", "##clogSlots",
                () => _configuration.CraftingLogMinFreeSlots, v => _configuration.CraftingLogMinFreeSlots = v, 1, 60, "%d 格");
        }

        var request = new ProgressionHub.CraftingLogRequest(
            _configuration.CraftingLogJobId,
            _configuration.CraftingLogIncludeExpert,
            _configuration.CraftingLogIncludeMasterBooks,
            _configuration.CraftingLogDiscard,
            _configuration.CraftingLogMinFreeSlots,
            _configuration.CraftingLogKeepItems.ToArray())
        {
            MaxItems = _configuration.CraftingLogMaxItems,
        };
        if (!running || hub?.LogRun is not { Kind: "craft", Finished: false })
            hub?.RefreshCraftingLogPreview(request);
        DrawLogRunProgress("craft", "个", running, hub);
        if (hub?.LastCraftingLogPreview is not { } shown || shown.JobId != request.JobId)
        {
            LuminLayout.Gap(LuminTheme.SpaceXs);
            LuminWidgets.Caption(hub is null ? "游戏数据还没准备好。" : "正在读取笔记进度…");
        }
        else if (hub.LastCraftingLogPreview is { } preview)
        {
            LuminLayout.Gap(LuminTheme.SpaceXs);
            LuminFeedback.StatTiles("clog-stats",
            [
                new LuminStat("已完成", $"{preview.Done}/{preview.Total}"),
                new LuminStat("这次要做", preview.Plan.Count.ToString(), preview.Plan.Count > 0 ? LuminTone.Info : LuminTone.Neutral),
                new LuminStat("跳过", preview.Plan.Skipped.Count.ToString(), Tooltip: string.Join("\n",
                    preview.Plan.Skipped.GroupBy(static skip => skip.Reason).Select(static group => $"{group.Key}：{group.Count()} 个"))),
            ]);
        }

        LuminLayout.Gap(LuminTheme.SpaceS);
        if (LuminButtons.Button("clog-preview", "检查进度", FontAwesomeIcon.Search, LuminButtonKind.Secondary, enabled: !running && hub is not null))
            TryStartProgression("制作笔记检查", async (h, ct) =>
            {
                var result = await h.PreviewCraftingLogAsync(request, ct).ConfigureAwait(false);
                return $"{JobNames.Name(request.JobId)}制作笔记已完成 {result.Done}/{result.Total}，这次能补 {result.Plan.Count} 个。";
            });
        ImGui.SameLine(0, LuminTheme.S(8));
        if (LuminButtons.Button("clog-start", "开始补全", FontAwesomeIcon.Play, LuminButtonKind.Primary, enabled: !running && hub is not null))
            TryStartProgression("制作笔记补全", (h, ct) => h.RunCraftingLogAsync(request, ct));
        ImGui.SameLine(0, LuminTheme.S(8));
        DrawProgressionRunBar("clog");
    }

    // ===================== 票据 =====================

    private void DrawScripsPage()
    {
        var running = _host.IsOperationRunning;
        var hub = _host.Progression;
        using (LuminLayout.Card("scrip-balance"))
        {
            LuminLayout.CardTitle("点数", FontAwesomeIcon.Coins, "工票与神典石");
            LuminLayout.Gap(LuminTheme.SpaceXs);
            var balances = hub?.Balances ?? [];
            if (balances.Count == 0)
            {
                LuminWidgets.Caption("还没有读取。点「刷新」读取当前角色的工票和神典石。");
            }
            else
            {
                LuminFeedback.StatTiles("scrip-tiles", balances.Select(balance => new LuminStat(
                    balance.Name,
                    balance.WeeklyCap is > 0
                        ? $"{balance.Count}（本周 {balance.WeeklyCount}/{balance.WeeklyCap}）"
                        : $"{balance.Count}/{balance.Cap}",
                    balance.Count >= balance.Cap ? LuminTone.Warn : LuminTone.Neutral,
                    balance.Count >= balance.Cap ? "已到上限，再获得会浪费。" : null)).ToArray());
            }

            LuminLayout.Gap(LuminTheme.SpaceXs);
            if (LuminButtons.Button("scrip-refresh", "刷新", FontAwesomeIcon.Sync, LuminButtonKind.Secondary, enabled: hub is not null, height: LuminTheme.SmallButtonHeight))
            {
                _ = hub!.RefreshBalancesAsync(CancellationToken.None).ContinueWith(task =>
                {
                    if (task.IsFaulted)
                        _uiThreadQueue.Enqueue(() => SetProgressionResult("读取点数", $"读取点数失败：{task.Exception?.GetBaseException().Message}"));
                }, TaskScheduler.Default);
            }
        }

        LuminLayout.Gap(LuminTheme.SpaceS);
        DrawCollectableRouteCard(running, hub);
        LuminLayout.Gap(LuminTheme.SpaceS);
        DrawExchangeCard(running, hub);
        DrawFeteCard(running, hub);
        DrawDailiesCards(running, hub);
        DrawCustomDeliveryCard(running, hub);
    }

    private void DrawCollectableRouteCard(bool running, ProgressionHub? hub)
    {
        using var card = LuminLayout.Card("scrip-route");
        LuminLayout.CardTitle("收藏品路线", FontAwesomeIcon.Route, "做收藏品 → 交给收藏品交易员 → 换东西");
        LuminLayout.Gap(LuminTheme.SpaceXs);
        LuminWidgets.Caption("制作职业做收藏品（走工作台的制作和采购），采矿工、园艺工采收藏品，捕鱼人按天气和时间钓每小时票数最高的收藏鱼；做够目标票数后去交易员处上交。"
                             + "橙票要该职业 100 级；交到快超上限时游戏会提示，Ruri 在那里停下。");
        using (LuminScope.Disabled(running))
        {
            var width = LuminLayout.FormRow("职业", SettingsLabelWidth);
            ImGui.SetNextItemWidth(MathF.Min(width, LuminTheme.S(260)));
            if (JobCombo("##routeJob", _configuration.CollectableJobId, RouteJobChoices, out var job))
            {
                _configuration.CollectableJobId = job;
                // Keep the scrip colour, switch crafter/gatherer to match the job.
                var orange = _configuration.CollectableScripId is ScripIds.OrangeCrafter or ScripIds.OrangeGatherer;
                _configuration.CollectableScripId = JobNames.IsCrafter(job)
                    ? orange ? ScripIds.OrangeCrafter : ScripIds.PurpleCrafter
                    : orange ? ScripIds.OrangeGatherer : ScripIds.PurpleGatherer;
                _host.SaveConfiguration();
            }

            width = LuminLayout.FormRow("要的工票", SettingsLabelWidth);
            ImGui.SetNextItemWidth(MathF.Min(width, LuminTheme.S(260)));
            var scrips = ScripChoices.Where(choice => ScripIds.IsCrafterScrip(choice.Id) == JobNames.IsCrafter(_configuration.CollectableJobId)).ToArray();
            if (JobCombo("##routeScrip", _configuration.CollectableScripId, scrips, out var scrip))
            {
                _configuration.CollectableScripId = scrip;
                _host.SaveConfiguration();
            }

            SliderSetting("目标票数", "做到工票达到这个数（上限 4000）。", "##routeTarget",
                () => _configuration.CollectableTargetScrips, v => _configuration.CollectableTargetScrips = v, 100, ScripIds.Cap, "%d");

            width = LuminLayout.FormRow("交易员", SettingsLabelWidth, "去哪个收藏品交易员上交。");
            ImGui.SetNextItemWidth(MathF.Min(width, LuminTheme.S(260)));
            var appraisers = hub?.Catalogs.Appraisers ?? [];
            var current = appraisers.FirstOrDefault(npc => npc.TerritoryId == _configuration.CollectableAppraiserTerritory);
            if (ImGui.BeginCombo("##routeAppraiser", current?.TerritoryName ?? (_configuration.CollectableAppraiserTerritory == 820 ? "游末邦" : "九号解决方案")))
            {
                foreach (var npc in appraisers)
                {
                    if (ImGui.Selectable($"{npc.TerritoryName}##appr{npc.TerritoryId}", npc.TerritoryId == _configuration.CollectableAppraiserTerritory))
                    {
                        _configuration.CollectableAppraiserTerritory = npc.TerritoryId;
                        _host.SaveConfiguration();
                    }
                }

                ImGui.EndCombo();
            }

            width = LuminLayout.FormRow("交完换", SettingsLabelWidth, "交完用工票自动换这个（尽量多换）；不选就留着工票。");
            ImGui.SetNextItemWidth(MathF.Min(width, LuminTheme.S(360)));
            var offers = hub?.Catalogs.Exchanges.ForCurrency(_configuration.CollectableScripId).ToArray() ?? [];
            var chosen = offers.FirstOrDefault(offer => offer.ItemId == _configuration.CollectableExchangeItemId);
            if (ImGui.BeginCombo("##routeExchange", chosen is null ? "不换" : $"{chosen.ItemName}（{chosen.UnitCost}）"))
            {
                if (ImGui.Selectable("不换", chosen is null))
                {
                    _configuration.CollectableExchangeItemId = 0;
                    _host.SaveConfiguration();
                }

                foreach (var offer in offers)
                {
                    if (ImGui.Selectable($"{offer.ItemName}（{offer.UnitCost}）##ex{offer.ItemId}", offer.ItemId == _configuration.CollectableExchangeItemId))
                    {
                        _configuration.CollectableExchangeItemId = offer.ItemId;
                        _host.SaveConfiguration();
                    }
                }

                ImGui.EndCombo();
            }
        }

        if (hub is not null && hub.CatalogsReady)
        {
            var (plan, reason) = CollectableRoutePlanner.Plan(
                hub.Catalogs.Collectables,
                _configuration.CollectableJobId,
                _host.CurrentClassJobId == _configuration.CollectableJobId ? _gameStateProvider.GetState().CurrentLevel : 100,
                _configuration.CollectableScripId,
                hub.Balance(_configuration.CollectableScripId),
                _configuration.CollectableTargetScrips);
            LuminLayout.Gap(LuminTheme.SpaceXs);
            LuminWidgets.TextWrapped(LuminTheme.TextSecondary, plan?.Summary ?? reason);
        }

        var request = new ProgressionHub.CollectableRouteRequest(
            _configuration.CollectableJobId,
            _configuration.CollectableScripId,
            _configuration.CollectableTargetScrips,
            _configuration.CollectableAppraiserTerritory,
            _configuration.CollectableExchangeItemId);
        LuminLayout.Gap(LuminTheme.SpaceS);
        if (LuminButtons.Button("route-start", "开始收藏品路线", FontAwesomeIcon.Play, LuminButtonKind.Primary, enabled: !running && hub is not null))
            TryStartProgression("收藏品路线", (h, ct) => h.RunCollectableRouteAsync(request, ct));
        ImGui.SameLine(0, LuminTheme.S(8));
        if (LuminButtons.Button("route-handin", "只上交", FontAwesomeIcon.Upload, LuminButtonKind.Secondary, enabled: !running && hub is not null,
                tooltip: "不制作/采集，只把背包里这个职业的收藏品交掉。"))
        {
            TryStartProgression("上交收藏品", async (h, ct) =>
            {
                var count = await h.HandInCollectablesAsync(await h.CatalogsAsync().ConfigureAwait(false), request.JobId, request.AppraiserTerritory, ct)
                    .ConfigureAwait(false);
                await h.RefreshBalancesAsync(ct).ConfigureAwait(false);
                return $"上交了 {count} 个收藏品。";
            });
        }

        ImGui.SameLine(0, LuminTheme.S(8));
        DrawProgressionRunBar("route", "收藏品路线", "上交收藏品", "读取点数");
    }

    private void DrawExchangeCard(bool running, ProgressionHub? hub)
    {
        using var card = LuminLayout.Card("scrip-exchange");
        LuminLayout.CardTitle("点数兑换", FontAwesomeIcon.ExchangeAlt, "用工票 / 神典石找 NPC 换东西（通过 Omni Toolbox 的 NPC 商店）");
        LuminLayout.Gap(LuminTheme.SpaceXs);
        if (hub is null || !hub.CatalogsReady)
        {
            LuminWidgets.Caption(hub is null ? "票据功能没有加载（看诊断页的日志）。" : hub.CatalogError ?? "正在读取兑换数据…");
            return;
        }

        var catalog = hub.Catalogs.Exchanges;
        var width = LuminLayout.FormRow("用", SettingsLabelWidth);
        ImGui.SetNextItemWidth(MathF.Min(width, LuminTheme.S(260)));
        var currencies = catalog.Currencies.Select(id => (id, catalog.ForCurrency(id).First().CostName)).ToArray();
        if (JobCombo("##exCurrency", _exchangeCurrency, currencies, out var currency))
            _exchangeCurrency = currency;
        ImGui.SameLine(0, LuminTheme.S(8));
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(LuminTheme.TextMuted, $"现有 {hub.Balance(_exchangeCurrency)}");

        width = LuminLayout.FormRow("搜索", SettingsLabelWidth);
        ImGui.SetNextItemWidth(MathF.Min(width, LuminTheme.S(260)));
        ImGui.InputText("##exSearch", ref _exchangeSearch, 64);
        width = LuminLayout.FormRow("数量", SettingsLabelWidth, "0 = 能换多少换多少。");
        ImGui.SetNextItemWidth(MathF.Min(width, LuminTheme.S(160)));
        ImGui.InputInt("##exQty", ref _exchangeQuantity);
        _exchangeQuantity = Math.Clamp(_exchangeQuantity, 0, 999);

        var offers = catalog.Search(_exchangeCurrency, _exchangeSearch).Take(200).ToArray();
        LuminLayout.Gap(LuminTheme.SpaceXs);
        if (offers.Length == 0)
        {
            LuminWidgets.Caption("没有匹配的兑换。");
            return;
        }

        if (!LuminTable.Begin("ex-table", [LuminColumn.Fill("物品", 3f), LuminColumn.Fill("商店", 3f), LuminColumn.Fixed("价格", 70, true), LuminColumn.Fixed("", 80)], LuminTheme.S(280)))
            return;
        var balance = hub.Balance(_exchangeCurrency);
        foreach (var offer in offers)
        {
            LuminTable.PlainRow();
            ImGui.TableNextColumn();
            ImGui.TextColored(LuminTheme.TextPrimary, offer.ReceiveCount > 1 ? $"{offer.ItemName} ×{offer.ReceiveCount}" : offer.ItemName);
            ImGui.TableNextColumn();
            LuminWidgets.TextEllipsis(LuminTheme.TextSecondary, offer.ShopName);
            ImGui.TableNextColumn();
            ImGui.TextColored(offer.UnitCost <= balance ? LuminTheme.TextSecondary : LuminTheme.TextMuted, offer.UnitCost.ToString());
            ImGui.TableNextColumn();
            using (LuminScope.Id((int)(offer.ShopId ^ offer.ItemId)))
            {
                var check = ExchangePlanner.Check(offer, _exchangeQuantity, balance);
                if (LuminButtons.Button("ex-buy", "兑换", null, LuminButtonKind.Secondary, height: LuminTheme.SmallButtonHeight,
                        enabled: !running && check.Ok, tooltip: check.Message, disabledReason: running ? "已有任务在运行。" : check.Message))
                {
                    var quantity = _exchangeQuantity;
                    TryStartProgression("点数兑换", (h, ct) => h.ExchangeAsync(offer, quantity, ct));
                }
            }
        }

        LuminTable.End();
        LuminLayout.Gap(LuminTheme.SpaceXs);
        DrawProgressionRunBar("ex", "点数兑换");
    }
}
