using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Quests.Engine;
using Ruri.Quests.Steps.Shared;

namespace Ruri.Quests.Allied;

public readonly record struct TourPlace(uint Territory, Vector3 Position);

/// <summary>Something to do in one go.</summary>
/// <param name="Places">Where it leads, in order; empty = it can be done anywhere.</param>
/// <param name="Crafts">It begins with a craft, which can be done anywhere and together with the crafts of others.</param>
public sealed record TourStop(IReadOnlyList<TourPlace> Places, bool Crafts = false);

/// <summary>
/// The shortest order of several tasks' stops: the stops of one task keep their order, those of different tasks can be
/// mixed. Costs are yalms of flight.
/// </summary>
public static class AlliedTour
{
    /// <summary>Beginning and ending a craft order (about eight seconds, 2026-11-24), without the crafts.</summary>
    public const float CraftCost = 160f;

    /// <summary>More ways than this are not compared.</summary>
    private const int MaxStates = 20_000;

    /// <returns>Index into <paramref name="chains"/> for each stop in turn.</returns>
    public static IReadOnlyList<int> Order(
        TourPlace? start, IReadOnlyList<IReadOnlyList<TourStop>> chains, TourPlace? end, Func<TourPlace, TourPlace, float> cost)
    {
        ArgumentNullException.ThrowIfNull(chains);
        ArgumentNullException.ThrowIfNull(cost);
        var states = chains.Aggregate(1L, static (product, chain) => Math.Min(product * (chain.Count + 1), int.MaxValue));
        var search = new Search(start, chains, end, cost, greedy: states > MaxStates || chains.Count > 16);
        return search.Run();
    }

    private sealed class Search(
        TourPlace? start, IReadOnlyList<IReadOnlyList<TourStop>> chains, TourPlace? end, Func<TourPlace, TourPlace, float> cost, bool greedy)
    {
        private readonly Dictionary<(string Done, int Crafted, TourPlace? At), (float Cost, int Chain)> _known = [];

        public IReadOnlyList<int> Run()
        {
            var order = new List<int>();
            var done = new int[chains.Count];
            var crafted = 0;
            var at = start;
            while (Choose(done, crafted, at) is var chain and >= 0)
            {
                order.Add(chain);
                (crafted, at) = Take(done, crafted, at, chain);
            }

            return order;
        }

        private int Choose(int[] done, int crafted, TourPlace? at)
        {
            if (!greedy)
                return Best(done, crafted, at).Chain;
            return Open(done).OrderBy(chain => StepCost(done, crafted, at, chain)).DefaultIfEmpty(-1).First();
        }

        private IEnumerable<int> Open(int[] done) => Enumerable.Range(0, chains.Count).Where(chain => done[chain] < chains[chain].Count);

        private (float Cost, int Chain) Best(int[] done, int crafted, TourPlace? at)
        {
            var key = (string.Join(',', done), crafted, at);
            if (_known.TryGetValue(key, out var known))
                return known;
            (float Cost, int Chain) best = (at is { } here && end is { } last ? cost(here, last) : 0f, -1);
            foreach (var chain in Open(done).ToArray())
            {
                var after = (int[])done.Clone();
                var total = StepCost(done, crafted, at, chain);
                var (nextCrafted, next) = Take(after, crafted, at, chain);
                total += Best(after, nextCrafted, next).Cost;
                if (best.Chain < 0 || total < best.Cost)
                    best = (total, chain);
            }

            return _known[key] = best;
        }

        private float StepCost(int[] done, int crafted, TourPlace? at, int chain)
        {
            var stop = chains[chain][done[chain]];
            var craft = stop.Crafts && (crafted & (1 << chain)) == 0 ? CraftCost : 0f;
            return craft + (at is { } here && First(stop, here) is { } first ? cost(here, first) : 0f);
        }

        /// <summary>A stop that begins with the way into the zone the player is in already begins behind it.</summary>
        private static TourPlace? First(TourStop stop, TourPlace here)
        {
            if (stop.Places.Count == 0)
                return null;
            foreach (var place in stop.Places)
            {
                if (place.Territory == here.Territory)
                    return place;
            }

            return stop.Places[0];
        }

        /// <summary>Does the chain's next stop; its craft makes the items of the other tasks that are at a craft as well.</summary>
        private (int Crafted, TourPlace? At) Take(int[] done, int crafted, TourPlace? at, int chain)
        {
            var stop = chains[chain][done[chain]];
            if (stop.Crafts && (crafted & (1 << chain)) == 0)
            {
                foreach (var other in Open(done))
                {
                    if (chains[other][done[other]].Crafts)
                        crafted |= 1 << other;
                }
            }

            done[chain]++;
            return (crafted & ~(1 << chain), stop.Places.Count > 0 ? stop.Places[^1] : at);
        }
    }
}

/// <summary>About how far places are apart when flying and teleporting.</summary>
/// <param name="aetherytes">Attuned aetherytes by territory.</param>
public sealed class AlliedTravelCost(IReadOnlyDictionary<uint, IReadOnlyList<Vector3>> aetherytes)
{
    /// <summary>The way is not known (no aetheryte there).</summary>
    private const float Unknown = 800f;

    public float Between(TourPlace from, TourPlace to)
    {
        var direct = from.Territory == to.Territory ? Vector3.Distance(from.Position, to.Position) : float.PositiveInfinity;
        var teleport = aetherytes.TryGetValue(to.Territory, out var known) && known.Count > 0
            ? QuestTeleport.FlightCost + known.Min(aetheryte => Vector3.Distance(aetheryte, to.Position))
            : Unknown;
        return Math.Min(direct, teleport);
    }

    /// <summary>Reads the attuned aetherytes of the territories.</summary>
    public static async Task<AlliedTravelCost> LoadAsync(IQuestGame game, IEnumerable<uint> territories, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(territories);
        var result = new Dictionary<uint, IReadOnlyList<Vector3>>();
        foreach (var territory in territories.Distinct())
        {
            var usable = new List<Vector3>();
            foreach (var (id, position) in await game.AetherytePositionsAsync(territory, ct).ConfigureAwait(false) ?? new Dictionary<uint, Vector3>())
            {
                if (await game.AetheryteAsync(id, ct).ConfigureAwait(false) is not { IsShard: true }
                    && await game.IsAetheryteAttunedAsync(id, ct).ConfigureAwait(false))
                    usable.Add(position);
            }

            result[territory] = usable;
        }

        return new AlliedTravelCost(result);
    }
}
