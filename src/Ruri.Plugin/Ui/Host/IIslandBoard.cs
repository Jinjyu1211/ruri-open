using System;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Island;

namespace Ruri.Ui.Host;

/// <summary>What the 无人岛 page shows of one read.</summary>
/// <param name="Actions">What 执行 would do now (made even while it is not allowed).</param>
internal sealed record IslandPageView(
    IslandCatalog Catalog,
    IslandState State,
    IslandPlan Plan,
    IslandActionPlan Actions,
    int? Seafarer,
    int? Islander,
    int DemandDays,
    string? Clock,
    DateTimeOffset ReadAt);

/// <summary>无人岛 page services. Nothing here blocks; the Task methods belong inside a plugin operation.</summary>
internal interface IIslandBoard
{
    /// <summary>Null before the first read.</summary>
    IslandPageView? View { get; }

    /// <summary>The proposal again with the present settings (no game read).</summary>
    void Rebuild();

    /// <summary>Reads memory (on the island also the supply board and the pouch). Nothing is changed.</summary>
    Task<string> RefreshAsync(CancellationToken cancellationToken);

    /// <summary>Walks to the mammets, opens their windows, reads, closes them. Nothing is changed.</summary>
    Task<string> ReadPanelsAsync(CancellationToken cancellationToken);

    Task<string> GoAsync(CancellationToken cancellationToken);

    Task<string> LeaveAsync(CancellationToken cancellationToken);

    /// <summary>Does what the settings allow; refuses when 允许操作无人岛 is off.</summary>
    Task<string> RunAsync(CancellationToken cancellationToken);
}
