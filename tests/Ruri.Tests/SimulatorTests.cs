using Ruri.Core.Crafting;
using Ruri.Crafting;
using Xunit;

namespace Ruri.Tests;

public class SimulatorTests
{
    private static CraftState CreateTestCraft() => new()
    {
        ItemId = 1,
        RecipeId = 1,
        StatCraftsmanship = 100,
        StatControl = 100,
        StatCP = 300,
        StatLevel = 80,
        UnlockedManipulation = true,
        Specialist = false,
        CraftLevel = 80,
        CraftDurability = 40,
        CraftProgress = 1000,
        CraftQualityMax = 5000,
        CraftProgressDivider = 100,
        CraftProgressModifier = 100,
        CraftQualityDivider = 100,
        CraftQualityModifier = 100,
        CanHq = true,
        IsExpert = false,
        IsCollectable = false,
        RequiredQuality = 0,
        InitialQuality = 0,
    };

    [Fact]
    public void CreateInitial_WithValidCraft_ReturnsExpectedState()
    {
        var craft = CreateTestCraft();
        var step = Simulator.CreateInitial(craft);
        Assert.Equal(1, step.Index);
        Assert.Equal(40, step.Durability);
        Assert.Equal(300, step.RemainingCP);
        Assert.Equal(CraftCondition.Normal, step.Condition);
    }

    [Fact]
    public void GetResult_WhenProgressZero_ReturnsInProgress()
    {
        var craft = CreateTestCraft();
        var step = Simulator.CreateInitial(craft);
        Assert.Equal(CraftResult.InProgress, Simulator.GetResult(craft, step));
    }

    [Fact]
    public void GetResult_WhenProgressExceedsRequired_ReturnsSucceeded()
    {
        var craft = CreateTestCraft();
        var step = Simulator.CreateInitial(craft) with { Progress = 1000 };
        Assert.Equal(CraftResult.SucceededNoQualityReq, Simulator.GetResult(craft, step));
    }

    [Fact]
    public void GetResult_WhenDurabilityZero_ReturnsFailedDurability()
    {
        var craft = CreateTestCraft();
        var step = Simulator.CreateInitial(craft) with { Durability = 0 };
        Assert.Equal(CraftResult.FailedDurability, Simulator.GetResult(craft, step));
    }

    [Fact]
    public void GetResult_WhenQualityMax_ReturnsSucceededMaxQuality()
    {
        var craft = CreateTestCraft();
        var step = Simulator.CreateInitial(craft) with { Progress = 1000, Quality = 5000 };
        Assert.Equal(CraftResult.SucceededMaxQuality, Simulator.GetResult(craft, step));
    }
}
