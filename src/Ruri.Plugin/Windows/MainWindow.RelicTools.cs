using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Ruri.Core.Progression;
using Ruri.Core.Quests;
using Ruri.Core.Relic;
using Ruri.ProgressionRuns;
using Ruri.Ui.Lumin;

namespace Ruri.Windows;

// 古武 (莫雯卓越 / 天钢 / 辉煌) and 友好部族日常 cards, shown under the cosmic tools on the 肝武 page.
public sealed partial class MainWindow
{
    private static readonly string[] RelicLineNames = ["莫雯卓越工具", "天钢工具", "辉煌工具"];
    private static readonly string[] RelicLineLabels = ["莫雯卓越工具", "天钢工具（测试）", "辉煌工具（测试）"];

    private IReadOnlyList<ProgressionHub.RelicJobView>? _relicToolViews;
    private RelicLine _relicToolViewsLine;
    private Task? _relicToolRead;
    private ProgressionHub.AlliedSocietyOverview? _alliedOverview;
    private Task? _alliedRead;
    private string? _relicToolError;

    private void DrawRelicToolsAndSocieties()
    {
        LuminLayout.Gap(LuminTheme.SpaceS);
        DrawRelicToolsCard();
        LuminLayout.Gap(LuminTheme.SpaceS);
        DrawAlliedSocietyCard();
        LuminLayout.Gap(LuminTheme.SpaceS);
        DrawFirmamentCard();
    }

