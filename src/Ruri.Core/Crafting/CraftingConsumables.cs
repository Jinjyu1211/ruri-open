using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Ruri.Core.Crafting;

public enum CraftingConsumableKind
{
    Food,
    Medicine,
}

public enum CraftingStat
{
    Craftsmanship,
    Control,
    CraftingPoints,
}

public readonly record struct PlayerCraftingStats(
    int Craftsmanship,
    int Control,
    int CraftingPoints)
{
    public int Get(CraftingStat stat) => stat switch
    {
        CraftingStat.Craftsmanship => Craftsmanship,
        CraftingStat.Control => Control,
        CraftingStat.CraftingPoints => CraftingPoints,
        _ => throw new ArgumentOutOfRangeException(nameof(stat), stat, null),
    };
}

public sealed record CraftingStatBonus(
    CraftingStat Stat,
    int Percent,
    int Maximum)
{
    public int EffectiveBonus(int baseValue)
    {
        if (baseValue <= 0 || Maximum <= 0)
            return 0;

        var percentageBonus = Percent > 0
            ? checked((int)((long)baseValue * Percent / 100))
            : Maximum;
        return Math.Min(Maximum, percentageBonus);
    }
}

public sealed record CraftingConsumableCandidate(
    uint ItemId,
    string Name,
    CraftingConsumableKind Kind,
    bool IsHq,
    IReadOnlyList<CraftingStatBonus> Bonuses,
    ushort StatusParam);

public readonly record struct CraftingConsumableActionState(
    bool CanUse,
    bool IsConfirmed,
    string Detail);

public readonly record struct CraftingConsumableUseResult(
    bool Success,
    bool Accepted,
    bool Confirmed,
    int UseAttempts,
    string Detail);

public static class CraftingConsumableUsePolicy
{
    private static readonly TimeSpan FoodReadyTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MedicineReadyTimeout = TimeSpan.FromSeconds(45);

    public static TimeSpan GetReadyTimeout(CraftingConsumableKind kind) => kind switch
    {
        CraftingConsumableKind.Food => FoodReadyTimeout,
        CraftingConsumableKind.Medicine => MedicineReadyTimeout,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    public static int GetReadyPollLimit(
        CraftingConsumableKind kind,
        TimeSpan pollInterval)
    {
        if (pollInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(pollInterval));

        return Math.Max(
            1,
            checked((int)Math.Ceiling(
                GetReadyTimeout(kind).TotalMilliseconds / pollInterval.TotalMilliseconds)));
    }
}

public static class CraftingConsumableUseCoordinator
{
    public static async Task<CraftingConsumableUseResult> ExecuteAsync(
        Func<CancellationToken, Task<CraftingConsumableActionState>> readState,
        Func<CancellationToken, Task<bool>> tryUse,
        Func<TimeSpan, CancellationToken, Task> delay,
        TimeSpan pollInterval,
        int maxUsePolls,
        int maxConfirmationPolls,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(readState);
        ArgumentNullException.ThrowIfNull(tryUse);
        ArgumentNullException.ThrowIfNull(delay);
        if (pollInterval < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(pollInterval));
        if (maxUsePolls <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxUsePolls));
        if (maxConfirmationPolls <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxConfirmationPolls));

        var useAttempts = 0;
        var lastState = default(CraftingConsumableActionState);
        var accepted = false;

        for (var poll = 0; poll < maxUsePolls; poll++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lastState = await readState(cancellationToken).ConfigureAwait(false);
            if (lastState.IsConfirmed)
            {
                return new CraftingConsumableUseResult(
                    true, false, true, useAttempts, lastState.Detail);
            }

            if (lastState.CanUse)
            {
                useAttempts++;
                accepted = await tryUse(cancellationToken).ConfigureAwait(false);
                if (accepted)
                    break;
            }

            if (poll + 1 < maxUsePolls)
                await delay(pollInterval, cancellationToken).ConfigureAwait(false);
        }

        if (!accepted)
        {
            return new CraftingConsumableUseResult(
                false, false, false, useAttempts, lastState.Detail);
        }

        for (var poll = 0; poll < maxConfirmationPolls; poll++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lastState = await readState(cancellationToken).ConfigureAwait(false);
            if (lastState.IsConfirmed)
            {
                return new CraftingConsumableUseResult(
                    true, true, true, useAttempts, lastState.Detail);
            }

            if (poll + 1 < maxConfirmationPolls)
                await delay(pollInterval, cancellationToken).ConfigureAwait(false);
        }

        return new CraftingConsumableUseResult(
            false, true, false, useAttempts, lastState.Detail);
    }
}

