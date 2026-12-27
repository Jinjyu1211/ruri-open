using System;
using System.Collections.Generic;
using System.Linq;

namespace Ruri.Core.Island;

/// <summary>What more of one material is worth: the first <paramref name="Missing"/> at one price, the rest at another.</summary>
public readonly record struct IslandMaterialWorth(double Missing, double MissingValue, double SpareValue)
{
    public double Of(double amount)
        => (Math.Min(amount, Math.Max(0, Missing)) * MissingValue) + (Math.Max(0, amount - Math.Max(0, Missing)) * SpareValue);
}

/// <summary>Materials one granary brings per day. The game decides the real counts; these only weigh the areas.</summary>
public sealed record IslandGranaryYield(double NormalPerDay, double RarePerDay);

public sealed record IslandGranaryChoice(IReadOnlyList<IslandExpedition> Areas, double Worth);

/// <summary>Chooses the expedition of every granary together (all combinations are compared).</summary>
public static class IslandGranaryPlanner
{
    public static IslandGranaryChoice Choose(
        IReadOnlyList<IslandExpedition> areas,
        int granaries,
        int days,
        IslandGranaryYield yield,
        IReadOnlyDictionary<int, IslandMaterialWorth> worth)
    {
        ArgumentNullException.ThrowIfNull(areas);
        ArgumentNullException.ThrowIfNull(yield);
        ArgumentNullException.ThrowIfNull(worth);
        if (granaries <= 0 || areas.Count == 0 || days <= 0)
            return new IslandGranaryChoice([], 0);
        IslandGranaryChoice? best = null;
        foreach (var pick in Multisets(areas, granaries))
        {
            var amounts = new Dictionary<int, double>();
            foreach (var area in pick)
            {
                amounts[area.RarePouchId] = amounts.GetValueOrDefault(area.RarePouchId) + (yield.RarePerDay * days);
                foreach (var id in area.NormalPouchIds)
                    amounts[id] = amounts.GetValueOrDefault(id) + (yield.NormalPerDay * days / area.NormalPouchIds.Count);
            }

            var total = amounts.Sum(a => worth.TryGetValue(a.Key, out var w) ? w.Of(a.Value) : 0);
            if (best is null || total > best.Worth + 1e-9)
                best = new IslandGranaryChoice(pick, total);
        }

        return best!;
    }

    private static IEnumerable<IReadOnlyList<IslandExpedition>> Multisets(IReadOnlyList<IslandExpedition> areas, int count, int from = 0)
    {
        if (count == 0)
        {
            yield return [];
            yield break;
        }

        for (var i = from; i < areas.Count; i++)
        {
            foreach (var rest in Multisets(areas, count - 1, i))
                yield return [areas[i], .. rest];
        }
    }
}

/// <summary>One cropland slot: the seed pouch row in it (0 = empty) and whether it is already growing.</summary>
public readonly record struct IslandCropSlot(int Slot, int SeedPouchId, bool Growing);

public sealed record IslandCropChange(int Slot, int FromSeed, int ToSeed);

public sealed record IslandCropPlan(IReadOnlyDictionary<int, int> SeedCounts, IReadOnlyList<IslandCropChange> Changes);

/// <summary>
/// Chooses the crop of every slot. The worth of a crop falls (never rises) with how much of it there is, so
/// giving each slot in turn the crop that brings most is exact.
/// </summary>
public static class IslandCropPlanner
{
    /// <param name="crops">Seed pouch row → crop pouch row.</param>
    /// <param name="seedsOnHand">Seeds that can be planted; a seed that is not listed is not available.</param>
    /// <param name="yieldPerSlot">Crops one slot gives over the planned time.</param>
    public static IslandCropPlan Choose(
        IReadOnlyList<IslandCropSlot> slots,
        IReadOnlyDictionary<int, int> crops,
        IReadOnlyDictionary<int, int> seedsOnHand,
        double yieldPerSlot,
        IReadOnlyDictionary<int, IslandMaterialWorth> worth)
    {
        ArgumentNullException.ThrowIfNull(slots);
        ArgumentNullException.ThrowIfNull(crops);
        ArgumentNullException.ThrowIfNull(worth);
        var made = new Dictionary<int, double>();
        var count = new Dictionary<int, int>();
        var available = new Dictionary<int, int>(seedsOnHand);

        // What already grows stays: pulling it out loses the harvest.
        foreach (var slot in slots.Where(static s => s.Growing && s.SeedPouchId != 0))
            Add(slot.SeedPouchId);

        // A slot whose seed has not sprouted can keep that seed without another one.
        foreach (var slot in slots.Where(static s => !s.Growing && s.SeedPouchId != 0))
            available[slot.SeedPouchId] = available.GetValueOrDefault(slot.SeedPouchId) + 1;

        var open = slots.Where(static s => !s.Growing || s.SeedPouchId == 0).ToList();
        var picked = new List<int>();
        for (var k = 0; k < open.Count; k++)
        {
            var best = 0;
            var bestGain = 0.0;
            foreach (var (seed, crop) in crops.OrderBy(static c => c.Key))
            {
                if (available.GetValueOrDefault(seed) <= 0 || !worth.TryGetValue(crop, out var w))
                    continue;
                var before = made.GetValueOrDefault(crop);
                var gain = w.Of(before + yieldPerSlot) - w.Of(before);
                if (gain > bestGain + 1e-9)
                    (best, bestGain) = (seed, gain);
            }

            if (best == 0)
                break;
            available[best]--;
            picked.Add(best);
            Add(best);
        }

        // Slots that already hold one of the chosen seeds keep it.
        var changes = new List<IslandCropChange>();
        var rest = new List<IslandCropSlot>();
        foreach (var slot in open)
        {
            if (slot.SeedPouchId != 0 && picked.Remove(slot.SeedPouchId))
                continue;
            rest.Add(slot);
        }

        for (var k = 0; k < rest.Count && k < picked.Count; k++)
            changes.Add(new IslandCropChange(rest[k].Slot, rest[k].SeedPouchId, picked[k]));
        return new IslandCropPlan(count, changes);

        void Add(int seed)
        {
            count[seed] = count.GetValueOrDefault(seed) + 1;
            if (crops.TryGetValue(seed, out var crop))
                made[crop] = made.GetValueOrDefault(crop) + yieldPerSlot;
        }
    }
}

