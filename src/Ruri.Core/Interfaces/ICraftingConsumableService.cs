using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Crafting;

namespace Ruri.Core.Interfaces;

public sealed record CraftingConsumablePreparationRequest(
    uint ClassJobId,
    PlayerCraftingStats CurrentStats,
    bool RequireHq);

public sealed record CraftingConsumablePreparationResult
{
    public bool Success { get; init; }
    public bool Changed { get; init; }
    public string Detail { get; init; } = string.Empty;

    public static CraftingConsumablePreparationResult Ready(string detail, bool changed = false)
        => new() { Success = true, Changed = changed, Detail = detail };

    public static CraftingConsumablePreparationResult Failed(string detail)
        => new() { Success = false, Detail = detail };
}

public interface ICraftingConsumableService
{
    Task<CraftingConsumablePreparationResult> PrepareAsync(
        CraftingConsumablePreparationRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>Food and medicine a craft is expected to run with (either may be null).</summary>
public sealed record CraftingConsumableProjection(
    CraftingConsumableCandidate? Food,
    CraftingConsumableCandidate? Medicine)
{
    public static CraftingConsumableProjection None { get; } = new(null, null);

    public bool IsEmpty => Food is null && Medicine is null;

    public PlayerCraftingStats Apply(PlayerCraftingStats baseStats)
        => CraftingConsumableCalculator.Apply(baseStats, Food, Medicine);

    /// <summary>Short Chinese description for plan-check messages, e.g. "椒麻鳗鱼 HQ + 魔匠药液 HQ".</summary>
    public string Describe()
        => IsEmpty
            ? "不使用食物/药水"
            : string.Join(" + ", new[] { Food, Medicine }
                .Where(candidate => candidate is not null)
                .Select(candidate => candidate!.Name + (candidate.IsHq ? " HQ" : string.Empty)));
}

/// <summary>
/// Read-only estimate of what <see cref="ICraftingConsumableService.PrepareAsync"/> would use,
/// for the plan check: the active buff when there is one, else the player's choice from the
/// main bags. Nothing is used or bought.
/// </summary>
public interface ICraftingConsumableProjector
{
    Task<CraftingConsumableProjection> ProjectAsync(
        PlayerCraftingStats baseStats,
        CancellationToken cancellationToken = default);
}