public static class CraftingConsumableCalculator
{
    public static PlayerCraftingStats Apply(
        PlayerCraftingStats baseStats,
        CraftingConsumableCandidate? food,
        CraftingConsumableCandidate? medicine)
    {
        var craftsmanship = baseStats.Craftsmanship;
        var control = baseStats.Control;
        var craftingPoints = baseStats.CraftingPoints;

        foreach (var consumable in Enumerate(food, medicine))
        {
            foreach (var bonus in consumable.Bonuses)
            {
                var amount = bonus.EffectiveBonus(baseStats.Get(bonus.Stat));
                switch (bonus.Stat)
                {
                    case CraftingStat.Craftsmanship:
                        craftsmanship = checked(craftsmanship + amount);
                        break;
                    case CraftingStat.Control:
                        control = checked(control + amount);
                        break;
                    case CraftingStat.CraftingPoints:
                        craftingPoints = checked(craftingPoints + amount);
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(bonus.Stat), bonus.Stat, null);
                }
            }
        }

        return new PlayerCraftingStats(craftsmanship, control, craftingPoints);
    }

    /// <summary>
    /// Inverse of <see cref="Apply"/> for buffs whose bonuses are known: the unbuffed stats
    /// that <paramref name="bonuses"/> turn into <paramref name="buffedStats"/>. Each bonus is
    /// computed from the base value, so base + bonus(base) is strictly increasing and the base is
    /// found by search; when no base matches exactly (rounding the game does differently) the
    /// largest base that does not exceed the buffed value is returned, which never overstates.
    /// </summary>
    public static PlayerCraftingStats RemoveBonuses(
        PlayerCraftingStats buffedStats,
        IEnumerable<CraftingStatBonus> bonuses)
    {
        ArgumentNullException.ThrowIfNull(bonuses);
        var list = bonuses as IReadOnlyCollection<CraftingStatBonus> ?? bonuses.ToArray();
        if (list.Count == 0)
            return buffedStats;

        return new PlayerCraftingStats(
            RemoveStat(buffedStats.Craftsmanship, CraftingStat.Craftsmanship, list),
            RemoveStat(buffedStats.Control, CraftingStat.Control, list),
            RemoveStat(buffedStats.CraftingPoints, CraftingStat.CraftingPoints, list));
    }

    private static int RemoveStat(
        int buffed,
        CraftingStat stat,
        IReadOnlyCollection<CraftingStatBonus> bonuses)
    {
        if (buffed <= 0 || !bonuses.Any(bonus => bonus.Stat == stat))
            return buffed;

        int Buffed(int baseValue) => baseValue + bonuses
            .Where(bonus => bonus.Stat == stat)
            .Sum(bonus => bonus.EffectiveBonus(baseValue));

        // Largest base with Buffed(base) <= buffed (Buffed(0) == 0, so the search starts valid).
        var low = 0;
        var high = buffed;
        while (low < high)
        {
            var middle = low + (high - low + 1) / 2;
            if (Buffed(middle) <= buffed)
                low = middle;
            else
                high = middle - 1;
        }

        return low;
    }

    internal static int TotalEffectiveGain(
        CraftingConsumableCandidate candidate,
        PlayerCraftingStats baseStats)
        => candidate.Bonuses.Sum(bonus => bonus.EffectiveBonus(baseStats.Get(bonus.Stat)));

    private static IEnumerable<CraftingConsumableCandidate> Enumerate(
        CraftingConsumableCandidate? food,
        CraftingConsumableCandidate? medicine)
    {
        if (food is not null)
            yield return food;
        if (medicine is not null)
            yield return medicine;
    }
}

public enum CraftingConsumableChoiceMode
{
    /// <summary>Pick the bag item with the highest effective gain.</summary>
    Auto,

    /// <summary>Use only <see cref="CraftingConsumablePreference.ItemId"/>.</summary>
    Specific,

    /// <summary>Never use this kind.</summary>
    None,
}

public enum CraftingConsumableQuality
{
    HqFirst,
    HqOnly,
    NqOnly,
}

/// <summary>Player's choice for one consumable kind (food or medicine).</summary>
public sealed class CraftingConsumablePreference
{
    public CraftingConsumableChoiceMode Mode { get; set; } = CraftingConsumableChoiceMode.Auto;

    /// <summary>Base item row used by <see cref="CraftingConsumableChoiceMode.Specific"/>.</summary>
    public uint ItemId { get; set; }

    public CraftingConsumableQuality Quality { get; set; } = CraftingConsumableQuality.HqFirst;

    public static CraftingConsumablePreference Default => new();

    public static CraftingConsumablePreference Off => new() { Mode = CraftingConsumableChoiceMode.None };