public sealed record IslandAnimalSwap(int ReleaseKind, int CatchKind, double Gain);

/// <summary>Finds which pasture animals to trade for others.</summary>
public static class IslandPasturePlanner
{
    public static double Worth(
        IEnumerable<IslandAnimalKind> animals,
        double leavingsPerAnimal,
        IReadOnlyDictionary<int, IslandMaterialWorth> worth)
    {
        ArgumentNullException.ThrowIfNull(animals);
        ArgumentNullException.ThrowIfNull(worth);
        var amounts = new Dictionary<int, double>();
        foreach (var animal in animals)
        {
            amounts[animal.Leaving1PouchId] = amounts.GetValueOrDefault(animal.Leaving1PouchId) + leavingsPerAnimal;
            amounts[animal.Leaving2PouchId] = amounts.GetValueOrDefault(animal.Leaving2PouchId) + leavingsPerAnimal;
        }

        return amounts.Sum(a => worth.TryGetValue(a.Key, out var w) ? w.Of(a.Value) : 0);
    }

    /// <summary>The best single swaps one after the other (a catch fills an empty slot first).</summary>
    /// <param name="catchable">Kinds that can be caught.</param>
    public static IReadOnlyList<IslandAnimalSwap> Swaps(
        IReadOnlyList<IslandAnimalKind> owned,
        int slots,
        IReadOnlyList<IslandAnimalKind> catchable,
        double leavingsPerAnimal,
        IReadOnlyDictionary<int, IslandMaterialWorth> worth,
        int limit = 5)
    {
        ArgumentNullException.ThrowIfNull(owned);
        ArgumentNullException.ThrowIfNull(catchable);
        var now = owned.ToList();
        var result = new List<IslandAnimalSwap>();
        while (result.Count < limit)
        {
            var baseline = Worth(now, leavingsPerAnimal, worth);
            IslandAnimalSwap? best = null;
            var bestAt = -1;
            var fill = now.Count < slots;
            var seen = new HashSet<int>();
            for (var at = fill ? -1 : 0; at < (fill ? 0 : now.Count); at++)
            {
                if (at >= 0 && !seen.Add(now[at].Id))
                    continue;
                foreach (var kind in catchable)
                {
                    if (at >= 0 && now[at].Id == kind.Id)
                        continue;
                    var next = now.ToList();
                    if (at >= 0)
                        next[at] = kind;
                    else
                        next.Add(kind);
                    var gain = Worth(next, leavingsPerAnimal, worth) - baseline;
                    if (gain > 1e-6 && (best is null || gain > best.Gain + 1e-9))
                    {
                        best = new IslandAnimalSwap(at >= 0 ? now[at].Id : 0, kind.Id, gain);
                        bestAt = at;
                    }
                }
            }

            if (best is null)
                break;
            var caught = catchable.First(k => k.Id == best.CatchKind);
            if (bestAt >= 0)
                now[bestAt] = caught;
            else
                now.Add(caught);
            result.Add(best);
        }

        return result;
    }
}

public sealed record IslandGatherStop(float X, float Z, IReadOnlyList<IslandGatherArea> Areas, IReadOnlyDictionary<int, int> Wanted, bool Underground);

