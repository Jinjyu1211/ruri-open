using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Ruri.Core.Crafting;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;

namespace Ruri.Crafting.Solvers;

/// <summary>
/// Thread-safe bounded LRU cache for solver results. Keys cover recipe stats, player stats,
/// the full step-state key, goal, risk profile, budgets, ruleset fingerprint and algorithm
/// version, so a cache entry can never be reused across rule versions, stats, recipes or
/// limited-use resource states. Values are treated as immutable.
/// </summary>
public sealed class SolverCache
{
    private readonly int _capacity;
    private readonly object _sync = new();
    private readonly Dictionary<string, LinkedListNode<CacheEntry>> _map;
    private readonly LinkedList<CacheEntry> _lru;

    public SolverCache(int capacity = 64)
    {
        _capacity = Math.Max(1, capacity);
        _map = new Dictionary<string, LinkedListNode<CacheEntry>>(StringComparer.Ordinal);
        _lru = new LinkedList<CacheEntry>();
    }

    public int Count
    {
        get
        {
            lock (_sync)
                return _map.Count;
        }
    }

    /// <summary>Test-only key dump.</summary>
    public IReadOnlyList<string> Keys
    {
        get
        {
            lock (_sync)
                return _map.Keys.ToList();
        }
    }

    public bool TryGet(string key, out SolverResult result)
    {
        lock (_sync)
        {
            if (_map.TryGetValue(key, out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                result = node.Value.Result;
                return true;
            }

            result = null!;
            return false;
        }
    }

    public void Set(string key, SolverResult result)
    {
        lock (_sync)
        {
            if (_map.TryGetValue(key, out var node))
            {
                node.Value = node.Value with { Result = result };
                _lru.Remove(node);
                _lru.AddFirst(node);
                return;
            }

            var entry = new CacheEntry(key, result);
            var newNode = _lru.AddFirst(entry);
            _map[key] = newNode;

            while (_lru.Count > _capacity)
            {
                var last = _lru.Last!;
                _lru.RemoveLast();
                _map.Remove(last.Value.Key);
            }
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _map.Clear();
            _lru.Clear();
        }
    }

    /// <summary>
    /// Canonical cache key for one solve request. Includes every input that can change the
    /// outcome; the ruleset fingerprint and algorithm version make cross-version reuse
    /// impossible.
    /// </summary>
    public static string BuildKey(
        CraftContext context,
        StepState state,
        SolverOptions options,
        string algorithm)
    {
        var craft = context.Craft;
        var stateKey = CraftStateKey.From(state);
        var builder = new StringBuilder(256);
        builder.Append(algorithm).Append('|');
        builder.Append(craft.RecipeId).Append('|');
        builder.Append(craft.ClassJobId).Append('|');
        builder.Append(craft.InitialQuality).Append('|');
        builder.Append(craft.CraftDurability).Append('|');
        builder.Append(craft.CraftProgress).Append('|');
        builder.Append(craft.CraftQualityMax).Append('|');
        builder.Append(craft.CraftProgressDivider).Append('|');
        builder.Append(craft.CraftProgressModifier).Append('|');
        builder.Append(craft.CraftQualityDivider).Append('|');
        builder.Append(craft.CraftQualityModifier).Append('|');
        builder.Append(craft.CraftLevel).Append('|');
        builder.Append(craft.StatCraftsmanship).Append('|');
        builder.Append(craft.StatControl).Append('|');
        builder.Append(craft.StatCP).Append('|');
        builder.Append(craft.StatLevel).Append('|');
        builder.Append(craft.Specialist ? 1 : 0).Append('|');
        builder.Append(craft.HasEnhancedGoodCondition ? 1 : 0).Append('|');
        builder.Append(craft.UnlockedManipulation ? 1 : 0).Append('|');
        builder.Append(craft.RequireHq ? 1 : 0).Append('|');
        builder.Append(craft.CanHq ? 1 : 0).Append('|');
        builder.Append(craft.IsCollectable ? 1 : 0).Append('|');
        builder.Append(craft.RequiredQuality).Append('|');
        builder.Append(craft.LiveQualityTarget).Append('|');
        builder.Append(craft.IsExpert ? 1 : 0).Append('|');
        builder.Append(craft.ConditionFlags).Append('|');

        builder.Append(state.SteadyHandSteps).Append('|');
        builder.Append(state.SteadyHandLeft).Append('|');
        builder.Append(state.MaterialMiracleLeft).Append('|');
        builder.Append(state.MaterialMiracleMs).Append('|');
        builder.Append(stateKey.Index).Append('|');
        builder.Append(stateKey.Durability).Append('|');
        builder.Append(stateKey.Progress).Append('|');
        builder.Append(stateKey.Quality).Append('|');
        builder.Append(stateKey.RemainingCp).Append('|');
        builder.Append((int)stateKey.Condition).Append('|');
        builder.Append(stateKey.CarefulObservationLeft).Append('|');
        builder.Append(stateKey.HeartAndSoulAvailable ? 1 : 0).Append('|');
        builder.Append(stateKey.HasHeartAndSoul ? 1 : 0).Append('|');
        builder.Append(stateKey.TrainedPerfectionAvailable ? 1 : 0).Append('|');
        builder.Append(stateKey.HasTrainedPerfection ? 1 : 0).Append('|');
        builder.Append(stateKey.QuickInnovationAvailable ? 1 : 0).Append('|');
        builder.Append(stateKey.ExpedienceSteps).Append('|');
        builder.Append((int)stateKey.PreviousAction).Append('|');
        builder.Append(stateKey.WasteNotSteps).Append('|');
        builder.Append(stateKey.ManipulationSteps).Append('|');
        builder.Append(stateKey.InnerQuietStacks).Append('|');
        builder.Append(stateKey.VenerationSteps).Append('|');
        builder.Append(stateKey.InnovationSteps).Append('|');
        builder.Append(stateKey.GreatStridesSteps).Append('|');
        builder.Append(stateKey.FinalAppraisalSteps).Append('|');
        builder.Append(stateKey.MuscleMemorySteps).Append('|');

        builder.Append((int)options.Goal.Kind).Append('|');
        builder.Append(options.Goal.QualityThreshold?.ToString(CultureInfo.InvariantCulture) ?? "-").Append('|');
        builder.Append((int)options.RiskProfile).Append('|');
        builder.Append(options.BeamWidth).Append('|');
        builder.Append(options.MaxDepth).Append('|');
        builder.Append(options.MaxExpandedNodes).Append('|');
        builder.Append(options.TimeBudget.Ticks).Append('|');
        builder.Append(options.PreferCompletionMargin ? 1 : 0).Append('|');
        builder.Append(options.EnableLiveRecovery ? 1 : 0).Append('|');
        builder.Append(options.AllowStochastic ? 1 : 0).Append('|');
        builder.Append(options.PreferProbabilityAnalysis ? 1 : 0).Append('|');
        builder.Append(options.ProbabilityCutoff.ToString("R", CultureInfo.InvariantCulture)).Append('|');
        builder.Append(options.AggressiveCompletionFloor.ToString("R", CultureInfo.InvariantCulture)).Append('|');
        builder.Append(options.ExpertTreeMaxDepth).Append('|');
        builder.Append(options.ExpertTreeMaxNodes).Append('|');
        builder.Append(options.MonteCarloRounds).Append('|');
        builder.Append(options.Seed).Append('|');
        builder.Append(context.Ruleset.Version.Fingerprint).Append('|');
        builder.Append(context.Ruleset.AlgorithmVersion);
        return builder.ToString();
    }

    private sealed record CacheEntry(string Key, SolverResult Result);
}
