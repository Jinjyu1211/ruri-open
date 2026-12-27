using Ruri.Core.Crafting;
using Ruri.Crafting.Execution;
using Ruri.Crafting.Solvers;
using Xunit;

namespace Ruri.Tests;

public sealed class LiveSolverDecisionTests
{
    [Fact]
    public void CanExecute_HqGoalRejectsPartialPlan()
    {
        var result = Result(SolverStatus.Partial, CraftAction.BasicTouch);
        var goal = new SolverGoal(SolverGoalKind.MaximizeHqQuality, 10_000);

        Assert.False(LiveSolverDecision.CanExecute(result, goal));
    }

    [Fact]
    public void CanExecute_CompletionGoalRejectsUnprovenPartialPrefix()
    {
        var result = Result(SolverStatus.Partial, CraftAction.BasicSynthesis);
        var goal = new SolverGoal(SolverGoalKind.CompleteOnly);

        Assert.False(LiveSolverDecision.CanExecute(result, goal));
    }

    private static SolverResult Result(SolverStatus status, CraftAction action) => new()
    {
        Status = status,
        RecommendedAction = action,
        Trace = new SolverTrace
        {
            Algorithm = "test",
            RulesetFingerprint = "test",
            RuleVersion = "test",
            AlgorithmVersion = "test",
        },
        Validation = new SolverValidation
        {
            OfflineSimulation = true,
            RuleVersion = "test",
            Fingerprint = "test",
            PendingValidationFields = [],
        },
    };
}