/// <summary>Orders the places to gather at: areas that share a place become one stop, then the shortest open tour.</summary>
public static class IslandGatherRoute
{
    private const int ExactLimit = 11;

    /// <param name="wanted">Pouch row → how many are missing.</param>
    public static IReadOnlyList<IslandGatherStop> Plan(
        IReadOnlyList<IslandGatherArea> areas,
        IReadOnlyDictionary<int, int> wanted,
        float startX,
        float startZ)
    {
        ArgumentNullException.ThrowIfNull(areas);
        ArgumentNullException.ThrowIfNull(wanted);
        var stops = areas
            .Where(a => wanted.GetValueOrDefault(a.PouchId) > 0)
            .GroupBy(static a => (a.X, a.Z, a.Underground))
            .Select(g => new IslandGatherStop(
                g.Key.X,
                g.Key.Z,
                g.ToArray(),
                g.GroupBy(static a => a.PouchId).ToDictionary(static p => p.Key, p => wanted[p.Key]),
                g.Key.Underground))
            .ToList();
        if (stops.Count < 2)
            return stops;
        var points = new List<(float X, float Z)> { (startX, startZ) };
        points.AddRange(stops.Select(static s => (s.X, s.Z)));
        var order = stops.Count <= ExactLimit ? Exact(points) : Local(points);
        return order.Select(i => stops[i - 1]).ToArray();
    }

    public static double Length(IEnumerable<IslandGatherStop> route, float startX, float startZ)
    {
        ArgumentNullException.ThrowIfNull(route);
        double total = 0;
        var at = (X: startX, Z: startZ);
        foreach (var stop in route)
        {
            total += Distance(at, (stop.X, stop.Z));
            at = (stop.X, stop.Z);
        }

        return total;
    }

    private static double Distance((float X, float Z) a, (float X, float Z) b)
        => Math.Sqrt(((a.X - b.X) * (double)(a.X - b.X)) + ((a.Z - b.Z) * (double)(a.Z - b.Z)));

    // Held-Karp over an open tour that starts at point 0.
    private static int[] Exact(List<(float X, float Z)> points)
    {
        var n = points.Count - 1;
        var full = (1 << n) - 1;
        var cost = new double[1 << n, n];
        var from = new int[1 << n, n];
        for (var mask = 1; mask <= full; mask++)
        {
            for (var last = 0; last < n; last++)
            {
                cost[mask, last] = double.PositiveInfinity;
                if ((mask & (1 << last)) == 0)
                    continue;
                var rest = mask & ~(1 << last);
                if (rest == 0)
                {
                    cost[mask, last] = Distance(points[0], points[last + 1]);
                    from[mask, last] = -1;
                    continue;
                }

                for (var p = 0; p < n; p++)
                {
                    if ((rest & (1 << p)) == 0)
                        continue;
                    var c = cost[rest, p] + Distance(points[p + 1], points[last + 1]);
                    if (c < cost[mask, last])
                    {
                        cost[mask, last] = c;
                        from[mask, last] = p;
                    }
                }
            }
        }

        var order = new List<int>();
        var at = Enumerable.Range(0, n).MinBy(i => cost[full, i]);
        var left = full;
        while (at >= 0)
        {
            order.Add(at + 1);
            var previous = from[left, at];
            left &= ~(1 << at);
            at = previous;
        }

        order.Reverse();
        return order.ToArray();
    }

    // Nearest neighbour, then 2-opt and moving single stops until neither helps.
    private static int[] Local(List<(float X, float Z)> points)
    {
        var left = Enumerable.Range(1, points.Count - 1).ToList();
        var tour = new List<int> { 0 };
        while (left.Count > 0)
        {
            var next = left.MinBy(i => Distance(points[tour[^1]], points[i]));
            left.Remove(next);
            tour.Add(next);
        }

        double Total(List<int> t)
        {
            double sum = 0;
            for (var i = 1; i < t.Count; i++)
                sum += Distance(points[t[i - 1]], points[t[i]]);
            return sum;
        }

        var best = Total(tour);
        bool Better(List<int> next)
        {
            var total = Total(next);
            if (total >= best - 1e-6)
                return false;
            tour = next;
            best = total;
            return true;
        }

        var changed = true;
        while (changed)
        {
            changed = false;
            for (var i = 1; i < tour.Count; i++)
            {
                for (var j = i + 1; j < tour.Count; j++)
                {
                    var next = tour.ToList();
                    next.Reverse(i, j - i + 1);
                    changed |= Better(next);
                }

                for (var j = 1; j < tour.Count; j++)
                {
                    if (i == j)
                        continue;
                    var next = tour.ToList();
                    var moved = next[i];
                    next.RemoveAt(i);
                    next.Insert(j, moved);
                    changed |= Better(next);
                }
            }
        }

        return tour.Skip(1).ToArray();
    }
}
