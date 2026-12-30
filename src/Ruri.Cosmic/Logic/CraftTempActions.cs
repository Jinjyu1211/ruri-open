using Ruri.Core.Crafting;

namespace Ruri.Cosmic.Logic;

/// <summary>Mission temporary crafting action budget for one craft order.</summary>
public sealed record TempActionPlan(uint ActionId, int MaxUses, int MinStep);

/// <summary>Limits the mission charges available to the live advisor.</summary>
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

    public static TempActionPlan? PlanFor(uint actionId, int maxUses, int minStep, bool expert)
        => actionId == 0 ? null : new(actionId, maxUses, Math.Max(1, minStep));

    public int Uses => _uses;

    public void Begin(TempActionPlan? plan)
    {
        Plan = plan is { ActionId: MaterialMiracle or CosmicSteadyHand } ? plan : null;
        _uses = 0;
        _lastUse = DateTime.MinValue;
        _lastUseStep = int.MinValue;
    }

    public StepState LimitMissionActions(StepState step)
    {
        var plan = Plan;
        var limit = plan == null || step.Index < plan.MinStep ? 0
            : plan.MaxUses < 0 ? int.MaxValue : Math.Max(0, plan.MaxUses - Uses);
        return step with
        {
            SteadyHandLeft = plan?.ActionId == CosmicSteadyHand
                ? Math.Min(limit, step.SteadyHandLeft) : 0,
            MaterialMiracleLeft = plan?.ActionId == MaterialMiracle
                ? Math.Min(limit, step.MaterialMiracleLeft) : 0,
        };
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
