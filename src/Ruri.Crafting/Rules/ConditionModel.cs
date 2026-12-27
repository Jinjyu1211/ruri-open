using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Ruri.Core.Crafting;

namespace Ruri.Crafting.Rules;

/// <summary>
/// Per-condition effect model: quality/progress multipliers, durability and CP cost divisors,
/// buff extension, and the deterministic next-condition step that is locked by tests for the
/// non-expert cycle. All multiplier values are versioned data, never inline numbers.
/// </summary>
public sealed record ConditionEffectModel
{
    /// <summary>Quality multiplier per condition. Good Omen only guarantees Good next step.</summary>
    public IReadOnlyDictionary<CraftCondition, double> QualityMultipliers { get; init; } =
        new Dictionary<CraftCondition, double>
        {
            [CraftCondition.Normal] = 1d,
            [CraftCondition.Good] = 1.5d,
            [CraftCondition.Excellent] = 4d,
            [CraftCondition.Poor] = 0.5d,
            [CraftCondition.Centered] = 1d,
            [CraftCondition.Sturdy] = 1d,
            [CraftCondition.Pliant] = 1d,
            [CraftCondition.Malleable] = 1d,
            [CraftCondition.Primed] = 1d,
            [CraftCondition.GoodOmen] = 1d,
            [CraftCondition.Robust] = 1d,
        };

    /// <summary>Progress multiplier per condition (Malleable gives 1.5x).</summary>
    public IReadOnlyDictionary<CraftCondition, double> ProgressMultipliers { get; init; } =
        new Dictionary<CraftCondition, double>
        {
            [CraftCondition.Malleable] = 1.5d,
        };

    /// <summary>Conditions that halve durability consumption (Sturdy, Robust).</summary>
    public IReadOnlySet<CraftCondition> DurabilityHalvingConditions { get; init; } =
        new HashSet<CraftCondition> { CraftCondition.Sturdy, CraftCondition.Robust };

    /// <summary>Conditions that halve CP cost (Pliant).</summary>
    public IReadOnlySet<CraftCondition> CpHalvingConditions { get; init; } =
        new HashSet<CraftCondition> { CraftCondition.Pliant };

    /// <summary>Conditions that extend newly applied buff durations by this many steps (Primed +2).</summary>
    public IReadOnlyDictionary<CraftCondition, int> BuffExtensions { get; init; } =
        new Dictionary<CraftCondition, int>
        {
            [CraftCondition.Primed] = 2,
        };

    /// <summary>Success-rate bonus granted by Centered to stochastic actions.</summary>
    public IReadOnlyDictionary<CraftCondition, double> SuccessRateBonuses { get; init; } =
        new Dictionary<CraftCondition, double>
        {
            [CraftCondition.Centered] = 0.25d,
        };

    /// <summary>
    /// Deterministic next-condition step for the validated non-expert cycle and the expert
    /// chain edges that are already locked by tests. Actions that do not advance the step
    /// (Final Appraisal family, Heart and Soul) keep the current condition.
    /// </summary>
    public static CraftCondition NextDeterministic(CraftCondition from, bool skipsConditionUpdate)
    {
        if (skipsConditionUpdate)
            return from;

        return from switch
        {
            CraftCondition.Excellent => CraftCondition.Poor,
            CraftCondition.Poor => CraftCondition.Normal,
            CraftCondition.Good => CraftCondition.Normal,
            CraftCondition.GoodOmen => CraftCondition.Good,
            CraftCondition.Robust => CraftCondition.Sturdy,
            _ => CraftCondition.Normal,
        };
    }

    public double QualityMultiplier(CraftCondition condition)
        => QualityMultipliers.TryGetValue(condition, out var value) ? value : 1d;

    public double ProgressMultiplier(CraftCondition condition)
        => ProgressMultipliers.TryGetValue(condition, out var value) ? value : 1d;

    public bool HalvesDurability(CraftCondition condition)
        => DurabilityHalvingConditions.Contains(condition);

    public bool HalvesCp(CraftCondition condition)
        => CpHalvingConditions.Contains(condition);

    public int BuffExtension(CraftCondition condition)
        => BuffExtensions.TryGetValue(condition, out var value) ? value : 0;

    public double SuccessRateBonus(CraftCondition condition)
        => SuccessRateBonuses.TryGetValue(condition, out var value) ? value : 0d;
}

/// <summary>How the next condition is produced for a step-advancing action.</summary>
public enum ConditionTransitionKind
{
    /// <summary>Deterministic cycle; validated for non-expert recipes (Normal/Good/Excellent/Poor).</summary>
    DeterministicCycle,

    /// <summary>
    /// A probability matrix that models the expert condition cycle. The matrix is an explicit
    /// model and is marked pending real-client validation; it is never presented as game truth.
    /// </summary>
    ModeledMatrix,

    /// <summary>No model exists for this transition; solvers must fail closed with Unsupported.</summary>
    Unknown,
}

