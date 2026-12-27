using Ruri.Core.Crafting;
using Ruri.Core.Interfaces;

namespace Ruri.Crafting.Solvers;

public sealed class MacroSolver : ICraftSolver
{
    private readonly CraftAction[] _actions;
    private int _currentIndex;

    public string Name => "Macro";
    private readonly string _macroName;

    public MacroSolver(string macroName, CraftAction[] actions)
    {
        _macroName = macroName;
        _actions = actions;
        _currentIndex = 0;
    }

    public bool CanSolve(CraftState craft) => _actions.Length > 0;

    public SolverRecommendation Solve(CraftState craft, StepState step)
    {
        if (_currentIndex >= _actions.Length)
            return new SolverRecommendation { Action = CraftAction.None, Comment = "Macro exhausted" };

        var action = _actions[_currentIndex++];
        return new SolverRecommendation { Action = action, Comment = $"Macro step {_currentIndex}/{_actions.Length}" };
    }
}
