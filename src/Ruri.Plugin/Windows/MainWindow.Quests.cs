using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Ruri.Core.Leveling;
using Ruri.Core.Models;
using Ruri.Core.Progression;
using Ruri.Core.Quests;
using Ruri.Ui.Host;
using Ruri.Ui.Lumin;
using Ruri.Ui.Policy;

namespace Ruri.Windows;

// 任务 page: ruri's quest engine (search, run list, accepted quests, settings).
public sealed partial class MainWindow
{
    private const string QuestOperation = "任务";
    private const int QuestSearchLimit = 40;
    private const int QuestTableRows = 8;
    private const float QuestRowHeight = 36f;

    /// <summary>Game state on the page is read again after this long (and after every run and search).</summary>
    private const long QuestRefreshMs = 10_000;

    private static readonly LuminColumn[] QuestListColumns =
    [
        LuminColumn.Fixed("顺序", 36, alignRight: true),
        LuminColumn.Fill("任务", 1.2f),
        LuminColumn.Fill("结果", 1.6f),
        LuminColumn.Fixed("##questListActions", 104),
    ];

    private static readonly LuminColumn[] QuestSearchColumns =
    [
        LuminColumn.Fill("任务", 1.3f),
        LuminColumn.Fixed("等级", 36, alignRight: true),
        LuminColumn.Fill("职业", 0.8f),
        LuminColumn.Fill("状态", 1.3f),
        LuminColumn.Fixed("##questSearchActions", 150),
    ];

    private static readonly LuminColumn[] QuestJournalColumns =
    [
        LuminColumn.Fill("任务", 1.5f),
        LuminColumn.Fixed("等级", 36, alignRight: true),
        LuminColumn.Fixed("进度", 80),
        LuminColumn.Fixed("##questJournalActions", 170),
    ];

    private static readonly (uint Id, string Name)[] QuestCombatJobs = [(0, "自动（等级最高的）"), .. LevelingJobs.All];

    private static readonly (uint Id, string Name)[] QuestCraftingJobs =
        [(0, "自动（等级最高的）"), .. JobNames.Crafters.Select(static id => (id, JobNames.Name(id)))];

    private static readonly (uint Id, string Name)[] QuestGatheringJobs =
        [(0, "自动（等级最高的）"), .. JobNames.LandGatherers.Select(static id => (id, JobNames.Name(id)))];

    private static readonly (uint Id, string Name)[] QuestSoloDutyPlugins =
    [
        ((uint)QuestSoloDutyPlugin.Automatic, "自动"),
        ((uint)QuestSoloDutyPlugin.MasterPlayer, "MasterPlayer"),
        ((uint)QuestSoloDutyPlugin.BossMod, "BossMod"),
        ((uint)QuestSoloDutyPlugin.None, "自己打"),
    ];

    private static readonly (uint Id, string Name)[] QuestCombatPlugins =
    [
        ((uint)QuestCombatPlugin.Automatic, "自动（能用的第一个）"),
        ((uint)QuestCombatPlugin.PromeRotation, "PromeRotation"),
        ((uint)QuestCombatPlugin.RotationSolver, "RotationSolver"),
        ((uint)QuestCombatPlugin.BossMod, "BossMod"),
        ((uint)QuestCombatPlugin.Wrath, "Wrath"),
        ((uint)QuestCombatPlugin.AEAssist, "AEAssist"),
        ((uint)QuestCombatPlugin.None, "不用，我自己打"),
    ];

    private static readonly (uint Id, string Name)[] QuestCompanies =
        QuestGrandCompany.Names.Select(static (name, id) => ((uint)id, name)).ToArray();

    private DebouncedSearch<QuestListing>? _questSearch;
    private string _questQuery = string.Empty;
    private string _questMessage = string.Empty;
    private string _questAddMessage = string.Empty;
    private int _questListVersion;
    private bool _questPlanning;
    private bool _questWasRunning;

    private volatile IReadOnlyDictionary<uint, QuestCondition> _questConditions = new Dictionary<uint, QuestCondition>();
    private volatile IReadOnlyList<(QuestListing Quest, byte Sequence)>? _questJournal;
    private volatile string? _questReadError;
    private Task? _questConditionRead;
    private Task? _questJournalRead;
    private long _questConditionsDue;
    private long _questJournalDue;

