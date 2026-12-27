using System.Collections.Generic;
using Ruri.Core.Crafting;
using Ruri.Crafting.Simulation;

namespace Ruri.Crafting.Solvers;

/// <summary>A beam-search node: state, parent chain, action, depth, score and finish reserve.</summary>
public sealed class SearchNode
{
    public required StepState State { get; init; }

    public SearchNode? Parent { get; init; }

    public CraftAction Action { get; init; } = CraftAction.None;

    public int Depth { get; init; }

    public ScoreComponents Score { get; set; }

    /// <summary>Minimum remaining steps of the conservative finish path (memoized lazily).</summary>
    public int? FinishSteps { get; set; }

    /// <summary>The conservative finish path itself, when computed.</summary>
    public IReadOnlyList<CraftAction>? FinishPath { get; set; }

    public IReadOnlyList<CraftAction> PathFromRoot()
    {
        var reversed = new List<CraftAction>();
        var current = this;
        while (current?.Parent != null)
        {
            reversed.Add(current.Action);
            current = current.Parent;
        }

        reversed.Reverse();
        return reversed;
    }
}