/// <summary>
/// Versioned condition transition model. Forced edges are deterministic, while ordinary
/// condition rolls use the player-level non-expert row or the recipe's measured expert profile.
/// </summary>
public sealed record ConditionTransitionModel
{
    /// <summary>Current non-expert row at level 63 or above.</summary>
    public static readonly IReadOnlyList<(CraftCondition Condition, double Probability)> NormalRow =
    [
        (CraftCondition.Normal, 0.71d),
        (CraftCondition.Good, 0.25d),
        (CraftCondition.Excellent, 0.04d),
    ];

    private static readonly IReadOnlyList<(CraftCondition Condition, double Probability)> LowLevelNormalRow =
    [
        (CraftCondition.Normal, 0.76d),
        (CraftCondition.Good, 0.20d),
        (CraftCondition.Excellent, 0.04d),
    ];

    /// <summary>
    /// Empirical expert-condition odds copied from Artisan's condition tracker. Each source
    /// profile was collected from at least 10,000 condition changes. The array order is:
    /// Normal, Good, Excellent, Poor, Centered, Sturdy, Pliant, Malleable, Primed,
    /// Good Omen, Robust.
    /// </summary>
    private static readonly IReadOnlyDictionary<ushort, IReadOnlyList<(CraftCondition Condition, double Probability)>> ExpertProfiles =
        new Dictionary<ushort, IReadOnlyList<(CraftCondition, double)>>
        {
            [0] = Row(1d, 0d, 0d, 0d, 0d, 0d, 0d, 0d, 0d, 0d, 0d),
            [115] = Row(0.46d, 0.12d, 0d, 0d, 0.15d, 0.15d, 0.12d, 0d, 0d, 0d, 0d),
            [483] = Row(0.37d, 0.12d, 0d, 0d, 0d, 0.15d, 0.12d, 0.12d, 0.12d, 0d, 0d),
            [499] = Row(0.30d, 0.12d, 0d, 0d, 0.13d, 0.10d, 0.10d, 0.10d, 0.15d, 0d, 0d),
            [435] = Row(0.40d, 0.12d, 0d, 0d, 0.12d, 0.12d, 0d, 0.12d, 0.12d, 0d, 0d),
            [995] = Row(0.32d, 0.04d, 0d, 0d, 0d, 0.15d, 0.10d, 0.12d, 0.15d, 0.12d, 0d),
            [627] = Row(0.42d, 0.04d, 0d, 0d, 0.15d, 0.15d, 0.12d, 0d, 0d, 0.12d, 0d),
            [1011] = Row(0.22d, 0.12d, 0d, 0d, 0.12d, 0.12d, 0.10d, 0.10d, 0.12d, 0.10d, 0d),
            [19] = Row(0.48d, 0.12d, 0d, 0d, 0.40d, 0d, 0d, 0d, 0d, 0d, 0d),
            [67] = Row(0.48d, 0.12d, 0d, 0d, 0d, 0d, 0.40d, 0d, 0d, 0d, 0d),
            [35] = Row(0.48d, 0.12d, 0d, 0d, 0d, 0.40d, 0d, 0d, 0d, 0d, 0d),
            [515] = Row(0.68d, 0.02d, 0d, 0d, 0d, 0d, 0d, 0d, 0d, 0.30d, 0d),
            [259] = Row(0.48d, 0.12d, 0d, 0d, 0d, 0d, 0d, 0d, 0.40d, 0d, 0d),
            [131] = Row(0.48d, 0.12d, 0d, 0d, 0d, 0d, 0d, 0.40d, 0d, 0d, 0d),
            [1363] = Row(0.45d, 0.12d, 0d, 0d, 0.13d, 0d, 0.10d, 0d, 0.12d, 0d, 0.08d),
            [1491] = Row(0.25d, 0.17d, 0d, 0d, 0.12d, 0d, 0.11d, 0.15d, 0.10d, 0d, 0.10d),
            [243] = Row(0.30d, 0.12d, 0d, 0d, 0.19d, 0.12d, 0.15d, 0.12d, 0d, 0d, 0d),
            [1459] = Row(0.32d, 0.12d, 0d, 0d, 0.15d, 0.10d, 0d, 0.12d, 0.14d, 0d, 0.05d),
            [1523] = Row(0.20d, 0.12d, 0d, 0d, 0.15d, 0.08d, 0.15d, 0.10d, 0.10d, 0d, 0.10d),
        };

    /// <summary>Compatibility view of the default (ConditionsFlag 1491) expert profile.</summary>
    public static readonly IReadOnlyDictionary<CraftCondition, IReadOnlyList<(CraftCondition Condition, double Probability)>> ExpertRows =
        BuildExpertRows(ExpertProfiles[1491]);

    public ConditionTransitionKind Kind { get; init; }

    public bool IsExpert { get; init; }

    /// <summary>The RecipeLevelTable ConditionsFlag selected for this expert model.</summary>
    public ushort? ConditionsFlag { get; init; }

