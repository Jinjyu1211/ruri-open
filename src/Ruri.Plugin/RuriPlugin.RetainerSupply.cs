using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Execution;
using Ruri.Core.Inventory;
using Ruri.Core.Models;

namespace Ruri;

// Material source 「雇员」: before an order cycle runs, what the plan would buy / gather / fish is
// first taken out of the retainers (bag first, then retainers, then purchase / gathering). The plan
// is prepared again afterwards so it only buys what the retainers did not have.
public sealed partial class RuriPlugin
{
    private bool _uncachedRetainersVisited;
    private DateTimeOffset? _lastRetainerSupplyTrip;

    /// <summary>
    /// Withdraws the plan's raw materials from the retainers when that is switched on and the
    /// cache says it helps. Returns true when something came out (the caller re-plans). Never
    /// throws except cancellation: a failure only means the plan buys / gathers as usual.
    /// </summary>
    private async Task<bool> SupplyFromRetainersAsync(Plan? plan, CancellationToken cancellationToken)
    {
        if (!_configuration.RetainerWithdrawBeforeOrder || plan is null || _retainerInventoryService is not { } service)
            return false;
        try
        {
            var bag = _inventoryProvider.GetSnapshot();
            if (!bag.IsAvailable)
                return false;
            int BagCount(uint itemId, bool hq)
            {
                var (total, hqCount) = bag.GetItemCount(itemId);
                return hq ? hqCount : total - hqCount;
            }

            var targets = RetainerSupplyPolicy.BagTargets(plan.Steps, BagCount);
            var shortfall = RetainerWithdrawPlanner.Shortfall(targets, BagCount);
            var (holdings, uncached) = await _framework.Run(() => (service.CachedHoldings(), service.UncachedRetainers()), cancellationToken)
                .ConfigureAwait(false);
            var visitUncached = _configuration.RetainerWithdrawVisitUncached;
            if (!RetainerSupplyPolicy.ShouldVisit(shortfall, holdings, uncached.Count, visitUncached, _uncachedRetainersVisited))
                return false;
            // Back-to-back small orders (crafting log batches, leves) would otherwise walk to the
            // bell every cycle for a few items.
            if (!RetainerSupplyPolicy.TripAllowed(_lastRetainerSupplyTrip, DateTimeOffset.UtcNow, shortfall, holdings))
            {
                _log.Information("[RetainerSupply] Skipping the bell: last trip was less than 10 minutes ago and the retainers cover little.");
                return false;
            }

            _lastRetainerSupplyTrip = DateTimeOffset.UtcNow;
            if (visitUncached && uncached.Count > 0)
                _uncachedRetainersVisited = true;

            _log.Information($"[RetainerSupply] Shortfall {shortfall.Count} items; visiting retainers before the order.");
            OperationProgress.Report("从雇员取材料");
            foreach (var target in targets)
                _progression?.ExcludeFromGains(target.ItemId);
            var result = await service.WithdrawAsync(targets, visitUncached, cancellationToken).ConfigureAwait(false);
            _log.Information($"[RetainerSupply] {result.Message}");
            return result.Withdrawn > 0;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[RetainerSupply] Withdrawal failed; the order buys / gathers instead.");
            return false;
        }
    }
}
