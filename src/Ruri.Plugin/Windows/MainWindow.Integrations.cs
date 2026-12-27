using System;
using Dalamud.Bindings.ImGui;
using Ruri.Ui.Lumin;
using Ruri.Ui.Policy;

namespace Ruri.Windows;

// One catalogue of every external plugin / built-in engine ruri drives. The diagnostics page shows
// the whole table; each settings section and the cosmic page show the subset they depend on.
public sealed partial class MainWindow
{
    private enum Dependency
    {
        Gathering,
        Vnavmesh,
        Fishing,
        Lifestream,
        AutoRetainer,
        OmniToolbox,
        Questionable,
        PromeRotation,
    }

    private static readonly Dependency[] GeneralDependencies = [Dependency.OmniToolbox, Dependency.Lifestream];
    private static readonly Dependency[] CraftingDependencies = [Dependency.Lifestream];
    private static readonly Dependency[] GatheringDependencies = [Dependency.Gathering, Dependency.Vnavmesh, Dependency.Lifestream, Dependency.AutoRetainer];
    private static readonly Dependency[] FishingDependencies = [Dependency.Fishing, Dependency.Vnavmesh];
    private static readonly Dependency[] LevelingDependencies = [Dependency.Questionable, Dependency.PromeRotation];

    private const long IntegrationRefreshMs = 500;

    private IntegrationEntry[]? _integrationEntries;
    private long _nextIntegrationRefresh;

    /// <summary>All integrations, refreshed at most twice a second (the getters read cached probes).</summary>
    private IntegrationEntry[] Integrations()
    {
        var now = Environment.TickCount64;
        if (_integrationEntries == null || now >= _nextIntegrationRefresh)
        {
            _integrationEntries = BuildIntegrationEntries();
            _nextIntegrationRefresh = now + IntegrationRefreshMs;
        }

        return _integrationEntries;
    }

    private void InvalidateIntegrations() => _nextIntegrationRefresh = 0;

    /// <summary>Indexed by <see cref="Dependency"/>.</summary>
    private IntegrationEntry[] BuildIntegrationEntries() =>
    [
        new(_host.GatherBuddyStatus, "采集订单", true),
        new(_host.VnavmeshStatus, "采集、钓鱼与宇宙探索的寻路", true),
        new(_host.FishingStatus, "钓鱼 / 刺鱼订单", true),
        new(_host.LifestreamStatus, "私人住宅制作、采集完成后返回、跨服购买", false),
        new(_host.AutoRetainerStatus, "采集途中处理到点的雇员探险", false),
        new(_host.OmniToolboxStatus, "市场板购买", false),
        new(IntegrationOverviewPolicy.FromQuest(_host.QuestionableStatus), "ruri 没有路径的任务", false),
        new(_host.PromeRotationStatus, "任务练级中的战斗循环", true),
    ];

    private IntegrationEntry Integration(Dependency dependency) => Integrations()[(int)dependency];

    /// <summary>Compact "依赖插件" row of status chips; hover shows version, use and detail.</summary>
    private void DrawDependencyStrip(string id, ReadOnlySpan<Dependency> dependencies)
    {
        if (dependencies.Length == 0)
            return;

        using var scope = LuminScope.Id(id);
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(LuminTheme.TextMuted, "依赖插件");
        for (var i = 0; i < dependencies.Length; i++)
        {
            var entry = Integration(dependencies[i]);
            var label = entry.Status.IntegrationName;
            LuminWidgets.SameLineIfFits(LuminFeedback.ChipWidth(label) + LuminTheme.S(8));
            using (LuminScope.Id(i))
                LuminFeedback.Chip(label, IntegrationOverviewPolicy.Tone(entry), tooltip: IntegrationOverviewPolicy.Tooltip(entry), alignToFrame: true);
        }
    }

    private static void DrawIntegrationRow(in IntegrationEntry entry)
    {
        var status = entry.Status;
        LuminTable.PlainRow();
        ImGui.TableNextColumn();
        ImGui.TextColored(LuminTheme.TextPrimary, status.IntegrationName);
        if (!entry.Required)
        {
            ImGui.SameLine(0, LuminTheme.S(6));
            ImGui.TextColored(LuminTheme.TextMuted, "可选");
        }

        ImGui.TableNextColumn();
        LuminFeedback.Chip(IntegrationOverviewPolicy.StateLabel(status), IntegrationOverviewPolicy.Tone(entry));
        ImGui.TableNextColumn();
        ImGui.TextColored(LuminTheme.TextSecondary, status.Version ?? "—");
        ImGui.TableNextColumn();
        LuminWidgets.TextWrapped(LuminTheme.TextSecondary, entry.UsedBy);
        ImGui.TableNextColumn();
        LuminWidgets.TextWrapped(LuminTheme.TextSecondary, status.Detail ?? "—");
    }
}
