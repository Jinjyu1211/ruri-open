using Ruri.Core.Crafting;

namespace Ruri.Core.Interfaces;

/// <summary>
/// Determines the next crafting action given current state.
/// </summary>
public interface ICraftSolver
{
    string Name { get; }
    bool CanSolve(CraftState craft);
    SolverRecommendation Solve(CraftState craft, StepState step);
}

public sealed record SolverRecommendation
{
    public CraftAction Action { get; init; }
    public string? Comment { get; init; }
    public bool IsValid => Action != CraftAction.None;
}