    private void DrawQuestsPage()
    {
        if (_host.Quests is not { } board)
        {
            LuminWidgets.EmptyState("任务功能没有加载", "看诊断页的日志。", FontAwesomeIcon.MapSigns);
            return;
        }

        var running = _host.IsOperationRunning;
        var index = board.Index;
        PollQuestReads(board, index, running);
        DrawQuestRunCard(board, index, running);
        LuminLayout.Gap(LuminTheme.SpaceS);
        DrawQuestSearchCard(board, index);
        LuminLayout.Gap(LuminTheme.SpaceS);
        DrawQuestJournalCard(board, index, running);
        LuminLayout.Gap(LuminTheme.SpaceS);
        DrawQuestSettingsCard(running);
    }

    // ===================== reads (all off the UI thread) =====================

    private void PollQuestReads(IQuestBoard board, QuestSearchIndex? index, bool running)
    {
        if (index is null)
            return;
        _questSearch ??= new DebouncedSearch<QuestListing>(index.Search, QuestSearchLimit);
        var now = Environment.TickCount64;
        if (_questSearch.Poll(DateTimeOffset.UtcNow) || (_questWasRunning && !running))
            _questConditionsDue = 0;
        if (_questWasRunning && !running)
            _questJournalDue = 0;
        _questWasRunning = running;

        var shown = _questSearch.Results;
        if (shown.Count > 0 && now >= _questConditionsDue && _questConditionRead is not { IsCompleted: false })
        {
            _questConditionsDue = now + QuestRefreshMs;
            var ids = shown.Select(static quest => quest.QuestId).ToArray();
            _questConditionRead = Task.Run(async () =>
            {
                try
                {
                    _questConditions = await board.ReadConditionsAsync(ids, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "Quest state read failed");
                }
            });
        }

        if (now >= _questJournalDue && _questJournalRead is not { IsCompleted: false })
        {
            _questJournalDue = now + QuestRefreshMs;
            _questJournalRead = Task.Run(async () =>
            {
                try
                {
                    _questJournal = await board.ReadJournalAsync(CancellationToken.None).ConfigureAwait(false);
                    _questReadError = null;
                }
                catch (Exception ex)
                {
                    _questReadError = $"读取任务日志失败：{ex.Message}";
                }
            });
        }

        // The list is kept over restarts.
        var version = board.RunList.Version;
        if (version == _questListVersion)
            return;
        _questListVersion = version;
        var open = board.RunList.Unfinished;
        if (open.SequenceEqual(_configuration.QuestListIds))
            return;
        _configuration.QuestListIds = [.. open];
        _host.SaveConfiguration();
    }

    private static void QuestLoading(IQuestBoard board)
    {
        if (board.IndexError is { } error)
            LuminWidgets.TextWrapped(LuminTheme.TextSecondary, error);
        else
            LuminFeedback.Loading("正在读取任务数据…");
    }

    // ===================== run list =====================

    private void DrawQuestRunCard(IQuestBoard board, QuestSearchIndex? index, bool running)
    {
        using var card = LuminLayout.Card("quest-list");
        LuminLayout.CardTitle("要做的任务", FontAwesomeIcon.ListOl, "从上到下一个一个做");
        LuminLayout.Gap(LuminTheme.SpaceXs);
        var entries = board.RunList.Entries;
        var mine = running && _host.ActiveOperationName == QuestOperation;
        var open = entries.Count(static entry => entry.State != QuestRunState.Done);
        if (mine)
        {
            if (LuminButtons.Button("quest-stop", "停止", FontAwesomeIcon.Stop, LuminButtonKind.Warning))
                _host.CancelActiveOperation();
        }
        else if (LuminButtons.Button("quest-start", $"开始（{open}）", FontAwesomeIcon.Play, LuminButtonKind.Primary,
                     enabled: !running && open > 0, disabledReason: running ? "已有任务在运行。" : "先在下面找到任务加进来。"))
        {
            StartQuests(board, null);
        }

        ImGui.SameLine(0, LuminTheme.S(8));
        if (LuminButtons.Button("quest-list-done", "去掉做完的", FontAwesomeIcon.Check, LuminButtonKind.Secondary,
                enabled: entries.Any(static entry => entry.State == QuestRunState.Done)))
            board.RunList.RemoveDone();
        ImGui.SameLine(0, LuminTheme.S(8));
        if (LuminButtons.Button("quest-list-clear", "清空", FontAwesomeIcon.Trash, LuminButtonKind.Secondary, enabled: entries.Count > 0))
            board.RunList.Clear();

        DrawQuestProgress(board, mine);
        if (entries.Count == 0)
        {
            if (index is null)
                QuestLoading(board);
            else
                LuminWidgets.Caption("还没有任务。在下面按名字或编号找到任务，点「加入」；「连同前置」会把没做的前置任务一起排在前面。");
            return;
        }

        LuminLayout.Gap(LuminTheme.SpaceXs);
        if (!LuminTable.Begin("##questRunList", QuestListColumns, QuestTableHeight(entries.Count)))
            return;
        for (var i = 0; i < entries.Count; i++)
            DrawQuestRunRow(board, entries[i], i, entries.Count);
        LuminTable.End();
    }

