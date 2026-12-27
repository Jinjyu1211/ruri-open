using System;
using Ruri.Adapters.Dalamud;
using Ruri.Core.Models;
using Ruri.Planning.Execution;
using Xunit;

namespace Ruri.Tests;

public sealed class RecipeTargetPolicyTests
{
    [Theory]
    [InlineData(false, 15u, false)]   // ordinary recipe
    [InlineData(true, 15u, false)]    // marked expert but ordinary condition set (Artisan override)
    [InlineData(true, 1491u, true)]   // ordinary expert recipe
    [InlineData(false, 995u, true)]   // Cosmic Exploration: not marked expert, expert-only conditions
    [InlineData(false, 0u, false)]    // no condition flags at all
    [InlineData(false, 3u, false)]    // Normal + Good only
    public void ConditionModelFollowsTheConditionFlags(bool sheetIsExpert, uint flags, bool expected)
        => Assert.Equal(expected, RecipeConditionPolicy.UsesExpertConditions(sheetIsExpert, flags));

    [Fact]
    public void Tiers_OnlyApplyToCollectableOrders()
    {
        var recipe = new CraftRecipe { CollectableQualityTiers = [400, 550, 700] };

        Assert.Equal([400, 550, 700], CollectableTargetPolicy.Tiers(recipe, collectableOrder: true));
        Assert.Empty(CollectableTargetPolicy.Tiers(recipe, collectableOrder: false));
        Assert.Empty(CollectableTargetPolicy.Tiers(new CraftRecipe(), collectableOrder: true));
    }

    [Fact]
    public void FirstTierToTry_StartsAtTheTopAndNeverAboveAnEarlierAcceptedTier()
    {
        Assert.Equal(2, CollectableTargetPolicy.FirstTierToTry(3, acceptedEarlier: null));
        Assert.Equal(1, CollectableTargetPolicy.FirstTierToTry(3, acceptedEarlier: 1));
        Assert.Equal(2, CollectableTargetPolicy.FirstTierToTry(3, acceptedEarlier: 9));
        Assert.Throws<ArgumentOutOfRangeException>(() => CollectableTargetPolicy.FirstTierToTry(0, null));
    }

    [Fact]
    public void RequiredQuality_NeverDropsBelowTheRecipeRequirement()
    {
        var recipe = new CraftRecipe { RequiredQuality = 600 };

        Assert.Equal(700, CollectableTargetPolicy.RequiredQuality(recipe, 700));
        Assert.Equal(600, CollectableTargetPolicy.RequiredQuality(recipe, 400));
    }
}
