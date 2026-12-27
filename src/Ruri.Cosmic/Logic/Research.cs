using Ruri.Cosmic.Config;
using Ruri.Cosmic.Data;

namespace Ruri.Cosmic.Logic;

public readonly record struct ResearchXp(byte Type, int Current, int Needed, int Max);

/// <summary>Cosmic tool research state of one job (read from the research module).</summary>
public sealed record ResearchInfo(byte Job, byte Stage, byte NextStage, IReadOnlyList<ResearchXp> Types)
{
    public static ResearchInfo Empty(byte job) => new(job, 0, 0, []);

    public bool IsKnown => Types.Count > 0;

    /// <summary>Stage below the planet cap and every type has reached its requirement.</summary>
    public bool CanTurnIn => IsKnown && Stage < NextStage && Types.All(t => t.Current >= t.Needed);

    /// <summary>At the planet cap and every type is full.</summary>
    public bool IsMaxed => IsKnown && Stage == NextStage && Types.All(t => t.Current >= t.Max);

    public bool AtCap => Stage == NextStage;

    public static byte CapNextStage(byte stage, byte planetMax) => (byte)Math.Min(stage + 1, planetMax);
}

/// <summary>One mission's place in the research ranking: its score, useful data per minute, and the estimates behind it.</summary>
public readonly record struct ResearchRank(MissionInfo Mission, double Score, double DataPerMinute, double Multiplier, double Seconds)
{
    public override string ToString() => $"{Mission.Name}({DataPerMinute:0.0}/分，×{Multiplier:0.0}，{Seconds:0}秒)";
}

public static class ResearchMath
{
    /// <summary>Completions the estimates look at: ratings from before a gear or quality change should not linger.</summary>
    private const int RecentCompletions = 5;

    /// <summary>Weight of the expectation against the recent completions.</summary>
    private const double PriorWeight = 2;

    /// <summary>EX and EX+ missions are a last resort until the preflight proves their quality.</summary>
    private const double UnprovenExMultiplier = 0.2;

    /// <summary>
    /// The newest completions that say something about the next one: crafts from before quality was
    /// aimed for (or of completion-only settings) do not.
    /// </summary>
    private static CompletionRecord[] Recent(MissionInfo m, MissionStats? stats)
        => stats is null
            ? []
            : stats.Records.Where(r => r.Seconds > 0 && (!m.HasCrafterJob || m.IsDualClass || r.Aimed)).TakeLast(RecentCompletions).ToArray();

    /// <summary>
    /// Expected rating multiplier (research data scales 5/4/1 with gold/silver/bronze; red alerts are
    /// not scaled): what the craft preflight proved, else gold for ranks D–A, blended with ruri's
    /// recent turn-ins; attempts that ended without a rating count as zero.
    /// </summary>
    public static double ExpectedMultiplier(MissionInfo m, MissionSettings? settings, Func<uint, int?> proven)
    {
        var fromCraft = m.HasCrafterJob && !m.IsDualClass ? CraftQuality.ProvenMultiplier(m, settings, proven) : null;
        // Proven impossible to rate with these stats: neither history nor hope changes that.
        if (fromCraft is 0)
            return 0;
        var failed = settings?.Stats.FailedInARow ?? 0;
        if (m.IsCritical)
            return PriorWeight / (PriorWeight + failed);
        var prior = fromCraft ?? (m.Rank >= 5 ? UnprovenExMultiplier : CraftQuality.GoldMultiplier);
        var recent = Recent(m, settings?.Stats);
        var sum = prior * PriorWeight + recent.Sum(static r => r.Tier switch
        {
            TurnInTier.Gold or TurnInTier.SequenceGold => CraftQuality.GoldMultiplier,
            TurnInTier.Silver => CraftQuality.SilverMultiplier,
            TurnInTier.Bronze or TurnInTier.Critical or TurnInTier.Master => CraftQuality.BronzeMultiplier,
            _ => 0d,
        });
        return sum / (PriorWeight + recent.Length + failed);
    }