    /// <summary>Long tables scroll by themselves; short ones are as high as their rows.</summary>
    private static float QuestTableHeight(int rows)
        => rows <= QuestTableRows ? 0f : LuminTheme.S(QuestRowHeight + 5) * QuestTableRows + ImGui.GetTextLineHeight() + LuminTheme.S(12);

    private void DrawQuestProgress(IQuestBoard board, bool mine)
    {
        if (board.Progress is { } at)
        {
            LuminLayout.Gap(LuminTheme.SpaceXs);
            LuminLayout.KeyValue("正在做", at.Name);
            LuminLayout.KeyValue("做到", $"第 {at.Sequence} 步，第 {at.Step}/{at.StepCount} 项：{at.Work}");
        }

        var message = mine ? board.LastMessage : _questMessage;
        if (message.Length > 0)
            LuminLayout.KeyValue(mine ? "消息" : "上次", message, LuminTheme.TextSecondary);
    }

    private static void DrawQuestRunRow(IQuestBoard board, QuestRunEntry entry, int at, int count)
    {
        LuminTable.PlainRow(LuminTheme.S(QuestRowHeight));
        ImGui.PushID((int)entry.QuestId);
        ImGui.TableNextColumn();
        ImGui.AlignTextToFramePadding();
        LuminTable.NumberCell($"{at + 1}", LuminTheme.TextMuted);
        ImGui.TableNextColumn();
        ImGui.AlignTextToFramePadding();
        LuminWidgets.TextEllipsis(LuminTheme.TextPrimary, entry.Name);
        ImGui.TableNextColumn();
        ImGui.AlignTextToFramePadding();
        LuminWidgets.TextEllipsis(LuminPalette.Tone(entry.State switch
        {
            QuestRunState.Running => LuminTone.Info,
            QuestRunState.Done => LuminTone.Good,
            QuestRunState.NeedsPlayer => LuminTone.Warn,
            QuestRunState.Failed => LuminTone.Bad,
            _ => LuminTone.Neutral,
        }), entry.Result);
        ImGui.TableNextColumn();
        var free = entry.State != QuestRunState.Running;
        if (LuminButtons.IconButton("up", FontAwesomeIcon.ArrowUp, "往前", enabled: free && at > 0, size: LuminTheme.SmallButtonHeight))
            board.RunList.Move(entry.QuestId, -1);
        ImGui.SameLine(0, LuminTheme.S(4));
        if (LuminButtons.IconButton("down", FontAwesomeIcon.ArrowDown, "往后", enabled: free && at < count - 1, size: LuminTheme.SmallButtonHeight))
            board.RunList.Move(entry.QuestId, 1);
        ImGui.SameLine(0, LuminTheme.S(4));
        if (LuminButtons.IconButton("remove", FontAwesomeIcon.Times, "去掉", enabled: free, size: LuminTheme.SmallButtonHeight))
            board.RunList.Remove(entry.QuestId);
        ImGui.PopID();
    }

