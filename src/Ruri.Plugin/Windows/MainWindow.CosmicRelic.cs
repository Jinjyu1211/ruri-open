using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Ruri.Cosmic.Data;
using Ruri.Cosmic.Logic;
using Ruri.ProgressionRuns;
using Ruri.Ui.Lumin;

namespace Ruri.Windows;

// 肝武: cosmic tools for the eleven crafting/gathering jobs.
public sealed partial class MainWindow
{
    private void DrawCosmicRelicPage()
    {
        var running = _host.IsOperationRunning;
        var hub = _host.Progression;
        hub?.RefreshRelic();
        var snapshot = hub?.RelicSnapshot;

        using (LuminLayout.Card("relic-run"))
        {
            LuminLayout.CardTitle("肝武", FontAwesomeIcon.Hammer, "宇宙工具：按顺序一个职业肝到星球上限，交付后自动换新工具");
            LuminLayout.Gap(LuminTheme.SpaceXs);
            var doing = hub?.RelicDoing;
            if (!string.IsNullOrEmpty(doing))
            {
                var elapsed = hub!.RelicStartedAt is { } started ? DateTimeOffset.UtcNow - started : TimeSpan.Zero;
                LuminWidgets.TextWrapped(LuminTheme.TextPrimary, $"{doing}　已运行 {(int)elapsed.TotalHours}:{elapsed.Minutes:00}:{elapsed.Seconds:00}");
            }
            else if (snapshot is null)
            {
                LuminWidgets.Caption(hub is null ? "功能没有加载（看诊断页的日志）。" : "正在读取…");
            }
            else if (snapshot.PlanetName is null)
            {
                LuminWidgets.Caption("不在宇宙探索星球上。点「开始」会先从月面坐 驾行威 过去。");
            }
            else
            {
                LuminWidgets.Caption($"所在：{snapshot.PlanetName}（本星球工具上限 {snapshot.PlanetCap} 阶）");
            }

            LuminLayout.Gap(LuminTheme.SpaceS);
            if (LuminButtons.Button("relic-start", "开始", FontAwesomeIcon.Play, LuminButtonKind.Primary, enabled: !running && hub is not null))
            {
                var request = new ProgressionHub.RelicRequest(_configuration.CosmicRelicOrder.ToArray(), _configuration.CosmicRelicSelected.ToArray());
                TryStartProgression("肝武", async (h, ct) =>
                {
                    await h.EnterCosmicAsync(ct).ConfigureAwait(false);
                    return await h.RunCosmicRelicAsync(request, ct).ConfigureAwait(false);
                });
            }

            ImGui.SameLine(0, LuminTheme.S(8));
            DrawProgressionRunBar("relic");
        }

        LuminLayout.Gap(LuminTheme.SpaceS);
        using (LuminLayout.Card("relic-jobs"))
        {
            LuminLayout.CardTitle("职业", FontAwesomeIcon.ListOl, "勾选要肝的职业，用箭头调整顺序");
            LuminLayout.Gap(LuminTheme.SpaceXs);
            DrawRelicJobTable(snapshot, running);
        }

        DrawRelicToolsAndSocieties();
    }

    private void DrawRelicJobTable(CosmicRelicSnapshot? snapshot, bool running)
    {
        var order = _configuration.CosmicRelicOrder;
        foreach (var job in RelicPlanner.DefaultOrder.Select(static j => (uint)j))
        {
            if (!order.Contains(job))
                order.Add(job);
        }

        var byJob = snapshot?.Jobs.ToDictionary(static j => (uint)j.Job) ?? new Dictionary<uint, RelicJob>();
        var flags = ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingStretchProp;
        if (!ImGui.BeginTable("relic-table", 6, flags))
            return;
        ImGui.TableSetupColumn("勾选", ImGuiTableColumnFlags.WidthFixed, LuminTheme.S(36));
        ImGui.TableSetupColumn("职业", ImGuiTableColumnFlags.WidthFixed, LuminTheme.S(80));
        ImGui.TableSetupColumn("等级", ImGuiTableColumnFlags.WidthFixed, LuminTheme.S(44));
        ImGui.TableSetupColumn("阶段", ImGuiTableColumnFlags.WidthFixed, LuminTheme.S(64));
        ImGui.TableSetupColumn("研究数据（还差）", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("顺序", ImGuiTableColumnFlags.WidthFixed, LuminTheme.S(64));
        ImGui.TableHeadersRow();

        int? moveUp = null, moveDown = null;
        for (var row = 0; row < order.Count; row++)
        {
            var job = order[row];
            ImGui.TableNextRow();
            ImGui.PushID((int)job);
            ImGui.TableNextColumn();
            var ticked = _configuration.CosmicRelicSelected.Contains(job);
            using (LuminScope.Disabled(running))
            {
                if (ImGui.Checkbox("##tick", ref ticked))
                {
                    if (ticked)
                        _configuration.CosmicRelicSelected.Add(job);
                    else
                        _configuration.CosmicRelicSelected.Remove(job);
                    _host.SaveConfiguration();
                }
            }

            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(CosmicJobs.Name((byte)job));
            ImGui.TableNextColumn();
            byJob.TryGetValue(job, out var state);
            ImGui.TextUnformatted(state is null ? "-" : state.Level.ToString());
            ImGui.TableNextColumn();
            var research = state?.Research;
            ImGui.TextUnformatted(research is { IsKnown: true } ? $"{research.Stage}/{RelicPlanner.FinalStage}" : "-");
            ImGui.TableNextColumn();
            if (research is { IsKnown: true })
            {
                var done = research.Stage >= RelicPlanner.FinalStage;
                var capped = snapshot is not null && research.Stage >= snapshot.PlanetCap;
                var missing = RelicPlanner.Missing(research);
                var fraction = research.Types.Count == 0
                    ? 0f
                    : (float)research.Types.Average(t => t.Needed <= 0 ? 1.0 : Math.Clamp((double)t.Current / t.Needed, 0, 1));
                var label = done ? "已满 20 阶"
                    : capped ? "本星球已到上限"
                    : research.CanTurnIn ? "可以交付"
                    : $"还差 {missing}";
                ImGui.ProgressBar(done ? 1f : fraction, new Vector2(-1, 0), label);
            }
            else
            {
                LuminWidgets.Caption(snapshot?.PlanetName is null ? "上星球后显示" : "读不到");
            }

            ImGui.TableNextColumn();
            using (LuminScope.Disabled(running))
            {
                if (row > 0 && ImGui.ArrowButton("##up", ImGuiDir.Up))
                    moveUp = row;
                if (row > 0)
                    ImGui.SameLine();
                if (row < order.Count - 1 && ImGui.ArrowButton("##down", ImGuiDir.Down))
                    moveDown = row;
            }

            ImGui.PopID();
        }

        ImGui.EndTable();
        if (moveUp is { } up)
        {
            (order[up - 1], order[up]) = (order[up], order[up - 1]);
            _host.SaveConfiguration();
        }
        else if (moveDown is { } down)
        {
            (order[down + 1], order[down]) = (order[down], order[down + 1]);
            _host.SaveConfiguration();
        }
    }
}