    /// <summary>
    /// Expected seconds per mission: median of the recent completions; without any, crafting counts
    /// its crafts (about 45 s each with quality) and everything else half the time limit or 5 minutes.
    /// </summary>
    public static double ExpectedSeconds(MissionInfo m, MissionStats? stats)
    {
        var sorted = Recent(m, stats).Select(static r => r.Seconds).Order().ToArray();
        if (sorted.Length > 0)
            return sorted[sorted.Length / 2];
        if (m.HasCrafterJob && !m.IsDualClass && CraftQuality.CraftCount(m) is var crafts and > 0)
            return (m.IsCritical ? 80 : 20) + 45.0 * crafts;
        return m.TimeLimitSeconds > 0 ? m.TimeLimitSeconds / 2.0 : 300;
    }

    /// <summary>
    /// Data still useful per type: up to the next stage's requirement, or at the cap up to the
    /// maximum. Types that are already full are left out.
    /// </summary>
    public static Dictionary<byte, int> Gaps(ResearchInfo info)
    {
        var gaps = new Dictionary<byte, int>();
        foreach (var type in info.Types)
        {
            var gap = (info.AtCap ? type.Max : type.Needed) - type.Current;
            if (gap > 0)
                gaps[type.Type] = gap;
        }

        if (gaps.Count > 0)
            return gaps;
        foreach (var type in info.Types)
            if (type.Max > type.Current)
                gaps[type.Type] = type.Max - type.Current;
        // Everything full and still running (no hand-in): any mission that gives the highest type.
        if (gaps.Count == 0 && info.Types.Count > 0)
            gaps[info.Types[^1].Type] = 1;
        return gaps;
    }

    /// <summary>
    /// Missions by the time they save, best first. Every open type has a price: the minutes one unit
    /// costs at the best rate any mission of the pool offers, weighted by how long that type alone
    /// would still take. So the type that decides when the stage is done (usually the highest one) counts
    /// most, one that fills on the way counts little, and data beyond the requirement counts nothing.
    /// </summary>
    public static IReadOnlyList<ResearchRank> Rank(
        ResearchInfo info,
        IEnumerable<MissionInfo> pool,
        Func<MissionInfo, bool> available,
        Func<ushort, MissionSettings?> settings,
        Func<uint, int?> proven)
    {
        var gaps = Gaps(info);
        var estimates = new List<(MissionInfo Mission, double Multiplier, double Seconds)>();
        var bestRate = new Dictionary<byte, double>();
        foreach (var m in pool)
        {
            if (!m.Research.Any(r => gaps.ContainsKey(r.Type)))
                continue;
            var own = settings(m.Id);
            var multiplier = ExpectedMultiplier(m, own, proven);
            if (multiplier <= 0)
                continue;
            var seconds = Math.Max(MinSeconds, ExpectedSeconds(m, own?.Stats));
            estimates.Add((m, multiplier, seconds));
            foreach (var r in m.Research)
                if (gaps.ContainsKey(r.Type))
                    bestRate[r.Type] = Math.Max(bestRate.GetValueOrDefault(r.Type), r.Amount * multiplier * 60 / seconds);
        }

        var minutesLeft = gaps.Where(g => bestRate.GetValueOrDefault(g.Key) > 0).ToDictionary(g => g.Key, g => g.Value / bestRate[g.Key]);
        var longest = minutesLeft.Count == 0 ? 0 : minutesLeft.Values.Max();
        var ranked = new List<ResearchRank>();
        foreach (var (m, multiplier, seconds) in estimates)
        {
            if (!available(m))
                continue;
            double useful = 0, saved = 0;
            foreach (var r in m.Research)
            {
                if (!minutesLeft.TryGetValue(r.Type, out var left))
                    continue;
                var gain = Math.Min(r.Amount * multiplier, gaps[r.Type]);
                useful += gain;
                saved += gain / bestRate[r.Type] * (left / longest);
            }

            ranked.Add(new(m, saved * 60 / seconds, useful * 60 / seconds, multiplier, seconds));
        }

        return ranked.OrderByDescending(static r => r.Score).ThenBy(static r => r.Mission.Id).ToArray();
    }

    /// <summary>Shortest mission time the ranking believes (a record can be nearly zero after a reload).</summary>
    private const double MinSeconds = 30;
}
