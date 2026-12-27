using System.Text.Json;
using Ruri.Cosmic.Config;

namespace Ruri.Cosmic.Data;

/// <summary>
/// Class-score base values per mission (the score a Bronze turn-in grants). Ruri keeps its own
/// table as JSON (<c>{"missions":{"123":45}}</c>), filled from learned turn-ins; nothing is
/// copied from the upstream CSV. Priority: table value (non-zero) &gt; learned (0 &lt; x &lt; 1000) &gt; 0.
/// </summary>
public sealed class MissionScoreTable
{
    private readonly Dictionary<ushort, int> _table;

    public MissionScoreTable(IReadOnlyDictionary<ushort, int>? table = null)
        => _table = table?.ToDictionary(kv => kv.Key, kv => kv.Value) ?? [];

    public int Count => _table.Count;

    public static MissionScoreTable Parse(string json)
    {
        var table = new Dictionary<ushort, int>();
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        if (doc.RootElement.ValueKind == JsonValueKind.Object
            && doc.RootElement.TryGetProperty("missions", out var missions)
            && missions.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in missions.EnumerateObject())
            {
                if (ushort.TryParse(p.Name, out var id) && p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt32(out var score) && score >= 0)
                    table[id] = score;
            }
        }

        return new MissionScoreTable(table);
    }

    public static string Serialize(IReadOnlyDictionary<ushort, int> scores)
        => JsonSerializer.Serialize(new { missions = scores.OrderBy(kv => kv.Key).ToDictionary(kv => kv.Key.ToString(), kv => kv.Value) },
            new JsonSerializerOptions { WriteIndented = true });

    /// <summary>Merge another table on top (e.g. a user override file).</summary>
    public void Overlay(MissionScoreTable other)
    {
        foreach (var (k, v) in other._table)
            _table[k] = v;
    }

    public int ClassScore(ushort missionId, IReadOnlyDictionary<ushort, int> learned)
    {
        if (_table.TryGetValue(missionId, out var v) && v != 0)
            return v;
        if (learned.TryGetValue(missionId, out var l) && l is > 0 and < 1000)
            return l;
        return 0;
    }

    /// <summary>
    /// Learning after a turn-in: (after - before) / tier multiplier. Valid values (0..1000) are stored,
    /// anything else removes the learned entry. Returns the stored value or null.
    /// </summary>
    public static int? Learn(IDictionary<ushort, int> learned, ushort missionId, long before, long after, TurnInTier tier)
    {
        if (before < 0 || after < before)
            return null;
        var value = (int)((after - before) / CosmicRules.TierMultiplier(tier));
        if (value is > 0 and < 1000)
        {
            learned[missionId] = value;
            return value;
        }

        learned.Remove(missionId);
        return null;
    }

    /// <summary>Developer export: missions with a Bronze threshold but no score, Bronze used as placeholder.</summary>
    public IReadOnlyDictionary<ushort, int> MissingPlaceholders(MissionCatalog catalog)
        => catalog.All.Where(m => !_table.ContainsKey(m.Id) && m.BronzeScore != 0)
            .ToDictionary(m => m.Id, m => (int)m.BronzeScore);
}

/// <summary>Per-mission timing statistics and per-minute yields.</summary>
public static class MissionStatistics
{
    public static void RecordCompletion(MissionStats stats, double seconds, TurnInTier tier, int historyLimit, bool aimed = false)
    {
        stats.Records.Add(new CompletionRecord { Seconds = seconds, Tier = tier, Aimed = aimed });
        stats.FailedInARow = 0;
        switch (tier)
        {
            case TurnInTier.Bronze: stats.Bronze++; break;
            case TurnInTier.Silver: stats.Silver++; break;
            case TurnInTier.Gold or TurnInTier.SequenceGold: stats.Gold++; break;
            case TurnInTier.Critical: stats.Critical++; break;
            case TurnInTier.Master: stats.Master++; break;
        }

        stats.Completed++;
        stats.Attempts++;
        if (historyLimit > 0)
        {
            foreach (var group in stats.Records.GroupBy(r => r.Tier).ToArray())
            {
                var excess = group.Count() - historyLimit;
                foreach (var old in group.Take(Math.Max(0, excess)).ToArray())
                    stats.Records.Remove(old);
            }
        }
    }

    public static void RecordAbandon(MissionStats stats)
    {
        stats.Attempts++;
        stats.FailedInARow++;
    }

    public static void Reset(MissionStats stats)
    {
        stats.Completed = stats.Bronze = stats.Silver = stats.Gold = stats.Critical = stats.Master = stats.Attempts = stats.FailedInARow = 0;
        stats.AimMax = false;
        stats.Records.Clear();
    }

    public static double? AverageSeconds(MissionStats stats, TurnInTier? tier = null)
    {
        var list = tier == null ? stats.Records : stats.Records.Where(r => r.Tier == tier).ToList();
        return list.Count == 0 ? null : list.Average(r => r.Seconds);
    }

    public static double? BestSeconds(MissionStats stats)
        => stats.Records.Count == 0 ? null : stats.Records.Min(r => r.Seconds);

    /// <summary>Yield per minute = 60 * base * multiplier / average seconds.</summary>
    public static double PerMinute(double baseValue, TurnInTier tier, double? avgSeconds)
    {
        if (avgSeconds is not > 0 || baseValue <= 0)
            return 0;
        var mult = tier is TurnInTier.Critical or TurnInTier.Master ? 1 : CosmicRules.TierMultiplier(tier);
        return 60.0 * baseValue * mult / avgSeconds.Value;
    }

    /// <summary>Tiers that count for a mission: critical only Critical, master only Master.</summary>
    public static IEnumerable<TurnInTier> TiersFor(MissionInfo m)
    {
        if (m.IsCritical)
            return [TurnInTier.Critical];
        if (m.IsMaster)
            return [TurnInTier.Master];
        return [TurnInTier.Bronze, TurnInTier.Silver, TurnInTier.Gold];
    }

    /// <summary>Best SPM over the mission's tiers (critical/master use the overall average time).</summary>
    public static (TurnInTier Tier, double Value) BestScorePerMinute(MissionInfo m, MissionStats stats, int classScore)
    {
        var best = (TurnInTier.None, 0.0);
        foreach (var tier in TiersFor(m))
        {
            var avg = tier is TurnInTier.Critical or TurnInTier.Master ? AverageSeconds(stats) : AverageSeconds(stats, tier);
            var v = PerMinute(classScore, tier, avg);
            if (v > best.Item2)
                best = (tier, v);
        }

        return best;
    }

    /// <summary>
    /// Sequence-gold SPM for a chained mission: sum of Gold base values over the chain up to the
    /// mission divided by the sum of Gold average times; 0 if any link has no Gold record.
    /// </summary>
    public static double SequenceGoldPerMinute(MissionInfo m, Func<ushort, MissionStats?> stats, Func<ushort, int> classScore)
    {
        if (m.Predecessors.Length == 0)
            return 0;
        double totalValue = 0, totalSeconds = 0;
        foreach (var id in m.Predecessors.Append(m.Id))
        {
            var s = stats(id);
            var avg = s == null ? null : AverageSeconds(s, TurnInTier.Gold);
            if (avg is not > 0)
                return 0;
            totalValue += classScore(id) * 5.0;
            totalSeconds += avg.Value;
        }

        return totalSeconds <= 0 ? 0 : 60.0 * totalValue / totalSeconds;
    }
}
