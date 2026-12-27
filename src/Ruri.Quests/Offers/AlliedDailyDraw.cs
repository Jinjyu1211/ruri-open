using System;
using System.Collections.Generic;
using System.Linq;

namespace Ruri.Quests.Offers;

/// <summary>
/// The dailies an allied society offers today, as the game draws them from the day's seed
///.
/// </summary>
public static class AlliedDailyDraw
{
    private const byte ExclusivePool = 3;
    private const int PerNpc = 3;

    /// <param name="dailies">All repeatable quests of one society.</param>
    /// <param name="rankedUp">The society's rank just went up: its dailies come from the new rank only.</param>
    public static IReadOnlyList<ushort> Offered(IEnumerable<QuestOffer> dailies, byte seed, int rank, bool rankedUp)
    {
        ArgumentNullException.ThrowIfNull(dailies);
        if (rank <= 0)
            return [];
        return dailies
            .GroupBy(static quest => quest.Issuer)
            .SelectMany(npc => Draw(
                npc.OrderBy(static quest => quest.DailyPool == ExclusivePool).ThenBy(static quest => quest.Id).ToArray(),
                seed, rank, rankedUp))
            .ToArray();
    }

    private static IEnumerable<ushort> Draw(IReadOnlyList<QuestOffer> quests, byte seed, int rank, bool rankedUp)
    {
        var outranksAll = quests.All(quest => rank > quest.TribeRank);
        var eligible = quests.Where(quest => rankedUp ? quest.TribeRank == rank : quest.TribeRank <= rank).ToArray();
        if (eligible.Length == 0)
            return [];
        var random = new DrawRandom(seed);
        var picked = new List<int>();
        var pool = eligible.Length;
        if (!outranksAll)
        {
            var exclusive = Array.FindIndex(eligible, static quest => quest.DailyPool == ExclusivePool);
            if (exclusive >= 0)
            {
                picked.Add(exclusive + random.Next(eligible.Length - exclusive));
                pool = exclusive;
            }
        }

        for (var count = Math.Min(pool, PerNpc); picked.Count < count;)
        {
            var index = random.Next(pool);
            while (picked.Contains(index))
                index = (index + 1) % pool;
            picked.Add(index);
        }

        return picked.Select(index => eligible[index].Id).ToArray();
    }

    private sealed class DrawRandom(byte seed)
    {
        private uint _s0 = seed;
        private uint _s1;
        private uint _s2;
        private uint _s3;

        public int Next(int range)
        {
            var mixed = _s0 ^ (_s0 << 11);
            var next = _s1 ^ mixed ^ ((mixed ^ (_s1 >> 11)) >> 8);
            (_s0, _s1, _s2, _s3) = (_s3, next, _s1, _s2);
            return (int)(next % (uint)range);
        }
    }
}