    /// <param name="only">Run this quest of the list and nothing else.</param>
    private void StartQuests(IQuestBoard board, uint? only)
    {
        var started = _host.TryStartOperation(QuestOperation, OffUiThread(async cancellationToken =>
        {
            try
            {
                var result = await board.RunAsync(cancellationToken, only).ConfigureAwait(false);
                _uiThreadQueue.Enqueue(() =>
                {
                    _questMessage = result;
                    LuminShell.ToastShow(result, LuminShell.ToastKind.Info);
                });
            }
            catch (OperationCanceledException)
            {
                _uiThreadQueue.Enqueue(() => _questMessage = "已停止。");
            }
            catch (Exception ex)
            {
                _uiThreadQueue.Enqueue(() =>
                {
                    _questMessage = $"做任务出错：{ex.Message}";
                    LuminShell.ToastShow(_questMessage, LuminShell.ToastKind.Error);
                });
            }
        }));
        _questMessage = started ? string.Empty : $"无法启动：{_host.ActiveOperationName ?? "插件正在关闭"}。";
    }

    // ===================== search =====================

    private void DrawQuestSearchCard(IQuestBoard board, QuestSearchIndex? index)
    {
        using var card = LuminLayout.Card("quest-search");
        LuminLayout.CardTitle("找任务", FontAwesomeIcon.Search, index is null ? null : $"ruri 会做的任务：{index.Count} 个");
        LuminLayout.Gap(LuminTheme.SpaceXs);
        if (index is null || _questSearch is not { } search)
        {
            QuestLoading(board);
            return;
        }

        if (LuminWidgets.SearchField("##questSearch", "任务名或编号", ref _questQuery).Changed)
        {
            search.Request(_questQuery, DateTimeOffset.UtcNow);
            _questAddMessage = string.Empty;
        }

        if (_questPlanning)
            LuminFeedback.Loading("正在算前置任务…");
        else if (_questAddMessage.Length > 0)
            LuminWidgets.TextWrapped(LuminTheme.TextSecondary, _questAddMessage);
        if (search.Results.Count == 0)
        {
            if (_questQuery.Trim().Length > 0)
                LuminWidgets.Caption(search.IsSearching ? "正在找…" : search.Error ?? "没找到。可能名字不对，或者 ruri 没有这个任务的路径。");
            return;
        }

        LuminLayout.Gap(LuminTheme.SpaceXs);
        if (LuminTable.Begin("##questResults", QuestSearchColumns, QuestTableHeight(search.Results.Count)))
        {
            foreach (var quest in search.Results)
                DrawQuestResultRow(board, index, quest);
            LuminTable.End();
        }

        if (search.Results.Count == QuestSearchLimit)
            LuminWidgets.Caption($"只列出前 {QuestSearchLimit} 个，多打几个字再找。");
    }

    private void DrawQuestResultRow(IQuestBoard board, QuestSearchIndex index, QuestListing quest)
    {
        var condition = _questConditions.GetValueOrDefault(quest.QuestId);
        LuminTable.PlainRow(LuminTheme.S(QuestRowHeight));
        ImGui.PushID((int)quest.QuestId);
        ImGui.TableNextColumn();
        QuestNameCell(quest);
        ImGui.TableNextColumn();
        ImGui.AlignTextToFramePadding();
        LuminTable.NumberCell(quest.Level.ToString());
        ImGui.TableNextColumn();
        ImGui.AlignTextToFramePadding();
        LuminWidgets.TextEllipsis(LuminTheme.TextSecondary, quest.Jobs);
        ImGui.TableNextColumn();
        DrawQuestCondition(condition);
        ImGui.TableNextColumn();
        if (LuminButtons.Button("add", "加入", height: LuminTheme.SmallButtonHeight))
            board.RunList.Add(quest.QuestId, quest.Name);
        ImGui.SameLine(0, LuminTheme.S(6));
        if (LuminButtons.Button("chain", "连同前置", height: LuminTheme.SmallButtonHeight, enabled: !_questPlanning,
                tooltip: "把没做的前置任务也加进来，排在它前面。"))
            AddQuestChain(board, index, quest);
        ImGui.PopID();
    }

    private static void QuestNameCell(QuestListing quest)
    {
        ImGui.AlignTextToFramePadding();
        LuminWidgets.TextEllipsis(LuminTheme.TextPrimary, quest.Name);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip($"{quest.Name}\n编号 {quest.ShortId}{(quest.Genre.Length > 0 ? $"\n{quest.Genre}" : string.Empty)}");
    }

