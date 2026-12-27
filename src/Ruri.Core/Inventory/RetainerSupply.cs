using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Models;

namespace Ruri.Core.Inventory;

/// <summary>What one pre-order retainer withdrawal did.</summary>
public sealed record RetainerSupplyResult(int Withdrawn, string Detail);

/// <summary>
/// Material source 「雇员」: before an order runs, raw materials the plan would buy or gather are
/// first taken out of the retainers (after the bag, before purchase / gathering). Whatever the
/// retainers do not hold stays in the plan and is bought / gathered as usual.
/// </summary>
public interface IRetainerMaterialSupplier
{
    /// <summary>Off unless the user turned it on.</summary>
    bool Enabled { get; }

    /// <summary>
    /// Brings the bag up to each need's quantity (a bag target, not a delta) from the retainers.
    /// A failure is reported in the result, never thrown, except cancellation.
    /// </summary>
    Task<RetainerSupplyResult> SupplyAsync(IReadOnlyList<RetainerMaterialNeed> bagTargets, CancellationToken cancellationToken);
}

public static class RetainerSupplyPolicy
{
    private static readonly StepType[] AcquisitionSteps = [StepType.Purchase, StepType.Gather, StepType.Fisher];

    /// <summary>
    /// Bag targets for the plan's pending acquisition steps (purchase / gather / fish): what the
    /// bag holds now plus what the step would still get. Crafts, collectables and blocked steps are
    /// left out; the same item from several steps is summed.
    /// </summary>
    public static IReadOnlyList<RetainerMaterialNeed> BagTargets(IEnumerable<PlanStep> steps, Func<uint, bool, int> bagCount)
    {
        ArgumentNullException.ThrowIfNull(steps);
        ArgumentNullException.ThrowIfNull(bagCount);
        return steps
            .Where(static s => s.Status == StepStatus.Pending && AcquisitionSteps.Contains(s.Type)
                               && !s.Collectable && s.ItemId != 0 && s.Quantity > 0)
            .GroupBy(static s => (s.ItemId, s.RequireHq))
            .Select(g => new RetainerMaterialNeed(
                g.Key.ItemId,
                g.Key.RequireHq,
                g.Sum(static s => s.Quantity) + (g.Key.RequireHq ? bagCount(g.Key.ItemId, true) : bagCount(g.Key.ItemId, false) + bagCount(g.Key.ItemId, true))))
            .OrderBy(static n => n.ItemId)
            .ThenBy(static n => n.HqOnly)
            .ToArray();
    }

    /// <summary>
    /// Whether a pre-order trip to the bell is worth it: the cache shows a retainer holding part
    /// of the shortfall, or (once per session, when allowed) some retainer was never opened.
    /// </summary>
    public static bool ShouldVisit(IReadOnlyList<RetainerMaterialNeed> shortfall, IReadOnlyList<RetainerHolding> holdings,
        int uncachedRetainers, bool visitUncached, bool uncachedVisitedThisSession)
    {
        ArgumentNullException.ThrowIfNull(shortfall);
        ArgumentNullException.ThrowIfNull(holdings);
        if (shortfall.Count == 0)
            return false;
        if (AnyCovered(shortfall, holdings))
            return true;
        return visitUncached && uncachedRetainers > 0 && !uncachedVisitedThisSession;
    }

    /// <summary>Minimum time between two pre-order trips to the bell (back-to-back small orders).</summary>
    public static readonly TimeSpan TripCooldown = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Whether another pre-order trip may start: never been, the cooldown is over, or the cache
    /// says the retainers cover most (≥ half) of what the plan still needs.
    /// </summary>
    public static bool TripAllowed(DateTimeOffset? lastTrip, DateTimeOffset now, IReadOnlyList<RetainerMaterialNeed> shortfall,
        IReadOnlyList<RetainerHolding> holdings)
    {
        ArgumentNullException.ThrowIfNull(shortfall);
        ArgumentNullException.ThrowIfNull(holdings);
        if (lastTrip is null || now - lastTrip.Value >= TripCooldown)
            return true;
        var needed = shortfall.Sum(static n => n.Quantity);
        var covered = RetainerWithdrawPlanner.Plan(shortfall, holdings).Assignments.Sum(static a => a.Quantity);
        return needed > 0 && covered * 2 >= needed;
    }

    /// <summary>Whether any retainer (as cached) holds something towards the targets' shortfall.</summary>
    public static bool AnyCovered(IReadOnlyList<RetainerMaterialNeed> shortfall, IReadOnlyList<RetainerHolding> holdings)
        => RetainerWithdrawPlanner.Plan(shortfall, holdings).Assignments.Count > 0;
}
