using System;
using Ruri.Core.Models;
using Ruri.Planning;
using Xunit;

namespace Ruri.Tests;

public sealed class OrderModeNormalizationTests
{
    [Theory]
    [InlineData("Normal", false, false, false)]
    [InlineData("ForceHq", true, false, false)]
    [InlineData("Collectable", false, true, false)]
    [InlineData("QuickSynth", false, false, true)]
    public void Import_TypedProductionModeNormalizesLegacyFlags(
        string mode,
        bool hq,
        bool collectable,
        bool quickSynth)
    {
        var result = new OrderImporter().ImportFromJson(
            $$"""{"ItemId":50,"Quantity":1,"ProductionMode":"{{mode}}"}""");

        Assert.True(result.Success, result.ErrorMessage);
        var order = Assert.Single(result.Orders);
        Assert.Equal(hq, order.Hq);
        Assert.Equal(collectable, order.Collectable);
        Assert.Equal(quickSynth, order.QuickSynth);
    }

    [Fact]
    public void Import_ContradictoryProductionModeAndLegacyFlagFails()
    {
        var result = new OrderImporter().ImportFromJson(
            """{"ItemId":50,"Quantity":1,"ProductionMode":"Normal","HQ":true}""");

        Assert.False(result.Success);
        Assert.Contains("ProductionMode", result.ErrorMessage);
    }

    [Theory]
    [InlineData(AmountMode.Restock, true)]
    [InlineData(AmountMode.Absolute, false)]
    public void Import_DefaultAmountModeResolvesFromConfiguredDefault(
        AmountMode configuredDefault,
        bool skipIfEnough)
    {
        var result = new OrderImporter(configuredDefault).ImportFromJson(
            """{"Item":50,"Amount":5,"Type":"Craft","AmountMode":"Default"}""");

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(skipIfEnough, Assert.Single(result.Orders).SkipIfEnough);
    }

    [Fact]
    public void Import_ConstructorRejectsUnresolvedDefaultAmountMode()
        => Assert.Throws<ArgumentOutOfRangeException>(() => new OrderImporter(AmountMode.Default));
}