    private static void DrawQuestCondition(QuestCondition? condition)
    {
        if (condition is null)
        {
            ImGui.AlignTextToFramePadding();
            LuminWidgets.TextEllipsis(LuminTheme.TextMuted, "正在读…");
            return;
        }

        // For the other states the reason only says the state again.
        var reason = condition.State is QuestPlayState.Blocked or QuestPlayState.Unknown ? condition.Reason : null;
        LuminFeedback.Chip(condition.Label, condition.State switch
        {
            QuestPlayState.Accepted => LuminTone.Info,
            QuestPlayState.Available => LuminTone.Good,
            QuestPlayState.Blocked => LuminTone.Warn,
            _ => LuminTone.Neutral,
        }, tooltip: reason, alignToFrame: true);
        if (string.IsNullOrEmpty(reason))
            return;
        ImGui.SameLine(0, LuminTheme.S(6));
        ImGui.AlignTextToFramePadding();
        LuminWidgets.TextEllipsis(LuminTheme.TextSecondary, reason);
    }

    private void AddQuestChain(IQuestBoard board, QuestSearchIndex index, QuestListing quest)
    {
        _questPlanning = true;
        _questAddMessage = string.Empty;
        _ = Task.Run(async () =>
        {
            string message;
            try
            {
                var plan = await board.PlanChainAsync(quest.QuestId, CancellationToken.None).ConfigureAwait(false);
                message = AddPlannedQuests(board, index, quest, plan);
            }
            catch (Exception ex)
            {
                message = $"算「{quest.Name}」的前置任务失败：{ex.Message}";
            }

            _uiThreadQueue.Enqueue(() =>
            {
                _questPlanning = false;
                _questAddMessage = message;
            });
        });
    }

    private static string AddPlannedQuests(IQuestBoard board, QuestSearchIndex index, QuestListing quest, QuestChainPlan plan)
    {
        if (plan.Blocker is { } blocker)
            return $"「{quest.Name}」没有加入：{blocker}";
        if (plan.Quests.Count == 0)
            return $"「{quest.Name}」已经完成了。";
        var chain = plan.Quests.Select(step => (step.QuestId, Name: index.Get(step.QuestId)?.Name ?? step.Name)).ToArray();
        board.RunList.Add(chain);
        var unknown = chain.Where(step => index.Get(step.QuestId) is null).Select(static step => $"「{step.Name}」").ToArray();
        var added = chain.Length == 1 ? $"「{quest.Name}」没有要先做的任务，已加入。" : $"「{quest.Name}」和 {chain.Length - 1} 个前置任务已加入。";
        return unknown.Length == 0 ? added : $"{added}其中 {unknown.Length} 个 ruri 没有路径，要自己做：{string.Join("、", unknown.Take(5))}";
    }

    // ===================== journal =====================

    private void DrawQuestJournalCard(IQuestBoard board, QuestSearchIndex? index, bool running)
    {
        using var card = LuminLayout.Card("quest-journal");
        LuminLayout.CardTitle("当前日志里的任务", FontAwesomeIcon.Book, "已经接了、ruri 会做的");
        LuminLayout.Gap(LuminTheme.SpaceXs);
        if (_questReadError is { } error)
            LuminWidgets.TextWrapped(LuminTheme.TextSecondary, error);
        if (index is null)
        {
            QuestLoading(board);
            return;
        }

        if (_questJournal is not { } journal)
        {
            if (_questReadError is null)
                LuminFeedback.Loading("正在读取任务日志…");
            return;
        }

        if (journal.Count == 0)
        {
            LuminWidgets.Caption("日志里没有 ruri 会做的任务。");
            return;
        }

        if (LuminButtons.Button("quest-journal-all", $"全部加入（{journal.Count}）", FontAwesomeIcon.Plus, height: LuminTheme.SmallButtonHeight))
            board.RunList.Add(journal.Select(static entry => (entry.Quest.QuestId, entry.Quest.Name)).ToArray());
        LuminLayout.Gap(LuminTheme.SpaceXs);
        if (!LuminTable.Begin("##questJournal", QuestJournalColumns))
            return;
        foreach (var (quest, sequence) in journal)
        {
            LuminTable.PlainRow(LuminTheme.S(QuestRowHeight));
            ImGui.PushID((int)quest.QuestId);
            ImGui.TableNextColumn();
            QuestNameCell(quest);
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            LuminTable.NumberCell(quest.Level.ToString());
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            LuminWidgets.TextEllipsis(LuminTheme.TextSecondary, sequence == byte.MaxValue ? "可以交了" : $"第 {sequence} 步");
            ImGui.TableNextColumn();
            if (LuminButtons.Button("finish", "做完", FontAwesomeIcon.Play, height: LuminTheme.SmallButtonHeight, enabled: !running,
                    disabledReason: "已有任务在运行。"))
            {
                board.RunList.AddFirst(quest.QuestId, quest.Name);
                StartQuests(board, quest.QuestId);
            }

            ImGui.SameLine(0, LuminTheme.S(6));
            if (LuminButtons.Button("add", "加入", height: LuminTheme.SmallButtonHeight))
                board.RunList.Add(quest.QuestId, quest.Name);
            ImGui.PopID();
        }

        LuminTable.End();
    }

