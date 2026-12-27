using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Progression;

namespace Ruri.Core.Dailies;

/// <summary>
/// Fisher missions of the grand company that could not be fished today: not tried again until the
/// missions reset, unless the player asks for it. In memory only.
/// </summary>
public sealed class GcFisherMemory
{
    public const uint Fisher = 18;

    private readonly HashSet<uint> _failed = [];
    private string _day = string.Empty;

    /// <summary>Asked explicitly: the run was told to retry, or the fisher is the only job chosen.</summary>
    public static bool IsExplicit(bool retryFisher, IReadOnlyCollection<uint> jobs)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        return retryFisher || (jobs.Count > 0 && jobs.All(static job => job == Fisher));
    }

    /// <summary>Shortages (market, bait, inventory) and stopped runs are worth another try the same day.</summary>
    public static bool IsWorthRetrying(string? problem)
        => problem is null || MarketShortage.ShortItem(problem) is not null
           || new[] { "鱼饵", "库存", "缺货", "取消" }.Any(word => problem.Contains(word, StringComparison.Ordinal));

    public void Remember(uint itemId, string? problem, DateTimeOffset now)
    {
        if (IsWorthRetrying(problem))
            return;
        Roll(now);
        _failed.Add(itemId);
    }

    public bool FailedToday(uint itemId, DateTimeOffset now)
    {
        Roll(now);
        return _failed.Contains(itemId);
    }

    private void Roll(DateTimeOffset now)
    {
        var day = GcSupply.GameDay(now);
        if (_day == day)
            return;
        _day = day;
        _failed.Clear();
    }
}
