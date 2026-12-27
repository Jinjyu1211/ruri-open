using Ruri.Core.Models;
using Xunit;

namespace Ruri.Tests;

public sealed class RecipeSelectionContextTests
{
    [Fact]
    public void AutomaticJobSwitch_PrefersCurrentCraftingJobAndAllowsOtherCrafters()
    {
        var context = RecipeSelectionContext.ForAutomaticJobSwitch(14);

        Assert.Equal(0, context.GetPreferenceRank(14));
        Assert.Equal(1, context.GetPreferenceRank(8));
        Assert.Equal(1, context.GetPreferenceRank(15));
        Assert.False(context.Allows(7));
        Assert.False(context.Allows(16));
    }

    [Fact]
    public void AutomaticJobSwitch_FromNonCrafterKeepsRecipeSelectionUnrestricted()
    {
        var context = RecipeSelectionContext.ForAutomaticJobSwitch(19);

        for (uint classJobId = 8; classJobId <= 15; classJobId++)
            Assert.True(context.Allows(classJobId));
        Assert.True(context.Allows(0));
        Assert.True(context.Allows(19));
    }
}
