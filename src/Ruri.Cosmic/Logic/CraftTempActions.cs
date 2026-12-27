namespace Ruri.Cosmic.Logic;

/// <summary>Mission temporary crafting action budget for one craft order.</summary>
public sealed record TempActionPlan(uint ActionId, int MaxUses, int MinStep);

/// <summary>
/// When to spend a cosmic temporary crafting action. The solver never plans these: the executor
/// uses one between solver steps and the solver re-plans from the observed state (conditions for
/// 奇迹之材, guaranteed success for 宇宙稳手).
/// </summary>
public sealed class CraftTempActionPolicy
{
    public const uint MaterialMiracle = 41269;
    public const uint CosmicSteadyHand = 46843;
    public static readonly TimeSpan MaterialMiracleDuration = TimeSpan.FromSeconds(45);
    public const int SteadyHandSteps = 3;

    private int _uses;
    private DateTime _lastUse = DateTime.MinValue;
    private int _lastUseStep = int.MinValue;

    public TempActionPlan? Plan { get; private set; }

    /// <summary>
    /// The plan for one order. Without an explicit use count only expert recipes spend the action:
    /// ordinary crafts run a route the solver proved from normal conditions, and the action takes a
    /// step of its own (it costs about a second, ticks Veneration/Innovation down, and on step 1
    /// forfeits Muscle Memory/Reflect; seen 2026-11-23) without the route needing it.
    /// </summary>
    public static TempActionPlan? PlanFor(uint actionId, int maxUses, int minStep, bool expert)
        => actionId == 0 || (!expert && maxUses < 0) ? null : new(actionId, maxUses, minStep < 0 ? 2 : minStep);

    public int Uses => _uses;

    public void Begin(TempActionPlan? plan)
    {
        Plan = plan is { ActionId: MaterialMiracle or CosmicSteadyHand } ? plan : null;
        _uses = 0;
        _lastUse = DateTime.MinValue;
        _lastUseStep = int.MinValue;
    }

    public bool ShouldUse(int stepIndex, int chargesLeft, DateTime now)
    {
        if (Plan is not { } p || chargesLeft <= 0)
            return false;
        if (p.MaxUses >= 0 && _uses >= p.MaxUses)
            return false;
        if (stepIndex < Math.Max(1, p.MinStep))
            return false;
        return p.ActionId switch
        {
            MaterialMiracle => now - _lastUse >= MaterialMiracleDuration,
            CosmicSteadyHand => _lastUseStep == int.MinValue || stepIndex - _lastUseStep >= SteadyHandSteps,
            _ => false,
        };
    }

    public void Used(int stepIndex, DateTime now)
    {
        _uses++;
        _lastUse = now;
        _lastUseStep = stepIndex;
    }
}
