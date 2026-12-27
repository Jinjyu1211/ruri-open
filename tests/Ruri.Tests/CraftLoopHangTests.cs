using System;
using Ruri.Crafting.Execution;
using Xunit;

namespace Ruri.Tests;

/// <summary>
/// The live craft loop keeps its hard solve timeouts far above the solver budgets and closes
/// the session within a bounded budget.
/// </summary>
public sealed class CraftLoopHangTests
{
    [Fact]
    public void HardTimeouts_AreFarAboveTheSolverBudgets()
    {
        Assert.True(CraftingExecutor.LiveSolveHardTimeout >= TimeSpan.FromSeconds(30));
        Assert.True(CraftingExecutor.DryRunSolveHardTimeout >= TimeSpan.FromSeconds(60));
        Assert.True(CraftingExecutor.CancelledSessionCloseBudget <= TimeSpan.FromSeconds(5));
        Assert.True(CraftingExecutor.SessionCloseBudget >= TimeSpan.FromSeconds(16));
    }
}