    private void DrawRelicToolsCard()
    {
        var running = _host.IsOperationRunning;
        var hub = _host.Progression;
        using var card = LuminLayout.Card("relic-tools");
        LuminLayout.CardTitle("古武", FontAwesomeIcon.Tools, "生产采集古武：按背包里的工具判断阶段，做收藏品换部件，再交升级任务");
        LuminLayout.Gap(LuminTheme.SpaceXs);
        var line = Math.Clamp(_configuration.RelicToolLine, 0, RelicLineNames.Length - 1);
        ImGui.SetNextItemWidth(LuminTheme.S(160));
        using (LuminScope.Disabled(running))
        {
            if (ImGui.Combo("##relic-line", ref line, RelicLineLabels, RelicLineLabels.Length))
            {
                _configuration.RelicToolLine = line;
                _host.SaveConfiguration();
                _relicToolViews = null;
            }
        }

        ImGui.SameLine(0, LuminTheme.S(8));
        var buy = _configuration.RelicToolBuyMaterials;
        if (ImGui.Checkbox("自动用工票兑换材料", ref buy))
        {
            _configuration.RelicToolBuyMaterials = buy;
            _host.SaveConfiguration();
        }

        ImGui.SameLine(0, LuminTheme.S(8));
        var books = _configuration.AutoBuyRecipeBooks;
        if (ImGui.Checkbox("自动换秘籍（测试）", ref books))
        {
            _configuration.AutoBuyRecipeBooks = books;
            _host.SaveConfiguration();
        }

        var relicLine = (RelicLine)line;
        if (hub is not null && (_relicToolViews is null || _relicToolViewsLine != relicLine) && _relicToolRead is not { IsCompleted: false })
            RefreshRelicTools(hub, relicLine);
        ImGui.SameLine(0, LuminTheme.S(8));
        if (LuminButtons.Button("relic-tools-refresh", "刷新", FontAwesomeIcon.Sync, LuminButtonKind.Secondary, enabled: hub is not null && _relicToolRead is not { IsCompleted: false }))
            RefreshRelicTools(hub!, relicLine);

        if (_relicToolError is { } error)
            LuminWidgets.TextWrapped(LuminTheme.TextSecondary, error);
        var views = _relicToolViewsLine == relicLine ? _relicToolViews : null;
        if (views is null)
        {
            LuminWidgets.Caption(hub is null ? "功能没有加载（看诊断页的日志）。" : "正在读取…");
            return;
        }

        LuminLayout.Gap(LuminTheme.SpaceXs);
        if (views.Any(static v => v.NeedsUnlock))
        {
            if (LuminButtons.Button("relic-tools-unlock", "先做前置任务", FontAwesomeIcon.Unlock, LuminButtonKind.Primary, enabled: !running))
                StartRelicWork(relicLine, (h, ct) => h.UnlockRelicAsync(relicLine, ct));
            return;
        }

        var runnable = views.Where(static v => v.Runnable).Select(static v => v.JobId).ToArray();
        if (LuminButtons.Button("relic-tools-all", $"能做的职业全部做到满（{runnable.Length}）", FontAwesomeIcon.Play, LuminButtonKind.Primary,
                enabled: !running && runnable.Length > 0))
            StartRelicTools(relicLine, runnable, toTheEnd: true);

        var flags = ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingStretchProp;
        if (!ImGui.BeginTable("relic-tools-table", 5, flags))
            return;
        ImGui.TableSetupColumn("职业", ImGuiTableColumnFlags.WidthFixed, LuminTheme.S(72));
        ImGui.TableSetupColumn("当前", ImGuiTableColumnFlags.WidthFixed, LuminTheme.S(130));
        ImGui.TableSetupColumn("下一阶", ImGuiTableColumnFlags.WidthFixed, LuminTheme.S(130));
        ImGui.TableSetupColumn("还需要", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("操作", ImGuiTableColumnFlags.WidthFixed, LuminTheme.S(130));
        ImGui.TableHeadersRow();
        foreach (var view in views)
        {
            ImGui.TableNextRow();
            ImGui.PushID((int)view.JobId);
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(JobNames.Name(view.JobId));
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(view.Stage);
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(view.Next);
            ImGui.TableNextColumn();
            var needs = string.Join("，", view.Needs) + (view.ScripCost > 0 ? $"；约 {view.ScripCost} 紫票" : string.Empty);
            LuminWidgets.TextWrapped(LuminTheme.TextPrimary, needs.Length == 0 ? "—" : needs);
            if (view.Blocker is { } blocker)
                LuminWidgets.Caption(blocker);
            ImGui.TableNextColumn();
            using (LuminScope.Disabled(running || !view.Runnable))
            {
                if (view.ToolPrice is null && ImGui.SmallButton("下一阶"))
                    StartRelicTools(relicLine, [view.JobId], toTheEnd: false);
                if (view.ToolPrice is null)
                {
                    ImGui.SameLine();
                    if (ImGui.SmallButton("做到满"))
                        StartRelicTools(relicLine, [view.JobId], toTheEnd: true);
                }
            }

            if (view.ToolPrice is { } price)
            {
                using (LuminScope.Disabled(running))
                {
                    if (ImGui.SmallButton("买第一把"))
                        StartRelicWork(relicLine, (h, ct) => h.RunRelicStepAsync(relicLine, view.JobId, ProgressionHub.RelicStep.Tool, 1, ct));
                }

                LuminWidgets.Caption(price);
            }

            ImGui.PopID();
        }

        ImGui.EndTable();
    }

    private void RefreshRelicTools(ProgressionHub hub, RelicLine line)
    {
        _relicToolViewsLine = line;
        _relicToolRead = Task.Run(async () =>
        {
            try
            {
                _relicToolViews = await hub.ReadRelicToolsAsync(line, CancellationToken.None).ConfigureAwait(false);
                _relicToolError = null;
            }
            catch (Exception ex)
            {
                _relicToolError = $"读取失败：{ex.Message}";
                _relicToolViews = [];
            }
        });
    }

    private void StartRelicTools(RelicLine line, uint[] jobs, bool toTheEnd)
    {
        var request = new ProgressionHub.RelicToolRequest(line, jobs, toTheEnd, _configuration.RelicToolBuyMaterials);
        StartRelicWork(line, (h, ct) => h.RunRelicToolsAsync(request, ct));
    }

    private void StartRelicWork(RelicLine line, Func<ProgressionHub, CancellationToken, Task<string>> work)
        => TryStartProgression(RelicLineNames[(int)line], async (h, ct) =>
        {
            try
            {
                return await work(h, ct).ConfigureAwait(false);
            }
            finally
            {
                _relicToolViews = null;
            }
        });

    private void DrawAlliedSocietyCard()
    {
        var running = _host.IsOperationRunning;
        var hub = _host.Progression;
        using var card = LuminLayout.Card("allied-societies");
        LuminLayout.CardTitle("友好部族", FontAwesomeIcon.Handshake, "没解锁的部族会先做解锁/升级剧情；每天 12 个日常（每个部族最多 3 个），国服 0 点重置；自动做制作类和采矿/园艺类任务（带战斗的跳过）");
        LuminLayout.Gap(LuminTheme.SpaceXs);
        if (hub is not null && _alliedOverview is null && _alliedRead is not { IsCompleted: false })
            RefreshAllied(hub);
        if (LuminButtons.Button("allied-run", "做今天的日常", FontAwesomeIcon.Play, LuminButtonKind.Primary, enabled: !running && hub is not null))
        {
            var request = new ProgressionHub.AlliedSocietyRequest(_configuration.AlliedSocietyCrafter, _configuration.AlliedSocietyPriority.ToArray(),
                _configuration.AlliedSocietyExcluded.ToArray());
            TryStartProgression("友好部族日常", async (h, ct) =>
            {
                try
                {
                    return await h.RunAlliedSocietiesAsync(request, ct).ConfigureAwait(false);
                }
                finally
                {
                    _alliedOverview = null;
                }
            });
        }

        ImGui.SameLine(0, LuminTheme.S(8));
        if (LuminButtons.Button("allied-refresh", "刷新", FontAwesomeIcon.Sync, LuminButtonKind.Secondary, enabled: hub is not null && _alliedRead is not { IsCompleted: false }))
            RefreshAllied(hub!);
        ImGui.SameLine(0, LuminTheme.S(12));
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("默认制作职业");
        ImGui.SameLine();
        var crafter = (int)Math.Clamp(_configuration.AlliedSocietyCrafter, 8, 15) - 8;
        var names = JobNames.Crafters.Select(JobNames.Name).ToArray();
        ImGui.SetNextItemWidth(LuminTheme.S(100));
        using (LuminScope.Disabled(running))
        {
            if (ImGui.Combo("##allied-crafter", ref crafter, names, names.Length))
            {
                _configuration.AlliedSocietyCrafter = (uint)(crafter + 8);
                _host.SaveConfiguration();
            }
        }

        var overview = _alliedOverview;
        if (overview is null)
        {
            LuminWidgets.Caption(hub is null ? "功能没有加载（看诊断页的日志）。" : "正在读取…");
            return;
        }

        var reset = overview.NextReset.ToLocalTime();
        LuminWidgets.Caption($"今天还剩 {Math.Max(0, overview.Allowance)} 个；下次重置 {reset:MM-dd HH:mm}");
        var flags = ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingStretchProp;
        if (!ImGui.BeginTable("allied-table", 5, flags))
            return;
        ImGui.TableSetupColumn("跳过", ImGuiTableColumnFlags.WidthFixed, LuminTheme.S(36));
        ImGui.TableSetupColumn("部族", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("等级", ImGuiTableColumnFlags.WidthFixed, LuminTheme.S(56));
        ImGui.TableSetupColumn("好感", ImGuiTableColumnFlags.WidthFixed, LuminTheme.S(140));
        ImGui.TableSetupColumn("今天", ImGuiTableColumnFlags.WidthFixed, LuminTheme.S(44));
        ImGui.TableHeadersRow();
        foreach (var (society, state) in overview.Societies)
        {
            ImGui.TableNextRow();
            ImGui.PushID((int)society.TribeId);
            ImGui.TableNextColumn();
            var skip = _configuration.AlliedSocietyExcluded.Contains(society.TribeId);
            using (LuminScope.Disabled(running))
            {
                if (ImGui.Checkbox("##skip", ref skip))
                {
                    if (skip)
                        _configuration.AlliedSocietyExcluded.Add(society.TribeId);
                    else
                        _configuration.AlliedSocietyExcluded.Remove(society.TribeId);
                    _host.SaveConfiguration();
                }
            }

            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            var runnable = society.Dailies.Count(ProgressionHub.CanRunAlliedQuest);
            ImGui.TextUnformatted($"{society.Name}（可自动 {runnable}/{society.Dailies.Count}）");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(state.Unlocked ? AlliedSocietyRules.RankName(state.Rank) : "未解锁");
            ImGui.TableNextColumn();
            if (state.Unlocked && state.ReputationToNextRank > 0)
                ImGui.ProgressBar(Math.Clamp((float)state.Reputation / state.ReputationToNextRank, 0f, 1f), new System.Numerics.Vector2(-1, 0),
                    state.Rank >= society.MaxRank ? "已满级" : $"{state.Reputation}/{state.ReputationToNextRank}");
            else
                ImGui.TextUnformatted(state.Unlocked && state.Rank >= society.MaxRank ? "已满级" : "—");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{state.AcceptedToday}/3");
            ImGui.PopID();
        }

        ImGui.EndTable();
    }

    private void RefreshAllied(ProgressionHub hub)
        => _alliedRead = Task.Run(async () =>
        {
            try
            {
                _alliedOverview = await hub.ReadAlliedSocietiesAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _relicToolError = $"读取友好部族失败：{ex.Message}";
            }
        });
}
