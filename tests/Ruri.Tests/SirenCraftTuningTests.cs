using Ruri.Core.Crafting;
using Ruri.Core.Models;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;
using Ruri.Crafting.Solvers;
using SCS = SirenCraft.Solver;
using Xunit;

namespace Ruri.Tests;

/// <summary>SirenCraft 0.1.5 Tuning knobs wired through Ruri's shared production kernel.</summary>
public sealed class SirenCraftTuningTests
{
    [Fact]
    public void Knobs_MatchUpstreamPresetsAndClampCustomValues()
    {
        Assert.Equal(4, SCS.Knob.All.Count);
        Assert.Equal(["pace", "safeBelow", "timedPace", "depth"], SCS.Knob.All.Select(static k => k.Id).ToArray());

        var tuning = new SCS.Tuning();
        Assert.True(tuning.IsDefault());
        var pace = SCS.Knob.Pace;
        tuning = pace.Set(tuning, 999f);
        Assert.Equal(pace.Max, tuning.Pace);
        tuning = pace.Set(tuning, pace.Default);
        Assert.Null(tuning.Pace);
        Assert.True(tuning.IsDefault());
    }

    [Fact]
    public void UserTuning_ChangesSharedKernelAndStillProducesValidActions()
    {
        var previous = SolverRouter.SirenCraftTuning;
        try
        {
            var settings = new SirenCraftTuningSettings { Pace = 0.2f, SafeBelow = 30f, Depth = 3f };
            SCS.Tuning mapped = new()
            {
                Pace = settings.Pace,
                SafeBelow = settings.SafeBelow,
                TimedPace = settings.TimedPace,
                Depth = settings.Depth,
            };
            SolverRouter.SetSirenCraftTuning(mapped);
            Assert.Equal(3, (int)SCS.Knob.Depth.Of(SolverRouter.SirenCraftTuning));
            Assert.Equal(0.2f, SolverRouter.SirenCraftTuning.Pace);

            var craft = SolverFixtures.HighLevelBuffRecipe;
            var context = CraftContext.CreateDefault(craft);
            var initial = new CraftSimulator(context).CreateInitial();
            var options = SolverOptions.ForLive();
            var result = new SirenCraftCraftSolver().Solve(context, initial, options);
            Assert.Equal(SolverStatus.Partial, result.Status);
            Assert.NotEqual(Ruri.Core.Crafting.CraftAction.None, result.RecommendedAction);
        }
        finally
        {
            SolverRouter.SetSirenCraftTuning(previous);
        }
    }
}
