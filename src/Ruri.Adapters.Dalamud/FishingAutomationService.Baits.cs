using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Ruri.Adapters.Dalamud;

/// <summary>What a fishing order would need, without starting one.</summary>
/// <param name="Baits">Baits of its method and how many are stocked (empty for spearfishing).</param>
/// <param name="Window">When it bites next; null = always.</param>
public sealed record FishingNeeds(
    string Name, bool Spearfish, bool HasPlace, IReadOnlyList<(uint ItemId, int Wanted)> Baits, Core.Models.FishingWindowSnapshot? Window);

public sealed partial class FishingAutomationService
{
    /// <summary>Longer waits for a fish's window are refused.</summary>
    public TimeSpan LongestWindowWait => MaxWindowWait;

    /// <summary>What <see cref="ExecuteFishingOrderAsync"/> would need; null when the fish is in no guide.</summary>
    public async Task<FishingNeeds?> NeedsAsync(uint itemId, int quantity, CancellationToken cancellationToken = default)
    {
        if (await OutlookAsync(itemId, cancellationToken).ConfigureAwait(false) is not { } outlook)
            return null;
        var location = outlook.Location;
        var spear = outlook.Profile is { IsSpearfish: true };
        var baits = new List<(uint, int)>();
        if (!spear)
        {
            // As in the order: a preset's own baits, else the guide's, and those of the fish caught first.
            var preset = _fishingProvider is IFishingPositionService positions ? positions.PlanBaits(itemId) : [];
            var first = preset.Count > 0 ? preset[0] : location.InitialBaitId;
            if (first != 0)
                baits.Add((first, BaitTarget(quantity)));
            baits.AddRange(preset.Skip(1).Concat(location.AdditionalBaitIds).Where(id => id != 0 && id != first).Distinct().Select(static id => (id, MinimumBait)));
        }

        return new FishingNeeds(location.Name, spear, location.BestSpot is { HasWorldPosition: true }, baits, location.BestSpot?.Window);
    }
}
