using System.Linq;
using Ruri.Core.Crafting;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;
using Ruri.Crafting.Solvers;
using Xunit;

namespace Ruri.Tests;

public sealed class ExpertPolicySolverTests
{
    private static CraftContext ExpertContext(CraftState? craft = null)
    {
        var ruleset = CraftRuleset.Current with { ConditionTransitions = ConditionTransitionModel.ExpertModeled() };
        return new CraftContext(craft ?? SolverFixtures.ExpertConditionRecipe, ruleset);
    }

    [Fact]
    public void ExpertRecipe_ProducesConditionPolicyTree()
    {
        var context = ExpertContext();
        var simulator = new CraftSimulator(context);
        var options = new SolverOptions
        {
            Goal = SolverGoal.FromCraft(context.Craft),
            RiskProfile = RiskProfile.Conservative,
            BeamWidth = 10,
            MaxExpandedNodes = 12_000,
            TimeBudget = System.TimeSpan.FromSeconds(4),
            ExpertTreeMaxDepth = 2,
            ExpertTreeMaxNodes = 24,
        };
        var result = new ExpertPolicySolver().Solve(context, simulator.CreateInitial(), options);

        Assert.True(
            result.Status is SolverStatus.Solved or SolverStatus.Partial,
            $"Expert solve returned {result.Status}: {result.Reason}");
        Assert.NotNull(result.PolicyTree);
        Assert.NotEqual(CraftAction.None, result.RecommendedAction);

        var tree = result.PolicyTree!;
        Assert.True(tree.Children.Count >= 1, "Expert policy tree has no root children");
        Assert.True(tree.TotalNodes >= 3, $"Expert policy tree has only {tree.TotalNodes} nodes");

        // The tree must contain at least one real condition branch (a node with more than one
        // child), either at the root or deeper.
        bool HasConditionBranch(PolicyNode node) =>
            node.Children.Count > 1 || node.Children.Any(HasConditionBranch);
        Assert.True(
            tree.Children.Any(HasConditionBranch) || tree.Children.Count > 1,
            "Expert policy tree never branches over conditions");

        // Every node's recommended action must be legal in its own state.
        foreach (var node in tree.Children)
        {
            var nodeState = new StepState
            {
                Index = node.State.Index,
                Durability = node.State.Durability,
                Progress = node.State.Progress,
                Quality = node.State.Quality,
                RemainingCP = node.State.RemainingCp,
                Condition = node.State.Condition,
            };
            if (node.RecommendedAction != CraftAction.None)
                Assert.True(simulator.CanUseAction(nodeState, node.RecommendedAction));
        }
    }

    [Fact]
    public void UnmodeledExpertRuleset_ReturnsUnsupported()
    {
        var ruleset = CraftRuleset.Current with { ConditionTransitions = ConditionTransitionModel.Unavailable() };
        var context = new CraftContext(SolverFixtures.ExpertConditionRecipe, ruleset);
        var simulator = new CraftSimulator(context);
        var result = new ExpertPolicySolver().Solve(context, simulator.CreateInitial(), new SolverOptions());

        Assert.Equal(SolverStatus.Unsupported, result.Status);
        Assert.Contains("modeled", result.Reason, System.StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CanSolve_RequiresModeledExpertTransitions()
    {
        Assert.True(new ExpertPolicySolver().CanSolve(ExpertContext()));
        Assert.False(new ExpertPolicySolver().CanSolve(
            new CraftContext(SolverFixtures.ExpertConditionRecipe, CraftRuleset.Current)));
    }
}