    /// <summary>A specific mode with no item behaves as "none" (fail closed, never guess).</summary>
    public bool IsDisabled
        => Mode == CraftingConsumableChoiceMode.None
        || (Mode == CraftingConsumableChoiceMode.Specific && ItemId == 0);

    public bool Accepts(CraftingConsumableCandidate candidate)
    {
        if (IsDisabled)
            return false;
        if (Mode == CraftingConsumableChoiceMode.Specific && candidate.ItemId != ItemId)
            return false;
        return Quality switch
        {
            CraftingConsumableQuality.HqOnly => candidate.IsHq,
            CraftingConsumableQuality.NqOnly => !candidate.IsHq,
            _ => true,
        };
    }
}

public static class CraftingConsumableSelector
{
    /// <summary>
    /// Applies the player's preference: disabled returns null, auto keeps the highest-gain
    /// rule, specific only ever returns the chosen item (HQ before NQ unless restricted).
    /// </summary>
    public static CraftingConsumableCandidate? Select(
        IEnumerable<CraftingConsumableCandidate> candidates,
        CraftingConsumableKind kind,
        PlayerCraftingStats baseStats,
        CraftingConsumablePreference? preference)
    {
        preference ??= CraftingConsumablePreference.Default;
        if (preference.IsDisabled)
            return null;

        var accepted = candidates.Where(preference.Accepts);
        if (preference.Mode == CraftingConsumableChoiceMode.Auto)
            return SelectBest(accepted, kind, baseStats);

        return accepted
            .Where(candidate => candidate.Kind == kind)
            .OrderByDescending(candidate => candidate.IsHq)
            .FirstOrDefault();
    }

    public static CraftingConsumableCandidate? SelectBest(
        IEnumerable<CraftingConsumableCandidate> candidates,
        CraftingConsumableKind kind,
        PlayerCraftingStats baseStats)
        => candidates
            .Where(candidate => candidate.Kind == kind)
            .Where(candidate => candidate.Bonuses.Count > 0)
            .OrderByDescending(candidate => CraftingConsumableCalculator.TotalEffectiveGain(candidate, baseStats))
            .ThenByDescending(candidate => candidate.IsHq)
            .ThenByDescending(candidate => candidate.ItemId)
            .FirstOrDefault();
}

/// <summary>One kind's resolved plan: use this item, or the requirement is already met.</summary>
/// <param name="ToUse">Item to consume; null when satisfied, disabled, or nothing available.</param>
/// <param name="ActiveCandidate">Catalog candidate for the currently active buff, if any.</param>
/// <param name="Enabled">The preference is not disabled.</param>
/// <param name="Satisfied">Enabled and the active buff already matches the preference.</param>
/// <param name="HasActiveBuff">Any crafting buff of this kind is active (raw observation).</param>
public sealed record CraftingConsumableDecision(
    CraftingConsumableCandidate? ToUse,
    CraftingConsumableCandidate? ActiveCandidate,
    bool Enabled,
    bool Satisfied,
    bool HasActiveBuff);

/// <summary>
/// Per-kind readiness rule for starting a craft with configured food/medicine. An active
/// buff satisfies the preference only when it matches what is configured — in Specific
/// mode the buff must be the chosen item with the chosen quality, in Auto mode any
/// crafting buff of that kind counts. Otherwise the item is selected from the bags, and
/// null there means the kind cannot be ensured: the caller must not silently start
/// unbuffed (2026-12-31 user report: the craft started right after the food while the
/// configured medicine was never drunk).
/// </summary>
public static class CraftingConsumableRequirement
{
    public static CraftingConsumableDecision Resolve(
        CraftingConsumableKind kind,
        CraftingConsumablePreference preference,
        CraftingConsumableCandidate? activeBuff,
        IReadOnlyList<CraftingConsumableCandidate> available,
        PlayerCraftingStats stats)
    {
        if (preference.IsDisabled)
            return new CraftingConsumableDecision(null, null, Enabled: false, Satisfied: true, HasActiveBuff: false);

        var satisfied = activeBuff is not null && Matches(activeBuff, preference);
        var toUse = satisfied
            ? null
            : CraftingConsumableSelector.Select(available, kind, stats, preference);
        return new CraftingConsumableDecision(toUse, activeBuff, Enabled: true, Satisfied: satisfied, HasActiveBuff: activeBuff is not null);
    }

    /// <summary>Auto mode accepts any crafting buff of the kind; Specific mode the exact item+quality.</summary>
    public static bool Matches(CraftingConsumableCandidate active, CraftingConsumablePreference preference)
        => preference.Mode == CraftingConsumableChoiceMode.Auto || preference.Accepts(active);
}
