using Ruri.Core.Crafting;

namespace Ruri.Crafting.Rules;

/// <summary>
/// Immutable solver input: the recipe/player craft state plus the versioned ruleset that
/// governs simulation. All solvers consume this instead of a bare <see cref="CraftState"/> so
/// rule versioning and fingerprinting are always explicit.
/// </summary>
public sealed record CraftContext(CraftState Craft, CraftRuleset Ruleset)
{
    public static CraftContext CreateDefault(CraftState craft)
        => new(craft, CraftRuleset.ForCraft(craft));

    public bool IsExpert => Craft.IsExpert;

    public bool CanModel => Ruleset.CanModel(Craft.IsExpert);
}