    private IReadOnlyList<(CraftCondition Condition, double Probability)>? RandomRow { get; init; }

    /// <summary>
    /// Returns the possible next conditions and their probabilities for a step-advancing
    /// action. Returns null when the transition is unknown for this ruleset.
    /// </summary>
    public IReadOnlyList<(CraftCondition Condition, double Probability)>? EnumerateNextConditions(
        CraftCondition from)
    {
        if (Kind == ConditionTransitionKind.Unknown)
            return null;

        if (Kind == ConditionTransitionKind.DeterministicCycle)
        {
            if (IsExpert || RandomRow == null)
                return null;

            return from switch
            {
                CraftCondition.Normal => RandomRow,
                CraftCondition.Good => [(CraftCondition.Normal, 1d)],
                CraftCondition.Excellent => [(CraftCondition.Poor, 1d)],
                CraftCondition.Poor => [(CraftCondition.Normal, 1d)],
                _ => null,
            };
        }

        if (!IsExpert || RandomRow == null)
            return null;

        IReadOnlyList<(CraftCondition Condition, double Probability)>? row = from switch
        {
            CraftCondition.Excellent => [(CraftCondition.Poor, 1d)],
            CraftCondition.Poor => [(CraftCondition.Normal, 1d)],
            CraftCondition.GoodOmen => [(CraftCondition.Good, 1d)],
            CraftCondition.Robust => [(CraftCondition.Sturdy, 1d)],
            _ => RandomRow,
        };

        if (row == null)
            return null;

        var total = row.Sum(entry => entry.Probability);
        if (Math.Abs(total - 1d) > 1e-9)
            return null;
        return row;
    }

    public static ConditionTransitionModel NonExpert(int statLevel = 100)
        => new()
        {
            Kind = ConditionTransitionKind.DeterministicCycle,
            IsExpert = false,
            RandomRow = statLevel >= 63 ? NormalRow : LowLevelNormalRow,
        };

    /// <summary>Compatibility factory using the common ConditionsFlag 1491 profile.</summary>
    public static ConditionTransitionModel ExpertModeled()
        => ExpertModeled(1491);

    public static ConditionTransitionModel ExpertModeled(ushort conditionsFlag)
        => TryExpertModeled(conditionsFlag, out var model)
            ? model
            : Unavailable(isExpert: true);

    public static bool TryExpertModeled(ushort conditionsFlag, out ConditionTransitionModel model)
    {
        if (!ExpertProfiles.TryGetValue(conditionsFlag, out var profile))
        {
            model = Unavailable(isExpert: true);
            return false;
        }

        model = new ConditionTransitionModel
        {
            Kind = ConditionTransitionKind.ModeledMatrix,
            IsExpert = true,
            ConditionsFlag = conditionsFlag,
            RandomRow = profile,
        };
        return true;
    }

    public static ConditionTransitionModel Unavailable(bool isExpert = false)
        => new() { Kind = ConditionTransitionKind.Unknown, IsExpert = isExpert };

    public static string DescribeKind(ConditionTransitionKind kind) => kind switch
    {
        ConditionTransitionKind.DeterministicCycle => "DeterministicCycle(validated non-expert)",
        ConditionTransitionKind.ModeledMatrix => "ModeledMatrix(pending validation)",
        _ => "Unknown",
    };

    private static IReadOnlyList<(CraftCondition Condition, double Probability)> Row(
        params double[] probabilities)
    {
        var conditions = new[]
        {
            CraftCondition.Normal,
            CraftCondition.Good,
            CraftCondition.Excellent,
            CraftCondition.Poor,
            CraftCondition.Centered,
            CraftCondition.Sturdy,
            CraftCondition.Pliant,
            CraftCondition.Malleable,
            CraftCondition.Primed,
            CraftCondition.GoodOmen,
            CraftCondition.Robust,
        };

        if (probabilities.Length != conditions.Length)
            throw new ArgumentException("Expert condition profile must contain exactly 11 probabilities.", nameof(probabilities));

        return conditions
            .Zip(probabilities, (condition, probability) => (condition, probability))
            .Where(entry => entry.probability > 0d)
            .Select(entry => (entry.condition, entry.probability))
            .ToArray();
    }

    private static IReadOnlyDictionary<CraftCondition, IReadOnlyList<(CraftCondition Condition, double Probability)>> BuildExpertRows(
        IReadOnlyList<(CraftCondition Condition, double Probability)> profile)
        => Enum.GetValues<CraftCondition>().ToDictionary(
            condition => condition,
            condition => (IReadOnlyList<(CraftCondition, double)>)(condition switch
            {
                CraftCondition.Excellent => [(CraftCondition.Poor, 1d)],
                CraftCondition.Poor => [(CraftCondition.Normal, 1d)],
                CraftCondition.GoodOmen => [(CraftCondition.Good, 1d)],
                CraftCondition.Robust => [(CraftCondition.Sturdy, 1d)],
                _ => profile,
            }));
}
