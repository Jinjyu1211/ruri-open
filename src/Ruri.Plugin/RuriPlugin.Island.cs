using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin.Services;
using Ruri.Adapters.Dalamud.Island;
using Ruri.Core.Island;
using Ruri.IslandRuns;
using Ruri.ProgressionRuns;

namespace Ruri;

// 无人岛开拓: the page's services and the "/ruri p island" verbs.
public sealed partial class RuriPlugin
{
    private IslandBoard? _islandBoard;

    /// <summary>The 无人岛 page; null when the hub failed to start.</summary>
    internal Ui.Host.IIslandBoard? Island => _islandBoard;

    private IslandBoard CreateIslandBoard(ProgressionHub hub, IGameGui gameGui, ICondition condition)
        => new(
            new IslandRunner(
                hub,
                new IslandObserver(_framework, _profitDataManager, _objectTable),
                new IslandDriver(_framework, gameGui, _objectTable, condition, _log),
                () => _lifestreamNavigator,
                OnHomeWorldAsync,
                Path.Combine(_pluginInterface.GetPluginConfigDirectory(), "island-demand.txt"),
                _log,
                async ct => await ReadHomeWorldNameAsync(ct).ConfigureAwait(false) is { } home
                            && (await _lifestreamNavigator.ChangeWorldAsync(home, ct).ConfigureAwait(false)).Success),
            _configuration);

    private Task<bool> OnHomeWorldAsync(CancellationToken cancellationToken)
        => _framework.Run(() => _objectTable.LocalPlayer is { } player && player.HomeWorld.IsValid && player.CurrentWorld.IsValid
            && player.HomeWorld.RowId == player.CurrentWorld.RowId, cancellationToken);

    /// <summary>
    /// /ruri p island [full]      state and proposed plan (memory only)
    /// /ruri p island load [full] the same; on the island also asks for the supply board and opens the pouch for a moment
    /// /ruri p island panels      walks to the workshop and granary mammets, opens their windows, reads, closes
    /// /ruri p island go | leave  travel
    /// /ruri p island dry         the steps 执行 would do with the saved settings
    /// /ruri p island run         执行 (needs 允许操作无人岛)
    /// /ruri p island dump        raw state for a report
    /// </summary>
    private void RunIslandCommand(string[] parts, Action<string, Func<CancellationToken, Task<string>>> runFree)
    {
        if (_islandBoard is not { } board)
            return;
        switch (parts.Length > 1 ? parts[1].ToLowerInvariant() : string.Empty)
        {
            case "go":
                RunIsland("去无人岛", board.GoAsync);
                break;
            case "leave":
                RunIsland("离开无人岛", board.LeaveAsync);
                break;
            case "panels":
                RunIsland("无人岛读取", async ct =>
                {
                    await board.ReadPanelsAsync(ct).ConfigureAwait(false);
                    return DescribeIsland(board, parts.Contains("full"));
                });
                break;
            case "run":
                RunIsland("无人岛", board.RunAsync);
                break;
            case "allow":
                // /ruri p island allow on|off   the page's 允许操作无人岛 switch (for tests)
                _configuration.IslandActions = parts.Contains("on");
                SaveConfiguration();
                _log.Information($"[Island] 允许操作无人岛：{(_configuration.IslandActions ? "开" : "关")}");
                break;
            case "dry":
                runFree("无人岛预览", async ct =>
                {
                    await board.RefreshAsync(ct).ConfigureAwait(false);
                    return board.View is { } view ? string.Join("\n", IslandReport.Actions(view.Catalog, view.Actions)) : "没有读到。";
                });
                break;
            case "dump":
                runFree("无人岛原始数据", board.Runner.Driver.DumpAsync);
                break;
            case "load":
                runFree("无人岛", async ct =>
                {
                    await board.RefreshAsync(ct).ConfigureAwait(false);
                    return DescribeIsland(board, parts.Contains("full"));
                });
                break;
            default:
                runFree("无人岛", async ct =>
                {
                    var look = await board.Runner.LookAsync(load: false, ct).ConfigureAwait(false);
                    return DescribeIsland(board.Runner.Catalog, look.State, look.Plan, look.DemandDays, look.Clock, parts.Contains("full"));
                });
                break;
        }
    }

    // Like the page: the island puts nothing into the bag, so its gains are not tracked.
    private void RunIsland(string name, Func<CancellationToken, Task<string>> work)
    {
        var started = TryStartOperation(name, async cancellationToken =>
        {
            try
            {
                _log.Information($"[Island] {name} 完成：{await Task.Run(() => work(cancellationToken), cancellationToken).ConfigureAwait(false)}");
            }
            catch (OperationCanceledException)
            {
                _log.Information($"[Island] {name} 已停止。");
            }
            catch (Exception ex)
            {
                _log.Warning(ex, $"[Island] {name} 失败：{ex.Message}");
            }
        });
        if (!started)
            _log.Warning($"[Island] 无法启动 {name}：{ActiveOperationName ?? "插件正在关闭"}。");
    }

    private static string DescribeIsland(IslandBoard board, bool full)
        => board.View is { } view ? DescribeIsland(view.Catalog, view.State, view.Plan, view.DemandDays, view.Clock, full) : "没有读到。";

    private static string DescribeIsland(IslandCatalog catalog, IslandState state, IslandPlan plan, int days, string? clock, bool full)
    {
        var lines = IslandReport.State(catalog, state)
            .Where(l => full || (!l.StartsWith("供需：", StringComparison.Ordinal) && !l.StartsWith("背包：", StringComparison.Ordinal)))
            .Concat(IslandReport.Plan(catalog, plan));
        return $"（已有 {days} 天供需表）\n{string.Join("\n", lines)}{(clock is null ? string.Empty : $"\n注意：{clock}")}";
    }
}