    // ===================== settings =====================

    private void DrawQuestSettingsCard(bool running)
    {
        using var card = LuminLayout.Card("quest-settings");
        LuminLayout.CardTitle("设置", FontAwesomeIcon.Cog, "别的功能用到任务引擎时也按这里的来");
        LuminLayout.Gap(LuminTheme.SpaceXs);
        using var disabled = LuminScope.Disabled(running);
        QuestChoice("战斗插件", "任务里的战斗由哪个插件出手；选了的插件没装或没有当前职业的循环时，会停下来等你打。", "##questFight",
            QuestCombatPlugins, (uint)_configuration.QuestCombatPlugin, v => _configuration.QuestCombatPlugin = (QuestCombatPlugin)v);
        QuestChoice("单人副本", "任务里的单人副本由谁来打。自动：MasterPlayer 有这个副本的模块就用它，否则用 BossMod；都不行就停下来等你打。", "##questSolo",
            QuestSoloDutyPlugins, (uint)_configuration.QuestSoloDutyPlugin, v => _configuration.QuestSoloDutyPlugin = (QuestSoloDutyPlugin)v);
        QuestChoice("战斗职业", "任务没有规定职业时用哪个战斗职业。", "##questCombat",
            QuestCombatJobs, _configuration.QuestCombatJob, v => _configuration.QuestCombatJob = v);
        QuestChoice("制作职业", "任务没有规定职业时用哪个制作职业。", "##questCraft",
            QuestCraftingJobs, _configuration.QuestCraftingJob, v => _configuration.QuestCraftingJob = v);
        QuestChoice("采集职业", "任务没有规定职业时用哪个采集职业。", "##questGather",
            QuestGatheringJobs, _configuration.QuestGatheringJob, v => _configuration.QuestGatheringJob = v);
        QuestChoice("大国防联军", "「连同前置」遇到加入大国防联军的主线任务时加入哪一个。", "##questCompany",
            QuestCompanies, _configuration.QuestGrandCompany, v => _configuration.QuestGrandCompany = (byte)v);
        SwitchSetting("跳过过场动画", "关掉的话，遇到过场动画会停下来等你看完。",
            () => _configuration.QuestSkipCutscenes, v => _configuration.QuestSkipCutscenes = v);
        SwitchSetting("从不飞行", "赶路只走地面。",
            () => _configuration.QuestNeverFly, v => _configuration.QuestNeverFly = v);
        SwitchSetting("一个没做成也继续", "关掉的话，有任务失败或要你来时就停下。",
            () => _configuration.QuestListGoOn, v => _configuration.QuestListGoOn = v);
    }

    private void QuestChoice(string label, string help, string id, IReadOnlyList<(uint Id, string Name)> choices, uint value, Action<uint> set)
    {
        var width = LuminLayout.FormRow(label, SettingsLabelWidth, help);
        ImGui.SetNextItemWidth(MathF.Min(width, LuminTheme.S(260)));
        if (!JobCombo(id, value, choices, out var selected))
            return;
        set(selected);
        _host.SaveConfiguration();
    }
}
