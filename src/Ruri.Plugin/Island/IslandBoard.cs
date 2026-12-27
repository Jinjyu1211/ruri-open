using System;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Island;
using Ruri.Core.Models;
using Ruri.Ui.Host;

namespace Ruri.IslandRuns;

/// <summary><see cref="IIslandBoard"/> over <see cref="IslandRunner"/> and the saved settings.</summary>
internal sealed class IslandBoard(IslandRunner runner, PluginConfiguration configuration) : IIslandBoard
{
    private volatile IslandPageView? _view;
    private IslandLook? _look;

    public IslandPageView? View => _view;

    public IslandRunner Runner => runner;

    public IslandActionOptions Options() => new()
    {
        Enabled = configuration.IslandActions,
        Schedule = configuration.IslandSchedule,
        ScheduleDays = configuration.IslandScheduleDays,
        CollectGranary = configuration.IslandCollectGranary,
        CollectPasture = configuration.IslandCollectPasture,
        CollectFarm = configuration.IslandCollectFarm,
        ManualFarm = configuration.IslandManualFarm,
        SpendCowries = configuration.IslandSpendCowries,
        CowryReserve = configuration.IslandCowryReserve,
        Expeditions = configuration.IslandExpeditions,
        FarmCare = configuration.IslandFarmCare,
        Export = configuration.IslandExport,
        ExportReserve = configuration.IslandExportReserve,
        ExportProduce = configuration.IslandExportProduce,
        ExportLeavings = configuration.IslandExportLeavings,
    };

    public void Rebuild()
    {
        if (_look is { } look)
            Show(look);
    }

    private string Show(IslandLook look)
    {
        _look = look;
        _view = new IslandPageView(runner.Catalog, look.State, look.Plan, runner.Actions(look, Options()), look.Seafarer, look.Islander, look.DemandDays, look.Clock, look.ReadAt);
        return look.State.Rank == 0
            ? string.Join(" ", look.State.Problems)
            : $"已读取（等级 {look.State.Rank}，{look.DemandDays} 天供需表）。";
    }

    public async Task<string> RefreshAsync(CancellationToken cancellationToken)
        => Show(await runner.LookAsync(load: true, cancellationToken).ConfigureAwait(false));

    public async Task<string> ReadPanelsAsync(CancellationToken cancellationToken)
        => Show(await runner.OpenAndLookAsync(cancellationToken).ConfigureAwait(false));

    public Task<string> GoAsync(CancellationToken cancellationToken) => runner.GoAsync(cancellationToken);

    public Task<string> LeaveAsync(CancellationToken cancellationToken) => runner.LeaveAsync(cancellationToken);

    public async Task<string> RunAsync(CancellationToken cancellationToken)
    {
        var result = await runner.RunAsync(Options, cancellationToken).ConfigureAwait(false);
        Show(await runner.LookAsync(load: false, cancellationToken).ConfigureAwait(false));
        return result;
    }
}
